namespace CivicPacks;

public static class CommandLineOptions
{
    public static bool Has(this string[] args, string option) => args.Contains(option, StringComparer.Ordinal);

    public static List<string> Values(this string[] args, string option) =>
        [.. args.Where(arg => arg.StartsWith(option, StringComparison.Ordinal)).Select(arg => arg[option.Length..])];

    public static string? Value(this string[] args, string option) => args.Values(option).SingleOrDefault();

    public static string Required(this string[] args, string option) =>
        args.Value(option) ?? throw new ArgumentException("Missing " + option);
}
