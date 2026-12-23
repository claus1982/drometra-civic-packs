using System.Globalization;
using System.Security.Cryptography;
using CivicPacks.Format;

namespace CivicPacks.Foreign;

internal sealed record ForeignCivicPackOutput(string Country, int Region, string Area, long Generation, DateOnly Snapshot,
    CivicShardImage Pack, int Municipalities, int Streets, int Accesses, int AccessesWithPoint)
{
    public byte[]? Extras { get; init; }
}

internal static class ForeignCivicPackGenerator
{
    public static string MunicipalityCode(string country, string code)
    {
        if (country == BanArchiveRows.Country && code.Length == 5 && code[0] == '2' && code[1] is 'A' or 'B')
        {
            var number = int.Parse(code.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture);
            return (20_000 + (code[1] == 'B' ? 500 : 0) + number).ToString(CultureInfo.InvariantCulture);
        }
        if (code.Length is 0 or > 9 || !code.All(char.IsAsciiDigit) || code.All(digit => digit == '0'))
            throw new InvalidDataException("Unusable municipality code");
        return code;
    }

    public static IReadOnlyList<ForeignCivicPackOutput> Generate(string country, DateOnly snapshot, IReadOnlyList<ForeignAccessRow> rows,
        ForeignStreetCatalog catalog, int coordinateStepE7 = CivicPackCommand.PublishedCoordinateStepE7)
    {
        if (catalog.Country != country || rows.Any(row => row.Country != country))
            throw new ArgumentException("Rows of another country", nameof(rows));
        return rows.GroupBy(row => row.Area, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var area = group.ToList();
                var pack = GenerateArea(country, snapshot, group.Key, area, catalog, coordinateStepE7);
                return catalog.WantsExtras ? pack with { Extras = ForeignCivicExtras.Of(pack.Pack, area, catalog) } : pack;
            }).ToList();
    }

    private static ForeignCivicPackOutput GenerateArea(string country, DateOnly snapshot, string area, List<ForeignAccessRow> rows,
        ForeignStreetCatalog catalog, int coordinateStepE7)
    {
        var areaCode = area.ToUpperInvariant();
        if (!CivicPackArea.IsValidForeign(country, areaCode)) throw new InvalidDataException("Unusable area code");
        var regions = rows.Select(row => row.RegionCode).Distinct().ToArray();
        if (regions.Length != 1 || regions[0] < 0) throw new InvalidDataException("An area must belong to one region");
        var region = regions[0];
        var ids = new HashSet<long>();
        foreach (var row in rows)
            if (!ids.Add(row.AccessId)) throw new InvalidDataException("Duplicate civic access identifier");
        rows = rows.Where(row => row.CivicNumber is > 0 and <= CivicPackFormat.MaximumCivicNumber).ToList();
        if (rows.Count == 0) throw new InvalidDataException("No numbered access in the area");

        int? Grid(int? e7) => e7 is { } value && coordinateStepE7 > 1
            ? (int)(Math.Round(value / (double)coordinateStepE7, MidpointRounding.AwayFromZero) * coordinateStepE7)
            : e7;
        var streetIds = rows.Select(row => row.StreetId).Distinct().Select(id => (Id: id, Street: catalog.Streets[id]))
            .OrderBy(item => item.Street.Municipality, StringComparer.Ordinal).ThenBy(item => item.Street.Name, StringComparer.Ordinal)
            .ThenBy(item => item.Street.Locality ?? "", StringComparer.Ordinal).Select((item, index) => (item.Id, Local: index + 1))
            .ToDictionary(item => item.Id, item => item.Local);
        var streetOf = streetIds.ToDictionary(pair => pair.Value, pair => catalog.Streets[pair.Key]);
        rows = rows.Select(row => row with { StreetId = streetIds[row.StreetId] }).ToList();
        var kept = FilterPoints(rows);
        var generation = (long)(snapshot.Year * 10_000 + snapshot.Month * 100 + snapshot.Day);

        kept.Sort((left, right) =>
        {
            var order = left.StreetId.CompareTo(right.StreetId);
            if (order == 0) order = left.CivicNumber.CompareTo(right.CivicNumber);
            if (order == 0) order = string.CompareOrdinal(left.Exponent, right.Exponent);
            return order != 0 ? order : left.AccessId.CompareTo(right.AccessId);
        });
        var numbered = kept.Select((row, index) => row with { AccessId = index + 1 }).ToList();

        var boxes = new Dictionary<string, (int South, int West, int North, int East)>(StringComparer.Ordinal);
        foreach (var row in numbered)
        {
            if (row is not { LatitudeE7: { } y, LongitudeE7: { } x }) continue;
            boxes[row.Municipality] = boxes.TryGetValue(row.Municipality, out var box)
                ? (Math.Min(box.South, y), Math.Min(box.West, x), Math.Max(box.North, y), Math.Max(box.East, x))
                : (y, x, y, x);
        }
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in numbered) names.TryAdd(row.Municipality, streetOf[row.StreetId].MunicipalityName);
        var towns = names.Select(pair =>
        {
            var box = boxes.GetValueOrDefault(pair.Key);
            return new CivicShardMunicipalityInput(MunicipalityCode(country, pair.Key), pair.Value, catalog.SecondName(pair.Key, pair.Value), country,
                box.South / CivicShardFormat.CoordinateScale, box.West / CivicShardFormat.CoordinateScale,
                box.North / CivicShardFormat.CoordinateScale, box.East / CivicShardFormat.CoordinateScale);
        }).ToArray();

        var representatives = new Dictionary<int, ForeignAccessRow>();
        foreach (var row in numbered)
        {
            if (row.LatitudeE7 is null) continue;
            if (!representatives.TryGetValue(row.StreetId, out var best) || CompareRepresentative(row, best) < 0)
                representatives[row.StreetId] = row;
        }
        var roads = numbered.Select(row => row.StreetId).Distinct().Select(id =>
        {
            var street = streetOf[id];
            CivicShardAccess? representative = representatives.TryGetValue(id, out var rep)
                ? new CivicShardAccess(rep.AccessId, rep.LatitudeE7!.Value / CivicShardFormat.CoordinateScale,
                    rep.LongitudeE7!.Value / CivicShardFormat.CoordinateScale)
                : null;
            return new CivicShardStreetInput(id, MunicipalityCode(country, street.Municipality), street.Name, street.Locality,
                representative, Retired: false);
        }).ToArray();

        var shard = CivicShardBuilder.Build(region, generation, towns, roads, nationalCodes: true);
        var pack = CivicPackBuilder.Build(region, generation, snapshot, CivicPackArea.OfForeignArea(country, areaCode), shard,
            numbered.Select(row => new CivicPackAccessInput(row.StreetId, row.AccessId, row.CivicNumber, row.Exponent,
                Grid(row.LatitudeE7), Grid(row.LongitudeE7), row.Precise, 0)));
        return new ForeignCivicPackOutput(country, region, areaCode, generation, snapshot, pack, towns.Length, roads.Length,
            numbered.Count, numbered.Count(row => row.LatitudeE7.HasValue));
    }

    internal static string? AlternateName(string country, string name)
    {
        if (country != BanArchiveRows.Country) return null;
        var match = System.Text.RegularExpressions.Regex.Match(name, @"\A(Paris|Lyon|Marseille) \d{1,2}(er|e) Arrondissement\z");
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static List<ForeignAccessRow> FilterPoints(IReadOnlyList<ForeignAccessRow> rows)
    {
        var centres = rows.Where(row => row.LatitudeE7.HasValue).GroupBy(row => row.Municipality, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (Latitude: LowerMedian(group.Select(row => row.LatitudeE7!.Value)),
                Longitude: LowerMedian(group.Select(row => row.LongitudeE7!.Value))), StringComparer.Ordinal);
        return rows.Select(row =>
        {
            if (row is not { LatitudeE7: { } y, LongitudeE7: { } x }) return row;
            var centre = centres[row.Municipality];
            return Math.Abs((long)y - centre.Latitude) > 5_000_000 || Math.Abs((long)x - centre.Longitude) > 7_000_000
                ? row with { LatitudeE7 = null, LongitudeE7 = null, Precise = false }
                : row;
        }).ToList();
    }

    private static int LowerMedian(IEnumerable<int> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[(sorted.Length + 1) / 2 - 1];
    }

    private static int CompareRepresentative(ForeignAccessRow left, ForeignAccessRow right)
    {
        var order = left.CivicNumber.CompareTo(right.CivicNumber);
        if (order == 0) order = (left.Exponent.Length == 0).CompareTo(right.Exponent.Length == 0) * -1;
        if (order == 0) order = string.CompareOrdinal(left.Exponent, right.Exponent);
        return order != 0 ? order : left.AccessId.CompareTo(right.AccessId);
    }

    public static string ObjectName(ForeignCivicPackOutput pack) =>
        $"civic-{pack.Country.ToLowerInvariant()}-{pack.Area.ToLowerInvariant()}-{pack.Generation}-{Convert.ToHexStringLower(pack.Pack.Sha256)[..16]}.pack.dbr";

    public static string Hex(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
