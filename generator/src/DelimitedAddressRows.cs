using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace CivicPacks.Foreign;

internal static class DelimitedAddressRows
{
    public static IEnumerable<ForeignAccessRow> Read(Stream csv, ForeignSourceDescriptor descriptor, ForeignStreetCatalog catalog,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<string, ForeignMunicipality>? municipalities = null)
    {
        var format = descriptor.Format;
        if (format.Kind != "delimited") throw new ArgumentException("Descriptor of another reader", nameof(descriptor));
        if (catalog.Country != descriptor.Country) throw new ArgumentException("Catalog of another country", nameof(catalog));
        if (format.MunicipalityTable != (municipalities is not null))
            throw new ArgumentException(descriptor.Dataset + " and its municipality table do not agree", nameof(municipalities));
        using var parser = new TextFieldParser(csv, Encoding.UTF8, detectEncoding: true) { TrimWhiteSpace = true, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(format.Delimiter);
        var layout = new Layout(parser.ReadFields() ?? throw new InvalidDataException("Empty " + descriptor.Dataset + " table"), descriptor);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Filled(parser, cancellationToken))
            if (Access(row, layout, descriptor, catalog, seen, municipalities) is { } access) yield return access;
    }

    private static IEnumerable<string[]> Filled(TextFieldParser parser, CancellationToken cancellationToken)
    {
        while (parser.ReadFields() is { } row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row is not ([] or [""])) yield return row;
        }
    }

    private static ForeignAccessRow? Access(string[] row, Layout at, ForeignSourceDescriptor descriptor, ForeignStreetCatalog catalog,
        HashSet<string> seen, IReadOnlyDictionary<string, ForeignMunicipality>? municipalities)
    {
        var format = descriptor.Format;
        if (row.Length < at.Width) throw new InvalidDataException($"Invalid {descriptor.Dataset} record");
        var municipalityCode = row[at.Code];
        var municipality = Municipality(row, at, descriptor, municipalities);
        if (!ForeignCivicRules.TryCivicNumber(row[at.Number], out var civic)) return null;
        var exponent = at.Exponent < 0 ? "" : ForeignCivicRules.Exponent(row[at.Exponent]);
        var name = row[at.Street].Length == 0 && at.StreetAlternative >= 0 ? row[at.StreetAlternative] : row[at.Street];
        if (exponent is null || !ForeignCivicRules.IsStreetName(name)) return null;
        if (row[at.Id].Length is 0 or > 64 || municipality.Name.Length is 0 or > 200)
            throw new InvalidDataException($"Invalid {descriptor.Dataset} record");
        if (!seen.Add(row[at.Id])) return null;

        var country = descriptor.Country;
        var area = municipality.Area;
        var region = Region(area, descriptor);
        var place = at.Locality < 0 || row[at.Locality].Length == 0 ? null : row[at.Locality];
        var streetId = catalog.Id(new ForeignStreet(country, area, municipalityCode, municipality.Name, name, place));
        KeepOtherName(row, at, format, name, streetId, catalog);
        var point = Point(row, at, format);
        var precise = point.HasValue && format.PreciseWhen is { } rule && rule.Values.Contains(row[at.Precise], StringComparer.Ordinal);
        catalog.Counts[municipalityCode] = catalog.Counts.GetValueOrDefault(municipalityCode) + 1;
        catalog.NoteTown(municipalityCode, municipality);
        return new ForeignAccessRow(country, region, area, ForeignCivicRules.AccessId(country, row[at.Id]), streetId, municipalityCode,
            civic, exponent, point?.Latitude, point?.Longitude, precise, PostalCode(row, at, format));
    }

    private static void KeepOtherName(string[] row, Layout at, ForeignSourceDescriptor.FormatRule format, string name, int streetId,
        ForeignStreetCatalog catalog)
    {
        if (format.Extras && at.StreetAlternative >= 0 && row[at.StreetAlternative] is var other && other != name &&
            ForeignCivicRules.IsStreetName(other)) catalog.AddOtherName(streetId, other);
    }

    private static ForeignMunicipality Municipality(string[] row, Layout at, ForeignSourceDescriptor descriptor,
        IReadOnlyDictionary<string, ForeignMunicipality>? table)
    {
        var code = row[at.Code];
        if (table is not null)
        {
            var key = row[at.TableKey];
            if (!table.TryGetValue(key, out var known)) throw new InvalidDataException($"{descriptor.Dataset} municipality {key} is not in the table");
            return at.Municipality < 0 ? known : known with { Name = row[at.Municipality] };
        }
        var length = descriptor.Format.AreaPrefixLength;
        if (code.Length < length || code.Length > 12) throw new InvalidDataException($"Invalid {descriptor.Dataset} municipality code");
        return new ForeignMunicipality(row[at.Municipality], code[..length]);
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
        var crs = at.Crs < 0 ? format.Crs : "EPSG:" + row[at.Crs];
        if (!TransverseMercator.Supports(crs)) throw new InvalidDataException("Unsupported CRS in a record: " + crs);
        var (latitude, longitude) = TransverseMercator.ToWgs84(crs, easting, northing);
        return ForeignCivicRules.Point(latitude, longitude, at.Box);
    }

    private static string? PostalCode(string[] row, Layout at, ForeignSourceDescriptor.FormatRule format)
    {
        if (at.Postal < 0 || format.PostalLength == 0) return null;
        var code = format.PostalLetters ? row[at.Postal].Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant() : row[at.Postal];
        return code.Length == format.PostalLength && code.All(format.PostalLetters ? char.IsAsciiLetterOrDigit : char.IsAsciiDigit) ? code : null;
    }

    private sealed class Layout
    {
        public Layout(string[] fields, ForeignSourceDescriptor descriptor)
        {
            var format = descriptor.Format;
            var header = new TableHeader(fields, descriptor.Dataset);
            var columns = format.Columns;
            (Id, Street, Number, Code) = (header.Required(columns.Id), header.Required(columns.Street), header.Required(columns.Number), header.Required(columns.MunicipalityCode));
            (Municipality, Exponent, Locality) = (header.Optional(columns.MunicipalityName), header.Optional(columns.Exponent), header.Optional(columns.Locality));
            StreetAlternative = header.Optional(columns.StreetAlternative);
            TableKey = format.MunicipalityTableKey.Length == 0 ? Code : header.Required(format.MunicipalityTableKey);
            (Postal, X, Y) = (header.Optional(columns.Postal), header.Optional(columns.X), header.Optional(columns.Y));
            Precise = format.PreciseWhen is null ? -1 : header.Required(format.PreciseWhen.Column);
            Crs = header.Optional(columns.Crs);
            Width = new[] { Id, Street, StreetAlternative, TableKey, Number, Code, Municipality, Exponent, Locality, Postal, X, Y, Precise, Crs }.Max() + 1;
            Box = new ForeignCivicRules.Box(format.Box[0], format.Box[1], format.Box[2], format.Box[3]);
            Culture = format.DecimalComma ? CultureInfo.GetCultureInfo("fr-FR") : CultureInfo.InvariantCulture;
        }

        public readonly int Id, Street, StreetAlternative, TableKey, Number, Exponent;
        public readonly int Code, Municipality, Locality, Postal;
        public readonly int X, Y, Crs, Precise, Width;
        public ForeignCivicRules.Box Box { get; }
        public CultureInfo Culture { get; }
    }
}
