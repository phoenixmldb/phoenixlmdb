namespace PhoenixKv.Tree;

/// <summary>
/// The page view of one write transaction: reads fall through to the committed file, writes stay in
/// memory until commit, and allocation prefers pages from the free list before growing the file.
/// A page written by this transaction was never visible to any snapshot, so it can be rewritten or
/// recycled at once; a committed page can only be queued for freeing.
/// </summary>
internal sealed class WritePages(IPageReader committed, long nextPage, IEnumerable<long> reusable) : IPageReader
{
    private readonly Dictionary<long, byte[]> _dirty = [];
    private readonly SortedSet<long> _pool = new(reusable);

    public int PageSize => committed.PageSize;

    /// <summary>First page number never used by any committed state.</summary>
    public long NextPage { get; private set; } = nextPage;

    public IReadOnlyDictionary<long, byte[]> Dirty => _dirty;

    /// <summary>Committed pages that this transaction made unreachable.</summary>
    public List<long> Freed { get; } = [];

    public IReadOnlyCollection<long> UnusedPool => _pool;

    public ReadOnlyMemory<byte> ReadPage(long pageNumber) =>
        _dirty.TryGetValue(pageNumber, out var page) ? page : committed.ReadPage(pageNumber);

    public byte[]? TryGetDirty(long pageNumber) => _dirty.GetValueOrDefault(pageNumber);

    public bool IsDirty(long pageNumber) => _dirty.ContainsKey(pageNumber);

    public long Allocate()
    {
        if (_pool.Count == 0)
            return NextPage++;

        var page = _pool.Min;
        _pool.Remove(page);
        return page;
    }

    /// <summary>Allocates at the end of the file, never from the free list.</summary>
    public long AllocateAppend() => NextPage++;

    /// <summary>Stores a sealed page. The array becomes owned by this object and must not be changed afterwards.</summary>
    public void Write(long pageNumber, byte[] sealedPage) => _dirty[pageNumber] = sealedPage;

    public void Free(long pageNumber)
    {
        if (_dirty.Remove(pageNumber))
            _pool.Add(pageNumber);
        else
            Freed.Add(pageNumber);
    }
}
