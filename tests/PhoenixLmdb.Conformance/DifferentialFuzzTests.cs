using System.Globalization;
using System.Text;
using PhoenixLmdb.Conformance.Engines;

namespace PhoenixLmdb.Conformance;

/// <summary>
/// Drives identical random operation sequences against two engines and compares the observable
/// traces. A seed fully determines the sequence, so any mismatch is reproducible.
/// </summary>
public static class DifferentialFuzzer
{
    private static readonly byte[] KeyAlphabet = [0x00, 0x01, 0x61, 0x62, 0x7f, 0x80, 0xff];
    private static readonly byte[] ValueAlphabet = [0x00, 0x61, 0xff];

    public static List<string> Run(IKvEngine engine, int seed, int steps)
    {
        var rng = new Random(seed);
        var trace = new List<string>();
        var plain = engine.OpenDatabase("plain");
        var dups = engine.OpenDatabase("dups", new KvDatabaseOptions { AllowDuplicates = true });

        for (var step = 0; step < steps; step++)
        {
            var write = rng.Next(4) != 0;
            var tx = engine.BeginTransaction(write ? KvTransactionMode.Write : KvTransactionMode.Read);
            var ops = rng.Next(1, 12);
            try
            {
                for (var i = 0; i < ops; i++)
                    Op(tx, rng, write, plain, dups, trace, step);
                var commit = write && rng.Next(5) != 0;
                trace.Add(commit ? "commit" : "abort");
                if (commit)
                    tx.Commit();
                else
                    tx.Abort();
            }
            finally
            {
                tx.Dispose();
            }
        }

        foreach (var (name, db) in new[] { ("plain", plain), ("dups", dups) })
        {
            using var tx = engine.BeginTransaction();
            using var cursor = tx.CreateCursor(db);
            trace.Add("dump " + name);
            for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
                trace.Add(Show(cursor.Key) + "=" + Show(cursor.Value));
        }

        return trace;
    }

    private static void Op(IKvTransaction tx, Random rng, bool write, IKvDatabase plain, IKvDatabase dups, List<string> trace, int step)
    {
        var useDups = rng.Next(2) == 0;
        var db = useDups ? dups : plain;
        var tag = $"{step}:{(useDups ? "D" : "P")}:";
        var kind = rng.Next(write ? 9 : 4);

        switch (kind)
        {
            case 0:
            {
                var key = Key(rng, useDups);
                Record(trace, tag + "get " + Show(key), () => tx.TryGet(db, key, out var v) ? Show(v) : "-");
                break;
            }

            case 1:
            case 2:
            case 3:
                Record(trace, tag + "cursor", () => CursorWalk(tx, db, rng, useDups, write, trace, tag));
                break;
            case 4:
            case 5:
            {
                var key = Key(rng, useDups);
                var value = Value(rng, useDups);
                var options = rng.Next(4) switch
                {
                    0 => KvPutOptions.NoOverwrite,
                    1 when useDups => KvPutOptions.NoDuplicateData,
                    _ => KvPutOptions.None,
                };
                Record(trace, tag + $"put {Show(key)}={Show(value)} {options}", () => tx.Put(db, key, value, options).ToString());
                break;
            }

            case 6:
            {
                var key = Key(rng, useDups);
                Record(trace, tag + "del " + Show(key), () => tx.Delete(db, key).ToString());
                break;
            }

            default:
            {
                var key = Key(rng, useDups);
                var value = Value(rng, useDups);
                Record(trace, tag + $"put {Show(key)}={Show(value)}", () => tx.Put(db, key, value).ToString());
                break;
            }
        }
    }

    private static string CursorWalk(IKvTransaction tx, IKvDatabase db, Random rng, bool useDups, bool write, List<string> trace, string tag)
    {
        using var cursor = tx.CreateCursor(db);
        var sb = new StringBuilder();
        var moves = rng.Next(1, 10);

        // After a cursor delete in a duplicate database LMDB's own next and previous are unreliable: they skip an entry
        // or land far from the deleted one. That is an LMDB defect, not behaviour to copy, so a walk repositions
        // before it steps there. Plain databases are specified and compared.
        var justDeleted = false;
        for (var i = 0; i < moves; i++)
        {
            var move = rng.Next(write ? 9 : 8);
            if (useDups && justDeleted && move is 4 or 5 or 6)
                move = 2;
            justDeleted = move == 8 || (justDeleted && move == 7);
            string name;
            bool ok;
            switch (move)
            {
                case 0:
                    var k0 = Key(rng, useDups);
                    name = "set " + Show(k0);
                    ok = cursor.SetKey(k0);
                    break;
                case 1:
                    var k1 = Key(rng, useDups);
                    name = "range " + Show(k1);
                    ok = cursor.SetRange(k1);
                    break;
                case 2:
                    name = "first";
                    ok = cursor.MoveFirst();
                    break;
                case 3:
                    name = "last";
                    ok = cursor.MoveLast();
                    break;
                case 4:
                case 5:
                    name = "next";
                    ok = cursor.MoveNext();
                    break;
                case 6:
                    name = "prev";
                    ok = cursor.MovePrevious();
                    break;
                case 7:
                    name = "nextdup";
                    ok = cursor.MoveNextDuplicate();
                    break;
                default:
                    if (!cursor.IsPositioned)
                    {
                        sb.Append("[skip-del]");
                        continue;
                    }

                    name = "cdel";
                    ok = cursor.Delete();
                    break;
            }

            sb.Append('[').Append(name).Append(' ').Append(ok);
            sb.Append(cursor.IsPositioned ? " @" + Show(cursor.Key) + "=" + Show(cursor.Value) : " unpos");
            sb.Append(']');
        }

        return sb.ToString();
    }

    private static void Record(List<string> trace, string label, Func<string> action)
    {
        string result;
        try
        {
            result = action();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            result = "throws " + ex.GetType().Name;
        }

        trace.Add(label + " -> " + result);
    }

    private static byte[] Key(Random rng, bool useDups)
    {
        var key = new byte[rng.Next(1, useDups ? 3 : 4)];
        for (var i = 0; i < key.Length; i++)
            key[i] = KeyAlphabet[rng.Next(KeyAlphabet.Length)];
        return key;
    }

    private static byte[] Value(Random rng, bool useDups)
    {
        int length;
        if (useDups)
            length = rng.Next(0, 3);
        else
            length = rng.Next(40) == 0 ? rng.Next(2000, 9000) : rng.Next(0, 31);
        var value = new byte[length];
        for (var i = 0; i < length; i++)
            value[i] = ValueAlphabet[rng.Next(ValueAlphabet.Length)];
        return value;
    }

    private static uint Fnv(ReadOnlySpan<byte> bytes)
    {
        var hash = 2166136261u;
        foreach (var b in bytes)
            hash = (hash ^ b) * 16777619u;
        return hash;
    }

    private static string Show(ReadOnlySpan<byte> bytes) =>
        bytes.Length <= 24
            ? Convert.ToHexString(bytes)
            : $"len{bytes.Length.ToString(CultureInfo.InvariantCulture)}#{Fnv(bytes):x8}";
}

public sealed class DifferentialFuzzTests : IDisposable
{
    private const int FileBackedSeeds = 10;

    private readonly string _directory = TestDirectory.Create();

    public void Dispose() => TestDirectory.Delete(_directory);

    // Set PHOENIXLMDB_FUZZ_SEEDS for a longer soak run.
    public static TheoryData<int> Seeds() =>
        [.. Enumerable.Range(1, int.TryParse(Environment.GetEnvironmentVariable("PHOENIXLMDB_FUZZ_SEEDS"), out var n) ? n : 60)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Model_and_Lightning_produce_identical_traces(int seed)
    {
        const int Steps = 400;
        List<string> expected;
        using (var model = new ModelKvEngine())
            expected = DifferentialFuzzer.Run(model, seed, Steps);

        List<string> actual;
        using (var lightning = new LightningKvEngine(_directory))
            actual = DifferentialFuzzer.Run(lightning, seed, Steps);

        for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
        {
            if (expected[i] != actual[i])
            {
                var from = Math.Max(0, i - 3);
                Assert.Fail(
                    $"seed {seed}: first divergence at trace line {i}\n" +
                    string.Join('\n', expected.Skip(from).Take(i - from).Select(l => "  both:  " + l)) +
                    $"\n  model: {expected[i]}\n  lmdb:  {actual[i]}");
            }
        }

        Assert.Equal(expected.Count, actual.Count);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Model_and_managed_engine_produce_identical_traces(int seed)
    {
        const int Steps = 400;
        List<string> expected;
        using (var model = new ModelKvEngine())
            expected = DifferentialFuzzer.Run(model, seed, Steps);

        List<string> actual;
        // Every file commit fsyncs, which is very slow on Windows; the first seeds cover the file
        // path and the rest run on the in-memory store, which shares the tree and commit logic.
        using (var managed = seed <= FileBackedSeeds
            ? PhoenixLmdb.Engine.ManagedKvEngine.Open(Path.Combine(_directory, $"managed-{seed}.plmdb"))
            : PhoenixLmdb.Engine.ManagedKvEngine.OpenInMemory())
            actual = DifferentialFuzzer.Run(managed, seed, Steps);

        for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
        {
            if (expected[i] != actual[i])
            {
                var from = Math.Max(0, i - 3);
                Assert.Fail(
                    $"seed {seed}: first divergence at trace line {i}\n" +
                    string.Join('\n', expected.Skip(from).Take(i - from).Select(l => "  both:    " + l)) +
                    $"\n  model:   {expected[i]}\n  managed: {actual[i]}");
            }
        }

        Assert.Equal(expected.Count, actual.Count);
    }
}
