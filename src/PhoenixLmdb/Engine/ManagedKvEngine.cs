using System.Text;
using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Engine;

/// <summary>
/// Managed copy-on-write B+tree engine: one writer at a time, any number of snapshot readers, in this process or in
/// other processes (see <see cref="OpenReadOnly"/>).
/// </summary>
/// <remarks>
/// A commit writes new pages, flushes, then writes a meta page and flushes again, so a crash leaves either
/// the previous or the new state. Pages freed by a transaction are reused only once no reader can still
/// see them. Fsync failures or other I/O errors during a commit fault the engine for writes; reopen to recover.
/// </remarks>
public sealed partial class ManagedKvEngine : IKvEngine
{
    internal sealed record Snapshot(long TxnId, TreeInfo Catalog);

    private readonly IPageFile _file;
    private readonly ProcessCoordinator? _coordinator;
    private readonly bool _readOnly;
    private readonly Lock _refreshGate = new();
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Dictionary<long, int> _readers = [];
    private readonly Dictionary<string, ManagedDatabase> _handles = new(StringComparer.Ordinal);
    private Snapshot _current;
    private List<FreeEntry> _pending = [];
    private List<long> _freeListPages = [];
    private long _nextPage;
    private Exception? _fault;
    private bool _disposed;
    private (long Txn, long Min) _cacheEpoch = (-1, -1);

    /// <summary>Opens or creates an engine over a page file. The engine owns and disposes the file.</summary>
    internal ManagedKvEngine(IPageFile file)
        : this(file, coordinator: null, readOnly: false)
    {
    }

    private ManagedKvEngine(IPageFile file, ProcessCoordinator? coordinator, bool readOnly)
    {
        ArgumentNullException.ThrowIfNull(file);
        PageFormat.ValidatePageSize(file.PageSize);
        _file = file;
        _pagePool = new PagePool(file.PageSize);
        _coordinator = coordinator;
        _readOnly = readOnly;
        try
        {
            _current = readOnly ? LoadReadOnly() : Recover();
        }
        catch
        {
            file.Dispose();
            coordinator?.Dispose();
            throw;
        }
    }

    /// <summary>Opens or creates a database file for writing. Other processes may read it concurrently with <see cref="OpenReadOnly"/>.</summary>
    /// <exception cref="KvDatabaseInUseException">The file is already open in this or another process.</exception>
    public static ManagedKvEngine Open(string path, int pageSize = 4096, int cachePages = 16384)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        PageFormat.ValidatePageSize(pageSize);
        var coordinator = ProcessCoordinator.OpenWriter(path);
        try
        {
            return new ManagedKvEngine(new FilePageStore(path, pageSize, cachePages), coordinator, readOnly: false);
        }
        catch
        {
            coordinator.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens an existing file for reading while another process may be writing it. Each transaction sees the latest
    /// commit at the moment it begins. If the lock file cannot be used (read-only media) the engine runs without
    /// coordination, which is only safe while no process is writing the file.
    /// </summary>
    public static ManagedKvEngine OpenReadOnly(string path, int cachePages = 16384)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        int pageSize;
        using (var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            pageSize = MetaPage.ProbePageSize(probe) ?? throw new InvalidDataException("The file is not a PhoenixLmdb database.");
        }

        var coordinator = ProcessCoordinator.OpenReader(path);
        try
        {
            return new ManagedKvEngine(new FilePageStore(path, pageSize, cachePages, readOnly: true), coordinator, readOnly: true);
        }
        catch
        {
            coordinator.Dispose();
            throw;
        }
    }

    /// <summary>True when the engine was opened with <see cref="OpenReadOnly"/>; write transactions are then rejected.</summary>
    public bool IsReadOnly => _readOnly;

    /// <summary>Creates a non-durable engine that keeps everything in memory and is discarded on dispose.</summary>
    /// <param name="pageSize">Page size in bytes.</param>
    public static ManagedKvEngine OpenInMemory(int pageSize = 4096) => new(new MemoryPageStore(pageSize));

    internal IPageFile File => _file;

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The engine is read-only and the database does not exist.</exception>
    public IKvDatabase OpenDatabase(string name, KvDatabaseOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        KvLimits.ThrowIfInvalidKey(nameBytes);
        options ??= new KvDatabaseOptions();
        if (_readOnly)
        {
            using var read = BeginRead();
            var found = read.FindDatabase(name, nameBytes, options)
                ?? throw new InvalidOperationException($"Database '{name}' does not exist.");
            lock (_gate)
                return _handles.TryAdd(name, found) ? found : _handles[name];
        }

        lock (_gate)
        {
            if (_handles.TryGetValue(name, out var cached))
                return cached;
        }

        using var tx = BeginWrite();
        lock (_gate)
        {
            if (_handles.TryGetValue(name, out var cached))
                return cached;
        }

        var handle = tx.EnsureDatabase(name, nameBytes, options);
        tx.Commit();
        lock (_gate)
            return _handles.TryAdd(name, handle) ? handle : _handles[name];
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">A write transaction was requested on a read-only engine.</exception>
    public IKvTransaction BeginTransaction(KvTransactionMode mode = KvTransactionMode.Read)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (mode == KvTransactionMode.Write && _readOnly)
            throw new InvalidOperationException("The engine was opened read-only.");
        return mode == KvTransactionMode.Write ? BeginWrite() : BeginRead();
    }

    /// <summary>Closes the file and releases the process locks. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _file.Dispose();
        _coordinator?.Dispose();
    }

    private ManagedKvTransaction BeginRead()
    {
        if (_readOnly)
            return BeginReadOnly();

        lock (_gate)
        {
            var snapshot = _current;
            _readers[snapshot.TxnId] = _readers.GetValueOrDefault(snapshot.TxnId) + 1;
            return new ManagedKvTransaction(this, snapshot, pages: null);
        }
    }

    private ManagedKvTransaction BeginWrite()
    {
        _writer.Wait();
        try
        {
            if (_fault is not null)
                throw new InvalidOperationException("The engine failed during a commit and must be reopened.", _fault);

            Snapshot snapshot;
            long floor;
            lock (_gate)
            {
                snapshot = _current;
                floor = _readers.Count == 0 ? snapshot.TxnId : _readers.Keys.Min();
            }

            // Read after the snapshot: a reader in another process publishes its slot before it verifies the snapshot.
            if (_coordinator?.MinExternalReader() is { } external)
                floor = Math.Min(floor, external);

            var reusable = _pending.Where(e => e.TxnId <= floor).SelectMany(e => e.Pages);
            return new ManagedKvTransaction(this, snapshot, new WritePages(_file, _nextPage, reusable, _pagePool, _file.TakeCachedBuffer), floor);
        }
        catch
        {
            _writer.Release();
            throw;
        }
    }

    private ManagedKvTransaction BeginReadOnly()
    {
        var file = (IRefreshablePageFile)_file;
        lock (_refreshGate)
        {
            while (true)
            {
                var meta = ReadLatestMeta(file);
                bool pinned;
                lock (_gate)
                    pinned = _readers.Count > 0;

                if (!pinned)
                {
                    // Publish first, then confirm the snapshot is still the latest, so the writer cannot recycle its pages.
                    _coordinator?.PublishReader(meta.TxnId);
                    if (ReadLatestMeta(file).TxnId != meta.TxnId)
                        continue;
                }

                lock (_gate)
                {
                    _readers[meta.TxnId] = _readers.GetValueOrDefault(meta.TxnId) + 1;
                    var epoch = (meta.TxnId, _readers.Keys.Min());
                    if (epoch != _cacheEpoch)
                    {
                        // Pages freed by older snapshots may have been rewritten since they were cached.
                        file.ClearCache();
                        _cacheEpoch = epoch;
                    }

                    _nextPage = meta.NextPage;
                    _current = new Snapshot(meta.TxnId, meta.Catalog);
                    return new ManagedKvTransaction(this, _current, pages: null);
                }
            }
        }
    }

    private static MetaPage ReadLatestMeta(IRefreshablePageFile file)
    {
        file.Refresh();
        MetaPage? best = null;
        for (var slot = 0; slot < 2 && slot < file.PageCount; slot++)
        {
            try
            {
                if (MetaPage.TryDecode(file.ReadPageUncached(slot).Span, file.PageSize, out var meta)
                    && (best is null || meta.TxnId > best.Value.TxnId))
                {
                    best = meta;
                }
            }
            catch (InvalidDataException)
            {
                // A meta page being rewritten by the writer; the other slot holds the previous commit.
            }
        }

        return best ?? throw new InvalidDataException("The file has no valid meta page.");
    }

    private Snapshot LoadReadOnly()
    {
        var meta = ReadLatestMeta((IRefreshablePageFile)_file);
        _nextPage = meta.NextPage;
        return new Snapshot(meta.TxnId, meta.Catalog);
    }

    /// <summary>Oldest snapshot pinned by a live reader in another process (test hook).</summary>
    internal long? ExternalReaderFloor() => _coordinator?.MinExternalReader();

    internal void EndRead(long txnId)
    {
        if (_readOnly)
        {
            lock (_refreshGate)
            {
                long? min;
                lock (_gate)
                {
                    DropReader(txnId);
                    min = _readers.Count == 0 ? null : _readers.Keys.Min();
                }

                _coordinator?.PublishReader(min);
            }

            return;
        }

        lock (_gate)
            DropReader(txnId);
    }

    private void DropReader(long txnId)
    {
        if (_readers[txnId] == 1)
            _readers.Remove(txnId);
        else
            _readers[txnId]--;
    }

    internal void EndWrite() => _writer.Release();

    /// <summary>Persists a write transaction. Called with the writer lock held.</summary>
    internal void Commit(WritePages pages, TreeInfo catalog, long reusableThrough)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var txnId = _current.TxnId + 1;
        try
        {
            var freed = new List<long>(pages.Freed);
            freed.AddRange(_freeListPages);

            // Reusable pages at the end of the file are given back rather than carried on the free list.
            var unused = pages.TrimTail(2);
            var pending = _pending.Where(e => e.TxnId > reusableThrough).ToList();

            // The new free list is written into reusable pages when it can be, so the end of the file stays
            // free to shrink; only what does not fit there is appended. Each page used takes an entry out of
            // the list it describes, so find how many pages the chain needs by iterating upwards.
            var chunk = OverflowChain.ChunkSize(pages.PageSize);
            var chainLength = 0;
            List<FreeEntry> next;
            while (true)
            {
                next = [];
                var remaining = unused.Count - Math.Min(chainLength, unused.Count);
                if (remaining > 0)
                    next.Add(new FreeEntry(0, unused.GetRange(Math.Min(chainLength, unused.Count), remaining)));
                next.AddRange(pending);
                if (freed.Count > 0)
                    next.Add(new FreeEntry(txnId, freed));

                var needed = next.Count == 0 ? 0 : (FreeEntry.SerializedSize(next) + chunk - 1) / chunk;
                if (needed <= chainLength)
                    break;
                chainLength = needed;
            }

            var newFreeListPages = new List<long>();
            long head = PageFormat.NoPage;
            var length = 0;
            if (chainLength > 0)
            {
                var payload = FreeEntry.Serialize(next);
                if (payload.Length <= (chainLength - 1) * chunk)
                    Array.Resize(ref payload, ((chainLength - 1) * chunk) + 1);
                length = payload.Length;
                var reused = 0;
                head = OverflowChain.Write(
                    pages.PageSize,
                    payload,
                    () =>
                    {
                        var page = reused < unused.Count ? unused[reused++] : pages.AllocateAppend();
                        newFreeListPages.Add(page);
                        return page;
                    },
                    pages.Write,
                    pages.Rent);
            }

            WriteDirty(pages);
            _file.Flush();

            var meta = new MetaPage(txnId, catalog, pages.NextPage, head, length);
            var metaPage = _metaScratch ??= new byte[pages.PageSize];
            meta.Encode(metaPage);
            _file.WritePage(MetaPage.SlotFor(txnId), metaPage);
            _file.Flush();
            _file.Truncate(pages.NextPage);

            _pending = next;
            _freeListPages = newFreeListPages;
            _nextPage = pages.NextPage;
            lock (_gate)
                _current = new Snapshot(txnId, catalog);
        }
        catch (Exception ex)
        {
            _fault = ex;
            throw;
        }
    }

    private const int MaxRunPages = 256;

    private readonly PagePool _pagePool;

    // Commits run under the writer lock, and the file store copies or writes the span synchronously.
    private byte[]? _metaScratch;

    /// <summary>Seals dirty pages and writes them in page order, merging consecutive page numbers into one write.</summary>
    private void WriteDirty(WritePages pages)
    {
        var size = pages.PageSize;
        var numbers = new long[pages.Dirty.Count];
        var n = 0;
        foreach (var number in pages.Dirty.Keys)
            numbers[n++] = number;
        Array.Sort(numbers);

        var adopt = _file.AdoptsWrittenBuffers;
        var staging = adopt ? null : new byte[Math.Min(numbers.Length, MaxRunPages) * size];
        var run = new List<byte[]>(Math.Min(numbers.Length, MaxRunPages));
        for (var start = 0; start < numbers.Length;)
        {
            var count = 1;
            while (start + count < numbers.Length && count < MaxRunPages && numbers[start + count] == numbers[start] + count)
                count++;

            run.Clear();
            for (var i = 0; i < count; i++)
            {
                var data = pages.Dirty[numbers[start + i]];
                PageFormat.Seal(data);
                run.Add(data);
            }

            if (adopt)
            {
                _file.WritePageBuffers(numbers[start], run);
            }
            else
            {
                for (var i = 0; i < count; i++)
                    run[i].CopyTo(staging!, i * size);
                _file.WritePages(numbers[start], staging.AsSpan(0, count * size));
            }

            start += count;
        }

        pages.Adopted = adopt;
    }

    private Snapshot Recover()
    {
        var pageSize = _file.PageSize;
        MetaPage? best = null;
        for (var slot = 0; slot < 2 && slot < _file.PageCount; slot++)
        {
            bool valid;
            MetaPage meta;
            try
            {
                valid = MetaPage.TryDecode(_file.ReadPage(slot).Span, pageSize, out meta);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (valid && (best is null || meta.TxnId > best.Value.TxnId))
                best = meta;
        }

        if (best is not { } chosen)
        {
            // No commit record at all is only legitimate for a file that was never committed to.
            if (_file.PageCount > 2)
                throw new InvalidDataException("The file has no valid meta page.");

            _nextPage = 2;
            var initial = new MetaPage(0, TreeInfo.Empty(duplicates: false), 2, PageFormat.NoPage, 0);
            _file.WritePage(1, new byte[pageSize]);
            _file.WritePage(0, initial.Encode(pageSize));
            _file.Flush();
            return new Snapshot(0, initial.Catalog);
        }

        _nextPage = chosen.NextPage;
        if (chosen.FreeListHead != PageFormat.NoPage)
        {
            var bytes = OverflowChain.Read(_file, chosen.FreeListHead, chosen.FreeListLength);
            _pending = FreeEntry.Deserialize(bytes);
            _freeListPages = OverflowChain.Pages(_file, chosen.FreeListHead);
        }

        return new Snapshot(chosen.TxnId, chosen.Catalog);
    }
}
