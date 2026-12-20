# Raft log

`PhoenixLmdb.Raft` provides `RaftLog`: a durable, managed log plus Raft's hard state (current term and vote). It replaces
the LMDB-backed log in PhoenixmlDb and does not use the key-value engine; it is a pair of append-only files. Code:
`src/PhoenixLmdb.Raft/RaftLog.cs` and `RecordFile.cs`.

## Guarantees

- **Every mutating call is durable when it returns.** Raft acknowledges an RPC on the strength of it: an acknowledged entry
  must survive a crash, and a forgotten vote would let a node vote twice in one term.
- The term and vote are stored as **one record**, so they can never be persisted separately.
- Entries are contiguous with non-decreasing terms. `Append` accepts only `LastIndex + 1`; a conflicting suffix must be
  removed with `TruncateFrom` first. `AppendRange` writes a batch with a single flush and is all-or-nothing.
- All members are thread-safe; operations are serialised.

## Files

A log directory holds two files:

| File | Contents |
|---|---|
| `log.dat` | The entries. After compaction, the first record names the last discarded index and term. |
| `state.dat` | Hard-state records, appended; the last valid one wins. |

Both are sequences of **records**:

```
[u32 length][u32 crc32(payload)][payload]      little-endian, CRC-32 (IEEE)
```

A payload is at most 64 MiB.

**Log entry payload** (25-byte header, then data):

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | Index (1-based) |
| 8 | 8 | Term |
| 16 | 8 | Timestamp, milliseconds |
| 24 | 1 | Entry type |
| 25 | n | Data |

**Base record** (first record of a compacted `log.dat`, 16 bytes): last discarded index (`i64`), its term (`i64`). The term
stays available so the next append can be checked against it.

**Hard-state payload:** term (`i64`), vote flag (`u8`: `0` = no vote), then the voted-for node id as UTF-8.

## Crash recovery

On open each file is scanned record by record:

- A record that is cut short, or whose checksum fails, **at the end of the file** is a torn tail from a crash mid-append. It
  is cut off and the file continues from the last good record.
- A bad record with more data *after* it is not something a torn write can produce. That is corruption, and `RaftLog`
  throws `InvalidDataException` rather than silently discarding entries the node had already acknowledged.
- An append that fails part-way is rolled back by truncating to the previous length.

## Compaction

`CompactThrough(index)` discards entries up to and including `index` once a snapshot covers them. The retained entries are
written to `log.dat.tmp` behind a base record, flushed, then renamed over `log.dat`, so a crash leaves either the old log or
the new one. A leftover `.tmp` file is deleted on open.

Nothing in this repository calls `CompactThrough`. PhoenixmlDb's own Raft log now compacts and its nodes send and
install snapshots (opt-in, `LogRetainEntries`; endpointsystems/phoenixml#351), but that log has its own
`CompactThroughAsync` on `IRaftLog`. This log is not yet behind that interface, so using it from PhoenixmlDb needs the
adapter (after endpointsystems/phoenixml#332) to map `CompactThroughAsync` onto `CompactThrough`, together with the
term the interface passes and this log does not store.

## Known limitation

Newly created files are not directory-fsynced, because .NET offers no portable way to do it. A crash immediately after the
very first creation of a log directory could in principle lose the directory entry. The record contents themselves are always
flushed.
