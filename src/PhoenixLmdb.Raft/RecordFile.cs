using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace PhoenixLmdb.Raft;

/// <summary>
/// An append-only file of CRC-framed records: <c>[u32 length][u32 crc32(payload)][payload]</c>.
/// </summary>
/// <remarks>
/// A crash mid-append leaves a torn record at the tail. <see cref="Open"/> distinguishes that from
/// real corruption: a bad record that reaches end-of-file is a torn tail and is cut off; a bad
/// record with more data after it is corruption and throws, because silently dropping it would
/// discard records the node had already acknowledged.
/// </remarks>
internal sealed class RecordFile : IDisposable
{
    public const int HeaderSize = 8;
    public const int MaxPayload = 64 * 1024 * 1024;

    private readonly SafeFileHandle _handle;
    private long _length;

    private RecordFile(SafeFileHandle handle, long length)
    {
        _handle = handle;
        _length = length;
    }

    public long Length => _length;

    /// <summary>Opens or creates the file, reporting each valid record to <paramref name="visit"/>.</summary>
    public static RecordFile Open(string path, Action<long, ReadOnlySpan<byte>> visit)
    {
        var handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.None);
        try
        {
            var size = RandomAccess.GetLength(handle);
            var file = new RecordFile(handle, size);
            file.Recover(visit);
            return file;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void Recover(Action<long, ReadOnlySpan<byte>> visit)
    {
        var size = _length;
        var offset = 0L;
        var header = new byte[HeaderSize];
        var payload = new byte[256];

        while (offset < size)
        {
            if (size - offset < HeaderSize)
            {
                CutTail(offset);
                return;
            }

            ReadExactly(header, offset);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            var end = offset + HeaderSize + (long)length;

            if (length > MaxPayload || end > size)
            {
                // A length that runs past EOF is how a torn write looks. An impossible length
                // with the file continuing is not something a torn write can produce.
                if (length <= MaxPayload)
                {
                    CutTail(offset);
                    return;
                }

                throw new InvalidDataException($"Record at offset {offset} has an invalid length {length}.");
            }

            if (payload.Length < length)
                payload = new byte[Math.Max(length, payload.Length * 2)];

            ReadExactly(payload.AsSpan(0, (int)length), offset + HeaderSize);
            if (Crc32.Compute(payload.AsSpan(0, (int)length)) != crc)
            {
                if (end == size)
                {
                    CutTail(offset);
                    return;
                }

                throw new InvalidDataException(
                    $"Record at offset {offset} fails its checksum and is followed by more data; the file is corrupt.");
            }

            visit(offset, payload.AsSpan(0, (int)length));
            offset = end;
        }
    }

    private void CutTail(long offset)
    {
        RandomAccess.SetLength(_handle, offset);
        RandomAccess.FlushToDisk(_handle);
        _length = offset;
    }

    /// <summary>Appends a record without flushing and returns its offset.</summary>
    public long Append(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentException($"Record is {payload.Length} bytes; the maximum is {MaxPayload}.", nameof(payload));

        var buffer = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), Crc32.Compute(payload));
        payload.CopyTo(buffer.AsSpan(HeaderSize));

        var offset = _length;
        try
        {
            RandomAccess.Write(_handle, buffer, offset);
        }
        catch
        {
            TryRestoreLength(offset);
            throw;
        }

        _length = offset + buffer.Length;
        return offset;
    }

    /// <summary>Reads the payload of the record at <paramref name="offset"/>.</summary>
    public byte[] Read(long offset)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        ReadExactly(header, offset);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (length > MaxPayload || offset + HeaderSize + length > _length)
            throw new InvalidDataException($"Record at offset {offset} has an invalid length {length}.");

        var payload = new byte[length];
        ReadExactly(payload, offset + HeaderSize);
        if (Crc32.Compute(payload) != crc)
            throw new InvalidDataException($"Record at offset {offset} fails its checksum.");
        return payload;
    }

    public void Flush() => RandomAccess.FlushToDisk(_handle);

    /// <summary>Discards everything from <paramref name="length"/> onward and makes that durable.</summary>
    public void TruncateTo(long length)
    {
        RandomAccess.SetLength(_handle, length);
        RandomAccess.FlushToDisk(_handle);
        _length = length;
    }

    public void Dispose() => _handle.Dispose();

    private void TryRestoreLength(long length)
    {
        try
        {
            RandomAccess.SetLength(_handle, length);
        }
        catch (IOException)
        {
        }
    }

    private void ReadExactly(Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            var read = RandomAccess.Read(_handle, buffer, offset);
            if (read == 0)
                throw new EndOfStreamException($"Unexpected end of file at offset {offset}.");
            buffer = buffer[read..];
            offset += read;
        }
    }
}

internal static class Crc32
{
    private static readonly uint[] Table = Build();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }

        return table;
    }
}
