using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CivicPacks.Text;
using CivicPacks.Geo;

namespace CivicPacks.Format;

internal sealed record CivicShardMunicipalityInput(
    string Code, string Name, string? AlternateName, string Province, double South, double West, double North, double East);

internal sealed record CivicShardStreetInput(
    int StreetId, string MunicipalityCode, string Name, string? Locality, CivicShardAccess? Representative, bool Retired);

internal readonly record struct CivicShardAccess(long AccessId, double Latitude, double Longitude);

internal sealed record CivicShardImage(byte[] Content, byte[] Sha256);

internal static class CivicShardBuilder
{
    private readonly record struct Town(int Code, byte[] Name, byte[] Normalized, byte[] Alternate, byte[] NormalizedAlternate,
        byte Province0, byte Province1, int South, int West, int North, int East);

    private readonly record struct Road(int Id, int Town, byte[] Key, byte[] Name, byte[] Locality, int TypeLength,
        CivicShardAccess? Access, bool Retired);

    private readonly record struct Entry(int Street, int Start);

    private record struct Node(int FirstEdge, int EdgeCount, int FirstPosting, int PostingCount, int Depth);

    private readonly record struct Edge(int Label, int Length, int Child);

    private readonly record struct Pending(int Low, int High, int Depth);

    public static CivicShardImage Build(int regionCode, long generation,
        IEnumerable<CivicShardMunicipalityInput> municipalities, IEnumerable<CivicShardStreetInput> streets, bool nationalCodes = false)
    {
        var towns = municipalities.Select(town => ToTown(town, nationalCodes)).ToArray();
        Array.Sort(towns, CompareTowns);
        var townIndex = new Dictionary<int, int>(towns.Length);
        for (var index = 0; index < towns.Length; index++)
            if (!townIndex.TryAdd(towns[index].Code, index))
                throw new ArgumentException("Duplicate municipality code", nameof(municipalities));

        var ids = new HashSet<int>();
        var roads = streets.Select(street =>
        {
            if (!ids.Add(street.StreetId)) throw new ArgumentException("Duplicate street id", nameof(streets));
            return ToRoad(street, townIndex, nationalCodes);
        }).ToArray();
        Array.Sort(roads, (left, right) =>
        {
            var order = left.Town.CompareTo(right.Town);
            if (order == 0) order = left.Key.AsSpan().SequenceCompareTo(right.Key);
            return order != 0 ? order : left.Id.CompareTo(right.Id);
        });

        var keyOffsets = new int[roads.Length];
        long labelBytes = 0;
        for (var index = 0; index < roads.Length; index++)
        {
            keyOffsets[index] = (int)labelBytes;
            labelBytes += roads[index].Key.Length;
            if (labelBytes > int.MaxValue) throw new ArgumentException("Shard too large", nameof(streets));
        }
        var labels = new byte[labelBytes];
        for (var index = 0; index < roads.Length; index++) roads[index].Key.CopyTo(labels, keyOffsets[index]);

        var nodes = new List<Node>();
        var edges = new List<Edge>();
        var postings = new List<int>();
        var roots = new int[towns.Length];
        var firstStreets = new int[towns.Length];
        var streetCounts = new int[towns.Length];
        var entries = new List<Entry>();
        var pending = new List<Pending>();
        var comparer = new EntryComparer(labels, keyOffsets, roads);
        var street = 0;
        for (var town = 0; town < towns.Length; town++)
        {
            firstStreets[town] = street;
            entries.Clear();
            for (; street < roads.Length && roads[street].Town == town; street++)
            {
                var key = roads[street].Key;
                entries.Add(new Entry(street, 0));
                for (var at = 0; at < key.Length; at++)
                    if (key[at] == (byte)' ') entries.Add(new Entry(street, at + 1));
            }
            streetCounts[town] = street - firstStreets[town];
            CollectionsMarshal.AsSpan(entries).Sort(comparer);
            roots[town] = nodes.Count;
            AddTrie(entries, labels, keyOffsets, roads, nodes, edges, postings, pending);
        }

        long nameBytes = 0;
        foreach (var town in towns)
            nameBytes += town.Name.Length + town.Normalized.Length + town.Alternate.Length + town.NormalizedAlternate.Length;
        foreach (var road in roads) nameBytes += road.Name.Length + road.Locality.Length;

        var length = CivicShardFormat.Length(towns.Length, roads.Length, nodes.Count, edges.Count, postings.Count, labelBytes, nameBytes);
        if (length > int.MaxValue) throw new ArgumentException("Shard too large", nameof(streets));
        var content = new byte[length];
        var span = content.AsSpan();

        var offsets = new long[CivicShardFormat.SectionCount];
        offsets[0] = CivicShardFormat.HeaderSize;
        offsets[1] = offsets[0] + (long)CivicShardFormat.MunicipalitySize * towns.Length;
        offsets[2] = offsets[1] + (long)CivicShardFormat.StreetSize * roads.Length;
        offsets[3] = offsets[2] + (long)CivicShardFormat.NodeSize * nodes.Count;
        offsets[4] = offsets[3] + (long)CivicShardFormat.EdgeSize * edges.Count;
        offsets[5] = offsets[4] + (long)CivicShardFormat.PostingSize * postings.Count;
        offsets[6] = offsets[5] + labelBytes;

        CivicShardFormat.Magic.CopyTo(span);
        WriteInt(span, CivicShardFormat.VersionAt, CivicShardFormat.FormatVersion);
        WriteInt(span, CivicShardFormat.HeaderSizeAt, CivicShardFormat.HeaderSize);
        WriteInt(span, CivicShardFormat.RegionAt, regionCode);
        BinaryPrimitives.WriteInt64LittleEndian(span[CivicShardFormat.GenerationAt..], generation);
        int[] counts = [towns.Length, roads.Length, nodes.Count, edges.Count, postings.Count, (int)labelBytes, (int)nameBytes];
        for (var index = 0; index < counts.Length; index++) WriteInt(span, CivicShardFormat.CountsAt + 4 * index, counts[index]);
        for (var index = 0; index < offsets.Length; index++)
            BinaryPrimitives.WriteInt64LittleEndian(span[(CivicShardFormat.OffsetsAt + 8 * index)..], offsets[index]);
        BinaryPrimitives.WriteInt64LittleEndian(span[CivicShardFormat.TotalLengthAt..], length);

        var names = (int)offsets[6];
        var nameAt = 0;
        for (var index = 0; index < towns.Length; index++)
        {
            var town = towns[index];
            var record = span.Slice((int)offsets[0] + index * CivicShardFormat.MunicipalitySize, CivicShardFormat.MunicipalitySize);
            WriteInt(record, CivicShardFormat.MunicipalityCodeAt, town.Code);
            WriteInt(record, CivicShardFormat.MunicipalityRootAt, roots[index]);
            WriteInt(record, CivicShardFormat.MunicipalityFirstStreetAt, firstStreets[index]);
            WriteInt(record, CivicShardFormat.MunicipalityStreetCountAt, streetCounts[index]);
            WriteInt(record, CivicShardFormat.MunicipalitySouthAt, town.South);
            WriteInt(record, CivicShardFormat.MunicipalityWestAt, town.West);
            WriteInt(record, CivicShardFormat.MunicipalityNorthAt, town.North);
            WriteInt(record, CivicShardFormat.MunicipalityEastAt, town.East);
            WriteInt(record, CivicShardFormat.MunicipalityNamesAt, nameAt);
            WriteShort(record, CivicShardFormat.MunicipalityNameLengthAt, town.Name.Length);
            WriteShort(record, CivicShardFormat.MunicipalityNormalizedLengthAt, town.Normalized.Length);
            WriteShort(record, CivicShardFormat.MunicipalityAlternateLengthAt, town.Alternate.Length);
            WriteShort(record, CivicShardFormat.MunicipalityNormalizedAlternateLengthAt, town.NormalizedAlternate.Length);
            record[CivicShardFormat.MunicipalityProvinceAt] = town.Province0;
            record[CivicShardFormat.MunicipalityProvinceAt + 1] = town.Province1;
            foreach (var text in new[] { town.Name, town.Normalized, town.Alternate, town.NormalizedAlternate })
            {
                text.CopyTo(span[(names + nameAt)..]);
                nameAt += text.Length;
            }
        }

        for (var index = 0; index < roads.Length; index++)
        {
            var road = roads[index];
            var record = span.Slice((int)offsets[1] + index * CivicShardFormat.StreetSize, CivicShardFormat.StreetSize);
            WriteInt(record, CivicShardFormat.StreetIdAt, road.Id);
            WriteInt(record, CivicShardFormat.StreetNameAt, nameAt);
            road.Name.CopyTo(span[(names + nameAt)..]);
            nameAt += road.Name.Length;
            WriteInt(record, CivicShardFormat.StreetLocalityAt, nameAt);
            road.Locality.CopyTo(span[(names + nameAt)..]);
            nameAt += road.Locality.Length;
            var flags = road.Retired ? CivicShardFormat.Retired : (byte)0;
            if (road.Access is { } access)
            {
                flags |= CivicShardFormat.HasPoint;
                BinaryPrimitives.WriteInt64LittleEndian(record[CivicShardFormat.StreetAccessAt..], access.AccessId);
                WriteInt(record, CivicShardFormat.StreetLatitudeAt, CivicShardFormat.ToE7(access.Latitude));
                WriteInt(record, CivicShardFormat.StreetLongitudeAt, CivicShardFormat.ToE7(access.Longitude));
            }
            WriteInt(record, CivicShardFormat.StreetMunicipalityAt, road.Town);
            WriteInt(record, CivicShardFormat.StreetKeyAt, keyOffsets[index]);
            WriteShort(record, CivicShardFormat.StreetKeyLengthAt, road.Key.Length);
            WriteShort(record, CivicShardFormat.StreetNameLengthAt, road.Name.Length);
            WriteShort(record, CivicShardFormat.StreetLocalityLengthAt, road.Locality.Length);
            record[CivicShardFormat.StreetTypeLengthAt] = (byte)road.TypeLength;
            record[CivicShardFormat.StreetFlagsAt] = flags;
        }

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            var record = span.Slice((int)offsets[2] + index * CivicShardFormat.NodeSize, CivicShardFormat.NodeSize);
            WriteInt(record, CivicShardFormat.NodeFirstEdgeAt, node.FirstEdge);
            WriteInt(record, CivicShardFormat.NodeEdgeCountAt, node.EdgeCount);
            WriteInt(record, CivicShardFormat.NodeFirstPostingAt, node.FirstPosting);
            WriteInt(record, CivicShardFormat.NodePostingCountAt, node.PostingCount);
            WriteShort(record, CivicShardFormat.NodeDepthAt, node.Depth);
        }

        for (var index = 0; index < edges.Count; index++)
        {
            var edge = edges[index];
            var record = span.Slice((int)offsets[3] + index * CivicShardFormat.EdgeSize, CivicShardFormat.EdgeSize);
            WriteInt(record, CivicShardFormat.EdgeLabelAt, edge.Label);
            WriteShort(record, CivicShardFormat.EdgeLabelLengthAt, edge.Length);
            WriteInt(record, CivicShardFormat.EdgeChildAt, edge.Child);
        }

        for (var index = 0; index < postings.Count; index++)
            WriteInt(span, (int)offsets[4] + index * CivicShardFormat.PostingSize, postings[index]);
        labels.CopyTo(span[(int)offsets[5]..]);

        return new CivicShardImage(content, SHA256.HashData(content));
    }

    private static void AddTrie(List<Entry> entries, byte[] labels, int[] keyOffsets, Road[] roads,
        List<Node> nodes, List<Edge> edges, List<int> postings, List<Pending> pending)
    {
        var first = nodes.Count;
        pending.Clear();
        pending.Add(new Pending(0, entries.Count, 0));
        nodes.Add(default);
        for (var current = 0; current < pending.Count; current++)
        {
            var (low, high, depth) = pending[current];
            var node = new Node(edges.Count, 0, postings.Count, 0, depth);
            while (low < high && Remaining(entries[low]) == depth)
            {
                postings.Add(entries[low].Street);
                low++;
            }
            while (low < high)
            {
                var head = Bytes(entries[low]);
                var scalar = CivicShardFormat.ScalarLength(head[depth]);
                var end = low + 1;
                while (end < high && Bytes(entries[end]).Length >= depth + scalar &&
                       Bytes(entries[end]).Slice(depth, scalar).SequenceEqual(head.Slice(depth, scalar)))
                    end++;
                var last = Bytes(entries[end - 1]);
                var split = depth + head[depth..].CommonPrefixLength(last[depth..]);
                while (split < head.Length && (head[split] & 0xC0) == 0x80) split--;
                edges.Add(new Edge(keyOffsets[entries[low].Street] + entries[low].Start + depth, split - depth, first + pending.Count));
                pending.Add(new Pending(low, end, split));
                nodes.Add(default);
                low = end;
            }
            nodes[first + current] = node with
            {
                EdgeCount = edges.Count - node.FirstEdge,
                PostingCount = postings.Count - node.FirstPosting,
            };
        }

        ReadOnlySpan<byte> Bytes(Entry entry) =>
            labels.AsSpan(keyOffsets[entry.Street] + entry.Start, roads[entry.Street].Key.Length - entry.Start);

        int Remaining(Entry entry) => roads[entry.Street].Key.Length - entry.Start;
    }

    private sealed class EntryComparer(byte[] labels, int[] keyOffsets, Road[] roads) : IComparer<Entry>
    {
        public int Compare(Entry left, Entry right)
        {
            var order = Suffix(left).SequenceCompareTo(Suffix(right));
            return order != 0 ? order : left.Street.CompareTo(right.Street);
        }

        private ReadOnlySpan<byte> Suffix(Entry entry) =>
            labels.AsSpan(keyOffsets[entry.Street] + entry.Start, roads[entry.Street].Key.Length - entry.Start);
    }

    private static int CompareTowns(Town left, Town right)
    {
        var order = left.Normalized.AsSpan().SequenceCompareTo(right.Normalized);
        if (order == 0) order = left.Province0.CompareTo(right.Province0);
        if (order == 0) order = left.Province1.CompareTo(right.Province1);
        return order != 0 ? order : left.Code.CompareTo(right.Code);
    }

    private static bool TryCode(string? text, bool nationalCodes, out int code)
    {
        code = 0;
        return text is { Length: > 0 } && (nationalCodes ? text.Length <= 9 : text.Length == 6) && text.All(char.IsAsciiDigit) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out code) && (!nationalCodes || code > 0);
    }

    private static Town ToTown(CivicShardMunicipalityInput input, bool nationalCodes)
    {
        if (!TryCode(input.Code, nationalCodes, out var code))
            throw new ArgumentException(nationalCodes ? "Municipality code must be one to nine digits" : "Municipality code must be six ISTAT digits", nameof(input));
        var normalized = Utf8(CivicAddressMatch.Normalize(input.Name), "Municipality name");
        if (normalized.Length == 0) throw new ArgumentException("Empty municipality name", nameof(input));
        var alternate = string.IsNullOrWhiteSpace(input.AlternateName) ? "" : input.AlternateName;
        if (input.Province is not { Length: 2 } || !input.Province.All(char.IsAsciiLetter))
            throw new ArgumentException("Province must be a two-letter sigla", nameof(input));
        if (!new AddressSearchBias.GeoBox(input.South, input.West, input.North, input.East).IsOnEarth())
            throw new ArgumentException("Invalid municipality box", nameof(input));
        var province = input.Province.ToUpperInvariant();
        return new Town(code,
            Utf8(input.Name, "Municipality name"), normalized, Utf8(alternate, "Municipality name"),
            Utf8(CivicAddressMatch.Normalize(alternate), "Municipality name"), (byte)province[0], (byte)province[1],
            CivicShardFormat.ToE7Floor(input.South), CivicShardFormat.ToE7Floor(input.West),
            CivicShardFormat.ToE7Ceiling(input.North), CivicShardFormat.ToE7Ceiling(input.East));
    }

    private static Road ToRoad(CivicShardStreetInput input, Dictionary<int, int> townIndex, bool nationalCodes)
    {
        if (input.StreetId <= 0) throw new ArgumentException("Street id must be positive", nameof(input));
        if (!TryCode(input.MunicipalityCode, nationalCodes, out var code) || !townIndex.TryGetValue(code, out var town))
            throw new ArgumentException($"Street {input.StreetId} has an unknown municipality", nameof(input));
        var normalized = CivicAddressMatch.Normalize(input.Name);
        var key = Encoding.UTF8.GetBytes(normalized);
        if (key.Length is 0 or > CivicShardFormat.MaximumKeyBytes)
            throw new ArgumentException($"Street {input.StreetId} has an unusable key length", nameof(input));
        if (input.Representative is { } access && !Location.IsOnEarth(access.Latitude, access.Longitude))
            throw new ArgumentException($"Street {input.StreetId} has an invalid point", nameof(input));
        var space = normalized.IndexOf(' ');
        var typeLength = space > 0 && AddressSearchBias.StartsWithStreetType(normalized[..space]) ? space : 0;
        return new Road(input.StreetId, town, key, Utf8(input.Name, "Street name"), Utf8(input.Locality ?? "", "Street locality"),
            typeLength, input.Representative, input.Retired);
    }

    private static byte[] Utf8(string text, string what)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length <= ushort.MaxValue ? bytes : throw new ArgumentException($"{what} too long", nameof(text));
    }

    private static void WriteInt(Span<byte> target, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(target[at..], value);

    private static void WriteShort(Span<byte> target, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(target[at..], (ushort)value);
}
