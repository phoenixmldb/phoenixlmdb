using PhoenixLmdb.Tree;

namespace PhoenixLmdb.Tests;

/// <summary>
/// A page file with a volatile write buffer. Writes become durable only at <see cref="Flush"/>. At the chosen
/// operation (a page write or a flush) the process "crashes": every buffered write independently lands whole,
/// is lost, or lands torn, and the file refuses further use. <see cref="Reopen"/> returns what a restart would see.
/// </summary>
internal sealed class CrashPageFile : IPageFile
{
    public const string CrashMessage = "simulated crash";

    private readonly Dictionary<long, byte[]> _durable;
    private readonly List<(long Page, byte[] Data)> _buffered = [];
    private readonly int _crashAt;
    private readonly Random _rng;
    private bool _crashed;

    public CrashPageFile(int pageSize, int crashAt, int settleSeed, Dictionary<long, byte[]>? durable = null)
    {
        PageSize = pageSize;
        _crashAt = crashAt;
        _rng = new Random(settleSeed);
        _durable = durable ?? [];
    }

    public int PageSize { get; }

    public int Operations { get; private set; }

    public bool Crashed => _crashed;

    /// <summary>How many calls to <see cref="Truncate"/> actually removed pages.</summary>
    public int Truncations { get; private set; }

    public long PageCount => Math.Max(
        _durable.Count == 0 ? 0 : _durable.Keys.Max() + 1,
        _buffered.Count == 0 ? 0 : _buffered.Max(b => b.Page) + 1);

    public ReadOnlyMemory<byte> ReadPage(long pageNumber)
    {
        EnsureRunning();
        byte[]? data = null;
        foreach (var (page, bytes) in _buffered)
        {
            if (page == pageNumber)
                data = bytes;
        }

        data ??= _durable.TryGetValue(pageNumber, out var stored) ? stored : new byte[PageSize];
        // Like the real file store: a page that fails its checksum must never be handed to the engine.
        if (!PageFormat.Verify(data))
            throw new InvalidDataException($"Page {pageNumber} fails its checksum.");
        return data;
    }

    public void WritePage(long pageNumber, ReadOnlySpan<byte> page)
    {
        EnsureRunning();
        _buffered.Add((pageNumber, page.ToArray()));
        Tick();
    }

    public void Flush()
    {
        EnsureRunning();
        if (Tick())
            return;

        foreach (var (page, data) in _buffered)
            _durable[page] = data;
        _buffered.Clear();
    }

    /// <summary>Shrinks the file; the crash can land before the file is cut, in which case nothing changes.</summary>
    public void Truncate(long pageCount)
    {
        EnsureRunning();
        if (Tick())
            return;

        var cut = _durable.Keys.Where(k => k >= pageCount).ToList();
        if (cut.Count > 0)
            Truncations++;
        foreach (var page in cut)
            _durable.Remove(page);
        _buffered.RemoveAll(b => b.Page >= pageCount);
    }

    public void Dispose()
    {
    }

    /// <summary>The state a restarted process would find on disk.</summary>
    public CrashPageFile Reopen()
    {
        if (!_crashed)
        {
            // A clean stop still loses anything that was never flushed.
            _buffered.Clear();
        }

        return new CrashPageFile(PageSize, int.MaxValue, 0, _durable.ToDictionary(p => p.Key, p => p.Value));
    }

    private bool Tick()
    {
        if (++Operations != _crashAt)
            return false;

        Settle();
        _crashed = true;
        throw new IOException(CrashMessage);
    }

    private void EnsureRunning()
    {
        if (_crashed)
            throw new IOException(CrashMessage);
    }

    private void Settle()
    {
        foreach (var (page, data) in _buffered)
        {
            switch (_rng.Next(3))
            {
                case 0:
                    break;
                case 1:
                    _durable[page] = data;
                    break;
                default:
                    var torn = _durable.TryGetValue(page, out var old) ? (byte[])old.Clone() : new byte[PageSize];
                    var prefix = _rng.Next(1, PageSize);
                    data.AsSpan(0, prefix).CopyTo(torn);
                    _durable[page] = torn;
                    break;
            }
        }

        _buffered.Clear();
    }
}
