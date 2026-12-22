namespace CivicPacks.Format;

internal static class CivicPackFormat
{
    public const int FormatVersion = 1;
    public const int ForeignFormatVersion = 2;
    public const int HeaderSize = 256;
    public const int SectionCount = 10;
    public const int ExponentEntrySize = 8;
    public const int MaximumCivicNumber = 9999;
    public const int MaximumExponentBytes = 255;

    public const byte AreaRegion = 1;
    public const byte AreaProvince = 2;
    public const byte AreaForeign = 3;
    public const int MaximumAreaCodeBytes = 16;

    public const byte HasPoint = 1;
    public const byte Precise = 2;
    public const int MethodShift = 4;
    public const byte KnownFlags = HasPoint | Precise | 0xF0;

    public static ReadOnlySpan<byte> Magic => "DRMCPACK"u8;

    public const int VersionAt = 8;
    public const int HeaderSizeAt = 12;
    public const int FlagsAt = 16;
    public const int RegionAt = 20;
    public const int GenerationAt = 24;
    public const int SnapshotAt = 32;
    public const int AreaTypeAt = 36;
    public const int AreaProvinceAt = 37;
    public const int StreetCountAt = 40;
    public const int AccessCountAt = 44;
    public const int ExponentCountAt = 48;
    public const int ExponentBytesAt = 52;
    public const int ShardLengthAt = 56;
    public const int OffsetsAt = 64;
    public const int TotalLengthAt = 144;
    public const int ShardSha256At = 152;
    public const int ReservedAt = 184;
    public const int CountryAt = 184;
    public const int AreaCodeLengthAt = 186;
    public const int AreaCodeAt = 187;
    public const int ForeignReservedAt = AreaCodeAt + MaximumAreaCodeBytes;

    public const int Shard = 0;
    public const int FirstAccess = 1;
    public const int Latitude = 2;
    public const int Longitude = 3;
    public const int AccessId = 4;
    public const int CivicNumber = 5;
    public const int Exponent = 6;
    public const int AccessFlags = 7;
    public const int ExponentTable = 8;
    public const int ExponentText = 9;

    public static long[] SectionSizes(long shardLength, long streets, long accesses, long exponents, long exponentBytes) =>
        [shardLength, 4 * (streets + 1), 4 * accesses, 4 * accesses, 4 * accesses, 2 * accesses, 2 * accesses, accesses,
         ExponentEntrySize * exponents, exponentBytes];

    public static (long[] Offsets, long Length) Layout(long shardLength, long streets, long accesses, long exponents, long exponentBytes)
    {
        var sizes = SectionSizes(shardLength, streets, accesses, exponents, exponentBytes);
        var offsets = new long[SectionCount];
        var at = (long)HeaderSize;
        for (var index = 0; index < SectionCount; index++)
        {
            at = Align(at);
            offsets[index] = at;
            at += sizes[index];
        }
        return (offsets, at);
    }

    public static long Align(long value) => (value + 3) & ~3L;
}
