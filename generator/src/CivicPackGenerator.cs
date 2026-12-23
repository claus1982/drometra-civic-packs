using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CivicPacks.Format;

internal sealed record CivicPackOutput(int Region, CivicPackArea Area, long Generation, DateOnly Snapshot, CivicShardImage Shard,
    CivicShardImage Pack, int Municipalities, int Streets, int Accesses, int AccessesWithPoint);

public sealed record CivicPackManifestEntry(
    string AreaType, string AreaCode, int RegionCode, long Generation, int FormatVersion, string SourceSnapshot, string SourceSha256,
    string ObjectPath, string Encoding, long DownloadBytes, long InstalledBytes, string Sha256Download, string Sha256Installed,
    int MunicipalityCount, int StreetCount, int AccessCount, int AccessWithPointCount);

public sealed record CivicPackManifest(
    int SchemaVersion, string PublishedAt, string ExpiresAt, string SourceDataset, string Attribution, string LicenseUrl,
    IReadOnlyList<CivicPackManifestEntry> Packs)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CivicMunicipalityIndexEntry? Municipalities { get; init; }
}

internal static class CivicPackGenerator
{
    public const string Attribution =
        "Contiene dati dell'Archivio Nazionale dei Numeri Civici delle Strade Urbane (ANNCSU), Agenzia delle Entrate e Istat, CC BY 4.0, e l'elenco dei comuni Istat.";

    public const string LicenseUrl = "https://creativecommons.org/licenses/by/4.0/";

    public static DateOnly ExpiresOn(DateOnly snapshot) => snapshot.AddMonths(2);

    public static (string Sha256, IReadOnlyList<CivicPackOutput> Packs) FromArchive(string path, bool provinces, CancellationToken cancellationToken = default,
        int coordinateStepE7 = 1)
    {
        using var input = File.OpenRead(path);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(input));
        using var archive = new AnncsuRegionalFile(input);
        var (region, snapshot) = archive.Metadata;
        var streets = new Dictionary<int, AnncsuStreet>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var offered = new Dictionary<string, int>(StringComparer.Ordinal);
        List<AnncsuAccessRow> rows;
        using (var stream = archive.Csv.Open()) rows = AnncsuArchiveRows.Read(stream, region, streets, counts, cancellationToken, offered).ToList();
        AnncsuArchiveRows.RequireCoverage(offered, counts);

        var packs = new List<CivicPackOutput> { Generate(region, snapshot, CivicPackArea.Region, rows, streets, coordinateStepE7) };
        var regionProvinces = counts.Keys.Select(code => Town(code).Province).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (provinces && regionProvinces.Length > 1)
            foreach (var province in regionProvinces)
                packs.Add(Generate(region, snapshot, CivicPackArea.OfProvince(province), rows, streets, coordinateStepE7));
        return (sha256, packs);
    }

    public static CivicPackOutput Generate(int region, DateOnly snapshot, CivicPackArea area, IReadOnlyList<AnncsuAccessRow> rows,
        IReadOnlyDictionary<int, AnncsuStreet> streets, int coordinateStepE7 = 1)
    {
        if (coordinateStepE7 < 1) throw new ArgumentOutOfRangeException(nameof(coordinateStepE7));
        int? Grid(int? e7) => e7 is { } value && coordinateStepE7 > 1
            ? (int)(Math.Round(value / (double)coordinateStepE7, MidpointRounding.AwayFromZero) * coordinateStepE7)
            : e7;
        var ids = new HashSet<long>();
        foreach (var row in rows)
            if (!ids.Add(row.AccessId)) throw new InvalidDataException("Duplicate civic access identifier");
        if (rows.Count == 0) throw new InvalidDataException("No numbered civic access in ANNCSU archive");

        var kept = FilterPoints(rows);
        var generation = (long)(snapshot.Year * 10_000 + snapshot.Month * 100 + snapshot.Day);
        bool InArea(string municipality) => area.Province is null || Town(municipality).Province == area.Province;

        var boxes = new Dictionary<string, (int South, int West, int North, int East)>(StringComparer.Ordinal);
        foreach (var row in kept)
        {
            if (row is not { LatitudeE7: { } y, LongitudeE7: { } x }) continue;
            boxes[row.Municipality] = boxes.TryGetValue(row.Municipality, out var box)
                ? (Math.Min(box.South, y), Math.Min(box.West, x), Math.Max(box.North, y), Math.Max(box.East, x))
                : (y, x, y, x);
        }
        var towns = kept.Select(row => row.Municipality).Where(InArea).Distinct(StringComparer.Ordinal).Select(code =>
        {
            var town = Town(code);
            var box = boxes.GetValueOrDefault(code);
            return new CivicShardMunicipalityInput(code, town.Name, town.AlternateName, town.Province,
                box.South / CivicShardFormat.CoordinateScale, box.West / CivicShardFormat.CoordinateScale,
                box.North / CivicShardFormat.CoordinateScale, box.East / CivicShardFormat.CoordinateScale);
        }).ToArray();
        if (towns.Length == 0) throw new InvalidDataException("No municipality of the archive is in the requested area");

        var accesses = kept.Where(row => InArea(row.Municipality)).ToArray();
        var representatives = new Dictionary<int, AnncsuAccessRow>();
        foreach (var row in accesses)
        {
            if (row.LatitudeE7 is null) continue;
            if (!representatives.TryGetValue(row.StreetId, out var best) || CompareRepresentative(row, best) < 0)
                representatives[row.StreetId] = row;
        }
        var roads = accesses.Select(row => row.StreetId).Distinct().Select(id =>
        {
            var street = streets[id];
            CivicShardAccess? representative = representatives.TryGetValue(id, out var rep)
                ? new CivicShardAccess(rep.AccessId, rep.LatitudeE7!.Value / CivicShardFormat.CoordinateScale,
                    rep.LongitudeE7!.Value / CivicShardFormat.CoordinateScale)
                : null;
            return new CivicShardStreetInput(id, street.Municipality, street.Name, street.Locality, representative, Retired: false);
        }).ToArray();

        var shard = CivicShardBuilder.Build(region, generation, towns, roads);
        var pack = CivicPackBuilder.Build(region, generation, snapshot, area, shard, accesses.Select(row =>
            new CivicPackAccessInput(row.StreetId, row.AccessId, row.CivicNumber, row.Exponent, Grid(row.LatitudeE7), Grid(row.LongitudeE7), row.Precise, row.Method)));
        return new CivicPackOutput(region, area, generation, snapshot, shard, pack, towns.Length, roads.Length, accesses.Length,
            accesses.Count(row => row.LatitudeE7.HasValue));
    }

    internal static List<AnncsuAccessRow> FilterPoints(IReadOnlyList<AnncsuAccessRow> rows)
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

    private static int CompareRepresentative(AnncsuAccessRow left, AnncsuAccessRow right)
    {
        var order = left.CivicNumber.CompareTo(right.CivicNumber);
        if (order == 0) order = (left.Exponent.Length == 0).CompareTo(right.Exponent.Length == 0) * -1;
        if (order == 0) order = string.CompareOrdinal(left.Exponent, right.Exponent);
        return order != 0 ? order : left.AccessId.CompareTo(right.AccessId);
    }

    private static IstatMunicipality Town(string code) =>
        IstatMunicipalDirectory.TryGet(code, out var town) ? town : throw new InvalidDataException("Unknown municipality");

    public static string ObjectName(CivicPackOutput pack) =>
        $"civic-{AreaCode(pack).ToLowerInvariant()}-{pack.Generation}-{Convert.ToHexStringLower(pack.Pack.Sha256)[..16]}.pack.gz";

    public static string AreaCode(CivicPackOutput pack) =>
        pack.Area.Province ?? pack.Region.ToString("D2", CultureInfo.InvariantCulture);

    public static byte[] Compress(byte[] content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(content);
        return output.ToArray();
    }

    public static CivicPackManifestEntry Entry(CivicPackOutput pack, string sourceSha256, byte[] download, bool compact = false) => new(
        pack.Area.Type == CivicPackFormat.AreaRegion ? "region" : "province", AreaCode(pack), pack.Region, pack.Generation,
        CivicPackFormat.FormatVersion, pack.Snapshot.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), sourceSha256,
        compact ? ObjectName(pack)[..^".pack.gz".Length] + ".pack.dbr" : ObjectName(pack), compact ? CivicPackDeltaCodec.Encoding : "gzip",
        download.LongLength, pack.Pack.Content.LongLength,
        Convert.ToHexStringLower(SHA256.HashData(download)), Convert.ToHexStringLower(pack.Pack.Sha256),
        pack.Municipalities, pack.Streets, pack.Accesses, pack.AccessesWithPoint);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

public static class CivicPackCommand
{
    public const string Option = "--build-civic-pack=";
    private const string OutOption = "--civic-pack-out=";
    public const string ProvinceCatalogOption = "--civic-pack-province-catalog";
    public const string CoordinateStepOption = "--civic-pack-coordinate-step-e7=";
    public const string MunicipalitiesOption = "--civic-pack-municipalities=";
    public const string Manifest = "manifest.json";
    public const string CompactManifest = "manifest-v2.json";
    public const int PublishedCoordinateStepE7 = 100;

    public static bool Handles(string[] args) => args.Values(Option).Count > 0;

    public static void Run(string[] args, TextWriter log, TimeProvider clock)
    {
        var archives = args.Values(Option);
        var directory = args.Required(OutOption);
        Directory.CreateDirectory(directory);
        var catalogOfProvinces = args.Has(ProvinceCatalogOption);
        var provinces = catalogOfProvinces || args.Has("--civic-pack-provinces");
        var step = args.Value(CoordinateStepOption) is { } asked ? int.Parse(asked, CultureInfo.InvariantCulture) : PublishedCoordinateStepE7;
        var packs = new List<CivicPackOutput>();
        var objects = new List<(CivicPackManifestEntry Entry, byte[] Download)>();
        var compactObjects = new List<(CivicPackManifestEntry Entry, byte[] Download)>();
        foreach (var archive in archives)
        {
            var (sha256, built) = CivicPackGenerator.FromArchive(archive, provinces, coordinateStepE7: step);
            if (catalogOfProvinces && built.Any(pack => pack.Area.Type != CivicPackFormat.AreaRegion))
                built = built.Where(pack => pack.Area.Type != CivicPackFormat.AreaRegion).ToList();
            packs.AddRange(built);
            objects.AddRange(built.Select(pack =>
            {
                var download = CivicPackGenerator.Compress(pack.Pack.Content);
                return (CivicPackGenerator.Entry(pack, sha256, download), download);
            }));
            compactObjects.AddRange(built.Select(pack =>
            {
                var download = CivicPackDeltaCodec.Encode(pack.Pack.Content);
                return (CivicPackGenerator.Entry(pack, sha256, download, compact: true), download);
            }));
        }
        var municipalities = args.Value(MunicipalitiesOption) is { } list ? CivicMunicipalityIndex.FromIstatCsv(File.ReadAllBytes(list)) : null;
        byte[]? municipalityDownload = null;
        CivicMunicipalityIndexEntry? municipalityEntry = null;
        if (municipalities is not null)
        {
            var installed = CivicMunicipalityIndex.Installed(municipalities);
            municipalityDownload = CivicPackGenerator.Compress(installed);
            municipalityEntry = CivicMunicipalityIndex.Entry(installed, municipalityDownload, municipalities, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime));
        }
        var repeated = objects.GroupBy(item => (item.Entry.AreaType, item.Entry.AreaCode)).FirstOrDefault(group => group.Count() > 1);
        if (repeated is not null)
            throw new InvalidOperationException($"{repeated.Key.AreaType} {repeated.Key.AreaCode} comes from more than one archive");
        var files = objects.Concat(compactObjects).Select(item => (item.Entry.ObjectPath, item.Download)).ToList();
        if (municipalityEntry is not null) files.Add((municipalityEntry.ObjectPath, municipalityDownload!));
        foreach (var (name, download) in files) RefuseOtherBytes(directory, name, download);
        if (municipalityEntry is not null)
        {
            var path = Path.Combine(directory, municipalityEntry.ObjectPath);
            if (!File.Exists(path)) WriteNew(path, municipalityDownload!);
            log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{municipalityEntry.ObjectPath}: {municipalityEntry.MunicipalityCount} municipalities, {municipalityEntry.NameCount} names, {CivicMunicipalityIndex.Homonyms(municipalities!).Count} shared names, download {municipalityEntry.DownloadBytes} B"));
        }
        foreach (var (entry, download) in objects.Concat(compactObjects))
        {
            var path = Path.Combine(directory, entry.ObjectPath);
            if (!File.Exists(path)) WriteNew(path, download);
            log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{entry.ObjectPath}: {entry.MunicipalityCount} municipalities, {entry.StreetCount} streets, {entry.AccessCount} accesses ({entry.AccessWithPointCount} with point), installed {entry.InstalledBytes} B, download {entry.DownloadBytes} B"));
        }
        var snapshot = packs.Min(pack => pack.Snapshot);
        CivicPackManifest Catalog(IEnumerable<(CivicPackManifestEntry Entry, byte[] Download)> items) => new(1,
            clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            CivicPackGenerator.ExpiresOn(snapshot).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "ANNCSU",
            CivicPackGenerator.Attribution, CivicPackGenerator.LicenseUrl, items.Select(item => item.Entry).ToList());
        WriteAtomically(Path.Combine(directory, Manifest), JsonSerializer.SerializeToUtf8Bytes(Catalog(objects), CivicPackGenerator.Json));
        WriteAtomically(Path.Combine(directory, CompactManifest), JsonSerializer.SerializeToUtf8Bytes(Catalog(compactObjects) with { Municipalities = municipalityEntry }, CivicPackGenerator.Json));
    }

    private static void WriteAtomically(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    internal static void RefuseOtherBytes(string directory, string name, byte[] content)
    {
        var path = Path.Combine(directory, name);
        if (File.Exists(path) && !File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
            throw new InvalidOperationException($"{name} already exists with other bytes; published objects are immutable");
    }

    internal static void WriteNew(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: false);
    }
}
