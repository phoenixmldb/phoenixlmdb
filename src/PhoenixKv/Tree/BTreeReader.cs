namespace PhoenixKv.Tree;

/// <summary>Read-only view of one B+tree in a page store. Safe to share across threads when the pages are immutable.</summary>
public sealed class BTreeReader(IPageReader pages, TreeInfo info)
{
    public IPageReader Pages { get; } = pages;

    public TreeInfo Info { get; } = info;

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
}
