namespace PhoenixLmdb.Conformance.Engines;

/// <summary>
/// Deliberately naive in-memory implementation of the engine contract. It exists to define the
/// expected behavior in executable form and to validate the test harness; it is not meant to be fast.
/// </summary>
internal sealed class ModelKvEngine : IKvEngine
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Dictionary<string, ModelDatabase> _handles = new(StringComparer.Ordinal);
    private Dictionary<string, ModelTable> _committed = new(StringComparer.Ordinal);
    private bool _disposed;

    public IKvDatabase OpenDatabase(string name, KvDatabaseOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(name);

        _writer.Wait();
        try
        {
            lock (_gate)
            {
                if (_handles.TryGetValue(name, out var existing))
                    return existing;

                var handle = new ModelDatabase(name, options ?? new KvDatabaseOptions());
                _handles[name] = handle;
                _committed = new Dictionary<string, ModelTable>(_committed, StringComparer.Ordinal)
                {
                    [name] = new ModelTable(handle.Options.AllowDuplicates)
                };
                return handle;
            }
        }
        finally
        {
            _writer.Release();
        }
    }

    public IKvTransaction BeginTransaction(KvTransactionMode mode = KvTransactionMode.Read)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (mode == KvTransactionMode.Write)
            _writer.Wait();

        lock (_gate)
            return new ModelTransaction(this, _committed, mode);
    }

    public void Dispose() => _disposed = true;

    internal void Publish(Dictionary<string, ModelTable> tables)
    {
        lock (_gate)
            _committed = tables;
    }

    internal void ReleaseWriter() => _writer.Release();
}

internal sealed class ModelDatabase(string name, KvDatabaseOptions options) : IKvDatabase
{
    public string Name { get; } = name;

    public KvDatabaseOptions Options { get; } = options;
}
