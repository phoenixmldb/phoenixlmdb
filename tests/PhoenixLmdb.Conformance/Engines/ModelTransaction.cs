namespace PhoenixLmdb.Conformance.Engines;

internal sealed class ModelTransaction : IKvTransaction
{
    private enum State
    {
        Active,
        Finished,
        Disposed
    }

    private readonly ModelKvEngine _engine;
    private readonly Dictionary<string, ModelTable> _tables;
    private readonly HashSet<string>? _owned;
    private State _state = State.Active;

    internal ModelTransaction(ModelKvEngine engine, Dictionary<string, ModelTable> snapshot, KvTransactionMode mode)
    {
        _engine = engine;
        Mode = mode;
        if (mode == KvTransactionMode.Write)
        {
            _tables = new Dictionary<string, ModelTable>(snapshot, StringComparer.Ordinal);
            _owned = new HashSet<string>(StringComparer.Ordinal);
        }
        else
        {
            _tables = snapshot;
        }
    }

    public KvTransactionMode Mode { get; }

    public bool TryGet(IKvDatabase db, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);

        var table = Table(db, forWrite: false);
        var index = table.LowerBoundKey(key);
        if (table.KeyEquals(index, key))
        {
            value = table.Entries[index].Value;
            return true;
        }

        value = default;
        return false;
    }

    public bool Put(IKvDatabase db, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, KvPutOptions options = KvPutOptions.None)
    {
        EnsureWritable();
        KvLimits.ThrowIfInvalidKey(key);

        var table = Table(db, forWrite: true);
        if (table.Duplicates)
        {
            KvLimits.ThrowIfInvalidDuplicateValue(value);
            return table.PutDuplicate(key, value, options);
        }

        if ((options & KvPutOptions.NoDuplicateData) != 0)
            throw new ArgumentException("NoDuplicateData requires a duplicate database.", nameof(options));

        return table.PutUnique(key, value, options);
    }

    public bool Delete(IKvDatabase db, ReadOnlySpan<byte> key)
    {
        EnsureWritable();
        KvLimits.ThrowIfInvalidKey(key);
        return Table(db, forWrite: true).DeleteKey(key);
    }

    public IKvCursor CreateCursor(IKvDatabase db)
    {
        EnsureActive();
        return new ModelCursor(this, Table(db, forWrite: Mode == KvTransactionMode.Write));
    }

    public void Commit()
    {
        EnsureActive();
        if (Mode != KvTransactionMode.Write)
            throw new InvalidOperationException("Cannot commit a read transaction.");

        _engine.Publish(_tables);
        Finish();
    }

    public void Abort()
    {
        if (_state == State.Active)
            Finish();
    }

    public void Dispose()
    {
        if (_state == State.Disposed)
            return;

        Abort();
        _state = State.Disposed;
    }

    internal void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_state == State.Disposed, this);
        if (_state != State.Active)
            throw new InvalidOperationException("The transaction has finished.");
    }

    internal void EnsureWritable()
    {
        EnsureActive();
        if (Mode != KvTransactionMode.Write)
            throw new InvalidOperationException("Cannot write in a read transaction.");
    }

    private ModelTable Table(IKvDatabase db, bool forWrite)
    {
        var name = ((ModelDatabase)db).Name;
        if (!_tables.TryGetValue(name, out var table))
            throw new InvalidOperationException($"Database '{name}' was created after this transaction began.");

        if (forWrite && _owned!.Add(name))
        {
            table = table.Clone();
            _tables[name] = table;
        }

        return table;
    }

    private void Finish()
    {
        _state = State.Finished;
        if (Mode == KvTransactionMode.Write)
            _engine.ReleaseWriter();
    }
}
