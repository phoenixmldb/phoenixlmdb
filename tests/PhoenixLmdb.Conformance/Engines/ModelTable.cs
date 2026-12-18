namespace PhoenixLmdb.Conformance.Engines;

internal readonly record struct ModelEntry(byte[] Key, byte[] Value);

/// <summary>
/// Sorted entry list for one database. Instances are never mutated once published; a write
/// transaction clones a table before changing it.
/// </summary>
internal sealed class ModelTable
{
    private ModelTable(bool duplicates, List<ModelEntry> entries)
    {
        Duplicates = duplicates;
        Entries = entries;
    }

    public ModelTable(bool duplicates)
        : this(duplicates, [])
    {
    }

    public bool Duplicates { get; }

    public List<ModelEntry> Entries { get; }

    public ModelTable Clone() => new(Duplicates, [.. Entries]);

    /// <summary>Index of the first entry whose key is greater than or equal to <paramref name="key"/>.</summary>
    public int LowerBoundKey(ReadOnlySpan<byte> key)
    {
        var lo = 0;
        var hi = Entries.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Entries[mid].Key.AsSpan().SequenceCompareTo(key) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    /// <summary>Index of the first entry ordered at or after the (key, value) pair.</summary>
    public int LowerBound(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var lo = 0;
        var hi = Entries.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            var entry = Entries[mid];
            var cmp = entry.Key.AsSpan().SequenceCompareTo(key);
            if (cmp == 0)
                cmp = entry.Value.AsSpan().SequenceCompareTo(value);
            if (cmp < 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    public bool KeyEquals(int index, ReadOnlySpan<byte> key) =>
        (uint)index < (uint)Entries.Count && Entries[index].Key.AsSpan().SequenceEqual(key);

    public bool PutUnique(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, KvPutOptions options)
    {
        var index = LowerBoundKey(key);
        if (KeyEquals(index, key))
        {
            if ((options & KvPutOptions.NoOverwrite) != 0)
                return false;
            Entries[index] = new ModelEntry(Entries[index].Key, value.ToArray());
            return true;
        }

        Entries.Insert(index, new ModelEntry(key.ToArray(), value.ToArray()));
        return true;
    }

    public bool PutDuplicate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, KvPutOptions options)
    {
        if ((options & KvPutOptions.NoOverwrite) != 0 && KeyEquals(LowerBoundKey(key), key))
            return false;

        var index = LowerBound(key, value);
        if (KeyEquals(index, key) && Entries[index].Value.AsSpan().SequenceEqual(value))
            return (options & KvPutOptions.NoDuplicateData) == 0;

        Entries.Insert(index, new ModelEntry(key.ToArray(), value.ToArray()));
        return true;
    }

    public bool DeleteKey(ReadOnlySpan<byte> key)
    {
        var first = LowerBoundKey(key);
        var end = first;
        while (KeyEquals(end, key))
            end++;
        Entries.RemoveRange(first, end - first);
        return end > first;
    }
}
