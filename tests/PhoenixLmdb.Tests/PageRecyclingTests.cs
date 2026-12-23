using System.Text;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Tests;

public sealed class PageRecyclingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "plmdb-recycle-" + Guid.NewGuid().ToString("N"));

    public PageRecyclingTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] Bytes(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public void Pinned_reader_snapshot_survives_commits_that_recycle_cached_page_buffers()
    {
        using var engine = ManagedKvEngine.Open(Path.Combine(_dir, "data.plmdb"));
        var db = engine.OpenDatabase("d");
        const int keys = 500;

        void Fill(int round)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            for (var i = 0; i < keys; i++)
                tx.Put(db, Bytes($"k{i:D5}"), Bytes($"v{round}-{i}-" + new string('x', 60)));
            tx.Commit();
        }

        Fill(0);
        using var reader = engine.BeginTransaction(KvTransactionMode.Read);

        // Single-key commits free and recycle pages continuously once nothing older than the reader needs them.
        for (var round = 1; round <= 200; round++)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            tx.Put(db, Bytes($"k{round % keys:D5}"), Bytes($"v{round}-" + new string('y', 60)));
            tx.Commit();
        }

        for (var i = 0; i < keys; i++)
        {
            Assert.True(reader.TryGet(db, Bytes($"k{i:D5}"), out var value));
            Assert.Equal($"v0-{i}-" + new string('x', 60), Encoding.ASCII.GetString(value));
        }
    }

    [Fact]
    public void Large_values_survive_overflow_pages_built_from_recycled_buffers()
    {
        using var engine = ManagedKvEngine.Open(Path.Combine(_dir, "data.plmdb"));
        var db = engine.OpenDatabase("d");
        var rng = new Random(7);
        var expected = new Dictionary<int, byte[]>();

        // Values of several pages each, rewritten repeatedly, so overflow pages are built from recycled buffers
        // that still hold the bytes of earlier pages.
        for (var round = 0; round < 60; round++)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            var id = rng.Next(20);
            var value = new byte[rng.Next(5000, 30000)];
            rng.NextBytes(value);
            tx.Put(db, Bytes($"big{id:D3}"), value);
            tx.Commit();
            expected[id] = value;
        }

        using var read = engine.BeginTransaction(KvTransactionMode.Read);
        foreach (var (id, value) in expected)
        {
            Assert.True(read.TryGet(db, Bytes($"big{id:D3}"), out var actual));
            Assert.True(value.AsSpan().SequenceEqual(actual));
        }
    }
}
