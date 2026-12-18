using PhoenixLmdb.Conformance.Engines;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Conformance;

public sealed class ModelEngineConformanceTests : KvEngineConformanceTests
{
    protected override IKvEngine CreateEngine() => new ModelKvEngine();
}

public sealed class LightningEngineConformanceTests : KvEngineConformanceTests
{
    private readonly string _directory = TestDirectory.Create();

    protected override IKvEngine CreateEngine() => new LightningKvEngine(_directory);

    public override void Dispose()
    {
        base.Dispose();
        TestDirectory.Delete(_directory);
    }

    [Fact]
    public void Committed_data_survives_reopening_the_environment()
    {
        var db = Engine.OpenDatabase("persist", new KvDatabaseOptions { AllowDuplicates = true });
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, B("k"), B("1"));
            tx.Put(db, B("k"), B("2"));
            tx.Commit();
        }

        Engine.Dispose();
        using var reopened = new LightningKvEngine(_directory);
        var again = reopened.OpenDatabase("persist", new KvDatabaseOptions { AllowDuplicates = true });
        using var reader = reopened.BeginTransaction();
        using var cursor = reader.CreateCursor(again);
        var values = new List<string>();
        for (var ok = cursor.SetKey(B("k")); ok; ok = cursor.MoveNextDuplicate())
            values.Add(S(cursor.Value));

        Assert.Equal(["1", "2"], values);
    }
}

public sealed class ManagedMemoryEngineConformanceTests : KvEngineConformanceTests
{
    protected override IKvEngine CreateEngine() => ManagedKvEngine.OpenInMemory();
}

public sealed class ManagedFileEngineConformanceTests : KvEngineConformanceTests
{
    private readonly string _directory = TestDirectory.Create();

    protected override IKvEngine CreateEngine() => ManagedKvEngine.Open(Path.Combine(_directory, "data.plmdb"));

    public override void Dispose()
    {
        base.Dispose();
        TestDirectory.Delete(_directory);
    }

    [Fact]
    public void Committed_data_survives_reopening_the_file()
    {
        var db = Engine.OpenDatabase("persist", new KvDatabaseOptions { AllowDuplicates = true });
        using (var tx = Engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, B("k"), B("1"));
            tx.Put(db, B("k"), B("2"));
            tx.Commit();
        }

        Engine.Dispose();
        using var reopened = ManagedKvEngine.Open(Path.Combine(_directory, "data.plmdb"));
        var again = reopened.OpenDatabase("persist", new KvDatabaseOptions { AllowDuplicates = true });
        using var reader = reopened.BeginTransaction();
        using var cursor = reader.CreateCursor(again);
        var values = new List<string>();
        for (var ok = cursor.SetKey(B("k")); ok; ok = cursor.MoveNextDuplicate())
            values.Add(S(cursor.Value));

        Assert.Equal(["1", "2"], values);
    }
}

internal static class TestDirectory
{
    public static string Create()
    {
        var path = Path.Combine(Path.GetTempPath(), "phoenixkv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static void Delete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
