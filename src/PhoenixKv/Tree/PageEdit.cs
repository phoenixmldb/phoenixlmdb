using System.Buffers.Binary;

namespace PhoenixKv.Tree;

/// <summary>
/// Edits a leaf or branch page without decoding it into cell objects. Cells are always stored
/// contiguously in key order right after the offset array, so an edit is three block copies plus
/// an offset rewrite.
/// </summary>
internal static class PageEdit
{
    public static int CellSize(ReadOnlySpan<byte> page, int index)
    {
        var offset = PageFormat.CellOffset(page, index);
        var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(page[offset..]);
        if (PageFormat.Type(page) == PageFormat.Leaf)
        {
            var payload = page[offset + 2] == PageFormat.InlineValue
                ? BinaryPrimitives.ReadInt32LittleEndian(page[(offset + 3)..])
                : sizeof(long);
            return PageFormat.LeafCellFixed + keyLength + payload;
        }

        return PageFormat.BranchCellFixed + keyLength + BinaryPrimitives.ReadUInt16LittleEndian(page[(offset + 2)..]);
    }

    /// <summary>
    /// Writes into <paramref name="dest"/> a copy of <paramref name="src"/> where <paramref name="remove"/> cells
    /// starting at <paramref name="index"/> are replaced by <paramref name="newCell"/> (nothing when empty).
    /// Returns false, leaving <paramref name="dest"/> unspecified, when the result would not fit or would be empty.
    /// </summary>
    public static bool TrySplice(ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, Span<byte> dest)
    {
        var count = PageFormat.Count(src);
        var insert = newCell.IsEmpty ? 0 : 1;
        var newCount = count - remove + insert;
        if (newCount == 0)
            return false;

        var srcStart = PageFormat.HeaderSize + (2 * count);
        var srcEnd = PageFormat.CellOffset(src, count - 1) + CellSize(src, count - 1);
        var tailStart = index + remove < count ? PageFormat.CellOffset(src, index + remove) : srcEnd;
        var headEnd = index < count ? PageFormat.CellOffset(src, index) : srcEnd;

        var newStart = PageFormat.HeaderSize + (2 * newCount);
        var newEnd = newStart + (headEnd - srcStart) + newCell.Length + (srcEnd - tailStart);
        if (newEnd > dest.Length)
            return false;

        dest[0] = src[0];
        dest[1] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(dest[2..], (ushort)newCount);
        dest.Slice(4, 4).Clear();

        var position = newStart;
        var slot = PageFormat.HeaderSize;
        for (var i = 0; i < index; i++, slot += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(dest[slot..], (ushort)(PageFormat.CellOffset(src, i) - srcStart + newStart));
        src[srcStart..headEnd].CopyTo(dest[position..]);
        position += headEnd - srcStart;

        if (insert == 1)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dest[slot..], (ushort)position);
            slot += 2;
            newCell.CopyTo(dest[position..]);
            position += newCell.Length;
        }

        var shift = position - tailStart;
        for (var i = index + remove; i < count; i++, slot += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(dest[slot..], (ushort)(PageFormat.CellOffset(src, i) + shift));
        src[tailStart..srcEnd].CopyTo(dest[position..]);
        position += srcEnd - tailStart;

        dest[position..].Clear();
        return true;
    }
}
