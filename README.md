# PhoenixLmdb

A managed (C#, NativeAOT-friendly) ordered key-value storage engine intended to replace native LMDB
behind PhoenixmlDb's storage layer.

## Design decisions

- **Single process, multi-threaded.** One writer at a time plus lock-free MVCC snapshot readers.
  Multi-device sharing is handled by Raft replication over gRPC, so there is no cross-process
  locking or shared-memory reader table.
- **Logical compatibility, not file compatibility.** LMDB (through LightningDB) is the *oracle* for
  observable behaviour; the on-disk format is our own. Existing LMDB data would need an export/import tool.
- **Duplicates are (key, value) pairs** ordered by key and then value, for the secondary indexes that
  use `DUPSORT` today. Values in duplicate databases are 1..511 bytes.
- **Targets:** `net10.0`, plus `net11.0` automatically when an 11.x SDK is installed.

## Layout

| Path | Purpose |
|---|---|
| `src/PhoenixLmdb` | The engine contract (`IKvEngine`, `IKvTransaction`, `IKvCursor`) and, later, the engine |
| `src/PhoenixLmdb.Raft` | Managed Raft log and hard state (term/vote): CRC-framed append-only files, fsync before return, torn-tail recovery, atomic prefix compaction (`CompactThrough`) |
| `src/PhoenixLmdb/Tree` | Page format, page stores (memory, file+LRU), immutable bulk builder, B+tree reader and cursor |
| `src/PhoenixLmdb/Engine` | `ManagedKvEngine`: copy-on-write B+tree, alternating meta pages with atomic commit, reader-aware free list, named plain/duplicate databases |
| `tests/PhoenixLmdb.Tests` | Tree tests (reference-cursor differential, overflow values, multi-level trees, file corruption) and crash-injection tests (crash at every write/flush with whole/lost/torn page outcomes) |
| `tests/PhoenixLmdb.Raft.Tests` | Crash-cut (every byte offset), corruption, and randomized model tests for the Raft log |
| `tests/PhoenixLmdb.Conformance` | Contract tests and the differential fuzzer |
| `tests/.../Engines/Model*` | Naive in-memory reference engine (executable spec) |
| `tests/.../Engines/Lightning*` | LightningDB adapter used as the oracle |

## Testing

```sh
dotnet test
PHOENIXLMDB_FUZZ_SEEDS=1500 dotnet test   # longer soak
```

`KvEngineConformanceTests` runs against both the model and LMDB. `DifferentialFuzzTests` runs the same
seeded random operation sequence on both and reports the first diverging trace line. Any new engine
should be added as another subclass of the conformance suite and another side of the fuzzer.

### NativeAOT smoke test

`tests/PhoenixLmdb.AotSmoke` is a console app that exercises open, bulk insert, point reads, ordered scans,
duplicates, snapshot isolation, concurrent readers, the in-process double-open guard, reopen and read-only
open, and exits non-zero on any failure. Publish it as a native binary and run it:

```sh
dotnet publish tests/PhoenixLmdb.AotSmoke -f net10.0 -r linux-x64 -c Release -o out
./out/PhoenixLmdb.AotSmoke
```

The publish produces no trim or AOT warnings (about 2 MB binary). Verified on linux-x64 only.

## Contract points discovered via the oracle

- Empty values are rejected in duplicate databases (`MDB_BAD_VALSIZE`).
- `NoOverwrite` in a duplicate database fails when the key exists, regardless of value.

## Cross-process access

One writer process plus any number of read-only reader processes (`ManagedKvEngine.OpenReadOnly`).

- A sidecar directory `<file>.locks/` holds the writer lock, 128 reader slot files and a slot table. Locks are file handles opened with `FileShare.None`, so the kernel releases them when a process dies.
- A reader publishes the txn it pins; the writer never reuses pages freed at or after the oldest published txn. Dead readers are detected by probing their slot file.
- A second writer, or a second open of the same path in one process, throws `KvDatabaseInUseException`.
- Through the PhoenixmlDb adapter, use `ManagedStorageOptions { ReadOnly = true }`; `IsReadOnly` then reports `true`.
- Read-only engines cannot write, create databases or `CopyTo`. If the lock directory is unusable the reader runs lockless (safe only with no writer).
- Limits: 128 reader processes. Tested on Linux only; Windows and macOS are untested.

## PhoenixmlDb adapter

`src/PhoenixLmdb.PhoenixmlDb` implements `PhoenixmlDb.Core.Storage.IStorageEngine` (`ManagedStorageEngine`) over the
managed engine. Differences from the LMDB wrapper: Integer/Reverse key and duplicate options throw
`NotSupportedException`; `NoOverwrite`/`NoDuplicateData` rejections throw `StorageKeyExistsException`; `Append*` is a
plain put; `BackupTo`/`SnapshotAsync` copy the file under the writer lock and ignore `compact`;
`ManagedStorageEngine.RestoreFromSnapshotAsync` restores a snapshot. To use it, `DocumentDatabase` and `LmdbRaftLog`
in PhoenixmlDb must accept an injected `IStorageEngine` instead of constructing `LmdbStorageEngine`, and the
`GetUsage()` call must go through `GetStatistics()`.

## Benchmarks

`benchmarks/PhoenixLmdb.Benchmarks` compares `ManagedKvEngine` with LightningDB (both fully durable) using BenchmarkDotNet.
Point `PHOENIXLMDB_BENCH_DIR` at a real disk (tmpfs makes fsync free):

```
PHOENIXLMDB_BENCH_DIR=~/.cache/plmdb-bench dotnet run -c Release -f net10.0 --project benchmarks/PhoenixLmdb.Benchmarks -- --filter '*ReadBenchmarks*'
```
