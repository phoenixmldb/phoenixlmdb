namespace PhoenixLmdb;

/// <summary>
/// A key-value storage engine. Thread-safe: any number of threads may hold read transactions
/// while one thread at a time holds the write transaction.
/// </summary>
public interface IKvEngine : IDisposable
{
    /// <summary>
    /// Opens a named database, creating it if needed. Returns the same handle for the same name.
    /// May block while a write transaction is active, so do not call it from a thread that
    /// itself holds one.
    /// </summary>
    IKvDatabase OpenDatabase(string name, KvDatabaseOptions? options = null);

    /// <summary>Begins a transaction. A write transaction waits for any other writer to finish.</summary>
    IKvTransaction BeginTransaction(KvTransactionMode mode = KvTransactionMode.Read);
}

/// <summary>A handle to a named database.</summary>
public interface IKvDatabase
{
    /// <summary>The database name passed to <see cref="IKvEngine.OpenDatabase"/>.</summary>
    string Name { get; }

    /// <summary>The options the database was created with.</summary>
    KvDatabaseOptions Options { get; }
}
