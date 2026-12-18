using BenchmarkDotNet.Attributes;

namespace PhoenixLmdb.Benchmarks;

/// <summary>Read workloads over a preloaded 100k-key database.</summary>
[MemoryDiagnoser]
public class ReadBenchmarks
{
    private byte[][] _keys = null!;
    private string _dir = null!;
    private IKvEngine _engine = null!;
    private IKvDatabase _plain = null!;
    private IKvDatabase _dups = null!;

    [Params(EngineKind.Managed, EngineKind.Lightning)]
    public EngineKind Engine { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _keys = [.. Enumerable.Range(0, Workload.KeyCount).Select(i => Workload.Key(i))];
        _dir = Workload.NewDirectory();
        _engine = Workload.Open(Engine, _dir);
        _plain = _engine.OpenDatabase("plain");
        _dups = _engine.OpenDatabase("dups", new KvDatabaseOptions { AllowDuplicates = true });

        using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
        for (int i = 0; i < _keys.Length; i++)
        {
            txn.Put(_plain, _keys[i], Workload.Value(i));
            txn.Put(_dups, _keys[i % 10_000], Workload.Value(i).AsSpan(0, 32));
        }

        txn.Commit();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _engine.Dispose();
        Workload.DeleteDirectory(_dir);
    }

    [Benchmark(Description = "100k point gets, one read txn")]
    public long PointGets()
    {
        long total = 0;
        using var txn = _engine.BeginTransaction();
        foreach (byte[] key in _keys)
        {
            if (txn.TryGet(_plain, key, out var value))
                total += value.Length;
        }

        return total;
    }

    [Benchmark(Description = "100k read txns, 1 get each")]
    public long PointGetsOwnTransaction()
    {
        long total = 0;
        for (int i = 0; i < Workload.KeyCount; i++)
        {
            using var txn = _engine.BeginTransaction();
            if (txn.TryGet(_plain, _keys[i], out var value))
                total += value.Length;
        }

        return total;
    }

    [Benchmark(Description = "Full forward scan of 100k keys")]
    public long Scan()
    {
        long total = 0;
        using var txn = _engine.BeginTransaction();
        using var cursor = txn.CreateCursor(_plain);
        while (cursor.MoveNext())
            total += cursor.Value.Length;
        return total;
    }

    [Benchmark(Description = "Scan dup db (100k pairs) via cursor")]
    public long DuplicateScan()
    {
        long total = 0;
        using var txn = _engine.BeginTransaction();
        using var cursor = txn.CreateCursor(_dups);
        while (cursor.MoveNext())
            total += cursor.Value.Length;
        return total;
    }

    [Benchmark(Description = "10k range seeks + 10 steps each")]
    public long RangeSeeks()
    {
        long total = 0;
        using var txn = _engine.BeginTransaction();
        using var cursor = txn.CreateCursor(_plain);
        for (int i = 0; i < 10_000; i++)
        {
            if (!cursor.SetRange(_keys[i * 7 % _keys.Length]))
                continue;
            for (int step = 0; step < 10 && cursor.MoveNext(); step++)
                total += cursor.Value.Length;
        }

        return total;
    }

    [Benchmark(Description = "4 threads x 25k point gets")]
    public long ConcurrentReaders()
    {
        long total = 0;
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, t =>
        {
            long local = 0;
            using var txn = _engine.BeginTransaction();
            for (int i = t * 25_000; i < (t + 1) * 25_000; i++)
            {
                if (txn.TryGet(_plain, _keys[i], out var value))
                    local += value.Length;
            }

            Interlocked.Add(ref total, local);
        });
        return total;
    }
}
