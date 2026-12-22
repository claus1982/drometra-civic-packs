using System.Text.Json;
using System.Text.Json.Serialization;

namespace CivicPacks.Geo
{
    internal static class Location
    {
    public static bool IsOnEarth(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
    }
}

namespace CivicPacks.Format
{
    internal static class CivicPackGenerator
    {
        public static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };
    }

    internal static class CivicPackCommand
    {
        public const int PublishedCoordinateStepE7 = 100;
    }
}
