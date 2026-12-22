namespace CivicPacks.Geo;

public partial class Location
{
    public static bool IsOnEarth(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
}
