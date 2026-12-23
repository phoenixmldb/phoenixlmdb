using System.Buffers.Binary;

namespace PhoenixLmdb.Tree;

/// <summary>Values too large for a leaf are stored as a singly linked chain of overflow pages.</summary>
internal static class OverflowChain
{
    public static int ChunkSize(int pageSize) => pageSize - PageFormat.OverflowHeaderSize;

    /// <summary>Writes <paramref name="data"/> as a chain and returns the first page. <paramref name="data"/> must not be empty.</summary>
    public static long Write(int pageSize, ReadOnlySpan<byte> data, Func<long> allocate, Action<long, byte[]> write, Func<byte[]>? rent = null)
    {
        var chunk = ChunkSize(pageSize);
        var count = (data.Length + chunk - 1) / chunk;
        var numbers = new long[count];
        for (var i = 0; i < count; i++)
            numbers[i] = allocate();

        for (var i = 0; i < count; i++)
        {
            var page = rent?.Invoke() ?? new byte[pageSize];
            Array.Clear(page);
            PageFormat.WriteHeader(page, PageFormat.Overflow, 0);
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(PageFormat.HeaderSize), i + 1 < count ? numbers[i + 1] : PageFormat.NoPage);
            var start = i * chunk;
            data.Slice(start, Math.Min(chunk, data.Length - start)).CopyTo(page.AsSpan(PageFormat.OverflowHeaderSize));
            PageFormat.Seal(page);
            write(numbers[i], page);
        }

        return numbers[0];
    }

    public static byte[] Read(IPageReader pages, long head, int length)
    {
        var result = new byte[length];
        var chunk = ChunkSize(pages.PageSize);
        var offset = 0;
        for (var page = head; offset < length; offset += chunk)
        {
            if (page == PageFormat.NoPage)
                throw new InvalidDataException("Overflow chain ends early.");
            var data = pages.ReadPage(page).Span;
            if (PageFormat.Type(data) != PageFormat.Overflow)
                throw new InvalidDataException($"Page {page} is not an overflow page.");
            data.Slice(PageFormat.OverflowHeaderSize, Math.Min(chunk, length - offset)).CopyTo(result.AsSpan(offset));
            page = BinaryPrimitives.ReadInt64LittleEndian(data[PageFormat.HeaderSize..]);
        }

        return result;
    }

    /// <summary>Lists every page of a chain, following the links.</summary>
    public static List<long> Pages(IPageReader pages, long head)
    {
        var result = new List<long>();
        for (var page = head; page != PageFormat.NoPage;)
        {
            result.Add(page);
            var data = pages.ReadPage(page).Span;
            if (PageFormat.Type(data) != PageFormat.Overflow)
                throw new InvalidDataException($"Page {page} is not an overflow page.");
            page = BinaryPrimitives.ReadInt64LittleEndian(data[PageFormat.HeaderSize..]);
        }

        return result;
    }
}
