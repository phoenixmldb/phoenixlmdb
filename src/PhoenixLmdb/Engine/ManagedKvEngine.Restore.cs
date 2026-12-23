namespace PhoenixLmdb.Engine;

public sealed partial class ManagedKvEngine
{
    /// <summary>
    /// Replaces the contents of every database with the contents of a snapshot written by <see cref="CopyTo"/>, in place and
    /// without closing the engine. The change is one commit: if the snapshot is invalid or anything else fails, the engine
    /// keeps its previous contents and the exception is thrown. Open handles stay valid, a read transaction that began
    /// earlier keeps seeing the old data, and write transactions wait. Databases the snapshot does not contain are emptied.
    /// </summary>
    /// <remarks>
    /// The snapshot is spooled to a temporary file and its contents are rebuilt into one write transaction, so memory use
    /// grows with the size of the data.
    /// </remarks>
    /// <param name="snapshot">The snapshot to read from the stream's current position to its end.</param>
    /// <param name="cancellationToken">Cancels the restore; the engine is left unchanged.</param>
    /// <exception cref="InvalidDataException">The stream is not a PhoenixLmdb snapshot.</exception>
    /// <exception cref="InvalidOperationException">A database has a different duplicate-values setting in the snapshot.</exception>
    /// <exception cref="NotSupportedException">The engine is read-only.</exception>
    public void RestoreContents(Stream snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_readOnly)
            throw new NotSupportedException("A read-only engine cannot be restored.");

        var temp = Path.Combine(Path.GetTempPath(), $"plmdb-restore-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = snapshot.Read(buffer)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    file.Write(buffer, 0, read);
                }
            }

            using var source = OpenReadOnly(temp, cachePages: 1024);
            using var sourceRead = source.BeginRead();
            using var tx = BeginWrite();
            tx.ReplaceContents(source.File, sourceRead.Snapshot.Catalog, cancellationToken);
            tx.Commit();
        }
        finally
        {
            System.IO.File.Delete(temp);
            var locks = ProcessCoordinator.LocksPathFor(temp);
            if (Directory.Exists(locks))
                Directory.Delete(locks, recursive: true);
        }
    }
}
