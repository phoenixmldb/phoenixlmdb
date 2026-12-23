using PhoenixLmdb.Engine;
using PhoenixmlDb.Core.Storage;

namespace PhoenixLmdb.PhoenixmlDb;

/// <summary>Thrown when NoOverwrite or NoDuplicateData rejects a put, matching LMDB's KEYEXIST behaviour.</summary>
public sealed class StorageKeyExistsException : InvalidOperationException
{
    /// <summary>Creates the exception with the default message.</summary>
    public StorageKeyExistsException() : base("The key or key/value pair already exists.") { }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What went wrong.</param>
    public StorageKeyExistsException(string message) : base(message) { }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The underlying exception.</param>
    public StorageKeyExistsException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Settings for <see cref="ManagedStorageEngine"/>.</summary>
public sealed record ManagedStorageOptions
{
    /// <summary>Page size in bytes. Use the value the file was created with when reopening it (read-only opens detect it). Default 4096.</summary>
    public int PageSize { get; init; } = 4096;

    /// <summary>Maximum number of pages held in the page cache. Default 16384.</summary>
    public int CachePages { get; init; } = 16384;

    /// <summary>
    /// Opens the file read-only. This takes no writer lock, so it works alongside a writing process.
    /// Write transactions, <c>BackupTo</c> and <c>SnapshotAsync</c> are not available, and databases
    /// must already exist.
    /// </summary>
    public bool ReadOnly { get; init; }
}

/// <summary>
/// <see cref="IStorageEngine"/> over <see cref="ManagedKvEngine"/>. Every commit is durable, so
/// <see cref="FlushAsync"/> has nothing to do. IntegerKey/ReverseKey/Integer/ReverseDuplicates are rejected
/// because the engine only orders keys bytewise.
/// </summary>
public sealed class ManagedStorageEngine : IStorageEngine
{
    private readonly ManagedKvEngine _engine;

    /// <summary>Wraps an existing engine. Disposing this object disposes <paramref name="engine"/>.</summary>
    /// <param name="engine">Engine to adapt.</param>
    public ManagedStorageEngine(ManagedKvEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    /// <summary>Opens or creates a database file according to <paramref name="options"/>.</summary>
    /// <param name="path">Database file path.</param>
    /// <param name="options">Page size, cache size and read-only mode; defaults when null.</param>
    /// <exception cref="KvDatabaseInUseException">A writer was requested and the file is already open for writing.</exception>
    public static ManagedStorageEngine Open(string path, ManagedStorageOptions? options = null)
    {
        options ??= new ManagedStorageOptions();
        return new ManagedStorageEngine(options.ReadOnly
            ? ManagedKvEngine.OpenReadOnly(path, options.CachePages)
            : ManagedKvEngine.Open(path, options.PageSize, options.CachePages));
    }

    /// <summary>Creates a non-durable in-memory engine that is discarded on dispose.</summary>
    public static ManagedStorageEngine OpenInMemory() => new(ManagedKvEngine.OpenInMemory());

    /// <summary>True when opened with <see cref="ManagedStorageOptions.ReadOnly"/>.</summary>
    public bool IsReadOnly => _engine.IsReadOnly;

    /// <summary>Opens or creates a named database.</summary>
    /// <param name="name">Database name.</param>
    /// <param name="options">Only <c>AllowDuplicates</c> is supported; defaults when null.</param>
    /// <exception cref="NotSupportedException">An integer or reverse key/duplicate ordering was requested.</exception>
    public IDatabase OpenDatabase(string name, DatabaseOptions? options = null)
    {
        options ??= new DatabaseOptions();
        if (options.IntegerKey || options.ReverseKey || options.IntegerDuplicates || options.ReverseDuplicates)
            throw new NotSupportedException("Integer and reverse key/duplicate ordering is not supported; keys sort bytewise.");

        var handle = _engine.OpenDatabase(name, new KvDatabaseOptions { AllowDuplicates = options.AllowDuplicates });
        return new ManagedDatabaseHandle(handle, options);
    }

    /// <summary>Begins a read or write transaction; a write transaction waits for any other writer.</summary>
    /// <param name="mode">Transaction mode.</param>
    public IStorageTransaction BeginTransaction(TransactionMode mode = TransactionMode.Read) =>
        new ManagedStorageTransaction(
            _engine.BeginTransaction(mode == TransactionMode.Write ? KvTransactionMode.Write : KvTransactionMode.Read), mode);

    /// <summary>Returns file size, used size, entry count and page statistics for the engine.</summary>
    public StorageStatistics GetStatistics()
    {
        var s = _engine.GetStatistics();
        return new StorageStatistics
        {
            DatabaseSizeBytes = s.FileBytes,
            UsedSizeBytes = s.UsedBytes,
            EntryCount = s.Entries,
            TreeDepth = s.TreeDepth,
            BranchPages = s.BranchPages,
            LeafPages = s.LeafPages,
            OverflowPages = s.OverflowPages,
        };
    }

    /// <summary>Returns a completed task; every commit is already durable.</summary>
    /// <param name="cancellationToken">Ignored.</param>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <remarks>Compaction is not implemented; <paramref name="compact"/> is ignored.</remarks>
    public void BackupTo(string destinationPath, bool compact)
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        var temp = destinationPath + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                _engine.CopyTo(stream);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <remarks>Compaction is not implemented; <see cref="SnapshotOptions.Compact"/> is ignored.</remarks>
    public Task<long> SnapshotAsync(Stream output, SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => _engine.CopyTo(output), cancellationToken);
    }

    /// <summary>Writes a snapshot produced by <see cref="SnapshotAsync"/> to <paramref name="destinationPath"/>.</summary>
    public static async Task RestoreFromSnapshotAsync(Stream snapshot, string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        var temp = destinationPath + ".restore";
        try
        {
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                await snapshot.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>
    /// Replaces the contents of this open engine with a snapshot produced by <see cref="SnapshotAsync"/>, without closing it.
    /// Atomic: on failure the engine keeps its previous contents. Open database handles stay valid, readers that began
    /// earlier keep their view, and writers wait.
    /// </summary>
    /// <param name="snapshot">The snapshot to restore.</param>
    /// <param name="cancellationToken">Cancels the restore; the engine is left unchanged.</param>
    /// <exception cref="InvalidDataException">The stream is not a PhoenixLmdb snapshot.</exception>
    /// <exception cref="NotSupportedException">The engine is read-only.</exception>
    public Task RestoreContentsFromSnapshotAsync(Stream snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => _engine.RestoreContents(snapshot, cancellationToken), cancellationToken);
    }

    /// <summary>Disposes the underlying engine.</summary>
    public void Dispose() => _engine.Dispose();

    /// <summary>Disposes the underlying engine synchronously.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class ManagedDatabaseHandle(IKvDatabase inner, DatabaseOptions options) : IDatabase
{
    internal IKvDatabase Inner { get; } = inner;

    public string Name => Inner.Name;

    public DatabaseOptions Options { get; } = options;
}

internal sealed class ManagedStorageTransaction(IKvTransaction inner, TransactionMode mode) : IStorageTransaction
{
    public TransactionMode Mode { get; } = mode;

    private static IKvDatabase Unwrap(IDatabase db) =>
        db is ManagedDatabaseHandle h ? h.Inner : throw new ArgumentException("The database belongs to another engine.", nameof(db));

    public bool TryGet(IDatabase db, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value) =>
        inner.TryGet(Unwrap(db), key, out value);

    public void Put(IDatabase db, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, PutOptions options = PutOptions.None)
    {
        var kv = KvPutOptions.None;
        if (options.HasFlag(PutOptions.NoOverwrite))
            kv |= KvPutOptions.NoOverwrite;
        if (options.HasFlag(PutOptions.NoDuplicateData))
            kv |= KvPutOptions.NoDuplicateData;

        // Append hints are an LMDB optimisation; a plain put is equivalent here.
        if (!inner.Put(Unwrap(db), key, value, kv))
            throw new StorageKeyExistsException();
    }

    public bool Delete(IDatabase db, ReadOnlySpan<byte> key) => inner.Delete(Unwrap(db), key);

    public IStorageCursor CreateCursor(IDatabase db) => new ManagedStorageCursor(inner.CreateCursor(Unwrap(db)));

    public void Commit() => inner.Commit();

    public void Abort() => inner.Abort();

    public void Dispose() => inner.Dispose();
}

internal sealed class ManagedStorageCursor(IKvCursor inner) : IStorageCursor
{
    public KeyValuePair<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> Current =>
        inner.IsPositioned
            ? new(inner.Key.ToArray(), inner.Value.ToArray())
            : throw new InvalidOperationException("Cursor not positioned. Call a Move or Set method first.");

    public bool SetKey(ReadOnlySpan<byte> key) => inner.SetKey(key);

    public bool SetRange(ReadOnlySpan<byte> key) => inner.SetRange(key);

    public bool MoveFirst() => inner.MoveFirst();

    public bool MoveLast() => inner.MoveLast();

    public bool MoveNext() => inner.MoveNext();

    public bool MovePrevious() => inner.MovePrevious();

    public bool MoveNextDuplicate() => inner.MoveNextDuplicate();

    public bool Delete() => inner.Delete();

    public void Dispose() => inner.Dispose();
}
