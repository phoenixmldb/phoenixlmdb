using System.Buffers.Binary;
using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Engine;

/// <summary>Pages that no committed state uses any more, grouped by the transaction that released them.</summary>
internal sealed class FreeEntry(long txnId, List<long> pages)
{
    /// <summary>Readers whose snapshot is older than this may still see the pages. Zero means free for everyone.</summary>
    public long TxnId { get; } = txnId;

    public List<long> Pages { get; } = pages;

    public static int SerializedSize(IReadOnlyList<FreeEntry> entries) =>
        sizeof(int) + entries.Sum(e => sizeof(long) + sizeof(int) + (sizeof(long) * e.Pages.Count));

    public static byte[] Serialize(IReadOnlyList<FreeEntry> entries)
    {
        var size = SerializedSize(entries);
        var bytes = new byte[size];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, entries.Count);
        var offset = sizeof(int);
        foreach (var entry in entries)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[offset..], entry.TxnId);
            BinaryPrimitives.WriteInt32LittleEndian(span[(offset + 8)..], entry.Pages.Count);
            offset += 12;
            foreach (var page in entry.Pages)
            {
                BinaryPrimitives.WriteInt64LittleEndian(span[offset..], page);
                offset += sizeof(long);
            }
        }

        return bytes;
    }

    public static List<FreeEntry> Deserialize(ReadOnlySpan<byte> bytes)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        var offset = sizeof(int);
        var entries = new List<FreeEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var txn = BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
            var pageCount = BinaryPrimitives.ReadInt32LittleEndian(bytes[(offset + 8)..]);
            offset += 12;
            var pages = new List<long>(pageCount);
            for (var j = 0; j < pageCount; j++, offset += sizeof(long))
                pages.Add(BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]));
            entries.Add(new FreeEntry(txn, pages));
        }

        return entries;
    }
}
