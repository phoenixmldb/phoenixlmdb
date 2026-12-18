using System.Text;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Tests;

/// <summary>Deleting most keys must give pages back (sparse pages merge) without losing or reordering anything.</summary>
public sealed class PageMergeTests
{
    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scattered_deletes_merge_sparse_pages_and_match_a_model(bool duplicates)
    {
        using var engine = ManagedKvEngine.OpenInMemory();
        var db = engine.OpenDatabase("d", new KvDatabaseOptions { AllowDuplicates = duplicates });
        var model = new SortedSet<string>(StringComparer.Ordinal);
        var random = new Random(11);
        const int Keys = 12_000;

        using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
        {
            for (var i = 0; i < Keys; i++)
            {
                var key = $"k{random.Next(Keys * 4):D7}";
                var value = $"v{i:D6}" + new string('x', random.Next(0, 60));
                tx.Put(db, B(key), B(value));
                if (!duplicates)
                    model.RemoveWhere(e => e.StartsWith(key + "\0", StringComparison.Ordinal));
                model.Add(key + "\0" + value);
            }

            tx.Commit();
        }

        var leavesBefore = engine.GetStatistics().LeafPages;

        // Several commits so merges also happen on pages copied from earlier transactions.
        var keysLeft = model.Select(e => e.Split('\0')[0]).Distinct().OrderBy(_ => random.Next()).ToList();
        for (var round = 0; round < 6; round++)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            foreach (var key in keysLeft.Take(keysLeft.Count * 3 / 5).ToList())
            {
                Assert.True(tx.Delete(db, B(key)));
                model.RemoveWhere(e => e.StartsWith(key + "\0", StringComparison.Ordinal));
                keysLeft.Remove(key);
            }

            tx.Commit();
            AssertMatches(engine, db, model);
        }

        var stats = engine.GetStatistics();
        Assert.Equal(model.Count, stats.Entries);
        // Without merging the leaves stay at their peak count; merged leaves track the surviving data.
        Assert.True(stats.LeafPages * 4 < leavesBefore, $"{stats.LeafPages} leaves left of {leavesBefore}");

        using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
        {
            for (var i = 0; i < 3000; i++)
            {
                var key = $"n{i:D6}";
                tx.Put(db, B(key), B("v" + i));
                model.Add(key + "\0v" + i);
            }

            tx.Commit();
        }

        AssertMatches(engine, db, model);
    }

    private static void AssertMatches(ManagedKvEngine engine, IKvDatabase db, SortedSet<string> model)
    {
        using var tx = engine.BeginTransaction();
        using var cursor = tx.CreateCursor(db);
        var expected = model.GetEnumerator();
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
        {
            Assert.True(expected.MoveNext(), "tree has more entries than the model");
            Assert.Equal(expected.Current, Encoding.ASCII.GetString(cursor.Key) + "\0" + Encoding.ASCII.GetString(cursor.Value));
        }

        Assert.False(expected.MoveNext(), "tree has fewer entries than the model");
    }
}
