using System.Collections.Concurrent;
using LightningDB;

namespace PhoenixLmdb.Conformance.Engines;

/// <summary>
/// Adapts LightningDB (native LMDB) to the engine contract. Test-only: it is the reference the
/// managed engine is compared against. Where raw LMDB behavior differs from the contract
/// (unpositioned cursors, non-duplicate NEXT_DUP, key limits) this adapter smooths it over.
/// </summary>
internal sealed class LightningKvEngine : IKvEngine
{
    private readonly LightningEnvironment _env;
    private readonly object _openLock = new();
    private readonly ConcurrentDictionary<string, LightningKvDatabase> _databases = new(StringComparer.Ordinal);

    public LightningKvEngine(string path, bool noSync = true, long mapSize = 256L * 1024 * 1024)
    {
        Directory.CreateDirectory(path);
        _env = new LightningEnvironment(path)
        {
            MaxDatabases = 32,
            MapSize = mapSize,
            MaxReaders = 126
        };

        var flags = EnvironmentOpenFlags.NoThreadLocalStorage;
        if (noSync)
            flags |= EnvironmentOpenFlags.NoSync;
        _env.Open(flags);
    }

    public IKvDatabase OpenDatabase(string name, KvDatabaseOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        lock (_openLock)
        {
            if (_databases.TryGetValue(name, out var existing))
                return existing;

            options ??= new KvDatabaseOptions();
            var flags = DatabaseOpenFlags.Create;
            if (options.AllowDuplicates)
                flags |= DatabaseOpenFlags.DuplicatesSort;

            using var tx = _env.BeginTransaction(TransactionBeginFlags.None);
            var db = tx.OpenDatabase(name, new DatabaseConfiguration { Flags = flags });
            tx.Commit();

            var handle = new LightningKvDatabase(name, options, db);
            _databases[name] = handle;
            return handle;
        }
    }

    public IKvTransaction BeginTransaction(KvTransactionMode mode = KvTransactionMode.Read)
    {
        var flags = mode == KvTransactionMode.Read ? TransactionBeginFlags.ReadOnly : TransactionBeginFlags.None;
        return new LightningKvTransaction(_env.BeginTransaction(flags), mode);
    }

    public void Dispose()
    {
        foreach (var handle in _databases.Values)
            handle.Database.Dispose();
        _env.Dispose();
    }
}

internal sealed class LightningKvDatabase(string name, KvDatabaseOptions options, LightningDatabase database) : IKvDatabase
{
    public string Name { get; } = name;

    public KvDatabaseOptions Options { get; } = options;

    public LightningDatabase Database { get; } = database;
}
