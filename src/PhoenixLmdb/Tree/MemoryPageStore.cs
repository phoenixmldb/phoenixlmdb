namespace PhoenixLmdb.Tree;

/// <summary>In-memory page store, used by tests and for building throwaway trees. Thread-safe.</summary>
public sealed class MemoryPageStore(int pageSize = 4096) : IPageWriter, IPageFile
{
    private readonly Lock _gate = new();
    private readonly List<byte[]> _pages = [];

    public int PageSize { get; } = pageSize;

    public int PageCount
    {
        get
        {
            lock (_gate)
                return _pages.Count;
        }
    }

    long IPageFile.PageCount => PageCount;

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

    public ReadOnlyMemory<byte> ReadPage(long pageNumber)
    {
        lock (_gate)
            return _pages[checked((int)pageNumber)];
    }

    public void Flush()
    {
    }

    public void Dispose()
    {
    }
}
