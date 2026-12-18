using System.Buffers.Binary;

namespace PhoenixKv.Tree;

/// <summary>
/// Copy-on-write B+tree mutations. Every change rewrites the pages on the path from the touched leaf
/// to the root; pages that belonged to a committed state are queued for freeing, never modified, so
/// readers of older snapshots are unaffected. Pages are split when full and removed when empty;
/// underfull pages are not merged.
/// </summary>
internal sealed class BTreeWriter(WritePages pages)
{
    private sealed class Cell(byte[] key, byte[] sortValue, byte[] bytes, long child = PageFormat.NoPage)
    {
        public byte[] Key { get; } = key;

        /// <summary>Duplicate trees: the entry value (leaf) or separator value (branch). Otherwise empty.</summary>
        public byte[] SortValue { get; } = sortValue;

        public byte[] Bytes { get; } = bytes;

        public long Child { get; } = child;

        public int Size => 2 + Bytes.Length;
    }

    private readonly record struct Node(byte[] Key, byte[] Value, long Page);

    private int _added;

    private int PageSize => pages.PageSize;

    public TreeInfo Put(TreeInfo info, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var keyBytes = key.ToArray();
        var valueBytes = value.ToArray();
        _added = 0;

        List<Node>? nodes;
        if (info.Root < 0)
        {
            _added = 1;
            nodes = WriteLeaf(PageFormat.NoPage, [MakeLeafCell(keyBytes, valueBytes, info.Duplicates)], info.Duplicates);
            info = info with { Height = 1 };
        }
        else
        {
            nodes = PutInto(info.Root, info.Height, keyBytes, valueBytes, info.Duplicates);
            if (nodes is null)
                return info;
        }

        return Finish(info, nodes, _added);
    }

    /// <summary>
    /// Deletes one entry. In a duplicate tree, a null <paramref name="value"/> removes every value of the key
    /// and otherwise only that pair; a plain tree removes the key.
    /// </summary>
    public TreeInfo Delete(TreeInfo info, ReadOnlySpan<byte> key, byte[]? value, out int removed)
    {
        removed = 0;
        var keyBytes = key.ToArray();
        while (info.Root >= 0)
        {
            _added = 0;
            var nodes = DeleteFrom(info.Root, info.Height, keyBytes, value, info.Duplicates);
            if (nodes is null)
                break;

            removed += -_added;
            info = Finish(info, nodes, _added);
            if (value is not null || !info.Duplicates)
                break;
        }

        return info;
    }

    private TreeInfo Finish(TreeInfo info, List<Node> nodes, int delta)
    {
        var count = info.Count + delta;
        if (nodes.Count == 0)
            return TreeInfo.Empty(info.Duplicates);

        var height = info.Height;
        while (nodes.Count > 1)
        {
            nodes = WriteBranch(PageFormat.NoPage, [.. nodes.Select(n => MakeBranchCell(n))], info.Duplicates);
            height++;
        }

        var root = nodes[0].Page;
        while (height > 1)
        {
            var page = pages.ReadPage(root).Span;
            if (PageFormat.Count(page) != 1)
                break;

            PageFormat.ReadBranchCell(page, 0, out _, out _, out var child);
            pages.Free(root);
            root = child;
            height--;
        }

        return info with { Root = root, Height = height, Count = count };
    }

    private List<Node>? PutInto(long page, int height, byte[] key, byte[] value, bool dups)
    {
        var data = pages.ReadPage(page);
        if (height == 1)
        {
            var cells = DecodeLeaf(data.Span, dups);
            var index = LowerBound(cells, key, value, dups, out var exact);
            if (exact)
            {
                if (dups)
                    return null;
                FreeValue(cells[index]);
                cells[index] = MakeLeafCell(key, value, dups);
            }
            else
            {
                cells.Insert(index, MakeLeafCell(key, value, dups));
                _added++;
            }

            return WriteLeaf(page, cells, dups);
        }

        var branch = DecodeBranch(data.Span, dups);
        var childIndex = Route(branch, key, value, dups);
        var replaced = PutInto(branch[childIndex].Child, height - 1, key, value, dups);
        return replaced is null ? null : ReplaceChild(page, branch, childIndex, replaced, dups);
    }

    private List<Node>? DeleteFrom(long page, int height, byte[] key, byte[]? value, bool dups)
    {
        var data = pages.ReadPage(page);
        if (height == 1)
        {
            var cells = DecodeLeaf(data.Span, dups);
            var first = LowerBound(cells, key, value ?? [], dups, out var exact);
            var end = first;
            if (dups && value is null)
            {
                while (end < cells.Count && cells[end].Key.AsSpan().SequenceEqual(key))
                    end++;
            }
            else if (exact)
            {
                end++;
            }

            if (end == first)
                return null;

            for (var i = first; i < end; i++)
                FreeValue(cells[i]);
            cells.RemoveRange(first, end - first);
            _added -= end - first;
            return WriteLeaf(page, cells, dups);
        }

        var branch = DecodeBranch(data.Span, dups);
        if (!dups || value is not null)
        {
            var childIndex = Route(branch, key, value ?? [], dups);
            var replaced = DeleteFrom(branch[childIndex].Child, height - 1, key, value, dups);
            return replaced is null ? null : ReplaceChild(page, branch, childIndex, replaced, dups);
        }

        // Duplicates of one key can straddle children whose separators carry the same key.
        for (var i = 0; i < branch.Count; i++)
        {
            if (i > 0 && branch[i].Key.AsSpan().SequenceCompareTo(key) > 0)
                break;
            if (i + 1 < branch.Count && branch[i + 1].Key.AsSpan().SequenceCompareTo(key) < 0)
                continue;

            var replaced = DeleteFrom(branch[i].Child, height - 1, key, null, dups);
            if (replaced is not null)
                return ReplaceChild(page, branch, i, replaced, dups);
        }

        return null;
    }

    private List<Node> ReplaceChild(long page, List<Cell> branch, int index, List<Node> replacement, bool dups)
    {
        branch.RemoveAt(index);
        branch.InsertRange(index, replacement.Select(n => MakeBranchCell(n)));
        return WriteBranch(page, branch, dups);
    }

    private static int Compare(byte[] key, byte[] value, Cell cell, bool dups)
    {
        var order = key.AsSpan().SequenceCompareTo(cell.Key);
        return order != 0 || !dups ? order : value.AsSpan().SequenceCompareTo(cell.SortValue);
    }

    /// <summary>First cell ordered at or after (key, value).</summary>
    private static int LowerBound(List<Cell> cells, byte[] key, byte[] value, bool dups, out bool exact)
    {
        var lo = 0;
        var hi = cells.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Compare(key, value, cells[mid], dups) > 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        exact = lo < cells.Count && Compare(key, value, cells[lo], dups) == 0;
        return lo;
    }

    /// <summary>The child whose range holds (key, value): the last separator at or before it, or the first child.</summary>
    private static int Route(List<Cell> branch, byte[] key, byte[] value, bool dups)
    {
        var lo = 1;
        var hi = branch.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Compare(key, value, branch[mid], dups) >= 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo - 1;
    }

    private List<Node> WriteLeaf(long old, List<Cell> cells, bool dups) => WritePage(old, PageFormat.Leaf, cells, dups);

    private List<Node> WriteBranch(long old, List<Cell> cells, bool dups) => WritePage(old, PageFormat.Branch, cells, dups);

    /// <summary>Writes cells as one page, or two when they do not fit, replacing <paramref name="old"/> if it is a real page.</summary>
    private List<Node> WritePage(long old, byte type, List<Cell> cells, bool dups)
    {
        var reuse = old != PageFormat.NoPage && pages.IsDirty(old);
        if (old != PageFormat.NoPage && !reuse)
            pages.Free(old);
        if (cells.Count == 0)
        {
            if (reuse)
                pages.Free(old);
            return [];
        }

        var total = PageFormat.HeaderSize + cells.Sum(c => c.Size);
        var nodes = new List<Node>(2);
        if (total <= PageSize)
        {
            nodes.Add(Emit(reuse ? old : pages.Allocate(), type, cells, dups));
            return nodes;
        }

        var split = FindSplit(cells);
        nodes.Add(Emit(reuse ? old : pages.Allocate(), type, cells.GetRange(0, split), dups));
        nodes.Add(Emit(pages.Allocate(), type, cells.GetRange(split, cells.Count - split), dups));
        return nodes;
    }

    /// <summary>Split index that minimizes the fuller half, so both always fit when no cell exceeds half a page.</summary>
    private int FindSplit(List<Cell> cells)
    {
        var total = cells.Sum(c => c.Size);
        var best = 1;
        var bestMax = int.MaxValue;
        var left = 0;
        for (var i = 1; i < cells.Count; i++)
        {
            left += cells[i - 1].Size;
            var fuller = Math.Max(left, total - left);
            if (fuller < bestMax)
            {
                bestMax = fuller;
                best = i;
            }
        }

        if (bestMax + PageFormat.HeaderSize > PageSize)
            throw new InvalidOperationException("Cells cannot be split to fit a page.");
        return best;
    }

    private Node Emit(long number, byte type, List<Cell> cells, bool dups)
    {
        // A page this transaction already owns is rebuilt in place; it is sealed once, at commit.
        var page = pages.TryGetDirty(number) ?? new byte[PageSize];
        Array.Clear(page);
        PageFormat.WriteHeader(page, type, cells.Count);
        var offset = PageFormat.HeaderSize + (2 * cells.Count);
        for (var i = 0; i < cells.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(PageFormat.HeaderSize + (2 * i)), (ushort)offset);
            cells[i].Bytes.CopyTo(page, offset);
            offset += cells[i].Bytes.Length;
        }

        pages.Write(number, page);
        return new Node(cells[0].Key, dups ? cells[0].SortValue : [], number);
    }

    private Cell MakeLeafCell(byte[] key, byte[] value, bool dups)
    {
        var inline = value.Length <= PageFormat.MaxInlineValue(PageSize);
        var payloadLength = inline ? value.Length : sizeof(long);
        var bytes = new byte[PageFormat.LeafCellFixed + key.Length + payloadLength];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)key.Length);
        bytes[2] = inline ? PageFormat.InlineValue : PageFormat.OverflowValue;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(3), value.Length);
        key.CopyTo(bytes, PageFormat.LeafCellFixed);

        if (inline)
        {
            value.CopyTo(bytes, PageFormat.LeafCellFixed + key.Length);
        }
        else
        {
            var head = OverflowChain.Write(PageSize, value, pages.Allocate, pages.Write);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(PageFormat.LeafCellFixed + key.Length), head);
        }

        return new Cell(key, dups ? value : [], bytes);
    }

    private static Cell MakeBranchCell(Node node)
    {
        var bytes = new byte[PageFormat.BranchCellFixed + node.Key.Length + node.Value.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)node.Key.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)node.Value.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), node.Page);
        node.Key.CopyTo(bytes, PageFormat.BranchCellFixed);
        node.Value.CopyTo(bytes, PageFormat.BranchCellFixed + node.Key.Length);
        return new Cell(node.Key, node.Value, bytes, node.Page);
    }

    private static List<Cell> DecodeLeaf(ReadOnlySpan<byte> page, bool dups)
    {
        var count = PageFormat.Count(page);
        var cells = new List<Cell>(count + 1);
        for (var i = 0; i < count; i++)
        {
            PageFormat.ReadLeafCell(page, i, out var key, out var flags, out _, out var payload);
            var offset = PageFormat.CellOffset(page, i);
            var length = PageFormat.LeafCellFixed + key.Length + payload.Length;
            var sortValue = dups && flags == PageFormat.InlineValue ? payload.ToArray() : [];
            cells.Add(new Cell(key.ToArray(), sortValue, page.Slice(offset, length).ToArray()));
        }

        return cells;
    }

    private static List<Cell> DecodeBranch(ReadOnlySpan<byte> page, bool dups)
    {
        var count = PageFormat.Count(page);
        var cells = new List<Cell>(count + 1);
        for (var i = 0; i < count; i++)
        {
            PageFormat.ReadBranchCell(page, i, out var key, out var separator, out var child);
            var offset = PageFormat.CellOffset(page, i);
            var length = PageFormat.BranchCellFixed + key.Length + separator.Length;
            cells.Add(new Cell(key.ToArray(), dups ? separator.ToArray() : [], page.Slice(offset, length).ToArray(), child));
        }

        return cells;
    }

    private void FreeValue(Cell leafCell)
    {
        var keyLength = leafCell.Key.Length;
        if (leafCell.Bytes[2] != PageFormat.OverflowValue)
            return;

        var head = BinaryPrimitives.ReadInt64LittleEndian(leafCell.Bytes.AsSpan(PageFormat.LeafCellFixed + keyLength));
        foreach (var page in OverflowChain.Pages(pages, head))
            pages.Free(page);
    }
}
