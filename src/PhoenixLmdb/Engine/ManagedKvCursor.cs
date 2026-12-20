using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Engine;

internal sealed class ManagedKvCursor(ManagedKvTransaction transaction, ManagedDatabase db) : IKvCursor
{
    private BTreeCursor _inner = transaction.OpenTreeCursor(db);

    // The entry removed by Delete. While it is set the cursor is unpositioned, but MoveNext and MovePrevious continue
    // from where it stood, as LMDB's do; any other move forgets it.
    private byte[]? _deletedKey;
    private byte[]? _deletedValue;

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
        ForgetDeleted();
        return _inner.SetKey(key);
    }

    public bool SetRange(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        ForgetDeleted();
        return _inner.SetRange(key);
    }

    public bool MoveFirst()
    {
        transaction.EnsureActive();
        ForgetDeleted();
        return _inner.MoveFirst();
    }

    public bool MoveLast()
    {
        transaction.EnsureActive();
        ForgetDeleted();
        return _inner.MoveLast();
    }

    public bool MoveNext()
    {
        transaction.EnsureActive();
        if (_deletedKey is not null)
            return MoveToEntryAfterDeleted();
        return _inner.MoveNext();
    }

    public bool MovePrevious()
    {
        transaction.EnsureActive();
        if (_deletedKey is not null)
            return MoveToEntryBeforeDeleted();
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
        _deletedKey = key;
        _deletedValue = value;
        return removed;
    }

    private void ForgetDeleted()
    {
        _deletedKey = null;
        _deletedValue = null;
    }

    // Positions on the first entry at or after the deleted one, which is its successor now that it is gone.
    // Returns false, leaving the cursor unpositioned, when there is none.
    private bool SeekDeleted()
    {
        var key = _deletedKey!;
        var value = _deletedValue!;
        ForgetDeleted();

        if (!_inner.SetRange(key))
            return false;

        // In a duplicate database SetRange stops on the first value of the key; skip the values that sorted before.
        while (_inner.Key.SequenceEqual(key) && _inner.Value.SequenceCompareTo(value) < 0)
        {
            if (!_inner.MoveNext())
                return false;
        }

        return true;
    }

    private bool MoveToEntryAfterDeleted() => SeekDeleted();

    private bool MoveToEntryBeforeDeleted() => SeekDeleted() ? _inner.MovePrevious() : _inner.MoveLast();

    public void Dispose()
    {
    }
}
