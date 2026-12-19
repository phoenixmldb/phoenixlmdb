using PhoenixLmdb;
using PhoenixLmdb.Conformance.Engines;
using PhoenixLmdb.Engine;

internal static class Shared
{
    public static IKvEngine Open(string mode, string dir) => mode == "lightning"
        ? new LightningKvEngine(dir, noSync: false, mapSize: 1L * 1024 * 1024 * 1024)
        : ManagedKvEngine.Open(Path.Combine(dir, "data.plmdb"));

    // Bytes 8..15 hold the sequence number, so a scan can recover it from the key.
    public static byte[] Key(long i)
    {
        var key = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(key, (long)((ulong)i * 0x9E3779B97F4A7C15UL >> 1));
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(key.AsSpan(8), i);
        return key;
    }

    public static long SeqOf(ReadOnlySpan<byte> key) => System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(key[8..]);

    public static byte[] Value(long i)
    {
        var value = new byte[100];
        new Random((int)i).NextBytes(value);
        return value;
    }
}
