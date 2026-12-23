using System.Globalization;
using System.Text;
using CivicPacks.Text;
using CivicPacks.Format;

namespace CivicPacks.Foreign;

internal readonly record struct ForeignStreet(string Country, string Area, string Municipality, string MunicipalityName,
    string Name, string? Locality);

internal readonly record struct ForeignMunicipality(string Name, string Area, string? AlternateName = null);

internal readonly record struct ForeignAccessRow(string Country, int RegionCode, string Area, long AccessId, int StreetId,
    string Municipality, int CivicNumber, string Exponent, int? LatitudeE7, int? LongitudeE7, bool Precise, string? PostalCode);

internal sealed class ForeignStreetCatalog(string country)
{
    private readonly Dictionary<ForeignStreet, int> ids = new();
    private readonly Dictionary<int, ForeignStreet> streets = new();

    private readonly Dictionary<int, SortedSet<string>> otherNames = new();
    private readonly Dictionary<string, string> townNames = new(StringComparer.Ordinal);

    public string Country { get; } = country;

    public bool WantsExtras { get; init; }

    public IReadOnlyCollection<string> OtherNames(int id) => otherNames.TryGetValue(id, out var names) ? names : [];

    public void AddOtherName(int id, string name)
    {
        if (!otherNames.TryGetValue(id, out var names)) otherNames.Add(id, names = new SortedSet<string>(StringComparer.Ordinal));
        names.Add(name);
    }

    public string? SecondName(string code, string name) => townNames.GetValueOrDefault(code) ?? ForeignCivicPackGenerator.AlternateName(Country, name);

    public void NoteTown(string code, ForeignMunicipality town)
    {
        if (town.AlternateName is { } other) townNames[code] = other;
    }

    public IReadOnlyDictionary<int, ForeignStreet> Streets => streets;

    public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    public int Id(ForeignStreet street)
    {
        if (street.Country != Country) throw new InvalidDataException("Street of another country");
        if (ids.TryGetValue(street, out var id)) return id;
        id = ids.Count + 1;
        ids.Add(street, id);
        streets.Add(id, street);
        return id;
    }
}

internal static class ForeignCivicRules
{
    public const int MaximumCivicNumber = ushort.MaxValue;

    public const int MaximumExponentLength = 8;

    public static bool IsStreetName(string name) =>
        name.Length is > 0 and <= 1000 && CivicAddressMatch.Normalize(name) is var key && key.Any(char.IsLetter) &&
        Encoding.UTF8.GetByteCount(key) <= CivicShardFormat.MaximumKeyBytes;

    public static bool TryCivicNumber(string text, out int number)
    {
        number = 0;
        return text.Length is > 0 and <= 5 && text.All(char.IsAsciiDigit) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number <= MaximumCivicNumber;
    }

    public static string? Exponent(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length > MaximumExponentLength || !trimmed.All(char.IsLetterOrDigit)) return null;
        return trimmed.ToLowerInvariant();
    }

    public static (int Latitude, int Longitude)? Point(string latitude, string longitude, Box box)
    {
        if (!double.TryParse(latitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.TryParse(longitude, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.IsFinite(y) || !double.IsFinite(x) || y < box.South || y > box.North || x < box.West || x > box.East) return null;
        return (CivicShardFormat.ToE7(y), CivicShardFormat.ToE7(x));
    }

    public static (int Latitude, int Longitude)? Point(double y, double x, Box box) =>
        !double.IsFinite(y) || !double.IsFinite(x) || y < box.South || y > box.North || x < box.West || x > box.East
            ? null : (CivicShardFormat.ToE7(y), CivicShardFormat.ToE7(x));

    public static long AccessId(string country, string identifier)
    {
        const ulong offset = 14695981039346656037UL, prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes($"{country}:{identifier}")) hash = (hash ^ b) * prime;
        var id = (long)(hash & long.MaxValue);
        return id == 0 ? 1 : id;
    }

    internal readonly record struct Box(double South, double North, double West, double East);
}
