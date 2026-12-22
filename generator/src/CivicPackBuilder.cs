using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CivicPacks.Text;
using P = CivicPacks.Format.CivicPackFormat;

namespace CivicPacks.Format;

internal readonly record struct CivicPackAccessInput(int StreetId, long AccessId, int CivicNumber, string Exponent,
    int? LatitudeE7, int? LongitudeE7, bool Precise, byte Method);

internal readonly record struct CivicPackArea(byte Type, string? Province, string? Country = null, string? Code = null)
{
    public static CivicPackArea Region => new(CivicPackFormat.AreaRegion, null);

    public static CivicPackArea OfProvince(string province) => new(CivicPackFormat.AreaProvince, province);

    public static CivicPackArea OfForeignArea(string country, string code) => new(CivicPackFormat.AreaForeign, null, country, code);

    public bool IsForeign => Type == CivicPackFormat.AreaForeign;

    public static bool IsValidForeign(string? country, string? code) =>
        country is { Length: 2 } && country.All(char.IsAsciiLetterUpper) && country != "IT" &&
        code is { Length: > 0 and <= CivicPackFormat.MaximumAreaCodeBytes } && code.All(char.IsAsciiLetterOrDigit);
}

internal static class CivicPackBuilder
{
    private readonly record struct Row(int Street, int Civic, int Exponent, uint Id, int Latitude, int Longitude, byte Flags);

    public static CivicShardImage Build(int regionCode, long generation, DateOnly snapshot, CivicPackArea area, CivicShardImage shard,
        IEnumerable<CivicPackAccessInput> accesses)
    {
        var valid = area.Type switch
        {
            P.AreaProvince => area.Province is { Length: 2 } && area.Province.All(char.IsAsciiLetterUpper) && area.Country is null && area.Code is null,
            P.AreaRegion => area.Province is null && area.Country is null && area.Code is null,
            P.AreaForeign => area.Province is null && CivicPackArea.IsValidForeign(area.Country, area.Code),
            _ => false,
        };
        if (!valid) throw new ArgumentException("Invalid pack area", nameof(area));

        int streetCount;
        var streetIndex = new Dictionary<int, int>();
        using (var reader = CivicShardReader.Load(shard.Content, shard.Sha256))
        {
            if (reader.RegionCode != regionCode) throw new ArgumentException("Shard of another region", nameof(shard));
            streetCount = reader.StreetCount;
            for (var index = 0; index < streetCount; index++)
            {
                reader.TryGetStreet(index, out var street);
                streetIndex.Add(street.StreetId, index);
            }
        }

        var input = accesses.ToArray();
        var exponents = input.Select(access => access.Exponent).Where(raw => raw.Length > 0).Distinct(StringComparer.Ordinal)
            .Select(raw => (Raw: Utf8(raw), Key: Utf8(ExponentKey(raw))))
            .ToList();
        exponents.Sort((left, right) =>
        {
            var order = left.Key.AsSpan().SequenceCompareTo(right.Key);
            return order != 0 ? order : left.Raw.AsSpan().SequenceCompareTo(right.Raw);
        });
        var exponentIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < exponents.Count; index++) exponentIndex.Add(Encoding.UTF8.GetString(exponents[index].Raw), index + 1);

        var ids = new HashSet<long>();
        var rows = new Row[input.Length];
        for (var index = 0; index < input.Length; index++)
        {
            var access = input[index];
            if (!streetIndex.TryGetValue(access.StreetId, out var street))
                throw new ArgumentException($"Access {access.AccessId} has a street missing from the shard", nameof(accesses));
            if (access.AccessId is <= 0 or > int.MaxValue || !ids.Add(access.AccessId))
                throw new ArgumentException($"Access {access.AccessId} has an unusable or duplicate id", nameof(accesses));
            if (access.CivicNumber is < 0 or > P.MaximumCivicNumber || access.Method > 15)
                throw new ArgumentException($"Access {access.AccessId} has an unusable number or method", nameof(accesses));
            byte flags = (byte)(access.Method << P.MethodShift);
            int latitude = 0, longitude = 0;
            if (access is { LatitudeE7: { } y, LongitudeE7: { } x })
            {
                if (y is < -900_000_000 or > 900_000_000 || x is < -1_800_000_000 or > 1_800_000_000)
                    throw new ArgumentException($"Access {access.AccessId} has an invalid point", nameof(accesses));
                (latitude, longitude) = (y, x);
                flags |= P.HasPoint;
                if (access.Precise) flags |= P.Precise;
            }
            else if (access.LatitudeE7.HasValue || access.LongitudeE7.HasValue || access.Precise)
                throw new ArgumentException($"Access {access.AccessId} has half a point or a precise flag without one", nameof(accesses));
            rows[index] = new Row(street, access.CivicNumber, access.Exponent.Length == 0 ? 0 : exponentIndex[access.Exponent],
                (uint)access.AccessId, latitude, longitude, flags);
        }
        Array.Sort(rows, (left, right) =>
        {
            var order = left.Street.CompareTo(right.Street);
            if (order == 0) order = left.Civic.CompareTo(right.Civic);
            if (order == 0) order = left.Exponent.CompareTo(right.Exponent);
            return order != 0 ? order : left.Id.CompareTo(right.Id);
        });

        var exponentBytes = exponents.Sum(entry => (long)entry.Raw.Length + entry.Key.Length);
        var (offsets, length) = P.Layout(shard.Content.Length, streetCount, rows.Length, exponents.Count, exponentBytes);
        if (length > int.MaxValue) throw new ArgumentException("Pack too large", nameof(accesses));
        var content = new byte[length];
        var span = content.AsSpan();

        P.Magic.CopyTo(span);
        WriteInt(span, P.VersionAt, area.IsForeign ? P.ForeignFormatVersion : P.FormatVersion);
        WriteInt(span, P.HeaderSizeAt, P.HeaderSize);
        WriteInt(span, P.RegionAt, regionCode);
        BinaryPrimitives.WriteInt64LittleEndian(span[P.GenerationAt..], generation);
        WriteInt(span, P.SnapshotAt, snapshot.Year * 10_000 + snapshot.Month * 100 + snapshot.Day);
        span[P.AreaTypeAt] = area.Type;
        if (area.Province is { } province)
        {
            span[P.AreaProvinceAt] = (byte)province[0];
            span[P.AreaProvinceAt + 1] = (byte)province[1];
        }
        if (area.IsForeign)
        {
            Encoding.ASCII.GetBytes(area.Country!).CopyTo(span[P.CountryAt..]);
            span[P.AreaCodeLengthAt] = (byte)area.Code!.Length;
            Encoding.ASCII.GetBytes(area.Code).CopyTo(span[P.AreaCodeAt..]);
        }
        WriteInt(span, P.StreetCountAt, streetCount);
        WriteInt(span, P.AccessCountAt, rows.Length);
        WriteInt(span, P.ExponentCountAt, exponents.Count);
        WriteInt(span, P.ExponentBytesAt, (int)exponentBytes);
        WriteInt(span, P.ShardLengthAt, shard.Content.Length);
        for (var index = 0; index < P.SectionCount; index++)
            BinaryPrimitives.WriteInt64LittleEndian(span[(P.OffsetsAt + 8 * index)..], offsets[index]);
        BinaryPrimitives.WriteInt64LittleEndian(span[P.TotalLengthAt..], length);
        shard.Sha256.CopyTo(span[P.ShardSha256At..]);

        shard.Content.CopyTo(span[(int)offsets[P.Shard]..]);
        var row = 0;
        for (var street = 0; street <= streetCount; street++)
        {
            while (row < rows.Length && rows[row].Street < street) row++;
            WriteInt(span, (int)offsets[P.FirstAccess] + 4 * street, row);
        }
        for (var index = 0; index < rows.Length; index++)
        {
            var current = rows[index];
            WriteInt(span, (int)offsets[P.Latitude] + 4 * index, current.Latitude);
            WriteInt(span, (int)offsets[P.Longitude] + 4 * index, current.Longitude);
            BinaryPrimitives.WriteUInt32LittleEndian(span[((int)offsets[P.AccessId] + 4 * index)..], current.Id);
            BinaryPrimitives.WriteUInt16LittleEndian(span[((int)offsets[P.CivicNumber] + 2 * index)..], (ushort)current.Civic);
            BinaryPrimitives.WriteUInt16LittleEndian(span[((int)offsets[P.Exponent] + 2 * index)..], (ushort)current.Exponent);
            span[(int)offsets[P.AccessFlags] + index] = current.Flags;
        }
        var textAt = 0;
        for (var index = 0; index < exponents.Count; index++)
        {
            var (raw, key) = exponents[index];
            var entry = span.Slice((int)offsets[P.ExponentTable] + P.ExponentEntrySize * index, P.ExponentEntrySize);
            WriteInt(entry, 0, textAt);
            entry[4] = (byte)raw.Length;
            entry[5] = (byte)key.Length;
            raw.CopyTo(span[((int)offsets[P.ExponentText] + textAt)..]);
            key.CopyTo(span[((int)offsets[P.ExponentText] + textAt + raw.Length)..]);
            textAt += raw.Length + key.Length;
        }
        return new CivicShardImage(content, SHA256.HashData(content));
    }

    public static string ExponentKey(string raw)
    {
        var normalized = CivicAddressMatch.NormalizeCivicNumber($"1/{raw}");
        if (normalized.Length < 2 || normalized[0] != '1' || char.IsAsciiDigit(normalized[1]))
            throw new ArgumentException("Unusable exponent", nameof(raw));
        return normalized[1..];
    }

    private static byte[] Utf8(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length is > 0 and <= P.MaximumExponentBytes ? bytes : throw new ArgumentException("Unusable exponent length", nameof(text));
    }

    private static void WriteInt(Span<byte> target, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(target[at..], value);
}
