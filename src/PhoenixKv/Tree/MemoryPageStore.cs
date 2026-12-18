namespace PhoenixKv.Tree;

/// <summary>In-memory page store, used by tests and for building throwaway trees.</summary>
public sealed class MemoryPageStore(int pageSize = 4096) : IPageWriter
{
    private readonly List<byte[]> _pages = [];

    public int PageSize { get; } = pageSize;

    public int PageCount => _pages.Count;

    public long Allocate()
    {
        _pages.Add(new byte[PageSize]);
        return _pages.Count - 1;
    }

    public void WritePage(long pageNumber, ReadOnlySpan<byte> page)
    {
        if (page.Length != PageSize)
            throw new ArgumentException("Page has the wrong size.", nameof(page));
        page.CopyTo(_pages[checked((int)pageNumber)]);
    }

    public ReadOnlyMemory<byte> ReadPage(long pageNumber) => _pages[checked((int)pageNumber)];
}
