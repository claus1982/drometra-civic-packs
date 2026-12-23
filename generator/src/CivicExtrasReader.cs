using System.Buffers.Binary;
using System.Text;

namespace CivicPacks.Foreign;

internal sealed class CivicExtrasReader
{
    private readonly ReadOnlyMemory<byte> content;
    private int codeCount, width, pairCount, codesAt, firstAt, pairsAt, localAt;

    public int StreetCount { get; }
    public int AccessCount { get; }
    public bool HasPostcodes => codeCount > 0;

    public IReadOnlyList<(int Street, string Name)> OtherNames { get; private set; } = [];

    private CivicExtrasReader(ReadOnlyMemory<byte> content, int streets, int accesses)
    {
        this.content = content;
        (StreetCount, AccessCount) = (streets, accesses);
    }

    public static CivicExtrasReader Load(ReadOnlyMemory<byte> content, ReadOnlySpan<byte> packSha256)
    {
        var bytes = content.Span;
        Need(bytes.Length >= CivicExtrasFormat.HeaderSize && bytes[..8].SequenceEqual(CivicExtrasFormat.Magic) &&
            Int(bytes, 8) == CivicExtrasFormat.FormatVersion, "header");
        Need(bytes.Slice(16, 32).SequenceEqual(packSha256), "another pack");
        var reader = new CivicExtrasReader(content, Int(bytes, 48), Int(bytes, 52));
        var sections = Int(bytes, 12);
        Need(sections is > 0 and <= 16 && reader.StreetCount > 0 && reader.AccessCount > 0, "counts");
        for (var index = 0; index < sections; index++) reader.Section(CivicExtrasFormat.HeaderSize + CivicExtrasFormat.DirectoryEntrySize * index);
        return reader;
    }

    private void Section(int entry)
    {
        var bytes = content.Span;
        Need(entry + CivicExtrasFormat.DirectoryEntrySize <= bytes.Length, "directory");
        var type = (uint)Int(bytes, entry);
        int offset = Int(bytes, entry + 4), length = Int(bytes, entry + 8);
        Need(offset >= 0 && offset % 4 == 0 && length >= 0 && (long)offset + length <= bytes.Length, "section bounds");
        if (type == CivicExtrasFormat.Postcodes) ReadPostcodes(offset, length);
        else if (type == CivicExtrasFormat.OtherNames) OtherNames = ReadNames(bytes.Slice(offset, length));
    }

    private void ReadPostcodes(int offset, int length)
    {
        var section = content.Span.Slice(offset, length);
        Need(length >= 12, "postcodes");
        (codeCount, width, pairCount) = (Int(section, 0), Int(section, 4), Int(section, 8));
        Need(codeCount > 0 && width is > 0 and <= 10 && pairCount > 0, "postcode counts");
        var codes = (long)codeCount * width;
        Need(12 + ((codes + 3) & ~3L) + 4L * (StreetCount + 1) + 4L * pairCount + AccessCount == length, "postcode length");
        codesAt = offset + 12;
        firstAt = codesAt + (int)((codes + 3) & ~3L);
        pairsAt = firstAt + 4 * (StreetCount + 1);
        localAt = pairsAt + 4 * pairCount;
    }

    private IReadOnlyList<(int, string)> ReadNames(ReadOnlySpan<byte> section)
    {
        Need(section.Length >= 4, "names");
        var count = Int(section, 0);
        Need(count >= 0 && 4 + 12L * count <= section.Length, "name count");
        var text = section[(4 + 12 * count)..];
        var names = new List<(int, string)>(count);
        var previous = 0;
        for (var index = 0; index < count; index++)
        {
            int street = Int(section, 4 + 12 * index), at = Int(section, 8 + 12 * index), size = Int(section, 12 + 12 * index);
            Need(street >= previous && street < StreetCount && at >= 0 && size > 0 && (long)at + size <= text.Length, "name entry");
            names.Add((previous = street, Encoding.UTF8.GetString(text.Slice(at, size))));
        }
        return names;
    }

    public string? PostcodeOf(int street, int access)
    {
        if (!HasPostcodes) return null;
        Need(street >= 0 && street < StreetCount && access >= 0 && access < AccessCount, "index");
        var bytes = content.Span;
        var pair = Int(bytes, firstAt + 4 * street) + bytes[localAt + access];
        Need(pair >= 0 && pair < pairCount, "pair");
        var code = (uint)Int(bytes, pairsAt + 4 * pair);
        if (code == CivicExtrasFormat.NoPostcode) return null;
        Need(code < codeCount, "code");
        return Encoding.ASCII.GetString(bytes.Slice(codesAt + (int)code * width, width));
    }

    private static int Int(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]);

    private static void Need(bool ok, string what)
    {
        if (!ok) throw new InvalidDataException("Invalid civic extras: " + what);
    }
}
