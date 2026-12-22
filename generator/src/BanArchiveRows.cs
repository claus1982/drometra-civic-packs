using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace CivicPacks.Foreign;

internal static class BanArchiveRows
{
    public const string Country = "FR";

    private static readonly IReadOnlyDictionary<string, int> RegionByDepartment = BuildRegions();

    private static readonly ForeignCivicRules.Box Metropole = new(41.0, 51.5, -5.8, 10.0);

    private static readonly IReadOnlyDictionary<string, ForeignCivicRules.Box> Overseas = new Dictionary<string, ForeignCivicRules.Box>
    {
        ["971"] = new(15.7, 18.2, -63.3, -60.8),
        ["972"] = new(14.3, 15.0, -61.3, -60.7),
        ["973"] = new(2.0, 6.0, -54.7, -51.4),
        ["974"] = new(-21.5, -20.8, 55.1, 56.0),
        ["976"] = new(-13.1, -12.5, 44.9, 45.4),
    };

    public static int RegionOf(string department) =>
        RegionByDepartment.TryGetValue(department, out var region) ? region : throw new ArgumentException("Unknown département", nameof(department));

    public static string DepartmentOf(string communeCode) =>
        communeCode.Length == 5 ? (communeCode.StartsWith("97", StringComparison.Ordinal) ? communeCode[..3] : communeCode[..2]) : "";

    public static IEnumerable<ForeignAccessRow> Read(Stream csv, string department, ForeignStreetCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        if (catalog.Country != Country) throw new ArgumentException("Catalog of another country", nameof(catalog));
        var region = RegionOf(department);
        var box = Overseas.TryGetValue(department, out var overseas) ? overseas : Metropole;
        using var parser = new TextFieldParser(csv, Encoding.UTF8) { TrimWhiteSpace = true, HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(";");
        var fields = parser.ReadFields() ?? throw new InvalidDataException("Empty BAN archive");
        var header = fields.Select((field, index) => (field, index)).ToDictionary(item => item.field, item => item.index, StringComparer.Ordinal);
        int Column(string field) => header.TryGetValue(field, out var index) ? index : throw new InvalidDataException("Unexpected BAN archive header");
        int id = Column("id"), number = Column("numero"), rep = Column("rep"), street = Column("nom_voie"), postal = Column("code_postal"),
            commune = Column("code_insee"), communeName = Column("nom_commune"), formerName = Column("nom_ancienne_commune"),
            longitude = Column("lon"), latitude = Column("lat"), position = Column("type_position");
        var width = new[] { id, number, rep, street, postal, commune, communeName, formerName, longitude, latitude, position }.Max() + 1;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        while (parser.ReadFields() is { } row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Length < width) throw new InvalidDataException("Invalid BAN record");
            var code = row[commune];
            if (DepartmentOf(code) != department) throw new InvalidDataException("BAN commune outside the archive département");
            if (!ForeignCivicRules.TryCivicNumber(row[number], out var civic)) continue;
            var exponent = ForeignCivicRules.Exponent(row[rep]);
            if (exponent is null) continue;

            var name = row[street];
            if (!ForeignCivicRules.IsStreetName(name)) continue;
            if (row[id].Length is 0 or > 64 || row[communeName].Length is 0 or > 200 ||
                row[formerName].Length > 200)
                throw new InvalidDataException("Invalid BAN record");
            if (!seen.Add(row[id])) continue;
            var locality = row[formerName].Length == 0 ? null : row[formerName];
            var streetId = catalog.Id(new ForeignStreet(Country, department, code, row[communeName], name, locality));
            var point = ForeignCivicRules.Point(row[latitude], row[longitude], box);
            var postalCode = row[postal].Length == 5 && row[postal].All(char.IsAsciiDigit) ? row[postal] : null;
            catalog.Counts[code] = catalog.Counts.GetValueOrDefault(code) + 1;
            yield return new ForeignAccessRow(Country, region, department, ForeignCivicRules.AccessId(Country, row[id]), streetId, code,
                civic, exponent, point?.Latitude, point?.Longitude, point.HasValue && row[position] is "entrée" or "bâtiment", postalCode);
        }
    }

    private static Dictionary<string, int> BuildRegions()
    {
        var groups = new (int Region, string Departments)[]
        {
            (84, "01 03 07 15 26 38 42 43 63 69 73 74"),
            (27, "21 25 39 58 70 71 89 90"),
            (53, "22 29 35 56"),
            (24, "18 28 36 37 41 45"),
            (94, "2A 2B"),
            (44, "08 10 51 52 54 55 57 67 68 88"),
            (32, "02 59 60 62 80"),
            (11, "75 77 78 91 92 93 94 95"),
            (28, "14 27 50 61 76"),
            (75, "16 17 19 23 24 33 40 47 64 79 86 87"),
            (76, "09 11 12 30 31 32 34 46 48 65 66 81 82"),
            (52, "44 49 53 72 85"),
            (93, "04 05 06 13 83 84"),
            (1, "971"), (2, "972"), (3, "973"), (4, "974"), (6, "976"),
        };
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (region, departments) in groups)
            foreach (var department in departments.Split(' ')) map.Add(department, region);
        return map;
    }
}
