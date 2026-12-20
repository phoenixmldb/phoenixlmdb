using LightningDB;

namespace PhoenixLmdb.Conformance.Engines;

internal sealed class LightningKvCursor(LightningKvTransaction transaction, LightningCursor cursor, bool duplicates) : IKvCursor
{
    private MDBValue _key;
    private MDBValue _value;
    private bool _positioned;
    private bool _deleted;
    private bool _disposed;

    public bool IsPositioned => _positioned;

    public ReadOnlySpan<byte> Key
    {
        get
        {
            EnsurePositioned();
            return _key.AsSpan();
        }
    }

    public ReadOnlySpan<byte> Value
    {
        get
        {
            EnsurePositioned();
            return _value.AsSpan();
        }
    }

    public bool SetKey(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);
        return Land(cursor.Set(key));
    }

    public bool SetRange(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);
        return Land(cursor.SetRange(key));
    }

    public bool MoveFirst()
    {
        transaction.EnsureActive();
        var (rc, key, value) = cursor.First();
        return Land(rc, key, value);
    }

    public bool MoveLast()
    {
        transaction.EnsureActive();
        var (rc, key, value) = cursor.Last();
        return Land(rc, key, value);
    }

    public bool MoveNext()
    {
        transaction.EnsureActive();
        if (!_positioned && !_deleted)
            return MoveFirst();

        var (rc, key, value) = cursor.Next();
        return Land(rc, key, value);
    }

    public bool MovePrevious()
    {
        transaction.EnsureActive();
        if (!_positioned && !_deleted)
            return MoveLast();

        var (rc, key, value) = cursor.Previous();
        return Land(rc, key, value);
    }

    public bool MoveNextDuplicate()
    {
        transaction.EnsureActive();
        if (!_positioned || !duplicates)
            return false;

        var (rc, key, value) = cursor.NextDuplicate();
        if (rc == MDBResultCode.Success)
        {
            _key = key;
            _value = value;
            return true;
        }

        if (rc != MDBResultCode.NotFound)
            rc.ThrowOnError();
        return false;
    }

    public bool Delete()
    {
        transaction.EnsureWritable();
        EnsurePositioned();
        var rc = cursor.Delete();
        _positioned = false;
        _deleted = true;
        if (rc != MDBResultCode.Success)
            rc.ThrowOnError();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _positioned = false;
        cursor.Dispose();
    }

    private bool Land(MDBResultCode rc)
    {
        if (rc != MDBResultCode.Success)
            return Lose(rc);

        var (_, key, value) = cursor.GetCurrent();
        return Land(rc, key, value);
    }

    private bool Land(MDBResultCode rc, MDBValue key, MDBValue value)
    {
        if (rc != MDBResultCode.Success)
            return Lose(rc);

        _key = key;
        _value = value;
        _positioned = true;
        _deleted = false;
        return true;
    }

    private bool Lose(MDBResultCode rc)
    {
        if (rc != MDBResultCode.NotFound)
            rc.ThrowOnError();
        _positioned = false;
        _deleted = false;
        return false;
    }

    private void EnsurePositioned()
    {
        transaction.EnsureActive();
        if (!_positioned)
            throw new InvalidOperationException("The cursor is not positioned.");
    }
}
