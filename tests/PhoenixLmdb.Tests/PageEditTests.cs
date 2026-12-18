using System.Buffers.Binary;
using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Tests;

public class PageEditTests
{
    private const int PageSize = 4096;

    [Fact]
    public void Splice_matches_a_list_model_for_random_edits()
    {
        var random = new Random(11);
        var model = new List<byte[]> { Cell(random) };
        var page = Build(model);
        var dest = new byte[PageSize];

        for (var step = 0; step < 3000; step++)
        {
            var index = random.Next(model.Count + 1);
            var remove = random.Next(Math.Min(3, model.Count - index + 1));
            var cell = random.Next(4) == 0 ? [] : Cell(random);

            var expected = new List<byte[]>(model);
            expected.RemoveRange(index, remove);
            if (cell.Length > 0)
                expected.Insert(index, cell);

            var fits = Size(expected) <= PageSize && expected.Count > 0;
            Assert.Equal(fits, PageEdit.TrySplice(page, index, remove, cell, dest));
            if (!fits)
                continue;

            model = expected;
            page = (byte[])dest.Clone();
            Assert.Equal(Build(model), page);
        }
    }

    [Fact]
    public void In_place_splice_matches_a_list_model_for_random_edits()
    {
        var random = new Random(23);
        var model = new List<byte[]> { Cell(random) };
        var page = Build(model);
        var offsets = new byte[PageSize];

        for (var step = 0; step < 5000; step++)
        {
            var index = random.Next(model.Count + 1);
            var remove = random.Next(Math.Min(3, model.Count - index + 1));
            var cell = random.Next(4) == 0 ? [] : Cell(random);
            var second = cell.Length > 0 && random.Next(4) == 0 ? Cell(random) : [];

            var expected = new List<byte[]>(model);
            expected.RemoveRange(index, remove);
            var at = index;
            foreach (var c in new[] { cell, second }.Where(c => c.Length > 0))
                expected.Insert(at++, c);

            var fits = Size(expected) <= PageSize && expected.Count > 0;
            var before = (byte[])page.Clone();
            Assert.Equal(fits, PageEdit.TrySpliceInPlace(page, index, remove, cell, offsets, second));
            if (!fits)
            {
                Assert.Equal(before, page);
                continue;
            }

            model = expected;
            Assert.Equal(Build(model), page);
        }
    }

    // Leaf cells with an inline value: [keyLen u16][flags 0][valueLen u32][key][value].
    private static byte[] Cell(Random random)
    {
        var key = new byte[random.Next(1, 40)];
        var value = new byte[random.Next(0, 300)];
        random.NextBytes(key);
        random.NextBytes(value);
        var cell = new byte[PageFormat.LeafCellFixed + key.Length + value.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(cell, (ushort)key.Length);
        BinaryPrimitives.WriteInt32LittleEndian(cell.AsSpan(3), value.Length);
        key.CopyTo(cell, PageFormat.LeafCellFixed);
        value.CopyTo(cell, PageFormat.LeafCellFixed + key.Length);
        return cell;
    }

    private static int Size(List<byte[]> cells) => PageFormat.HeaderSize + cells.Sum(c => c.Length + 2);

    private static byte[] Build(List<byte[]> cells)
    {
        var page = new byte[PageSize];
        if (cells.Count == 0)
            return page;

        PageFormat.WriteHeader(page, PageFormat.Leaf, cells.Count);
        var offset = PageFormat.HeaderSize + (2 * cells.Count);
        for (var i = 0; i < cells.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(PageFormat.HeaderSize + (2 * i)), (ushort)offset);
            cells[i].CopyTo(page, offset);
            offset += cells[i].Length;
        }

        return page;
    }
}
