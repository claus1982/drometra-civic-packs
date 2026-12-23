using System.Buffers.Binary;
using System.Text;

namespace CivicPacks.Foreign;

internal static class CivicExtrasFormat
{
    public const int FormatVersion = 1;
    public const int HeaderSize = 56;
    public const int DirectoryEntrySize = 12;
    public const uint Postcodes = 1;
    public const uint OtherNames = 2;
    public const uint NoPostcode = uint.MaxValue;
    public static ReadOnlySpan<byte> Magic => "DRMCEXTR"u8;

    public static byte[]? Build(ReadOnlySpan<byte> packSha256, IReadOnlyList<int> firstAccess, IReadOnlyList<string?> postcodes,
        IReadOnlyList<(int Street, string Name)> otherNames)
    {
        var sections = new List<(uint Type, byte[] Bytes)>();
        if (PostcodeSection(firstAccess, postcodes) is { } codes) sections.Add((Postcodes, codes));
        if (otherNames.Count > 0) sections.Add((OtherNames, NameSection(otherNames)));
        if (sections.Count == 0) return null;

        var file = new MemoryStream();
        var writer = new BinaryWriter(file);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(sections.Count);
        writer.Write(packSha256);
        writer.Write(firstAccess.Count - 1);
        writer.Write(postcodes.Count);
        var offset = HeaderSize + DirectoryEntrySize * sections.Count;
        foreach (var (type, bytes) in sections)
        {
            writer.Write(type);
            writer.Write(offset);
            writer.Write(bytes.Length);
            offset += (bytes.Length + 3) & ~3;
        }
        foreach (var (_, bytes) in sections)
        {
            writer.Write(bytes);
            Pad(writer);
        }
        return file.ToArray();
    }

    private static void Pad(BinaryWriter writer)
    {
        while (writer.BaseStream.Position % 4 != 0) writer.Write((byte)0);
    }

    private static byte[]? PostcodeSection(IReadOnlyList<int> firstAccess, IReadOnlyList<string?> postcodes)
    {
        var codes = postcodes.OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (codes.Length == 0) return null;
        var width = codes[0].Length;
        if (codes.Any(code => code.Length != width || !code.All(char.IsAsciiLetterOrDigit)))
            throw new InvalidDataException("Postcodes of one country have one width");
        var index = new Dictionary<string, uint>(codes.Length, StringComparer.Ordinal);
        foreach (var code in codes) index.Add(code, (uint)index.Count);
        var (first, pairs, local) = PerStreet(firstAccess, postcodes.Select(code => code is null ? NoPostcode : index[code]).ToArray());

        var section = new MemoryStream();
        var writer = new BinaryWriter(section);
        foreach (var value in new[] { codes.Length, width, pairs.Count }) writer.Write(value);
        foreach (var code in codes) writer.Write(Encoding.ASCII.GetBytes(code));
        Pad(writer);
        foreach (var value in first) writer.Write(value);
        foreach (var value in pairs) writer.Write(value);
        writer.Write(local);
        return section.ToArray();
    }

    private static (List<int> First, List<uint> Pairs, byte[] Local) PerStreet(IReadOnlyList<int> firstAccess, uint[] codeOf)
    {
        var first = new List<int>(firstAccess.Count);
        var pairs = new List<uint>();
        var local = new byte[codeOf.Length];
        for (var street = 0; street + 1 < firstAccess.Count; street++)
        {
            first.Add(pairs.Count);
            var known = new Dictionary<uint, int>();
            for (var access = firstAccess[street]; access < firstAccess[street + 1]; access++)
            {
                if (!known.TryGetValue(codeOf[access], out var place))
                {
                    place = known.Count;
                    if (place > byte.MaxValue) throw new InvalidDataException("A street with more than 256 postcodes");
                    known.Add(codeOf[access], place);
                    pairs.Add(codeOf[access]);
                }
                local[access] = (byte)place;
            }
        }
        first.Add(pairs.Count);
        return (first, pairs, local);
    }

    private static byte[] NameSection(IReadOnlyList<(int Street, string Name)> names)
    {
        var section = new MemoryStream();
        var writer = new BinaryWriter(section);
        var text = new MemoryStream();
        writer.Write(names.Count);
        foreach (var (street, name) in names)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            writer.Write(street);
            writer.Write((int)text.Length);
            writer.Write(bytes.Length);
            text.Write(bytes);
        }
        writer.Write(text.ToArray());
        return section.ToArray();
    }
}
