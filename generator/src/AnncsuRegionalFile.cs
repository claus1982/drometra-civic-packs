using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace CivicPacks.Format;

internal sealed partial class AnncsuRegionalFile : IDisposable
{
    private readonly ZipArchive archive;

    public AnncsuRegionalFile(Stream hashedInput)
    {
        hashedInput.Position = 0;
        archive = new ZipArchive(hashedInput, ZipArchiveMode.Read, leaveOpen: true);
    }

    public ZipArchiveEntry Csv => archive.Entries.Count == 1
        ? archive.Entries[0]
        : throw new InvalidDataException("Invalid ANNCSU archive");

    public (int Region, DateOnly Published) Metadata => Parse(Csv.FullName);
    public int BackfillRegion => RegionForBackfill(Csv.FullName);
    public void Dispose() => archive.Dispose();

    public (int Region, DateOnly Published) RequireFresh(DateOnly today)
    {
        var source = Metadata;
        if (source.Published > today || source.Published.AddMonths(2) < today)
            throw new InvalidDataException("Unsupported or stale ANNCSU archive");
        return source;
    }

    private static readonly IReadOnlyDictionary<string, int> RegionCodes = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["PIEM"] = 1, ["VALL"] = 2, ["LOMB"] = 3, ["TREN"] = 4, ["VENE"] = 5, ["FRIU"] = 6, ["LIGU"] = 7, ["EMIL"] = 8,
        ["TOSC"] = 9, ["UMBR"] = 10, ["MARC"] = 11, ["LAZI"] = 12, ["ABRU"] = 13, ["MOLI"] = 14, ["CAMP"] = 15, ["PUGL"] = 16,
        ["BASI"] = 17, ["CALA"] = 18, ["SICI"] = 19, ["SARD"] = 20,
    };

    [GeneratedRegex(@"\AINDIR_([A-Z]{4})_(\d{8})\.csv\z")]
    private static partial Regex EntryName();

    public static (int Region, DateOnly Published) Parse(string entry)
    {
        var (region, stamp) = Split(entry);
        if (!DateOnly.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new InvalidDataException("Invalid ANNCSU archive name");
        return (region, date);
    }

    public static int RegionForBackfill(string entry) => Split(entry).Region;

    private static (int Region, string Stamp) Split(string entry)
    {
        var name = EntryName().Match(entry);
        if (!name.Success || !RegionCodes.TryGetValue(name.Groups[1].Value, out var region))
            throw new InvalidDataException("Invalid ANNCSU archive name");
        return (region, name.Groups[2].Value);
    }
}
