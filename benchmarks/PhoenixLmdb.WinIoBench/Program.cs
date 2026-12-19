using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using PhoenixLmdb;
using PhoenixLmdb.Conformance.Engines;
using PhoenixLmdb.Engine;

// Measures commit cost under the durability strategies selected by PHOENIXLMDB_IO, plus LightningDB for reference,
// and checks that acknowledged commits survive a hard process kill.
//   (no arguments)             run everything and print a results table
//   measure <mode> <dir>       child: timing workload for one mode
//   crashwriter <mode> <dir>   child: commits forever, printing each acknowledged number
string[] modes = ["flush", "writethrough", "writethrough+flush", "writethrough-meta", "overlapped", "lightning"];

if (args.Length == 0)
    return RunAll(args);

return args[0] switch
{
    "measure" => Measure(args[1], args[2]),
    "crashwriter" => CrashWriter(args[1], args[2]),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("usage: WinIoBench [measure|crashwriter <mode> <dir>]");
    return 2;
}

static IKvEngine Open(string mode, string dir) => mode == "lightning"
    ? new LightningKvEngine(dir, noSync: false, mapSize: 1L * 1024 * 1024 * 1024)
    : ManagedKvEngine.Open(Path.Combine(dir, "data.plmdb"));

static byte[] Key(long i)
{
    var key = new byte[16];
    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(key, (long)((ulong)i * 0x9E3779B97F4A7C15UL >> 1));
    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(key.AsSpan(8), i);
    return key;
}

static byte[] Value(long i)
{
    var value = new byte[100];
    new Random((int)i).NextBytes(value);
    return value;
}

static double TimePerCommit(IKvEngine engine, IKvDatabase db, ref long next, int commits, int putsPerCommit)
{
    var sw = Stopwatch.StartNew();
    for (var c = 0; c < commits; c++)
    {
        using var tx = engine.BeginTransaction(KvTransactionMode.Write);
        for (var p = 0; p < putsPerCommit; p++, next++)
            tx.Put(db, Key(next), Value(next));
        tx.Commit();
    }

    return sw.Elapsed.TotalMilliseconds / commits;
}

static int Measure(string mode, string dir)
{
    using var engine = Open(mode, dir);
    var db = engine.OpenDatabase("bench");
    long next = 0;
    TimePerCommit(engine, db, ref next, 50, 1); // warm-up
    var small = TimePerCommit(engine, db, ref next, 500, 1);
    var medium = TimePerCommit(engine, db, ref next, 100, 100);
    var large = TimePerCommit(engine, db, ref next, 10, 5000);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{small:F3} {medium:F3} {large:F3}"));
    return 0;
}

static int CrashWriter(string mode, string dir)
{
    using var engine = Open(mode, dir);
    var db = engine.OpenDatabase("crash");
    for (long i = 0; ; i++)
    {
        using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
        {
            tx.Put(db, Key(i), Value(i));
            tx.Commit();
        }

        Console.Out.WriteLine(i); // printed only after Commit returned: this commit was acknowledged
        Console.Out.Flush();
    }
}

static Process Start(string[] childArgs, string mode)
{
    var path = Environment.ProcessPath!;
    var psi = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true };
    if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        psi.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
    foreach (var a in childArgs)
        psi.ArgumentList.Add(a);
    psi.Environment["PHOENIXLMDB_IO"] = mode;
    return Process.Start(psi)!;
}

int RunAll(string[] _)
{
    Console.WriteLine($"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, .NET {Environment.Version}, " +
                      $"{Environment.ProcessorCount} cores");
    var root = Environment.GetEnvironmentVariable("PHOENIXLMDB_BENCH_DIR") ?? Path.GetTempPath();
    Console.WriteLine($"Directory: {root}  (the result depends on the drive this is on)");
    Console.WriteLine();
    Console.WriteLine("ms per commit            1 put     100 puts   5000 puts   killed-process recovery");
    var failures = 0;
    foreach (var mode in modes)
    {
        var dir = Path.Combine(root, "winio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string timing;
        using (var p = Start(["measure", mode, dir], mode))
        {
            var output = p.StandardOutput.ReadToEnd();
            var error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            timing = p.ExitCode == 0
                ? string.Join("   ", output.Trim().Split(' ').Select(x => x.PadLeft(9)))
                : "FAILED: " + error.Trim().Split('\n')[0];
        }

        var crashDir = Path.Combine(root, "winio-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(crashDir);
        var verdict = Crash(mode, crashDir);
        if (!verdict.StartsWith("ok", StringComparison.Ordinal))
            failures++;
        Console.WriteLine($"{mode,-22} {timing}   {verdict}");
        TryDelete(dir);
        TryDelete(crashDir);
    }

    Console.WriteLine();
    Console.WriteLine("Recovery check = the writer process was killed mid-run and every acknowledged commit was found after");
    Console.WriteLine("reopening. It does not prove power-loss safety; only a power cut or VM reset can.");
    return failures == 0 ? 0 : 1;
}

string Crash(string mode, string dir)
{
    long acknowledged = -1;
    using (var p = Start(["crashwriter", mode, dir], mode))
    {
        var deadline = Stopwatch.GetTimestamp() + (3 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline && p.StandardOutput.ReadLine() is { } line)
            acknowledged = long.Parse(line, CultureInfo.InvariantCulture);
        p.Kill(entireProcessTree: true);
        p.WaitForExit();
    }

    try
    {
        using var engine = Open(mode, dir);
        var db = engine.OpenDatabase("crash");
        using var tx = engine.BeginTransaction();
        for (long i = 0; i <= acknowledged; i++)
        {
            if (!tx.TryGet(db, Key(i), out var value) || !value.SequenceEqual(Value(i)))
                return $"LOST commit {i} of {acknowledged}";
        }

        return $"ok ({acknowledged + 1} commits)";
    }
    catch (Exception e)
    {
        return "ERROR " + e.GetType().Name + ": " + e.Message;
    }
}

static void TryDelete(string dir)
{
    try
    {
        Directory.Delete(dir, recursive: true);
    }
    catch (IOException)
    {
    }
}
