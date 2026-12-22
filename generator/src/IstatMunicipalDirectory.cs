using System.Globalization;
using System.IO.Compression;

namespace CivicPacks.Format;

internal sealed record IstatMunicipality(string Code, int Region, string Name, string? AlternateName, string Province);

internal static class IstatMunicipalDirectory
{
    private static readonly Lazy<IReadOnlyDictionary<string, IstatMunicipality>> Municipalities = new(Load);

    public static bool TryGet(string code, out IstatMunicipality municipality) =>
        Municipalities.Value.TryGetValue(code, out municipality!);

    public static int Count => Municipalities.Value.Count;

    private static Dictionary<string, IstatMunicipality> Load()
    {
        using var resource = typeof(IstatMunicipalDirectory).Assembly
            .GetManifestResourceStream("CivicPacks.Data.istat-municipal-codes.tsv.gz")
            ?? throw new InvalidDataException("The ISTAT municipality list is missing.");
        using var archive = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(archive);
        var municipalities = new Dictionary<string, IstatMunicipality>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            if (fields.Length != 5 || fields[0].Length != 6 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var region) ||
                fields[2].Length == 0 || fields[4].Length != 2 || !municipalities.TryAdd(fields[0],
                    new IstatMunicipality(fields[0], region, fields[2], fields[3].Length == 0 ? null : fields[3], fields[4])))
                throw new InvalidDataException("The ISTAT municipality list is malformed.");
        }
        return municipalities;
    }
}
