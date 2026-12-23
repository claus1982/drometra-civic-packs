using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CivicPacks.Foreign;

public sealed record ForeignSourceDescriptor
{
    public int Schema { get; init; }

    public string Country { get; init; } = "";

    public string Tier { get; init; } = "";

    public string Dataset { get; init; } = "";

    public string Attribution { get; init; } = "";

    public string LicenseUrl { get; init; } = "";

    public string License { get; init; } = "";

    public RedistributionProof Redistribution { get; init; } = new();

    public FetchRule Fetch { get; init; } = new();

    public int ExpiryMonths { get; init; } = 3;

    public FormatRule Format { get; init; } = new();

    internal ForeignCivicSource ToSource() => new(Dataset, Attribution, LicenseUrl);

    internal ForeignCivicSource ToSource(DateOnly snapshot) =>
        ToSource() with { Attribution = Attribution.Replace("{snapshotDate}", snapshot.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture)) };

    public sealed record RedistributionProof
    {
        public string Evidence { get; init; } = "";
        public string VerifiedOn { get; init; } = "";
    }

    public sealed record FetchRule
    {
        public string Kind { get; init; } = "";

        public string Url { get; init; } = "";

        public string Probe { get; init; } = "";

        public int CadenceDays { get; init; }

        public double MaxCountDrop { get; init; } = 0.02;
    }

    public sealed record FormatRule
    {
        public string Kind { get; init; } = "";

        public string Adapter { get; init; } = "";

        public string Delimiter { get; init; } = ";";

        public string ArchiveEntrySuffix { get; init; } = ".csv";

        public bool DecimalComma { get; init; }

        public string Crs { get; init; } = "EPSG:4326";

        public double[] Box { get; init; } = [];

        public ColumnMap Columns { get; init; } = new();

        public bool MunicipalityTable { get; init; }

        public string MunicipalityTableKey { get; init; } = "";

        public PrepareRule? Prepare { get; init; }

        public bool MergeSameAddress { get; init; }

        public int AreaPrefixLength { get; init; }

        public bool RegionIsArea { get; init; }

        public int PostalLength { get; init; }

        public bool PostalLetters { get; init; }

        public bool Extras { get; init; }

        public PreciseRule? PreciseWhen { get; init; }
    }

    public sealed record ColumnMap
    {
        public string Id { get; init; } = "";
        public string Street { get; init; } = "";
        public string StreetAlternative { get; init; } = "";
        public string Number { get; init; } = "";
        public string Exponent { get; init; } = "";
        public string MunicipalityCode { get; init; } = "";
        public string MunicipalityName { get; init; } = "";
        public string Locality { get; init; } = "";
        public string Postal { get; init; } = "";
        public string X { get; init; } = "";
        public string Y { get; init; } = "";
        public string Crs { get; init; } = "";
    }

    public sealed record PrepareRule
    {
        public string Kind { get; init; } = "";

        public string Sql { get; init; } = "";

        public string GeometryColumn { get; init; } = "";

        public Dictionary<string, string> Tables { get; init; } = [];
    }

    public sealed record PreciseRule
    {
        public string Column { get; init; } = "";
        public string[] Values { get; init; } = [];
    }

    public const int CurrentSchema = 1;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ForeignSourceDescriptor Parse(ReadOnlySpan<byte> utf8)
    {
        ForeignSourceDescriptor? descriptor;
        try { descriptor = JsonSerializer.Deserialize<ForeignSourceDescriptor>(utf8, Json); }
        catch (JsonException failure) { throw new InvalidDataException("Invalid source descriptor: " + failure.Message, failure); }
        if (descriptor is null) throw new InvalidDataException("Empty source descriptor");
        descriptor.Validate();
        return descriptor;
    }

    private static void Need(bool ok, string what)
    {
        if (!ok) throw new InvalidDataException("Invalid source descriptor: " + what);
    }

    private void Validate()
    {
        ValidateIdentity();
        ValidateFetch();
        Need(Format.Kind is "delimited" or "adapter", "format.kind");
        if (Format.Kind == "adapter") Need(Format.Adapter is "ban" or "ruian" or "prg" or "cartociudad", "format.adapter");
        else ValidateDelimited();
    }

    private void ValidateIdentity()
    {
        Need(Schema is >= 1 and <= CurrentSchema, "schema " + Schema + " is not supported");
        Need(Country.Length == 2 && Country.All(char.IsAsciiLetterUpper), "country must be two upper-case letters");
        Need(Tier is "official" or "open-fallback", "tier must be official or open-fallback");
        Need(Dataset.Length is > 0 and <= 80, "dataset");
        Need(Attribution.Length is > 0 and <= 400, "attribution");
        Need(Uri.TryCreate(LicenseUrl, UriKind.Absolute, out var license) && license.Scheme == Uri.UriSchemeHttps, "licenseUrl must be https");
        Need(License.Length > 0, "license");
        Need(Redistribution.Evidence.StartsWith("https://", StringComparison.Ordinal) &&
            DateOnly.TryParseExact(Redistribution.VerifiedOn, "yyyy-MM-dd", out _), "redistribution needs https evidence and a verifiedOn date");
        Need(ExpiryMonths is >= 1 and <= 12, "expiryMonths 1-12");
    }

    private void ValidateFetch()
    {
        Need(Fetch.Kind is "http" or "manual" or "none", "fetch.kind");
        if (Fetch.Kind == "http")
        {
            Need(Uri.TryCreate(Fetch.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps, "fetch.url must be https");
            Need(Fetch.Probe is "last-modified" or "etag" or "content-length", "fetch.probe");
        }
        Need(Fetch.CadenceDays is >= 1 and <= 400, "fetch.cadenceDays 1-400");
        Need(Fetch.MaxCountDrop is > 0 and <= 0.5, "fetch.maxCountDrop (0, 0.5]");
    }

    private void ValidateMunicipalities()
    {
        if (Format.MunicipalityTable)
        {
            Need(Format.AreaPrefixLength == 0, "format.areaPrefixLength is replaced by format.municipalityTable");
            return;
        }
        Need(Format.AreaPrefixLength > 0, "format.areaPrefixLength");
        Need(Format.Columns.MunicipalityName.Length > 0, "format.columns.municipalityName or format.municipalityTable");
        Need(Format.MunicipalityTableKey.Length == 0, "format.municipalityTableKey needs format.municipalityTable");
    }

    private void ValidatePrepare()
    {
        if (Format.Prepare is not { } prepare) return;
        Need(!prepare.Sql.Contains(';') && prepare.Sql.TrimStart().StartsWith("select", StringComparison.OrdinalIgnoreCase), "format.prepare.sql is one SELECT");
        Need(prepare.Kind == "geopackage" && prepare.GeometryColumn.Length > 0 || prepare.Kind == "tables" && prepare.Tables.Count > 0,
            "format.prepare = geopackage with a geometry column, or tables with their entries");
    }

    private void ValidateDelimited()
    {
        Need(Format.Delimiter.Length == 1, "format.delimiter is one character");
        Need(Format.Box.Length == 4 && Format.Box[0] < Format.Box[1] && Format.Box[2] < Format.Box[3] &&
            Format.Box[0] >= -90 && Format.Box[1] <= 90 && Format.Box[2] >= -180 && Format.Box[3] <= 180, "format.box = [south, north, west, east]");
        Need(TransverseMercator.Supports(Format.Crs), "format.crs " + Format.Crs + " is not supported");
        var columns = Format.Columns;
        Need(columns.Id.Length > 0 && columns.Street.Length > 0 && columns.Number.Length > 0 && columns.MunicipalityCode.Length > 0,
            "format.columns needs id, street, number, municipalityCode");
        ValidateMunicipalities();
        ValidatePrepare();
        Need((columns.X.Length == 0) == (columns.Y.Length == 0), "format.columns x and y come together");
        Need(Format.PostalLength is >= 0 and <= 10, "format.postalLength");
        Need(Format.PostalLength == 0 || columns.Postal.Length > 0, "format.postalLength needs columns.postal");
        Need(Format.PreciseWhen is null || (Format.PreciseWhen.Column.Length > 0 && Format.PreciseWhen.Values.Length > 0), "format.preciseWhen");
    }
}

public static class ForeignSourceRegistry
{
    private const string Prefix = "CivicPacks.Sources.";

    private static readonly Lazy<IReadOnlyDictionary<string, ForeignSourceDescriptor>> All = new(Load);

    public static IReadOnlyDictionary<string, ForeignSourceDescriptor> Countries => All.Value;

    public static bool TryGet(string country, out ForeignSourceDescriptor descriptor) => Countries.TryGetValue(country, out descriptor!);

    private static IReadOnlyDictionary<string, ForeignSourceDescriptor> Load()
    {
        var assembly = typeof(ForeignSourceRegistry).Assembly;
        var map = new Dictionary<string, ForeignSourceDescriptor>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) &&
                     name.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var descriptor = ForeignSourceDescriptor.Parse(buffer.ToArray());
            if (!name.Equals(Prefix + descriptor.Country.ToLowerInvariant() + ".json", StringComparison.Ordinal))
                throw new InvalidDataException($"{name} describes {descriptor.Country}: the file is named after its country");
            map.Add(descriptor.Country, descriptor);
        }
        return map;
    }
}
