using PhoenixLmdb.Conformance.Engines;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Conformance;

/// <summary>Drives the managed engine and the model through the same large workloads and compares full scans.</summary>
public sealed class ManagedEngineStressTests : IDisposable
{
    private readonly string _directory = TestDirectory.Create();

    public void Dispose() => TestDirectory.Delete(_directory);

    private static List<(byte[] Key, byte[] Value)> Scan(IKvEngine engine, IKvDatabase db, IKvTransaction? within = null)
    {
        using var own = within is null ? engine.BeginTransaction() : null;
        var tx = within ?? own!;
        using var cursor = tx.CreateCursor(db);
        var all = new List<(byte[], byte[])>();
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
            all.Add((cursor.Key.ToArray(), cursor.Value.ToArray()));
        return all;
    }

    private static void AssertSame(IKvEngine expected, IKvDatabase expectedDb, IKvEngine actual, IKvDatabase actualDb, string context)
    {
        var want = Scan(expected, expectedDb);
        var got = Scan(actual, actualDb);
        Assert.True(want.Count == got.Count, $"{context}: {want.Count} entries expected, {got.Count} found");
        for (var i = 0; i < want.Count; i++)
        {
            Assert.True(want[i].Key.AsSpan().SequenceEqual(got[i].Key), $"{context}: key mismatch at {i}");
            Assert.True(want[i].Value.AsSpan().SequenceEqual(got[i].Value), $"{context}: value mismatch at {i}");
        }
    }

    private static byte[] RandomBytes(Random rng, int length, int alphabet)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
            bytes[i] = (byte)rng.Next(alphabet);
        return bytes;
    }

    private static byte[] RandomKey(Random rng, int space)
    {
        var shape = rng.Next(20);
        var length = shape == 0 ? rng.Next(300, 512) : shape < 6 ? rng.Next(40, 120) : rng.Next(1, 10);
        var key = RandomBytes(rng, length, 256);
        // Share long prefixes so many keys cluster, and bound the key space so keys collide.
        var id = rng.Next(space);
        key[0] = (byte)(id & 0xFF);
        if (key.Length > 1)
            key[1] = (byte)(id >> 8);
        return key;
    }

    private static byte[] RandomValue(Random rng, bool duplicates)
    {
        if (duplicates)
            return RandomBytes(rng, rng.Next(1, 40), 4);

        var shape = rng.Next(40);
        var length = shape == 0 ? rng.Next(5_000, 60_000) : shape < 4 ? rng.Next(1_400, 4_500) : rng.Next(0, 200);
        return RandomBytes(rng, length, 256);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    public void Large_random_workloads_match_the_model_across_commits_aborts_and_reopens(int seed, bool duplicates)
    {
        var rng = new Random(seed);
        var path = Path.Combine(_directory, $"stress-{seed}.plmdb");
        var options = new KvDatabaseOptions { AllowDuplicates = duplicates };
        using var model = new ModelKvEngine();
        var managed = ManagedKvEngine.Open(path);
        try
        {
            var modelDb = model.OpenDatabase("t", options);
            var managedDb = managed.OpenDatabase("t", options);
            var space = duplicates ? 400 : 3000;

            for (var round = 0; round < 40; round++)
            {
                var commit = rng.Next(5) != 0;
                using var modelTx = model.BeginTransaction(KvTransactionMode.Write);
                using var managedTx = managed.BeginTransaction(KvTransactionMode.Write);
                var ops = rng.Next(50, 700);
                for (var op = 0; op < ops; op++)
                {
                    var key = RandomKey(rng, space);
                    var kind = rng.Next(10);
                    if (kind < 7)
                    {
                        var value = RandomValue(rng, duplicates);
                        var options2 = duplicates && rng.Next(8) == 0 ? KvPutOptions.NoDuplicateData : KvPutOptions.None;
                        Assert.Equal(modelTx.Put(modelDb, key, value, options2), managedTx.Put(managedDb, key, value, options2));
                    }
                    else if (kind < 9)
                    {
                        Assert.Equal(modelTx.Delete(modelDb, key), managedTx.Delete(managedDb, key));
                    }
                    else
                    {
                        using var a = modelTx.CreateCursor(modelDb);
                        using var b = managedTx.CreateCursor(managedDb);
                        var found = a.SetRange(key);
                        Assert.Equal(found, b.SetRange(key));
                        if (found)
                        {
                            Assert.True(a.Key.SequenceEqual(b.Key));
                            Assert.True(a.Value.SequenceEqual(b.Value));
                            Assert.Equal(a.Delete(), b.Delete());
                            Assert.False(b.IsPositioned);
                        }
                    }
                }

                if (commit)
                {
                    modelTx.Commit();
                    managedTx.Commit();
                }
                else
                {
                    modelTx.Abort();
                    managedTx.Abort();
                }

                AssertSame(model, modelDb, managed, managedDb, $"seed {seed} round {round}");

                if (round % 13 == 12)
                {
                    managed.Dispose();
                    managed = ManagedKvEngine.Open(path);
                    managedDb = managed.OpenDatabase("t", options);
                    AssertSame(model, modelDb, managed, managedDb, $"seed {seed} after reopen at round {round}");
                }
            }
        }
        finally
        {
            managed.Dispose();
        }
    }

    [Fact]
    public void Readers_keep_their_snapshot_while_later_commits_reuse_freed_pages()
    {
        var rng = new Random(77);
        using var model = new ModelKvEngine();
        using var managed = ManagedKvEngine.Open(Path.Combine(_directory, "snap.plmdb"));
        var modelDb = model.OpenDatabase("t");
        var managedDb = managed.OpenDatabase("t");
        var held = new List<(IKvTransaction Model, IKvTransaction Managed, List<(byte[], byte[])> Expected)>();

        for (var round = 0; round < 60; round++)
        {
            using (var m = model.BeginTransaction(KvTransactionMode.Write))
            using (var e = managed.BeginTransaction(KvTransactionMode.Write))
            {
                for (var op = 0; op < 200; op++)
                {
                    var key = RandomKey(rng, 1500);
                    if (rng.Next(3) == 0)
                    {
                        m.Delete(modelDb, key);
                        e.Delete(managedDb, key);
                    }
                    else
                    {
                        var value = RandomValue(rng, duplicates: false);
                        m.Put(modelDb, key, value);
                        e.Put(managedDb, key, value);
                    }
                }

                m.Commit();
                e.Commit();
            }

            if (round % 7 == 0)
                held.Add((model.BeginTransaction(), managed.BeginTransaction(), Scan(model, modelDb)));

            // Release older snapshots over time so their pages become reusable mid-run.
            if (held.Count > 3)
            {
                var (hm, he, _) = held[0];
                hm.Dispose();
                he.Dispose();
                held.RemoveAt(0);
            }

            foreach (var (_, tx, expected) in held)
            {
                var actual = Scan(managed, managedDb, tx);
                Assert.True(expected.Count == actual.Count, $"round {round}: snapshot lost entries");
                for (var i = 0; i < expected.Count; i++)
                {
                    Assert.True(expected[i].Item1.AsSpan().SequenceEqual(actual[i].Key), $"round {round}: snapshot key {i}");
                    Assert.True(expected[i].Item2.AsSpan().SequenceEqual(actual[i].Value), $"round {round}: snapshot value {i}");
                }
            }
        }

        foreach (var (hm, he, _) in held)
        {
            hm.Dispose();
            he.Dispose();
        }
    }

    [Fact]
    public void File_stops_growing_when_the_same_data_is_rewritten_repeatedly()
    {
        var path = Path.Combine(_directory, "reuse.plmdb");
        using var engine = ManagedKvEngine.Open(path);
        var db = engine.OpenDatabase("t");
        var rng = new Random(5);
        var big = new byte[30_000];

        long SizeAfterRound()
        {
            using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
            {
                for (var i = 0; i < 400; i++)
                {
                    rng.NextBytes(big);
                    tx.Put(db, BitConverter.GetBytes(i), i % 10 == 0 ? big : big.AsSpan(0, 50));
                }

                tx.Commit();
            }

            return new FileInfo(path).Length;
        }

        SizeAfterRound();
        var warm = SizeAfterRound();
        long last = 0;
        for (var i = 0; i < 25; i++)
            last = SizeAfterRound();

        Assert.True(last <= warm * 3 / 2, $"file grew from {warm} to {last} bytes over repeated rewrites");
    }

    [Fact]
    public async Task Concurrent_readers_see_consistent_snapshots_while_a_writer_commits()
    {
        using var engine = ManagedKvEngine.Open(Path.Combine(_directory, "concurrent.plmdb"));
        var db = engine.OpenDatabase("t");
        using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, "generation"u8, BitConverter.GetBytes(0));
            tx.Commit();
        }

        var stop = false;
        var failure = (string?)null;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                using var tx = engine.BeginTransaction();
                tx.TryGet(db, "generation"u8, out var generationBytes);
                var generation = BitConverter.ToInt32(generationBytes);
                // Every key of a generation holds that generation's value, so a torn snapshot shows mixed values.
                using var cursor = tx.CreateCursor(db);
                for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
                {
                    if (cursor.Key.SequenceEqual("generation"u8))
                        continue;
                    if (BitConverter.ToInt32(cursor.Value) != generation)
                    {
                        Interlocked.CompareExchange(ref failure, $"mixed generations in one snapshot ({generation})", null);
                        return;
                    }
                }
            }
        })).ToArray();

        for (var generation = 1; generation <= 150; generation++)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            tx.Put(db, "generation"u8, BitConverter.GetBytes(generation));
            for (var i = 0; i < 300; i++)
                tx.Put(db, BitConverter.GetBytes(i), BitConverter.GetBytes(generation));
            tx.Commit();
        }

        Volatile.Write(ref stop, true);
        await Task.WhenAll(readers);
        Assert.Null(failure);
    }
}
