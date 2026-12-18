using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Engine;

internal sealed class ManagedKvCursor(ManagedKvTransaction transaction, ManagedDatabase db) : IKvCursor
{
    private BTreeCursor _inner = transaction.OpenTreeCursor(db);

    public bool IsPositioned
    {
        get
        {
            transaction.EnsureActive();
            return _inner.IsPositioned;
        }
    }

    public ReadOnlySpan<byte> Key
    {
        get
        {
            transaction.EnsureActive();
            return _inner.Key;
        }
    }

    public ReadOnlySpan<byte> Value
    {
        get
        {
            transaction.EnsureActive();
            return _inner.Value;
        }
    }

    public bool SetKey(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        return _inner.SetKey(key);
    }

    public bool SetRange(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        return _inner.SetRange(key);
    }

    public bool MoveFirst()
    {
        transaction.EnsureActive();
        return _inner.MoveFirst();
    }

    public bool MoveLast()
    {
        transaction.EnsureActive();
        return _inner.MoveLast();
    }

    public bool MoveNext()
    {
        transaction.EnsureActive();
        return _inner.MoveNext();
    }

    public bool MovePrevious()
    {
        transaction.EnsureActive();
        return _inner.MovePrevious();
    }

    public bool MoveNextDuplicate()
    {
        transaction.EnsureActive();
        return _inner.MoveNextDuplicate();
    }

    public bool Delete()
    {
        transaction.EnsureWritable();
        if (!_inner.IsPositioned)
            throw new InvalidOperationException("The cursor is not positioned.");

        var key = _inner.Key.ToArray();
        var value = _inner.Value.ToArray();
        var removed = transaction.DeleteEntry(db, key, value);
        _inner = transaction.OpenTreeCursor(db);
        return removed;
    }

    public void Dispose()
    {
    }
}
