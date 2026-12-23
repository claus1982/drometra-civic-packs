using System.IO.Compression;
using CivicPacks.Format;

namespace CivicPacks.Foreign;

public sealed record ForeignCivicExtrasEntry(string ObjectPath, string Encoding, long DownloadBytes, long InstalledBytes,
    string Sha256Download, string Sha256Installed);

internal static class CivicExtrasFiles
{
    public static ForeignCivicExtrasEntry? Write(ForeignCivicPackOutput pack, string directory, TextWriter log)
    {
        if (pack.Extras is not { } installed) return null;
        var download = CivicPackGenerator.Compress(installed);
        var sha = ForeignCivicPackGenerator.Hex(installed);
        var name = $"civic-{pack.Country.ToLowerInvariant()}-{pack.Area.ToLowerInvariant()}-{pack.Generation}-{sha[..16]}.extras.gz";
        Publish(directory, name, download);
        log.WriteLine($"{name}: installed {installed.Length} B, download {download.Length} B");
        return new ForeignCivicExtrasEntry(name, "gzip", download.LongLength, installed.LongLength, ForeignCivicPackGenerator.Hex(download), sha);
    }

    public static void Publish(string directory, string name, byte[] content)
    {
        CivicPackCommand.RefuseOtherBytes(directory, name, content);
        var path = Path.Combine(directory, name);
        if (!File.Exists(path)) CivicPackCommand.WriteNew(path, content);
    }

    public static void Verify(ForeignCivicPackEntry entry, string directory)
    {
        if (entry.Extras is not { } extras) return;
        var download = File.ReadAllBytes(Path.Combine(directory, extras.ObjectPath));
        if (download.LongLength != extras.DownloadBytes || ForeignCivicPackGenerator.Hex(download) != extras.Sha256Download)
            throw new InvalidDataException("extras download hash");
        using var gzip = new GZipStream(new MemoryStream(download), CompressionMode.Decompress);
        var buffer = new MemoryStream();
        gzip.CopyTo(buffer);
        var installed = buffer.ToArray();
        if (installed.LongLength != extras.InstalledBytes || ForeignCivicPackGenerator.Hex(installed) != extras.Sha256Installed)
            throw new InvalidDataException("extras installed hash");
        var reader = CivicExtrasReader.Load(installed, Convert.FromHexString(entry.Sha256Installed));
        if (reader.StreetCount != entry.StreetCount || reader.AccessCount != entry.AccessCount)
            throw new InvalidDataException("extras counts");
    }
}
