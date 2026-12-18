namespace PhoenixLmdb.Raft.Tests;

public sealed class RaftLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phoenixkv-raft-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static RaftLogEntry E(long index, long term, string data = "") =>
        new(index, term, 1_700_000_000_000 + index, 1, System.Text.Encoding.UTF8.GetBytes(data));

    private static string Text(RaftLogEntry? e) => e is null ? "<null>" : System.Text.Encoding.UTF8.GetString(e.Data.Span);

    [Fact]
    public void Empty_log_reports_zero_tail_and_no_state()
    {
        using var log = new RaftLog(_dir);
        Assert.Equal(0, log.LastIndex);
        Assert.Equal(0, log.LastTerm);
        Assert.Equal(0, log.GetTerm(0));
        Assert.Null(log.GetTerm(1));
        Assert.Null(log.GetEntry(1));
        Assert.Null(log.LoadState());
    }

    [Fact]
    public void Appended_entries_are_readable_and_survive_reopen()
    {
        using (var log = new RaftLog(_dir))
        {
            log.Append(E(1, 1, "a"));
            log.AppendRange([E(2, 1, "b"), E(3, 2, "c")]);
            Assert.Equal(3, log.LastIndex);
            Assert.Equal(2, log.LastTerm);
        }

        using var reopened = new RaftLog(_dir);
        Assert.Equal(3, reopened.LastIndex);
        Assert.Equal(2, reopened.LastTerm);
        Assert.Equal("b", Text(reopened.GetEntry(2)));
        Assert.Equal(1_700_000_000_003, reopened.GetEntry(3)!.TimestampMs);
        Assert.Equal(["b", "c"], reopened.GetEntriesFrom(2, 10).Select(Text));
        Assert.Equal(["a"], reopened.GetEntriesFrom(0, 1).Select(Text));
        Assert.Empty(reopened.GetEntriesFrom(4, 10));
        Assert.Equal(2, reopened.GetTerm(3));
    }

    [Fact]
    public void Append_requires_the_next_index_and_non_decreasing_terms()
    {
        using var log = new RaftLog(_dir);
        log.Append(E(1, 2));
        Assert.Throws<ArgumentException>(() => log.Append(E(3, 2)));
        Assert.Throws<ArgumentException>(() => log.Append(E(1, 2)));
        Assert.Throws<ArgumentException>(() => log.Append(E(2, 1)));
        Assert.Throws<ArgumentException>(() => log.AppendRange([E(2, 2), E(4, 2)]));
        Assert.Equal(1, log.LastIndex);
    }

    [Fact]
    public void Truncate_removes_the_suffix_durably_and_allows_reappend()
    {
        using (var log = new RaftLog(_dir))
        {
            log.AppendRange([E(1, 1, "a"), E(2, 1, "b"), E(3, 1, "c")]);
            log.TruncateFrom(2);
            Assert.Equal(1, log.LastIndex);
            log.TruncateFrom(5);
            log.Append(E(2, 2, "B"));
        }

        using var reopened = new RaftLog(_dir);
        Assert.Equal(["a", "B"], reopened.GetEntriesFrom(1, 10).Select(Text));
        Assert.Equal(2, reopened.LastTerm);

        reopened.TruncateFrom(1);
        Assert.Equal(0, reopened.LastIndex);
        Assert.Equal(0, reopened.LastTerm);
    }

    [Fact]
    public void Hard_state_round_trips_and_the_last_write_wins()
    {
        using (var log = new RaftLog(_dir))
        {
            log.PersistState(3, "node-a");
            log.PersistState(4, null);
            log.PersistState(5, "nöde-β");
        }

        using (var reopened = new RaftLog(_dir))
            Assert.Equal(new RaftHardState(5, "nöde-β"), reopened.LoadState());

        using (var again = new RaftLog(_dir))
        {
            again.PersistState(6, null);
            Assert.Equal(new RaftHardState(6, null), again.LoadState());
        }
    }

    [Fact]
    public void Large_entries_round_trip()
    {
        var data = new byte[3_000_000];
        new Random(5).NextBytes(data);
        using var log = new RaftLog(_dir);
        log.Append(new RaftLogEntry(1, 1, 0, 2, data));
        Assert.True(log.GetEntry(1)!.Data.Span.SequenceEqual(data));
    }

    [Fact]
    public void A_torn_tail_at_any_byte_boundary_recovers_a_clean_prefix()
    {
        var source = Path.Combine(_dir, "source");
        string[] payloads = ["first", "", "third entry with more bytes", "4"];
        using (var log = new RaftLog(source))
        {
            for (var i = 0; i < payloads.Length; i++)
                log.Append(E(i + 1, 1, payloads[i]));
            log.PersistState(7, "x");
            log.PersistState(8, "y");
        }

        var logBytes = File.ReadAllBytes(Path.Combine(source, "log.dat"));
        var stateBytes = File.ReadAllBytes(Path.Combine(source, "state.dat"));

        for (var cut = 0; cut <= logBytes.Length; cut++)
        {
            var dir = Path.Combine(_dir, "cut-" + cut);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "log.dat"), logBytes[..cut]);
            using var log = new RaftLog(dir);

            var recovered = (int)log.LastIndex;
            Assert.InRange(recovered, 0, payloads.Length);
            Assert.Equal(payloads.Take(recovered), log.GetEntriesFrom(1, 10).Select(Text));

            log.Append(E(recovered + 1, 2, "after-crash"));
            Assert.Equal("after-crash", Text(log.GetEntry(recovered + 1)));
        }

        for (var cut = 0; cut <= stateBytes.Length; cut++)
        {
            var dir = Path.Combine(_dir, "state-cut-" + cut);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "state.dat"), stateBytes[..cut]);
            using var log = new RaftLog(dir);

            var state = log.LoadState();
            Assert.True(state is null || state == new RaftHardState(7, "x") || state == new RaftHardState(8, "y"));
        }
    }

    [Fact]
    public void Corruption_in_the_middle_is_reported_not_silently_dropped()
    {
        using (var log = new RaftLog(_dir))
            log.AppendRange([E(1, 1, "aaaa"), E(2, 1, "bbbb"), E(3, 1, "cccc")]);

        var path = Path.Combine(_dir, "log.dat");
        var bytes = File.ReadAllBytes(path);
        bytes[RecordFile.HeaderSize + 26] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => new RaftLog(_dir));
    }

    [Fact]
    public void A_bad_checksum_on_the_final_record_is_treated_as_a_torn_write()
    {
        using (var log = new RaftLog(_dir))
            log.AppendRange([E(1, 1, "aaaa"), E(2, 1, "bbbb")]);

        var path = Path.Combine(_dir, "log.dat");
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        using var reopened = new RaftLog(_dir);
        Assert.Equal(1, reopened.LastIndex);
    }

    [Fact]
    public void Randomized_operations_match_a_list_model_across_reopens()
    {
        var rng = new Random(11);
        var model = new List<(long Term, string Data)>();
        var log = new RaftLog(_dir);
        try
        {
            for (var step = 0; step < 600; step++)
            {
                switch (rng.Next(6))
                {
                    case 0 or 1 or 2:
                    {
                        var term = model.Count == 0 ? 1 : model[^1].Term + rng.Next(2);
                        var data = "d" + step;
                        log.Append(E(model.Count + 1, term, data));
                        model.Add((term, data));
                        break;
                    }

                    case 3:
                    {
                        var from = rng.Next(1, model.Count + 3);
                        log.TruncateFrom(from);
                        if (from <= model.Count)
                            model.RemoveRange(from - 1, model.Count - from + 1);
                        break;
                    }

                    case 4:
                        log.Dispose();
                        log = new RaftLog(_dir);
                        break;
                    default:
                        log.PersistState(step, step % 3 == 0 ? null : "n" + step);
                        break;
                }

                Assert.Equal(model.Count, log.LastIndex);
                Assert.Equal(model.Count == 0 ? 0 : model[^1].Term, log.LastTerm);
            }

            Assert.Equal(model.Select(m => m.Data), log.GetEntriesFrom(1, int.MaxValue).Select(Text));
            Assert.Equal(model.Select(m => m.Term), log.GetEntriesFrom(1, int.MaxValue).Select(e => e.Term));
        }
        finally
        {
            log.Dispose();
        }
    }

    [Fact]
    public void Concurrent_appends_and_reads_stay_consistent()
    {
        using var log = new RaftLog(_dir);
        var done = false;
        var failures = 0;
        var reader = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var last = log.LastIndex;
                if (last > 0 && Text(log.GetEntry(last)) != "v" + last)
                    Interlocked.Increment(ref failures);
            }
        });
        reader.Start();
        for (var i = 1; i <= 300; i++)
            log.Append(E(i, 1, "v" + i));
        Volatile.Write(ref done, true);
        reader.Join();
        Assert.Equal(0, failures);
    }

    [Fact]
    public void Using_a_disposed_log_throws()
    {
        var log = new RaftLog(_dir);
        log.Dispose();
        Assert.Throws<ObjectDisposedException>(() => log.Append(E(1, 1)));
        Assert.Throws<ObjectDisposedException>(() => log.LoadState());
    }

    [Fact]
    public void Compaction_drops_the_prefix_and_survives_reopen()
    {
        using (var log = new RaftLog(_dir))
        {
            for (var i = 1; i <= 10; i++)
                log.Append(E(i, i <= 5 ? 1 : 2, "e" + i));

            log.CompactThrough(6);
            log.CompactThrough(3);

            Assert.Equal(7, log.FirstIndex);
            Assert.Equal(10, log.LastIndex);
            Assert.Equal(2, log.GetTerm(6));
            Assert.Null(log.GetTerm(5));
            Assert.Null(log.GetEntry(6));
            Assert.Equal("e7", Text(log.GetEntry(7)));
            Assert.Equal(["e7", "e8", "e9", "e10"], log.GetEntriesFrom(1, 100).Select(x => Text(x)));

            log.TruncateFrom(9);
            Assert.Equal(8, log.LastIndex);
            log.Append(E(9, 3, "n9"));
        }

        using (var log = new RaftLog(_dir))
        {
            Assert.Equal(7, log.FirstIndex);
            Assert.Equal(9, log.LastIndex);
            Assert.Equal(3, log.LastTerm);
            Assert.Equal("n9", Text(log.GetEntry(9)));
            Assert.Throws<ArgumentException>(() => log.Append(E(12, 3)));
            Assert.Throws<ArgumentOutOfRangeException>(() => log.CompactThrough(50));
        }
    }

    [Fact]
    public void Compacting_everything_keeps_the_tail_term_and_an_interrupted_compaction_is_ignored()
    {
        using (var log = new RaftLog(_dir))
        {
            for (var i = 1; i <= 4; i++)
                log.Append(E(i, 7, "e" + i));
            log.CompactThrough(4);
            Assert.Equal(4, log.LastIndex);
            Assert.Equal(7, log.LastTerm);
            Assert.Throws<ArgumentException>(() => log.Append(E(5, 6)));
            log.Append(E(5, 7, "e5"));
        }

        File.WriteAllText(Path.Combine(_dir, "log.dat.tmp"), "partial");
        using (var log = new RaftLog(_dir))
        {
            Assert.Equal(5, log.FirstIndex);
            Assert.Equal(5, log.LastIndex);
            Assert.Equal("e5", Text(log.GetEntry(5)));
            Assert.False(File.Exists(Path.Combine(_dir, "log.dat.tmp")));
        }
    }
}
