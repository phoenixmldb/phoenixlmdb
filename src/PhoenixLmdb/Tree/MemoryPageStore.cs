namespace PhoenixLmdb.Tree;

/// <summary>In-memory page store, used by tests and for building throwaway trees. Thread-safe.</summary>
internal sealed class MemoryPageStore(int pageSize = 4096) : IPageWriter, IPageFile
{
    private readonly Lock _gate = new();
    private readonly List<byte[]> _pages = [];

    /// <inheritdoc/>
    public int PageSize { get; } = pageSize;

    /// <summary>Number of pages currently held.</summary>
    public int PageCount
    {
        get
        {
            lock (_gate)
                return _pages.Count;
        }
    }

    long IPageFile.PageCount => PageCount;

    /// <summary>Appends a zero-filled page and returns its number.</summary>
    public long Allocate()
    {
        lock (_gate)
        {
            _pages.Add(new byte[PageSize]);
            return _pages.Count - 1;
        }
    }

    /// <summary>Replaces the page. Earlier <see cref="ReadPage"/> results stay valid and unchanged.</summary>
    public void WritePage(long pageNumber, ReadOnlySpan<byte> page)
    {
        if (page.Length != PageSize)
            throw new ArgumentException("Page has the wrong size.", nameof(page));
        ArgumentOutOfRangeException.ThrowIfNegative(pageNumber);

        lock (_gate)
        {
            while (_pages.Count <= pageNumber)
                _pages.Add(new byte[PageSize]);
            _pages[checked((int)pageNumber)] = page.ToArray();
        }
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> ReadPage(long pageNumber)
    {
        lock (_gate)
            return _pages[checked((int)pageNumber)];
    }

    /// <summary>Does nothing; the store is not durable.</summary>
    public void Flush()
    {
    }

    /// <summary>Does nothing; the pages are left to the garbage collector.</summary>
    public void Dispose()
    {
    }
}
