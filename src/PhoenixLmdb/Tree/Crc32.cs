namespace PhoenixLmdb.Tree;

internal static class Crc32
{
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        return System.IO.Hashing.Crc32.HashToUInt32(data);
    }
}
