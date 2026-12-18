using System.IO.Hashing;
using PhoenixLmdb;
using PhoenixLmdb.Engine;

// Helper process for cross-process tests. Talks to the test over stdin/stdout, one line per message.
//   writer <path>  : tries to open the file for writing, prints OPENED or INUSE, then waits for "exit".
//   reader <path>  : opens read-only, pins a snapshot and prints READY <count> <checksum>. Commands:
//                    "verify"  -> SAME or DIFF <count> <checksum> for the pinned snapshot
//                    "refresh" -> ends the snapshot, starts a new one, prints READY <count> <checksum>
//                    "exit"
static string Checksum(IKvTransaction tx, IKvDatabase db, out int count)
{
    var hash = new Crc32();
    count = 0;
    using var cursor = tx.CreateCursor(db);
    for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
    {
        hash.Append(cursor.Key);
        hash.Append(cursor.Value);
        count++;
    }

    return Convert.ToHexString(hash.GetCurrentHash());
}

var mode = args[0];
var path = args[1];
try
{
    if (mode == "writer")
    {
        try
        {
            using var engine = ManagedKvEngine.Open(path);
            Console.WriteLine("OPENED");
            Console.ReadLine();
        }
        catch (KvDatabaseInUseException)
        {
            Console.WriteLine("INUSE");
        }

        return 0;
    }

    using var reader = ManagedKvEngine.OpenReadOnly(path, cachePages: 4);
    var db = reader.OpenDatabase("d");
    var tx = reader.BeginTransaction();
    var expected = Checksum(tx, db, out var expectedCount);
    Console.WriteLine($"READY {expectedCount} {expected}");
    while (Console.ReadLine() is { } line)
    {
        switch (line)
        {
            case "verify":
                var now = Checksum(tx, db, out var count);
                Console.WriteLine(now == expected && count == expectedCount ? "SAME" : $"DIFF {count} {now}");
                break;
            case "refresh":
                tx.Dispose();
                tx = reader.BeginTransaction();
                expected = Checksum(tx, db, out expectedCount);
                Console.WriteLine($"READY {expectedCount} {expected}");
                break;
            case "exit":
                tx.Dispose();
                return 0;
        }
    }

    tx.Dispose();
    return 0;
}
catch (Exception ex)
{
    Console.WriteLine($"ERROR {ex.GetType().Name}: {ex.Message}");
    return 1;
}
