using System.Globalization;

namespace CivicPacks.Foreign;

internal static class TransverseMercator
{
    private const double A = 6378137.0;
    private const double F = 1 / 298.257222101;
    private const double K0 = 0.9996;
    private const double FalseEasting = 500000.0;
    private const double FalseNorthingSouth = 10000000.0;

    private readonly record struct Grid(double A, double F, double CentralMeridian, double K0, double FalseEasting, double FalseNorthing);

    private const double BesselA = 6377397.155, BesselF = 1 / 299.1528128, Arcsecond = Math.PI / 180 / 3600,
        AustriaFalseNorthing = -5000000.0;

    private static readonly SevenParameterShift Austria = new(577.326, 90.129, 463.919,
        5.137 * Arcsecond, 1.474 * Arcsecond, 5.297 * Arcsecond, 2.4232e-6, F);

    public static bool Supports(string crs) => crs == RdNewProjection.Crs || AustrianMeridian(crs) is not null || Zone(crs) is not null;

    public static (double Latitude, double Longitude) ToWgs84(string crs, double easting, double northing)
    {
        if (crs == RdNewProjection.Crs) return RdNewProjection.ToWgs84(easting, northing);
        if (AustrianMeridian(crs) is { } meridian) return FromAustria(meridian, easting, northing);
        var (zone, south) = Zone(crs) ?? throw new ArgumentException("Unsupported CRS " + crs, nameof(crs));
        if (zone == 0) return (northing, easting);
        return Inverse(new Grid(A, F, (zone - 1) * 6 - 180 + 3, K0, FalseEasting, south ? FalseNorthingSouth : 0), easting, northing);
    }

    private static double? AustrianMeridian(string crs) => crs switch
    {
        "EPSG:31254" => 10 + 20 / 60.0,
        "EPSG:31255" => 13 + 20 / 60.0,
        "EPSG:31256" => 16 + 20 / 60.0,
        _ => null,
    };

    private static (double Latitude, double Longitude) FromAustria(double meridian, double easting, double northing)
    {
        var (latitude, longitude) = Inverse(new Grid(BesselA, BesselF, meridian, 1, 0, AustriaFalseNorthing), easting, northing);
        return Austria.Apply(latitude * Math.PI / 180, longitude * Math.PI / 180, BesselA, BesselF * (2 - BesselF));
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

    private static (double Latitude, double Longitude) Inverse(Grid grid, double easting, double northing)
    {
        var n = grid.F / (2 - grid.F);
        double n2 = n * n, n3 = n2 * n, n4 = n3 * n, n5 = n4 * n, n6 = n5 * n;
        var a = grid.A / (1 + n) * (1 + n2 / 4 + n4 / 64 + n6 / 256);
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
        var xi = (northing - grid.FalseNorthing) / (grid.K0 * a);
        var eta = (easting - grid.FalseEasting) / (grid.K0 * a);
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
        return (phi * 180 / Math.PI, grid.CentralMeridian + lambda * 180 / Math.PI);
    }
}
