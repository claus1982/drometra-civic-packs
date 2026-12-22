using System.Globalization;
using System.Text;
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
        Dictionary<string, int> counts, CancellationToken cancellationToken = default)
    {
        using var parser = new TextFieldParser(csv, Encoding.UTF8) { TrimWhiteSpace = true };
        parser.SetDelimiters(";");
        var fields = parser.ReadFields() ?? throw new InvalidDataException("Empty ANNCSU archive");
        var header = fields.Select((field, index) => (field, index)).ToDictionary(item => item.field, item => item.index, StringComparer.Ordinal);
        int Column(string field) => header.TryGetValue(field, out var index) ? index : throw new InvalidDataException("Unexpected ANNCSU archive header");
        var columns = new Columns(Column("CODICE_ISTAT"), Column("PROGRESSIVO_NAZIONALE"), Column("ODONIMO"), Column("LOCALITA'"),
            Column("PROGRESSIVO_ACCESSO"), Column("CIVICO"), Column("ESPONENTE"), Column("SPECIFICITA"), Column("METRICO"),
            Column("PROGRESSIVO_SNC"), Column("COORD_X_COMUNE"), Column("COORD_Y_COMUNE"), Column("METODO"));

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
            if (row[columns.Snc].Length > 0 || row[columns.Metric].Length > 0 || row[columns.Specificity].Length > 0) continue;

            var suffix = row[columns.Exponent];
            var number = row[columns.Number];
            if (number.Length == 0 || !number.All(char.IsAsciiDigit)) continue;
            var civic = suffix.Length == 0 ? number : $"{number}/{suffix}";
            if (!CivicAddressMatch.IsCivicNumber(CivicAddressMatch.NormalizeCivicNumber(civic))) continue;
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
            counts[code] = counts.GetValueOrDefault(code) + 1;
            yield return new AnncsuAccessRow(accessId, streetId, code, civicNumber, suffix, point?.Latitude, point?.Longitude,
                point.HasValue && methodText is "1" or "3", method);
        }
    }

    private static (int Latitude, int Longitude)? Point(string latitude, string longitude)
    {
        if (!Degrees(latitude, 35.0, 47.5, out var y) || !Degrees(longitude, 6.0, 19.0, out var x)) return null;
        return (CivicShardFormat.ToE7(y), CivicShardFormat.ToE7(x));
    }

    private static bool Degrees(string value, double min, double max, out double degrees) =>
        double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out degrees) && degrees >= min && degrees <= max;
}
