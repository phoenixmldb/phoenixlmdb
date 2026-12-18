using LightningDB;

namespace PhoenixLmdb.Conformance.Engines;

internal sealed class LightningKvTransaction : IKvTransaction
{
    private enum State
    {
        Active,
        Finished,
        Disposed
    }

    private readonly LightningTransaction _tx;
    private readonly List<LightningKvCursor> _cursors = [];
    private State _state = State.Active;

    internal LightningKvTransaction(LightningTransaction tx, KvTransactionMode mode)
    {
        _tx = tx;
        Mode = mode;
    }

    public KvTransactionMode Mode { get; }

    public bool TryGet(IKvDatabase db, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);

        var (rc, _, found) = _tx.Get(Native(db), key);
        if (rc == MDBResultCode.Success)
        {
            value = found.AsSpan();
            return true;
        }

        if (rc != MDBResultCode.NotFound)
            rc.ThrowOnError();
        value = default;
        return false;
    }

    public bool Put(IKvDatabase db, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, KvPutOptions options = KvPutOptions.None)
    {
        EnsureWritable();
        KvLimits.ThrowIfInvalidKey(key);
        if (db.Options.AllowDuplicates)
            KvLimits.ThrowIfInvalidDuplicateValue(value);
        else if ((options & KvPutOptions.NoDuplicateData) != 0)
            throw new ArgumentException("NoDuplicateData requires a duplicate database.", nameof(options));

        var native = PutOptions.None;
        if ((options & KvPutOptions.NoOverwrite) != 0)
            native |= PutOptions.NoOverwrite;
        if ((options & KvPutOptions.NoDuplicateData) != 0)
            native |= PutOptions.NoDuplicateData;

        var rc = _tx.Put(Native(db), key, value, native);
        if (rc == MDBResultCode.Success)
            return true;
        if (rc == MDBResultCode.KeyExist)
            return false;
        rc.ThrowOnError();
        return false;
    }

    public bool Delete(IKvDatabase db, ReadOnlySpan<byte> key)
    {
        EnsureWritable();
        KvLimits.ThrowIfInvalidKey(key);

        var rc = _tx.Delete(Native(db), key);
        if (rc == MDBResultCode.Success)
            return true;
        if (rc == MDBResultCode.NotFound)
            return false;
        rc.ThrowOnError();
        return false;
    }

    public IKvCursor CreateCursor(IKvDatabase db)
    {
        EnsureActive();
        var cursor = new LightningKvCursor(this, _tx.CreateCursor(Native(db)), db.Options.AllowDuplicates);
        _cursors.Add(cursor);
        return cursor;
    }

    public void Commit()
    {
        EnsureActive();
        if (Mode != KvTransactionMode.Write)
            throw new InvalidOperationException("Cannot commit a read transaction.");

        CloseCursors();
        _state = State.Finished;
        var rc = _tx.Commit();
        if (rc != MDBResultCode.Success)
            rc.ThrowOnError();
    }

    public void Abort()
    {
        if (_state != State.Active)
            return;

        CloseCursors();
        _state = State.Finished;
        _tx.Abort();
    }

    public void Dispose()
    {
        if (_state == State.Disposed)
            return;

        Abort();
        _state = State.Disposed;
        _tx.Dispose();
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

    private static LightningDatabase Native(IKvDatabase db) => ((LightningKvDatabase)db).Database;

    private void CloseCursors()
    {
        foreach (var cursor in _cursors)
            cursor.Dispose();
        _cursors.Clear();
    }
}
