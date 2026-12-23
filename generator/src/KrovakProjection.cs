namespace CivicPacks.Foreign;

internal static class KrovakProjection
{
    private const double BesselA = 6377397.155;
    private const double BesselF = 1 / 299.1528128;
    private const double Degree = Math.PI / 180;
    private const double ArcSecond = Degree / 3600;

    private static readonly SevenParameterShift Datum =
        new(570.8, 85.7, 462.8, 4.998 * ArcSecond, 1.587 * ArcSecond, 5.261 * ArcSecond, 3.56e-6, 1 / 298.257223563);

    private static readonly double E2 = BesselF * (2 - BesselF);
    private static readonly double E = Math.Sqrt(E2);
    private static readonly double PhiC = 49.5 * Degree;
    private static readonly double Lambda0 = (24 + 50.0 / 60) * Degree; // 42°30' east of Ferro, from Greenwich
    private static readonly double AlphaC = 30.28813975277778 * Degree;
    private static readonly double PhiP = 78.5 * Degree;
    private const double Kp = 0.9999;

    private static readonly double A = BesselA * Math.Sqrt(1 - E2) / (1 - E2 * Math.Pow(Math.Sin(PhiC), 2));
    private static readonly double B = Math.Sqrt(1 + E2 * Math.Pow(Math.Cos(PhiC), 4) / (1 - E2));
    private static readonly double G0 = Math.Asin(Math.Sin(PhiC) / B);
    private static readonly double T0 = Math.Tan(Math.PI / 4 + G0 / 2) *
        Math.Pow((1 + E * Math.Sin(PhiC)) / (1 - E * Math.Sin(PhiC)), E * B / 2) / Math.Pow(Math.Tan(Math.PI / 4 + PhiC / 2), B);
    private static readonly double N = Math.Sin(PhiP);
    private static readonly double R0 = Kp * A / Math.Tan(PhiP);

    public static (double Latitude, double Longitude) ToWgs84(double y, double x)
    {
        var (phi, lambda) = ToBessel(y, x);
        return Datum.Apply(phi, lambda, BesselA, E2);
    }

    private static (double Phi, double Lambda) ToBessel(double y, double x)
    {
        var r = Math.Sqrt(x * x + y * y);
        var theta = Math.Atan2(y, x);
        var d = theta / N;
        var t = 2 * (Math.Atan(Math.Pow(R0 / r, 1 / N) * Math.Tan(Math.PI / 4 + PhiP / 2)) - Math.PI / 4);
        var u = Math.Asin(Math.Cos(AlphaC) * Math.Sin(t) - Math.Sin(AlphaC) * Math.Cos(t) * Math.Cos(d));
        var v = Math.Asin(Math.Cos(t) * Math.Sin(d) / Math.Cos(u));
        var lambda = Lambda0 - v / B;
        var phi = u;
        for (var i = 0; i < 10; i++)
        {
            var sin = Math.Sin(phi);
            phi = 2 * (Math.Atan(Math.Pow(T0, -1 / B) * Math.Pow(Math.Tan(u / 2 + Math.PI / 4), 1 / B) *
                Math.Pow((1 + E * sin) / (1 - E * sin), E / 2)) - Math.PI / 4);
        }
        return (phi, lambda);
    }
}
