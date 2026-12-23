namespace PhoenixLmdb.Tree;

/// <summary>Recycles page-sized buffers between write transactions, keeping at most a bounded number.</summary>
internal sealed class PagePool(int pageSize, int capacity = 8192)
{
    private readonly Stack<byte[]> _free = new();
    private readonly Lock _gate = new();

    public bool TryRent([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? page)
    {
        lock (_gate)
            return _free.TryPop(out page);
    }

    public byte[] Rent()
    {
        lock (_gate)
        {
            if (_free.TryPop(out var page))
                return page;
        }

        return GC.AllocateUninitializedArray<byte>(pageSize);
    }

    public void Return(byte[] page)
    {
        lock (_gate)
        {
            if (_free.Count < capacity)
                _free.Push(page);
        }
    }
}
