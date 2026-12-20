using System.Collections.Concurrent;
using System.Text;

namespace PhoenixLmdb.Conformance;

/// <summary>
/// Executable specification of the engine contract. Every engine, including the future managed
/// one, must pass this suite unchanged.
/// </summary>
public abstract class KvEngineConformanceTests : IDisposable
{
    private IKvEngine? _engine;

    protected IKvEngine Engine => _engine ??= CreateEngine();

    protected abstract IKvEngine CreateEngine();

    public virtual void Dispose()
    {
        _engine?.Dispose();
        GC.SuppressFinalize(this);
    }

    protected static byte[] B(string text) => Encoding.UTF8.GetBytes(text);

    protected static string S(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    protected void Write(IKvDatabase db, params (string Key, string Value)[] entries)
    {
        using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        foreach (var (key, value) in entries)
            Assert.True(tx.Put(db, B(key), B(value)));
        tx.Commit();
    }

    protected string? Read(IKvDatabase db, string key)
    {
        using var tx = Engine.BeginTransaction();
        return tx.TryGet(db, B(key), out var value) ? S(value) : null;
    }

    private IKvDatabase Plain() => Engine.OpenDatabase("plain");

    private IKvDatabase Dups() => Engine.OpenDatabase("dups", new KvDatabaseOptions { AllowDuplicates = true });

    [Fact]
    public void Put_then_get_round_trips_and_overwrites()
    {
        var db = Plain();
        Write(db, ("k", "one"));
        Assert.Equal("one", Read(db, "k"));

        Write(db, ("k", "two"));
        Assert.Equal("two", Read(db, "k"));
    }

    [Fact]
    public void Get_of_missing_key_returns_false()
    {
        var db = Plain();
        Assert.Null(Read(db, "absent"));
    }

    [Fact]
    public void NoOverwrite_rejects_an_existing_key_and_keeps_the_value()
    {
        var db = Plain();
        Write(db, ("k", "first"));

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            Assert.False(tx.Put(db, B("k"), B("second"), KvPutOptions.NoOverwrite));
            Assert.True(tx.Put(db, B("new"), B("v"), KvPutOptions.NoOverwrite));
            tx.Commit();
        }

        Assert.Equal("first", Read(db, "k"));
        Assert.Equal("v", Read(db, "new"));
    }

    [Fact]
    public void NoDuplicateData_on_a_plain_database_is_rejected()
    {
        var db = Plain();
        using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        Assert.Throws<ArgumentException>(() => tx.Put(db, B("k"), B("v"), KvPutOptions.NoDuplicateData));
    }

    [Fact]
    public void Delete_reports_whether_the_key_existed()
    {
        var db = Plain();
        Write(db, ("k", "v"));

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            Assert.True(tx.Delete(db, B("k")));
            Assert.False(tx.Delete(db, B("k")));
            tx.Commit();
        }

        Assert.Null(Read(db, "k"));
    }

    [Fact]
    public void Abort_and_dispose_without_commit_discard_writes()
    {
        var db = Plain();
        Write(db, ("kept", "yes"));

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, B("aborted"), B("x"));
            tx.Abort();
        }

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, B("abandoned"), B("x"));
            tx.Delete(db, B("kept"));
        }

        Assert.Null(Read(db, "aborted"));
        Assert.Null(Read(db, "abandoned"));
        Assert.Equal("yes", Read(db, "kept"));
    }

    [Fact]
    public void A_write_transaction_sees_its_own_writes()
    {
        var db = Plain();
        using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        tx.Put(db, B("k"), B("v"));
        Assert.True(tx.TryGet(db, B("k"), out var value));
        Assert.Equal("v", S(value));
    }

    [Fact]
    public void Readers_keep_their_snapshot_across_a_commit()
    {
        var db = Plain();
        Write(db, ("k", "before"));

        using var reader = Engine.BeginTransaction();
        Write(db, ("k", "after"), ("extra", "x"));

        Assert.True(reader.TryGet(db, B("k"), out var value));
        Assert.Equal("before", S(value));
        Assert.False(reader.TryGet(db, B("extra"), out _));
        Assert.Equal("after", Read(db, "k"));
    }

    [Fact]
    public void Read_transactions_reject_writes_and_commit()
    {
        var db = Plain();
        using var tx = Engine.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => tx.Put(db, B("k"), B("v")));
        Assert.Throws<InvalidOperationException>(() => tx.Delete(db, B("k")));
        Assert.Throws<InvalidOperationException>(tx.Commit);
    }

    [Fact]
    public void A_finished_transaction_cannot_be_used()
    {
        var db = Plain();
        var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        tx.Commit();
        Assert.Throws<InvalidOperationException>(() => tx.Put(db, B("k"), B("v")));
        Assert.Throws<InvalidOperationException>(tx.Commit);
        tx.Abort();
        tx.Dispose();
        Assert.Throws<ObjectDisposedException>(() => tx.TryGet(db, B("k"), out _));
    }

    [Fact]
    public void Invalid_keys_are_rejected()
    {
        var db = Plain();
        using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        Assert.Throws<ArgumentException>(() => tx.Put(db, [], B("v")));
        Assert.Throws<ArgumentException>(() => tx.Put(db, new byte[KvLimits.MaxKeySize + 1], B("v")));
        Assert.Throws<ArgumentException>(() => tx.TryGet(db, [], out _));
        Assert.True(tx.Put(db, new byte[KvLimits.MaxKeySize].Select(_ => (byte)'k').ToArray(), B("v")));
    }

    [Fact]
    public void Large_values_round_trip()
    {
        var db = Plain();
        var big = new byte[300_000];
        new Random(7).NextBytes(big);

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, B("big"), big);
            tx.Commit();
        }

        using var reader = Engine.BeginTransaction();
        Assert.True(reader.TryGet(db, B("big"), out var value));
        Assert.True(value.SequenceEqual(big));
    }

    [Fact]
    public void Databases_are_independent_and_reopening_returns_the_same_handle()
    {
        var a = Engine.OpenDatabase("a");
        var b = Engine.OpenDatabase("b");
        Assert.Same(a, Engine.OpenDatabase("a"));

        Write(a, ("k", "in-a"));
        Assert.Equal("in-a", Read(a, "k"));
        Assert.Null(Read(b, "k"));
    }

    [Fact]
    public void Keys_order_bytewise_unsigned_with_shorter_prefix_first()
    {
        var db = Plain();
        byte[][] keys = [[0xff], [0x01, 0x00], [0x80], [0x01], [0x7f], [0x00, 0x05]];
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            foreach (var key in keys)
                tx.Put(db, key, [1]);
            tx.Commit();
        }

        byte[][] expected = [[0x00, 0x05], [0x01], [0x01, 0x00], [0x7f], [0x80], [0xff]];
        using var reader = Engine.BeginTransaction();
        using var cursor = reader.CreateCursor(db);
        var actual = new List<byte[]>();
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
            actual.Add(cursor.Key.ToArray());

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Cursor_seeks_and_navigation_follow_the_position_rules()
    {
        var db = Plain();
        Write(db, ("b", "1"), ("d", "2"), ("f", "3"));

        using var tx = Engine.BeginTransaction();
        using var cursor = tx.CreateCursor(db);

        Assert.False(cursor.IsPositioned);
        Assert.Throws<InvalidOperationException>(() => cursor.Key.ToArray());

        Assert.True(cursor.SetKey(B("d")));
        Assert.Equal("2", S(cursor.Value));
        Assert.False(cursor.SetKey(B("c")));
        Assert.False(cursor.IsPositioned);

        Assert.True(cursor.SetRange(B("c")));
        Assert.Equal("d", S(cursor.Key));
        Assert.False(cursor.SetRange(B("g")));
        Assert.False(cursor.IsPositioned);

        Assert.True(cursor.MoveNext());
        Assert.Equal("b", S(cursor.Key));
        Assert.True(cursor.MoveLast());
        Assert.Equal("f", S(cursor.Key));
        Assert.False(cursor.MoveNext());
        Assert.False(cursor.IsPositioned);

        Assert.True(cursor.MovePrevious());
        Assert.Equal("f", S(cursor.Key));
        Assert.True(cursor.MovePrevious());
        Assert.Equal("d", S(cursor.Key));
        Assert.False(cursor.MoveNextDuplicate());
        Assert.Equal("d", S(cursor.Key));
    }

    [Fact]
    public void Cursor_delete_removes_the_current_entry_and_unpositions()
    {
        var db = Plain();
        Write(db, ("a", "1"), ("b", "2"), ("c", "3"));

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            using (var cursor = tx.CreateCursor(db))
            {
                Assert.Throws<InvalidOperationException>(() => cursor.Delete());
                Assert.True(cursor.SetKey(B("b")));
                Assert.True(cursor.Delete());
                Assert.False(cursor.IsPositioned);
            }

            tx.Commit();
        }

        Assert.Null(Read(db, "b"));
        Assert.Equal("1", Read(db, "a"));
        Assert.Equal("3", Read(db, "c"));
    }

    [Fact]
    public void Cursor_delete_then_next_continues_with_the_following_entry()
    {
        var db = Plain();
        Write(db, ("a", "1"), ("b", "2"), ("c", "3"), ("d", "4"), ("e", "5"));

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            using (var cursor = tx.CreateCursor(db))
            {
                // Truncating a tail: delete from "c" onwards.
                Assert.True(cursor.SetRange(B("c")));
                do
                {
                    Assert.True(cursor.Delete());
                }
                while (cursor.MoveNext());
            }

            tx.Commit();
        }

        Assert.Equal("1", Read(db, "a"));
        Assert.Equal("2", Read(db, "b"));
        Assert.Null(Read(db, "c"));
        Assert.Null(Read(db, "d"));
        Assert.Null(Read(db, "e"));
    }

    [Fact]
    public void Cursor_delete_then_previous_steps_back_from_where_the_entry_stood()
    {
        var db = Plain();
        Write(db, ("a", "1"), ("b", "2"), ("c", "3"));

        using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        using var cursor = tx.CreateCursor(db);
        Assert.True(cursor.SetKey(B("b")));
        Assert.True(cursor.Delete());
        Assert.True(cursor.MovePrevious());
        Assert.Equal("a", S(cursor.Key));
    }

    [Fact]
    public void Cursor_delete_then_next_in_a_duplicate_database_skips_to_the_following_pair()
    {
        var db = Dups();
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            foreach (var (k, v) in new[] { ("a", "1"), ("k", "1"), ("k", "2"), ("k", "3"), ("z", "9") })
                tx.Put(db, B(k), B(v));
            tx.Commit();
        }

        using var write = Engine.BeginTransaction(KvTransactionMode.Write);
        using var cursor = write.CreateCursor(db);
        Assert.True(cursor.SetKey(B("k")));
        Assert.True(cursor.MoveNextDuplicate());
        Assert.Equal("2", S(cursor.Value));
        Assert.True(cursor.Delete());
        Assert.True(cursor.MoveNext());
        Assert.Equal("k", S(cursor.Key));
        Assert.Equal("3", S(cursor.Value));
    }

    [Fact]
    public void Cursor_cannot_delete_in_a_read_transaction()
    {
        var db = Plain();
        Write(db, ("a", "1"));
        using var tx = Engine.BeginTransaction();
        using var cursor = tx.CreateCursor(db);
        Assert.True(cursor.MoveFirst());
        Assert.Throws<InvalidOperationException>(() => cursor.Delete());
    }

    [Fact]
    public void Duplicates_are_kept_sorted_and_deduplicated()
    {
        var db = Dups();
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            Assert.True(tx.Put(db, B("k"), B("b")));
            Assert.True(tx.Put(db, B("k"), B("a")));
            Assert.True(tx.Put(db, B("k"), B("c")));
            Assert.True(tx.Put(db, B("k"), B("a")));
            Assert.False(tx.Put(db, B("k"), B("a"), KvPutOptions.NoDuplicateData));
            Assert.True(tx.Put(db, B("k"), B("d"), KvPutOptions.NoDuplicateData));
            tx.Commit();
        }

        using var reader = Engine.BeginTransaction();
        Assert.True(reader.TryGet(db, B("k"), out var smallest));
        Assert.Equal("a", S(smallest));

        using var cursor = reader.CreateCursor(db);
        var values = new List<string>();
        Assert.True(cursor.SetKey(B("k")));
        do
        {
            values.Add(S(cursor.Value));
        }
        while (cursor.MoveNextDuplicate());

        Assert.Equal(["a", "b", "c", "d"], values);
    }

    [Fact]
    public void Duplicate_walk_leaves_the_cursor_on_the_last_duplicate_so_next_advances_the_key()
    {
        var db = Dups();
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, B("a"), B("1"));
            tx.Put(db, B("a"), B("2"));
            tx.Put(db, B("b"), B("9"));
            tx.Commit();
        }

        using var reader = Engine.BeginTransaction();
        using var cursor = reader.CreateCursor(db);
        Assert.True(cursor.SetKey(B("a")));
        Assert.True(cursor.MoveNextDuplicate());
        Assert.False(cursor.MoveNextDuplicate());
        Assert.True(cursor.IsPositioned);
        Assert.Equal("2", S(cursor.Value));

        Assert.True(cursor.MoveNext());
        Assert.Equal("b", S(cursor.Key));
        Assert.True(cursor.MovePrevious());
        Assert.Equal("2", S(cursor.Value));
        Assert.True(cursor.MovePrevious());
        Assert.Equal("1", S(cursor.Value));
    }

    [Fact]
    public void Delete_removes_every_duplicate_but_cursor_delete_removes_one()
    {
        var db = Dups();
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            foreach (var value in new[] { "1", "2", "3" })
            {
                tx.Put(db, B("k"), B(value));
                tx.Put(db, B("j"), B(value));
            }

            tx.Commit();
        }

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            using (var cursor = tx.CreateCursor(db))
            {
                Assert.True(cursor.SetKey(B("k")));
                Assert.True(cursor.MoveNextDuplicate());
                Assert.True(cursor.Delete());
            }

            tx.Commit();
        }

        var remaining = new List<string>();
        using (var reader = Engine.BeginTransaction())
        using (var cursor = reader.CreateCursor(db))
        {
            for (var ok = cursor.SetKey(B("k")); ok; ok = cursor.MoveNextDuplicate())
                remaining.Add(S(cursor.Value));
        }

        Assert.Equal(["1", "3"], remaining);

        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            Assert.True(tx.Delete(db, B("j")));
            tx.Commit();
        }

        using var check = Engine.BeginTransaction();
        Assert.False(check.TryGet(db, B("j"), out _));
        Assert.True(check.TryGet(db, B("k"), out _));
    }

    [Fact]
    public void Duplicate_values_over_the_key_limit_are_rejected()
    {
        var db = Dups();
        using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
        Assert.Throws<ArgumentException>(() => tx.Put(db, B("k"), new byte[KvLimits.MaxKeySize + 1]));
        Assert.True(tx.Put(db, B("k"), new byte[KvLimits.MaxKeySize]));
    }

    [Fact]
    public void Concurrent_readers_never_observe_a_torn_commit()
    {
        var db = Plain();
        Write(db, ("a", "0"), ("b", "0"));

        var done = false;
        var failures = new ConcurrentBag<string>();
        var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                using var tx = Engine.BeginTransaction();
                tx.TryGet(db, B("a"), out var a);
                var left = S(a);
                tx.TryGet(db, B("b"), out var b);
                var right = S(b);
                if (left != right)
                    failures.Add($"a={left} b={right}");
            }
        })).ToList();

        readers.ForEach(t => t.Start());
        var writer = new Thread(() =>
        {
            for (var i = 1; i <= 300; i++)
            {
                using var tx = Engine.BeginTransaction(KvTransactionMode.Write);
                tx.Put(db, B("a"), B(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                tx.Put(db, B("b"), B(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                tx.Commit();
            }
        });
        writer.Start();
        writer.Join();
        Volatile.Write(ref done, true);
        readers.ForEach(t => t.Join());

        Assert.Empty(failures);
        Assert.Equal("300", Read(db, "a"));
    }
}
