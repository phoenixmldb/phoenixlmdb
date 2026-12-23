using System.Buffers.Binary;

namespace PhoenixLmdb.Tree;

/// <summary>
/// Copy-on-write B+tree mutations. Every change rewrites the pages on the path from the touched leaf
/// to the root; pages that belonged to a committed state are queued for freeing, never modified, so
/// readers of older snapshots are unaffected. Pages are split when full, removed when empty, and merged
/// into a sibling when a child falls under a quarter full.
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

    // Returned instead of a node list when a page already owned by this transaction was edited in place without
    // changing its number or first key, so no ancestor needs to be rewritten.
    private static readonly List<Node> Unchanged = [];

    private int _added;
    private byte[]? _scratch;
    private byte[]? _cellScratch;
    private byte[]? _offsetScratch;

    private int PageSize => pages.PageSize;

    public TreeInfo Put(TreeInfo info, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        _added = 0;

        List<Node>? nodes;
        if (info.Root < 0)
        {
            _added = 1;
            nodes = WriteLeaf(PageFormat.NoPage, [MakeLeafCell(key.ToArray(), value.ToArray(), info.Duplicates)], info.Duplicates);
            info = info with { Height = 1 };
        }
        else
        {
            nodes = PutInto(info.Root, info.Height, key, value, info.Duplicates, rightmost: true);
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
        if (ReferenceEquals(nodes, Unchanged))
            return info with { Count = count };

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

    private List<Node>? PutInto(long page, int height, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool dups, bool rightmost)
    {
        var data = pages.ReadPage(page);
        if (height == 1)
        {
            var index = LeafSearch(data.Span, key, value, dups, out var exact);
            if (exact && dups)
                return null;

            var cellBytes = LeafCellSpan(key, value);
            if (exact)
                FreeLeafValue(data.Span, index);
            else
                _added++;

            if (TryEdit(page, data.Span, index, exact ? 1 : 0, cellBytes, dups, out var edited))
                return edited;

            if (rightmost && !exact && index == PageFormat.Count(data.Span))
                return AppendLeaf(data.Span, page, cellBytes, dups);

            if (TryEditSplit(page, data.Span, index, exact ? 1 : 0, cellBytes, dups, out edited))
                return edited;

            var cells = DecodeLeaf(data.Span, dups);
            var cell = new Cell(key.ToArray(), dups ? value.ToArray() : [], cellBytes.ToArray());
            if (exact)
                cells[index] = cell;
            else
                cells.Insert(index, cell);
            return WriteLeaf(page, cells, dups);
        }

        var childIndex = Route(data.Span, key, value, dups, out var child);
        var last = childIndex == PageFormat.Count(data.Span) - 1;
        var replaced = PutInto(child, height - 1, key, value, dups, rightmost && last);
        return replaced is null || ReferenceEquals(replaced, Unchanged) ? replaced : ReplaceChild(page, data, childIndex, replaced, dups, rightmost && last);
    }

    private List<Node>? DeleteFrom(long page, int height, byte[] key, byte[]? value, bool dups)
    {
        var data = pages.ReadPage(page);
        if (height == 1)
        {
            if (!(dups && value is null) && PageFormat.Count(data.Span) > 1)
            {
                var at = LeafSearch(data.Span, key, value ?? [], dups, out var found);
                if (!found)
                    return null;

                FreeLeafValue(data.Span, at);
                _added--;
                TryEdit(page, data.Span, at, 1, [], dups, out var removedNodes);
                return removedNodes;
            }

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

        if (!dups || value is not null)
        {
            var childIndex = Route(data.Span, key, value ?? [], dups, out var child);
            var replaced = DeleteFrom(child, height - 1, key, value, dups);
            return FinishDelete(page, data, childIndex, child, replaced, dups);
        }

        var branch = DecodeBranch(data.Span, dups);

        // Duplicates of one key can straddle children whose separators carry the same key.
        for (var i = 0; i < branch.Count; i++)
        {
            if (i > 0 && branch[i].Key.AsSpan().SequenceCompareTo(key) > 0)
                break;
            if (i + 1 < branch.Count && branch[i + 1].Key.AsSpan().SequenceCompareTo(key) < 0)
                continue;

            var replaced = DeleteFrom(branch[i].Child, height - 1, key, null, dups);
            if (replaced is not null)
                return FinishDelete(page, data, i, branch[i].Child, replaced, dups);
        }

        return null;
    }

    /// <summary>Applies a child's result after a delete, first merging the child into a neighbour if it became sparse.</summary>
    private List<Node>? FinishDelete(long page, ReadOnlyMemory<byte> data, int index, long child, List<Node>? replaced, bool dups)
    {
        if (replaced is null)
            return null;

        var unchanged = ReferenceEquals(replaced, Unchanged);
        if (unchanged || replaced.Count == 1)
        {
            var merged = TryMerge(page, data, index, unchanged ? child : replaced[0].Page, dups);
            if (merged is not null)
                return merged;
        }

        return unchanged ? replaced : ReplaceChild(page, data, index, replaced, dups);
    }

    /// <summary>
    /// Merges a child under a quarter full into its right (or else left) neighbour when the two fit in
    /// three quarters of a page, so deleting scattered keys gives pages back instead of leaving them sparse.
    /// </summary>
    private List<Node>? TryMerge(long page, ReadOnlyMemory<byte> data, int index, long childNumber, bool dups)
    {
        var parent = data.Span;
        var count = PageFormat.Count(parent);
        if (count < 2)
            return null;

        var childData = pages.ReadPage(childNumber).Span;
        var childUsed = UsedBytes(childData);
        if (childUsed * 4 >= PageSize)
            return null;

        var siblingIndex = index + 1 < count ? index + 1 : index - 1;
        PageFormat.ReadBranchCell(parent, siblingIndex, out _, out _, out var siblingNumber);
        var siblingData = pages.ReadPage(siblingNumber).Span;
        if (childUsed + UsedBytes(siblingData) - PageFormat.HeaderSize > PageSize * 3 / 4)
            return null;

        var leftIndex = Math.Min(index, siblingIndex);
        var (leftNumber, rightNumber) = index < siblingIndex ? (childNumber, siblingNumber) : (siblingNumber, childNumber);
        var leftData = index < siblingIndex ? childData : siblingData;
        var rightData = index < siblingIndex ? siblingData : childData;
        var isLeaf = leftData[0] == PageFormat.Leaf;
        var cells = isLeaf ? DecodeLeaf(leftData, dups) : DecodeBranch(leftData, dups);
        cells.AddRange(isLeaf ? DecodeLeaf(rightData, dups) : DecodeBranch(rightData, dups));

        pages.Free(rightNumber);
        var merged = WritePage(leftNumber, isLeaf ? PageFormat.Leaf : PageFormat.Branch, cells, dups);

        var branch = DecodeBranch(parent, dups);
        branch.RemoveRange(leftIndex, 2);
        branch.Insert(leftIndex, MakeBranchCell(merged[0]));
        return WriteBranch(page, branch, dups);
    }

    /// <summary>Bytes from the start of the page to the end of its last cell (cells are stored contiguously, in order).</summary>
    private static int UsedBytes(ReadOnlySpan<byte> page)
    {
        var last = PageFormat.Count(page) - 1;
        return PageFormat.CellOffset(page, last) + PageEdit.CellSize(page, last);
    }

    private List<Node> ReplaceChild(long page, ReadOnlyMemory<byte> data, int index, List<Node> replacement, bool dups, bool append = false)
    {
        if (replacement.Count is 1 or 2)
        {
            var first = BranchCellBytes(replacement[0]);
            var second = replacement.Count == 2 ? BranchCellBytes(replacement[1]) : [];
            if (TryEdit(page, data.Span, index, 1, first, dups, out var edited, second)
                || TryEditSplit(page, data.Span, index, 1, first, dups, out edited, second, append && replacement.Count == 2))
                return edited;
        }

        var branch = DecodeBranch(data.Span, dups);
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

    /// <summary>Index and page of the child whose range holds (key, value): the last separator at or before it, or the first child.</summary>
    private static int Route(ReadOnlySpan<byte> page, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool dups, out long child)
    {
        var lo = 1;
        var hi = PageFormat.Count(page);
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            PageFormat.ReadBranchCell(page, mid, out var separator, out var separatorValue, out _);
            var order = key.SequenceCompareTo(separator);
            if (order == 0 && dups)
                order = value.SequenceCompareTo(separatorValue);
            if (order >= 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        PageFormat.ReadBranchCell(page, lo - 1, out _, out _, out child);
        return lo - 1;
    }

    /// <summary>First leaf cell ordered at or after (key, value), read straight from the page.</summary>
    private static int LeafSearch(ReadOnlySpan<byte> page, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool dups, out bool exact)
    {
        var count = PageFormat.Count(page);
        var lo = 0;
        var hi = count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (CompareLeaf(page, mid, key, value, dups) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        exact = lo < count && CompareLeaf(page, lo, key, value, dups) == 0;
        return lo;
    }

    /// <summary>Orders cell <paramref name="index"/> against (key, value).</summary>
    private static int CompareLeaf(ReadOnlySpan<byte> page, int index, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, bool dups)
    {
        PageFormat.ReadLeafCell(page, index, out var cellKey, out _, out _, out var payload);
        var order = cellKey.SequenceCompareTo(key);
        return order != 0 || !dups ? order : payload.SequenceCompareTo(value);
    }

    /// <summary>Frees every page of the tree, including overflow chains. The tree must not be used afterwards.</summary>
    public void FreeTree(TreeInfo info)
    {
        if (info.Root >= 0)
            FreeSubtree(info.Root, 1, info.Height);
    }

    private void FreeSubtree(long page, int level, int height)
    {
        var data = pages.ReadPage(page).Span;
        var count = PageFormat.Count(data);
        if (level == height)
        {
            for (var i = 0; i < count; i++)
                FreeLeafValue(data, i);
        }
        else
        {
            var children = new long[count];
            for (var i = 0; i < count; i++)
            {
                PageFormat.ReadBranchCell(data, i, out _, out _, out var child);
                children[i] = child;
            }

            foreach (var child in children)
                FreeSubtree(child, level + 1, height);
        }

        pages.Free(page);
    }

    private void FreeLeafValue(ReadOnlySpan<byte> page, int index)
    {
        PageFormat.ReadLeafCell(page, index, out _, out var flags, out _, out var payload);
        if (flags != PageFormat.OverflowValue)
            return;

        foreach (var overflowPage in OverflowChain.Pages(pages, BinaryPrimitives.ReadInt64LittleEndian(payload)))
            pages.Free(overflowPage);
    }

    /// <summary>
    /// Replaces <paramref name="remove"/> cells at <paramref name="index"/> by <paramref name="newCell"/> without decoding
    /// the page. Returns false, changing nothing, when the result would not fit one page or would be empty.
    /// </summary>
    private bool TryEdit(
        long old, ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, bool dups, out List<Node> nodes,
        ReadOnlySpan<byte> secondCell = default)
    {
        nodes = null!;
        if (pages.TryGetDirty(old) is { } dirty)
        {
            var sameFirst = index > 0 || FirstCellKept(dirty, remove, newCell, dups);
            if (!PageEdit.TrySpliceInPlace(dirty, index, remove, newCell, _offsetScratch ??= pages.RentScratch(), secondCell))
                return false;

            nodes = sameFirst ? Unchanged : [FirstNode(dirty, old, dups)];
            return true;
        }

        var target = pages.Rent();
        if (!PageEdit.TrySplice(src, index, remove, newCell, target, secondCell))
        {
            pages.Return(target);
            return false;
        }

        pages.Free(old);
        var number = pages.Allocate();
        pages.Write(number, target);
        nodes = [FirstNode(target, number, dups)];
        return true;
    }

    /// <summary>Whether an edit at index 0 leaves the page's first cell equal (as far as its parent separator cares).</summary>
    private static bool FirstCellKept(ReadOnlySpan<byte> page, int remove, ReadOnlySpan<byte> newCell, bool dups)
    {
        if (remove == 0 || newCell.IsEmpty)
            return false;

        var old = page.Slice(PageFormat.CellOffset(page, 0), PageEdit.CellSize(page, 0));
        if (page[0] == PageFormat.Leaf)
        {
            if (dups)
                return old.SequenceEqual(newCell);

            var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(old);
            return BinaryPrimitives.ReadUInt16LittleEndian(newCell) == keyLength
                && old.Slice(PageFormat.LeafCellFixed, keyLength).SequenceEqual(newCell.Slice(PageFormat.LeafCellFixed, keyLength));
        }

        return old[..4].SequenceEqual(newCell[..4]) && old[PageFormat.BranchCellFixed..].SequenceEqual(newCell[PageFormat.BranchCellFixed..]);
    }

    /// <summary>Appending past the last cell of the rightmost leaf: the leaf stays as it is and the cell starts a new page.</summary>
    private List<Node> AppendLeaf(ReadOnlySpan<byte> src, long old, ReadOnlySpan<byte> cell, bool dups)
    {
        var page = pages.Rent();
        PageEdit.WriteSingle(PageFormat.Leaf, cell, page);
        var number = pages.Allocate();
        pages.Write(number, page);
        return [FirstNode(src, old, dups), FirstNode(page, number, dups)];
    }

    /// <summary>Byte-level counterpart of <see cref="TryEdit"/> for an edit that overflows the page: splits it in two.</summary>
    private bool TryEditSplit(
        long old, ReadOnlySpan<byte> src, int index, int remove, ReadOnlySpan<byte> newCell, bool dups, out List<Node> nodes,
        ReadOnlySpan<byte> secondCell = default, bool append = false)
    {
        nodes = null!;
        var scratch = _scratch ??= new byte[PageSize];
        var rightPage = pages.Rent();
        if (!PageEdit.TrySplitSplice(src, index, remove, newCell, scratch, rightPage, secondCell, append))
        {
            pages.Return(rightPage);
            return false;
        }

        var reuse = pages.IsDirty(old);
        if (!reuse)
            pages.Free(old);

        var leftNumber = reuse ? old : pages.Allocate();
        var leftPage = reuse ? pages.TryGetDirty(old)! : pages.Rent();
        scratch.CopyTo(leftPage, 0);
        var rightNumber = pages.Allocate();
        pages.Write(leftNumber, leftPage);
        pages.Write(rightNumber, rightPage);
        nodes = [FirstNode(leftPage, leftNumber, dups), FirstNode(rightPage, rightNumber, dups)];
        return true;
    }

    private static bool SameFirstCell(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, bool dups)
    {
        if (before[0] == PageFormat.Leaf)
        {
            PageFormat.ReadLeafCell(before, 0, out var k1, out var f1, out _, out var p1);
            PageFormat.ReadLeafCell(after, 0, out var k2, out var f2, out _, out var p2);
            return k1.SequenceEqual(k2) && (!dups || (f1 == f2 && p1.SequenceEqual(p2)));
        }

        PageFormat.ReadBranchCell(before, 0, out var s1, out var v1, out _);
        PageFormat.ReadBranchCell(after, 0, out var s2, out var v2, out _);
        return s1.SequenceEqual(s2) && (!dups || v1.SequenceEqual(v2));
    }

    private static Node FirstNode(ReadOnlySpan<byte> page, long number, bool dups)
    {
        if (page[0] == PageFormat.Leaf)
        {
            PageFormat.ReadLeafCell(page, 0, out var key, out var flags, out _, out var payload);
            return new Node(key.ToArray(), dups && flags == PageFormat.InlineValue ? payload.ToArray() : [], number);
        }

        PageFormat.ReadBranchCell(page, 0, out var separator, out var separatorValue, out _);
        return new Node(separator.ToArray(), dups ? separatorValue.ToArray() : [], number);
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
        var page = pages.TryGetDirty(number) ?? pages.Rent();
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

    private Cell MakeLeafCell(byte[] key, byte[] value, bool dups) => new(key, dups ? value : [], LeafCellBytes(key, value));

    private byte[] LeafCellBytes(byte[] key, byte[] value) => LeafCellSpan(key, value).ToArray();

    /// <summary>Encodes a leaf cell into a reused buffer; valid until the next call.</summary>
    private ReadOnlySpan<byte> LeafCellSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var inline = value.Length <= PageFormat.MaxInlineValue(PageSize);
        var payloadLength = inline ? value.Length : sizeof(long);
        var length = PageFormat.LeafCellFixed + key.Length + payloadLength;
        var bytes = (_cellScratch ??= pages.RentScratch()).AsSpan(0, length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)key.Length);
        bytes[2] = inline ? PageFormat.InlineValue : PageFormat.OverflowValue;
        BinaryPrimitives.WriteInt32LittleEndian(bytes[3..], value.Length);
        key.CopyTo(bytes[PageFormat.LeafCellFixed..]);

        if (inline)
        {
            value.CopyTo(bytes[(PageFormat.LeafCellFixed + key.Length)..]);
        }
        else
        {
            var head = OverflowChain.Write(PageSize, value, pages.Allocate, pages.Write, pages.Rent);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[(PageFormat.LeafCellFixed + key.Length)..], head);
        }

        return bytes;
    }

    private static Cell MakeBranchCell(Node node) => new(node.Key, node.Value, BranchCellBytes(node), node.Page);

    private static byte[] BranchCellBytes(Node node)
    {
        var bytes = new byte[PageFormat.BranchCellFixed + node.Key.Length + node.Value.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)node.Key.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)node.Value.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), node.Page);
        node.Key.CopyTo(bytes, PageFormat.BranchCellFixed);
        node.Value.CopyTo(bytes, PageFormat.BranchCellFixed + node.Key.Length);
        return bytes;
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
