using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CivicPacks.Foreign;

internal static partial class PrgAddressRows
{
    public const string Country = "PL";

    private static readonly ForeignCivicRules.Box Poland = new(48.9, 55.0, 14.0, 24.3);

    private static readonly HashSet<int> Voivodeships = [2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 32];

    public static bool IsVoivodeship(int voivodeship) => Voivodeships.Contains(voivodeship);

    [GeneratedRegex(@"^(\d{1,5})(\p{L}{0,3})$")]
    private static partial Regex Number();

    [GeneratedRegex(@"^\d{2}-\d{3}$")]
    private static partial Regex PostalCode();

    public static IEnumerable<ForeignAccessRow> Read(Stream dbf, Stream shp, int? voivodeship, ForeignStreetCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        if (catalog.Country != Country) throw new ArgumentException("Catalog of another country", nameof(catalog));
        if (voivodeship is { } expected && !IsVoivodeship(expected)) throw new ArgumentException("Unknown województwo", nameof(voivodeship));
        using var table = new DbfTable(dbf);
        using var points = new ShapePoints(shp);
        int id = table.Column("ID_IIP"), number = table.Column("NUMER_PORZ"), postal = table.Column("KOD_POCZT"),
            street = table.Column("NAZWA_ULC"), communeName = table.Column("NAZWA_GMI"), commune = table.Column("TERYT_GMI"),
            place = table.Column("NAZWA_MSC");

        while (table.Next() is { } row)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var point = points.Next() ?? throw new InvalidDataException("PRG geometry shorter than its table");
            if (row.Deleted) continue;
            var code = row[commune];
            if (code.Length != 7 || !code.All(char.IsAsciiDigit) ||
                int.Parse(code.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture) is var rowVoivodeship &&
                (!IsVoivodeship(rowVoivodeship) || (voivodeship is { } only && rowVoivodeship != only)))
                throw new InvalidDataException("PRG gmina outside the archive województwo");
            if (row[place].Length is 0 or > 200 || row[communeName].Length is 0 or > 200 || Identifier(row[id]) is not { } identifier)
                throw new InvalidDataException("Invalid PRG record");
            var match = Number().Match(row[number]);
            if (!match.Success || !ForeignCivicRules.TryCivicNumber(match.Groups[1].Value, out var civic) || civic == 0) continue;
            var exponent = ForeignCivicRules.Exponent(match.Groups[2].Value);
            if (exponent is null) continue;

            var onStreet = row[street].Length > 0;
            var name = onStreet ? WithoutStreetWord(row[street]) : row[place];
            if (!ForeignCivicRules.IsStreetName(name)) continue;
            var locality = onStreet && row[place] != row[communeName] ? row[place] : null;
            var area = code[..4];
            var streetId = catalog.Id(new ForeignStreet(Country, area, code, row[communeName], name, locality));
            var wgs = point.Point is var (easting, northing) ? Point(easting, northing) : null;
            var postalCode = PostalCode().IsMatch(row[postal]) ? row[postal] : null;
            catalog.Counts[code] = catalog.Counts.GetValueOrDefault(code) + 1;
            yield return new ForeignAccessRow(Country, rowVoivodeship, area, ForeignCivicRules.AccessId(Country, identifier), streetId, code,
                civic, exponent, wgs?.Latitude, wgs?.Longitude, wgs.HasValue, postalCode);
        }
        if (points.Next() is not null) throw new InvalidDataException("PRG geometry longer than its table");
    }

    internal static string WithoutStreetWord(string name)
    {
        foreach (var word in (ReadOnlySpan<string>)["ulica ", "ul. ", "ul "])
            if (name.Length > word.Length && name.StartsWith(word, StringComparison.OrdinalIgnoreCase)) return name[word.Length..].TrimStart();
        return name;
    }

    private static string? Identifier(string text)
    {
        var parts = text.Split('_');
        return parts.Length >= 2 && parts[1].Length is > 0 and <= 64 ? parts[1] : null;
    }

    private static (int Latitude, int Longitude)? Point(double easting, double northing)
    {
        var (latitude, longitude) = PolandCs92Projection.ToWgs84(easting, northing);
        return ForeignCivicRules.Point(latitude.ToString("R", CultureInfo.InvariantCulture),
            longitude.ToString("R", CultureInfo.InvariantCulture), Poland);
    }

    private sealed class DbfTable : IDisposable
    {
        private readonly BinaryReader reader;
        private readonly Dictionary<string, (int Offset, int Length)> fields = new(StringComparer.Ordinal);
        private readonly int recordLength;
        private int remaining;

        public DbfTable(Stream stream, bool leaveOpen = false)
        {
            reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen);
            var header = reader.ReadBytes(32);
            if (header.Length != 32) throw new InvalidDataException("Invalid PRG table");
            remaining = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            int headerLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
            recordLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10));
            var offset = 1;
            var read = 32;
            while (true)
            {
                var first = reader.ReadByte();
                read++;
                if (first == 0x0D) break;
                var descriptor = reader.ReadBytes(31);
                read += 31;
                if (descriptor.Length != 31) throw new InvalidDataException("Invalid PRG table");
                var name = Encoding.ASCII.GetString([first, .. descriptor.AsSpan(0, 10)]).TrimEnd('\0');
                int length = descriptor[15];
                fields[name] = (offset, length);
                offset += length;
            }
            if (offset != recordLength || remaining < 0 || headerLength < read) throw new InvalidDataException("Invalid PRG table");
            if (reader.ReadBytes(headerLength - read).Length != headerLength - read) throw new InvalidDataException("Invalid PRG table");
        }

        public int Column(string name) =>
            fields.Keys.ToList().IndexOf(name) is >= 0 and var index ? index : throw new InvalidDataException("Unexpected PRG table header");

        public Record? Next()
        {
            if (remaining == 0) return null;
            var bytes = reader.ReadBytes(recordLength);
            if (bytes.Length != recordLength) throw new InvalidDataException("Truncated PRG table");
            remaining--;
            var values = fields.Values.Select(field => Encoding.UTF8.GetString(bytes, field.Offset, field.Length).Trim()).ToArray();
            return new Record(bytes[0] == (byte)'*', values);
        }

        public void Dispose() => reader.Dispose();
    }

    private sealed record Record(bool Deleted, string[] Values)
    {
        public string this[int column] => Values[column];
    }

    private sealed class ShapePoints : IDisposable
    {
        private readonly BinaryReader reader;

        public ShapePoints(Stream stream)
        {
            reader = new BinaryReader(stream);
            var header = reader.ReadBytes(100);
            if (header.Length != 100 || BinaryPrimitives.ReadInt32BigEndian(header) != 9994 ||
                BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32)) != 1)
                throw new InvalidDataException("PRG geometry is not a point shapefile");
        }

        public Shape? Next()
        {
            var head = reader.ReadBytes(8);
            if (head.Length == 0) return null;
            if (head.Length != 8) throw new InvalidDataException("Truncated PRG geometry");
            var length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4)) * 2;
            var content = reader.ReadBytes(length);
            if (content.Length != length || length < 4) throw new InvalidDataException("Truncated PRG geometry");
            var type = BinaryPrimitives.ReadInt32LittleEndian(content);
            if (type == 0) return new Shape(null);
            if (type != 1 || length < 20) throw new InvalidDataException("PRG geometry is not a point");
            var x = BinaryPrimitives.ReadDoubleLittleEndian(content.AsSpan(4));
            var y = BinaryPrimitives.ReadDoubleLittleEndian(content.AsSpan(12));
            return new Shape(double.IsFinite(x) && double.IsFinite(y) ? (x, y) : null);
        }

        public void Dispose() => reader.Dispose();
    }

    private readonly record struct Shape((double Easting, double Northing)? Point);
}
