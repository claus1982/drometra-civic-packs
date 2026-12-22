using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CivicPacks.Text;

namespace CivicPacks.Format;

public sealed record CivicMunicipalityIndexEntry(
    string ObjectPath, string Encoding, string SourceSnapshot, long DownloadBytes, long InstalledBytes, string Sha256Download,
    string Sha256Installed, int MunicipalityCount, int NameCount);

public static class CivicMunicipalityIndex
{
    public const string Header = "drometra-municipalities 1";
    public const string Attribution = "Elenco comuni italiani © ISTAT, CC BY 4.0";

    public sealed record Name(string Normalized, string Province, string Istat);

    public static IReadOnlyList<Name> FromIstatCsv(byte[] csv, int minimumMunicipalities = 7000)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(csv); }
        catch (DecoderFallbackException)
        {
            System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            text = System.Text.Encoding.GetEncoding(1252).GetString(csv);
        }
        var rows = Rows(text.TrimStart('﻿')).ToList();
        if (rows.Count < 2) throw new InvalidDataException("ISTAT list: no rows");
        int Column(string title) => rows[0].FindIndex(cell => cell.Replace('\n', ' ').Trim().StartsWith(title, StringComparison.Ordinal)) is var index and >= 0
            ? index : throw new InvalidDataException($"ISTAT list: no column «{title}»");
        var code = Column("Codice Comune formato alfanumerico");
        var italian = Column("Denominazione in italiano");
        var other = Column("Denominazione altra lingua");
        var province = Column("Sigla automobilistica");
        var names = new List<Name>();
        foreach (var row in rows.Skip(1))
        {
            if (row.Count <= Math.Max(Math.Max(code, italian), Math.Max(other, province)) || row[code].Trim().Length == 0) continue;
            var istat = row[code].Trim();
            var sigla = row[province].Trim().ToUpperInvariant();
            if (istat.Length != 6 || !istat.All(char.IsAsciiDigit) || sigla.Length != 2 || !sigla.All(char.IsAsciiLetterUpper))
                throw new InvalidDataException($"ISTAT list: bad row {istat}");
            foreach (var form in new[] { row[italian] }.Concat(row[other].Split('/')))
            {
                var normalized = CivicAddressMatch.Normalize(form);
                if (normalized.Length > 0) names.Add(new Name(normalized, sigla, istat));
            }
        }
        if (names.Select(name => name.Istat).Distinct().Count() < minimumMunicipalities) throw new InvalidDataException("ISTAT list: too few municipalities");
        return names.Distinct().OrderBy(name => name.Normalized, StringComparer.Ordinal).ThenBy(name => name.Province, StringComparer.Ordinal)
            .ThenBy(name => name.Istat, StringComparer.Ordinal).ToList();
    }

    public static byte[] Installed(IReadOnlyList<Name> names)
    {
        var text = new StringBuilder(Header).Append('\n');
        foreach (var name in names) text.Append(name.Normalized).Append('\t').Append(name.Province).Append('\t').Append(name.Istat).Append('\n');
        return new UTF8Encoding(false).GetBytes(text.ToString());
    }

    public static CivicMunicipalityIndexEntry Entry(byte[] installed, byte[] download, IReadOnlyList<Name> names, DateOnly snapshot)
    {
        var installedSha = Convert.ToHexStringLower(SHA256.HashData(installed));
        return new CivicMunicipalityIndexEntry(
            $"municipalities-it-{snapshot:yyyyMMdd}-{installedSha[..16]}.tsv.gz", "gzip",
            snapshot.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), download.LongLength, installed.LongLength,
            Convert.ToHexStringLower(SHA256.HashData(download)), installedSha, names.Select(name => name.Istat).Distinct().Count(), names.Count);
    }

    public static IReadOnlyDictionary<string, string[]> Homonyms(IReadOnlyList<Name> names) => names
        .GroupBy(name => name.Normalized, StringComparer.Ordinal)
        .Where(group => group.Select(name => name.Istat).Distinct().Count() > 1)
        .ToDictionary(group => group.Key, group => group.Select(name => name.Province).Distinct().Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    private static IEnumerable<List<string>> Rows(string text)
    {
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (quoted)
            {
                if (c == '"' && index + 1 < text.Length && text[index + 1] == '"') { cell.Append('"'); index++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ';') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r') { }
            else if (c == '\n')
            {
                row.Add(cell.ToString()); cell.Clear();
                if (row.Any(item => item.Length > 0)) yield return row;
                row = [];
            }
            else cell.Append(c);
        }
        row.Add(cell.ToString());
        if (row.Any(item => item.Length > 0)) yield return row;
    }
}
