using System.Buffers.Binary;
using PhoenixLmdb.PhoenixmlDb;
using PhoenixmlDb.Core.Storage;

namespace PhoenixLmdb.PhoenixmlDb.Tests;

public sealed class StorageEngineAdapterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "plmdb-adapter-" + Guid.NewGuid().ToString("N"));

    public StorageEngineAdapterTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] B(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    private static byte[] Index(long i)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, i);
        return b;
    }

    [Fact]
    public void Read_only_open_reads_but_refuses_writes_and_copies()
    {
        var path = Path.Combine(_dir, "ro.plmdb");
        using (var engine = ManagedStorageEngine.Open(path))
        {
            Assert.False(engine.IsReadOnly);
            var db = engine.OpenDatabase("docs");
            using var tx = engine.BeginTransaction(TransactionMode.Write);
            tx.Put(db, B("k"), B("v"));
            tx.Commit();
        }

        using var readOnly = ManagedStorageEngine.Open(path, new ManagedStorageOptions { ReadOnly = true });
        Assert.True(readOnly.IsReadOnly);
        var docs = readOnly.OpenDatabase("docs");
        using (var read = readOnly.BeginTransaction())
        {
            Assert.True(read.TryGet(docs, B("k"), out var value));
            Assert.Equal(B("v"), value.ToArray());
        }

        Assert.ThrowsAny<Exception>(() => readOnly.BeginTransaction(TransactionMode.Write));
        Assert.ThrowsAny<Exception>(() => readOnly.OpenDatabase("missing"));
        Assert.Throws<NotSupportedException>(() => readOnly.BackupTo(Path.Combine(_dir, "copy.plmdb"), compact: false));
    }

    [Fact]
    public void Put_get_delete_and_persist()
    {
        var path = Path.Combine(_dir, "a.plmdb");
        using (var engine = ManagedStorageEngine.Open(path))
        {
            var db = engine.OpenDatabase("docs");
            using var tx = engine.BeginTransaction(TransactionMode.Write);
            tx.Put(db, B("a"), B("1"));
            tx.Put(db, B("b"), B("2"));
            Assert.True(tx.Delete(db, B("a")));
            Assert.False(tx.Delete(db, B("a")));
            tx.Commit();
        }

        using var reopened = ManagedStorageEngine.Open(path);
        var db2 = reopened.OpenDatabase("docs");
        using var read = reopened.BeginTransaction();
        Assert.False(read.TryGet(db2, B("a"), out _));
        Assert.True(read.TryGet(db2, B("b"), out var v));
        Assert.Equal(B("2"), v.ToArray());
    }

    [Fact]
    public void Rejected_put_throws_and_append_is_plain_put()
    {
        using var engine = ManagedStorageEngine.OpenInMemory();
        var db = engine.OpenDatabase("d");
        using var tx = engine.BeginTransaction(TransactionMode.Write);
        tx.Put(db, B("k"), B("1"));
        Assert.Throws<StorageKeyExistsException>(() => tx.Put(db, B("k"), B("2"), PutOptions.NoOverwrite));
        tx.Put(db, B("k"), B("3"), PutOptions.Append);
        Assert.True(tx.TryGet(db, B("k"), out var v));
        Assert.Equal(B("3"), v.ToArray());
    }

    [Fact]
    public void Write_in_read_transaction_throws()
    {
        using var engine = ManagedStorageEngine.OpenInMemory();
        var db = engine.OpenDatabase("d");
        using var tx = engine.BeginTransaction();
        Assert.ThrowsAny<InvalidOperationException>(() => tx.Put(db, B("k"), B("v")));
    }

    [Fact]
    public void Unsupported_ordering_options_are_rejected()
    {
        using var engine = ManagedStorageEngine.OpenInMemory();
        Assert.Throws<NotSupportedException>(() => engine.OpenDatabase("d", new DatabaseOptions { IntegerKey = true }));
    }

    [Fact]
    public void Duplicate_database_iterates_values()
    {
        using var engine = ManagedStorageEngine.OpenInMemory();
        var db = engine.OpenDatabase("idx", new DatabaseOptions { AllowDuplicates = true });
        using (var tx = engine.BeginTransaction(TransactionMode.Write))
        {
            foreach (var v in new[] { "c", "a", "b" })
                tx.Put(db, B("k"), B(v));
            tx.Put(db, B("z"), B("1"));
            tx.Commit();
        }

        using var read = engine.BeginTransaction();
        using var cursor = read.CreateCursor(db);
        Assert.Throws<InvalidOperationException>(() => cursor.Current);
        Assert.True(cursor.SetKey(B("k")));
        var seen = new List<string> { System.Text.Encoding.UTF8.GetString(cursor.Current.Value.Span) };
        while (cursor.MoveNextDuplicate())
            seen.Add(System.Text.Encoding.UTF8.GetString(cursor.Current.Value.Span));
        Assert.Equal(["a", "b", "c"], seen);
    }

    [Fact]
    public void Raft_log_workload_append_truncate_and_prefix_delete()
    {
        using var engine = ManagedStorageEngine.OpenInMemory();
        var log = engine.OpenDatabase("raft_entries");
        for (long i = 1; i <= 100; i++)
        {
            using var tx = engine.BeginTransaction(TransactionMode.Write);
            tx.Put(log, Index(i), B("entry" + i));
            tx.Commit();
        }

        // Truncate the suffix from index 51.
        using (var tx = engine.BeginTransaction(TransactionMode.Write))
        {
            using var cursor = tx.CreateCursor(log);
            var ok = cursor.SetRange(Index(51));
            while (ok)
            {
                Assert.True(cursor.Delete());
                ok = cursor.SetRange(Index(51));
            }

            tx.Commit();
        }

        using var read = engine.BeginTransaction();
        using var c = read.CreateCursor(log);
        Assert.True(c.MoveLast());
        Assert.Equal(Index(50), c.Current.Key.ToArray());
        Assert.False(c.SetRange(Index(51)));
        Assert.Equal(50, engine.GetStatistics().EntryCount);
    }

    [Fact]
    public async Task Snapshot_and_backup_open_as_valid_engines()
    {
        var path = Path.Combine(_dir, "src.plmdb");
        using var engine = ManagedStorageEngine.Open(path);
        var db = engine.OpenDatabase("d");
        using (var tx = engine.BeginTransaction(TransactionMode.Write))
        {
            for (var i = 0; i < 2000; i++)
                tx.Put(db, Index(i), new byte[300]);
            tx.Commit();
        }

        var backup = Path.Combine(_dir, "backup.plmdb");
        engine.BackupTo(backup, compact: false);

        using var ms = new MemoryStream();
        var length = await engine.SnapshotAsync(ms);
        Assert.Equal(ms.Length, length);
        ms.Position = 0;
        var restored = Path.Combine(_dir, "restored.plmdb");
        await ManagedStorageEngine.RestoreFromSnapshotAsync(ms, restored);

        foreach (var file in new[] { backup, restored })
        {
            using var copy = ManagedStorageEngine.Open(file);
            Assert.Equal(2000, copy.GetStatistics().EntryCount);
            var d = copy.OpenDatabase("d");
            using var read = copy.BeginTransaction();
            Assert.True(read.TryGet(d, Index(1999), out var v));
            Assert.Equal(300, v.Length);
        }
    }

    private static void Fill(ManagedStorageEngine engine, string tag, int count)
    {
        var docs = engine.OpenDatabase("docs");
        var tags = engine.OpenDatabase("tags", new DatabaseOptions { AllowDuplicates = true });
        using var tx = engine.BeginTransaction(TransactionMode.Write);
        for (var i = 0; i < count; i++)
        {
            tx.Put(docs, Index(i), i % 50 == 0 ? new byte[9000] : B(tag + i));
            tx.Put(tags, B("t" + (i % 7)), B(tag + i));
        }

        tx.Commit();
    }

    private static Dictionary<string, string> Dump(ManagedStorageEngine engine, string name, DatabaseOptions? options = null)
    {
        var db = engine.OpenDatabase(name, options);
        var all = new Dictionary<string, string>();
        using var tx = engine.BeginTransaction();
        using var cursor = tx.CreateCursor(db);
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
            all[Convert.ToHexString(cursor.Current.Key.Span) + "/" + Convert.ToHexString(cursor.Current.Value.Span)] = "";
        return all;
    }

    [Fact]
    public async Task Restore_into_open_engine_replaces_contents_and_keeps_handles()
    {
        using var source = ManagedStorageEngine.OpenInMemory();
        Fill(source, "a", 600);
        using var snapshot = new MemoryStream();
        await source.SnapshotAsync(snapshot);

        var path = Path.Combine(_dir, "target.plmdb");
        var target = ManagedStorageEngine.Open(path);
        try
        {
            Fill(target, "old", 900);
            var extra = target.OpenDatabase("extra");
            using (var tx = target.BeginTransaction(TransactionMode.Write))
            {
                tx.Put(extra, B("x"), B("y"));
                tx.Commit();
            }

            var docs = target.OpenDatabase("docs");
            snapshot.Position = 0;
            await target.RestoreContentsFromSnapshotAsync(snapshot);

            Assert.Equal(Dump(source, "docs"), Dump(target, "docs"));
            Assert.Equal(Dump(source, "tags", new DatabaseOptions { AllowDuplicates = true }),
                Dump(target, "tags", new DatabaseOptions { AllowDuplicates = true }));
            Assert.Empty(Dump(target, "extra"));

            // A handle taken before the restore still works, for reads and writes, and the file reopens cleanly.
            using (var tx = target.BeginTransaction(TransactionMode.Write))
            {
                Assert.True(tx.TryGet(docs, Index(599), out var v));
                Assert.Equal(B("a599"), v.ToArray());
                tx.Put(docs, Index(10_000), B("after"));
                tx.Commit();
            }
        }
        finally
        {
            target.Dispose();
        }

        using var reopened = ManagedStorageEngine.Open(path);
        var after = Dump(reopened, "docs");
        Assert.Equal(601, after.Count);
    }

    [Fact]
    public async Task A_refused_restore_leaves_the_engine_unchanged()
    {
        using var target = ManagedStorageEngine.OpenInMemory();
        Fill(target, "keep", 300);
        var before = Dump(target, "docs");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            target.RestoreContentsFromSnapshotAsync(new MemoryStream(new byte[10_000])));

        // The snapshot's "tags" has no duplicates, but the target's does: the restore refuses and changes nothing.
        using var source = ManagedStorageEngine.OpenInMemory();
        var plain = source.OpenDatabase("tags");
        using (var tx = source.BeginTransaction(TransactionMode.Write))
        {
            tx.Put(plain, B("k"), B("v"));
            tx.Commit();
        }

        using var snapshot = new MemoryStream();
        await source.SnapshotAsync(snapshot);
        snapshot.Position = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => target.RestoreContentsFromSnapshotAsync(snapshot));

        Assert.Equal(before, Dump(target, "docs"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            target.RestoreContentsFromSnapshotAsync(new MemoryStream(), cts.Token));
        Assert.Equal(before, Dump(target, "docs"));
    }

    [Fact]
    public async Task A_reader_open_across_a_restore_keeps_its_view()
    {
        using var source = ManagedStorageEngine.OpenInMemory();
        Fill(source, "new", 200);
        using var snapshot = new MemoryStream();
        await source.SnapshotAsync(snapshot);
        snapshot.Position = 0;

        using var target = ManagedStorageEngine.OpenInMemory();
        Fill(target, "old", 200);
        var docs = target.OpenDatabase("docs");

        using var reader = target.BeginTransaction();
        await target.RestoreContentsFromSnapshotAsync(snapshot);

        Assert.True(reader.TryGet(docs, Index(1), out var seen));
        Assert.Equal(B("old1"), seen.ToArray());
        using var fresh = target.BeginTransaction();
        Assert.True(fresh.TryGet(docs, Index(1), out var now));
        Assert.Equal(B("new1"), now.ToArray());
    }

    [Fact]
    public void Statistics_count_pages_and_overflow()
    {
        using var engine = ManagedStorageEngine.OpenInMemory();
        var db = engine.OpenDatabase("d");
        using (var tx = engine.BeginTransaction(TransactionMode.Write))
        {
            for (var i = 0; i < 1000; i++)
                tx.Put(db, Index(i), new byte[100]);
            tx.Put(db, Index(5000), new byte[20000]);
            tx.Commit();
        }

        var s = engine.GetStatistics();
        Assert.Equal(1001, s.EntryCount);
        Assert.True(s.LeafPages > 1);
        Assert.True(s.BranchPages >= 1);
        Assert.True(s.OverflowPages >= 4);
        Assert.True(s.DatabaseSizeBytes >= s.UsedSizeBytes);
    }
}
