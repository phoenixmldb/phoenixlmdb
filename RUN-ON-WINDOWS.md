# Windows I/O experiment: how to run

Branch `win-io-experiment` adds experimental durability modes (selected by the `PHOENIXLMDB_IO` environment variable) and a
tool that times them and checks that no acknowledged commit is lost when the writer process is killed. Nothing changes
unless the variable is set. This file is only on the experiment branch.

## Run it

Requires the .NET 10 SDK (`dotnet --version`) and git. From a clone of `https://github.com/phoenixmldb/phoenixlmdb.git`:

```powershell
git fetch origin win-io-experiment
git checkout win-io-experiment
$env:PHOENIXLMDB_BENCH_DIR = "C:\plmdb-bench"     # a folder on the drive you want to measure
New-Item -ItemType Directory -Force $env:PHOENIXLMDB_BENCH_DIR | Out-Null
dotnet run -c Release --project benchmarks/PhoenixLmdb.WinIoBench | Tee-Object results.txt
```

It takes about a minute. The first build restores packages, including the LightningDB native library used as the reference.

## What it prints

One row per mode: milliseconds per commit for commits of 1, 100 and 5000 puts, and a recovery verdict (`ok`, `LOST ...` or
`ERROR ...`). A `LOST` verdict in any mode means that mode must not be used.

| Mode | Meaning |
|---|---|
| `flush` | Today's behaviour: normal writes plus two `FlushFileBuffers` calls per commit |
| `writethrough` | Data handle opened with `FILE_FLAG_WRITE_THROUGH`; flushes skipped |
| `writethrough+flush` | Same handle, flushes still issued (control) |
| `writethrough-meta` | One flush for data pages, then the meta page through a second write-through handle (no second flush) |
| `overlapped` | Write-through plus asynchronous I/O: a commit's pages are written in parallel and flushes are skipped (what LMDB does on Windows) |
| `lightning` | LMDB through LightningDB, fully durable, for comparison |

## Please also report

- The drive type (HDD, SATA SSD or NVMe), whether the write cache is on (Device Manager > Disk > Policies) and the Windows version.
- Run it twice: the first run may include antivirus scans of new files.

## Limits of this test

The recovery check kills the writer process, which proves nothing about power loss: killed-process writes still reach the OS
cache. A power-loss test (pulling the plug or resetting a VM mid-run) is the only way to check that a mode is durable on
the device itself. Do not enable a write-through mode in production on the strength of these numbers alone.
