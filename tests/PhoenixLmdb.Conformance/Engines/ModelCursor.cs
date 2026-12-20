namespace PhoenixLmdb.Conformance.Engines;

internal sealed class ModelCursor(ModelTransaction transaction, ModelTable table) : IKvCursor
{
    private int _position = -1;

    // Where Delete removed an entry, so that MoveNext and MovePrevious continue from there as LMDB's do.
    private int _deletedAt = -1;

    public bool IsPositioned => _position >= 0;

    public ReadOnlySpan<byte> Key
    {
        get
        {
            EnsurePositioned();
            return table.Entries[_position].Key;
        }
    }

    public ReadOnlySpan<byte> Value
    {
        get
        {
            EnsurePositioned();
            return table.Entries[_position].Value;
        }
    }

    public bool SetKey(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);
        var index = table.LowerBoundKey(key);
        return MoveTo(table.KeyEquals(index, key) ? index : -1);
    }

    public bool SetRange(ReadOnlySpan<byte> key)
    {
        transaction.EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);
        var index = table.LowerBoundKey(key);
        return MoveTo(index < table.Entries.Count ? index : -1);
    }

    public bool MoveFirst()
    {
        transaction.EnsureActive();
        return MoveTo(table.Entries.Count > 0 ? 0 : -1);
    }

    public bool MoveLast()
    {
        transaction.EnsureActive();
        return MoveTo(table.Entries.Count - 1);
    }

    public bool MoveNext()
    {
        transaction.EnsureActive();
        if (_deletedAt >= 0)
        {
            var at = _deletedAt;
            return MoveTo(at < table.Entries.Count ? at : -1);
        }

        if (!IsPositioned)
            return MoveFirst();
        return MoveTo(_position + 1 < table.Entries.Count ? _position + 1 : -1);
    }

    public bool MovePrevious()
    {
        transaction.EnsureActive();
        if (_deletedAt >= 0)
            return MoveTo(_deletedAt - 1);

        if (!IsPositioned)
            return MoveLast();
        return MoveTo(_position - 1);
    }

    public bool MoveNextDuplicate()
    {
        transaction.EnsureActive();
        if (!IsPositioned || !table.Duplicates)
            return false;

        var next = _position + 1;
        if (!table.KeyEquals(next, table.Entries[_position].Key))
            return false;

        _position = next;
        return true;
    }

    public bool Delete()
    {
        transaction.EnsureWritable();
        EnsurePositioned();
        table.Entries.RemoveAt(_position);
        _deletedAt = _position;
        _position = -1;
        return true;
    }

    public void Dispose()
    {
    }

    private bool MoveTo(int index)
    {
        _deletedAt = -1;
        _position = index >= 0 ? index : -1;
        return IsPositioned;
    }

    private void EnsurePositioned()
    {
        transaction.EnsureActive();
        if (!IsPositioned)
            throw new InvalidOperationException("The cursor is not positioned.");
    }
}
