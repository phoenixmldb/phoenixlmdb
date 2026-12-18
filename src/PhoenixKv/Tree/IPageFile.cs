namespace PhoenixKv.Tree;

/// <summary>
/// Durable page storage for the engine. Reads and writes are thread-safe with respect to each other.
/// Writing a page at or beyond <see cref="PageCount"/> extends the file. Written pages are only
/// guaranteed to survive a crash after <see cref="Flush"/> returns, and until then each page may
/// be lost or torn independently.
/// </summary>
public interface IPageFile : IPageReader, IDisposable
{
    long PageCount { get; }

    void WritePage(long pageNumber, ReadOnlySpan<byte> page);

    void Flush();
}
