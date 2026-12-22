using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using F = CivicPacks.Format.CivicShardFormat;
using P = CivicPacks.Format.CivicPackFormat;

namespace CivicPacks.Format;

internal readonly record struct CivicPackAccess(int Index, int Street, long AccessId, int CivicNumber, int Exponent,
    bool HasPoint, bool Precise, int Method, int LatitudeE7, int LongitudeE7);

internal sealed class CivicPackReader : IDisposable
{
    private ReadOnlyMemory<byte> _memory;
    private long[] _offsets = [];

    private CivicPackReader(CivicShardReader shard) => Shard = shard;

    public CivicShardReader Shard { get; }

    public int RegionCode { get; private set; }

    public long Generation { get; private set; }

    public DateOnly Snapshot { get; private set; }

    public byte AreaType { get; private set; }

    public string? Province { get; private set; }

    public string? Country { get; private set; }

    public string? AreaCode { get; private set; }

    public int AccessCount { get; private set; }

    public int ExponentCount { get; private set; }

    private int StreetCount => Shard.StreetCount;

    public static CivicPackReader Load(ReadOnlyMemory<byte> content, ReadOnlySpan<byte> expectedSha256)
    {
        if (expectedSha256.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Expected a SHA-256 digest", nameof(expectedSha256));
        var data = content.Span;
        if (data.Length < P.HeaderSize) throw new InvalidCivicShardException(CivicShardFailure.Truncated);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, digest);
        if (!digest.SequenceEqual(expectedSha256)) throw new InvalidCivicShardException(CivicShardFailure.ChecksumMismatch);

        var version = data.StartsWith(P.Magic) ? F.ReadInt32(data, P.VersionAt) : 0;
        if (version is not (P.FormatVersion or P.ForeignFormatVersion) ||
            F.ReadInt32(data, P.HeaderSizeAt) != P.HeaderSize || F.ReadInt32(data, P.FlagsAt) != 0 ||
            data[(P.AreaProvinceAt + 2)..P.StreetCountAt].ContainsAnyExcept((byte)0) ||
            data[60..P.OffsetsAt].ContainsAnyExcept((byte)0) ||
            data[(version == P.FormatVersion ? P.ReservedAt : P.ForeignReservedAt)..P.HeaderSize].ContainsAnyExcept((byte)0))
            throw new InvalidCivicShardException(CivicShardFailure.BadHeader);
        var area = data[P.AreaTypeAt];
        string? province = null, country = null, areaCode = null;
        if (version == P.ForeignFormatVersion)
        {
            var codeLength = data[P.AreaCodeLengthAt];
            if (area != P.AreaForeign || data[P.AreaProvinceAt] != 0 || data[P.AreaProvinceAt + 1] != 0 ||
                codeLength is 0 or > P.MaximumAreaCodeBytes || data[(P.AreaCodeAt + codeLength)..P.ForeignReservedAt].ContainsAnyExcept((byte)0))
                throw new InvalidCivicShardException(CivicShardFailure.BadHeader);
            country = Encoding.ASCII.GetString(data.Slice(P.CountryAt, 2));
            areaCode = Encoding.ASCII.GetString(data.Slice(P.AreaCodeAt, codeLength));
            if (!CivicPackArea.IsValidForeign(country, areaCode)) throw new InvalidCivicShardException(CivicShardFailure.BadHeader);
        }
        else if (area == P.AreaProvince && char.IsAsciiLetterUpper((char)data[P.AreaProvinceAt]) && char.IsAsciiLetterUpper((char)data[P.AreaProvinceAt + 1]))
            province = Encoding.ASCII.GetString(data.Slice(P.AreaProvinceAt, 2));
        else if (area != P.AreaRegion || data[P.AreaProvinceAt] != 0 || data[P.AreaProvinceAt + 1] != 0)
            throw new InvalidCivicShardException(CivicShardFailure.BadHeader);
        var snapshotValue = F.ReadInt32(data, P.SnapshotAt);
        if (!DateOnly.TryParseExact(snapshotValue.ToString("D8", System.Globalization.CultureInfo.InvariantCulture), "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var snapshot))
            throw new InvalidCivicShardException(CivicShardFailure.BadHeader);

        long streets = F.ReadUInt32(data, P.StreetCountAt), accesses = F.ReadUInt32(data, P.AccessCountAt);
        long exponents = F.ReadUInt32(data, P.ExponentCountAt), exponentBytes = F.ReadUInt32(data, P.ExponentBytesAt);
        long shardLength = F.ReadUInt32(data, P.ShardLengthAt);
        if (streets > int.MaxValue || accesses > int.MaxValue || exponents > ushort.MaxValue - 1 || exponentBytes > int.MaxValue ||
            shardLength > int.MaxValue)
            throw new InvalidCivicShardException(CivicShardFailure.BadLayout);
        var (offsets, length) = P.Layout(shardLength, streets, accesses, exponents, exponentBytes);
        if (length != data.Length || F.ReadInt64(data, P.TotalLengthAt) != data.Length)
            throw new InvalidCivicShardException(CivicShardFailure.BadLayout);
        var sizes = P.SectionSizes(shardLength, streets, accesses, exponents, exponentBytes);
        var end = (long)P.HeaderSize;
        for (var index = 0; index < P.SectionCount; index++)
        {
            if (F.ReadInt64(data, P.OffsetsAt + 8 * index) != offsets[index] ||
                data[(int)end..(int)offsets[index]].ContainsAnyExcept((byte)0))
                throw new InvalidCivicShardException(CivicShardFailure.BadLayout);
            end = offsets[index] + sizes[index];
        }

        var shard = CivicShardReader.Load(content.Slice((int)offsets[P.Shard], (int)shardLength), data.Slice(P.ShardSha256At, SHA256.HashSizeInBytes));
        var reader = new CivicPackReader(shard)
        {
            _memory = content,
            _offsets = offsets,
            RegionCode = F.ReadInt32(data, P.RegionAt),
            Generation = F.ReadInt64(data, P.GenerationAt),
            Snapshot = snapshot,
            AreaType = area,
            Province = province,
            Country = country,
            AreaCode = areaCode,
            AccessCount = (int)accesses,
            ExponentCount = (int)exponents,
        };
        try
        {
            if (shard.RegionCode != reader.RegionCode || shard.StreetCount != streets)
                throw new InvalidCivicShardException(CivicShardFailure.BadRecord);
            reader.Validate((int)exponentBytes);
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Shard.Dispose();
        _memory = default;
        _offsets = [];
        AccessCount = 0;
    }

    private ReadOnlySpan<byte> Data => _memory.Span;

    public (int First, int End) Accesses(int street)
    {
        if ((uint)street >= (uint)StreetCount) return (0, 0);
        return (First(street), First(street + 1));
    }

    public bool TryGetAccess(int index, int street, out CivicPackAccess access)
    {
        if ((uint)index >= (uint)AccessCount)
        {
            access = default;
            return false;
        }
        var flags = Data[(int)_offsets[P.AccessFlags] + index];
        access = new CivicPackAccess(index, street, AccessId(index), Civic(index), ExponentAt(index),
            (flags & P.HasPoint) != 0, (flags & P.Precise) != 0, flags >> P.MethodShift,
            Int(P.Latitude, index), Int(P.Longitude, index));
        return true;
    }

    public string ExponentRaw(int exponent) => Encoding.UTF8.GetString(ExponentText(exponent, key: false));

    public int FindCivic(int street, int civicNumber, ReadOnlySpan<char> key, Span<int> found)
    {
        var (low, high) = Accesses(street);
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (Civic(middle) < civicNumber) low = middle + 1;
            else high = middle;
        }
        var (_, end) = Accesses(street);
        Span<byte> keyBytes = stackalloc byte[P.MaximumExponentBytes];
        var keyLength = Encoding.UTF8.GetByteCount(key);
        if (keyLength > keyBytes.Length) return 0;
        Encoding.UTF8.GetBytes(key, keyBytes);
        var wanted = keyBytes[..keyLength];
        var count = 0;
        for (var index = low; index < end && Civic(index) == civicNumber; index++)
        {
            var exponent = ExponentAt(index);
            var matches = exponent == 0 ? wanted.IsEmpty : ExponentText(exponent, key: true).SequenceEqual(wanted);
            if (!matches) continue;
            if (count < found.Length) found[count] = index;
            count++;
        }
        return count;
    }

    public static bool TrySplitCivic(string normalized, out int number, out string key)
    {
        var digits = 0;
        while (digits < normalized.Length && char.IsAsciiDigit(normalized[digits])) digits++;
        if (digits is 0 or > 4)
        {
            (number, key) = (0, "");
            return false;
        }
        number = int.Parse(normalized.AsSpan(0, digits), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        key = normalized[digits..];
        return true;
    }

    private int First(int street) => (int)F.ReadUInt32(Data, (int)_offsets[P.FirstAccess] + 4 * street);

    private int Int(int section, int index) => F.ReadInt32(Data, (int)_offsets[section] + 4 * index);

    private long AccessId(int index) => F.ReadUInt32(Data, (int)_offsets[P.AccessId] + 4 * index);

    private int Civic(int index) => F.ReadUInt16(Data, (int)_offsets[P.CivicNumber] + 2 * index);

    private int ExponentAt(int index) => F.ReadUInt16(Data, (int)_offsets[P.Exponent] + 2 * index);

    private ReadOnlySpan<byte> ExponentText(int exponent, bool key)
    {
        if (exponent <= 0 || exponent > ExponentCount) return default;
        var entry = Data.Slice((int)_offsets[P.ExponentTable] + P.ExponentEntrySize * (exponent - 1), P.ExponentEntrySize);
        var at = F.ReadUInt32(entry, 0);
        int raw = entry[4], keyLength = entry[5];
        var text = Data[(int)_offsets[P.ExponentText]..];
        var start = key ? at + raw : at;
        var length = key ? keyLength : raw;
        return start + length <= (uint)text.Length ? text.Slice((int)start, length) : default;
    }

    private void Validate(int exponentBytes)
    {
        var data = Data;
        var textAt = 0L;
        var previousKey = ReadOnlySpan<byte>.Empty;
        var previousRaw = ReadOnlySpan<byte>.Empty;
        for (var exponent = 1; exponent <= ExponentCount; exponent++)
        {
            var entry = data.Slice((int)_offsets[P.ExponentTable] + P.ExponentEntrySize * (exponent - 1), P.ExponentEntrySize);
            Require(F.ReadUInt32(entry, 0) == textAt && entry[4] > 0 && entry[5] > 0 && entry[6] == 0 && entry[7] == 0);
            textAt += entry[4] + entry[5];
            Require(textAt <= exponentBytes);
            var raw = ExponentText(exponent, key: false);
            var key = ExponentText(exponent, key: true);
            Require(Utf8.IsValid(raw) && Utf8.IsValid(key) && !char.IsAsciiDigit((char)key[0]));
            if (exponent > 1)
            {
                var order = previousKey.SequenceCompareTo(key);
                Require(order < 0 || (order == 0 && previousRaw.SequenceCompareTo(raw) < 0));
            }
            previousKey = key;
            previousRaw = raw;
        }
        Require(textAt == exponentBytes);

        Require(First(0) == 0 && First(StreetCount) == AccessCount);
        for (var street = 0; street < StreetCount; street++)
        {
            var (first, end) = (First(street), First(street + 1));
            Require(first <= end);
            for (var index = first; index < end; index++)
            {
                var flags = data[(int)_offsets[P.AccessFlags] + index];
                int latitude = Int(P.Latitude, index), longitude = Int(P.Longitude, index);
                Require((flags & ~P.KnownFlags) == 0 && AccessId(index) is > 0 and <= int.MaxValue &&
                        Civic(index) <= P.MaximumCivicNumber && ExponentAt(index) <= ExponentCount &&
                        ((flags & P.HasPoint) != 0
                            ? latitude is >= -900_000_000 and <= 900_000_000 && longitude is >= -1_800_000_000 and <= 1_800_000_000
                            : latitude == 0 && longitude == 0 && (flags & P.Precise) == 0));
                if (index == first) continue;
                var order = Civic(index - 1).CompareTo(Civic(index));
                if (order == 0) order = ExponentAt(index - 1).CompareTo(ExponentAt(index));
                if (order == 0) order = AccessId(index - 1).CompareTo(AccessId(index));
                Require(order < 0);
            }
        }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidCivicShardException(CivicShardFailure.BadRecord);
    }
}
