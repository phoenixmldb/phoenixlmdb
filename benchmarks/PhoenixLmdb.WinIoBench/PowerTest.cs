using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using PhoenixLmdb;

/// <summary>
/// Power-loss test. A receiver on another machine records every commit the writer acknowledged; after the writer's machine
/// loses power, the next <c>cycle</c> reopens the database and checks that everything acknowledged is still there.
/// </summary>
internal static class PowerTest
{
    private const string ResultsFile = "powertest-results.txt";
    private static readonly int[] BatchSizes = [1, 1, 1, 5, 1, 1, 40, 1];

    public static async Task<int> Serve(int port, string file)
    {
        var acks = new ConcurrentDictionary<string, long>();
        if (File.Exists(file))
        {
            foreach (var line in File.ReadAllLines(file))
            {
                var parts = line.Split(' ');
                if (parts.Length == 2)
                    acks[parts[0]] = long.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        }

        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        Console.WriteLine($"Receiver listening on port {port}; acknowledgements are saved to {file}. Leave it running.");

        _ = Task.Run(async () =>
        {
            string last = string.Empty;
            while (true)
            {
                await Task.Delay(1000);
                var snapshot = string.Join('\n', acks.OrderBy(a => a.Key).Select(a => $"{a.Key} {a.Value}"));
                if (snapshot == last)
                    continue;
                last = snapshot;
                File.WriteAllText(file + ".tmp", snapshot + "\n");
                File.Move(file + ".tmp", file, overwrite: true);
                Console.WriteLine($"{DateTime.Now:T}  {snapshot.Replace('\n', ' ')}");
            }
        });

        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            client.NoDelay = true;
            _ = Task.Run(() => Handle(client, acks));
        }
    }

    private static async Task Handle(TcpClient client, ConcurrentDictionary<string, long> acks)
    {
        try
        {
            using var connection = client;
            using var reader = new StreamReader(client.GetStream());
            await using var writer = new StreamWriter(client.GetStream()) { AutoFlush = true };
            while (await reader.ReadLineAsync() is { } line)
            {
                var parts = line.Split(' ');
                switch (parts[0])
                {
                    case "ACK":
                        var seq = long.Parse(parts[2], CultureInfo.InvariantCulture);
                        acks.AddOrUpdate(parts[1], seq, (_, old) => Math.Max(old, seq));
                        break;
                    case "QUERY":
                        await writer.WriteLineAsync(acks.TryGetValue(parts[1], out var last) ? $"LAST {last}" : "NONE");
                        break;
                    case "RESET":
                        acks.TryRemove(parts[1], out _);
                        await writer.WriteLineAsync("OK");
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or FormatException)
        {
            // A dropped connection is expected when the writer's machine loses power.
        }
    }

    public static async Task<int> Cycle(string mode, string dir, string receiver, bool fresh)
    {
        var expected = mode == "lightning" ? null : mode;
        var configured = Environment.GetEnvironmentVariable("PHOENIXLMDB_IO") ?? "flush";
        if (expected is not null && !configured.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Mode is '{mode}' but PHOENIXLMDB_IO is '{configured}'. Set $env:PHOENIXLMDB_IO = '{mode}' first.");
            return 2;
        }

        var hostPort = receiver.Split(':');
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(hostPort[0], int.Parse(hostPort[1], CultureInfo.InvariantCulture));
        using var reader = new StreamReader(tcp.GetStream());
        await using var writer = new StreamWriter(tcp.GetStream()) { AutoFlush = true };

        if (fresh)
        {
            await writer.WriteLineAsync($"RESET {mode}");
            await reader.ReadLineAsync();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }

        Directory.CreateDirectory(dir);
        var hadData = Directory.EnumerateFileSystemEntries(dir).Any();
        await writer.WriteLineAsync($"QUERY {mode}");
        var reply = await reader.ReadLineAsync() ?? "NONE";
        long? acked = reply.StartsWith("LAST ", StringComparison.Ordinal) ? long.Parse(reply[5..], CultureInfo.InvariantCulture) : null;

        IKvEngine engine;
        try
        {
            engine = Shared.Open(mode, dir);
        }
        catch (Exception e)
        {
            Record(mode, $"FAIL  database would not open after the power loss: {e.GetType().Name}: {e.Message}");
            return 1;
        }

        using (engine)
        {
            var db = engine.OpenDatabase("power");
            var (found, detail) = Scan(engine, db);
            if (!hadData || found.Count == 0)
                Console.WriteLine("Fresh database: nothing to verify yet.");
            else if (detail is not null)
            {
                Record(mode, $"FAIL  {detail}");
                return 1;
            }
            else if (acked is null)
                Console.WriteLine("Database has data but the receiver has no acknowledgements for this mode: cannot verify this cycle.");
            else if (found.Max < acked)
            {
                Record(mode, $"FAIL  LOST acknowledged commits: durable through {found.Max}, acknowledged through {acked} ({acked - found.Max} commits lost)");
                return 1;
            }
            else
                Record(mode, $"PASS  durable through {found.Max}, acknowledged through {acked} ({found.Max - acked} unacknowledged commits also survived)");

            var next = found.Count == 0 ? 0 : found.Max + 1;
            Console.WriteLine($"Writing from {next}. Force a shutdown (hold the power button) whenever you like; run the same command after reboot.");
            var clock = Stopwatch.StartNew();
            var batch = 0;
            long commits = 0, lastReport = 0;
            try
            {
                while (true)
                {
                    var count = BatchSizes[batch++ % BatchSizes.Length];
                    using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
                    {
                        for (var i = 0; i < count; i++)
                            tx.Put(db, Shared.Key(next + i), Shared.Value(next + i));
                        tx.Commit();
                    }

                    next += count;
                    await writer.WriteLineAsync($"ACK {mode} {next - 1}");
                    commits++;
                    if (clock.ElapsedMilliseconds - lastReport >= 1000)
                    {
                        lastReport = clock.ElapsedMilliseconds;
                        Console.Write($"\r{commits} commits, durable through {next - 1}   ");
                    }
                }
            }
            catch (IOException e) when (e.InnerException is SocketException or null)
            {
                Console.WriteLine($"\nLost the connection to the receiver ({e.Message}); stopping so no unrecorded commits pile up.");
                return 3;
            }
        }
    }

    // Returns the number of entries and the highest sequence number, or a description of the first inconsistency.
    private static (Found Found, string? Problem) Scan(IKvEngine engine, IKvDatabase db)
    {
        long count = 0, max = -1;
        using var tx = engine.BeginTransaction();
        using var cursor = tx.CreateCursor(db);
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
        {
            var seq = Shared.SeqOf(cursor.Key);
            if (!cursor.Value.SequenceEqual(Shared.Value(seq)))
                return (new Found(count, max), $"CORRUPT value for entry {seq}");
            count++;
            max = Math.Max(max, seq);
        }

        // Keys are unique sequence numbers, so count == max + 1 means a gap-free prefix; a gap means a commit was torn.
        return count == max + 1
            ? (new Found(count, max), null)
            : (new Found(count, max), $"TORN state: {count} entries but highest sequence is {max}");
    }

    private static void Record(string mode, string verdict)
    {
        var line = $"{DateTime.Now:s} {mode,-18} {verdict}";
        Console.WriteLine(line);
        File.AppendAllText(ResultsFile, line + Environment.NewLine);
        var lines = File.ReadAllLines(ResultsFile).Where(l => l.Contains($" {mode} ", StringComparison.Ordinal)).ToList();
        Console.WriteLine($"Tally for {mode}: {lines.Count(l => l.Contains(" PASS ", StringComparison.Ordinal))} pass, " +
                          $"{lines.Count(l => l.Contains(" FAIL ", StringComparison.Ordinal))} fail (see {ResultsFile})");
    }

    private readonly record struct Found(long Count, long Max);
}
