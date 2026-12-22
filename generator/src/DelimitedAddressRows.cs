using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace CivicPacks.Foreign;

internal static class DelimitedAddressRows
{
    public static IEnumerable<ForeignAccessRow> Read(Stream csv, ForeignSourceDescriptor descriptor, ForeignStreetCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        var format = descriptor.Format;
        if (format.Kind != "delimited") throw new ArgumentException("Descriptor of another reader", nameof(descriptor));
        if (catalog.Country != descriptor.Country) throw new ArgumentException("Catalog of another country", nameof(catalog));
        using var parser = new TextFieldParser(csv, Encoding.UTF8, detectEncoding: true) { TrimWhiteSpace = true, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(format.Delimiter);
        var layout = new Layout(parser.ReadFields() ?? throw new InvalidDataException("Empty " + descriptor.Dataset + " table"), descriptor);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        while (parser.ReadFields() is { } row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Length == 0 || (row.Length == 1 && row[0].Length == 0)) continue;
            if (Access(row, layout, descriptor, catalog, seen) is { } access) yield return access;
        }
    }

    private static ForeignAccessRow? Access(string[] row, Layout at, ForeignSourceDescriptor descriptor, ForeignStreetCatalog catalog,
        HashSet<string> seen)
    {
        var format = descriptor.Format;
        if (row.Length < at.Width) throw new InvalidDataException($"Invalid {descriptor.Dataset} record");
        var municipalityCode = row[at.Code];
        if (municipalityCode.Length < format.AreaPrefixLength || municipalityCode.Length > 12)
            throw new InvalidDataException($"Invalid {descriptor.Dataset} municipality code");
        if (!ForeignCivicRules.TryCivicNumber(row[at.Number], out var civic)) return null;
        var exponent = at.Exponent < 0 ? "" : ForeignCivicRules.Exponent(row[at.Exponent]);
        var name = row[at.Street];
        if (exponent is null || !ForeignCivicRules.IsStreetName(name)) return null;
        if (row[at.Id].Length is 0 or > 64 || row[at.Municipality].Length is 0 or > 200)
            throw new InvalidDataException($"Invalid {descriptor.Dataset} record");
        if (!seen.Add(row[at.Id])) return null;

        var country = descriptor.Country;
        var area = municipalityCode[..format.AreaPrefixLength];
        var region = Region(area, descriptor);
        var place = at.Locality < 0 || row[at.Locality].Length == 0 ? null : row[at.Locality];
        var streetId = catalog.Id(new ForeignStreet(country, area, municipalityCode, row[at.Municipality], name, place));
        var point = Point(row, at, format);
        var precise = point.HasValue && format.PreciseWhen is { } rule && rule.Values.Contains(row[at.Precise], StringComparer.Ordinal);
        catalog.Counts[municipalityCode] = catalog.Counts.GetValueOrDefault(municipalityCode) + 1;
        return new ForeignAccessRow(country, region, area, ForeignCivicRules.AccessId(country, row[at.Id]), streetId, municipalityCode,
            civic, exponent, point?.Latitude, point?.Longitude, precise, PostalCode(row, at, format));
    }

    private static int Region(string area, ForeignSourceDescriptor descriptor)
    {
        var region = 0;
        if (descriptor.Format.RegionIsArea && !int.TryParse(area, NumberStyles.None, CultureInfo.InvariantCulture, out region))
            throw new InvalidDataException($"{descriptor.Dataset} area {area} is not a number");
        return region;
    }

    private static (int Latitude, int Longitude)? Point(string[] row, Layout at, ForeignSourceDescriptor.FormatRule format)
    {
        if (at.X < 0 || !double.TryParse(row[at.X], NumberStyles.Float, at.Culture, out var easting) ||
            !double.TryParse(row[at.Y], NumberStyles.Float, at.Culture, out var northing) ||
            !double.IsFinite(easting) || !double.IsFinite(northing)) return null;
        var (latitude, longitude) = TransverseMercator.ToWgs84(format.Crs, easting, northing);
        return ForeignCivicRules.Point(latitude, longitude, at.Box);
    }

    private static string? PostalCode(string[] row, Layout at, ForeignSourceDescriptor.FormatRule format) =>
        at.Postal >= 0 && format.PostalLength > 0 && row[at.Postal].Length == format.PostalLength &&
        row[at.Postal].All(char.IsAsciiDigit) ? row[at.Postal] : null;

    private sealed class Layout
    {
        public Layout(string[] fields, ForeignSourceDescriptor descriptor)
        {
            var format = descriptor.Format;
            var header = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (field, position) in fields.Select((field, position) => (field, position))) header.TryAdd(field.TrimStart('\uFEFF'), position);
            int Column(string name) => header.TryGetValue(name, out var index) ? index : throw new InvalidDataException($"{descriptor.Dataset} table has no column {name}");
            int Optional(string name) => name.Length == 0 ? -1 : Column(name);
            var columns = format.Columns;
            (Id, Street, Number, Code) = (Column(columns.Id), Column(columns.Street), Column(columns.Number), Column(columns.MunicipalityCode));
            (Municipality, Exponent, Locality) = (Column(columns.MunicipalityName), Optional(columns.Exponent), Optional(columns.Locality));
            (Postal, X, Y) = (Optional(columns.Postal), Optional(columns.X), Optional(columns.Y));
            Precise = format.PreciseWhen is null ? -1 : Column(format.PreciseWhen.Column);
            Width = new[] { Id, Street, Number, Code, Municipality, Exponent, Locality, Postal, X, Y, Precise }.Max() + 1;
            Box = new ForeignCivicRules.Box(format.Box[0], format.Box[1], format.Box[2], format.Box[3]);
            Culture = format.DecimalComma ? CultureInfo.GetCultureInfo("fr-FR") : CultureInfo.InvariantCulture;
        }

        public readonly int Id, Street, Number, Exponent;
        public readonly int Code, Municipality, Locality, Postal;
        public readonly int X, Y, Precise, Width;
        public ForeignCivicRules.Box Box { get; }
        public CultureInfo Culture { get; }
    }
}
