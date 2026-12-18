using System.Buffers.Binary;
using System.Numerics;

namespace PhoenixLmdb.Tree;

/// <summary>
/// On-disk page layout. All integers are little-endian.
/// <code>
/// header (8):  [type u8][0 u8][count u16][crc32 u32 over bytes 8..end]
/// leaf/branch: header, then count u16 cell offsets, then the cells
/// leaf cell:   [keyLen u16][flags u8][valueLen u32][key][inline value | first overflow page i64]
/// branch cell: [keyLen u16][sepValueLen u16][child i64][key][separator value]
/// overflow:    header, [next page i64, -1 at the end][payload]
/// </code>
/// A branch separator is the smallest entry of its child. Duplicate trees order entries by key and
/// then value, so their separators carry the value too; plain trees leave it empty.
/// </summary>
internal static class PageFormat
{
    public const int HeaderSize = 8;
    public const int MinPageSize = 4096;
    public const int MaxPageSize = 65536;
    public const int LeafCellFixed = 7;
    public const int BranchCellFixed = 12;
    public const int OverflowHeaderSize = 16;
    public const long NoPage = -1;

    public const byte Leaf = 1;
    public const byte Branch = 2;
    public const byte Overflow = 3;
    public const byte Meta = 4;

    public const byte InlineValue = 0;
    public const byte OverflowValue = 1;

    public static void ValidatePageSize(int pageSize)
    {
        if (pageSize is < MinPageSize or > MaxPageSize || !BitOperations.IsPow2(pageSize))
            throw new ArgumentOutOfRangeException(nameof(pageSize), $"Page size must be a power of two between {MinPageSize} and {MaxPageSize}.");
    }

    /// <summary>Largest value stored inline; guarantees two maximal entries always fit one leaf.</summary>
    public static int MaxInlineValue(int pageSize) =>
        ((pageSize - HeaderSize) / 2) - (2 + LeafCellFixed + KvLimits.MaxKeySize);

    public static byte Type(ReadOnlySpan<byte> page) => page[0];

    public static int Count(ReadOnlySpan<byte> page) => BinaryPrimitives.ReadUInt16LittleEndian(page[2..]);

    public static void WriteHeader(Span<byte> page, byte type, int count)
    {
        page[0] = type;
        page[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(page[2..], (ushort)count);
    }

    public static void Seal(Span<byte> page) =>
        BinaryPrimitives.WriteUInt32LittleEndian(page[4..], Crc32.Compute(page[HeaderSize..]));

    public static bool Verify(ReadOnlySpan<byte> page) =>
        BinaryPrimitives.ReadUInt32LittleEndian(page[4..]) == Crc32.Compute(page[HeaderSize..]);

    public static int CellOffset(ReadOnlySpan<byte> page, int index) =>
        BinaryPrimitives.ReadUInt16LittleEndian(page[(HeaderSize + (2 * index))..]);

    public static ReadOnlySpan<byte> LeafKey(ReadOnlySpan<byte> page, int index)
    {
        var offset = CellOffset(page, index);
        return page.Slice(offset + LeafCellFixed, BinaryPrimitives.ReadUInt16LittleEndian(page[offset..]));
    }

    public static ReadOnlySpan<byte> BranchKey(ReadOnlySpan<byte> page, int index)
    {
        var offset = CellOffset(page, index);
        return page.Slice(offset + BranchCellFixed, BinaryPrimitives.ReadUInt16LittleEndian(page[offset..]));
    }

    public static void ReadLeafCell(
        ReadOnlySpan<byte> page, int index, out ReadOnlySpan<byte> key, out byte flags, out int valueLength, out ReadOnlySpan<byte> payload)
    {
        var offset = CellOffset(page, index);
        var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(page[offset..]);
        flags = page[offset + 2];
        valueLength = BinaryPrimitives.ReadInt32LittleEndian(page[(offset + 3)..]);
        key = page.Slice(offset + LeafCellFixed, keyLength);
        payload = page.Slice(offset + LeafCellFixed + keyLength, flags == InlineValue ? valueLength : sizeof(long));
    }

    public static void ReadBranchCell(
        ReadOnlySpan<byte> page, int index, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> separatorValue, out long child)
    {
        var offset = CellOffset(page, index);
        var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(page[offset..]);
        var valueLength = BinaryPrimitives.ReadUInt16LittleEndian(page[(offset + 2)..]);
        child = BinaryPrimitives.ReadInt64LittleEndian(page[(offset + 4)..]);
        key = page.Slice(offset + BranchCellFixed, keyLength);
        separatorValue = page.Slice(offset + BranchCellFixed + keyLength, valueLength);
    }
}
