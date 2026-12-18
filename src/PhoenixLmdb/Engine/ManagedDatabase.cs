namespace PhoenixLmdb.Engine;

internal sealed class ManagedDatabase(string name, byte[] nameBytes, KvDatabaseOptions options) : IKvDatabase
{
    public string Name { get; } = name;

    public KvDatabaseOptions Options { get; } = options;

    internal byte[] NameBytes { get; } = nameBytes;
}
