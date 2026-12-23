using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CivicPacks.Text;
using Microsoft.VisualBasic.FileIO;

namespace CivicPacks.Format;

internal readonly record struct AnncsuStreet(string Municipality, string Name, string? Locality);

internal readonly record struct AnncsuAccessRow(long AccessId, int StreetId, string Municipality, int CivicNumber, string Exponent,
    int? LatitudeE7, int? LongitudeE7, bool Precise, byte Method);

internal static class AnncsuArchiveRows
{
    private readonly record struct Columns(int Municipality, int Street, int Name, int Locality, int Access, int Number,
        int Exponent, int Specificity, int Metric, int Snc, int X, int Y, int Method)
    {
        public int Width => new[] { Municipality, Street, Name, Locality, Access, Number, Exponent, Specificity, Metric, Snc, X, Y, Method }.Max() + 1;
    }

    public static IEnumerable<AnncsuAccessRow> Read(Stream csv, int region, Dictionary<int, AnncsuStreet> streets,
        Dictionary<string, int> counts, CancellationToken cancellationToken = default, Dictionary<string, int>? offered = null)
    {
        using var parser = new TextFieldParser(csv, Encoding.UTF8) { TrimWhiteSpace = true };
        parser.SetDelimiters(";");
        var fields = parser.ReadFields() ?? throw new InvalidDataException("Empty ANNCSU archive");
        var header = fields.Select((field, index) => (field, index)).ToDictionary(item => item.field, item => item.index, StringComparer.Ordinal);
        int Column(string field) => header.TryGetValue(field, out var index) ? index : throw new InvalidDataException("Unexpected ANNCSU archive header");
        var columns = new Columns(Column("CODICE_ISTAT"), Column("PROGRESSIVO_NAZIONALE"), Column("ODONIMO"), Column("LOCALITA'"),
            Column("PROGRESSIVO_ACCESSO"), Column("CIVICO"), Column("ESPONENTE"), Column("SPECIFICITA"), Column("METRICO"),
            Column("PROGRESSIVO_SNC"), Column("COORD_X_COMUNE"), Column("COORD_Y_COMUNE"), Column("METODO"));

        var secondary = new AnncsuSecondaryDoors();
        var marked = new Dictionary<string, int>(StringComparer.Ordinal);
        IstatMunicipality? town = null;
        while (parser.ReadFields() is { } row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.Length < columns.Width) throw new InvalidDataException("Invalid civic record");
            var code = row[columns.Municipality];
            if (town?.Code != code)
            {
                if (!IstatMunicipalDirectory.TryGet(code, out var known) || known.Region != region)
                    throw new InvalidDataException("ANNCSU archive municipality is unknown or outside the archive region");
                town = known;
            }
            if (Door(row, columns, offered) is not var (number, letter, suffix, mark)) continue;
            if (number.Length == 0 || !number.All(char.IsAsciiDigit)) continue;
            var civic = letter.Length == 0 ? number : $"{number}/{letter}";
            if (!IsDoor(civic, number, letter)) continue;
            var civicNumber = int.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture);

            var street = row[columns.Name];
            var streetKey = CivicAddressMatch.Normalize(street);
            if (!int.TryParse(row[columns.Street], NumberStyles.None, CultureInfo.InvariantCulture, out var streetId) || streetId <= 0 ||
                !long.TryParse(row[columns.Access], NumberStyles.None, CultureInfo.InvariantCulture, out var accessId) || accessId <= 0 ||
                !streetKey.Any(char.IsLetter) || Encoding.UTF8.GetByteCount(streetKey) > CivicShardFormat.MaximumKeyBytes ||
                street.Length > 1000 || row[columns.Locality].Length > 1000)
                throw new InvalidDataException("Invalid civic record");
            var identity = new AnncsuStreet(code, street, row[columns.Locality].Length == 0 ? null : row[columns.Locality]);
            if (!streets.TryAdd(streetId, identity) && streets[streetId] != identity) throw new InvalidDataException("Inconsistent street identity");

            var point = Point(row[columns.Y], row[columns.X]);
            var methodText = row[columns.Method];
            var method = methodText.Length is 1 or 2 && byte.TryParse(methodText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed <= 15
                ? parsed : (byte)0;
            var access = new AnncsuAccessRow(accessId, streetId, code, civicNumber, suffix, point?.Latitude, point?.Longitude,
                point.HasValue && methodText is "1" or "3", method);
            if (!secondary.Read(access, mark))
            {
                marked[code] = marked.GetValueOrDefault(code) + 1;
                continue;
            }
            counts[code] = counts.GetValueOrDefault(code) + 1;
            yield return access;
        }
        foreach (var access in secondary.Rest(counts, offered, marked)) yield return access;
    }

    private static (string Number, string Letter, string Exponent, string? Mark)? Door(string[] row, Columns columns, Dictionary<string, int>? offered)
    {
        if (row[columns.Snc].Length > 0) return null;
        offered?[row[columns.Municipality]] = offered.GetValueOrDefault(row[columns.Municipality]) + 1;
        var (civic, metres, exponent) = (row[columns.Number], row[columns.Metric], row[columns.Exponent]);
        if (civic.Length > 0 && metres.Length > 0) return null;
        var number = civic.Length > 0 ? civic : metres;
        var specificity = row[columns.Specificity].ToUpperInvariant();
        var inside = exponent.StartsWith("INT", StringComparison.OrdinalIgnoreCase);
        return specificity switch
        {
            "R" or "ROSSO" when exponent.Length == 0 => (number, "", "R", null),
            "R" or "ROSSO" when exponent.Length == 1 && char.IsAsciiLetter(exponent[0]) => (number, exponent, $"{exponent}/R", null),
            "R" or "ROSSO" => null,
            _ when inside => (number, "", "", $"{specificity} {exponent}"),
            "" or "N" or "NERO" => (number, exponent, exponent, null),
            _ => (number, exponent, exponent, specificity),
        };
    }

    public static void RequireCoverage(IReadOnlyDictionary<string, int> offered, IReadOnlyDictionary<string, int> read)
    {
        var unread = offered.Select(town => (Code: town.Key, Rows: town.Value, Missing: town.Value - read.GetValueOrDefault(town.Key)))
            .Where(town => (town.Missing >= 20 && town.Missing * 2 > town.Rows) || (town.Missing >= 200 && town.Missing * 3 > town.Rows))
            .OrderBy(town => town.Code, StringComparer.Ordinal).Select(town => $"{town.Code} ({town.Missing} of {town.Rows})").ToArray();
        if (unread.Length > 0) throw new InvalidDataException("ANNCSU numbered accesses left unread: " + string.Join(", ", unread));
    }

    private static readonly Regex RegisterExponent = new(
        @"\A(?:(?!PT\z)[A-Z]{1,2}|III|IV|(?!P )[A-Z][ /-]?[0-9]{1,3}|[0-9]{1,3}/?[A-Z]|[A-Z]/[A-Z]|" +
        @"(?:BIS|TER|QUATER|QUINQUIES)(?:[ /-]?[A-Z])?|[A-Z][ /-]?(?:BIS|TER|QUATER|QUINQUIES))\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool IsDoor(string civic, string number, string exponent) =>
        CivicAddressMatch.IsCivicNumber(CivicAddressMatch.NormalizeCivicNumber(civic)) ||
        (number.Length <= 4 && RegisterExponent.IsMatch(exponent));

    private static (int Latitude, int Longitude)? Point(string latitude, string longitude)
    {
        if (!Degrees(latitude, 35.0, 47.5, out var y) || !Degrees(longitude, 6.0, 19.0, out var x)) return null;
        return (CivicShardFormat.ToE7(y), CivicShardFormat.ToE7(x));
    }

    private static bool Degrees(string value, double min, double max, out double degrees) =>
        double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out degrees) && degrees >= min && degrees <= max;
}
