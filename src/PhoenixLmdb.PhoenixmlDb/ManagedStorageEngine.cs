using PhoenixLmdb.Engine;
using PhoenixmlDb.Core.Storage;

namespace PhoenixLmdb.PhoenixmlDb;

/// <summary>Thrown when NoOverwrite or NoDuplicateData rejects a put, matching LMDB's KEYEXIST behaviour.</summary>
public sealed class StorageKeyExistsException : InvalidOperationException
{
    public StorageKeyExistsException() : base("The key or key/value pair already exists.") { }

    public StorageKeyExistsException(string message) : base(message) { }

    public StorageKeyExistsException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Settings for <see cref="ManagedStorageEngine"/>.</summary>
public sealed record ManagedStorageOptions
{
    public int PageSize { get; init; } = 4096;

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

    public ManagedStorageEngine(ManagedKvEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public static ManagedStorageEngine Open(string path, ManagedStorageOptions? options = null)
    {
        options ??= new ManagedStorageOptions();
        return new ManagedStorageEngine(options.ReadOnly
            ? ManagedKvEngine.OpenReadOnly(path, options.CachePages)
            : ManagedKvEngine.Open(path, options.PageSize, options.CachePages));
    }

    public static ManagedStorageEngine OpenInMemory() => new(ManagedKvEngine.OpenInMemory());

    public bool IsReadOnly => _engine.IsReadOnly;

    public IDatabase OpenDatabase(string name, DatabaseOptions? options = null)
    {
        options ??= new DatabaseOptions();
        if (options.IntegerKey || options.ReverseKey || options.IntegerDuplicates || options.ReverseDuplicates)
            throw new NotSupportedException("Integer and reverse key/duplicate ordering is not supported; keys sort bytewise.");

        var handle = _engine.OpenDatabase(name, new KvDatabaseOptions { AllowDuplicates = options.AllowDuplicates });
        return new ManagedDatabaseHandle(handle, options);
    }

    public IStorageTransaction BeginTransaction(TransactionMode mode = TransactionMode.Read) =>
        new ManagedStorageTransaction(
            _engine.BeginTransaction(mode == TransactionMode.Write ? KvTransactionMode.Write : KvTransactionMode.Read), mode);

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

    public void Dispose() => _engine.Dispose();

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
