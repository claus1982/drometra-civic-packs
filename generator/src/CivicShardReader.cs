using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using F = CivicPacks.Format.CivicShardFormat;

namespace CivicPacks.Format;

internal enum CivicShardFailure
{
    Truncated,
    TooLarge,
    ChecksumMismatch,
    BadHeader,
    BadLayout,
    BadRecord,
}

internal sealed class InvalidCivicShardException(CivicShardFailure failure)
    : IOException("Civic street shard refused: " + failure)
{
    public CivicShardFailure Failure { get; } = failure;
}

internal readonly record struct CivicShardMunicipality(int Index, int IstatCode, int FirstStreet, int StreetCount,
    double South, double West, double North, double East);

internal readonly record struct CivicShardStreet(int Index, int StreetId, int Municipality, int TypeLength, bool Retired,
    bool HasPoint, long AccessId, double Latitude, double Longitude);

internal readonly record struct CivicShardNode(int FirstEdge, int EdgeCount, int FirstPosting, int PostingCount, int Depth);

internal readonly record struct CivicShardEdge(int Label, int LabelLength, int Child);

internal sealed unsafe class CivicShardReader : IDisposable
{
    public const int MaximumBoxCandidates = 3;
    private const long CursorValid = 1L << 62;
    private const long CursorStarted = 1L << 48;
    private const int MaximumNameChars = 256;

    private MemoryMappedFile? _file;
    private MemoryMappedViewAccessor? _view;
    private byte* _pointer;
    private int _length;
    private ReadOnlyMemory<byte> _memory;
    private int _municipalities, _streets, _nodes, _edges, _postings, _labels, _names;
    private int _m, _s, _n, _e, _p, _b, _d;
    private int[] _nameOrder = [];

    private CivicShardReader()
    {
    }

    public int RegionCode { get; private set; }

    public long Generation { get; private set; }

    public int MunicipalityCount => _m;

    public int StreetCount => _s;

    internal int NodeCount => _n;

    public static CivicShardReader Open(string path, ReadOnlySpan<byte> expectedSha256)
    {
        if (expectedSha256.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Expected a SHA-256 digest", nameof(expectedSha256));
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var reader = new CivicShardReader();
        try
        {
            if (stream.Length < F.HeaderSize) throw new InvalidCivicShardException(CivicShardFailure.Truncated);
            if (stream.Length > int.MaxValue) throw new InvalidCivicShardException(CivicShardFailure.TooLarge);
            reader._length = (int)stream.Length;
            reader._file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            stream = null;
            reader._view = reader._file.CreateViewAccessor(0, reader._length, MemoryMappedFileAccess.Read);
            byte* pointer = null;
            reader._view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            reader._pointer = pointer + reader._view.PointerOffset;
            reader.Initialize(expectedSha256, validateRecords: true);
            return reader;
        }
        catch
        {
            stream?.Dispose();
            reader.Dispose();
            throw;
        }
    }

    public static CivicShardReader Load(ReadOnlyMemory<byte> content, ReadOnlySpan<byte> expectedSha256) =>
        Load(content, expectedSha256, validateRecords: true);

    internal static CivicShardReader Load(ReadOnlyMemory<byte> content, ReadOnlySpan<byte> expectedSha256, bool validateRecords)
    {
        if (expectedSha256.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Expected a SHA-256 digest", nameof(expectedSha256));
        if (content.Length < F.HeaderSize) throw new InvalidCivicShardException(CivicShardFailure.Truncated);
        var reader = new CivicShardReader { _memory = content, _length = content.Length };
        reader.Initialize(expectedSha256, validateRecords);
        return reader;
    }

    public void Dispose()
    {
        _m = _s = _n = _e = _p = _b = _d = 0;
        _nameOrder = [];
        _memory = default;
        _length = 0;
        if (_pointer != null)
        {
            _pointer = null;
            _view!.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        _view?.Dispose();
        _view = null;
        _file?.Dispose();
        _file = null;
    }

    private ReadOnlySpan<byte> Data => _pointer != null ? new ReadOnlySpan<byte>(_pointer, _length) : _memory.Span;

    private void Initialize(ReadOnlySpan<byte> expectedSha256, bool validateRecords)
    {
        var data = Data;
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, digest);
        if (!digest.SequenceEqual(expectedSha256)) throw new InvalidCivicShardException(CivicShardFailure.ChecksumMismatch);
        ReadHeader(data);
        if (validateRecords) ValidateRecords();
        BuildNameOrder();
    }

    private void ReadHeader(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith(F.Magic) || F.ReadInt32(data, F.VersionAt) != F.FormatVersion ||
            F.ReadInt32(data, F.HeaderSizeAt) != F.HeaderSize || F.ReadInt32(data, F.FlagsAt) != 0 ||
            data[F.ReservedAt..F.HeaderSize].ContainsAnyExcept((byte)0))
            throw new InvalidCivicShardException(CivicShardFailure.BadHeader);
        Span<long> counts = stackalloc long[F.SectionCount];
        for (var index = 0; index < counts.Length; index++)
        {
            counts[index] = F.ReadUInt32(data, F.CountsAt + 4 * index);
            if (counts[index] > int.MaxValue) throw new InvalidCivicShardException(CivicShardFailure.BadLayout);
        }
        ReadOnlySpan<long> sizes = [F.MunicipalitySize, F.StreetSize, F.NodeSize, F.EdgeSize, F.PostingSize, 1, 1];
        Span<int> offsets = stackalloc int[F.SectionCount];
        long expected = F.HeaderSize;
        for (var index = 0; index < offsets.Length; index++)
        {
            if (F.ReadInt64(data, F.OffsetsAt + 8 * index) != expected) throw new InvalidCivicShardException(CivicShardFailure.BadLayout);
            offsets[index] = (int)Math.Min(expected, int.MaxValue);
            expected += counts[index] * sizes[index];
        }
        if (expected != data.Length || F.ReadInt64(data, F.TotalLengthAt) != data.Length ||
            expected != F.Length(counts[0], counts[1], counts[2], counts[3], counts[4], counts[5], counts[6]) ||
            counts[3] != counts[2] - counts[0] || counts[2] < counts[0])
            throw new InvalidCivicShardException(CivicShardFailure.BadLayout);

        (_municipalities, _streets, _nodes, _edges, _postings, _labels, _names) =
            (offsets[0], offsets[1], offsets[2], offsets[3], offsets[4], offsets[5], offsets[6]);
        (_m, _s, _n, _e, _p, _b, _d) =
            ((int)counts[0], (int)counts[1], (int)counts[2], (int)counts[3], (int)counts[4], (int)counts[5], (int)counts[6]);
        RegionCode = F.ReadInt32(data, F.RegionAt);
        Generation = F.ReadInt64(data, F.GenerationAt);
    }


    private ReadOnlySpan<byte> Record(int section, int count, int size, int index)
    {
        var data = Data;
        if ((uint)index >= (uint)count) return default;
        var at = (long)section + (long)index * size;
        return at + size <= data.Length ? data.Slice((int)at, size) : default;
    }

    private ReadOnlySpan<byte> Text(int section, int sectionLength, long offset, int length)
    {
        var data = Data;
        if (offset < 0 || length < 0 || offset + length > sectionLength || section + offset + length > data.Length) return default;
        return data.Slice(section + (int)offset, length);
    }

    private ReadOnlySpan<byte> MunicipalityRecord(int index) => Record(_municipalities, _m, F.MunicipalitySize, index);

    private ReadOnlySpan<byte> StreetRecord(int index) => Record(_streets, _s, F.StreetSize, index);

    internal bool TryGetNode(int index, out CivicShardNode node)
    {
        var record = Record(_nodes, _n, F.NodeSize, index);
        if (record.IsEmpty)
        {
            node = default;
            return false;
        }
        node = new CivicShardNode(
            (int)Math.Min(F.ReadUInt32(record, F.NodeFirstEdgeAt), int.MaxValue),
            (int)Math.Min(F.ReadUInt32(record, F.NodeEdgeCountAt), int.MaxValue),
            (int)Math.Min(F.ReadUInt32(record, F.NodeFirstPostingAt), int.MaxValue),
            (int)Math.Min(F.ReadUInt32(record, F.NodePostingCountAt), int.MaxValue),
            F.ReadUInt16(record, F.NodeDepthAt));
        return true;
    }

    internal bool TryGetEdge(int index, out CivicShardEdge edge)
    {
        var record = Record(_edges, _e, F.EdgeSize, index);
        if (record.IsEmpty)
        {
            edge = default;
            return false;
        }
        edge = new CivicShardEdge((int)Math.Min(F.ReadUInt32(record, F.EdgeLabelAt), int.MaxValue),
            F.ReadUInt16(record, F.EdgeLabelLengthAt), (int)Math.Min(F.ReadUInt32(record, F.EdgeChildAt), int.MaxValue));
        return true;
    }

    internal ReadOnlySpan<byte> Label(CivicShardEdge edge) => Text(_labels, _b, edge.Label, edge.LabelLength);

    internal bool TryGetPosting(int index, out int street)
    {
        var record = Record(_postings, _p, F.PostingSize, index);
        street = record.IsEmpty ? -1 : (int)Math.Min(F.ReadUInt32(record, 0), int.MaxValue);
        return street >= 0;
    }

    internal bool OwnsEdges(in CivicShardNode node) => (long)node.FirstEdge + node.EdgeCount <= _e;


    public bool TryGetMunicipality(int index, out CivicShardMunicipality municipality)
    {
        var record = MunicipalityRecord(index);
        if (record.IsEmpty)
        {
            municipality = default;
            return false;
        }
        municipality = new CivicShardMunicipality(index, F.ReadInt32(record, F.MunicipalityCodeAt),
            (int)Math.Min(F.ReadUInt32(record, F.MunicipalityFirstStreetAt), int.MaxValue),
            (int)Math.Min(F.ReadUInt32(record, F.MunicipalityStreetCountAt), int.MaxValue),
            F.ReadInt32(record, F.MunicipalitySouthAt) / F.CoordinateScale, F.ReadInt32(record, F.MunicipalityWestAt) / F.CoordinateScale,
            F.ReadInt32(record, F.MunicipalityNorthAt) / F.CoordinateScale, F.ReadInt32(record, F.MunicipalityEastAt) / F.CoordinateScale);
        return true;
    }

    private ReadOnlySpan<byte> MunicipalityText(int index, int part)
    {
        var record = MunicipalityRecord(index);
        if (record.IsEmpty) return default;
        long offset = F.ReadUInt32(record, F.MunicipalityNamesAt);
        for (var previous = 0; previous < part; previous++) offset += F.ReadUInt16(record, F.MunicipalityNameLengthAt + 2 * previous);
        return Text(_names, _d, offset, F.ReadUInt16(record, F.MunicipalityNameLengthAt + 2 * part));
    }

    public string MunicipalityName(int index) => Encoding.UTF8.GetString(MunicipalityText(index, 0));

    public string? MunicipalityAlternateName(int index) =>
        MunicipalityText(index, 2) is { IsEmpty: false } alternate ? Encoding.UTF8.GetString(alternate) : null;

    public string MunicipalityProvince(int index)
    {
        var record = MunicipalityRecord(index);
        return record.IsEmpty ? "" : Encoding.ASCII.GetString(record.Slice(F.MunicipalityProvinceAt, 2));
    }

    public bool TryFindMunicipality(ReadOnlySpan<char> normalizedName, ReadOnlySpan<char> province, out int municipality)
    {
        Span<int> found = stackalloc int[2];
        var count = FindMunicipalities(normalizedName, province, found);
        municipality = count == 1 ? found[0] : -1;
        return count == 1;
    }

    public int FindMunicipalities(ReadOnlySpan<char> normalizedName, ReadOnlySpan<char> province, Span<int> found)
    {
        if (normalizedName.IsEmpty || normalizedName.Length > MaximumNameChars || province.Length is not (0 or 2)) return 0;
        Span<byte> name = stackalloc byte[MaximumNameChars * 3];
        if (Utf8.FromUtf16(normalizedName, name, out _, out var written, replaceInvalidSequences: false) != System.Buffers.OperationStatus.Done)
            return 0;
        name = name[..written];
        Span<byte> sigla = stackalloc byte[2];
        for (var index = 0; index < province.Length; index++)
        {
            if (!char.IsAsciiLetter(province[index])) return 0;
            sigla[index] = (byte)char.ToUpperInvariant(province[index]);
        }

        var order = _nameOrder;
        int low = 0, high = order.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (IndexedName(order[middle]).SequenceCompareTo(name) < 0) low = middle + 1;
            else high = middle;
        }
        var count = 0;
        for (var index = low; index < order.Length && IndexedName(order[index]).SequenceEqual(name); index++)
        {
            var town = order[index] >> 1;
            var record = MunicipalityRecord(town);
            if (record.IsEmpty || (province.Length == 2 && !record.Slice(F.MunicipalityProvinceAt, 2).SequenceEqual(sigla))) continue;
            if (count < found.Length) found[count] = town;
            count++;
        }
        return count;
    }

    private ReadOnlySpan<byte> IndexedName(int entry) => MunicipalityText(entry >> 1, (entry & 1) == 0 ? 1 : 3);

    public int FindMunicipalitiesContaining(double latitude, double longitude, Span<int> found)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude)) return 0;
        var y = latitude * F.CoordinateScale;
        var x = longitude * F.CoordinateScale;
        var capacity = Math.Min(found.Length, MaximumBoxCandidates);
        Span<long> areas = stackalloc long[MaximumBoxCandidates];
        var count = 0;
        for (var index = 0; index < _m && capacity > 0; index++)
        {
            var record = MunicipalityRecord(index);
            if (record.IsEmpty) break;
            long south = F.ReadInt32(record, F.MunicipalitySouthAt), west = F.ReadInt32(record, F.MunicipalityWestAt);
            long north = F.ReadInt32(record, F.MunicipalityNorthAt), east = F.ReadInt32(record, F.MunicipalityEastAt);
            if (y < south || y > north || x < west || x > east) continue;
            var area = (north - south) * (east - west);
            if (count == capacity && area >= areas[count - 1]) continue;
            var at = count == capacity ? count - 1 : count++;
            while (at > 0 && areas[at - 1] > area)
            {
                areas[at] = areas[at - 1];
                found[at] = found[at - 1];
                at--;
            }
            areas[at] = area;
            found[at] = index;
        }
        return count;
    }


    public bool TryGetStreet(int index, out CivicShardStreet street)
    {
        var record = StreetRecord(index);
        if (record.IsEmpty)
        {
            street = default;
            return false;
        }
        var flags = record[F.StreetFlagsAt];
        street = new CivicShardStreet(index, F.ReadInt32(record, F.StreetIdAt),
            (int)Math.Min(F.ReadUInt32(record, F.StreetMunicipalityAt), int.MaxValue), record[F.StreetTypeLengthAt],
            (flags & F.Retired) != 0, (flags & F.HasPoint) != 0, F.ReadInt64(record, F.StreetAccessAt),
            F.ReadInt32(record, F.StreetLatitudeAt) / F.CoordinateScale, F.ReadInt32(record, F.StreetLongitudeAt) / F.CoordinateScale);
        return true;
    }

    public ReadOnlySpan<byte> StreetKeyUtf8(int index)
    {
        var record = StreetRecord(index);
        return record.IsEmpty ? default : Text(_labels, _b, F.ReadUInt32(record, F.StreetKeyAt), F.ReadUInt16(record, F.StreetKeyLengthAt));
    }

    public ReadOnlySpan<byte> StreetNameUtf8(int index)
    {
        var record = StreetRecord(index);
        return record.IsEmpty ? default : Text(_names, _d, F.ReadUInt32(record, F.StreetNameAt), F.ReadUInt16(record, F.StreetNameLengthAt));
    }

    public ReadOnlySpan<byte> StreetLocalityUtf8(int index)
    {
        var record = StreetRecord(index);
        return record.IsEmpty ? default : Text(_names, _d, F.ReadUInt32(record, F.StreetLocalityAt), F.ReadUInt16(record, F.StreetLocalityLengthAt));
    }

    public string StreetKey(int index) => Encoding.UTF8.GetString(StreetKeyUtf8(index));

    public string StreetName(int index) => Encoding.UTF8.GetString(StreetNameUtf8(index));

    public string? StreetLocality(int index) =>
        StreetLocalityUtf8(index) is { IsEmpty: false } locality ? Encoding.UTF8.GetString(locality) : null;


    public bool TryBegin(int municipality, out long cursor)
    {
        cursor = 0;
        var record = MunicipalityRecord(municipality);
        if (record.IsEmpty || F.ReadUInt32(record, F.MunicipalityStreetCountAt) == 0) return false;
        var root = F.ReadUInt32(record, F.MunicipalityRootAt);
        if (root >= (uint)_n) return false;
        cursor = CursorValid | root;
        return true;
    }

    public bool TryAdvance(long cursor, ReadOnlySpan<char> token, out long next)
    {
        next = 0;
        if (!Decode(cursor, out var index, out var offset, out var started) ||
            token.IsEmpty || token.Length > F.MaximumKeyBytes) return false;
        Span<byte> utf8 = stackalloc byte[F.MaximumKeyBytes * 3];
        if (Utf8.FromUtf16(token, utf8, out _, out var written, replaceInvalidSequences: false) != System.Buffers.OperationStatus.Done ||
            written > F.MaximumKeyBytes) return false;
        utf8 = utf8[..written];
        if (utf8.Contains((byte)' ')) return false;
        if (started && !Step(ref index, ref offset, " "u8)) return false;
        for (var at = 0; at < utf8.Length;)
        {
            var length = Math.Min(F.ScalarLength(utf8[at]), utf8.Length - at);
            if (!Step(ref index, ref offset, utf8.Slice(at, length))) return false;
            at += length;
        }
        if (!AtTokenEnd(index, offset)) return false;
        next = CursorValid | CursorStarted | ((long)offset << 32) | (uint)index;
        return true;
    }

    public bool IsEntry(long cursor) =>
        Decode(cursor, out var index, out var offset, out var started) && started && offset == 0 &&
        TryGetNode(index, out var node) && node.PostingCount > 0;

    public int CopyEntryStreets(long cursor, Span<int> streets)
    {
        if (!IsEntry(cursor) || !Decode(cursor, out var index, out _, out _) || !TryGetNode(index, out var node)) return 0;
        var count = 0;
        for (var posting = 0; posting < node.PostingCount; posting++)
        {
            if (!TryGetPosting(node.FirstPosting + posting, out var street)) break;
            if (count < streets.Length) streets[count] = street;
            count++;
        }
        return count;
    }

    private bool Decode(long cursor, out int index, out int offset, out bool started)
    {
        index = (int)(uint)cursor;
        offset = (int)((cursor >> 32) & 0xFFFF);
        started = (cursor & CursorStarted) != 0;
        return (cursor & ~(CursorValid | CursorStarted | 0xFFFF_FFFFFFFFL)) == 0 && (cursor & CursorValid) != 0 &&
               index >= 0 && (offset == 0 ? index < _n : index < _e);
    }

    private bool Step(ref int index, ref int offset, ReadOnlySpan<byte> scalar)
    {
        if (offset == 0)
        {
            if (!TryGetNode(index, out var node) || FindEdge(node, scalar) is not (>= 0 and var edgeIndex)) return false;
            index = edgeIndex;
        }
        if (!TryGetEdge(index, out var edge)) return false;
        var label = Label(edge);
        if (label.IsEmpty || offset + scalar.Length > label.Length || !label.Slice(offset, scalar.Length).SequenceEqual(scalar)) return false;
        offset += scalar.Length;
        if (offset < label.Length) return true;
        if ((uint)edge.Child >= (uint)_n) return false;
        index = edge.Child;
        offset = 0;
        return true;
    }

    private bool AtTokenEnd(int index, int offset)
    {
        if (offset != 0)
        {
            if (!TryGetEdge(index, out var edge)) return false;
            var label = Label(edge);
            return offset < label.Length && label[offset] == (byte)' ';
        }
        return TryGetNode(index, out var node) && (node.PostingCount > 0 || FindEdge(node, " "u8) >= 0);
    }

    internal int FindEdge(in CivicShardNode node, ReadOnlySpan<byte> scalar)
    {
        if (!OwnsEdges(node)) return -1;
        int low = node.FirstEdge, high = node.FirstEdge + node.EdgeCount;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (!TryGetEdge(middle, out var edge)) return -1;
            var label = Label(edge);
            var head = label[..Math.Min(label.Length, scalar.Length)];
            var order = head.SequenceCompareTo(scalar);
            if (order == 0 && head.Length == scalar.Length) return middle;
            if (order < 0) low = middle + 1;
            else high = middle;
        }
        return -1;
    }


    private void ValidateRecords()
    {
        var nextStreet = 0;
        var nextEdge = 0;
        var nextPosting = 0;
        for (var town = 0; town < _m; town++)
        {
            var record = MunicipalityRecord(town);
            var root = F.ReadUInt32(record, F.MunicipalityRootAt);
            var blockEnd = town + 1 < _m ? F.ReadUInt32(MunicipalityRecord(town + 1), F.MunicipalityRootAt) : (uint)_n;
            var first = F.ReadUInt32(record, F.MunicipalityFirstStreetAt);
            var count = F.ReadUInt32(record, F.MunicipalityStreetCountAt);
            int south = F.ReadInt32(record, F.MunicipalitySouthAt), west = F.ReadInt32(record, F.MunicipalityWestAt);
            int north = F.ReadInt32(record, F.MunicipalityNorthAt), east = F.ReadInt32(record, F.MunicipalityEastAt);
            var province = record.Slice(F.MunicipalityProvinceAt, 2);
            Require((town > 0 || root == 0) && root < blockEnd && blockEnd <= (uint)_n &&
                    first == (uint)nextStreet && (long)first + count <= _s &&
                    south <= north && west <= east && south >= -900_000_000 && north <= 900_000_000 &&
                    west >= -1_800_000_000 && east <= 1_800_000_000 &&
                    char.IsAsciiLetterUpper((char)province[0]) && char.IsAsciiLetterUpper((char)province[1]) &&
                    record[46] == 0 && record[47] == 0 && MunicipalityText(town, 1).Length > 0);
            for (var part = 0; part < 4; part++)
                Require(MunicipalityText(town, part).Length == F.ReadUInt16(record, F.MunicipalityNameLengthAt + 2 * part));
            if (town > 0) Require(CompareMunicipalities(town - 1, town) < 0);
            nextStreet += (int)count;

            for (var street = (int)first; street < first + count; street++) ValidateStreet(street, town);

            for (var node = (int)root; node < blockEnd; node++)
            {
                Require(TryGetNode(node, out var current) && current.FirstEdge == nextEdge && current.FirstPosting == nextPosting &&
                        (long)current.FirstEdge + current.EdgeCount <= _e && (long)current.FirstPosting + current.PostingCount <= _p &&
                        current.Depth <= F.MaximumKeyBytes && (node == root) == (current.Depth == 0) &&
                        !Record(_nodes, _n, F.NodeSize, node)[18..].ContainsAnyExcept((byte)0));
                nextEdge += current.EdgeCount;
                nextPosting += current.PostingCount;
                var previous = ReadOnlySpan<byte>.Empty;
                for (var edgeIndex = current.FirstEdge; edgeIndex < current.FirstEdge + current.EdgeCount; edgeIndex++)
                {
                    Require(TryGetEdge(edgeIndex, out var edge));
                    var label = Label(edge);
                    Require(label.Length > 0 && edge.Child > node && edge.Child < blockEnd &&
                            TryGetNode(edge.Child, out var child) && child.Depth == current.Depth + label.Length &&
                            !Record(_edges, _e, F.EdgeSize, edgeIndex)[6..8].ContainsAnyExcept((byte)0));
                    var head = label[..Math.Min(label.Length, F.ScalarLength(label[0]))];
                    Require(previous.IsEmpty || previous.SequenceCompareTo(head) < 0);
                    previous = head;
                }
                var last = -1;
                for (var posting = current.FirstPosting; posting < current.FirstPosting + current.PostingCount; posting++)
                {
                    Require(TryGetPosting(posting, out var street) && street > last && street >= first && street < first + count);
                    last = street;
                }
            }
        }
        Require(nextStreet == _s && nextEdge == _e && nextPosting == _p && (_m > 0 || _n == 0));
    }

    private void ValidateStreet(int index, int town)
    {
        var record = StreetRecord(index);
        var flags = record[F.StreetFlagsAt];
        var keyLength = F.ReadUInt16(record, F.StreetKeyLengthAt);
        int latitude = F.ReadInt32(record, F.StreetLatitudeAt), longitude = F.ReadInt32(record, F.StreetLongitudeAt);
        Require(F.ReadInt32(record, F.StreetIdAt) > 0 && F.ReadUInt32(record, F.StreetMunicipalityAt) == (uint)town &&
                keyLength is > 0 and <= F.MaximumKeyBytes && StreetKeyUtf8(index).Length == keyLength &&
                StreetNameUtf8(index).Length == F.ReadUInt16(record, F.StreetNameLengthAt) &&
                StreetLocalityUtf8(index).Length == F.ReadUInt16(record, F.StreetLocalityLengthAt) &&
                record[F.StreetTypeLengthAt] < keyLength && (flags & ~F.KnownFlags) == 0 &&
                !record[44..].ContainsAnyExcept((byte)0) &&
                ((flags & F.HasPoint) != 0
                    ? latitude is >= -900_000_000 and <= 900_000_000 && longitude is >= -1_800_000_000 and <= 1_800_000_000
                    : latitude == 0 && longitude == 0 && F.ReadInt64(record, F.StreetAccessAt) == 0));
        if (index == 0 || F.ReadUInt32(StreetRecord(index - 1), F.StreetMunicipalityAt) != (uint)town) return;
        var order = StreetKeyUtf8(index - 1).SequenceCompareTo(StreetKeyUtf8(index));
        Require(order < 0 || (order == 0 && F.ReadInt32(StreetRecord(index - 1), F.StreetIdAt) < F.ReadInt32(record, F.StreetIdAt)));
    }

    private int CompareMunicipalities(int left, int right)
    {
        var order = MunicipalityText(left, 1).SequenceCompareTo(MunicipalityText(right, 1));
        if (order == 0) order = MunicipalityRecord(left).Slice(F.MunicipalityProvinceAt, 2).SequenceCompareTo(MunicipalityRecord(right).Slice(F.MunicipalityProvinceAt, 2));
        return order != 0 ? order : F.ReadInt32(MunicipalityRecord(left), F.MunicipalityCodeAt).CompareTo(F.ReadInt32(MunicipalityRecord(right), F.MunicipalityCodeAt));
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidCivicShardException(CivicShardFailure.BadRecord);
    }

    private void BuildNameOrder()
    {
        var entries = new List<int>(_m * 2);
        for (var town = 0; town < _m; town++)
        {
            if (MunicipalityText(town, 1).IsEmpty) continue;
            entries.Add(town << 1);
            var alternate = MunicipalityText(town, 3);
            if (!alternate.IsEmpty && !alternate.SequenceEqual(MunicipalityText(town, 1))) entries.Add((town << 1) | 1);
        }
        var order = entries.ToArray();
        Array.Sort(order, (left, right) =>
        {
            var compared = IndexedName(left).SequenceCompareTo(IndexedName(right));
            return compared != 0 ? compared : left.CompareTo(right);
        });
        _nameOrder = order;
    }
}
