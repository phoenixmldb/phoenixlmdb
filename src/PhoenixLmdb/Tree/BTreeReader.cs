namespace PhoenixLmdb.Tree;

/// <summary>Read-only view of one B+tree in a page store. Safe to share across threads when the pages are immutable.</summary>
internal sealed class BTreeReader(IPageReader pages, TreeInfo info)
{
    /// <summary>The page source the tree is read from.</summary>
    public IPageReader Pages { get; } = pages;

    /// <summary>Root, height and size of the tree.</summary>
    public TreeInfo Info { get; } = info;

    /// <summary>Creates a new, unpositioned cursor over the tree.</summary>
    public BTreeCursor CreateCursor() => new(this);

    /// <summary>Looks up a key. In a duplicate tree this returns the smallest value.</summary>
    public bool TryGet(ReadOnlySpan<byte> key, out byte[] value)
    {
        KvLimits.ThrowIfInvalidKey(key);
        var cursor = CreateCursor();
        if (cursor.SetKey(key))
        {
            value = cursor.Value.ToArray();
            return true;
        }

        value = [];
        return false;
    }

    /// <summary>
    /// Allocation-free point lookup. Returns 1 and the inline value when found, 0 when the key is definitely absent,
    /// and -1 when the caller must fall back to a cursor (duplicate trees, overflow values, leaf-boundary cases).
    /// </summary>
    internal static int TryGetFast(IPageReader pages, TreeInfo info, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (info.Root < 0)
            return 0;
        if (info.Duplicates)
            return -1;

        var pageNumber = info.Root;
        for (var level = 0; ; level++)
        {
            var page = pages.ReadPage(pageNumber).Span;
            var count = PageFormat.Count(page);
            if (level == info.Height - 1)
            {
                int low = 0, high = count;
                while (low < high)
                {
                    var mid = (low + high) >>> 1;
                    if (PageFormat.LeafKey(page, mid).SequenceCompareTo(key) < 0)
                        low = mid + 1;
                    else
                        high = mid;
                }

                if (low == count)
                    return -1;

                PageFormat.ReadLeafCell(page, low, out var found, out var flags, out _, out var payload);
                if (!found.SequenceEqual(key))
                    return 0;
                if (flags != PageFormat.InlineValue)
                    return -1;

                value = payload;
                return 1;
            }

            int lo = 0, hi = count - 1, child = 0;
            while (lo <= hi)
            {
                var mid = (lo + hi) >>> 1;
                if (PageFormat.BranchKey(page, mid).SequenceCompareTo(key) <= 0)
                {
                    child = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            PageFormat.ReadBranchCell(page, child, out _, out _, out pageNumber);
        }
    }
}
