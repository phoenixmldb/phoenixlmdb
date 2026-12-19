using System.Buffers.Binary;

namespace PhoenixLmdb.Tree;

/// <summary>
/// Read-only cursor with the same positioning rules as <see cref="IKvCursor"/>. Not thread-safe;
/// <see cref="Key"/> and <see cref="Value"/> are valid until the next move.
/// </summary>
internal sealed class BTreeCursor
{
    private struct Frame
    {
        public ReadOnlyMemory<byte> Page;
        public int Index;
    }

    private readonly BTreeReader _tree;
    private readonly Frame[] _path;
    private bool _positioned;
    private byte[]? _overflowValue;

    internal BTreeCursor(BTreeReader tree)
    {
        _tree = tree;
        _path = new Frame[Math.Max(tree.Info.Height, 1)];
    }

    private int Height => _tree.Info.Height;

    private bool Duplicates => _tree.Info.Duplicates;

    /// <inheritdoc cref="IKvCursor.IsPositioned"/>
    public bool IsPositioned => _positioned;

    /// <inheritdoc cref="IKvCursor.Key"/>
    public ReadOnlySpan<byte> Key
    {
        get
        {
            EnsurePositioned();
            ref readonly var leaf = ref _path[Height - 1];
            PageFormat.ReadLeafCell(leaf.Page.Span, leaf.Index, out var key, out _, out _, out _);
            return key;
        }
    }

    /// <inheritdoc cref="IKvCursor.Value"/>
    public ReadOnlySpan<byte> Value
    {
        get
        {
            EnsurePositioned();
            ref readonly var leaf = ref _path[Height - 1];
            PageFormat.ReadLeafCell(leaf.Page.Span, leaf.Index, out _, out var flags, out var length, out var payload);
            if (flags == PageFormat.InlineValue)
                return payload;

            return _overflowValue ??= ReadOverflow(BinaryPrimitives.ReadInt64LittleEndian(payload), length);
        }
    }

    /// <inheritdoc cref="IKvCursor.SetKey"/>
    public bool SetKey(ReadOnlySpan<byte> key)
    {
        KvLimits.ThrowIfInvalidKey(key);
        if (SeekLowerBound(key, []) && Key.SequenceEqual(key))
            return true;

        return Unposition();
    }

    /// <inheritdoc cref="IKvCursor.SetRange"/>
    public bool SetRange(ReadOnlySpan<byte> key)
    {
        KvLimits.ThrowIfInvalidKey(key);
        return SeekLowerBound(key, []);
    }

    /// <inheritdoc cref="IKvCursor.MoveFirst"/>
    public bool MoveFirst()
    {
        if (_tree.Info.Root < 0)
            return Unposition();
        Descend(0, _tree.Info.Root, last: false);
        return Position();
    }

    /// <inheritdoc cref="IKvCursor.MoveLast"/>
    public bool MoveLast()
    {
        if (_tree.Info.Root < 0)
            return Unposition();
        Descend(0, _tree.Info.Root, last: true);
        return Position();
    }

    /// <inheritdoc cref="IKvCursor.MoveNext"/>
    public bool MoveNext()
    {
        if (!_positioned)
            return MoveFirst();
        _overflowValue = null;
        return Advance() ? Position() : Unposition();
    }

    /// <inheritdoc cref="IKvCursor.MovePrevious"/>
    public bool MovePrevious()
    {
        if (!_positioned)
            return MoveLast();
        _overflowValue = null;
        return Retreat() ? Position() : Unposition();
    }

    /// <summary>Moves to the next value of the current key; leaves the cursor untouched and returns false if there is none.</summary>
    public bool MoveNextDuplicate()
    {
        if (!Duplicates || !_positioned)
            return false;

        ref var leaf = ref _path[Height - 1];
        if (leaf.Index + 1 < PageFormat.Count(leaf.Page.Span))
        {
            PageFormat.ReadLeafCell(leaf.Page.Span, leaf.Index, out var current, out _, out _, out _);
            PageFormat.ReadLeafCell(leaf.Page.Span, leaf.Index + 1, out var next, out _, out _, out _);
            if (!current.SequenceEqual(next))
                return false;
            leaf.Index++;
            _overflowValue = null;
            return true;
        }

        var saved = (Frame[])_path.Clone();
        var currentKey = Key.ToArray();
        if (Advance() && Key.SequenceEqual(currentKey))
        {
            _overflowValue = null;
            return true;
        }

        saved.CopyTo(_path, 0);
        return false;
    }

    private bool SeekLowerBound(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        _overflowValue = null;
        if (_tree.Info.Root < 0)
            return Unposition();

        var pageNumber = _tree.Info.Root;
        for (var level = 0; level < Height; level++)
        {
            var page = LoadPage(pageNumber, level);
            if (level == Height - 1)
            {
                var index = LeafLowerBound(page.Span, key, value);
                _path[level] = new Frame { Page = page, Index = index };
                if (index < PageFormat.Count(page.Span))
                    return Position();

                _path[level].Index = index - 1;
                return Advance() ? Position() : Unposition();
            }

            var child = BranchChild(page.Span, key, value);
            _path[level] = new Frame { Page = page, Index = child };
            PageFormat.ReadBranchCell(page.Span, child, out _, out _, out pageNumber);
        }

        return Unposition();
    }

    private int LeafLowerBound(ReadOnlySpan<byte> page, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        int low = 0, high = PageFormat.Count(page);
        while (low < high)
        {
            var mid = (low + high) >>> 1;
            PageFormat.ReadLeafCell(page, mid, out var entryKey, out _, out _, out var payload);
            var order = entryKey.SequenceCompareTo(key);
            if (order == 0 && Duplicates)
                order = payload.SequenceCompareTo(value);
            if (order < 0)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private int BranchChild(ReadOnlySpan<byte> page, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        int low = 0, high = PageFormat.Count(page) - 1, result = 0;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            PageFormat.ReadBranchCell(page, mid, out var separator, out var separatorValue, out _);
            var order = separator.SequenceCompareTo(key);
            if (order == 0 && Duplicates)
                order = separatorValue.SequenceCompareTo(value);
            if (order <= 0)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private bool Advance()
    {
        ref var leaf = ref _path[Height - 1];
        if (leaf.Index + 1 < PageFormat.Count(leaf.Page.Span))
        {
            leaf.Index++;
            return true;
        }

        for (var level = Height - 2; level >= 0; level--)
        {
            ref var frame = ref _path[level];
            if (frame.Index + 1 < PageFormat.Count(frame.Page.Span))
            {
                frame.Index++;
                Descend(level + 1, ChildOf(frame), last: false);
                return true;
            }
        }

        return false;
    }

    private bool Retreat()
    {
        ref var leaf = ref _path[Height - 1];
        if (leaf.Index > 0)
        {
            leaf.Index--;
            return true;
        }

        for (var level = Height - 2; level >= 0; level--)
        {
            ref var frame = ref _path[level];
            if (frame.Index > 0)
            {
                frame.Index--;
                Descend(level + 1, ChildOf(frame), last: true);
                return true;
            }
        }

        return false;
    }

    private void Descend(int level, long pageNumber, bool last)
    {
        for (; level < Height; level++)
        {
            var page = LoadPage(pageNumber, level);
            var count = PageFormat.Count(page.Span);
            if (count == 0)
                throw new InvalidDataException($"Page {pageNumber} is empty.");

            var index = last ? count - 1 : 0;
            _path[level] = new Frame { Page = page, Index = index };
            if (level < Height - 1)
                PageFormat.ReadBranchCell(page.Span, index, out _, out _, out pageNumber);
        }
    }

    private static long ChildOf(in Frame frame)
    {
        PageFormat.ReadBranchCell(frame.Page.Span, frame.Index, out _, out _, out var child);
        return child;
    }

    private ReadOnlyMemory<byte> LoadPage(long pageNumber, int level)
    {
        var page = _tree.Pages.ReadPage(pageNumber);
        var expected = level == Height - 1 ? PageFormat.Leaf : PageFormat.Branch;
        if (PageFormat.Type(page.Span) != expected)
            throw new InvalidDataException($"Page {pageNumber} has type {PageFormat.Type(page.Span)}, expected {expected}.");
        return page;
    }

    private byte[] ReadOverflow(long firstPage, int length)
    {
        var result = new byte[length];
        var chunk = _tree.Pages.PageSize - PageFormat.OverflowHeaderSize;
        var pageNumber = firstPage;
        for (var written = 0; written < length; written += chunk)
        {
            if (pageNumber == PageFormat.NoPage)
                throw new InvalidDataException("Overflow chain ends before the value does.");

            var page = _tree.Pages.ReadPage(pageNumber).Span;
            if (PageFormat.Type(page) != PageFormat.Overflow)
                throw new InvalidDataException($"Page {pageNumber} is not an overflow page.");

            page.Slice(PageFormat.OverflowHeaderSize, Math.Min(chunk, length - written)).CopyTo(result.AsSpan(written));
            pageNumber = BinaryPrimitives.ReadInt64LittleEndian(page[PageFormat.HeaderSize..]);
        }

        return result;
    }

    private bool Position()
    {
        _overflowValue = null;
        _positioned = true;
        return true;
    }

    private bool Unposition()
    {
        _overflowValue = null;
        _positioned = false;
        return false;
    }

    private void EnsurePositioned()
    {
        if (!_positioned)
            throw new InvalidOperationException("The cursor is not positioned.");
    }
}
