# File format (version 1)

This describes the `.plmdb` data file written by `ManagedKvEngine`. The format is PhoenixLmdb's own; it is **not**
compatible with LMDB's. The code that defines it is `Tree/PageFormat.cs`, `Engine/MetaPage.cs` and
`Engine/FreeEntry.cs`.

All integers are **little-endian**. The file is a sequence of fixed-size pages; page `n` starts at byte `n * pageSize`.

## Pages

The page size is a power of two from 4096 to 65536 bytes (default 4096). It is chosen when the file is created, stored
in the meta page, and cannot change afterwards. Pages 0 and 1 are meta pages; every other page is a tree page, an
overflow page, or unused (on the free list or past the end of the committed state).

Every page starts with an 8-byte header:

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | Page type: `1` leaf, `2` branch, `3` overflow, `4` meta |
| 1 | 1 | Reserved, `0` |
| 2 | 2 | Cell count (leaf and branch pages; `0` otherwise) |
| 4 | 4 | CRC-32 (IEEE) of bytes `8..pageSize` |

A page whose checksum does not match is treated as corrupt (`InvalidDataException`), except for meta pages, where an
invalid page just means "use the other one" (see [Commit protocol](commit-protocol.md)).

## Meta pages

The commit record. Pages 0 and 1 alternate: transaction `t` is written to page `t & 1`, so the previous commit is always
intact while the next one is being written. Body, after the 8-byte header:

| Offset | Size | Field |
|---|---|---|
| 8 | 8 | Magic `0x0031564B58464850` (ASCII `PHFXKV1` followed by a zero byte, little-endian) |
| 16 | 4 | Format version (`1`) |
| 20 | 4 | Page size |
| 24 | 8 | Transaction id |
| 32 | 8 | Catalog tree root page (`-1` if empty) |
| 40 | 4 | Catalog tree height |
| 44 | 8 | Catalog entry count |
| 52 | 8 | Next page: first page number never used by this commit or any earlier one |
| 60 | 8 | Free-list head page (`-1` if none) |
| 68 | 4 | Free-list length in bytes |

(Offsets are from the start of the page.) A meta page is valid only if its type, checksum, magic, version and page size
all match. When a file is opened the valid meta page with the higher transaction id wins. A brand-new file has transaction
`0`, an empty catalog and `NextPage = 2`.

## The catalog and named databases

A file holds any number of named databases. The **catalog** is itself a plain (non-duplicate) tree whose root is recorded
in the meta page. Each catalog entry maps a database name (UTF-8, 1 to 511 bytes) to a 21-byte value:

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | Root page (`-1` if empty) |
| 8 | 4 | Height (1 = a single leaf) |
| 12 | 8 | Entry count |
| 20 | 1 | `1` if the database allows duplicates, else `0` |

## Trees

Each database is a B+tree of leaf and branch pages. Keys are ordered bytewise (unsigned, a shorter prefix sorts first).
Both leaf and branch pages hold a cell offset array followed by the cells:

```
header (8) | offsets: count x u16 | cells | free space
```

Offsets are relative to the start of the page and list the cells in key order. Cells follow the offset array; readers
must locate a cell through its offset and must not assume anything about the order or gaps between cell bodies.

**Leaf cell**

| Size | Field |
|---|---|
| 2 | Key length (1..511) |
| 1 | Flags: `0` value stored inline, `1` value stored in an overflow chain |
| 4 | Value length |
| key length | Key |
| value length, or 8 | The value itself (flag `0`), or the first overflow page number (flag `1`) |

A value is stored inline up to `(pageSize - 8) / 2 - (2 + 7 + 511)` bytes, which guarantees two maximal entries always
fit in one leaf; longer values go to an overflow chain.

**Branch cell**

| Size | Field |
|---|---|
| 2 | Separator key length |
| 2 | Separator value length |
| 8 | Child page number |
| key length | Separator key |
| value length | Separator value |

A separator is the smallest entry in its child's subtree, so a lookup descends into the last cell whose separator is less
than or equal to the target.

**Duplicate databases** store one leaf entry per (key, value) pair, ordered by key and then value (both bytewise). Their
branch separators therefore carry the value too; in plain databases the separator value length is `0`. Values in a
duplicate database are 1 to 511 bytes and are always inline.

## Overflow pages

A value that does not fit inline is written as a singly linked chain of overflow pages:

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | Header (type `3`) |
| 8 | 8 | Next page number, `-1` at the end of the chain |
| 16 | `pageSize - 16` | Payload |

The value length comes from the leaf cell, so the last page is only partly used. The same chain layout stores the free
list.

## The free list

Pages that no committed state uses any more are recorded in a chain of overflow pages that starts at the free-list head
in the meta page. The chain holds `FreeListLength` bytes (the last page may carry zero padding) of:

```
entryCount: i32
entries: entryCount x { txnId: i64, pageCount: i32, pages: pageCount x i64 }
```

`txnId` is the transaction that released the pages: a reader whose snapshot is older than `txnId` may still see them,
so they are reusable only once every reader is at `txnId` or later. An entry with `txnId = 0` is free for everyone.
The pages of the current chain are not listed in it; the next commit writes a new chain and releases the old chain's
pages into the new list.

## Compatibility

The magic number and version in the meta page identify the format. A future change to anything described here needs a
new version number, a reader that refuses files it does not understand, and a crash-injection test that covers the new
commit steps (see [CONTRIBUTING](../CONTRIBUTING.md)). There is currently no upgrade path from LMDB data files; export
and import through the API.

## The sidecar directory

While a file is open for writing or read-only access in a coordinated mode, a directory `<file>.locks/` sits beside it.
It holds no database data, only lock files and the reader table described in
[Commit protocol: cross-process access](commit-protocol.md#cross-process-access). It can be deleted when no process has
the database open.
