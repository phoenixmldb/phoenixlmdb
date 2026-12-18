namespace PhoenixLmdb.Engine;

internal sealed class ManagedDatabase(string name, byte[] nameBytes, KvDatabaseOptions options) : IKvDatabase
{
    public string Name { get; } = name;

    public KvDatabaseOptions Options { get; } = options;

    internal byte[] NameBytes { get; } = nameBytes;

    /// <summary>Tree of this database as of one snapshot, so read transactions on the latest snapshot skip the catalog lookup.</summary>
    internal sealed record SnapshotTree(long TxnId, PhoenixLmdb.Tree.TreeInfo Info);

    internal volatile SnapshotTree? Latest;
}
