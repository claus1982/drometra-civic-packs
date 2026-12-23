using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CivicPacks.Format;

namespace CivicPacks.Foreign;

public sealed record ForeignCivicPackEntry(
    string Country, string AreaType, string AreaCode, string AreaName, int RegionCode, string RegionName, long Generation, int FormatVersion,
    string SourceSnapshot, string SourceSha256, string ObjectPath, string ReleaseTag, string Encoding, long DownloadBytes, long InstalledBytes,
    string Sha256Download, string Sha256Installed, int MunicipalityCount, int StreetCount, int AccessCount, int AccessWithPointCount,
    string SourceDataset, string Attribution, string LicenseUrl, string ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ForeignCivicExtrasEntry? Extras = null);

internal sealed record ForeignCivicSource(string Dataset, string Attribution, string LicenseUrl);

public static class ForeignCivicPackCommand
{
    public const string Option = "--build-foreign-civic-packs=";
    private const string SourceOption = "--foreign-source=";
    private const string SnapshotOption = "--civic-pack-snapshot=";
    private const string NamesOption = "--civic-pack-area-names=";
    private const string OutOption = "--civic-pack-out=";
    private const string HierarchyOption = "--ruian-hierarchy=";
    private const string InstalledCopyOption = "--civic-pack-write-installed";

    public static DateOnly ExpiresOn(DateOnly snapshot, int months = 3) => snapshot.AddMonths(months);

    private const string DescriptorOption = "--foreign-descriptor=";
    private const string MunicipalitiesOption = "--civic-pack-municipalities=";

    internal static IReadOnlyDictionary<string, ForeignCivicSource> Sources =>
        ForeignSourceRegistry.Countries.ToDictionary(item => item.Key, item => item.Value.ToSource(), StringComparer.Ordinal);

    public const string VerifyOption = "--verify-foreign-civic-packs=";

    public static bool Handles(string[] args) =>
        args.Values(Option).Count + args.Values(VerifyOption).Count > 0;

    public static int Verify(string directory, TextWriter log)
    {
        var failures = 0;
        var catalogs = Directory.Exists(directory) ? Directory.GetFiles(directory, "??.json").Order(StringComparer.Ordinal).ToArray() : [];
        if (catalogs.Length == 0)
        {
            log.WriteLine($"FAIL {directory}: no <cc>.json catalog to verify");
            return 1;
        }
        foreach (var catalogPath in catalogs)
        {
            var country = Path.GetFileNameWithoutExtension(catalogPath).ToUpperInvariant();
            List<ForeignCivicPackEntry>? entries;
            try
            {
                entries = JsonSerializer.Deserialize<List<ForeignCivicPackEntry>>(File.ReadAllBytes(catalogPath), CivicPackGenerator.Json);
            }
            catch (JsonException failure)
            {
                failures++;
                log.WriteLine($"FAIL {Path.GetFileName(catalogPath)}: {failure.Message}");
                continue;
            }
            if (entries is null || entries.Count == 0)
            {
                failures++;
                log.WriteLine($"FAIL {Path.GetFileName(catalogPath)}: no entries");
                continue;
            }
            foreach (var entry in entries)
            {
                try
                {
                    if (entry.Country != country || entry.FormatVersion != CivicPackFormat.ForeignFormatVersion || entry.AreaType != "area")
                        throw new InvalidDataException("entry of another country, format or area type");
                    var download = File.ReadAllBytes(Path.Combine(directory, entry.ObjectPath));
                    if (download.LongLength != entry.DownloadBytes || ForeignCivicPackGenerator.Hex(download) != entry.Sha256Download)
                        throw new InvalidDataException("download hash");
                    var installed = CivicPackDeltaCodec.Decode(download);
                    using var reader = CivicPackReader.Load(installed, Convert.FromHexString(entry.Sha256Installed));
                    if (installed.LongLength != entry.InstalledBytes || reader.Country != entry.Country || reader.AreaCode != entry.AreaCode ||
                        reader.RegionCode != entry.RegionCode || reader.Generation != entry.Generation || reader.AccessCount != entry.AccessCount ||
                        reader.Shard.StreetCount != entry.StreetCount || reader.Shard.MunicipalityCount != entry.MunicipalityCount)
                        throw new InvalidDataException("header or counts");
                    CivicExtrasFiles.Verify(entry, directory);
                }
                catch (Exception failure) when (failure is InvalidDataException or IOException or InvalidCivicShardException)
                {
                    failures++;
                    log.WriteLine($"FAIL {entry.ObjectPath}: {failure.Message}");
                }
            }
            log.WriteLine($"{Path.GetFileName(catalogPath)}: {entries.Count} entries checked");
        }
        return failures;
    }

    public static void Run(string[] args, TextWriter log)
    {
        var country = args.Required(Option).ToUpperInvariant();
        var descriptor = Descriptor(args, country);
        var sources = args.Values(SourceOption);
        if (sources.Count == 0) throw new ArgumentException("Missing " + SourceOption);
        var snapshot = DateOnly.ParseExact(args.Required(SnapshotOption), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var source = descriptor.ToSource(snapshot);
        var names = ReadNames(args.Required(NamesOption));
        var directory = args.Required(OutOption);
        Directory.CreateDirectory(directory);
        var releaseTag = $"{country.ToLowerInvariant()}-{snapshot:yyyy-MM-dd}";
        var catalog = new ForeignStreetCatalog(country) { WantsExtras = descriptor.Format.Extras };
        var entries = new List<ForeignCivicPackEntry>();
        using var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var installedCopy = args.Has(InstalledCopyOption);
        void Emit(IReadOnlyList<ForeignAccessRow> rows)
        {
            foreach (var pack in ForeignCivicPackGenerator.Generate(country, snapshot, rows, catalog))
            {
                if (!names.TryGetValue(pack.Area, out var name)) throw new InvalidDataException($"No name for area {pack.Area}");
                using (var check = CivicPackReader.Load(pack.Pack.Content, pack.Pack.Sha256))
                    if (check.Country != country || check.AreaCode != pack.Area) throw new InvalidDataException("Pack header mismatch");
                var download = CivicPackDeltaCodec.Encode(pack.Pack.Content);
                var objectName = ForeignCivicPackGenerator.ObjectName(pack);
                CivicExtrasFiles.Publish(directory, objectName, download);
                if (installedCopy) File.WriteAllBytes(Path.Combine(directory, objectName[..^".dbr".Length]), pack.Pack.Content);
                entries.Add(new ForeignCivicPackEntry(country, "area", pack.Area, name.Area, pack.Region, name.Region, pack.Generation,
                    CivicPackFormat.ForeignFormatVersion, snapshot.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "", objectName,
                    releaseTag, CivicPackDeltaCodec.Encoding, download.LongLength, pack.Pack.Content.LongLength,
                    ForeignCivicPackGenerator.Hex(download), Convert.ToHexStringLower(pack.Pack.Sha256), pack.Municipalities, pack.Streets,
                    pack.Accesses, pack.AccessesWithPoint, source.Dataset, source.Attribution, source.LicenseUrl,
                    ExpiresOn(snapshot, descriptor.ExpiryMonths).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), CivicExtrasFiles.Write(pack, directory, log)));
                log.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{objectName}: {name.Area}, {pack.Municipalities} municipalities, {pack.Streets} streets, {pack.Accesses} accesses ({pack.AccessesWithPoint} with point), installed {pack.Pack.Content.Length} B, download {download.Length} B"));
            }
        }

        foreach (var path in sources) HashFile(sourceHash, path);
        switch (descriptor.Format.Kind == "delimited" ? "delimited" : country)
        {
            case "delimited":
                Emit(DelimitedRows(sources, descriptor, catalog, args));
                break;
            case "FR":
                foreach (var file in sources.SelectMany(path => Directory.Exists(path)
                             ? Directory.GetFiles(path, "adresses-*.csv.gz").Order(StringComparer.Ordinal).ToArray() : [path]))
                {
                    var department = Path.GetFileName(file)["adresses-".Length..^".csv.gz".Length];
                    using var gzip = new CompleteGzipStream(file);
                    Emit(BanArchiveRows.Read(gzip, department, catalog).ToList());
                }
                break;
            case "CZ":
            {
                var hierarchyPath = args.Required(HierarchyOption);
                HashFile(sourceHash, hierarchyPath);
                IReadOnlyDictionary<string, RuianCsvRows.Place> places;
                using (var hierarchy = File.OpenRead(hierarchyPath)) places = RuianCsvRows.ReadHierarchy(hierarchy);
                var rows = new List<ForeignAccessRow>();
                foreach (var path in sources)
                {
                    using var zip = ZipFile.OpenRead(path);
                    foreach (var csv in zip.Entries.Where(entry => entry.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                                 .OrderBy(entry => entry.FullName, StringComparer.Ordinal))
                    {
                        using var stream = csv.Open();
                        rows.AddRange(RuianCsvRows.Read(stream, places, catalog));
                    }
                }
                Emit(rows);
                break;
            }
            case "PL":
                Emit(PrgRows(sources, catalog));
                break;
            case "ES":
                foreach (var archive in sources.SelectMany(path => Directory.Exists(path)
                             ? Directory.GetFiles(path).Where(IsGmlArchive).Order(StringComparer.Ordinal).ToArray() : [path]))
                {
                    var gmlNames = new CartoCiudadNames();
                    foreach (var open in GmlPages(archive)) { using var page = open(); CartoCiudadGmlRows.ReadNames(page, gmlNames); }
                    var provinces = gmlNames.Municipalities.Keys.Select(CartoCiudadGmlRows.ParseMunicipality)
                        .Select(municipality => municipality?.Province ?? throw new InvalidDataException("Invalid CartoCiudad municipality"))
                        .Distinct(StringComparer.Ordinal).ToList();
                    if (provinces.Count != 1) throw new InvalidDataException($"CartoCiudad archive of {provinces.Count} provincias: {archive}");
                    var rows = new List<ForeignAccessRow>();
                    foreach (var open in GmlPages(archive)) { using var page = open(); rows.AddRange(CartoCiudadGmlRows.Read(page, provinces[0], gmlNames, catalog)); }
                    Emit(rows);
                }
                break;
            default:
                throw new ArgumentException("No reader wired for " + country);
        }
        if (entries.Count == 0) throw new InvalidDataException("No pack generated");
        var sha = Convert.ToHexStringLower(sourceHash.GetHashAndReset());
        var final = entries.Select(entry => entry with { SourceSha256 = sha }).OrderBy(entry => entry.AreaCode, StringComparer.Ordinal).ToList();
        var duplicate = final.GroupBy(entry => entry.AreaCode).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new InvalidOperationException($"Area {duplicate.Key} comes from more than one source");
        var catalogPath = Path.Combine(directory, country.ToLowerInvariant() + ".json");
        File.WriteAllBytes(catalogPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(final, CivicPackGenerator.Json));
        File.Move(catalogPath + ".tmp", catalogPath, overwrite: true);
        log.WriteLine($"{final.Count} packs, {final.Sum(entry => (long)entry.AccessCount)} accesses, entries in {catalogPath}");
    }

    private static ForeignSourceDescriptor Descriptor(string[] args, string country)
    {
        var descriptor = args.Value(DescriptorOption) is { } path
            ? ForeignSourceDescriptor.Parse(File.ReadAllBytes(path))
            : ForeignSourceRegistry.TryGet(country, out var shipped) ? shipped : throw new ArgumentException("No foreign register for " + country);
        return descriptor.Country == country ? descriptor : throw new ArgumentException($"Descriptor of {descriptor.Country} given for {country}");
    }

    private static List<ForeignAccessRow> DelimitedRows(IReadOnlyList<string> sources, ForeignSourceDescriptor descriptor, ForeignStreetCatalog catalog,
        string[] args)
    {
        var municipalities = descriptor.Format.MunicipalityTable ? ReadMunicipalities(args.Required(MunicipalitiesOption)) : null;
        var rows = new List<ForeignAccessRow>();
        foreach (var file in sources.SelectMany(path => Directory.Exists(path) ? Directory.GetFiles(path).Order(StringComparer.Ordinal).ToArray() : [path]))
        {
            if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(file);
                var tables = zip.Entries.Where(entry => entry.FullName.EndsWith(descriptor.Format.ArchiveEntrySuffix, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(entry => entry.FullName, StringComparer.Ordinal).ToList();
                if (tables.Count == 0) throw new InvalidDataException("No table in " + file);
                foreach (var table in tables)
                {
                    using var stream = table.Open();
                    rows.AddRange(DelimitedAddressRows.Read(stream, descriptor, catalog, municipalities: municipalities));
                }
                continue;
            }
            using Stream input = file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? new CompleteGzipStream(file) : File.OpenRead(file);
            rows.AddRange(DelimitedAddressRows.Read(input, descriptor, catalog, municipalities: municipalities));
        }
        return descriptor.Format.MergeSameAddress ? ForeignAccessMerge.SameAddress(rows) : rows;
    }

    internal static Dictionary<string, ForeignMunicipality> ReadMunicipalities(string path) =>
        File.ReadLines(path).Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split('\t'))
            .ToDictionary(fields => fields[0],
                fields => fields.Length is 3 or 4 && fields.All(field => field.Length > 0)
                    ? new ForeignMunicipality(fields[1], fields[2], fields.ElementAtOrDefault(3)) : throw new InvalidDataException("Invalid municipality table line " + fields[0]),
                StringComparer.Ordinal);

    private static List<ForeignAccessRow> PrgRows(IReadOnlyList<string> sources, ForeignStreetCatalog catalog)
    {
        var rows = new List<ForeignAccessRow>();
        foreach (var path in sources)
        {
            using var attributes = ZipFile.OpenRead(path);
            using var geometry = ZipFile.OpenRead(path);
            var tables = attributes.Entries.Where(entry => Path.GetFileName(entry.FullName).StartsWith("PRG_PunktyAdresowe", StringComparison.OrdinalIgnoreCase) &&
                    entry.FullName.EndsWith(".dbf", StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.FullName, StringComparer.Ordinal).ToList();
            if (tables.Count == 0) throw new InvalidDataException("No PRG address table in " + path);
            foreach (var table in tables)
            {
                var shape = geometry.GetEntry(table.FullName[..^4] + ".shp") ?? geometry.GetEntry(table.FullName[..^4] + ".SHP")
                    ?? throw new InvalidDataException("PRG table without geometry: " + table.FullName);
                using var dbf = table.Open();
                using var shp = shape.Open();
                rows.AddRange(PrgAddressRows.Read(dbf, shp, null, catalog));
            }
        }
        return rows;
    }

    private static bool IsGmlArchive(string path) =>
        path.EndsWith(".gml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<Func<Stream>> GmlPages(string archive)
    {
        if (!archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            yield return () => File.OpenRead(archive);
            yield break;
        }
        List<string> pages;
        using (var zip = ZipFile.OpenRead(archive))
            pages = zip.Entries.Where(entry => entry.FullName.EndsWith(".gml", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToList();
        if (pages.Count == 0) throw new InvalidDataException("No CartoCiudad page in " + archive);
        foreach (var page in pages)
            yield return () =>
            {
                var zip = ZipFile.OpenRead(archive);
                var buffer = new MemoryStream();
                using (zip) using (var stream = zip.GetEntry(page)!.Open()) stream.CopyTo(buffer);
                buffer.Position = 0;
                return buffer;
            };
    }

    private static void HashFile(IncrementalHash hash, string path)
    {
        foreach (var file in Directory.Exists(path) ? Directory.GetFiles(path).Order(StringComparer.Ordinal).ToArray() : [path])
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file) + "\n"));
            using var stream = File.OpenRead(file);
            var buffer = new byte[1 << 20];
            int read;
            while ((read = stream.Read(buffer)) > 0) hash.AppendData(buffer.AsSpan(0, read));
        }
    }

    private static IReadOnlyDictionary<string, (string Area, string Region)> ReadNames(string path)
    {
        var names = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split('\t');
            if (parts.Length != 3 || parts.Any(part => part.Trim().Length is 0 or > 200)) throw new InvalidDataException("Invalid area names line");
            names.Add(parts[0].Trim().ToUpperInvariant(), (parts[1].Trim(), parts[2].Trim()));
        }
        return names;
    }
}
