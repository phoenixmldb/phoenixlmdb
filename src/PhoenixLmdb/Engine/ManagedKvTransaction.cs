using System.Buffers.Binary;
using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Engine;

internal sealed class ManagedKvTransaction : IKvTransaction
{
    private const int CatalogValueSize = 21;

    private enum State
    {
        Active,
        Finished,
        Disposed
    }

    private sealed class TreeState(TreeInfo original, bool isNew = false)
    {
        public TreeInfo Original { get; } = original;

        /// <summary>Created in this transaction, so it needs a catalog entry even if still empty.</summary>
        public bool IsNew { get; } = isNew;

        public TreeInfo Info { get; set; } = original;
    }

    private readonly ManagedKvEngine _engine;
    private readonly ManagedKvEngine.Snapshot _snapshot;
    private readonly WritePages? _pages;
    private readonly BTreeWriter? _writer;
    private readonly long _reusableThrough;
    private Dictionary<ManagedDatabase, TreeState>? _trees;
    private TreeInfo _catalog;
    private State _state = State.Active;

    internal ManagedKvTransaction(ManagedKvEngine engine, ManagedKvEngine.Snapshot snapshot, WritePages? pages, long reusableThrough = 0)
    {
        _engine = engine;
        _snapshot = snapshot;
        _catalog = snapshot.Catalog;
        _pages = pages;
        _reusableThrough = reusableThrough;
        if (pages is not null)
            _writer = new BTreeWriter(pages);
    }

    public KvTransactionMode Mode => _pages is null ? KvTransactionMode.Read : KvTransactionMode.Write;

    private IPageReader Reader => _pages is not null ? _pages : _engine.File;

    public bool TryGet(IKvDatabase db, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        EnsureActive();
        KvLimits.ThrowIfInvalidKey(key);
        var info = ReadInfo(db);
        if (info.Root >= 0)
        {
            var fast = BTreeReader.TryGetFast(Reader, info, key, out value);
            if (fast >= 0)
                return fast == 1;

            var cursor = new BTreeReader(Reader, info).CreateCursor();
            if (cursor.SetKey(key))
            {
                value = cursor.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public bool Put(IKvDatabase db, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, KvPutOptions options = KvPutOptions.None)
    {
        EnsureWritable();
        KvLimits.ThrowIfInvalidKey(key);
        var state = Tree(db);
        var duplicates = state.Info.Duplicates;
        if (duplicates)
            KvLimits.ThrowIfInvalidDuplicateValue(value);
        else if ((options & KvPutOptions.NoDuplicateData) != 0)
            throw new ArgumentException("NoDuplicateData requires a duplicate database.", nameof(options));

        if ((options & KvPutOptions.NoOverwrite) != 0 && Exists(state.Info, key))
            return false;

        if (duplicates && (options & KvPutOptions.NoDuplicateData) != 0 && PairExists(state.Info, key, value))
            return false;

        state.Info = _writer!.Put(state.Info, key, value);
        return true;
    }

    public bool Delete(IKvDatabase db, ReadOnlySpan<byte> key)
    {
        EnsureWritable();
        KvLimits.ThrowIfInvalidKey(key);
        var state = Tree(db);
        state.Info = _writer!.Delete(state.Info, key, value: null, out var removed);
        return removed > 0;
    }

    public IKvCursor CreateCursor(IKvDatabase db)
    {
        EnsureActive();
        _ = Tree(db);
        return new ManagedKvCursor(this, (ManagedDatabase)db);
    }

    public void Commit()
    {
        EnsureActive();
        if (_pages is null)
            throw new InvalidOperationException("Cannot commit a read transaction.");

        try
        {
            foreach (var (db, state) in _trees ?? [])
            {
                if (state.IsNew || state.Info != state.Original)
                    _catalog = _writer!.Put(_catalog, db.NameBytes, EncodeTree(state.Info));
            }

            if (_pages.Dirty.Count > 0 || _pages.Freed.Count > 0)
                _engine.Commit(_pages, _catalog, _reusableThrough);
        }
        finally
        {
            Finish();
        }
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
        if (_pages is null)
            throw new InvalidOperationException("Cannot write in a read transaction.");
    }

    internal BTreeCursor OpenTreeCursor(ManagedDatabase db) => new BTreeReader(Reader, ReadInfo(db)).CreateCursor();

    internal bool DeleteEntry(ManagedDatabase db, byte[] key, byte[] value)
    {
        EnsureWritable();
        var state = Tree(db);
        state.Info = _writer!.Delete(state.Info, key, state.Info.Duplicates ? value : null, out var removed);
        return removed > 0;
    }

    /// <summary>Looks the database up in the catalog, creating it if absent. Write transactions only.</summary>
    internal ManagedDatabase EnsureDatabase(string name, byte[] nameBytes, KvDatabaseOptions options)
    {
        EnsureWritable();
        var reader = new BTreeReader(Reader, _catalog);
        var cursor = reader.CreateCursor();
        if (_catalog.Root >= 0 && cursor.SetKey(nameBytes))
        {
            var stored = DecodeTree(cursor.Value);
            if (stored.Duplicates != options.AllowDuplicates)
                throw new InvalidOperationException($"Database '{name}' already exists with a different duplicate-values setting.");
            return new ManagedDatabase(name, nameBytes, options);
        }

        var handle = new ManagedDatabase(name, nameBytes, options);
        (_trees ??= [])[handle] = new TreeState(TreeInfo.Empty(options.AllowDuplicates), isNew: true);
        return handle;
    }

    /// <summary>
    /// Replaces the contents of every database with the databases of another committed state. Databases missing from the
    /// source are emptied but keep their catalog entry, so handles to them stay valid. Write transactions only.
    /// </summary>
    internal void ReplaceContents(IPageReader source, TreeInfo sourceCatalog, CancellationToken cancellationToken)
    {
        EnsureWritable();
        if (_trees is { Count: > 0 })
            throw new InvalidOperationException("The transaction already changed a database.");

        var incoming = new List<(byte[] Name, TreeInfo Tree)>();
        if (sourceCatalog.Root >= 0)
        {
            var catalog = new BTreeReader(source, sourceCatalog).CreateCursor();
            for (var ok = catalog.MoveFirst(); ok; ok = catalog.MoveNext())
                incoming.Add((catalog.Key.ToArray(), DecodeTree(catalog.Value)));
        }

        var existing = new Dictionary<string, (byte[] Name, TreeInfo Tree)>(StringComparer.Ordinal);
        if (_catalog.Root >= 0)
        {
            var catalog = new BTreeReader(Reader, _catalog).CreateCursor();
            for (var ok = catalog.MoveFirst(); ok; ok = catalog.MoveNext())
                existing[Convert.ToHexString(catalog.Key)] = (catalog.Key.ToArray(), DecodeTree(catalog.Value));
        }

        foreach (var (name, tree) in incoming)
        {
            if (existing.TryGetValue(Convert.ToHexString(name), out var current) && current.Tree.Duplicates != tree.Duplicates)
            {
                throw new InvalidOperationException(
                    $"Database '{System.Text.Encoding.UTF8.GetString(name)}' has a different duplicate-values setting in the snapshot.");
            }
        }

        var sink = new PageSink(_pages!);
        var result = new Dictionary<string, (byte[] Name, TreeInfo Tree)>(StringComparer.Ordinal);
        foreach (var (name, tree) in incoming)
        {
            var entries = ReadEntries(source, tree, cancellationToken);
            result[Convert.ToHexString(name)] = (name, BTreeBuilder.Build(sink, entries, tree.Duplicates));
        }

        foreach (var (key, (name, tree)) in existing)
        {
            _writer!.FreeTree(tree);
            result.TryAdd(key, (name, TreeInfo.Empty(tree.Duplicates)));
        }

        foreach (var (name, tree) in result.Values)
            _catalog = _writer!.Put(_catalog, name, EncodeTree(tree));
    }

    private static IEnumerable<KeyValuePair<byte[], byte[]>> ReadEntries(IPageReader source, TreeInfo tree, CancellationToken cancellationToken)
    {
        if (tree.Root < 0)
            yield break;

        var cursor = new BTreeReader(source, tree).CreateCursor();
        var n = 0;
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
        {
            if ((++n & 1023) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            yield return new KeyValuePair<byte[], byte[]>(cursor.Key.ToArray(), cursor.Value.ToArray());
        }
    }

    /// <summary>Lets the bulk builder write pages into this transaction's dirty set.</summary>
    private sealed class PageSink(WritePages pages) : IPageWriter
    {
        public int PageSize => pages.PageSize;

        public ReadOnlyMemory<byte> ReadPage(long pageNumber) => pages.ReadPage(pageNumber);

        public long Allocate() => pages.Allocate();

        public void WritePage(long pageNumber, ReadOnlySpan<byte> page)
        {
            var buffer = pages.Rent();
            page.CopyTo(buffer);
            pages.Write(pageNumber, buffer);
        }
    }

    internal ManagedKvEngine.Snapshot Snapshot => _snapshot;

    /// <summary>Looks a database up in the catalog without creating it.</summary>
    internal ManagedDatabase? FindDatabase(string name, byte[] nameBytes, KvDatabaseOptions options)
    {
        EnsureActive();
        var cursor = new BTreeReader(Reader, _catalog).CreateCursor();
        if (_catalog.Root < 0 || !cursor.SetKey(nameBytes))
            return null;

        if (DecodeTree(cursor.Value).Duplicates != options.AllowDuplicates)
            throw new InvalidOperationException($"Database '{name}' already exists with a different duplicate-values setting.");
        return new ManagedDatabase(name, nameBytes, options);
    }

    /// <summary>The tree of <paramref name="db"/> for reading; read transactions share a per-snapshot cache on the handle.</summary>
    private TreeInfo ReadInfo(IKvDatabase db)
    {
        if (_pages is not null || db is not ManagedDatabase handle)
            return Tree(db).Info;

        var cached = handle.Latest;
        if (cached is not null && cached.TxnId == _snapshot.TxnId)
            return cached.Info;

        var info = Tree(handle).Info;
        handle.Latest = new ManagedDatabase.SnapshotTree(_snapshot.TxnId, info);
        return info;
    }

    private TreeState Tree(IKvDatabase db)
    {
        if (db is not ManagedDatabase handle)
            throw new ArgumentException("The database handle belongs to another engine.", nameof(db));
        if (_trees is not null && _trees.TryGetValue(handle, out var state))
            return state;

        var cursor = new BTreeReader(Reader, _catalog).CreateCursor();
        if (_catalog.Root < 0 || !cursor.SetKey(handle.NameBytes))
            throw new InvalidOperationException($"Database '{handle.Name}' was created after this transaction began.");

        state = new TreeState(DecodeTree(cursor.Value));
        (_trees ??= [])[handle] = state;
        return state;
    }

    private bool Exists(TreeInfo info, ReadOnlySpan<byte> key) =>
        info.Root >= 0 && new BTreeReader(Reader, info).CreateCursor().SetKey(key);

    private bool PairExists(TreeInfo info, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        if (info.Root < 0)
            return false;

        var cursor = new BTreeReader(Reader, info).CreateCursor();
        for (var ok = cursor.SetKey(key); ok; ok = cursor.MoveNextDuplicate())
        {
            var order = cursor.Value.SequenceCompareTo(value);
            if (order == 0)
                return true;
            if (order > 0)
                return false;
        }

        return false;
    }

    private static byte[] EncodeTree(TreeInfo info)
    {
        var bytes = new byte[CatalogValueSize];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, info.Root);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), info.Height);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12), info.Count);
        bytes[20] = info.Duplicates ? (byte)1 : (byte)0;
        return bytes;
    }

    internal static TreeInfo DecodeTree(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != CatalogValueSize)
            throw new InvalidDataException("Corrupt catalog entry.");
        return new TreeInfo(
            BinaryPrimitives.ReadInt64LittleEndian(bytes),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[12..]),
            bytes[20] != 0);
    }

    private void Finish()
    {
        _state = State.Finished;
        if (_pages is null)
            _engine.EndRead(_snapshot.TxnId);
        else
        {
            _pages.Release();
            _engine.EndWrite();
        }
    }
}
