using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace PhoenixKv.Tree;

/// <summary>
/// File-backed page store using positional I/O and a CLOCK page cache whose hits are lock-free.
/// Every page is checksum-verified when it is read from disk. Pages are not memory-mapped, so an
/// I/O error surfaces as an exception instead of crashing the process.
/// </summary>
public sealed class FilePageStore : IPageWriter, IPageFile
{
    private readonly SafeFileHandle _handle;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<long, CachedPage> _cache = new();
    private readonly Queue<long> _clock = new();
    private long _pageCount;

    public FilePageStore(string path, int pageSize = 4096, int cachePages = 16384)
    {
        PageFormat.ValidatePageSize(pageSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(cachePages, 1);
        PageSize = pageSize;
        _capacity = cachePages;
        _handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var length = RandomAccess.GetLength(_handle);
        _pageCount = length / pageSize;
        if (length % pageSize != 0)
        {
            // A partial trailing page can only come from a write that was interrupted by a crash.
            RandomAccess.SetLength(_handle, _pageCount * pageSize);
        }
    }

    public int PageSize { get; }

    public long PageCount
    {
        get
        {
            lock (_gate)
                return _pageCount;
        }
    }

    public long Allocate()
    {
        lock (_gate)
            return _pageCount++;
    }

    public void WritePage(long pageNumber, ReadOnlySpan<byte> page)
    {
        if (page.Length != PageSize)
            throw new ArgumentException("Page has the wrong size.", nameof(page));

        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(pageNumber);
            RandomAccess.Write(_handle, page, pageNumber * PageSize);
            _pageCount = Math.Max(_pageCount, pageNumber + 1);
            _cache.TryRemove(pageNumber, out _);
        }
    }

    public ReadOnlyMemory<byte> ReadPage(long pageNumber)
    {
        if (_cache.TryGetValue(pageNumber, out var hit))
        {
            hit.Referenced = true;
            return hit.Data;
        }

        lock (_gate)
        {
            if (pageNumber < 0 || pageNumber >= _pageCount)
                throw new ArgumentOutOfRangeException(nameof(pageNumber));

            if (_cache.TryGetValue(pageNumber, out hit))
                return hit.Data;

            var data = new byte[PageSize];
            var filled = 0;
            while (filled < data.Length)
            {
                var read = RandomAccess.Read(_handle, data.AsSpan(filled), (pageNumber * PageSize) + filled);
                if (read == 0)
                    throw new EndOfStreamException($"Page {pageNumber} is incomplete on disk.");
                filled += read;
            }

            if (!PageFormat.Verify(data))
                throw new InvalidDataException($"Page {pageNumber} fails its checksum.");

            _cache[pageNumber] = new CachedPage(data);
            _clock.Enqueue(pageNumber);
            Evict();
            return data;
        }
    }

    public void Flush() => RandomAccess.FlushToDisk(_handle);

    public void Dispose() => _handle.Dispose();

    // Second-chance eviction. The queue can hold stale numbers for pages invalidated by a write; they are skipped.
    private void Evict()
    {
        if (_clock.Count > 2 * _capacity)
        {
            _clock.Clear();
            foreach (var key in _cache.Keys)
                _clock.Enqueue(key);
        }

        while (_cache.Count > _capacity && _clock.TryDequeue(out var page))
        {
            if (!_cache.TryGetValue(page, out var entry))
                continue;

            if (entry.Referenced)
            {
                entry.Referenced = false;
                _clock.Enqueue(page);
            }
            else
            {
                _cache.TryRemove(page, out _);
            }
        }
    }

    private sealed class CachedPage(byte[] data)
    {
        public byte[] Data { get; } = data;

        public volatile bool Referenced;
    }
}
