using System.Buffers.Binary;
using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Engine;

/// <summary>
/// The commit record. Pages 0 and 1 alternate as its home, so the previous commit stays intact while
/// the next one is written; on open the valid record with the highest transaction id wins.
/// </summary>
internal readonly record struct MetaPage(long TxnId, TreeInfo Catalog, long NextPage, long FreeListHead, int FreeListLength)
{
    private const ulong Magic = 0x0031_564B_5846_4850; // format tag
    private const int Version = 1;
    private const int BodyOffset = PageFormat.HeaderSize;

    public static int SlotFor(long txnId) => (int)(txnId & 1);

    public byte[] Encode(int pageSize)
    {
        var page = new byte[pageSize];
        Encode(page);
        return page;
    }

    /// <summary>Encodes into <paramref name="page"/>, which holds exactly one page and is overwritten entirely.</summary>
    public void Encode(byte[] page)
    {
        var pageSize = page.Length;
        Array.Clear(page);
        PageFormat.WriteHeader(page, PageFormat.Meta, 0);
        var body = page.AsSpan(BodyOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(body, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(body[8..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(body[12..], pageSize);
        BinaryPrimitives.WriteInt64LittleEndian(body[16..], TxnId);
        BinaryPrimitives.WriteInt64LittleEndian(body[24..], Catalog.Root);
        BinaryPrimitives.WriteInt32LittleEndian(body[32..], Catalog.Height);
        BinaryPrimitives.WriteInt64LittleEndian(body[36..], Catalog.Count);
        BinaryPrimitives.WriteInt64LittleEndian(body[44..], NextPage);
        BinaryPrimitives.WriteInt64LittleEndian(body[52..], FreeListHead);
        BinaryPrimitives.WriteInt32LittleEndian(body[60..], FreeListLength);
        PageFormat.Seal(page);
    }

    /// <summary>Returns false for anything that is not an intact meta page for this page size.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> page, int pageSize, out MetaPage meta)
    {
        meta = default;
        if (page.Length != pageSize || PageFormat.Type(page) != PageFormat.Meta || !PageFormat.Verify(page))
            return false;

        var body = page[BodyOffset..];
        if (BinaryPrimitives.ReadUInt64LittleEndian(body) != Magic
            || BinaryPrimitives.ReadInt32LittleEndian(body[8..]) != Version
            || BinaryPrimitives.ReadInt32LittleEndian(body[12..]) != pageSize)
        {
            return false;
        }

        meta = new MetaPage(
            BinaryPrimitives.ReadInt64LittleEndian(body[16..]),
            new TreeInfo(
                BinaryPrimitives.ReadInt64LittleEndian(body[24..]),
                BinaryPrimitives.ReadInt32LittleEndian(body[32..]),
                BinaryPrimitives.ReadInt64LittleEndian(body[36..]),
                Duplicates: false),
            BinaryPrimitives.ReadInt64LittleEndian(body[44..]),
            BinaryPrimitives.ReadInt64LittleEndian(body[52..]),
            BinaryPrimitives.ReadInt32LittleEndian(body[60..]));
        return true;
    }

    /// <summary>Reads the page size recorded in a meta page of an existing file without trusting anything else in it.</summary>
    public static int? ProbePageSize(Stream file)
    {
        Span<byte> head = stackalloc byte[BodyOffset + 16];
        for (var size = PageFormat.MinPageSize; size <= PageFormat.MaxPageSize; size *= 2)
        {
            foreach (var offset in new[] { 0L, size })
            {
                if (offset >= file.Length)
                    continue;

                file.Position = offset;
                if (file.Read(head) != head.Length)
                    continue;

                var body = head[BodyOffset..];
                if (BinaryPrimitives.ReadUInt64LittleEndian(body) == Magic
                    && BinaryPrimitives.ReadInt32LittleEndian(body[12..]) == size)
                {
                    return size;
                }
            }
        }

        return null;
    }
}
