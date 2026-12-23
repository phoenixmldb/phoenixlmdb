namespace PhoenixLmdb.Tree;

/// <summary>
/// The page view of one write transaction: reads fall through to the committed file, writes stay in
/// memory until commit, and allocation prefers pages from the free list before growing the file.
/// A page written by this transaction was never visible to any snapshot, so it can be rewritten or
/// recycled at once; a committed page can only be queued for freeing.
/// </summary>
internal sealed class WritePages(
    IPageReader committed, long nextPage, IEnumerable<long> reusable, PagePool? pool = null, Func<long, byte[]?>? takeCached = null) : IPageReader
{
    private readonly Dictionary<long, byte[]> _dirty = [];
    // Reusable pages sorted ascending and consumed by cursor, plus a min-heap for pages this transaction freed.
    private readonly long[] _reusable = SortedCopy(reusable);
    private int _cursor;
    private int _harvest;
    private readonly PriorityQueue<long, long> _returned = new();

    private static long[] SortedCopy(IEnumerable<long> source)
    {
        var array = source.ToArray();
        Array.Sort(array);
        return array;
    }

    public int PageSize => committed.PageSize;

    /// <summary>First page number never used by any committed state.</summary>
    public long NextPage { get; private set; } = nextPage;

    public IReadOnlyDictionary<long, byte[]> Dirty => _dirty;

    /// <summary>Committed pages that this transaction made unreachable.</summary>
    public List<long> Freed { get; } = [];

    public int UnusedCount => _reusable.Length - _cursor + _returned.Count;

    /// <summary>Reusable pages this transaction did not consume, in no particular order.</summary>
    public List<long> UnusedPool()
    {
        var list = new List<long>(UnusedCount);
        for (var i = _cursor; i < _reusable.Length; i++)
            list.Add(_reusable[i]);
        foreach (var (page, _) in _returned.UnorderedItems)
            list.Add(page);
        return list;
    }

    /// <summary>
    /// Takes reusable pages that sit at the very end of the file back out of use by lowering <see cref="NextPage"/>.
    /// Returns the pages that remain unused. Only pages no snapshot can see are ever in the pool, so this is safe.
    /// </summary>
    public List<long> TrimTail(long minNextPage)
    {
        var pool = UnusedPool();
        pool.Sort();
        var end = pool.Count;
        while (end > 0 && NextPage > minNextPage && pool[end - 1] == NextPage - 1)
        {
            NextPage--;
            end--;
        }

        pool.RemoveRange(end, pool.Count - end);
        return pool;
    }

    public ReadOnlyMemory<byte> ReadPage(long pageNumber) =>
        _dirty.TryGetValue(pageNumber, out var page) ? page : committed.ReadPage(pageNumber);

    /// <summary>A page-sized buffer with unspecified contents; the caller must overwrite all of it.</summary>
    public byte[] Rent()
    {
        if (pool is null)
            return GC.AllocateUninitializedArray<byte>(PageSize);

        if (pool.TryRent(out var page))
            return page;

        // A reusable page is visible to no snapshot, so its cached buffer has no readers and can become a new page.
        if (takeCached is not null)
        {
            _harvest = Math.Max(_harvest, _cursor);
            for (var probes = 0; probes < MaxHarvestProbes && _harvest < _reusable.Length; probes++)
            {
                if (takeCached(_reusable[_harvest++]) is { } recycled)
                    return recycled;
            }
        }

        return pool.Rent();
    }

    private const int MaxHarvestProbes = 16;

    private List<byte[]>? _scratch;

    /// <summary>A page-sized work buffer with unspecified contents, recycled by <see cref="Release"/>.</summary>
    public byte[] RentScratch()
    {
        var buffer = pool?.Rent() ?? GC.AllocateUninitializedArray<byte>(PageSize);
        (_scratch ??= []).Add(buffer);
        return buffer;
    }

    /// <summary>Gives back a buffer from <see cref="Rent"/> that was never written to this object.</summary>
    public void Return(byte[] page) => pool?.Return(page);

    /// <summary>Recycles every dirty buffer. Call once the transaction has committed or aborted.</summary>
    public void Release()
    {
        if (_scratch is not null && pool is not null)
        {
            foreach (var buffer in _scratch)
                pool.Return(buffer);
        }

        _scratch = null;
        if (pool is not null && !Adopted)
        {
            foreach (var page in _dirty.Values)
                pool.Return(page);
        }

        _dirty.Clear();
    }

    /// <summary>Set once the page file has taken ownership of the dirty buffers, so they must not be recycled.</summary>
    public bool Adopted { get; set; }

    public byte[]? TryGetDirty(long pageNumber) => _dirty.GetValueOrDefault(pageNumber);

    public bool IsDirty(long pageNumber) => _dirty.ContainsKey(pageNumber);

    public long Allocate()
    {
        var hasReusable = _cursor < _reusable.Length;
        if (_returned.TryPeek(out var returned, out _) && (!hasReusable || returned < _reusable[_cursor]))
        {
            _returned.Dequeue();
            return returned;
        }

        return hasReusable ? _reusable[_cursor++] : NextPage++;
    }

    /// <summary>Allocates at the end of the file, never from the free list.</summary>
    public long AllocateAppend() => NextPage++;

    /// <summary>Stores a sealed page. The array becomes owned by this object and must not be changed afterwards.</summary>
    public void Write(long pageNumber, byte[] sealedPage) => _dirty[pageNumber] = sealedPage;

    public void Free(long pageNumber)
    {
        if (_dirty.Remove(pageNumber))
            _returned.Enqueue(pageNumber, pageNumber);
        else
            Freed.Add(pageNumber);
    }
}
