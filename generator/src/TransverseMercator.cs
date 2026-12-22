using System.Globalization;

namespace CivicPacks.Foreign;

internal static class TransverseMercator
{
    private const double A = 6378137.0;
    private const double F = 1 / 298.257222101;
    private const double K0 = 0.9996;
    private const double FalseEasting = 500000.0;
    private const double FalseNorthingSouth = 10000000.0;

    public static bool Supports(string crs) => Zone(crs) is not null;

    public static (double Latitude, double Longitude) ToWgs84(string crs, double easting, double northing)
    {
        var (zone, south) = Zone(crs) ?? throw new ArgumentException("Unsupported CRS " + crs, nameof(crs));
        if (zone == 0) return (northing, easting);
        return Inverse(zone, south, easting, northing);
    }

    private static (int Zone, bool South)? Zone(string crs)
    {
        if (crs == "EPSG:4326") return (0, false);
        if (!crs.StartsWith("EPSG:", StringComparison.Ordinal) || !int.TryParse(crs.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            return null;
        return code switch
        {
            >= 25828 and <= 25838 => (code - 25800, false),
            >= 32601 and <= 32660 => (code - 32600, false),
            >= 32701 and <= 32760 => (code - 32700, true),
            _ => null,
        };
    }

    private static (double Latitude, double Longitude) Inverse(int zone, bool south, double easting, double northing)
    {
        const double n0 = F / (2 - F);
        var n = n0;
        double n2 = n * n, n3 = n2 * n, n4 = n3 * n, n5 = n4 * n, n6 = n5 * n;
        var a = A / (1 + n) * (1 + n2 / 4 + n4 / 64 + n6 / 256);
        double[] beta =
        [
            n / 2 - 2 * n2 / 3 + 37 * n3 / 96 - n4 / 360 - 81 * n5 / 512 + 96199 * n6 / 604800,
            n2 / 48 + n3 / 15 - 437 * n4 / 1440 + 46 * n5 / 105 - 1118711 * n6 / 3870720,
            17 * n3 / 480 - 37 * n4 / 840 - 209 * n5 / 4480 + 5569 * n6 / 90720,
            4397 * n4 / 161280 - 11 * n5 / 504 - 830251 * n6 / 7257600,
            4583 * n5 / 161280 - 108847 * n6 / 3991680,
            20648693 * n6 / 638668800,
        ];
        double[] delta =
        [
            2 * n - 2 * n2 / 3 - 2 * n3 + 116 * n4 / 45 + 26 * n5 / 45 - 2854 * n6 / 675,
            7 * n2 / 3 - 8 * n3 / 5 - 227 * n4 / 45 + 2704 * n5 / 315 + 2323 * n6 / 945,
            56 * n3 / 15 - 136 * n4 / 35 - 1262 * n5 / 105 + 73814 * n6 / 2835,
            4279 * n4 / 630 - 332 * n5 / 35 - 399572 * n6 / 14175,
            4174 * n5 / 315 - 144838 * n6 / 6237,
            601676 * n6 / 22275,
        ];
        var xi = (south ? northing - FalseNorthingSouth : northing) / (K0 * a);
        var eta = (easting - FalseEasting) / (K0 * a);
        double xiPrime = xi, etaPrime = eta;
        for (var j = 1; j <= 6; j++)
        {
            xiPrime -= beta[j - 1] * Math.Sin(2 * j * xi) * Math.Cosh(2 * j * eta);
            etaPrime -= beta[j - 1] * Math.Cos(2 * j * xi) * Math.Sinh(2 * j * eta);
        }
        var chi = Math.Asin(Math.Sin(xiPrime) / Math.Cosh(etaPrime));
        var phi = chi;
        for (var j = 1; j <= 6; j++) phi += delta[j - 1] * Math.Sin(2 * j * chi);
        var lambda = Math.Atan2(Math.Sinh(etaPrime), Math.Cos(xiPrime));
        var central = (zone - 1) * 6 - 180 + 3;
        return (phi * 180 / Math.PI, central + lambda * 180 / Math.PI);
    }
}
