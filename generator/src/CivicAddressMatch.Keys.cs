using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CivicPacks.Text;

public static partial class CivicAddressMatch
{
    private static readonly (Regex Pattern, string Replacement)[] StreetAbbreviations =
    {
        (new Regex(@"(?<![\p{L}\p{N}])v\.?\s?le(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Viale"),
        (new Regex(@"(?<![\p{L}\p{N}])c\.?\s?so(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Corso"),
        (new Regex(@"(?<![\p{L}\p{N}])p\.?\s?(?:zz|z)a(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Piazza"),
        (new Regex(@"(?<![\p{L}\p{N}])l\.?\s?go(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Largo"),
        (new Regex(@"(?<![\p{L}\p{N}])v\.?\s?lo(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Vicolo"),
        (new Regex(@"^v\.(?=\s)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Via"),
    };

    private static string ExpandLegacyStreetTypes(string query)
    {
        var expanded = query;
        foreach (var (pattern, replacement) in StreetAbbreviations)
        {
            expanded = pattern.Replace(expanded, replacement);
        }

        return expanded;
    }

    private static readonly Regex AccentMarks = new(@"\p{Mn}+", RegexOptions.Compiled);

    private static readonly Regex Separators = new(@"[^\p{L}\p{N}/]+", RegexOptions.Compiled);

    private static readonly Regex LetterSuffix = new(@"\b(\d+)\s*/\s*([a-z])\b", RegexOptions.Compiled);

    private static readonly Regex NumberSuffix = new(@"\b(\d{1,4})\s*/\s*(\d{1,3})\b", RegexOptions.Compiled);

    private static readonly Regex BisNumber = new(@"\A([0-9]{1,4})(?:\s*/\s*|\s*)bis\z", RegexOptions.Compiled);

    private static readonly Regex HouseNumber = new(@"\A[0-9]{1,4}(?:[a-z]|/[0-9]{1,3}|/?bis)?\z", RegexOptions.Compiled);

    public static bool IsCivicNumber(string normalized) => HouseNumber.IsMatch(normalized);

    public static string NormalizeCivicNumber(string? value) => BisNumber.Replace(Normalize(DecimalDigits(value ?? "")), "$1/bis");

    internal static string DecimalDigits(string text)
    {
        StringBuilder? converted = null;
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsAscii(text[index])) continue;
            var digit = CharUnicodeInfo.GetDecimalDigitValue(text, index);
            if (digit is < 0 or > 9) continue;
            converted ??= new StringBuilder(text.Length);
            converted.Append(text, start, index - start).Append((char)('0' + digit));
            if (char.IsHighSurrogate(text[index])) index++;
            start = index + 1;
        }
        return converted is null ? text : converted.Append(text, start, text.Length - start).ToString();
    }

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return NormalizeTokens(ExpandLegacyStreetTypes(value));
    }

    private static string NormalizeTokens(string value)
    {
        var folded = AccentMarks.Replace(value.Normalize(NormalizationForm.FormD), "")
            .ToLowerInvariant();
        folded = NumberSuffix.Replace(LetterSuffix.Replace(folded, "$1$2"), "$1/$2");
        return Separators.Replace(folded.Replace("ß", "ss").Replace("œ", "oe"), " ").Trim();
    }

    private static readonly Regex LeadingVia = new(@"^\s*v(?=\s+\p{L})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Piazzale = new(@"(?<![\p{L}\p{N}])p\.?\s?le(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DelimitedCivicWord = new(@"(,\s*)(?:civico|numero)\s*(?=[0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HouseNumberMarker = new(
        @"(?<![\p{L}\p{N}])(?:num\.?|nr\.?|n\.|n°)\s*(?=[0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ExpandStreetAbbreviations(string query)
    {
        var expanded = Piazzale.Replace(ExpandLegacyStreetTypes(query), "Piazzale");
        expanded = LeadingVia.Replace(expanded, "Via");
        return HouseNumberMarker.Replace(DelimitedCivicWord.Replace(expanded, "$1"), string.Empty);
    }

    public static string NormalizeQuery(string query) => NormalizeTokens(ExpandStreetAbbreviations(DecimalDigits(query)));
}
