using System.Text;
using PhoenixKv.Tree;

namespace PhoenixKv.Engine;

/// <summary>
/// Managed copy-on-write B+tree engine: one writer at a time, any number of snapshot readers, in one process.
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

    /// <summary>Opens or creates an engine over a page file. The engine owns and disposes the file.</summary>
    public ManagedKvEngine(IPageFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        PageFormat.ValidatePageSize(file.PageSize);
        _file = file;
        try
        {
            _current = Recover();
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static ManagedKvEngine Open(string path, int pageSize = 4096, int cachePages = 16384)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new ManagedKvEngine(new FilePageStore(path, pageSize, cachePages));
    }

    public static ManagedKvEngine OpenInMemory(int pageSize = 4096) => new(new MemoryPageStore(pageSize));

    internal IPageFile File => _file;

    public IKvDatabase OpenDatabase(string name, KvDatabaseOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        KvLimits.ThrowIfInvalidKey(nameBytes);
        options ??= new KvDatabaseOptions();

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

    public IKvTransaction BeginTransaction(KvTransactionMode mode = KvTransactionMode.Read)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return mode == KvTransactionMode.Write ? BeginWrite() : BeginRead();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _file.Dispose();
    }

    private ManagedKvTransaction BeginRead()
    {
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

            var reusable = _pending.Where(e => e.TxnId <= floor).SelectMany(e => e.Pages);
            return new ManagedKvTransaction(this, snapshot, new WritePages(_file, _nextPage, reusable), floor);
        }
        catch
        {
            _writer.Release();
            throw;
        }
    }

    internal void EndRead(long txnId)
    {
        lock (_gate)
        {
            if (_readers[txnId] == 1)
                _readers.Remove(txnId);
            else
                _readers[txnId]--;
        }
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

            var next = new List<FreeEntry>();
            if (pages.UnusedPool.Count > 0)
                next.Add(new FreeEntry(0, [.. pages.UnusedPool]));
            next.AddRange(_pending.Where(e => e.TxnId > reusableThrough));
            if (freed.Count > 0)
                next.Add(new FreeEntry(txnId, freed));

            var newFreeListPages = new List<long>();
            long head = PageFormat.NoPage;
            var length = 0;
            if (next.Count > 0)
            {
                var payload = FreeEntry.Serialize(next);
                length = payload.Length;
                head = OverflowChain.Write(
                    pages.PageSize,
                    payload,
                    () =>
                    {
                        var page = pages.AllocateAppend();
                        newFreeListPages.Add(page);
                        return page;
                    },
                    pages.Write);
            }

            foreach (var (number, data) in pages.Dirty.OrderBy(p => p.Key))
            {
                PageFormat.Seal(data);
                _file.WritePage(number, data);
            }
            _file.Flush();

            var meta = new MetaPage(txnId, catalog, pages.NextPage, head, length);
            _file.WritePage(MetaPage.SlotFor(txnId), meta.Encode(pages.PageSize));
            _file.Flush();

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
