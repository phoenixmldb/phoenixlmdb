using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhoenixLmdb.Tree;

/// <summary>
/// File-backed page store using positional I/O and a CLOCK page cache whose hits are lock-free.
/// Every page is checksum-verified when it is read from disk. Pages are not memory-mapped, so an
/// I/O error surfaces as an exception instead of crashing the process.
/// </summary>
public sealed partial class FilePageStore : IPageWriter, IPageFile, IRefreshablePageFile
{
    private readonly SafeFileHandle _handle;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<long, CachedPage> _cache = new();
    private readonly CachedPage?[] _slots;
    private readonly int _slotMask;
    private readonly Queue<long> _clock = new();
    private readonly List<ReadOnlyMemory<byte>> _gather = [];
    private readonly SafeFileHandle? _metaHandle;
    private readonly bool _writeThroughData;
    private readonly bool _overlapped;
    private bool _skipNextFlush;
    private long _pageCount;

    /// <summary>Opens or creates the page file.</summary>
    /// <param name="path">File to open; created when missing unless <paramref name="readOnly"/>.</param>
    /// <param name="pageSize">Page size in bytes; must be valid for the page format and match the file.</param>
    /// <param name="cachePages">Maximum number of pages kept in the cache; at least 1.</param>
    /// <param name="readOnly">Opens the file for reading only. Otherwise a partial trailing page left by a crash is truncated.</param>
    public FilePageStore(string path, int pageSize = 4096, int cachePages = 16384, bool readOnly = false)
    {
        PageFormat.ValidatePageSize(pageSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(cachePages, 1);
        PageSize = pageSize;
        _capacity = cachePages;
        var slots = 16;
        while (slots < cachePages * 2)
            slots <<= 1;
        _slots = new CachedPage?[slots];
        _slotMask = slots - 1;
        var mode = readOnly ? DurabilityExperiment.Mode.Flush : DurabilityExperiment.Current;
        _writeThroughData = mode is DurabilityExperiment.Mode.WriteThrough or DurabilityExperiment.Mode.WriteThroughFlush
            or DurabilityExperiment.Mode.Overlapped;
        _overlapped = mode == DurabilityExperiment.Mode.Overlapped;
        _handle = readOnly
            ? File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            : File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite,
                _overlapped ? FileOptions.WriteThrough | FileOptions.Asynchronous
                : _writeThroughData ? FileOptions.WriteThrough : FileOptions.None);
        if (mode == DurabilityExperiment.Mode.WriteThroughMeta)
            _metaHandle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, FileOptions.WriteThrough);
        var length = RandomAccess.GetLength(_handle);
        _pageCount = length / pageSize;
        if (length % pageSize != 0 && !readOnly)
        {
            // A partial trailing page can only come from a write that was interrupted by a crash.
            RandomAccess.SetLength(_handle, _pageCount * pageSize);
        }
    }

    /// <inheritdoc/>
    public int PageSize { get; }

    /// <inheritdoc/>
    public long PageCount
    {
        get
        {
            lock (_gate)
                return _pageCount;
        }
    }

    /// <summary>Reserves the next page number without writing anything; the page cannot be read back until it is written.</summary>
    public long Allocate()
    {
        lock (_gate)
            return _pageCount++;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="page"/> is not exactly one page long.</exception>
    public void WritePage(long pageNumber, ReadOnlySpan<byte> page)
    {
        if (page.Length != PageSize)
            throw new ArgumentException("Page has the wrong size.", nameof(page));

        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(pageNumber);
            if (_metaHandle is not null && pageNumber < 2)
            {
                // Meta pages are the commit point; the write-through handle makes this write durable on return.
                RandomAccess.Write(_metaHandle, page, pageNumber * PageSize);
                _skipNextFlush = true;
            }
            else
            {
                RandomAccess.Write(_handle, page, pageNumber * PageSize);
                _skipNextFlush = false;
            }

            _pageCount = Math.Max(_pageCount, pageNumber + 1);
            CacheRemove(pageNumber);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="pages"/> is empty or not a whole number of pages.</exception>
    public void WritePages(long firstPage, ReadOnlySpan<byte> pages)
    {
        if (pages.Length == 0 || pages.Length % PageSize != 0)
            throw new ArgumentException("Pages must be a whole number of pages.", nameof(pages));

        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(firstPage);
            RandomAccess.Write(_handle, pages, firstPage * PageSize);
            _skipNextFlush = false;
            var count = pages.Length / PageSize;
            _pageCount = Math.Max(_pageCount, firstPage + count);

            // Write-through: the next transaction usually reads the pages this one just wrote.
            for (var i = 0; i < count; i++)
            {
                var number = firstPage + i;
                CacheSet(number, pages.Slice(i * PageSize, PageSize).ToArray());
                _clock.Enqueue(number);
            }

            Evict();
        }
    }

    /// <inheritdoc/>
    public void Truncate(long pageCount)
    {
        lock (_gate)
        {
            if (pageCount >= _pageCount)
                return;

            RandomAccess.SetLength(_handle, pageCount * PageSize);
            _pageCount = pageCount;
            foreach (var number in _cache.Keys)
            {
                if (number >= pageCount)
                    CacheRemove(number);
            }
        }
    }

    /// <inheritdoc/>
    public bool AdoptsWrittenBuffers => true;

    /// <inheritdoc/>
    public void WritePageBuffers(long firstPage, IReadOnlyList<byte[]> pages)
    {
        if (pages.Count == 0)
            return;

        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(firstPage);
            _gather.Clear();
            foreach (var page in pages)
                _gather.Add(page);

            if (_overlapped)
            {
                var writes = new Task[pages.Count];
                for (var i = 0; i < writes.Length; i++)
                    writes[i] = RandomAccess.WriteAsync(_handle, pages[i], (firstPage + i) * PageSize).AsTask();
                Task.WaitAll(writes);
            }
            else
            {
                RandomAccess.Write(_handle, _gather, firstPage * PageSize);
            }

            _skipNextFlush = false;
            _gather.Clear();
            _pageCount = Math.Max(_pageCount, firstPage + pages.Count);

            for (var i = 0; i < pages.Count; i++)
            {
                CacheSet(firstPage + i, pages[i]);
                _clock.Enqueue(firstPage + i);
            }

            Evict();
        }
    }

    /// <summary>Returns a cached page, or reads it from disk and verifies its checksum. Cache hits take no lock.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The page is outside the file.</exception>
    /// <exception cref="InvalidDataException">The page fails its checksum.</exception>
    public ReadOnlyMemory<byte> ReadPage(long pageNumber)
    {
        var slot = Volatile.Read(ref _slots[(int)pageNumber & _slotMask]);
        if (slot is not null && slot.Number == pageNumber)
        {
            if (!slot.Referenced)
                slot.Referenced = true;
            return slot.Data;
        }

        if (_cache.TryGetValue(pageNumber, out var hit))
        {
            if (!hit.Referenced)
                hit.Referenced = true;
            return hit.Data;
        }

        lock (_gate)
        {
            if (pageNumber < 0 || pageNumber >= _pageCount)
                throw new ArgumentOutOfRangeException(nameof(pageNumber));

            if (_cache.TryGetValue(pageNumber, out hit))
                return hit.Data;

            var data = ReadFromDisk(pageNumber);
            CacheSet(pageNumber, data);
            _clock.Enqueue(pageNumber);
            Evict();
            return data;
        }
    }

    /// <inheritdoc/>
    public void Refresh()
    {
        lock (_gate)
            _pageCount = RandomAccess.GetLength(_handle) / PageSize;
    }

    /// <inheritdoc/>
    public void ClearCache()
    {
        lock (_gate)
        {
            _cache.Clear();
            Array.Clear(_slots);
            _clock.Clear();
        }
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> ReadPageUncached(long pageNumber)
    {
        lock (_gate)
        {
            if (pageNumber < 0 || pageNumber >= _pageCount)
                throw new ArgumentOutOfRangeException(nameof(pageNumber));

            return ReadFromDisk(pageNumber);
        }
    }

    /// <summary>
    /// Makes written data durable. On Linux this is fdatasync, which skips timestamp-only metadata
    /// but still persists the file size, so a flush never costs more than it must.
    /// </summary>
    public void Flush()
    {
        if (DurabilityExperiment.Current == DurabilityExperiment.Mode.NoSync)
            return;
        if (_writeThroughData && DurabilityExperiment.Current is DurabilityExperiment.Mode.WriteThrough or DurabilityExperiment.Mode.Overlapped)
            return;
        if (_skipNextFlush)
        {
            _skipNextFlush = false;
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            var added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                while (FDataSync((int)_handle.DangerousGetHandle()) != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno != 4)
                        throw new IOException($"fdatasync failed with errno {errno}.");
                }
            }
            finally
            {
                if (added)
                    _handle.DangerousRelease();
            }

            return;
        }

        // Elsewhere the runtime's flush is used. On macOS since .NET 10 that is fcntl(F_FULLFSYNC), which, unlike
        // plain fsync, makes the drive flush its own cache; Windows uses FlushFileBuffers.
        RandomAccess.FlushToDisk(_handle);
    }

    [LibraryImport("libc", EntryPoint = "fdatasync", SetLastError = true)]
    private static partial int FDataSync(int fd);

    /// <summary>Closes the file handle without flushing.</summary>
    public void Dispose()
    {
        _metaHandle?.Dispose();
        _handle.Dispose();
    }

    private byte[] ReadFromDisk(long pageNumber)
    {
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

        return data;
    }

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
                CacheRemove(page);
            }
        }
    }

    // Writers hold _gate. The direct-mapped slot array lets hits skip the dictionary; a slot is always
    // cleared when its page leaves _cache, so a slot hit is never stale.
    private void CacheSet(long number, byte[] data)
    {
        var entry = new CachedPage(number, data);
        _cache[number] = entry;
        Volatile.Write(ref _slots[(int)number & _slotMask], entry);
    }

    private void CacheRemove(long number)
    {
        _cache.TryRemove(number, out _);
        ref var slot = ref _slots[(int)number & _slotMask];
        if (slot is not null && slot.Number == number)
            Volatile.Write(ref slot, null);
    }

    private sealed class CachedPage(long number, byte[] data)
    {
        public long Number { get; } = number;

        public byte[] Data { get; } = data;

        public volatile bool Referenced;
    }
}
