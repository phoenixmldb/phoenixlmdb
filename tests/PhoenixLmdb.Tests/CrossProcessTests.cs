using System.Diagnostics;
using PhoenixLmdb.Engine;

namespace PhoenixLmdb.Tests;

/// <summary>Cross-process behaviour: one writer plus readers in other processes, driven through a helper process.</summary>
public sealed class CrossProcessTests : IDisposable
{
    private const int Keys = 5000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "plmdb-xproc-" + Guid.NewGuid().ToString("N"));
    private readonly List<Host> _hosts = [];

    public CrossProcessTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var host in _hosts)
            host.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private string DataPath => Path.Combine(_dir, "data.plmdb");

    private Host Start(string mode)
    {
        var host = new Host(mode, DataPath);
        _hosts.Add(host);
        return host;
    }

    private static void Fill(ManagedKvEngine engine, IKvDatabase db, int round)
    {
        using var tx = engine.BeginTransaction(KvTransactionMode.Write);
        for (var i = 0; i < Keys; i++)
            tx.Put(db, System.Text.Encoding.ASCII.GetBytes($"k{i:D6}"), System.Text.Encoding.ASCII.GetBytes($"value-{round}-{i}-" + new string('x', 80)));
        tx.Commit();
    }

    [Fact]
    public void Second_open_in_the_same_process_is_refused()
    {
        using var writer = ManagedKvEngine.Open(DataPath);
        Assert.Throws<KvDatabaseInUseException>(() => ManagedKvEngine.Open(DataPath));
        Assert.Throws<KvDatabaseInUseException>(() => ManagedKvEngine.OpenReadOnly(DataPath));
    }

    [Fact]
    public void Second_writer_process_is_refused_and_released_after_dispose()
    {
        var engine = ManagedKvEngine.Open(DataPath);
        using (var other = Start("writer"))
            Assert.Equal("INUSE", other.ReadLine());

        engine.Dispose();
        using var again = Start("writer");
        Assert.Equal("OPENED", again.ReadLine());
    }

    [Fact]
    public void Reader_process_keeps_its_snapshot_while_the_writer_churns_and_releases_pages_afterwards()
    {
        using var engine = ManagedKvEngine.Open(DataPath);
        var db = engine.OpenDatabase("d");
        Fill(engine, db, 0);

        var reader = Start("reader");
        var ready = reader.ReadLine();
        Assert.StartsWith($"READY {Keys} ", ready, StringComparison.Ordinal);
        Assert.NotNull(engine.ExternalReaderFloor());

        // Enough rounds that unprotected pages would be recycled and overwritten.
        var before = new FileInfo(DataPath).Length;
        for (var round = 1; round <= 4; round++)
            Fill(engine, db, round);
        var pinnedGrowth = new FileInfo(DataPath).Length - before;

        reader.Send("verify");
        Assert.Equal("SAME", reader.ReadLine());
        Assert.True(pinnedGrowth > 0, "pinned pages must not be reused");

        // A fresh snapshot in the reader sees the latest commit.
        reader.Send("refresh");
        Assert.NotEqual(ready, reader.ReadLine());

        reader.Send("exit");
        reader.WaitForExit();
        Assert.Null(engine.ExternalReaderFloor());

        for (var round = 5; round <= 6; round++)
            Fill(engine, db, round);
        var settled = new FileInfo(DataPath).Length;
        for (var round = 7; round <= 9; round++)
            Fill(engine, db, round);
        Assert.True(new FileInfo(DataPath).Length - settled < pinnedGrowth / 4, "pages should be reused once the reader is gone");
    }

    [Fact]
    public void Reader_processes_only_ever_see_consistent_snapshots_while_the_writer_grows_and_shrinks_the_data()
    {
        using var engine = ManagedKvEngine.Open(DataPath);
        var db = engine.OpenDatabase("d");
        Write(engine, db, 1);

        var readers = new[] { Start("stress 4000"), Start("stress 4000"), Start("stress 4000") };
        var deadline = Environment.TickCount64 + 4000;
        long generation = 1;
        while (Environment.TickCount64 < deadline)
            Write(engine, db, ++generation);

        foreach (var reader in readers)
            Assert.StartsWith("OK ", reader.ReadLine(), StringComparison.Ordinal);
        Assert.True(generation > 50, $"writer only managed {generation} generations");

        static void Write(ManagedKvEngine engine, IKvDatabase db, long generation)
        {
            // The size swings between 200 and 3200 rows, so pages are repeatedly merged, freed, reused and truncated.
            var rows = (int)((generation * 37 % 3000) + 200);
            using var tx = engine.BeginTransaction(KvTransactionMode.Write);
            var pad = new string('x', (int)(generation % 90));
            for (var i = 0; i < rows; i++)
                tx.Put(db, System.Text.Encoding.ASCII.GetBytes($"r{i:D6}"), System.Text.Encoding.ASCII.GetBytes($"{generation}:{i}:{pad}"));
            for (var i = rows; tx.Delete(db, System.Text.Encoding.ASCII.GetBytes($"r{i:D6}")); i++)
            {
            }

            tx.Put(db, System.Text.Encoding.ASCII.GetBytes("~gen"), System.Text.Encoding.ASCII.GetBytes(generation.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            tx.Put(db, System.Text.Encoding.ASCII.GetBytes("~count"), System.Text.Encoding.ASCII.GetBytes(rows.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            tx.Commit();
        }
    }

    [Fact]
    public void Killed_reader_process_stops_pinning_pages()
    {
        using var engine = ManagedKvEngine.Open(DataPath);
        var db = engine.OpenDatabase("d");
        Fill(engine, db, 0);

        var reader = Start("reader");
        Assert.StartsWith("READY", reader.ReadLine(), StringComparison.Ordinal);
        Assert.NotNull(engine.ExternalReaderFloor());

        reader.Kill();
        Assert.Null(engine.ExternalReaderFloor());
    }

    private sealed class Host : IDisposable
    {
        private readonly Process _process;
        private bool _disposed;

        public Host(string mode, string path)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "PhoenixLmdb.TestHost.dll");
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            info.ArgumentList.Add(dll);
            var parts = mode.Split(' ');
            info.ArgumentList.Add(parts[0]);
            info.ArgumentList.Add(path);
            foreach (var extra in parts.Skip(1))
                info.ArgumentList.Add(extra);
            _process = Process.Start(info)!;
        }

        public string ReadLine()
        {
            var line = _process.StandardOutput.ReadLineAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
            return line ?? throw new InvalidOperationException("Host closed: " + _process.StandardError.ReadToEnd());
        }

        public void Send(string line) => _process.StandardInput.WriteLine(line);

        public void WaitForExit() => Assert.True(_process.WaitForExit(Timeout));

        public void Kill()
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (!_process.HasExited)
            {
                try
                {
                    _process.StandardInput.WriteLine("exit");
                }
                catch (IOException)
                {
                }

                if (!_process.WaitForExit(5000))
                    _process.Kill(entireProcessTree: true);
            }

            _process.Dispose();
        }
    }
}
