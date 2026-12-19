namespace PhoenixLmdb.Tree;

/// <summary>
/// Experimental durability strategies, selected with the <c>PHOENIXLMDB_IO</c> environment variable. Exists only on the
/// win-io-experiment branch to measure whether write-through I/O can replace explicit flushes; not for production use.
/// </summary>
internal static class DurabilityExperiment
{
    internal enum Mode
    {
        /// <summary>Normal writes followed by an explicit flush (the shipped behaviour).</summary>
        Flush,

        /// <summary>The data handle is opened write-through and flushes are skipped.</summary>
        WriteThrough,

        /// <summary>Write-through data handle, and flushes are still issued (control run).</summary>
        WriteThroughFlush,

        /// <summary>Normal data handle flushed once; the meta page is written through a second write-through handle.</summary>
        WriteThroughMeta,

        /// <summary>Write-through data handle opened for asynchronous I/O; a commit's pages are written in parallel (as LMDB does on Windows) and flushes are skipped.</summary>
        Overlapped,
    }

    internal static Mode Current { get; } = Environment.GetEnvironmentVariable("PHOENIXLMDB_IO")?.ToLowerInvariant() switch
    {
        "writethrough" => Mode.WriteThrough,
        "writethrough+flush" => Mode.WriteThroughFlush,
        "writethrough-meta" => Mode.WriteThroughMeta,
        "overlapped" => Mode.Overlapped,
        _ => Mode.Flush,
    };
}
