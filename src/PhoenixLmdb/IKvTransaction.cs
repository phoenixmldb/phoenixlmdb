namespace PhoenixLmdb;

/// <summary>
/// A transaction. Disposing an uncommitted transaction aborts it. Keys are ordered bytewise
/// (unsigned, shorter prefix first). Spans returned from reads are valid until the transaction
/// ends or the next write on it.
/// </summary>
/// <remarks>
/// Key rules: empty keys and keys over <see cref="KvLimits.MaxKeySize"/> bytes throw
/// <see cref="ArgumentException"/> on every operation that takes a key. Operations on a finished
/// transaction throw <see cref="InvalidOperationException"/>, or <see cref="ObjectDisposedException"/>
/// once disposed. A write transaction should be used from the thread that began it.
/// </remarks>
public interface IKvTransaction : IDisposable
{
    /// <summary>Whether this is a read or a write transaction.</summary>
    KvTransactionMode Mode { get; }

    /// <summary>Gets the value for a key. In a duplicate database this is the smallest value.</summary>
    bool TryGet(IKvDatabase db, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value);

    /// <summary>
    /// Stores a value. In a plain database an existing key is overwritten; in a duplicate
    /// database the key/value pair is added, and adding an existing pair is a successful no-op.
    /// Returns <see langword="false"/> when <see cref="KvPutOptions"/> rejects the write.
    /// Throws <see cref="InvalidOperationException"/> in a read transaction.
    /// </summary>
    bool Put(IKvDatabase db, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, KvPutOptions options = KvPutOptions.None);

    /// <summary>Deletes a key and, in a duplicate database, all of its values. Returns whether anything was removed.</summary>
    bool Delete(IKvDatabase db, ReadOnlySpan<byte> key);

    /// <summary>
    /// Creates a cursor. In a write transaction, do not call <see cref="Put"/> or <see cref="Delete"/>
    /// while a cursor is open; dispose it first. Cursors are closed by <see cref="Commit"/> and <see cref="Abort"/>.
    /// </summary>
    IKvCursor CreateCursor(IKvDatabase db);

    /// <summary>Commits a write transaction. Throws <see cref="InvalidOperationException"/> for read transactions or if already finished.</summary>
    void Commit();

    /// <summary>Discards the transaction. Does nothing if it already finished.</summary>
    void Abort();
}
