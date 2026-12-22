using System.Buffers.Binary;

namespace CivicPacks.Format;

internal static class CivicShardFormat
{
    public const int FormatVersion = 1;
    public const int HeaderSize = 256;
    public const int MunicipalitySize = 48;
    public const int StreetSize = 48;
    public const int NodeSize = 20;
    public const int EdgeSize = 12;
    public const int PostingSize = 4;

    public const int MaximumKeyBytes = 1024;

    public const byte HasPoint = 1;
    public const byte Retired = 2;
    public const byte KnownFlags = HasPoint | Retired;
    public const double CoordinateScale = 10_000_000d;

    public static ReadOnlySpan<byte> Magic => "DRMCSHRD"u8;

    public const int VersionAt = 8;
    public const int HeaderSizeAt = 12;
    public const int RegionAt = 16;
    public const int FlagsAt = 20;
    public const int GenerationAt = 24;
    public const int CountsAt = 32;
    public const int OffsetsAt = 64;
    public const int TotalLengthAt = 120;
    public const int ReservedAt = 128;
    public const int SectionCount = 7;

    public const int MunicipalityCodeAt = 0;
    public const int MunicipalityRootAt = 4;
    public const int MunicipalityFirstStreetAt = 8;
    public const int MunicipalityStreetCountAt = 12;
    public const int MunicipalitySouthAt = 16;
    public const int MunicipalityWestAt = 20;
    public const int MunicipalityNorthAt = 24;
    public const int MunicipalityEastAt = 28;
    public const int MunicipalityNamesAt = 32;
    public const int MunicipalityNameLengthAt = 36;
    public const int MunicipalityNormalizedLengthAt = 38;
    public const int MunicipalityAlternateLengthAt = 40;
    public const int MunicipalityNormalizedAlternateLengthAt = 42;
    public const int MunicipalityProvinceAt = 44;

    public const int StreetIdAt = 0;
    public const int StreetNameAt = 4;
    public const int StreetAccessAt = 8;
    public const int StreetLatitudeAt = 16;
    public const int StreetLongitudeAt = 20;
    public const int StreetMunicipalityAt = 24;
    public const int StreetKeyAt = 28;
    public const int StreetLocalityAt = 32;
    public const int StreetKeyLengthAt = 36;
    public const int StreetNameLengthAt = 38;
    public const int StreetLocalityLengthAt = 40;
    public const int StreetTypeLengthAt = 42;
    public const int StreetFlagsAt = 43;

    public const int NodeFirstEdgeAt = 0;
    public const int NodeEdgeCountAt = 4;
    public const int NodeFirstPostingAt = 8;
    public const int NodePostingCountAt = 12;
    public const int NodeDepthAt = 16;

    public const int EdgeLabelAt = 0;
    public const int EdgeLabelLengthAt = 4;
    public const int EdgeChildAt = 8;

    public static long Length(long municipalities, long streets, long nodes, long edges, long postings, long labelBytes, long nameBytes) =>
        HeaderSize + MunicipalitySize * municipalities + StreetSize * streets + NodeSize * nodes + EdgeSize * edges +
        PostingSize * postings + labelBytes + nameBytes;

    public static int ToE7(double degrees) => (int)Math.Round(degrees * CoordinateScale, MidpointRounding.AwayFromZero);

    public static int ToE7Floor(double degrees) => (int)Math.Floor(degrees * CoordinateScale);

    public static int ToE7Ceiling(double degrees) => (int)Math.Ceiling(degrees * CoordinateScale);

    public static uint ReadUInt32(ReadOnlySpan<byte> record, int at) => BinaryPrimitives.ReadUInt32LittleEndian(record[at..]);

    public static int ReadInt32(ReadOnlySpan<byte> record, int at) => BinaryPrimitives.ReadInt32LittleEndian(record[at..]);

    public static ushort ReadUInt16(ReadOnlySpan<byte> record, int at) => BinaryPrimitives.ReadUInt16LittleEndian(record[at..]);

    public static long ReadInt64(ReadOnlySpan<byte> record, int at) => BinaryPrimitives.ReadInt64LittleEndian(record[at..]);

    public static int ScalarLength(byte lead) => lead < 0xC0 ? 1 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : 4;
}
