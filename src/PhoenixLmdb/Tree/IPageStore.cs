namespace PhoenixLmdb.Tree;

/// <summary>Random access to fixed-size pages. Returned memory must stay valid and unmodified for the caller's use.</summary>
public interface IPageReader
{
    int PageSize { get; }

    ReadOnlyMemory<byte> ReadPage(long pageNumber);
}

/// <summary>A page store that can also allocate and write pages.</summary>
public interface IPageWriter : IPageReader
{
    long Allocate();

    void WritePage(long pageNumber, ReadOnlySpan<byte> page);
}

/// <summary>Location and shape of one tree. <see cref="Root"/> is -1 when the tree is empty.</summary>
public readonly record struct TreeInfo(long Root, int Height, long Count, bool Duplicates)
{
    public static TreeInfo Empty(bool duplicates) => new(-1, 0, 0, duplicates);
}
