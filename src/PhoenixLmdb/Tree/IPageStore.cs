namespace PhoenixLmdb.Tree;

/// <summary>Random access to fixed-size pages. Returned memory must stay valid and unmodified for the caller's use.</summary>
internal interface IPageReader
{
    /// <summary>Size of every page in bytes.</summary>
    int PageSize { get; }

    /// <summary>Returns the contents of a page. Throws <see cref="ArgumentOutOfRangeException"/> for a page that does not exist.</summary>
    /// <param name="pageNumber">Zero-based page number.</param>
    ReadOnlyMemory<byte> ReadPage(long pageNumber);
}

/// <summary>A page store that can also allocate and write pages.</summary>
internal interface IPageWriter : IPageReader
{
    /// <summary>Reserves the next page number past the current end and returns it.</summary>
    long Allocate();

    /// <summary>Writes one page, which must be exactly <see cref="IPageReader.PageSize"/> bytes.</summary>
    /// <param name="pageNumber">Zero-based page number.</param>
    /// <param name="page">New page contents.</param>
    void WritePage(long pageNumber, ReadOnlySpan<byte> page);
}

/// <summary>Location and shape of one tree. <see cref="Root"/> is -1 when the tree is empty.</summary>
internal readonly record struct TreeInfo(long Root, int Height, long Count, bool Duplicates)
{
    /// <summary>Returns the description of a tree with no entries.</summary>
    /// <param name="duplicates">Whether the tree allows duplicate values per key.</param>
    public static TreeInfo Empty(bool duplicates) => new(-1, 0, 0, duplicates);
}
