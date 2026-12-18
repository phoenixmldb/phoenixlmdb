using System.Text;
using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Tests;

public sealed class BTreeReadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phoenixkv-tree-" + Guid.NewGuid().ToString("N"));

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

    private static List<KeyValuePair<byte[], byte[]>> Sorted(IEnumerable<(byte[] Key, byte[] Value)> items, bool dups)
    {
        var list = items.ToList();
        list.Sort((a, b) =>
        {
            var c = a.Key.AsSpan().SequenceCompareTo(b.Key);
            return c != 0 || !dups ? c : a.Value.AsSpan().SequenceCompareTo(b.Value);
        });
        var result = new List<KeyValuePair<byte[], byte[]>>();
        foreach (var (key, value) in list)
        {
            if (result.Count > 0 && result[^1].Key.AsSpan().SequenceEqual(key) && (!dups || result[^1].Value.AsSpan().SequenceEqual(value)))
                continue;
            result.Add(new(key, value));
        }

        return result;
    }

    private static byte[] Bytes(Random rng, int length, byte[] alphabet)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
            bytes[i] = alphabet[rng.Next(alphabet.Length)];
        return bytes;
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Theory]
    [InlineData(0, 4096)]
    [InlineData(1, 4096)]
    [InlineData(2, 4096)]
    [InlineData(300, 4096)]
    [InlineData(5000, 4096)]
    [InlineData(5000, 16384)]
    public void Built_trees_return_every_key_and_nothing_else(int count, int pageSize)
    {
        var entries = Sorted(Enumerable.Range(0, count).Select(i => (B($"key{i * 2:D6}"), B($"value-{i}"))), dups: false);
        var store = new MemoryPageStore(pageSize);
        var info = BTreeBuilder.Build(store, entries, duplicates: false);
        var tree = new BTreeReader(store, info);

        Assert.Equal(count, info.Count);
        foreach (var entry in entries)
        {
            Assert.True(tree.TryGet(entry.Key, out var value));
            Assert.Equal(entry.Value, value);
        }

        Assert.False(tree.TryGet(B("key000001"), out _));
        Assert.False(tree.TryGet(B("zzz"), out _));
        Assert.False(tree.TryGet(B("a"), out _));
    }

    [Fact]
    public void Wide_keys_force_a_tree_at_least_three_levels_deep()
    {
        var rng = new Random(3);
        var alphabet = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var entries = Sorted(Enumerable.Range(0, 20_000).Select(_ => (Bytes(rng, 120, alphabet), B("v"))), dups: false);
        var store = new MemoryPageStore();
        var info = BTreeBuilder.Build(store, entries, duplicates: false);

        Assert.True(info.Height >= 3, $"height was {info.Height}");

        var cursor = new BTreeReader(store, info).CreateCursor();
        var seen = 0;
        for (var ok = cursor.MoveFirst(); ok; ok = cursor.MoveNext())
            Assert.True(cursor.Key.SequenceEqual(entries[seen++].Key));
        Assert.Equal(entries.Count, seen);

        for (var ok = cursor.MoveLast(); ok; ok = cursor.MovePrevious())
            Assert.True(cursor.Key.SequenceEqual(entries[--seen].Key));
        Assert.Equal(0, seen);
    }

    [Fact]
    public void Values_around_the_inline_limit_and_far_beyond_it_round_trip()
    {
        var store = new MemoryPageStore();
        var limit = PageFormat.MaxInlineValue(store.PageSize);
        var rng = new Random(9);
        int[] sizes = [0, 1, limit - 1, limit, limit + 1, 4080, 4081, 100_000, 1_000_000];
        var entries = sizes.Select((size, i) =>
        {
            var value = new byte[size];
            rng.NextBytes(value);
            return (B($"k{i}"), value);
        }).ToList();

        var info = BTreeBuilder.Build(store, Sorted(entries, dups: false), duplicates: false);
        var tree = new BTreeReader(store, info);
        foreach (var (key, value) in entries)
        {
            Assert.True(tree.TryGet(key, out var actual));
            Assert.True(value.AsSpan().SequenceEqual(actual));
        }
    }

    [Fact]
    public void Builder_rejects_unsorted_or_invalid_input()
    {
        var store = new MemoryPageStore();
        Assert.Throws<ArgumentException>(() => BTreeBuilder.Build(store, [new(B("b"), []), new(B("a"), [])], false));
        Assert.Throws<ArgumentException>(() => BTreeBuilder.Build(store, [new(B("a"), []), new(B("a"), [])], false));
        Assert.Throws<ArgumentException>(() => BTreeBuilder.Build(store, [new(B("a"), B("2")), new(B("a"), B("1"))], true));
        Assert.Throws<ArgumentException>(() => BTreeBuilder.Build(store, [new([], [])], false));
        Assert.Throws<ArgumentException>(() => BTreeBuilder.Build(store, [new(B("a"), [])], true));
        Assert.Throws<ArgumentOutOfRangeException>(() => BTreeBuilder.Build(new MemoryPageStore(1000), [], false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cursors_match_a_reference_on_random_operation_sequences(bool dups)
    {
        byte[] keyAlphabet = [0x00, 0x01, 0x61, 0x62, 0x7f, 0x80, 0xff];
        byte[] valueAlphabet = [0x00, 0x61, 0xff];

        for (var seed = 0; seed < 40; seed++)
        {
            var rng = new Random(seed);
            var count = rng.Next(0, seed % 4 == 0 ? 2500 : 60);
            var items = Enumerable.Range(0, count).Select(_ => (
                Bytes(rng, rng.Next(1, seed % 4 == 0 ? 40 : 4), keyAlphabet),
                Bytes(rng, dups ? rng.Next(1, 3) : rng.Next(0, 20), valueAlphabet)));
            var entries = Sorted(items, dups);

            var store = new MemoryPageStore();
            var info = BTreeBuilder.Build(store, entries, dups);
            if (seed % 4 == 0 && count > 2000)
                Assert.True(info.Height >= 2, $"seed {seed} height {info.Height}");
            var cursor = new BTreeReader(store, info).CreateCursor();
            var reference = new ReferenceCursor(entries, dups);

            for (var step = 0; step < 400; step++)
            {
                var key = Bytes(rng, rng.Next(1, 4), keyAlphabet);
                var op = rng.Next(8);
                bool expected, actual;
                switch (op)
                {
                    case 0:
                        expected = reference.SetKey(key);
                        actual = cursor.SetKey(key);
                        break;
                    case 1:
                        expected = reference.SetRange(key);
                        actual = cursor.SetRange(key);
                        break;
                    case 2:
                        expected = reference.MoveFirst();
                        actual = cursor.MoveFirst();
                        break;
                    case 3:
                        expected = reference.MoveLast();
                        actual = cursor.MoveLast();
                        break;
                    case 4 or 5:
                        expected = reference.MoveNext();
                        actual = cursor.MoveNext();
                        break;
                    case 6:
                        expected = reference.MovePrevious();
                        actual = cursor.MovePrevious();
                        break;
                    default:
                        expected = reference.MoveNextDuplicate();
                        actual = cursor.MoveNextDuplicate();
                        break;
                }

                var context = $"seed {seed} step {step} op {op}";
                Assert.True(expected == actual, context);
                Assert.True(reference.IsPositioned == cursor.IsPositioned, context);
                if (reference.IsPositioned)
                {
                    Assert.True(reference.Key.AsSpan().SequenceEqual(cursor.Key), context + " key");
                    Assert.True(reference.Value.AsSpan().SequenceEqual(cursor.Value), context + " value");
                }
            }
        }
    }

    [Fact]
    public void Duplicate_trees_keep_all_values_of_a_key_across_leaf_boundaries()
    {
        var items = new List<(byte[], byte[])>();
        for (var v = 0; v < 3000; v++)
            items.Add((B("same"), B($"{v:D5}-padding-to-fill-pages-quickly-{new string('x', 60)}")));
        items.Add((B("a"), B("1")));
        items.Add((B("zzz"), B("1")));

        var store = new MemoryPageStore();
        var entries = Sorted(items, dups: true);
        var info = BTreeBuilder.Build(store, entries, duplicates: true);
        var cursor = new BTreeReader(store, info).CreateCursor();

        Assert.True(info.Height >= 2);
        Assert.True(cursor.SetKey(B("same")));
        var count = 1;
        while (cursor.MoveNextDuplicate())
            count++;

        Assert.Equal(3000, count);
        Assert.Equal("same", Encoding.UTF8.GetString(cursor.Key));
        Assert.True(cursor.MoveNext());
        Assert.Equal("zzz", Encoding.UTF8.GetString(cursor.Key));
        Assert.True(new BTreeReader(store, info).TryGet(B("same"), out var smallest));
        Assert.StartsWith("00000", Encoding.UTF8.GetString(smallest), StringComparison.Ordinal);
    }

    [Fact]
    public void File_store_round_trips_across_reopen_and_detects_corruption()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "tree.pages");
        var entries = Sorted(Enumerable.Range(0, 3000).Select(i => (B($"key{i:D5}"), B($"v{i}"))), dups: false);

        TreeInfo info;
        using (var store = new FilePageStore(path))
        {
            info = BTreeBuilder.Build(store, entries, duplicates: false);
            store.Flush();
        }

        using (var store = new FilePageStore(path, cachePages: 4))
        {
            var tree = new BTreeReader(store, info);
            foreach (var entry in entries.Where((_, i) => i % 7 == 0))
            {
                Assert.True(tree.TryGet(entry.Key, out var value));
                Assert.Equal(entry.Value, value);
            }
        }

        var bytes = File.ReadAllBytes(path);
        bytes[(int)(info.Root * 4096) + 100] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        using var corrupt = new FilePageStore(path);
        Assert.Throws<InvalidDataException>(() => new BTreeReader(corrupt, info).TryGet(B("key00001"), out _));
    }

    [Fact]
    public void Readers_on_many_threads_see_consistent_results()
    {
        var entries = Sorted(Enumerable.Range(0, 4000).Select(i => (B($"key{i:D5}"), B($"v{i}"))), dups: false);
        var store = new MemoryPageStore();
        var tree = new BTreeReader(store, BTreeBuilder.Build(store, entries, duplicates: false));
        var failures = 0;

        Parallel.For(0, 8, t =>
        {
            var cursor = tree.CreateCursor();
            for (var i = t; i < 4000; i += 8)
            {
                if (!cursor.SetKey(entries[i].Key) || !cursor.Value.SequenceEqual(entries[i].Value))
                    Interlocked.Increment(ref failures);
            }
        });

        Assert.Equal(0, failures);
    }

    /// <summary>Contract semantics over a plain sorted list.</summary>
    private sealed class ReferenceCursor(List<KeyValuePair<byte[], byte[]>> entries, bool dups)
    {
        private int _index = -1;

        public bool IsPositioned => _index >= 0;

        public byte[] Key => entries[_index].Key;

        public byte[] Value => entries[_index].Value;

        public bool SetKey(byte[] key)
        {
            var i = entries.FindIndex(e => e.Key.AsSpan().SequenceCompareTo(key) >= 0);
            return Set(i >= 0 && entries[i].Key.AsSpan().SequenceEqual(key) ? i : -1);
        }

        public bool SetRange(byte[] key) => Set(entries.FindIndex(e => e.Key.AsSpan().SequenceCompareTo(key) >= 0));

        public bool MoveFirst() => Set(entries.Count > 0 ? 0 : -1);

        public bool MoveLast() => Set(entries.Count - 1);

        public bool MoveNext() => _index < 0 ? MoveFirst() : Set(_index + 1 < entries.Count ? _index + 1 : -1);

        public bool MovePrevious() => _index < 0 ? MoveLast() : Set(_index > 0 ? _index - 1 : -1);

        public bool MoveNextDuplicate()
        {
            if (!dups || _index < 0 || _index + 1 >= entries.Count || !entries[_index + 1].Key.AsSpan().SequenceEqual(entries[_index].Key))
                return false;
            _index++;
            return true;
        }

        private bool Set(int index)
        {
            _index = index;
            return index >= 0;
        }
    }
}
