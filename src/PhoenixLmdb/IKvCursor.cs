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
    bool IsPositioned { get; }

    /// <summary>Current key. Throws <see cref="InvalidOperationException"/> when unpositioned.</summary>
    ReadOnlySpan<byte> Key { get; }

    /// <summary>Current value. Throws <see cref="InvalidOperationException"/> when unpositioned.</summary>
    ReadOnlySpan<byte> Value { get; }

    /// <summary>Positions on the exact key (its first duplicate).</summary>
    bool SetKey(ReadOnlySpan<byte> key);

    /// <summary>Positions on the first key greater than or equal to <paramref name="key"/> (its first duplicate).</summary>
    bool SetRange(ReadOnlySpan<byte> key);

    bool MoveFirst();

    bool MoveLast();

    bool MoveNext();

    bool MovePrevious();

    /// <summary>Moves to the next value of the current key. Always <see langword="false"/> in a plain database.</summary>
    bool MoveNextDuplicate();

    /// <summary>
    /// Deletes the current entry (one key/value pair in a duplicate database) and leaves the
    /// cursor unpositioned. Throws <see cref="InvalidOperationException"/> when unpositioned.
    /// </summary>
    bool Delete();
}
