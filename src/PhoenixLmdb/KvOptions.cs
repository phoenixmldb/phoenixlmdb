namespace PhoenixLmdb;

/// <summary>Transaction access mode.</summary>
public enum KvTransactionMode
{
    /// <summary>Sees a stable snapshot; never blocks and is never blocked by writers.</summary>
    Read,

    /// <summary>Exclusive writer. At most one write transaction is active at a time; others wait.</summary>
    Write
}

/// <summary>Options for <see cref="IKvTransaction.Put"/>.</summary>
[Flags]
public enum KvPutOptions
{
    /// <summary>No options: overwrite an existing key.</summary>
    None = 0,

    /// <summary>
    /// Fail (return <see langword="false"/>) if the key already exists. In a duplicate database this
    /// applies to the key alone, regardless of the value.
    /// </summary>
    NoOverwrite = 1,

    /// <summary>
    /// Duplicate databases only: fail (return <see langword="false"/>) if the exact key/value
    /// pair already exists. Using it on a non-duplicate database throws <see cref="ArgumentException"/>.
    /// </summary>
    NoDuplicateData = 2
}

/// <summary>Per-database options, fixed when the database is first created.</summary>
public sealed record KvDatabaseOptions
{
    /// <summary>
    /// When <see langword="true"/> a key may hold many values. Entries are key/value pairs ordered
    /// by key and then by value (both bytewise); the pair is the unit of uniqueness.
    /// </summary>
    public bool AllowDuplicates { get; init; }
}

/// <summary>Size limits shared by every engine implementation.</summary>
public static class KvLimits
{
    /// <summary>Maximum key length in bytes. Also the maximum value length in duplicate databases.</summary>
    public const int MaxKeySize = 511;

    /// <summary>Throws <see cref="ArgumentException"/> when the key is empty or longer than <see cref="MaxKeySize"/> bytes.</summary>
    /// <param name="key">Key to validate.</param>
    public static void ThrowIfInvalidKey(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
            throw new ArgumentException("Key must not be empty.", nameof(key));
        if (key.Length > MaxKeySize)
            throw new ArgumentException($"Key is {key.Length} bytes; the maximum is {MaxKeySize}.", nameof(key));
    }

    /// <summary>Throws <see cref="ArgumentException"/> when a duplicate-database value is empty or longer than <see cref="MaxKeySize"/> bytes.</summary>
    /// <param name="value">Value to validate.</param>
    public static void ThrowIfInvalidDuplicateValue(ReadOnlySpan<byte> value)
    {
        // LMDB reports MDB_BAD_VALSIZE for empty values in DUPSORT databases, so the contract forbids them.
        if (value.IsEmpty)
            throw new ArgumentException("Duplicate databases do not allow empty values.", nameof(value));
        if (value.Length > MaxKeySize)
            throw new ArgumentException(
                $"Value is {value.Length} bytes; duplicate databases allow at most {MaxKeySize}.", nameof(value));
    }
}
