using System.Buffers.Binary;
using PhoenixKv.Tree;

namespace PhoenixKv.Engine;

/// <summary>Size and shape of an engine's committed state, summed over its named databases.</summary>
public sealed record KvEngineStatistics(
    long FileBytes, long UsedBytes, long Entries, int TreeDepth, long BranchPages, long LeafPages, long OverflowPages);

public sealed partial class ManagedKvEngine
{
    /// <summary>Walks every named database of the latest committed state. Cost is proportional to the data size.</summary>
    public KvEngineStatistics GetStatistics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Snapshot snapshot;
        lock (_gate)
        {
            snapshot = _current;
            _readers[snapshot.TxnId] = _readers.GetValueOrDefault(snapshot.TxnId) + 1;
        }

        try
        {
            long entries = 0, branches = 0, leaves = 0, overflow = 0;
            var depth = 0;
            if (snapshot.Catalog.Root >= 0)
            {
                var cursor = new BTreeReader(_file, snapshot.Catalog).CreateCursor();
                for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
                {
                    var tree = ManagedKvTransaction.DecodeTree(cursor.Value);
                    entries += tree.Count;
                    depth = Math.Max(depth, tree.Height);
                    if (tree.Root >= 0)
                        Walk(tree.Root, 1, tree.Height, ref branches, ref leaves, ref overflow);
                }
            }

            return new KvEngineStatistics(
                _file.PageCount * _file.PageSize, Volatile.Read(ref _nextPage) * _file.PageSize, entries, depth, branches, leaves, overflow);
        }
        finally
        {
            EndRead(snapshot.TxnId);
        }
    }

    /// <summary>
    /// Writes a copy of the database to <paramref name="output"/> that opens as a valid engine file with the state
    /// committed so far. Write transactions wait until the copy finishes; readers are not affected.
    /// </summary>
    public long CopyTo(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _writer.Wait();
        try
        {
            _file.Flush();
            var count = _file.PageCount;
            var zero = new byte[_file.PageSize];
            for (long page = 0; page < count; page++)
            {
                if (page < 2)
                {
                    // An unused or torn meta slot is not a valid page; the other slot is the commit record.
                    try
                    {
                        output.Write(_file.ReadPage(page).Span);
                    }
                    catch (InvalidDataException)
                    {
                        output.Write(zero);
                    }
                }
                else
                {
                    output.Write(_file.ReadPage(page).Span);
                }
            }

            return count * _file.PageSize;
        }
        finally
        {
            _writer.Release();
        }
    }

    private void Walk(long page, int level, int height, ref long branches, ref long leaves, ref long overflow)
    {
        var data = _file.ReadPage(page).Span;
        if (level == height)
        {
            leaves++;
            var chunk = _file.PageSize - PageFormat.OverflowHeaderSize;
            for (var i = 0; i < PageFormat.Count(data); i++)
            {
                PageFormat.ReadLeafCell(data, i, out _, out var flags, out var length, out _);
                if (flags == PageFormat.OverflowValue)
                    overflow += (length + chunk - 1) / chunk;
            }

            return;
        }

        branches++;
        var children = new long[PageFormat.Count(data)];
        for (var i = 0; i < children.Length; i++)
        {
            PageFormat.ReadBranchCell(data, i, out _, out _, out var child);
            children[i] = child;
        }

        foreach (var child in children)
            Walk(child, level + 1, height, ref branches, ref leaves, ref overflow);
    }
}
