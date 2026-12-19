using System.Buffers.Binary;

namespace PhoenixLmdb.Tree;

/// <summary>
/// Builds an immutable B+tree bottom-up from entries already sorted by key (and by value, for
/// duplicate trees). Used for bulk loads and compaction; the incremental writer shares its page format.
/// </summary>
internal static class BTreeBuilder
{
    private readonly record struct Node(byte[] MinKey, byte[] MinValue, long Page);

    /// <summary>Writes the entries to <paramref name="store"/> as a new tree and returns its description.</summary>
    /// <param name="store">Destination for the new pages.</param>
    /// <param name="sortedEntries">Entries in strictly ascending order (key, then value when <paramref name="duplicates"/>).</param>
    /// <param name="duplicates">Whether the tree allows several values per key.</param>
    public static TreeInfo Build(IPageWriter store, IEnumerable<KeyValuePair<byte[], byte[]>> sortedEntries, bool duplicates)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sortedEntries);
        PageFormat.ValidatePageSize(store.PageSize);

        var pageSize = store.PageSize;
        var leaves = new List<Node>();
        var cells = new List<byte[]>();
        var used = PageFormat.HeaderSize;
        byte[] minKey = [];
        byte[] minValue = [];
        KeyValuePair<byte[], byte[]>? previous = null;
        long count = 0;

        foreach (var entry in sortedEntries)
        {
            KvLimits.ThrowIfInvalidKey(entry.Key);
            if (duplicates)
                KvLimits.ThrowIfInvalidDuplicateValue(entry.Value);

            if (previous is { } p)
            {
                var order = p.Key.AsSpan().SequenceCompareTo(entry.Key);
                if (duplicates && order == 0)
                    order = p.Value.AsSpan().SequenceCompareTo(entry.Value);
                if (order >= 0)
                    throw new ArgumentException("Entries must be strictly increasing.", nameof(sortedEntries));
            }

            previous = entry;
            var cell = EncodeLeafCell(store, entry.Key, entry.Value);
            if (cells.Count > 0 && used + 2 + cell.Length > pageSize)
                FlushLeaf();

            if (cells.Count == 0)
            {
                minKey = entry.Key;
                minValue = duplicates ? entry.Value : [];
            }

            cells.Add(cell);
            used += 2 + cell.Length;
            count++;
        }

        if (cells.Count > 0)
            FlushLeaf();
        if (leaves.Count == 0)
            return TreeInfo.Empty(duplicates);

        var level = leaves;
        var height = 1;
        while (level.Count > 1)
        {
            level = BuildBranchLevel(store, level);
            height++;
        }

        return new TreeInfo(level[0].Page, height, count, duplicates);

        void FlushLeaf()
        {
            leaves.Add(new Node(minKey, minValue, WritePage(store, PageFormat.Leaf, cells)));
            cells.Clear();
            used = PageFormat.HeaderSize;
        }
    }

    private static List<Node> BuildBranchLevel(IPageWriter store, List<Node> children)
    {
        var parents = new List<Node>();
        var cells = new List<byte[]>();
        var used = PageFormat.HeaderSize;
        var first = default(Node);

        foreach (var child in children)
        {
            var cell = new byte[PageFormat.BranchCellFixed + child.MinKey.Length + child.MinValue.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(cell, (ushort)child.MinKey.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(cell.AsSpan(2), (ushort)child.MinValue.Length);
            BinaryPrimitives.WriteInt64LittleEndian(cell.AsSpan(4), child.Page);
            child.MinKey.CopyTo(cell, PageFormat.BranchCellFixed);
            child.MinValue.CopyTo(cell, PageFormat.BranchCellFixed + child.MinKey.Length);

            if (cells.Count > 0 && used + 2 + cell.Length > store.PageSize)
                Flush();
            if (cells.Count == 0)
                first = child;
            cells.Add(cell);
            used += 2 + cell.Length;
        }

        Flush();
        return parents;

        void Flush()
        {
            parents.Add(new Node(first.MinKey, first.MinValue, WritePage(store, PageFormat.Branch, cells)));
            cells.Clear();
            used = PageFormat.HeaderSize;
        }
    }

    private static long WritePage(IPageWriter store, byte type, List<byte[]> cells)
    {
        var page = new byte[store.PageSize];
        PageFormat.WriteHeader(page, type, cells.Count);
        var offset = PageFormat.HeaderSize + (2 * cells.Count);
        for (var i = 0; i < cells.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(PageFormat.HeaderSize + (2 * i)), (ushort)offset);
            cells[i].CopyTo(page, offset);
            offset += cells[i].Length;
        }

        PageFormat.Seal(page);
        var number = store.Allocate();
        store.WritePage(number, page);
        return number;
    }

    private static byte[] EncodeLeafCell(IPageWriter store, byte[] key, byte[] value)
    {
        var inline = value.Length <= PageFormat.MaxInlineValue(store.PageSize);
        var payloadLength = inline ? value.Length : sizeof(long);
        var cell = new byte[PageFormat.LeafCellFixed + key.Length + payloadLength];
        BinaryPrimitives.WriteUInt16LittleEndian(cell, (ushort)key.Length);
        cell[2] = inline ? PageFormat.InlineValue : PageFormat.OverflowValue;
        BinaryPrimitives.WriteInt32LittleEndian(cell.AsSpan(3), value.Length);
        key.CopyTo(cell, PageFormat.LeafCellFixed);

        if (inline)
            value.CopyTo(cell, PageFormat.LeafCellFixed + key.Length);
        else
            BinaryPrimitives.WriteInt64LittleEndian(cell.AsSpan(PageFormat.LeafCellFixed + key.Length), WriteOverflow(store, value));
        return cell;
    }

    private static long WriteOverflow(IPageWriter store, byte[] value)
    {
        var chunk = store.PageSize - PageFormat.OverflowHeaderSize;
        var pages = (value.Length + chunk - 1) / chunk;
        var numbers = new long[pages];
        for (var i = 0; i < pages; i++)
            numbers[i] = store.Allocate();

        for (var i = 0; i < pages; i++)
        {
            var page = new byte[store.PageSize];
            PageFormat.WriteHeader(page, PageFormat.Overflow, 0);
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(PageFormat.HeaderSize), i + 1 < pages ? numbers[i + 1] : PageFormat.NoPage);
            var start = i * chunk;
            value.AsSpan(start, Math.Min(chunk, value.Length - start)).CopyTo(page.AsSpan(PageFormat.OverflowHeaderSize));
            PageFormat.Seal(page);
            store.WritePage(numbers[i], page);
        }

        return numbers[0];
    }
}
