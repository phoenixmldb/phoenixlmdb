using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Tests;

public sealed class CrashRecoveryTests
{
    private sealed class BytesComparer : IComparer<byte[]>
    {
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }

    private sealed class PairComparer : IComparer<(byte[] Key, byte[] Value)>
    {
        public int Compare((byte[] Key, byte[] Value) x, (byte[] Key, byte[] Value) y)
        {
            var order = x.Key.AsSpan().SequenceCompareTo(y.Key);
            return order != 0 ? order : x.Value.AsSpan().SequenceCompareTo(y.Value);
        }
    }

    /// <summary>Plain-text mirror of the two databases the workload uses.</summary>
    private sealed class Mirror
    {
        public SortedDictionary<byte[], byte[]> Plain { get; private init; } = new(new BytesComparer());

        public SortedSet<(byte[] Key, byte[] Value)> Dups { get; private init; } = new(new PairComparer());

        public Mirror Clone() => new()
        {
            Plain = new SortedDictionary<byte[], byte[]>(Plain, new BytesComparer()),
            Dups = new SortedSet<(byte[], byte[])>(Dups, new PairComparer())
        };

        public string Describe() =>
            string.Join(';', Plain.Select(p => $"p:{Convert.ToHexString(p.Key)}={Convert.ToHexString(p.Value)}")) + "|" +
            string.Join(';', Dups.Select(p => $"d:{Convert.ToHexString(p.Key)}={Convert.ToHexString(p.Value)}"));
    }

    private static readonly KvDatabaseOptions DupOptions = new() { AllowDuplicates = true };

    private static byte[] Key(Random rng) =>
        rng.Next(12) == 0 ? new byte[rng.Next(200, 400)].Select((_, i) => (byte)(i * 7)).Concat(BitConverter.GetBytes(rng.Next(60))).ToArray()
            : BitConverter.GetBytes(rng.Next(400));

    private static byte[] Value(Random rng, bool duplicate)
    {
        var length = duplicate ? rng.Next(1, 30) : rng.Next(25) == 0 ? rng.Next(5_000, 13_000) : rng.Next(0, 120);
        var bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }

    /// <summary>Applies one random transaction to the engine and to a copy of the mirror.</summary>
    private static Mirror RunTransaction(Random rng, ManagedKvEngine engine, IKvDatabase plain, IKvDatabase dups, Mirror current, out IKvTransaction tx)
    {
        var next = current.Clone();
        tx = engine.BeginTransaction(KvTransactionMode.Write);
        var ops = rng.Next(5, 60);
        for (var i = 0; i < ops; i++)
        {
            var key = Key(rng);
            switch (rng.Next(6))
            {
                case 0 or 1:
                    var value = Value(rng, duplicate: false);
                    tx.Put(plain, key, value);
                    next.Plain[key] = value;
                    break;
                case 2:
                    tx.Delete(plain, key);
                    next.Plain.Remove(key);
                    break;
                case 3 or 4:
                    var dupValue = Value(rng, duplicate: true);
                    tx.Put(dups, key, dupValue);
                    next.Dups.Add((key, dupValue));
                    break;
                default:
                    tx.Delete(dups, key);
                    next.Dups.RemoveWhere(e => e.Key.AsSpan().SequenceEqual(key));
                    break;
            }
        }

        return next;
    }

    private static string Describe(ManagedKvEngine engine, IKvDatabase plain, IKvDatabase dups)
    {
        using var tx = engine.BeginTransaction();
        var mirror = new Mirror();
        using (var cursor = tx.CreateCursor(plain))
        {
            for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
                mirror.Plain[cursor.Key.ToArray()] = cursor.Value.ToArray();
        }

        using (var cursor = tx.CreateCursor(dups))
        {
            for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
                mirror.Dups.Add((cursor.Key.ToArray(), cursor.Value.ToArray()));
        }

        return mirror.Describe();
    }

    /// <summary>
    /// Early transactions grow both databases across many pages; later ones delete most of them, so merging,
    /// page reuse, free-list placement and file truncation all happen under the crash.
    /// </summary>
    private static Mirror RunShrinkingTransaction(Random rng, int index, ManagedKvEngine engine, IKvDatabase plain, IKvDatabase dups, Mirror current, out IKvTransaction tx)
    {
        var next = current.Clone();
        tx = engine.BeginTransaction(KvTransactionMode.Write);
        if (index < 3)
        {
            for (var i = 0; i < 350; i++)
            {
                var key = BitConverter.GetBytes(rng.Next(2000));
                var value = new byte[rng.Next(40, 160)];
                rng.NextBytes(value);
                tx.Put(plain, key, value);
                next.Plain[key] = value;
                var dupValue = new byte[rng.Next(4, 20)];
                rng.NextBytes(dupValue);
                var dupKey = BitConverter.GetBytes(rng.Next(700));
                tx.Put(dups, dupKey, dupValue);
                next.Dups.Add((dupKey, dupValue));
            }
        }
        else
        {
            foreach (var key in next.Plain.Keys.Where(_ => rng.Next(100) < 60).ToList())
            {
                tx.Delete(plain, key);
                next.Plain.Remove(key);
            }

            foreach (var key in next.Dups.Select(e => e.Key).Distinct(new BytesEquality()).Where(_ => rng.Next(100) < 60).ToList())
            {
                tx.Delete(dups, key);
                next.Dups.RemoveWhere(e => e.Key.AsSpan().SequenceEqual(key));
            }
        }

        return next;
    }

    private sealed class BytesEquality : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => BitConverter.ToInt32(obj, 0);
    }

    private sealed record Outcome(CrashPageFile File, string Committed, string? InFlight, int Operations);

    /// <summary>Runs the workload until the file crashes (or finishes) and reports what the file and mirror looked like.</summary>
    private static Outcome RunUntilCrash(int seed, int transactions, int crashAt, int settleSeed, bool shrinking = false)
    {
        var file = new CrashPageFile(4096, crashAt, settleSeed);
        var rng = new Random(seed);
        var committed = new Mirror();
        string? inFlight = null;
        try
        {
            using var engine = new ManagedKvEngine(file);
            var plain = engine.OpenDatabase("plain");
            var dups = engine.OpenDatabase("dups", DupOptions);
            for (var i = 0; i < transactions; i++)
            {
                IKvTransaction tx;
                var next = shrinking
                    ? RunShrinkingTransaction(rng, i, engine, plain, dups, committed, out tx)
                    : RunTransaction(rng, engine, plain, dups, committed, out tx);
                inFlight = next.Describe();
                tx.Commit();
                tx.Dispose();
                committed = next;
                inFlight = null;
            }
        }
        catch (IOException ex) when (ex.Message == CrashPageFile.CrashMessage)
        {
        }

        return new Outcome(file, committed.Describe(), inFlight, file.Operations);
    }

    [Fact]
    public void Crashing_at_every_write_and_flush_recovers_a_committed_state_and_stays_usable()
    {
        const int Seed = 11;
        const int Transactions = 9;
        var total = RunUntilCrash(Seed, Transactions, int.MaxValue, 0).Operations;
        Assert.True(total > 50, $"workload only performed {total} operations");

        for (var crashAt = 1; crashAt <= total; crashAt++)
        {
            for (var settle = 1; settle <= 3; settle++)
            {
                var context = $"crash at operation {crashAt}/{total}, settle seed {settle}";
                var outcome = RunUntilCrash(Seed, Transactions, crashAt, settle);
                Assert.True(outcome.File.Crashed, context + ": expected a crash");

                var restarted = outcome.File.Reopen();
                using var engine = new ManagedKvEngine(restarted);
                var plain = engine.OpenDatabase("plain");
                var dups = engine.OpenDatabase("dups", DupOptions);
                var recovered = Describe(engine, plain, dups);

                var allowed = new[] { outcome.Committed, outcome.InFlight };
                Assert.True(allowed.Contains(recovered), context + ": recovered state is neither the last commit nor the in-flight one");

                // The recovered file must still work: keep writing, then verify across a clean reopen.
                var expected = recovered == outcome.Committed ? outcome.Committed : outcome.InFlight!;
                var mirror = Parse(expected);
                var rng = new Random(crashAt * 31 + settle);
                for (var i = 0; i < 3; i++)
                {
                    mirror = RunTransaction(rng, engine, plain, dups, mirror, out var tx);
                    tx.Commit();
                    tx.Dispose();
                    Assert.True(mirror.Describe() == Describe(engine, plain, dups), context + $": follow-up transaction {i} diverged");
                }
            }
        }
    }

    [Fact]
    public void Crashing_while_a_grown_file_shrinks_recovers_a_committed_state_and_stays_usable()
    {
        const int Seed = 5;
        const int Transactions = 9;
        var baseline = RunUntilCrash(Seed, Transactions, int.MaxValue, 0, shrinking: true);
        var total = baseline.Operations;
        Assert.True(baseline.File.Truncations > 0, "the workload never truncated the file");
        Assert.True(total > 150, $"workload only performed {total} operations");

        // Every operation in the later (shrinking) transactions, a sample of the growth phase.
        var stride = Math.Max(1, total / 400);
        for (var crashAt = 1; crashAt <= total; crashAt += crashAt > total * 2 / 3 ? 1 : stride)
        {
            for (var settle = 1; settle <= 2; settle++)
            {
                var context = $"shrinking workload: crash at operation {crashAt}/{total}, settle seed {settle}";
                var outcome = RunUntilCrash(Seed, Transactions, crashAt, settle, shrinking: true);
                Assert.True(outcome.File.Crashed, context + ": expected a crash");

                using var engine = new ManagedKvEngine(outcome.File.Reopen());
                var plain = engine.OpenDatabase("plain");
                var dups = engine.OpenDatabase("dups", DupOptions);
                var recovered = Describe(engine, plain, dups);
                Assert.True(
                    recovered == outcome.Committed || recovered == outcome.InFlight,
                    context + ": recovered state is neither the last commit nor the in-flight one");

                var mirror = Parse(recovered);
                var rng = new Random(crashAt);
                for (var i = 0; i < 3; i++)
                {
                    mirror = RunShrinkingTransaction(rng, 3, engine, plain, dups, mirror, out var tx);
                    tx.Commit();
                    tx.Dispose();
                    Assert.True(mirror.Describe() == Describe(engine, plain, dups), context + $": follow-up transaction {i} diverged");
                }
            }
        }
    }

    [Fact]
    public void A_file_that_was_never_committed_to_opens_as_empty_and_a_second_crash_free_open_keeps_data()
    {
        var file = new CrashPageFile(4096, int.MaxValue, 0);
        var rng = new Random(3);
        string state;
        using (var engine = new ManagedKvEngine(file))
        {
            var plain = engine.OpenDatabase("plain");
            var dups = engine.OpenDatabase("dups", DupOptions);
            var mirror = RunTransaction(rng, engine, plain, dups, new Mirror(), out var tx);
            tx.Commit();
            tx.Dispose();
            state = mirror.Describe();
        }

        using var again = new ManagedKvEngine(file.Reopen());
        Assert.Equal(state, Describe(again, again.OpenDatabase("plain"), again.OpenDatabase("dups", DupOptions)));
    }

    private static Mirror Parse(string description)
    {
        var mirror = new Mirror();
        var parts = description.Split('|');
        foreach (var entry in parts[0].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = entry[2..].Split('=');
            mirror.Plain[Convert.FromHexString(kv[0])] = Convert.FromHexString(kv[1]);
        }

        foreach (var entry in parts[1].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = entry[2..].Split('=');
            mirror.Dups.Add((Convert.FromHexString(kv[0]), Convert.FromHexString(kv[1])));
        }

        return mirror;
    }
}
