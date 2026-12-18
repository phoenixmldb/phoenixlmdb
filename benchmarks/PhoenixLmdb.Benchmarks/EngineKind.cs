using PhoenixLmdb.Conformance.Engines;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Benchmarks;

public enum EngineKind
{
    Managed,
    Lightning
}

internal static class Workload
{
    public const int KeyCount = 100_000;
    public const int ValueSize = 100;

    /// <summary>Directory for database files. Set PHOENIXLMDB_BENCH_DIR to a real disk: tmpfs makes fsync free.</summary>
    public static string NewDirectory()
    {
        string root = Environment.GetEnvironmentVariable("PHOENIXLMDB_BENCH_DIR") ?? Path.GetTempPath();
        string path = Path.Combine(root, "phoenixkv-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    // Both engines run fully durable: Lightning without NoSync, the managed engine always fsyncs.
    public static IKvEngine Open(EngineKind kind, string dir) => kind switch
    {
        EngineKind.Managed => ManagedKvEngine.Open(Path.Combine(dir, "data.plmdb")),
        _ => new LightningKvEngine(dir, noSync: false, mapSize: 2L * 1024 * 1024 * 1024)
    };

    public static void DeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Key number i as 16 big-endian bytes; <paramref name="shuffled"/> spreads keys pseudo-randomly.</summary>
    public static byte[] Key(long i, bool shuffled = true)
    {
        long v = shuffled ? (long)((ulong)i * 0x9E3779B97F4A7C15UL >> 1) : i;
        var key = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(key, v);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(key.AsSpan(8), i);
        return key;
    }

    public static byte[] Value(long i)
    {
        var value = new byte[ValueSize];
        new Random((int)i).NextBytes(value);
        return value;
    }
}
