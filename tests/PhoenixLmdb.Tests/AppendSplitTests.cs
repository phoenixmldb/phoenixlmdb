using System.Text;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Tests;

/// <summary>Ascending inserts take the append-split path; the tree must stay ordered and complete across commits and deletes.</summary>
public sealed class AppendSplitTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ascending_inserts_across_commits_match_a_model(bool duplicates)
    {
        using var engine = ManagedKvEngine.OpenInMemory();
        var db = engine.OpenDatabase("d", new KvDatabaseOptions { AllowDuplicates = duplicates });
        var model = new SortedSet<string>(StringComparer.Ordinal);
        var random = new Random(7);
        var next = 0;

        for (var commit = 0; commit < 12; commit++)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            for (var i = 0; i < 1500; i++)
            {
                var key = $"k{next / (duplicates ? 3 : 1):D7}";
                var value = $"v{next++:D7}" + new string('x', random.Next(0, 90));
                tx.Put(db, Encoding.ASCII.GetBytes(key), Encoding.ASCII.GetBytes(value));
                model.Add(key + "\0" + value);
            }

            // Deleting and re-appending near the end exercises splits next to underfull pages.
            foreach (var key in model.Reverse().Take(200).Select(e => e.Split('\0')[0]).Distinct().Where(_ => random.Next(2) == 0).ToList())
            {
                Assert.True(tx.Delete(db, Encoding.ASCII.GetBytes(key)));
                model.RemoveWhere(e => e.StartsWith(key + "\0", StringComparison.Ordinal));
            }

            tx.Commit();
        }

        using var read = engine.BeginTransaction(KvTransactionMode.Read);
        using var cursor = read.CreateCursor(db);
        var actual = new List<string>();
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
            actual.Add(Encoding.ASCII.GetString(cursor.Key) + "\0" + Encoding.ASCII.GetString(cursor.Value));

        Assert.Equal(model.ToList(), actual);
    }
}
