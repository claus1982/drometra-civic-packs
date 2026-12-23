namespace CivicPacks.Foreign;

internal static class ForeignAccessMerge
{
    public const double MaximumSpreadMeters = 1000;

    private const double Meters = 0.011132;

    public static List<ForeignAccessRow> SameAddress(IReadOnlyList<ForeignAccessRow> rows) =>
        [.. rows.GroupBy(row => (row.StreetId, row.Municipality, row.CivicNumber, row.Exponent, row.PostalCode)).Select(Merge)];

    private static ForeignAccessRow Merge<TKey>(IGrouping<TKey, ForeignAccessRow> group)
    {
        var first = group.MinBy(row => row.AccessId);
        var points = group.Where(row => row.LatitudeE7.HasValue).ToList();
        if (points.Count == 0) return first;
        var latitude = points.Average(row => (double)row.LatitudeE7!.Value);
        var longitude = points.Average(row => (double)row.LongitudeE7!.Value);
        var scale = Math.Cos(latitude * 1e-7 * Math.PI / 180);
        double Distance(ForeignAccessRow row) =>
            Meters * Math.Sqrt(Math.Pow(row.LatitudeE7!.Value - latitude, 2) + Math.Pow((row.LongitudeE7!.Value - longitude) * scale, 2));
        if (points.Max(Distance) > MaximumSpreadMeters / 2)
            return first with { LatitudeE7 = null, LongitudeE7 = null, Precise = false };
        var middle = points.OrderBy(Distance).ThenBy(row => row.AccessId).First();
        return first with { LatitudeE7 = middle.LatitudeE7, LongitudeE7 = middle.LongitudeE7, Precise = middle.Precise };
    }
}
