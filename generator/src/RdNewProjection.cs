namespace CivicPacks.Foreign;

internal static class RdNewProjection
{
    public const string Crs = "EPSG:28992";

    private const double
        BesselA = 6377397.155, BesselF = 1 / 299.1528128,
        K0 = 0.9999079, FalseEasting = 155000.0, FalseNorthing = 463000.0,
        Lambda0 = (5 + 23 / 60.0 + 15.5 / 3600.0) * Math.PI / 180,
        Phi0 = (52 + 9 / 60.0 + 22.178 / 3600.0) * Math.PI / 180,
        Arcsecond = Math.PI / 180 / 3600,
        Tx = 565.4171, Ty = 50.3319, Tz = 465.5524,
        Rx = -0.398957388243134 * Arcsecond, Ry = 0.343987817378283 * Arcsecond, Rz = -1.87740163998045 * Arcsecond,
        Scale = 4.0725e-6;

    private static readonly SevenParameterShift Datum = new(Tx, Ty, Tz, Rx, Ry, Rz, Scale, 1 / 298.257222101);

    private const double E2 = BesselF * (2 - BesselF);
    private static readonly double E = Math.Sqrt(E2);
    private static readonly Sphere Gauss = Sphere.Create();

    private readonly record struct Sphere(double Radius, double N, double C, double Chi0)
    {
        public static Sphere Create()
        {
            var sin = Math.Sin(Phi0);
            var radius = BesselA * Math.Sqrt(1 - E2) / (1 - E2 * sin * sin);
            var n = Math.Sqrt(1 + E2 * Math.Pow(Math.Cos(Phi0), 4) / (1 - E2));
            var w1 = Math.Pow((1 + sin) / (1 - sin) * Math.Pow((1 - E * sin) / (1 + E * sin), E), n);
            var chi = (w1 - 1) / (w1 + 1);
            var c = (n + sin) * (1 - chi) / ((n - sin) * (1 + chi));
            var w2 = c * w1;
            return new Sphere(radius, n, c, Math.Asin((w2 - 1) / (w2 + 1)));
        }
    }

    public static (double Latitude, double Longitude) ToWgs84(double easting, double northing)
    {
        var point = Bessel(easting, northing);
        return Datum.Apply(point.Phi, point.Lambda, BesselA, E2);
    }

    private readonly record struct Geodetic(double Phi, double Lambda);

    private static Geodetic Bessel(double easting, double northing)
    {
        var g = 2 * Gauss.Radius * K0 * Math.Tan(Math.PI / 4 - Gauss.Chi0 / 2);
        var h = 4 * Gauss.Radius * K0 * Math.Tan(Gauss.Chi0) + g;
        double dx = easting - FalseEasting, dy = northing - FalseNorthing;
        var i = Math.Atan(dx / (h + dy));
        var j = Math.Atan(dx / (g - dy)) - i;
        var chi = Gauss.Chi0 + 2 * Math.Atan((dy - dx * Math.Tan(j / 2)) / (2 * Gauss.Radius * K0));
        var longitude = (j + 2 * i) / Gauss.N + Lambda0;
        var psi = 0.5 * Math.Log((1 + Math.Sin(chi)) / (Gauss.C * (1 - Math.Sin(chi)))) / Gauss.N;
        var phi = 2 * Math.Atan(Math.Exp(psi)) - Math.PI / 2;
        for (var step = 0; step < 12; step++)
        {
            var sin = Math.Sin(phi);
            var iso = Math.Log(Math.Tan(phi / 2 + Math.PI / 4) * Math.Pow((1 - E * sin) / (1 + E * sin), E / 2));
            var correction = (iso - psi) * Math.Cos(phi) * (1 - E2 * sin * sin) / (1 - E2);
            phi -= correction;
            if (Math.Abs(correction) < 1e-14) break;
        }
        return new Geodetic(phi, longitude);
    }

}
