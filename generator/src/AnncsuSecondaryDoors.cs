namespace CivicPacks.Format;

internal sealed class AnncsuSecondaryDoors
{
    private readonly HashSet<(int Street, int Civic, string Exponent)> plain = [];
    private readonly Dictionary<(int Street, int Civic, string Exponent), (AnncsuAccessRow Row, string Mark)> held = [];

    private static (int, int, string) Door(AnncsuAccessRow row) => (row.StreetId, row.CivicNumber, row.Exponent.ToUpperInvariant());

    public bool Read(AnncsuAccessRow row, string? mark)
    {
        if (mark is null)
        {
            plain.Add(Door(row));
            return true;
        }
        if (!held.TryGetValue(Door(row), out var best) || (string.CompareOrdinal(mark, best.Mark), row.AccessId).CompareTo((0, best.Row.AccessId)) < 0)
            held[Door(row)] = (row, mark);
        return false;
    }

    public IEnumerable<AnncsuAccessRow> Rest(Dictionary<string, int> counts, Dictionary<string, int>? offered, Dictionary<string, int> marked)
    {
        var only = held.Where(door => !plain.Contains(door.Key)).Select(door => door.Value.Row).OrderBy(row => row.AccessId).ToList();
        foreach (var row in only)
        {
            counts[row.Municipality] = counts.GetValueOrDefault(row.Municipality) + 1;
            marked[row.Municipality]--;
        }
        if (offered is not null)
            foreach (var (town, rows) in marked) offered[town] -= rows;
        return only;
    }
}
