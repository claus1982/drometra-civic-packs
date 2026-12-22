using CivicPacks.Geo;

namespace CivicPacks.Text;

public static partial class AddressSearchBias
{
    private static readonly HashSet<string> StreetTypes = new(StringComparer.Ordinal)
    {
        "via", "viale", "vialetto", "piazza", "piazzale", "piazzetta", "corso", "largo", "vicolo", "vicoletto",
        "vico", "strada", "stradone", "stradella", "contrada", "borgo", "lungomare", "lungotevere", "lungarno",
        "lungolago", "salita", "discesa", "localita", "frazione", "traversa", "circonvallazione", "rampa",
        "galleria", "calle", "fondamenta", "passeggiata", "passaggio", "viottolo", "rione", "sentiero",
        "scalinata", "regione"
    };

    public readonly record struct GeoBox(double MinLatitude, double MinLongitude, double MaxLatitude, double MaxLongitude)
    {
        public bool IsOnEarth() =>
            Location.IsOnEarth(MinLatitude, MinLongitude) && Location.IsOnEarth(MaxLatitude, MaxLongitude) &&
            MinLatitude <= MaxLatitude && MinLongitude <= MaxLongitude;
    }

    public static bool StartsWithStreetType(string query)
    {
        var words = Words(query);
        return words.Length > 0 && StreetTypes.Contains(words[0]);
    }

    private static string[] Words(string text) =>
        CivicAddressMatch.NormalizeQuery(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
