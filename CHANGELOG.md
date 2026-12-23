# Changelog

All notable changes are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/), and versions
follow [Semantic Versioning](https://semver.org/). Until 1.0, the public API and the on-disk format can change between
minor versions; a change of the on-disk format is always listed here.

## [Unreleased]

## [0.2.1] - 2026-12-23

The on-disk format is unchanged from 0.2.0.

### Changed

- Many small commits are about 4x faster when syncs are cheap: the page cache no longer takes every lock of a
  `ConcurrentDictionary` (`Count`, `Keys`) on each eviction check. 10k one-document commits through PhoenixmlDb on tmpfs
  went from 987 ms to 225 ms (LMDB: 135 ms); on a disk where each sync costs milliseconds the gap was already closed.
- Write transactions reuse the cached buffers of pages no snapshot can see, and pool their scratch, free-list and
  overflow page buffers, instead of allocating new ones. A one-document commit now allocates about 8 KB instead of
  about 35 KB; on tmpfs 10k such commits take about 61 ms instead of 93 ms. Single-page writes use `pwrite` rather
  than a gather write.

### Criteria for 1.0

- The adapter has run as the storage engine of a PhoenixmlDb host through a real soak.
- The on-disk format and the public API have survived real use without a breaking change.
- A compatibility test opens files written by every earlier release.

## [0.2.0] - 2026-12-22

### Added

- `ManagedStorageEngine.RestoreContentsFromSnapshotAsync` (and `ManagedKvEngine.RestoreContents`) replace the contents of an
  open engine with a snapshot, in place and atomically: a failure keeps the old contents, open handles stay valid,
  readers that began earlier keep their view, and writers wait. Memory use grows with the size of the data.

### Changed

- The packages ship the BUSL-1.1 license as a `LICENSE` file; nuget.org does not accept it as a license expression.
- The README uses absolute links, so they resolve on nuget.org.

## [0.1.0] - 2026-12-20

First release. Three packages: `PhoenixLmdb` (the engine), `PhoenixLmdb.PhoenixmlDb` (the PhoenixmlDb `IStorageEngine`
adapter) and `PhoenixLmdb.Raft` (a durable Raft log).

### Engine (`PhoenixLmdb`)

- Managed, ordered MVCC key-value store: one writer, snapshot readers across threads and processes, copy-on-write
  B+tree, atomic meta pages, two flushes per commit.
- Cross-process readers (sidecar writer lock, reader slot table, read-only open); up to 128 reader processes.
- Space reclamation: sparse pages are merged on delete, and free tail pages are trimmed.
- NativeAOT compatible. Tested in CI on Linux (x64), Windows (x64) and macOS (Apple silicon).
- Tested against LMDB with a differential fuzzer, crash-injection tests, and cross-process stress tests. Power-loss
  tested on Linux and Windows; macOS relies on .NET 10's `F_FULLFSYNC` and has not been power-loss tested.
- Targets `net10.0` and `net11.0`.
- Data file extension `.plmdb`.
- The tree and page-file types are internal.

### Raft log (`PhoenixLmdb.Raft`)

- CRC-framed append-only files, fsync before return, torn-tail recovery, and atomic prefix compaction (`CompactThrough`).
- Nothing in this repository calls `CompactThrough` yet; see `docs/raft-log.md`.

### Adapter (`PhoenixLmdb.PhoenixmlDb`)

- `IStorageEngine` implementation over the engine, with engine statistics, a consistent file copy, and read-only open.
- Targets `PhoenixmlDb.Core` 2.9.0.

### Known gaps

- Performance against LMDB (Linux NVMe, 100k entries, both fully durable): puts and overwrites take 1.3-1.4x as long,
  mostly JIT warm-up in a fresh process (the README lists the runtime settings that remove it); point gets and scans take
  1.2-1.3x; durable single-put commits are at parity (device-bound); duplicate-database scans are faster (0.8x).
  Full table in the README.
- The adapter has not yet been run as the storage engine of a PhoenixmlDb host. PhoenixmlDb's Raft log has run on it in a
  throwaway branch: its 652 cluster tests pass, except 5 that read or write LMDB's file format directly. That run found
  that a cursor's `Delete` followed by `MoveNext` restarted at the first entry (fixed before this release; the cursor now
  continues from where the entry stood, as LMDB's does).

[Unreleased]: https://github.com/phoenixmldb/phoenixlmdb/compare/v0.2.1...HEAD
[0.2.1]: https://github.com/phoenixmldb/phoenixlmdb/releases/tag/v0.2.1
[0.2.0]: https://github.com/phoenixmldb/phoenixlmdb/releases/tag/v0.2.0
[0.1.0]: https://github.com/phoenixmldb/phoenixlmdb/releases/tag/v0.1.0
