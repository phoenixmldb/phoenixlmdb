namespace PhoenixLmdb;

/// <summary>
/// An ordered cursor over a database. Spans from <see cref="Key"/> and <see cref="Value"/> are
/// valid until the cursor moves or the transaction ends.
/// </summary>
/// <remarks>
/// In a duplicate database the cursor walks key/value pairs in order, so <see cref="MoveNext"/>
/// visits every duplicate of a key before the next key.
/// <para>
/// Position rules: a cursor starts unpositioned. <see cref="SetKey"/>, <see cref="SetRange"/>,
/// <see cref="MoveFirst"/>, <see cref="MoveLast"/>, <see cref="MoveNext"/> and
/// <see cref="MovePrevious"/> leave it unpositioned when they return <see langword="false"/>.
/// On an unpositioned cursor <see cref="MoveNext"/> acts as <see cref="MoveFirst"/> and
/// <see cref="MovePrevious"/> acts as <see cref="MoveLast"/>.
/// <see cref="MoveNextDuplicate"/> returns <see langword="false"/> and leaves the position
/// unchanged when there is no further duplicate (so <see cref="MoveNext"/> then advances to the next key).
/// </para>
/// </remarks>
public interface IKvCursor : IDisposable
{
    /// <summary>True when the cursor is on an entry; false initially and after any move that found nothing.</summary>
    bool IsPositioned { get; }

    /// <summary>Current key. Throws <see cref="InvalidOperationException"/> when unpositioned.</summary>
    ReadOnlySpan<byte> Key { get; }

    /// <summary>Current value. Throws <see cref="InvalidOperationException"/> when unpositioned.</summary>
    ReadOnlySpan<byte> Value { get; }

    /// <summary>Positions on the exact key (its first duplicate).</summary>
    bool SetKey(ReadOnlySpan<byte> key);

    /// <summary>Positions on the first key greater than or equal to <paramref name="key"/> (its first duplicate).</summary>
    bool SetRange(ReadOnlySpan<byte> key);

    /// <summary>Positions on the first entry. Returns <see langword="false"/> when the database is empty.</summary>
    bool MoveFirst();

    /// <summary>Positions on the last entry (the greatest value of the greatest key). Returns <see langword="false"/> when the database is empty.</summary>
    bool MoveLast();

    /// <summary>Advances to the next entry; on an unpositioned cursor acts as <see cref="MoveFirst"/>. Returns <see langword="false"/> past the end.</summary>
    bool MoveNext();

    /// <summary>Steps back to the previous entry; on an unpositioned cursor acts as <see cref="MoveLast"/>. Returns <see langword="false"/> before the start.</summary>
    bool MovePrevious();

    /// <summary>Moves to the next value of the current key. Always <see langword="false"/> in a plain database.</summary>
    bool MoveNextDuplicate();

    /// <summary>
    /// Deletes the current entry (one key/value pair in a duplicate database) and leaves the
    /// cursor unpositioned. <see cref="MoveNext"/> and <see cref="MovePrevious"/> then continue from where the entry stood, as LMDB's
    /// do, so a loop of <c>Delete</c> and <c>MoveNext</c> removes a run of entries; any other move forgets it. Throws
    /// <see cref="InvalidOperationException"/> when unpositioned.
    /// </summary>
    bool Delete();
}
