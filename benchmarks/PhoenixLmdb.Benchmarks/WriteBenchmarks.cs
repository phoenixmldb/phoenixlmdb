using BenchmarkDotNet.Attributes;

namespace PhoenixLmdb.Benchmarks;

/// <summary>Write workloads on a fresh, empty database each iteration.</summary>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 1, iterationCount: 5, invocationCount: 1)]
public class WriteBenchmarks
{
    private const int SmallCommits = 200;
    private const int DupKeys = 10_000;
    private const int DupsPerKey = 10;

    private byte[][] _keys = null!;
    private byte[][] _values = null!;
    private string _dir = null!;
    private IKvEngine _engine = null!;
    private IKvDatabase _plain = null!;
    private IKvDatabase _dups = null!;

    [Params(EngineKind.Managed, EngineKind.Lightning)]
    public EngineKind Engine { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _keys = [.. Enumerable.Range(0, Workload.KeyCount).Select(i => Workload.Key(i))];
        _values = [.. Enumerable.Range(0, Workload.KeyCount).Select(i => Workload.Value(i))];
    }

    [IterationSetup]
    public void IterationSetup()
    {
        _dir = Workload.NewDirectory();
        _engine = Workload.Open(Engine, _dir);
        _plain = _engine.OpenDatabase("plain");
        _dups = _engine.OpenDatabase("dups", new KvDatabaseOptions { AllowDuplicates = true });
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        _engine.Dispose();
        Workload.DeleteDirectory(_dir);
    }

    [Benchmark(Description = "100k random puts, one transaction")]
    public void BulkInsertRandom()
    {
        using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
        for (int i = 0; i < _keys.Length; i++)
            txn.Put(_plain, _keys[i], _values[i]);
        txn.Commit();
    }

    [Benchmark(Description = "100k sequential puts, one transaction")]
    public void BulkInsertSequential()
    {
        var sorted = new byte[_keys.Length][];
        for (int i = 0; i < sorted.Length; i++)
            sorted[i] = Workload.Key(i, shuffled: false);

        using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
        for (int i = 0; i < sorted.Length; i++)
            txn.Put(_plain, sorted[i], _values[i]);
        txn.Commit();
    }

    [Benchmark(Description = "200 durable commits of 1 put")]
    public void SmallCommitsDurable()
    {
        for (int i = 0; i < SmallCommits; i++)
        {
            using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
            txn.Put(_plain, _keys[i], _values[i]);
            txn.Commit();
        }
    }

    [Benchmark(Description = "100k puts into dup db (10k keys x 10)")]
    public void DuplicateInsert()
    {
        using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
        for (int i = 0; i < DupKeys * DupsPerKey; i++)
        {
            byte[] key = _keys[i % DupKeys];
            txn.Put(_dups, key, _values[i].AsSpan(0, 32));
        }

        txn.Commit();
    }

    [Benchmark(Description = "Overwrite 100k keys x3 commits, then file size")]
    public long OverwriteChurn()
    {
        for (int round = 0; round < 3; round++)
        {
            using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
            for (int i = 0; i < _keys.Length; i++)
                txn.Put(_plain, _keys[i], _values[(i + round) % _values.Length]);
            txn.Commit();
        }

        return Directory.EnumerateFiles(_dir).Sum(f => new FileInfo(f).Length);
    }

    [Benchmark(Description = "Churn 100k x3, then 200 durable commits of 1 put")]
    public void SmallCommitsAfterChurn()
    {
        for (int round = 0; round < 3; round++)
        {
            using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
            for (int i = 0; i < _keys.Length; i++)
                txn.Put(_plain, _keys[i], _values[(i + round) % _values.Length]);
            txn.Commit();
        }

        for (int i = 0; i < SmallCommits; i++)
        {
            using var txn = _engine.BeginTransaction(KvTransactionMode.Write);
            txn.Put(_plain, _keys[i], _values[i + 1]);
            txn.Commit();
        }
    }
}
