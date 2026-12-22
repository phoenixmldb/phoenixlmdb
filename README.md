# PhoenixLmdb

A managed (C#, NativeAOT-friendly) ordered key-value storage engine intended to replace native LMDB
behind PhoenixmlDb's storage layer. It is fully durable (two flushes per commit), crash-safe via copy-on-write and
atomic meta pages, and checked against LMDB with a differential fuzzer.

## Status: 0.1.0, early on purpose

The engine is feature-complete for what PhoenixmlDb needs and is tested harder than most 0.x software: a differential
fuzzer against LMDB, crash injection at every write and flush, cross-process stress tests, and physical power-loss tests
on Linux and Windows. It is numbered 0.1 because of what has *not* happened yet, not because of what is missing:

- **No production history.** The adapter has not yet run as the storage engine of a PhoenixmlDb host. Years of real
  workloads are what justify a 1.0, and a test suite cannot stand in for them.
- **The on-disk format is not frozen.** From 1.0 an existing file will always open; until then a format change is
  listed in the [changelog](https://github.com/phoenixmldb/phoenixlmdb/blob/main/CHANGELOG.md) and may need an export and import.
- **The API can still change** between minor versions while the first real users shape it.
- **Performance is close to LMDB, not equal.** Reads and scans are 1.2-1.3x, and puts 1.3-1.4x, the time of LMDB.
- **macOS has not been power-loss tested.** It is tested in CI, and relies on `F_FULLFSYNC`.

Use it where you can export your data and report what you find. The 1.0 criteria are in the changelog.

## Quick start

```csharp
using System.Text;
using PhoenixLmdb;
using PhoenixLmdb.Engine;

using var engine = ManagedKvEngine.Open("people.plmdb");
var people = engine.OpenDatabase("people");

using (var tx = engine.BeginTransaction(KvTransactionMode.Write))
{
    tx.Put(people, "ada"u8, "Ada Lovelace"u8);
    tx.Put(people, "alan"u8, "Alan Turing"u8);
    tx.Commit(); // durable when this returns
}

using (var tx = engine.BeginTransaction()) // read transaction: a stable snapshot
{
    if (tx.TryGet(people, "ada"u8, out var value))
        Console.WriteLine(Encoding.UTF8.GetString(value));

    using var cursor = tx.CreateCursor(people);
    for (var ok = cursor.SetRange("a"u8); ok; ok = cursor.MoveNext())
        Console.WriteLine($"{Encoding.UTF8.GetString(cursor.Key)} = {Encoding.UTF8.GetString(cursor.Value)}");
}
```

## Documentation

- [Architecture](https://github.com/phoenixmldb/phoenixlmdb/blob/main/docs/architecture.md): layers, packages, key decisions, test suites
- [File format](https://github.com/phoenixmldb/phoenixlmdb/blob/main/docs/file-format.md): on-disk format specification
- [Commit protocol](https://github.com/phoenixmldb/phoenixlmdb/blob/main/docs/commit-protocol.md): commit, recovery, page reuse, cross-process readers, threading
- [Raft log](https://github.com/phoenixmldb/phoenixlmdb/blob/main/docs/raft-log.md): record formats, durability and recovery of `RaftLog`
- [Contributing](https://github.com/phoenixmldb/phoenixlmdb/blob/main/CONTRIBUTING.md)

## License

PhoenixLmdb is source-available under the [Business Source License 1.1](https://github.com/phoenixmldb/phoenixlmdb/blob/main/LICENSE), not an open-source license.
Non-production use is free. Production use is free for personal projects and for open-source projects (the exact terms
are the Additional Use Grant in `LICENSE`); other production use needs a commercial license from Endpoint Systems:
<https://endpointsystems.com/contact>. Each release becomes available under Apache-2.0 four years after it is
published. Contributions are welcome under the agreement in [CONTRIBUTING.md](https://github.com/phoenixmldb/phoenixlmdb/blob/main/CONTRIBUTING.md).

## Design decisions

- **One writer, many readers.** One writer at a time plus lock-free MVCC snapshot readers, across
  threads and (read-only) across processes. Multi-device sharing is handled by Raft replication
  over gRPC, so there is no multi-writer or networked locking.
- **Logical compatibility, not file compatibility.** LMDB (through LightningDB) is the *oracle* for
  observable behaviour; the on-disk format is our own. Existing LMDB data would need an export/import tool.
- **Duplicates are (key, value) pairs** ordered by key and then value, for the secondary indexes that
  use `DUPSORT` today. Values in duplicate databases are 1..511 bytes.
- **Targets:** `net10.0`, plus `net11.0` (packed with an 11.x SDK). net11 (runtime 11.0.1) builds
  warning-free and passes every test suite and the NativeAOT smoke test locally; CI still runs net10 only. .NET 8 and 9
  are out of support and not targeted.

## Layout

| Path | Purpose |
|---|---|
| `src/PhoenixLmdb` | The engine contract (`IKvEngine`, `IKvTransaction`, `IKvCursor`) and the engine |
| `src/PhoenixLmdb.PhoenixmlDb` | Adapter implementing PhoenixmlDb's `IStorageEngine` |
| `tests/PhoenixLmdb.PhoenixmlDb.Tests` | Adapter tests |
| `tests/PhoenixLmdb.AotSmoke`, `tests/PhoenixLmdb.TestHost` | NativeAOT smoke test; helper process for cross-process tests |
| `benchmarks/PhoenixLmdb.Benchmarks` | BenchmarkDotNet comparison with LightningDB |
| `src/PhoenixLmdb.Raft` | Managed Raft log and hard state (term/vote): CRC-framed append-only files, fsync before return, torn-tail recovery, atomic prefix compaction (`CompactThrough`) |
| `src/PhoenixLmdb/Tree` | Page format, page stores (memory, file+cache), bulk builder, copy-on-write B+tree writer, reader and cursor |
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

The publish produces no trim or AOT warnings (about 2 MB binary). The CI AOT job runs it on Linux, Windows and macOS.

## Contract points discovered via the oracle

- Empty values are rejected in duplicate databases (`MDB_BAD_VALSIZE`).
- `NoOverwrite` in a duplicate database fails when the key exists, regardless of value.

## Durability by platform

Every commit flushes the data pages, then the meta page, with the platform's strongest flush: `fdatasync` on Linux,
`FlushFileBuffers` on Windows, and `fcntl(F_FULLFSYNC)` on macOS. macOS is the one to know about: plain `fsync` there
only reaches the drive's cache, and the runtime switched `RandomAccess.FlushToDisk` to `F_FULLFSYNC` in .NET 10 (with
an `fsync` fallback on file systems that reject it). That is one reason the project targets .NET 10 or later. It is
slower than Linux, but a committed transaction survives power loss. This is verified from the runtime source, not by
a test on a Mac.

On Windows this was tested with real power cuts (forced shutdowns on an NVMe Surface, with every acknowledged commit
recorded on a second machine). The normal path (`FlushFileBuffers` after the data pages and after the meta page) lost
nothing in 8 cuts. A faster variant that wrote the meta page through a `FILE_FLAG_WRITE_THROUGH` handle instead of the
second flush lost an acknowledged commit on its second cut, so the write-through flag is not relied on. A control run
with flushing disabled corrupted the database on its first cut, which shows the test reaches the drive. It is a small
sample on one drive, not proof.

## ARM and Android

Nothing in the engine depends on the CPU architecture, so ARM64 and 32-bit ARM need no special handling:

- The file format is explicitly little-endian (`BinaryPrimitives`) and is read through spans, so there are no
  unaligned or endian-dependent accesses. There is no memory-mapped I/O, so page-size differences (16 KB pages on
  Apple silicon and some Android devices) do not matter.
- ARM's weaker memory model is handled by publishing the lock-free page cache with `Volatile.Write` and reading it
  with `Volatile.Read` (release/acquire). Every other shared 64-bit field is read under the store lock or through
  `Volatile`, so 32-bit ARM cannot tear a value.
- Android reports `OperatingSystem.IsLinux() == false`, so commits use the runtime's `RandomAccess.FlushToDisk`,
  which is `fsync`. That is a full durable flush there, so the `fdatasync` shortcut is not needed.
- Apple-silicon macOS (the `macos-latest` CI runner) already runs the full suite. Android and 32-bit ARM are reviewed
  from the code, not run on a device. The Mobile project is still tabled.

## Cross-process access

One writer process plus any number of read-only reader processes (`ManagedKvEngine.OpenReadOnly`).

- A sidecar directory `<file>.locks/` holds the writer lock, 128 reader slot files and a slot table. Locks are file handles opened with `FileShare.None`, so the kernel releases them when a process dies.
- A reader publishes the txn it pins; the writer never reuses pages freed at or after the oldest published txn. Dead readers are detected by probing their slot file.
- A second writer, or a second open of the same path in one process, throws `KvDatabaseInUseException`.
- Through the PhoenixmlDb adapter, use `ManagedStorageOptions { ReadOnly = true }`; `IsReadOnly` then reports `true`.
- Read-only engines cannot write, create databases or `CopyTo`. If the lock directory is unusable the reader runs lockless (safe only with no writer).
- Limits: 128 reader processes. Exercised on Linux, Windows and macOS by the cross-process tests (separate writer and reader processes). Protocol details: [docs/commit-protocol.md](https://github.com/phoenixmldb/phoenixlmdb/blob/main/docs/commit-protocol.md).

## PhoenixmlDb adapter

`src/PhoenixLmdb.PhoenixmlDb` implements `PhoenixmlDb.Core.Storage.IStorageEngine` (`ManagedStorageEngine`) over the
managed engine. Differences from the LMDB wrapper: Integer/Reverse key and duplicate options throw
`NotSupportedException`; `NoOverwrite`/`NoDuplicateData` rejections throw `StorageKeyExistsException`; `Append*` is a
plain put; `BackupTo`/`SnapshotAsync` copy the file under the writer lock and ignore `compact`;
`ManagedStorageEngine.RestoreFromSnapshotAsync` restores a snapshot. To use it, `DocumentDatabase` and `LmdbRaftLog`
in PhoenixmlDb must accept an injected `IStorageEngine` instead of constructing `LmdbStorageEngine`, and the
`GetUsage()` call must go through `GetStatistics()` (tracked in endpointsystems/phoenixml#332).

## Benchmarks

`benchmarks/PhoenixLmdb.Benchmarks` compares `ManagedKvEngine` with LightningDB (both fully durable) using BenchmarkDotNet.
Point `PHOENIXLMDB_BENCH_DIR` at a real disk (tmpfs makes fsync free):

```
PHOENIXLMDB_BENCH_DIR=~/.cache/plmdb-bench dotnet run -c Release -f net10.0 --project benchmarks/PhoenixLmdb.Benchmarks -- --filter '*ReadBenchmarks*'
```

### Results

Managed vs. Lightning (LMDB), Linux NVMe, 100k entries, both engines fully durable, BenchmarkDotNet `--job short`.
The disk is noisy; treat anything within ~15% as a tie. Ratio is Managed / Lightning, so below 1.0 means Managed is
faster. **Update this table whenever the engine changes** (last run: 2026-12-18; reads re-measured after the page-cache fast path).

Regenerate with
`PHOENIXLMDB_BENCH_DIR=<dir on the target disk> dotnet run -c Release -f net10.0 --project benchmarks/PhoenixLmdb.Benchmarks -- --filter '*' --job short`.

| Category | Managed | Lightning | Ratio |
|---|---|---|---|
| 100k random puts, one transaction | 68 ms | 48 ms | 1.4 |
| 100k sequential puts | 42 ms | 31 ms | 1.3 |
| 100k puts into a duplicate database (10k keys x 10) | 55 ms | 51 ms | 1.1 |
| Overwrite 100k keys x 3 commits | 208 ms | 154 ms | 1.35 |
| 200 durable single-put commits | 2.61 s | 2.48 s | 1.05 (device-bound) |
| Churn, then 200 durable single-put commits | 2.70 s | 2.70 s | 1.0 |
| 100k read transactions, one get each | 39 ms | 30 ms | 1.3 |
| 100k point gets in one read transaction | 22.5 ms | 17.5 ms | 1.3 |
| Full forward scan, 100k keys | 0.82 ms | 0.70 ms | 1.2 |
| Duplicate-database cursor scan, 100k pairs | 0.67 ms | 0.87 ms | 0.8 |
| 10k range seeks + 10 steps each | 3.1 ms | 2.5 ms | 1.2 |
| 4 threads x 25k point gets | 5.2 ms | 4.5 ms | 1.15 |

Allocation: a read transaction costs about 100 B (Lightning: 128 B); scans allocate 800 B per run (Lightning: 304 B).
Known gaps: puts and overwrites (1.3-1.4x). Most of the put gap is JIT warm-up in a fresh process, not steady-state
speed: with the settings under Tuning, a warmed bulk load of 100k random puts is about 55-60 ms against Lightning's 45-50 ms.
What remains is inherent to the design: a sampling profile of warmed overwrites shows about 38% in the tree descent
itself (cache misses on scattered page arrays), 18% in allocating the 4 KB copy-on-write pages, 13% in key comparison and
10% in copying pages. Skipping the cell shuffle for same-size overwrites and larger GC budgets were both tried and made no
measurable difference. Page buffers are already recycled between write transactions (`PagePool`); storing cells
end-aligned, so inserts move half as many bytes, could close part of the rest.

### Tuning

- `ManagedStorageOptions.CachePages` (default 16384 pages) sizes the page cache; the cache holds written pages too, so
  a working set that fits in it never rereads the file.
- **JIT warm-up matters more than anything else for short-lived processes.** The engine is managed code, so with the
  default tiered-JIT settings the first few bulk loads of a process run at roughly half speed: loading 100k random
  entries took 125-165 ms for each of the first four loads, against about 60 ms once warmed up, while the native
  Lightning engine pays nothing. Disabling dynamic PGO and the call-counting delay removes almost all of it
  (78/62/59/63 ms for the same four loads). Set these in the host's `runtimeconfig.json` (or the equivalent MSBuild
  properties `<TieredPGO>false</TieredPGO>`):

  ```json
  "configProperties": {
    "System.Runtime.TieredPGO": false,
    "System.Runtime.TieredCompilation.CallCountingDelayMs": 0
  }
  ```

  `<TieredCompilation>false</TieredCompilation>` has a similar effect (55-79 ms) at the cost of slower startup for
  the rest of the application. NativeAOT and ReadyToRun-compiled hosts do not have this warm-up. Marking the engine's
  methods `AggressiveOptimization` was tried and did not help, so the library does not do it.
- Allocation-heavy bulk loads benefit from non-concurrent GC (`<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>`
  or `System.GC.Concurrent=false`); the effect is modest and was not reproducible on a noisy machine. Server GC made
  no difference here.

### Space reclamation

Deletes merge sparse pages, freed pages are reused by later transactions, and the file is truncated when its tail
becomes free. Pages are only reused once no reader, in this process or another, can still see them, so a long-lived
reader keeps the file from shrinking.
