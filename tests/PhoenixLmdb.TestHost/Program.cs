using System.IO.Hashing;
using PhoenixLmdb;
using PhoenixLmdb.Engine;

// Helper process for cross-process tests. Talks to the test over stdin/stdout, one line per message.
//   writer <path>  : tries to open the file for writing, prints OPENED or INUSE, then waits for "exit".
//   reader <path>  : opens read-only, pins a snapshot and prints READY <count> <checksum>. Commands:
//                    "verify"  -> SAME or DIFF <count> <checksum> for the pinned snapshot
//                    "refresh" -> ends the snapshot, starts a new one, prints READY <count> <checksum>
//                    "exit"
//   stress <path> <ms> : opens read-only and, for <ms> milliseconds, repeatedly pins a snapshot and checks that it is
//                    internally consistent (every row carries the generation named by the "~gen" key and the row count
//                    equals "~count"), holding some snapshots open so the writer must not recycle their pages.
//                    Prints OK <snapshots> or ERROR ...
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

static long CheckGeneration(IKvTransaction tx, IKvDatabase db)
{
    long generation = -1, declared = -1, rows = 0;
    var seen = new List<string>();
    using var cursor = tx.CreateCursor(db);
    for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
    {
        var key = System.Text.Encoding.ASCII.GetString(cursor.Key);
        var value = System.Text.Encoding.ASCII.GetString(cursor.Value);
        if (key == "~gen")
            generation = long.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        else if (key == "~count")
            declared = long.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        else
        {
            if (key != $"r{rows:D6}")
                throw new InvalidDataException($"row {rows} has key {key}");
            seen.Add(value.Split(':')[0]);
            rows++;
        }
    }

    if (rows != declared)
        throw new InvalidDataException($"found {rows} rows but ~count says {declared}");
    foreach (var g in seen)
    {
        if (long.Parse(g, System.Globalization.CultureInfo.InvariantCulture) != generation)
            throw new InvalidDataException($"row from generation {g} in snapshot {generation}");
    }

    return generation;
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

    if (mode == "stress")
    {
        using var stressed = ManagedKvEngine.OpenReadOnly(path, cachePages: 8);
        var table = stressed.OpenDatabase("d");
        var until = Environment.TickCount64 + long.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
        var rng = new Random(Environment.ProcessId);
        var snapshots = 0;
        while (Environment.TickCount64 < until)
        {
            using var snap = stressed.BeginTransaction();
            var first = CheckGeneration(snap, table);
            if (rng.Next(3) == 0)
            {
                Thread.Sleep(rng.Next(1, 40));
                var again = CheckGeneration(snap, table);
                if (again != first)
                    throw new InvalidDataException($"snapshot changed from generation {first} to {again}");
            }

            snapshots++;
        }

        Console.WriteLine($"OK {snapshots}");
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
