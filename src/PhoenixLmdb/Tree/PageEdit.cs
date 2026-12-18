using System.Buffers.Binary;

namespace PhoenixLmdb.Tree;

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
    public static bool TrySplice(
        ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, Span<byte> dest, ReadOnlySpan<byte> secondCell = default)
    {
        var count = PageFormat.Count(src);
        var insert = (newCell.IsEmpty ? 0 : 1) + (secondCell.IsEmpty ? 0 : 1);
        var newCount = count - remove + insert;
        if (newCount == 0)
            return false;

        var srcStart = PageFormat.HeaderSize + (2 * count);
        var srcEnd = PageFormat.CellOffset(src, count - 1) + CellSize(src, count - 1);
        var tailStart = index + remove < count ? PageFormat.CellOffset(src, index + remove) : srcEnd;
        var headEnd = index < count ? PageFormat.CellOffset(src, index) : srcEnd;

        var newStart = PageFormat.HeaderSize + (2 * newCount);
        var newEnd = newStart + (headEnd - srcStart) + newCell.Length + secondCell.Length + (srcEnd - tailStart);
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

        if (!newCell.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dest[slot..], (ushort)position);
            slot += 2;
            newCell.CopyTo(dest[position..]);
            position += newCell.Length;
        }

        if (!secondCell.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dest[slot..], (ushort)position);
            slot += 2;
            secondCell.CopyTo(dest[position..]);
            position += secondCell.Length;
        }

        var shift = position - tailStart;
        for (var i = index + remove; i < count; i++, slot += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(dest[slot..], (ushort)(PageFormat.CellOffset(src, i) + shift));
        src[tailStart..srcEnd].CopyTo(dest[position..]);
        position += srcEnd - tailStart;

        dest[position..].Clear();
        return true;
    }

    /// <summary>
    /// Like <see cref="TrySplice"/>, but for a result too big for one page: spreads it over
    /// <paramref name="left"/> and <paramref name="right"/>, choosing the split that minimizes the fuller half.
    /// Returns false when either half would not fit, or the result has fewer than two cells.
    /// </summary>
    public static bool TrySplitSplice(
        ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, Span<byte> left, Span<byte> right,
        ReadOnlySpan<byte> secondCell = default, bool append = false)
    {
        var count = PageFormat.Count(src);
        var insert = (newCell.IsEmpty ? 0 : 1) + (secondCell.IsEmpty ? 0 : 1);
        var newCount = count - remove + insert;
        if (newCount < 2)
            return false;

        var sizes = System.Buffers.ArrayPool<int>.Shared.Rent(newCount);
        try
        {
            var total = 0;
            for (var i = 0; i < newCount; i++)
            {
                sizes[i] = 2 + CellAt(src, index, remove, newCell, secondCell, insert, i).Length;
                total += sizes[i];
            }

            var best = 1;
            var bestMax = int.MaxValue;
            var running = 0;
            if (append)
            {
                // Appending at the end of the tree: keep the left page full and start the right with the last cell only.
                best = newCount - 1;
                bestMax = total - sizes[best];
            }

            for (var i = 1; !append && i < newCount; i++)
            {
                running += sizes[i - 1];
                var fuller = Math.Max(running, total - running);
                if (fuller < bestMax)
                {
                    bestMax = fuller;
                    best = i;
                }
            }

            if (bestMax + PageFormat.HeaderSize > left.Length)
                return false;

            WriteRange(src, index, remove, newCell, secondCell, insert, 0, best, left);
            WriteRange(src, index, remove, newCell, secondCell, insert, best, newCount, right);
            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(sizes);
        }
    }

    private static ReadOnlySpan<byte> CellAt(
        ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, ReadOnlySpan<byte> secondCell, int insert, int i)
    {
        if (i < index)
            return Cell(src, i);
        if (i < index + insert)
            return i == index ? newCell : secondCell;
        return Cell(src, i - insert + remove);
    }

    private static ReadOnlySpan<byte> Cell(ReadOnlySpan<byte> src, int i) =>
        src.Slice(PageFormat.CellOffset(src, i), CellSize(src, i));

    private static void WriteRange(
        ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, ReadOnlySpan<byte> secondCell, int insert, int from, int to,
        Span<byte> dest)
    {
        dest.Clear();
        dest[0] = src[0];
        BinaryPrimitives.WriteUInt16LittleEndian(dest[2..], (ushort)(to - from));
        var position = PageFormat.HeaderSize + (2 * (to - from));
        for (var i = from; i < to; i++)
        {
            var cell = CellAt(src, index, remove, newCell, secondCell, insert, i);
            BinaryPrimitives.WriteUInt16LittleEndian(dest[(PageFormat.HeaderSize + (2 * (i - from)))..], (ushort)position);
            cell.CopyTo(dest[position..]);
            position += cell.Length;
        }
    }

    /// <summary>Writes a page of <paramref name="type"/> holding just <paramref name="cell"/>.</summary>
    public static void WriteSingle(byte type, ReadOnlySpan<byte> cell, Span<byte> dest)
    {
        dest.Clear();
        PageFormat.WriteHeader(dest, type, 1);
        var offset = PageFormat.HeaderSize + 2;
        BinaryPrimitives.WriteUInt16LittleEndian(dest[PageFormat.HeaderSize..], (ushort)offset);
        cell.CopyTo(dest[offset..]);
    }

    /// <summary>
    /// <see cref="TrySplice"/> applied directly to <paramref name="page"/>: only the cells after the edit are moved.
    /// Returns false, leaving the page unchanged, when the result would not fit or would be empty.
    /// <paramref name="offsets"/> is scratch space of at least two bytes per cell.
    /// </summary>
    public static bool TrySpliceInPlace(
        Span<byte> page, int index, int remove, ReadOnlySpan<byte> newCell, Span<byte> offsets, ReadOnlySpan<byte> secondCell = default)
    {
        var count = PageFormat.Count(page);
        var insert = (newCell.IsEmpty ? 0 : 1) + (secondCell.IsEmpty ? 0 : 1);
        var newCount = count - remove + insert;
        if (newCount == 0)
            return false;

        var start = PageFormat.HeaderSize + (2 * count);
        var end = PageFormat.CellOffset(page, count - 1) + CellSize(page, count - 1);
        var tailStart = index + remove < count ? PageFormat.CellOffset(page, index + remove) : end;
        var headEnd = index < count ? PageFormat.CellOffset(page, index) : end;

        var newStart = PageFormat.HeaderSize + (2 * newCount);
        var newTailStart = newStart + (headEnd - start) + newCell.Length + secondCell.Length;
        var newEnd = newTailStart + (end - tailStart);
        if (newEnd > page.Length)
            return false;

        page.Slice(PageFormat.HeaderSize, 2 * count).CopyTo(offsets);
        var headShift = newStart - start;
        var tailShift = newTailStart - tailStart;

        // Whichever block moves right goes first so nothing is overwritten before it is moved.
        if (tailShift > 0)
        {
            page[tailStart..end].CopyTo(page[newTailStart..]);
            page[start..headEnd].CopyTo(page[newStart..]);
        }
        else
        {
            page[start..headEnd].CopyTo(page[newStart..]);
            page[tailStart..end].CopyTo(page[newTailStart..]);
        }

        var position = newStart + (headEnd - start);
        newCell.CopyTo(page[position..]);
        var firstLength = newCell.Length;
        secondCell.CopyTo(page[(position + firstLength)..]);

        var slot = PageFormat.HeaderSize;
        for (var i = 0; i < index; i++, slot += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(page[slot..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(offsets[(2 * i)..]) + headShift));
        if (!newCell.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(page[slot..], (ushort)position);
            slot += 2;
        }

        if (!secondCell.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(page[slot..], (ushort)(position + firstLength));
            slot += 2;
        }

        for (var i = index + remove; i < count; i++, slot += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(page[slot..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(offsets[(2 * i)..]) + tailShift));

        BinaryPrimitives.WriteUInt16LittleEndian(page[2..], (ushort)newCount);
        if (newEnd < end)
            page[newEnd..end].Clear();
        return true;
    }
}
