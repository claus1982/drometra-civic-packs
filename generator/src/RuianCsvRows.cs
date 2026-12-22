using System.Globalization;
using System.Text;

namespace CivicPacks.Foreign;

internal static class RuianCsvRows
{
    public const string Country = "CZ";

    public const string PragueArea = "3100";

    private static readonly ForeignCivicRules.Box Czechia = new(48.4, 51.2, 11.9, 19.0);

    private static readonly HashSet<int> Regions = [19, 27, 35, 43, 51, 60, 78, 86, 94, 108, 116, 124, 132, 141];

    internal readonly record struct Place(string Area, int Region);

    private static Encoding Cp1250
    {
        get
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1250);
        }
    }

    public static IReadOnlyDictionary<string, Place> ReadHierarchy(Stream csv)
    {
        using var reader = new StreamReader(csv, Cp1250);
        var header = (reader.ReadLine() ?? throw new InvalidDataException("Empty RÚIAN hierarchy")).Split(';');
        int obec = Array.IndexOf(header, "OBEC_KOD"), okres = Array.IndexOf(header, "OKRES_KOD"), kraj = Array.IndexOf(header, "VUSC_KOD");
        if (obec < 0 || okres < 0 || kraj < 0) throw new InvalidDataException("Unexpected RÚIAN hierarchy header");
        var width = Math.Max(obec, Math.Max(okres, kraj)) + 1;
        var places = new Dictionary<string, Place>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var row = line.Split(';');
            if (row.Length < width || !IsCode(row[obec]) || (row[okres].Length > 0 && !IsCode(row[okres])) ||
                !int.TryParse(row[kraj], NumberStyles.None, CultureInfo.InvariantCulture, out var region) || !Regions.Contains(region))
                throw new InvalidDataException("Invalid RÚIAN hierarchy record");
            var place = new Place(row[okres].Length == 0 ? PragueArea : row[okres], region);
            if (places.TryGetValue(row[obec], out var known))
            {
                if (known != place) throw new InvalidDataException("RÚIAN municipality in two places");
                continue;
            }
            places.Add(row[obec], place);
        }
        return places;
    }

    public static IEnumerable<ForeignAccessRow> Read(Stream csv, IReadOnlyDictionary<string, Place> places, ForeignStreetCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        if (catalog.Country != Country) throw new ArgumentException("Catalog of another country", nameof(catalog));
        using var reader = new StreamReader(csv, Cp1250);
        var header = (reader.ReadLine() ?? throw new InvalidDataException("Empty RÚIAN archive")).Split(';')
            .Select((field, index) => (field, index)).ToDictionary(item => item.field, item => item.index, StringComparer.Ordinal);
        int Column(string field) => header.TryGetValue(field, out var index) ? index : throw new InvalidDataException("Unexpected RÚIAN archive header");
        int id = Column("Kód ADM"), commune = Column("Kód obce"), communeName = Column("Název obce"), part = Column("Název části obce"),
            street = Column("Název ulice"), kind = Column("Typ SO"), house = Column("Číslo domovní"), orientation = Column("Číslo orientační"),
            letter = Column("Znak čísla orientačního"), postal = Column("PSČ"), y = Column("Souřadnice Y"), x = Column("Souřadnice X");
        var width = new[] { id, commune, communeName, part, street, kind, house, orientation, letter, postal, y, x }.Max() + 1;

        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length == 0) continue;
            var row = line.Split(';');
            if (row.Length < width || !IsCode(row[id]) || !IsCode(row[commune]) || row[communeName].Length is 0 or > 200 ||
                row[part].Length is 0 or > 200 || row[kind] is not ("č.p." or "č.ev."))
                throw new InvalidDataException("Invalid RÚIAN record");
            if (!places.TryGetValue(row[commune], out var place)) throw new InvalidDataException("RÚIAN municipality outside the hierarchy");

            var onStreet = row[street].Length > 0;
            int civic;
            string? exponent;
            if (row[orientation].Length > 0)
            {
                if (!ForeignCivicRules.TryCivicNumber(row[orientation], out civic)) continue;
                exponent = ForeignCivicRules.Exponent(row[letter]);
            }
            else
            {
                if (row[kind] != "č.p." || !ForeignCivicRules.TryCivicNumber(row[house], out civic)) continue;
                exponent = "";
            }
            if (exponent is null) continue;

            var name = onStreet ? row[street] : row[part];
            if (!ForeignCivicRules.IsStreetName(name)) throw new InvalidDataException("Invalid RÚIAN record");
            var locality = onStreet && row[part] != row[communeName] ? row[part] : null;
            var streetId = catalog.Id(new ForeignStreet(Country, place.Area, row[commune], row[communeName], name, locality));
            var point = Point(row[y], row[x]);
            var postalCode = row[postal].Length == 5 && row[postal].All(char.IsAsciiDigit) ? row[postal] : null;
            catalog.Counts[row[commune]] = catalog.Counts.GetValueOrDefault(row[commune]) + 1;
            yield return new ForeignAccessRow(Country, place.Region, place.Area, ForeignCivicRules.AccessId(Country, row[id]), streetId,
                row[commune], civic, exponent, point?.Latitude, point?.Longitude, point.HasValue, postalCode);
        }
    }

    private static (int Latitude, int Longitude)? Point(string y, string x)
    {
        if (!double.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out var westing) ||
            !double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var southing) || westing <= 0 || southing <= 0)
            return null;
        var (latitude, longitude) = KrovakProjection.ToWgs84(westing, southing);
        return ForeignCivicRules.Point(latitude.ToString("R", CultureInfo.InvariantCulture),
            longitude.ToString("R", CultureInfo.InvariantCulture), Czechia);
    }

    private static bool IsCode(string text) => text.Length is > 0 and <= 12 && text.All(char.IsAsciiDigit);
}
