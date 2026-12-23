namespace CivicPacks.Foreign;

internal sealed class TableHeader(string[] fields, string dataset)
{
    private readonly List<string> names = [.. fields.Select(field => field.TrimStart('\uFEFF'))];

    public int Required(string name) =>
        names.IndexOf(name) is var at and >= 0 ? at : throw new InvalidDataException($"{dataset} table has no column {name}");

    public int Optional(string name) => name.Length == 0 ? -1 : Required(name);
}
