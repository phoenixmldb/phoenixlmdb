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

## Power-loss test (the one that matters)

The recovery column above only kills the process. To test real power loss you need a second machine that records every commit
the writer acknowledged, and a forced shutdown of the test machine while it is writing. On a laptop or tablet that can't be
unplugged, a forced shutdown is the closest equivalent: hold the power button until the screen goes dark (about 20 to 30
seconds on a Surface). That cuts power without giving Windows any chance to flush.

**Receiver (any other machine on the network, e.g. the Linux box; keep it running for the whole test):**

```sh
dotnet run -c Release --project benchmarks/PhoenixLmdb.WinIoBench -- serve 5599 acks.txt
```

Make sure the receiver's firewall allows TCP port 5599 and note its IP address.

**Test machine, per mode.** Run the same command, then force a shutdown while it is printing commit counts, then boot and run
the same command again. Each run first verifies the previous run (PASS, or FAIL with the reason), then keeps writing:

```powershell
$env:PHOENIXLMDB_IO = "writethrough-meta"      # the mode under test; must match the mode argument
dotnet run -c Release --project benchmarks/PhoenixLmdb.WinIoBench -- cycle writethrough-meta C:\plmdb-power\wtm <receiver-ip>:5599 --fresh   # first run only
dotnet run -c Release --project benchmarks/PhoenixLmdb.WinIoBench -- cycle writethrough-meta C:\plmdb-power\wtm <receiver-ip>:5599          # every later run
```

Results accumulate in `powertest-results.txt` (in the folder you ran from) with a running tally per mode.

**Order and counts**
1. `nosync` (positive control, about 5 cycles): flushes are disabled, so it **must** report FAIL. If it passes, the forced
   shutdown is not reaching the drive's cache and the test proves nothing; stop and tell me.
2. `flush` (today's behaviour): about 20 cycles. This is the baseline and should always PASS.
3. `writethrough-meta`: about 20 cycles.
4. `writethrough` (optional, only if you want to know): about 20 cycles.

Vary the time between starting a run and cutting power (a second to a minute). Cut power while the counter is moving, not while
it is idle. Leave Windows' "Enable write caching on the device" ticked (the default) and do **not** tick "Turn off Windows
write-cache buffer flushing". Between modes use a different directory. Hand me `powertest-results.txt` when done.

A mode that passes about 20 cycles is evidence, not proof: a drive may lose its cache only under particular conditions. A
single FAIL in any mode other than `nosync` rules that mode out.

## Limits of this test

The recovery check kills the writer process, which proves nothing about power loss: killed-process writes still reach the OS
cache. The forced-shutdown test above is much stronger but still only samples a handful of power cuts on one drive. Do not
enable a write-through mode in production on the strength of these numbers alone.
