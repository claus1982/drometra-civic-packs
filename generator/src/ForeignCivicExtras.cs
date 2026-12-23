using CivicPacks.Format;

namespace CivicPacks.Foreign;

internal static class ForeignCivicExtras
{
    private readonly record struct Key(int Municipality, string Street, string Locality, int Civic, string Exponent);

    public static byte[]? Of(CivicShardImage pack, IReadOnlyList<ForeignAccessRow> rows, ForeignStreetCatalog catalog)
    {
        var waiting = rows.OrderBy(row => row.AccessId).GroupBy(row => KeyOf(row, catalog))
            .ToDictionary(group => group.Key, group => new Queue<ForeignAccessRow>(group));
        using var reader = CivicPackReader.Load(pack.Content, pack.Sha256);
        var firstAccess = new List<int> { 0 };
        var postcodes = new List<string?>(rows.Count);
        var names = new List<(int, string)>();
        for (var street = 0; street < reader.Shard.StreetCount; street++)
        {
            var (first, end) = reader.Accesses(street);
            firstAccess.Add(end);
            var catalogId = 0;
            if (!reader.Shard.TryGetStreet(street, out var road) || !reader.Shard.TryGetMunicipality(road.Municipality, out var town))
                throw new InvalidDataException("Unreadable street");
            var (name, locality) = (reader.Shard.StreetName(street), System.Text.Encoding.UTF8.GetString(reader.Shard.StreetLocalityUtf8(street)));
            for (var index = first; index < end; index++)
            {
                if (!reader.TryGetAccess(index, street, out var access)) throw new InvalidDataException("Unreadable access");
                var exponent = access.Exponent == 0 ? "" : reader.ExponentRaw(access.Exponent);
                if (!waiting.TryGetValue(new Key(town.IstatCode, name, locality, access.CivicNumber, exponent), out var queue) || queue.Count == 0)
                    throw new InvalidDataException("A pack access without its row");
                var row = queue.Dequeue();
                postcodes.Add(row.PostalCode);
                catalogId = row.StreetId;
            }
            if (end > first) names.AddRange(catalog.OtherNames(catalogId).Select(other => (street, other)));
        }
        return CivicExtrasFormat.Build(pack.Sha256, firstAccess, postcodes, names);
    }

    private static Key KeyOf(ForeignAccessRow row, ForeignStreetCatalog catalog)
    {
        var street = catalog.Streets[row.StreetId];
        var municipality = int.Parse(ForeignCivicPackGenerator.MunicipalityCode(row.Country, street.Municipality),
            System.Globalization.CultureInfo.InvariantCulture);
        return new Key(municipality, street.Name, street.Locality ?? "", row.CivicNumber, row.Exponent);
    }
}
