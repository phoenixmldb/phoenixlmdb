using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace PhoenixLmdb.Engine;

/// <summary>Thrown when another process (or another engine in this process) already holds the database.</summary>
public sealed class KvDatabaseInUseException : IOException
{
    /// <summary>Creates the exception with a default message.</summary>
    public KvDatabaseInUseException() { }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What went wrong.</param>
    public KvDatabaseInUseException(string message) : base(message) { }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="innerException">The underlying exception.</param>
    public KvDatabaseInUseException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Coordinates processes sharing one database file through a sidecar directory, <c>&lt;file&gt;.locks</c>: an
/// exclusive writer lock file and a table of reader slots. A lock is an open file handle with FileShare.None,
/// which every platform enforces and the kernel releases when a process dies. Each reader process owns one slot
/// file and publishes the oldest snapshot it still reads in the shared table; the writer takes the minimum over
/// live slots before it reuses freed pages.
/// </summary>
internal sealed class ProcessCoordinator : IDisposable
{
    public const int SlotCount = 128;

    private const int SlotSize = 16;

    private static readonly ConcurrentDictionary<string, byte> OpenPaths =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _key;
    private readonly string? _directory;
    private readonly FileStream? _held;
    private readonly FileStream? _table;
    private readonly int _slot = -1;
    private bool _disposed;

    private ProcessCoordinator(string key, string? directory, FileStream? held, FileStream? table, int slot)
    {
        _key = key;
        _directory = directory;
        _held = held;
        _table = table;
        _slot = slot;
    }

    public static string LocksPathFor(string dataPath) => dataPath + ".locks";

    /// <summary>True when the lock directory could not be used, so the reader runs without any coordination.</summary>
    public bool Lockless => _table is null;

    public static ProcessCoordinator OpenWriter(string dataPath)
    {
        var key = Register(dataPath);
        FileStream? held = null;
        FileStream? table = null;
        try
        {
            var directory = LocksPathFor(dataPath);
            Directory.CreateDirectory(directory);
            try
            {
                held = HoldExclusively(Path.Combine(directory, "writer"), create: true);
            }
            catch (IOException ex)
            {
                throw new KvDatabaseInUseException($"'{dataPath}' is open for writing in another process.", ex);
            }

            table = OpenTable(directory);
            return new ProcessCoordinator(key, directory, held, table, -1);
        }
        catch
        {
            held?.Dispose();
            table?.Dispose();
            OpenPaths.TryRemove(key, out _);
            throw;
        }
    }

    public static ProcessCoordinator OpenReader(string dataPath)
    {
        var key = Register(dataPath);
        FileStream? held = null;
        FileStream? table = null;
        try
        {
            var directory = LocksPathFor(dataPath);
            try
            {
                Directory.CreateDirectory(directory);
                table = OpenTable(directory);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Read-only media: only safe while no writer exists.
                table?.Dispose();
                return new ProcessCoordinator(key, null, null, null, -1);
            }

            for (var slot = 0; slot < SlotCount; slot++)
            {
                try
                {
                    held = HoldExclusively(SlotPath(directory, slot), create: true);
                }
                catch (IOException)
                {
                    continue;
                }

                var coordinator = new ProcessCoordinator(key, directory, held, table, slot);
                coordinator.WriteSlot(0);
                return coordinator;
            }

            throw new IOException($"All {SlotCount} reader slots of '{dataPath}' are in use.");
        }
        catch
        {
            held?.Dispose();
            table?.Dispose();
            OpenPaths.TryRemove(key, out _);
            throw;
        }
    }

    /// <summary>Publishes the oldest snapshot this process reads, or clears the slot when it reads nothing.</summary>
    public void PublishReader(long? txnId)
    {
        if (_table is null || _slot < 0)
            return;

        WriteSlot(txnId is { } txn ? txn + 1 : 0);
    }

    /// <summary>Oldest snapshot pinned by a live reader in another process, or null if there is none.</summary>
    public long? MinExternalReader()
    {
        if (_table is null)
            return null;

        Span<byte> data = stackalloc byte[SlotCount * SlotSize];
        data.Clear();
        var handle = _table.SafeFileHandle;
        var filled = 0;
        while (filled < data.Length)
        {
            var read = RandomAccess.Read(handle, data[filled..], filled);
            if (read == 0)
                break;
            filled += read;
        }

        long? min = null;
        for (var slot = 0; slot < SlotCount; slot++)
        {
            var entry = data.Slice(slot * SlotSize, SlotSize);
            var stored = BinaryPrimitives.ReadInt64LittleEndian(entry);
            var check = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            if (stored == 0 && check == 0)
                continue;

            if (!IsHeld(slot))
                continue;

            // A torn entry is treated as pinning everything.
            var txn = stored != 0 && check == ~stored ? stored - 1 : 0;
            min = min is { } current ? Math.Min(current, txn) : txn;
        }

        return min;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            if (_slot >= 0)
                WriteSlot(0);
        }
        finally
        {
            _held?.Dispose();
            _table?.Dispose();
            OpenPaths.TryRemove(_key, out _);
        }
    }

    private static string Register(string dataPath)
    {
        var key = Path.GetFullPath(dataPath);
        if (!OpenPaths.TryAdd(key, 0))
            throw new KvDatabaseInUseException($"'{dataPath}' is already open in this process.");
        return key;
    }

    private static string SlotPath(string directory, int slot) =>
        Path.Combine(directory, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"slot-{slot:D3}"));

    private static FileStream HoldExclusively(string path, bool create) =>
        new(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);

    private static FileStream OpenTable(string directory) =>
        new(Path.Combine(directory, "slots"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.None);

    private bool IsHeld(int slot)
    {
        try
        {
            using var probe = HoldExclusively(SlotPath(_directory!, slot), create: false);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private void WriteSlot(long stored)
    {
        Span<byte> entry = stackalloc byte[SlotSize];
        BinaryPrimitives.WriteInt64LittleEndian(entry, stored);
        BinaryPrimitives.WriteInt64LittleEndian(entry[8..], stored == 0 ? 0 : ~stored);
        RandomAccess.Write(_table!.SafeFileHandle, entry, (long)_slot * SlotSize);
    }
}
