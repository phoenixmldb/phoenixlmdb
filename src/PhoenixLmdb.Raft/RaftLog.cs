using System.Buffers.Binary;
using System.Text;

namespace PhoenixLmdb.Raft;

/// <summary>A Raft log entry. <see cref="Index"/> is 1-based.</summary>
public sealed record RaftLogEntry(long Index, long Term, long TimestampMs, byte Type, ReadOnlyMemory<byte> Data);

/// <summary>The state Raft must persist before answering an RPC: current term and vote.</summary>
public sealed record RaftHardState(long CurrentTerm, string? VotedFor);

/// <summary>
/// A durable, managed Raft log plus its hard state (current term and vote).
/// </summary>
/// <remarks>
/// <para>
/// Every mutating call is fsynced before it returns, because Raft acknowledges RPCs on the strength
/// of it: an acknowledged entry must survive a crash, and a forgotten vote lets a node vote twice
/// in one term.
/// </para>
/// <para>
/// Entries are contiguous from <see cref="FirstIndex"/> (1 until the log is compacted); <see cref="Append"/> only accepts <c>LastIndex + 1</c>.
/// A conflicting suffix must be removed with <see cref="TruncateFrom"/> first. The term and vote
/// are written as one record so they can never be persisted separately.
/// </para>
/// <para>
/// <see cref="CompactThrough"/> discards a prefix once a snapshot covers it. The log is rewritten to a
/// temporary file whose first record names the last discarded index and term, then renamed over
/// <c>log.dat</c>, so a crash leaves either the old or the new log.
/// </para>
/// <para>
/// Files: <c>log.dat</c> (entries) and <c>state.dat</c> (hard state, last valid record wins).
/// A torn tail from a crash is trimmed on open; mid-file corruption throws
/// <see cref="InvalidDataException"/>. Newly created files are not directory-fsynced, since .NET
/// offers no portable way to do so.
/// </para>
/// <para>All members are thread-safe; operations are serialized.</para>
/// </remarks>
public sealed class RaftLog : IDisposable
{
    private const int EntryHeader = 25;

    private readonly Lock _gate = new();
    private const int BaseRecordSize = 16;

    private readonly string _logPath;
    private RecordFile _entries;
    private readonly RecordFile _state;
    private readonly List<long> _offsets = [];
    private readonly List<long> _terms = [];
    private long _base;
    private long _baseTerm;
    private RaftHardState? _hardState;
    private bool _disposed;

    /// <summary>Opens the log in <paramref name="directory"/>, creating it if needed, and recovers from a torn tail left by a crash.</summary>
    /// <param name="directory">Directory holding <c>log.dat</c> and <c>state.dat</c>.</param>
    /// <exception cref="InvalidDataException">The files are corrupted before their tail, or entries are not contiguous.</exception>
    public RaftLog(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Directory.CreateDirectory(directory);

        _logPath = Path.Combine(directory, "log.dat");
        File.Delete(_logPath + ".tmp");
        _entries = OpenEntries();

        try
        {
            _state = RecordFile.Open(Path.Combine(directory, "state.dat"), (_, payload) => _hardState = DecodeState(payload));
        }
        catch
        {
            _entries.Dispose();
            throw;
        }
    }

    private RecordFile OpenEntries()
    {
        _base = 0;
        _baseTerm = 0;
        _offsets.Clear();
        _terms.Clear();
        return RecordFile.Open(_logPath, (offset, payload) =>
        {
            if (offset == 0 && payload.Length == BaseRecordSize)
            {
                _base = BinaryPrimitives.ReadInt64LittleEndian(payload);
                _baseTerm = BinaryPrimitives.ReadInt64LittleEndian(payload[8..]);
                return;
            }

            var entry = DecodeEntry(payload);
            var expected = _base + _offsets.Count + 1;
            if (entry.Index != expected)
                throw new InvalidDataException($"Log is not contiguous: expected index {expected}, found {entry.Index}.");
            _offsets.Add(offset);
            _terms.Add(entry.Term);
        });
    }

    private long Last => _base + _offsets.Count;

    /// <summary>The first index still held; entries below it were removed by <see cref="CompactThrough"/>.</summary>
    public long FirstIndex
    {
        get
        {
            lock (_gate)
                return _base + 1;
        }
    }

    /// <summary>The index of the last entry, or the last compacted index (0 for a new log) when the log holds no entries.</summary>
    public long LastIndex
    {
        get
        {
            lock (_gate)
                return Last;
        }
    }

    /// <summary>The term of the last entry, or of the last compacted index (0 for a new log) when the log holds no entries.</summary>
    public long LastTerm
    {
        get
        {
            lock (_gate)
                return _terms.Count == 0 ? _baseTerm : _terms[^1];
        }
    }

    /// <summary>Returns the term at <paramref name="index"/>, 0 for index 0, or null if absent. The last compacted index keeps its term.</summary>
    public long? GetTerm(long index)
    {
        lock (_gate)
        {
            if (index == 0)
                return 0;
            if (index == _base)
                return _baseTerm;
            return index > _base && index <= Last ? _terms[(int)(index - _base - 1)] : null;
        }
    }

    /// <summary>Appends one entry and fsyncs before returning; see <see cref="AppendRange"/> for the rules.</summary>
    /// <param name="entry">Entry whose index must be <c>LastIndex + 1</c> and whose term must not be lower than the previous term.</param>
    /// <exception cref="ArgumentException">The index or term is invalid.</exception>
    public void Append(RaftLogEntry entry) => AppendRange([entry]);

    /// <summary>Appends contiguous entries with a single fsync. All or nothing.</summary>
    public void AppendRange(IReadOnlyList<RaftLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return;

        lock (_gate)
        {
            ThrowIfDisposed();
            var expected = Last + 1;
            var previousTerm = _terms.Count == 0 ? _baseTerm : _terms[^1];
            foreach (var entry in entries)
            {
                if (entry.Index != expected)
                    throw new ArgumentException($"Entry index {entry.Index} is not the next index {expected}; truncate first.", nameof(entries));
                if (entry.Term < previousTerm)
                    throw new ArgumentException($"Entry term {entry.Term} is lower than the preceding term {previousTerm}.", nameof(entries));
                previousTerm = entry.Term;
                expected++;
            }

            var startLength = _entries.Length;
            var newOffsets = new List<long>(entries.Count);
            try
            {
                foreach (var entry in entries)
                    newOffsets.Add(_entries.Append(EncodeEntry(entry)));
                _entries.Flush();
            }
            catch
            {
                _entries.TruncateTo(startLength);
                throw;
            }

            _offsets.AddRange(newOffsets);
            foreach (var entry in entries)
                _terms.Add(entry.Term);
        }
    }

    /// <summary>Returns the entry at <paramref name="index"/>, or null if it is compacted or beyond <see cref="LastIndex"/>.</summary>
    /// <param name="index">1-based entry index.</param>
    public RaftLogEntry? GetEntry(long index)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return index > _base && index <= Last ? ReadEntry(index) : null;
        }
    }

    /// <summary>Returns up to <paramref name="maxCount"/> consecutive entries starting at <paramref name="startIndex"/> (raised to <see cref="FirstIndex"/> if lower); empty if none.</summary>
    /// <param name="startIndex">1-based index of the first entry to return.</param>
    /// <param name="maxCount">Maximum number of entries to return.</param>
    public IReadOnlyList<RaftLogEntry> GetEntriesFrom(long startIndex, int maxCount)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var result = new List<RaftLogEntry>();
            for (var index = Math.Max(startIndex, _base + 1); index <= Last && result.Count < maxCount; index++)
                result.Add(ReadEntry(index));
            return result;
        }
    }

    /// <summary>Removes <paramref name="fromIndex"/> and everything after it.</summary>
    public void TruncateFrom(long fromIndex)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            fromIndex = Math.Max(fromIndex, _base + 1);
            if (fromIndex > Last)
                return;

            var position = (int)(fromIndex - _base - 1);
            _entries.TruncateTo(_offsets[position]);
            _offsets.RemoveRange(position, _offsets.Count - position);
            _terms.RemoveRange(position, _terms.Count - position);
        }
    }

    /// <summary>
    /// Discards every entry up to and including <paramref name="index"/>, which a snapshot must already cover.
    /// The term at <paramref name="index"/> stays available so the next append can be checked against it.
    /// </summary>
    public void CompactThrough(long index)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (index <= _base)
                return;
            if (index > Last)
                throw new ArgumentOutOfRangeException(nameof(index), $"Index {index} is beyond the last index {Last}.");

            var position = (int)(index - _base);
            var term = _terms[position - 1];
            var temp = _logPath + ".tmp";
            File.Delete(temp);
            using (var next = RecordFile.Open(temp, static (_, _) => { }))
            {
                var header = new byte[BaseRecordSize];
                BinaryPrimitives.WriteInt64LittleEndian(header, index);
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), term);
                next.Append(header);
                for (var i = position; i < _offsets.Count; i++)
                    next.Append(_entries.Read(_offsets[i]));
                next.Flush();
            }

            _entries.Dispose();
            try
            {
                File.Move(temp, _logPath, overwrite: true);
            }
            finally
            {
                _entries = OpenEntries();
            }
        }
    }

    /// <summary>Persists the term and vote together. Returns only once durable.</summary>
    public void PersistState(long currentTerm, string? votedFor)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(currentTerm);

        lock (_gate)
        {
            ThrowIfDisposed();
            var vote = votedFor is null ? [] : Encoding.UTF8.GetBytes(votedFor);
            var payload = new byte[9 + vote.Length];
            BinaryPrimitives.WriteInt64LittleEndian(payload, currentTerm);
            payload[8] = votedFor is null ? (byte)0 : (byte)1;
            vote.CopyTo(payload.AsSpan(9));

            var startLength = _state.Length;
            try
            {
                _state.Append(payload);
                _state.Flush();
            }
            catch
            {
                _state.TruncateTo(startLength);
                throw;
            }

            _hardState = new RaftHardState(currentTerm, votedFor);
        }
    }

    /// <summary>Returns the last state written by <see cref="PersistState"/> (or recovered on open), or null if none was ever persisted.</summary>
    public RaftHardState? LoadState()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _hardState;
        }
    }

    /// <summary>Closes both files. Everything acknowledged earlier was already fsynced. Safe to call more than once.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _entries.Dispose();
            _state.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private RaftLogEntry ReadEntry(long index) => DecodeEntry(_entries.Read(_offsets[(int)(index - _base - 1)]));

    private static byte[] EncodeEntry(RaftLogEntry entry)
    {
        var buffer = new byte[EntryHeader + entry.Data.Length];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, entry.Index);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), entry.Term);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(16), entry.TimestampMs);
        buffer[24] = entry.Type;
        entry.Data.Span.CopyTo(buffer.AsSpan(EntryHeader));
        return buffer;
    }

    private static RaftLogEntry DecodeEntry(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < EntryHeader)
            throw new InvalidDataException($"Log entry is {payload.Length} bytes, shorter than its {EntryHeader}-byte header.");

        return new RaftLogEntry(
            BinaryPrimitives.ReadInt64LittleEndian(payload),
            BinaryPrimitives.ReadInt64LittleEndian(payload[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(payload[16..]),
            payload[24],
            payload[EntryHeader..].ToArray());
    }

    private static RaftHardState DecodeState(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 9)
            throw new InvalidDataException("Hard-state record is too short.");

        var term = BinaryPrimitives.ReadInt64LittleEndian(payload);
        return new RaftHardState(term, payload[8] == 0 ? null : Encoding.UTF8.GetString(payload[9..]));
    }
}
