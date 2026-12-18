using System.Buffers.Binary;
using System.Diagnostics;
using PhoenixLmdb;
using PhoenixLmdb.Engine;

// Exercises the engine end to end. Under NativeAOT this proves nothing depends on reflection or
// runtime code generation; under the JIT it is a quick sanity run with timings.
const int Count = 50_000;

var failures = 0;
void Check(bool condition, string what)
{
    if (!condition)
    {
        failures++;
        Console.WriteLine($"FAIL: {what}");
    }
}

static byte[] Key(int i)
{
    var key = new byte[8];
    BinaryPrimitives.WriteUInt64BigEndian(key, (ulong)((uint)i * 2654435761u));
    return key;
}

static byte[] Value(int i)
{
    var value = new byte[100];
    BinaryPrimitives.WriteInt32LittleEndian(value, i);
    for (var j = 4; j < value.Length; j++)
        value[j] = (byte)(i + j);
    return value;
}

var dir = Path.Combine(Path.GetTempPath(), "plmdb-aot-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var path = Path.Combine(dir, "smoke.plmdb");
var watch = Stopwatch.StartNew();

void Lap(string what)
{
    Console.WriteLine($"{what,-38} {watch.Elapsed.TotalMilliseconds,8:F1} ms");
    watch.Restart();
}

try
{
    Console.WriteLine($"runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, dynamic code: {System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");

    using (var engine = ManagedKvEngine.Open(path))
    {
        var plain = engine.OpenDatabase("plain");
        var dups = engine.OpenDatabase("dups", new KvDatabaseOptions { AllowDuplicates = true });
        Lap("open + create databases");

        using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
        {
            for (var i = 0; i < Count; i++)
            {
                tx.Put(plain, Key(i), Value(i));
                tx.Put(dups, Key(i % 1000), Value(i));
            }

            tx.Commit();
        }

        Lap($"insert {Count} + {Count} dup values, commit");

        using (var tx = engine.BeginTransaction())
        {
            for (var i = 0; i < Count; i++)
            {
                Check(tx.TryGet(plain, Key(i), out var value) && value.SequenceEqual(Value(i)), $"get {i}");
            }

            Lap($"{Count} point gets");

            var seen = 0;
            byte[]? previous = null;
            using var cursor = tx.CreateCursor(plain);
            for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
            {
                var key = cursor.Key.ToArray();
                Check(previous is null || previous.AsSpan().SequenceCompareTo(key) < 0, "scan order");
                previous = key;
                seen++;
            }

            Check(seen == Count, $"scan saw {seen}");

            var duplicates = 0;
            using var dupCursor = tx.CreateCursor(dups);
            Check(dupCursor.SetKey(Key(7)), "dup SetKey");
            do
            {
                duplicates++;
            }
            while (dupCursor.MoveNextDuplicate());

            Check(duplicates == Count / 1000, $"dup count {duplicates}");
            Lap("ordered scan + duplicate walk");
        }

        // A reader that began before a later commit must keep seeing the old state.
        using (var reader = engine.BeginTransaction())
        {
            using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
            {
                for (var i = 0; i < Count; i += 2)
                    tx.Delete(plain, Key(i));
                for (var i = 1; i < Count; i += 2)
                    tx.Put(plain, Key(i), Value(i + 1));
                tx.Commit();
            }

            Check(reader.TryGet(plain, Key(0), out _), "snapshot still sees deleted key");
            Check(reader.TryGet(plain, Key(1), out var old) && old.SequenceEqual(Value(1)), "snapshot sees old value");
        }

        Lap("delete + overwrite with a live snapshot");

        var errors = 0;
        var threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
        {
            try
            {
                for (var round = 0; round < 20; round++)
                {
                    using var tx = engine.BeginTransaction();
                    for (var i = 1; i < Count; i += 2 * 97)
                    {
                        if (!tx.TryGet(plain, Key(i), out var value) || !value.SequenceEqual(Value(i + 1)))
                            Interlocked.Increment(ref errors);
                    }
                }
            }
            catch
            {
                Interlocked.Increment(ref errors);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Check(errors == 0, $"concurrent readers had {errors} errors");
        Lap("4 concurrent reader threads");

        try
        {
            using var second = ManagedKvEngine.Open(path);
            Check(false, "second open in the same process should be refused");
        }
        catch (KvDatabaseInUseException)
        {
        }

        for (var i = 0; i < 20; i++)
        {
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            tx.Put(plain, Key(i), Value(i));
            tx.Commit();
        }

        Lap("20 durable single-put commits");
    }

    using (var engine = ManagedKvEngine.Open(path))
    {
        var plain = engine.OpenDatabase("plain");
        using var tx = engine.BeginTransaction();
        Check(tx.TryGet(plain, Key(3), out var value) && value.SequenceEqual(Value(3)), "value survives reopen");
        Check(tx.TryGet(plain, Key(0), out var restored) && restored.SequenceEqual(Value(0)), "committed put survives reopen");
        Lap("reopen + verify");
    }

    using (var engine = ManagedKvEngine.OpenReadOnly(path))
    {
        var plain = engine.OpenDatabase("plain");
        using var tx = engine.BeginTransaction();
        Check(tx.TryGet(plain, Key(3), out _), "read-only open reads");
        Lap("read-only open + get");
    }
}
catch (Exception ex)
{
    failures++;
    Console.WriteLine($"FAIL: {ex}");
}
finally
{
    try
    {
        Directory.Delete(dir, recursive: true);
    }
    catch (IOException)
    {
    }
}

Console.WriteLine(failures == 0 ? "OK" : $"{failures} FAILURES");
return failures == 0 ? 0 : 1;
