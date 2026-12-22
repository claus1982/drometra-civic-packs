using System.Globalization;
using System.Xml;

namespace CivicPacks.Foreign;

internal sealed class CartoCiudadNames
{
    public Dictionary<string, string> Streets { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Municipalities { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> PostCodes { get; } = new(StringComparer.Ordinal);
}

internal static class CartoCiudadGmlRows
{
    public const string Country = "ES";
    private const string Ad = "http://inspire.ec.europa.eu/schemas/ad/4.0";
    private const string Gml = "http://www.opengis.net/gml/3.2";
    private const string XLink = "http://www.w3.org/1999/xlink";

    private static readonly ForeignCivicRules.Box Peninsula = new(35.1, 44.0, -9.6, 4.6);
    private static readonly ForeignCivicRules.Box Canarias = new(27.4, 29.6, -18.4, -13.2);

    private static readonly HashSet<string> LowerWords = new(StringComparer.Ordinal)
    {
        "de", "del", "la", "las", "los", "el", "y", "e", "en", "a", "al", "d", "l", "i", "dels", "les", "da", "do", "das", "dos",
    };

    public static void ReadNames(Stream gml, CartoCiudadNames names, CancellationToken cancellationToken = default)
    {
        using var reader = XmlReader.Create(gml, Settings);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != Ad) continue;
            switch (reader.LocalName)
            {
                case "ThoroughfareName":
                {
                    var id = reader.GetAttribute("id", Gml) ?? throw new InvalidDataException("CartoCiudad street without id");
                    var text = FirstText(reader.ReadSubtree(), "text");
                    if (text is { Length: > 0 }) names.Streets[id] = Display(text);
                    break;
                }
                case "AdminUnitName":
                {
                    var id = reader.GetAttribute("id", Gml) ?? throw new InvalidDataException("CartoCiudad admin unit without id");
                    var text = FirstText(reader.ReadSubtree(), "text");
                    if (id.Contains("_MUN_", StringComparison.Ordinal) && text is { Length: > 0 }) names.Municipalities[id] = text;
                    break;
                }
                case "PostalDescriptor":
                {
                    var id = reader.GetAttribute("id", Gml) ?? throw new InvalidDataException("CartoCiudad postcode without id");
                    var code = FirstText(reader.ReadSubtree(), "postCode");
                    if (code is { Length: 5 } && code.All(char.IsAsciiDigit)) names.PostCodes[id] = code;
                    break;
                }
            }
        }
    }

    public static (string Province, int Region, string Municipality)? ParseMunicipality(string id)
    {
        var at = id.LastIndexOf("MUN_34", StringComparison.Ordinal);
        if (at < 0) return null;
        var digits = id[(at + 6)..];
        if (digits.Length != 9 || !digits.All(char.IsAsciiDigit)) return null;
        return (digits[2..4], int.Parse(digits[..2], NumberStyles.None, CultureInfo.InvariantCulture), digits[4..]);
    }

    public static IEnumerable<ForeignAccessRow> Read(Stream gml, string province, CartoCiudadNames names, ForeignStreetCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        if (catalog.Country != Country) throw new ArgumentException("Catalog of another country", nameof(catalog));
        if (province.Length != 2 || !province.All(char.IsAsciiDigit)) throw new ArgumentException("Provincia is two digits", nameof(province));
        var box = province is "35" or "38" ? Canarias : Peninsula;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var reader = XmlReader.Create(gml, Settings);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != Ad || reader.LocalName != "Address") continue;
            var address = Address(reader.ReadSubtree());
            if (address.LocalId is null || address.Municipality is null || address.Street is null)
                throw new InvalidDataException("Invalid CartoCiudad address");
            var municipality = ParseMunicipality(address.Municipality) ?? throw new InvalidDataException("Invalid CartoCiudad municipality");
            if (municipality.Province != province) throw new InvalidDataException("CartoCiudad address outside the archive provincia");
            if (!ForeignCivicRules.TryCivicNumber(address.Number ?? "", out var civic)) continue;
            var exponent = ForeignCivicRules.Exponent(address.Extension ?? "");
            if (exponent is null || !seen.Add(address.LocalId)) continue;
            if (!names.Streets.TryGetValue(address.Street, out var streetName) || !ForeignCivicRules.IsStreetName(streetName) ||
                !names.Municipalities.TryGetValue(address.Municipality, out var municipalityName))
                throw new InvalidDataException("CartoCiudad address names are missing");
            var streetId = catalog.Id(new ForeignStreet(Country, province, municipality.Municipality, municipalityName, streetName, null));
            var point = address.Position is { } position && position.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } parts
                ? ForeignCivicRules.Point(parts[0], parts[1], box) : null;
            var postCode = address.PostCode is { } postId && names.PostCodes.TryGetValue(postId, out var code) ? code : null;
            catalog.Counts[municipality.Municipality] = catalog.Counts.GetValueOrDefault(municipality.Municipality) + 1;
            yield return new ForeignAccessRow(Country, municipality.Region, province, ForeignCivicRules.AccessId(Country, address.LocalId),
                streetId, municipality.Municipality, civic, exponent, point?.Latitude, point?.Longitude,
                point.HasValue && address.Specification is "entrance" or "thoroughfareAccess" or "building", postCode);
        }
    }

    internal static string Display(string name)
    {
        var words = name.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < words.Length; index++)
        {
            if (index > 0 && LowerWords.Contains(words[index])) continue;
            words[index] = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(words[index]);
        }
        return string.Join(' ', words);
    }

    private sealed record ParsedAddress(string? LocalId, string? Position, string? Specification, string? Number, string? Extension,
        string? Municipality, string? Street, string? PostCode);

    private static ParsedAddress Address(XmlReader reader)
    {
        string? localId = null, position = null, specification = null, number = null, extension = null, municipality = null, street = null, postCode = null;
        string? designator = null;
        var inLocator = false;
        using (reader)
        {
            var moved = false;
            while (moved || reader.Read())
            {
                moved = false;
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.LocalName)
                {
                    case "localId" when localId is null:
                        localId = reader.ReadElementContentAsString().Trim();
                        moved = true;
                        break;
                    case "pos" when position is null:
                        position = reader.ReadElementContentAsString().Trim();
                        moved = true;
                        break;
                    case "specification" when reader.NamespaceURI == Ad:
                        specification = LastSegment(reader.GetAttribute("href", XLink));
                        break;
                    case "LocatorDesignator" when reader.NamespaceURI == Ad:
                        inLocator = true;
                        designator = null;
                        break;
                    case "designator" when reader.NamespaceURI == Ad && inLocator && !reader.IsEmptyElement:
                        designator = reader.ReadElementContentAsString().Trim();
                        moved = true;
                        break;
                    case "type" when reader.NamespaceURI == Ad && inLocator:
                        var kind = LastSegment(reader.GetAttribute("href", XLink));
                        if (kind == "addressNumber") number = designator;
                        else if (kind == "addressNumberExtension") extension = designator;
                        designator = null;
                        inLocator = false;
                        break;
                    case "component" when reader.NamespaceURI == Ad:
                        var href = reader.GetAttribute("href", XLink);
                        var hash = href?.LastIndexOf('#') ?? -1;
                        if (href is null || hash < 0) break;
                        var target = href[(hash + 1)..];
                        if (target.StartsWith("AD_ADMINUNITNAME_MUN_", StringComparison.Ordinal)) municipality = target;
                        else if (target.StartsWith("AD_THOROUGHFARENAME_", StringComparison.Ordinal)) street = target;
                        else if (target.StartsWith("AD_POSTALDESCRIPTOR_", StringComparison.Ordinal)) postCode = target;
                        break;
                }
            }
        }
        return new ParsedAddress(localId, position, specification, number, extension, municipality, street, postCode);
    }

    private static string? LastSegment(string? href) => href is null ? null : href[(href.LastIndexOf('/') + 1)..];

    private static string? FirstText(XmlReader reader, string localName)
    {
        using (reader)
        {
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == localName && !reader.IsEmptyElement)
                    return reader.ReadElementContentAsString().Trim();
        }
        return null;
    }

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreWhitespace = true,
    };
}
