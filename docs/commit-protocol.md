# Commit protocol, recovery and concurrency

How `ManagedKvEngine` stays consistent across crashes and concurrent access. Companion to the
[file format](file-format.md). Code: `Engine/ManagedKvEngine.cs`, `Engine/ManagedKvTransaction.cs`,
`Tree/WritePages.cs`, `Engine/ProcessCoordinator.cs`.

## Model

- **One writer at a time**, any number of readers. A second write transaction waits for the first to finish.
- **Copy-on-write.** A write never modifies a page that belongs to a committed state. It copies each page on the path from
  the touched leaf to the root (and to the catalog), so the previous commit stays whole on disk.
- **Snapshot readers.** A read transaction pins the committed state at the moment it begins and never blocks, or is
  blocked by, the writer. Spans returned by reads stay valid until the transaction ends (or, in a write transaction,
  until the next write on it).
- **Every commit is durable.** There is no "no sync" mode: `Commit` returns only after the data is on stable storage.

## Commit

A write transaction builds its new pages in memory and writes nothing until `Commit`. Then, with the writer lock held:

1. **Work out the free list.** Pages the transaction freed, plus the pages of the old free-list chain, become a new entry
   stamped with this transaction's id. Pages that were reusable but not consumed are trimmed off the end of the file where
   possible (`NextPage` moves down) and otherwise recorded as free for everyone (txn id `0`).
2. **Write the new free list** into reusable pages where it fits, appending only the remainder.
3. **Write all dirty pages**, sorted by page number, with runs of adjacent pages gathered into single writes.
4. **Flush** (`fdatasync` / `FlushFileBuffers` / `F_FULLFSYNC`; see the README's platform section).
5. **Write the meta page** for transaction `t` into slot `t & 1`.
6. **Flush again.** The commit is durable once this returns.
7. **Truncate** the file to `NextPage` pages if the tail became free, then publish the new state to readers in this
   process.

The meta page is written only after every page it refers to is durable, and it goes into the slot that does *not* hold the
latest commit. At every instant either the old or the new meta page is the valid, highest one.

### Failure during commit

If any step throws, the engine records the exception and **refuses further writes** ("must be reopened"). Reads of the
last good state keep working. This is deliberate: after a failed `fsync` the state of the file is unknown, so the only safe
continuation is to reopen and let recovery pick a commit.

## Recovery

`Open` reads both meta pages and takes the valid one with the higher transaction id. "Valid" means the right page type,
a matching checksum, the right magic and version, and the page size the file was created with.

- A torn or lost meta write leaves the other slot as the winner, i.e. the previous commit.
- Pages written for a commit that never got its meta page are simply beyond `NextPage` of the winning meta page (or are
  free-list pages of the old state, which the old state does not reference). They are unreachable and get overwritten.
- If neither meta page is valid and the file is longer than two pages, `Open` throws `InvalidDataException` instead of
  guessing. A file with no commits at all (up to two pages) is initialised as new.
- Free-list pages are read and their checksums verified, so corruption there is reported, not ignored.

The crash tests (`tests/PhoenixLmdb.Tests`) inject a crash at **every** write and flush of a commit, with each write
either complete, lost or torn, and check that reopening yields exactly the previous or the new committed state. Any change
to the format or this protocol must keep that test passing; see [CONTRIBUTING](../CONTRIBUTING.md).

## Page reuse and shrinking

A page freed by transaction `t` may still be visible to a reader whose snapshot is older than `t`. The writer computes a
**floor**: the oldest transaction id pinned by any reader, in this process or another (below), or the current transaction
if there are no readers. At the start of a write it makes pages from free-list entries with `txnId <= floor` available for
allocation. Allocation takes the lowest-numbered reusable page first, which keeps data toward the front of the file, so the
tail can be given back.

- A page allocated and then freed inside the same transaction was never visible to anyone and is recycled immediately.
- When the highest-numbered pages are all reusable, `NextPage` is lowered and the file is truncated, so deleting data can
  shrink it.
- A long-lived read transaction holds the floor down and therefore prevents reuse and shrinking. Keep read transactions
  short.
- Deletes remove empty pages and merge a page that falls below a quarter full into a neighbour when the two fit in one.

## Cross-process access

One writer process plus any number of **read-only** reader processes can share a file. The engine opened with `Open` is the
writer; `OpenReadOnly` is a reader. Coordination uses a sidecar directory `<file>.locks/`:

| File | Purpose |
|---|---|
| `writer` | Held open with `FileShare.None` by the writer. A second writer, in this or another process, gets `KvDatabaseInUseException`. |
| `slot-000` .. `slot-127` | One per reader process. A reader holds one open with `FileShare.None` to claim it. |
| `slots` | A 128 x 16-byte table. Entry `i` is the snapshot reader `i` has pinned. |

Holding a file with `FileShare.None` is enforced by every supported operating system and is released by the kernel if the
process dies, so there are no stale locks and no cleanup.

A slot entry is two `i64`s: `stored` and its bitwise complement. `stored` is the oldest pinned transaction id plus one
(`0` means "pins nothing"). A torn or inconsistent entry is read as "pins everything", which is safe. The writer ignores a
slot whose file is not currently held, which is how dead readers are detected.

**Reader protocol.** A reader process reads the latest meta page, publishes that transaction id in its slot, then re-reads
the meta page; if a newer commit landed in between it retries. Publishing *before* confirming means the writer cannot have
recycled the snapshot's pages in the gap. Each new transaction in the reader sees the latest commit at the moment it
begins; the reader clears its page cache whenever the latest commit or the oldest snapshot it has pinned changes, because
older pages may have been rewritten.

**Writer.** Before each write transaction, the writer takes the minimum of its own readers and every live slot to get the
floor above.

**Limits.** 128 reader processes per file. If the lock directory cannot be created or opened (read-only media) the reader
runs *lockless*, which is safe only while no process writes the file. Network file systems are not supported; the locking
and visibility semantics are not guaranteed there.

## Threading

- `IKvEngine` is thread-safe. Any number of threads can hold read transactions; one thread at a time holds the write
  transaction, and others calling `BeginTransaction(Write)` wait.
- A write transaction should be used from the thread that began it.
- Within a process the page cache is shared: a direct-mapped slot array in front of a concurrent dictionary lets cache hits
  avoid locks entirely. All mutations happen under one lock, and a slot is cleared whenever its page leaves the cache, so a
  hit is never stale. See also the README's ARM notes on memory ordering.
