using System.Buffers.Binary;
using System.IO.Compression;
using P = CivicPacks.Format.CivicPackFormat;

namespace CivicPacks.Format;

public static class CivicPackDeltaCodec
{
    public const string Encoding = "drmc-delta1+br";
    public static ReadOnlySpan<byte> Magic => "DRMCDLT1"u8;
    private const int BrotliQuality = 11;
    private const int BrotliWindow = 24;

    private static readonly (int Section, int Width, bool Signed)[] Columns =
        [(P.Latitude, 4, true), (P.Longitude, 4, true), (P.AccessId, 4, false), (P.CivicNumber, 2, false)];

    public static byte[] Encode(ReadOnlySpan<byte> installed)
    {
        var plain = Transform(installed);
        var compressed = Brotli(plain.Span);
        if (!DecodeArray(compressed, plain.Length).AsSpan().SequenceEqual(installed))
            throw new InvalidDataException("The compact pack does not decode to the installed bytes");
        return compressed;
    }

    public static byte[] Decode(ReadOnlySpan<byte> compact) => DecodeArray(compact.ToArray());

    private const int MaxInitialCapacity = 32 * 1024 * 1024;
    private const int MaxInitialExpansion = 8;

    private static byte[] DecodeArray(byte[] compact, int? expectedPlainLength = null)
    {
        using var input = new BrotliStream(new MemoryStream(compact, writable: false), CompressionMode.Decompress);
        Span<byte> prefix = stackalloc byte[Magic.Length + P.HeaderSize];
        if (input.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) != prefix.Length ||
            !prefix[..Magic.Length].SequenceEqual(Magic))
            throw new InvalidDataException("Not a compact civic pack");
        var total = BinaryPrimitives.ReadInt64LittleEndian(prefix[(Magic.Length + P.TotalLengthAt)..]);
        if (total < P.HeaderSize || total > Array.MaxLength)
            throw new InvalidDataException("Compact civic pack length");

        var reserve = Math.Min(MaxInitialCapacity, Math.Min(total + Magic.Length, MaxInitialExpansion * compact.LongLength));
        using var plain = new MemoryStream(expectedPlainLength ?? (int)reserve);
        plain.Write(prefix);
        input.CopyTo(plain);
        if (total > 4L * (plain.Length - Magic.Length) || expectedPlainLength is int exact && plain.Length != exact)
            throw new InvalidDataException("Compact civic pack length");
        return Restore(plain.GetBuffer().AsSpan(0, checked((int)plain.Length)));
    }

    private static (long Offset, long Length)[] Sections(ReadOnlySpan<byte> header)
    {
        var shard = BinaryPrimitives.ReadInt64LittleEndian(header[P.ShardLengthAt..]);
        var streets = BinaryPrimitives.ReadInt32LittleEndian(header[P.StreetCountAt..]);
        var accesses = BinaryPrimitives.ReadInt32LittleEndian(header[P.AccessCountAt..]);
        var exponents = BinaryPrimitives.ReadInt32LittleEndian(header[P.ExponentCountAt..]);
        var exponentBytes = BinaryPrimitives.ReadInt32LittleEndian(header[P.ExponentBytesAt..]);
        var sizes = P.SectionSizes(shard, streets, accesses, exponents, exponentBytes);
        var sections = new (long Offset, long Length)[P.SectionCount];
        for (var index = 0; index < sections.Length; index++)
            sections[index] = (BinaryPrimitives.ReadInt64LittleEndian(header[(P.OffsetsAt + 8 * index)..]), sizes[index]);
        return sections;
    }

    private static ReadOnlyMemory<byte> Transform(ReadOnlySpan<byte> installed)
    {
        if (installed.Length < P.HeaderSize || !installed[..8].SequenceEqual(P.Magic)) throw new InvalidDataException("Not a civic pack");
        var sections = Sections(installed);
        using var output = new MemoryStream(installed.Length);
        output.Write(Magic);
        long at = 0;
        foreach (var (section, index) in sections.Select((value, index) => (value, index)))
        {
            if (section.Offset < at || section.Offset + section.Length > installed.Length) throw new InvalidDataException("Section layout");
            output.Write(installed[(int)at..(int)section.Offset]);
            var column = Columns.FirstOrDefault(column => column.Section == index);
            var bytes = installed.Slice((int)section.Offset, (int)section.Length);
            if (column.Width == 0) output.Write(bytes);
            else
            {
                long previous = 0;
                for (var position = 0; position < bytes.Length; position += column.Width)
                {
                    long value = column.Width == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[position..])
                        : column.Signed ? BinaryPrimitives.ReadInt32LittleEndian(bytes[position..])
                        : BinaryPrimitives.ReadUInt32LittleEndian(bytes[position..]);
                    var delta = value - previous;
                    previous = value;
                    var zigzag = (ulong)((delta << 1) ^ (delta >> 63));
                    while (zigzag >= 0x80) { output.WriteByte((byte)(zigzag | 0x80)); zigzag >>= 7; }
                    output.WriteByte((byte)zigzag);
                }
            }
            at = section.Offset + section.Length;
        }
        output.Write(installed[(int)at..]);
        return output.GetBuffer().AsMemory(0, checked((int)output.Length));
    }

    private static byte[] Restore(ReadOnlySpan<byte> plain)
    {
        if (plain.Length < Magic.Length + P.HeaderSize || !plain.Slice(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("Not a compact civic pack");
        var header = plain.Slice(Magic.Length, P.HeaderSize);
        var total = BinaryPrimitives.ReadInt64LittleEndian(header[P.TotalLengthAt..]);
        var sections = Sections(header);
        var output = new byte[total];
        var read = Magic.Length;
        long at = 0;
        foreach (var (section, index) in sections.Select((value, index) => (value, index)))
        {
            var gap = (int)(section.Offset - at);
            plain.Slice(read, gap).CopyTo(output.AsSpan((int)at));
            read += gap;
            var column = Columns.FirstOrDefault(column => column.Section == index);
            if (column.Width == 0)
            {
                plain.Slice(read, (int)section.Length).CopyTo(output.AsSpan((int)section.Offset));
                read += (int)section.Length;
            }
            else
            {
                long previous = 0;
                for (var position = (int)section.Offset; position < section.Offset + section.Length; position += column.Width)
                {
                    ulong zigzag = 0;
                    for (var shift = 0; ; shift += 7)
                    {
                        var next = plain[read++];
                        zigzag |= (ulong)(next & 0x7F) << shift;
                        if (next < 0x80) break;
                    }
                    previous += (long)(zigzag >> 1) ^ -(long)(zigzag & 1);
                    if (column.Width == 2) BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(position), (ushort)previous);
                    else BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(position), (uint)previous);
                }
            }
            at = section.Offset + section.Length;
        }
        if (read + (total - at) != plain.Length) throw new InvalidDataException("Compact civic pack length");
        plain[read..].CopyTo(output.AsSpan((int)at));
        return output;
    }

    private static byte[] Brotli(ReadOnlySpan<byte> plain)
    {
        using var encoder = new BrotliEncoder(BrotliQuality, BrotliWindow);
        var output = new byte[BrotliEncoder.GetMaxCompressedLength(plain.Length)];
        var status = encoder.Compress(plain, output, out var consumed, out var written, isFinalBlock: true);
        if (status != System.Buffers.OperationStatus.Done || consumed != plain.Length) throw new InvalidDataException("Brotli");
        return output[..written];
    }
}
