namespace CivicPacks.Foreign;

internal readonly record struct SevenParameterShift(double Tx, double Ty, double Tz, double Rx, double Ry, double Rz, double Scale,
    double TargetFlattening)
{
    private const double TargetA = 6378137.0;

    public (double Latitude, double Longitude) Apply(double phi, double lambda, double sourceA, double sourceE2)
    {
        var (x2, y2, z2) = Shifted(Centred(phi, lambda, sourceA, sourceE2));

        var e2 = TargetFlattening * (2 - TargetFlattening);
        var p = Math.Sqrt(x2 * x2 + y2 * y2);
        var latitude = Math.Atan2(z2, p * (1 - e2));
        for (var i = 0; i < 10; i++)
        {
            var normal = TargetA / Math.Sqrt(1 - e2 * Math.Pow(Math.Sin(latitude), 2));
            latitude = Math.Atan2(z2 + e2 * normal * Math.Sin(latitude), p);
        }
        return (latitude * 180 / Math.PI, Math.Atan2(y2, x2) * 180 / Math.PI);
    }

    private static (double X, double Y, double Z) Centred(double phi, double lambda, double a, double e2)
    {
        var normal = a / Math.Sqrt(1 - e2 * Math.Pow(Math.Sin(phi), 2));
        return (normal * Math.Cos(phi) * Math.Cos(lambda), normal * Math.Cos(phi) * Math.Sin(lambda), normal * (1 - e2) * Math.Sin(phi));
    }

    private (double X, double Y, double Z) Shifted((double X, double Y, double Z) point) => (
        Tx + (1 + Scale) * (point.X - Rz * point.Y + Ry * point.Z),
        Ty + (1 + Scale) * (Rz * point.X + point.Y - Rx * point.Z),
        Tz + (1 + Scale) * (-Ry * point.X + Rx * point.Y + point.Z));
}
