namespace PhoenixLmdb.Tree;

/// <summary>
/// Durable page storage for the engine. Reads and writes are thread-safe with respect to each other.
/// Writing a page at or beyond <see cref="PageCount"/> extends the file. Written pages are only
/// guaranteed to survive a crash after <see cref="Flush"/> returns, and until then each page may
/// be lost or torn independently.
/// </summary>
internal interface IPageFile : IPageReader, IDisposable
{
    /// <summary>Number of pages in the file.</summary>
    long PageCount { get; }

    /// <summary>Writes one page of exactly <see cref="IPageReader.PageSize"/> bytes, extending the file if needed. Not durable until <see cref="Flush"/>.</summary>
    void WritePage(long pageNumber, ReadOnlySpan<byte> page);

    /// <summary>Writes consecutive pages starting at <paramref name="firstPage"/>; same guarantees as separate <see cref="WritePage"/> calls.</summary>
    void WritePages(long firstPage, ReadOnlySpan<byte> pages)
    {
        var size = ((IPageReader)this).PageSize;
        for (var i = 0; i * size < pages.Length; i++)
            WritePage(firstPage + i, pages.Slice(i * size, size));
    }

    /// <summary>
    /// True when <see cref="WritePageBuffers"/> keeps the buffers it is given, so the caller must not
    /// change or reuse them afterwards.
    /// </summary>
    bool AdoptsWrittenBuffers => false;

    /// <summary>Writes consecutive sealed pages starting at <paramref name="firstPage"/>; may keep the buffers if <see cref="AdoptsWrittenBuffers"/>.</summary>
    void WritePageBuffers(long firstPage, IReadOnlyList<byte[]> pages)
    {
        for (var i = 0; i < pages.Count; i++)
            WritePage(firstPage + i, pages[i]);
    }

    /// <summary>
    /// Removes a page from the store's cache and hands its buffer to the caller for reuse, or returns null when it is
    /// not cached. Callers guarantee that no snapshot can read <paramref name="pageNumber"/>, so nobody holds the buffer.
    /// </summary>
    byte[]? TakeCachedBuffer(long pageNumber) => null;

    /// <summary>Makes every earlier write durable; returns only once the data has reached stable storage.</summary>
    void Flush();

    /// <summary>Releases storage beyond <paramref name="pageCount"/> pages. Callers guarantee that no live snapshot reads those pages.</summary>
    void Truncate(long pageCount)
    {
    }
}

/// <summary>A page file that another process may be changing, so it must be re-examined before each snapshot.</summary>
internal interface IRefreshablePageFile : IPageFile
{
    /// <summary>Re-reads the file length.</summary>
    void Refresh();

    /// <summary>Forgets every cached page.</summary>
    void ClearCache();

    /// <summary>Reads and verifies a page straight from disk, bypassing the cache.</summary>
    ReadOnlyMemory<byte> ReadPageUncached(long pageNumber);
}
