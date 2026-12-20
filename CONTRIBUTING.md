# Contributing

PhoenixLmdb is source-available under the Business Source License 1.1 (see `LICENSE`), and Endpoint Systems also
offers it under a commercial license. To keep that possible, every contribution has to be licensable by Endpoint
Systems under both.

## Contributor agreement

By opening a pull request or otherwise submitting a contribution, you confirm that:

1. You wrote the contribution, or have the right to submit it, and it does not include code under terms that conflict
   with this project's license.
2. You license the contribution to Endpoint Systems under a perpetual, worldwide, non-exclusive, royalty-free,
   irrevocable license to use, reproduce, modify, sublicense and distribute it, including under licenses other than
   the one this project currently uses (for example the commercial license, or the Apache-2.0 Change License).
3. You keep the copyright in your contribution.

Add a `Signed-off-by: Your Name <you@example.com>` line to each commit (`git commit -s`) to record your agreement.

## Before you start

Open an issue for anything beyond a small fix so the approach can be agreed first. Changes to the storage format or
the commit protocol need a test that crashes at every write and flush (see `CrashRecoveryTests`).

## Releasing

Packages are built by hand, never from a pull request, and only after the manual `ci` workflow has passed on the commit
being released (Linux, Windows and macOS).

1. Set `<Version>` in `src/Directory.Build.props` and move the `[Unreleased]` entries of `CHANGELOG.md` under that
   version. A change to the on-disk format is listed there.
2. Pack with the target pinned, so that a newer SDK on the machine cannot add a target the release was not tested on:
   `dotnet pack PhoenixLmdb.slnx -c Release -p:TargetFrameworks=net10.0 -o artifacts`
3. Inspect `artifacts/*.nupkg` (target folders, dependencies, license, readme), then tag the commit `v<version>` and
   push the packages.

Pre-release versions (`-preview.N`) are published until the adapter has run as the storage engine of a PhoenixmlDb host.
