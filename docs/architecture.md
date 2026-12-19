# Architecture

PhoenixLmdb is a managed (C#, NativeAOT-friendly) ordered key-value storage engine that replaces native LMDB behind
PhoenixmlDb. It targets `net10.0` (and `net11.0` when an 11.x SDK is installed) on Windows, Linux and macOS.

## Packages

| Project | Purpose |
|---|---|
| `src/PhoenixLmdb` | The engine contract (`IKvEngine`, `IKvTransaction`, `IKvCursor`) and `ManagedKvEngine`, the copy-on-write B+tree implementation |
| `src/PhoenixLmdb.Raft` | `RaftLog`: durable Raft log and hard state, independent of the key-value engine |
| `src/PhoenixLmdb.PhoenixmlDb` | `ManagedStorageEngine`: adapts the engine to PhoenixmlDb's `IStorageEngine` |

## Layers

```
 IKvEngine / IKvTransaction / IKvCursor          public contract
              |
        ManagedKvEngine                          commit, recovery, free list, readers, cross-process
        ManagedKvTransaction, ManagedKvCursor    named databases, plain and duplicate
              |
   BTreeWriter  BTreeReader  BTreeCursor         copy-on-write mutation, lookup, ordered iteration
        PageEdit  PageFormat  WritePages         byte-level page edits, layout, per-transaction page view
              |
   IPageFile: FilePageStore | MemoryPageStore    page I/O, checksums, cache, flush, truncate
```

- **Contract.** A small interface in terms of byte spans: named databases, `TryGet`/`Put`/`Delete`, a cursor, and commit or
  abort. Keys are bytewise-ordered, 1 to 511 bytes. Duplicate databases hold (key, value) pairs ordered by key then
  value. Behaviour is defined by an executable model and checked against LightningDB (see Testing below).
- **Engine.** Owns the committed state, the writer lock, the reader table, the free list and the commit protocol. See
  [Commit protocol](commit-protocol.md).
- **Tree.** Immutable pages, edited by copy. `BTreeWriter` rewrites the path from a leaf to the root, splitting full pages
  and merging sparse ones. `PageEdit` does the cell-level work directly on page bytes to avoid re-encoding whole pages.
  `BTreeReader`/`BTreeCursor` read through any `IPageReader`; point lookups have an allocation-free fast path. The tree and
  page-file types are internal: the public surface is the contract and the engine.
- **Page file.** `FilePageStore` reads and writes pages with positional I/O (no memory mapping), verifies each page's
  checksum on read, caches pages in memory, and flushes with the strongest per-platform primitive. `MemoryPageStore` is a
  volatile stand-in used by tests and `OpenInMemory`. A custom `IPageFile` can be passed to the `ManagedKvEngine`
  constructor, which is how the crash tests inject failures.

## Key decisions

- **Logical, not file, compatibility with LMDB.** LMDB is the oracle for observable behaviour. The on-disk format is our
  own ([File format](file-format.md)), so existing LMDB files need an export and import.
- **Copy-on-write instead of a write-ahead log.** One commit record (a meta page) switches the whole database atomically,
  and there is no log to replay. The cost is write amplification along the tree path.
- **Always durable.** Every commit flushes twice. There is no unsafe fast mode; the Raft log relies on this.
- **One writer, snapshot readers.** Matches how PhoenixmlDb uses LMDB. Readers in other processes are supported; multiple
  writers and multi-device sharing are handled above this layer by Raft replication.
- **No memory mapping.** Positional reads plus an engine-managed cache avoid the portability and crash-semantics problems of
  mapped files, and work the same on every platform, including AOT and mobile.
- **No `unsafe` data-format code.** The format is read through spans and `BinaryPrimitives` (explicit little-endian), so it is
  portable across CPU architectures.

## Testing

| Suite | What it covers |
|---|---|
| `tests/PhoenixLmdb.Conformance` | Contract tests run on the model, LightningDB and the managed engine, plus a differential fuzzer that replays the same seeded operation sequence on each and reports the first diverging line; stress tests for large workloads, readers during commits and file growth |
| `tests/PhoenixLmdb.Tests` | Tree and engine tests: overflow values, multi-level trees, corruption, cross-process readers and writers (via `PhoenixLmdb.TestHost`), and crash injection at every write and flush with whole, lost and torn pages |
| `tests/PhoenixLmdb.Raft.Tests` | Crash cuts at every byte offset, corruption, and randomised model tests for the log |
| `tests/PhoenixLmdb.PhoenixmlDb.Tests` | The adapter |
| `tests/PhoenixLmdb.AotSmoke` | A NativeAOT-published console app that exercises the engine end to end |
| `benchmarks/PhoenixLmdb.Benchmarks` | BenchmarkDotNet comparison with LightningDB |

See the README for how to run them and for current benchmark results.
