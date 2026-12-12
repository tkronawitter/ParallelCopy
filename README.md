# ParallelCopy

[![CI](https://github.com/tkronawitter/ParallelCopy/actions/workflows/ci.yml/badge.svg)](https://github.com/tkronawitter/ParallelCopy/actions/workflows/ci.yml)

Copies single large files at maximum throughput by splitting them into parallel byte-range streams. Built for Windows Server environments with iSCSI/SAN and NFS datastores.

**Proof of concept: 3.9x speedup** with 4 threads (539 MiB/s vs 138 MiB/s for `Copy-Item`, 25 GiB file). See [POC_RESULTS.md](POC_RESULTS.md).

Why the tool exists and how it compares to other tools: [docs/RATIONALE.md](docs/RATIONALE.md).

## Requirements

- Windows Server 2012 R2 or later, or Windows 10/11
- .NET Framework 4.8. It is in-box from Windows Server 2022; install it on Server 2012 R2 to 2019
- Admin privileges recommended: they enable instant pre-allocation via `SetFileValidData`. The destination can then hold old disk content until every byte is written, see [Security notes](#security-notes)

## Install

The releases are not code signed yet, see [Code signing policy](#code-signing-policy). Check the download before you run it.

1. Download `ParallelCopy-<version>.zip` and `SHA256SUMS` from the [releases page](https://github.com/tkronawitter/ParallelCopy/releases).
2. Compare the hash of the zip with the line in `SHA256SUMS`. If they differ, do not run it; download again.

```powershell
Get-FileHash .\ParallelCopy-<version>.zip -Algorithm SHA256
```

3. Optional, with the GitHub CLI: confirm that the zip was built by this repository's workflow.

```powershell
gh attestation verify .\ParallelCopy-<version>.zip --repo tkronawitter/ParallelCopy
```

4. Unblock the zip, then extract it:

```powershell
Unblock-File .\ParallelCopy-<version>.zip
Expand-Archive .\ParallelCopy-<version>.zip -DestinationPath .\ParallelCopy
```

On Server 2012 R2, `Expand-Archive` needs WMF 5.1. Without it, extract the zip with Explorer.

Keep all extracted files together. The exe needs the DLLs and `ParallelCopy.exe.config` beside it.

## Security notes

- Instant pre-allocation can expose old disk content in the destination file until every byte is written, for example after an aborted copy. Copy only into directories that only operators can write to, or use `--zero-fill`.
- Antivirus or EDR heuristics may flag the tool. See [docs/antivirus-false-positives.md](docs/antivirus-false-positives.md).
- Details and how to report a vulnerability: [SECURITY.md](SECURITY.md).

## Uninstall

Delete the extracted folder. There is no installer. A copy can leave these files behind:

- `<dest>.parallelcopy.checkpoint` (and `.tmp`) next to the destination of an unfinished copy
- the logfile you passed with `--log`
- an unfinished destination file, which can hold old disk content (see [Security notes](#security-notes))

## Usage

```
ParallelCopy.exe --source <path> --dest <path> [options]
```

### Examples

```powershell
# Basic copy with defaults (8 threads, 16 MB buffer)
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf

# Copy + SHA256 verification
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --verify

# Dry run (show chunk plan, no data written)
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --dry-run

# Continue an interrupted copy and verify it
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --resume --verify

# Overwrite existing destination, 4 threads, with logfile
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --force --threads 4 --log C:\temp\copy.log

# Verify-only (compare existing source and dest without copying)
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --verify-only

# Silent mode (exit code only, for scripts)
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --quiet
```

### Options

| Option | Default | Description |
|--------|---------|-------------|
| `--source` | *required* | Source file path |
| `--dest` | *required* | Destination file path |
| `--threads` | 8 | Parallel streams (1-128) |
| `--buffer-mb` | 16 | Buffer per stream in MB (1-1024) |
| `--retries` | 3 | Retry attempts per chunk (0-100) |
| `--force` | false | Overwrite an existing destination and start over. Removes any checkpoint and never resumes |
| `--resume` | false | Continue an interrupted copy from its checkpoint, see [Resume](#resume-an-interrupted-copy) |
| `--no-checkpoint` | false | Write no checkpoint, so the run cannot be resumed. `--noresume` is an alias |
| `--delete-on-error` | false | Delete the destination after a failed chunk, an otherwise incomplete copy, or a size or hash mismatch of a copy run. Not applied on Ctrl+C (exit 6), or when pre-allocation fails. Not with `--no-prealloc` (exit code 3) |
| `--dry-run` | false | Validate + show chunk plan only. With `--resume` it also checks the checkpoint. It writes and removes nothing. Not allowed with `--prealloc-only` (exit code 3) |
| `--verify` | false | SHA256 verify after copy. Single-threaded per file; on multi-TB files it can take longer than the copy, see [Limits](docs/RATIONALE.md#limits) |
| `--verify-only` | false | SHA256 verify without copying |
| `--log` | | Write logfile to path |
| `--verbose` | false | Show detailed diagnostics |
| `--quiet` | false | Suppress progress and result output; use the exit code |
| `--overlapped` | false | Experimental: overlap read and write per chunk. Not benchmarked as faster than the default |
| `--prealloc-only` | false | Create and pre-allocate the destination, then exit. Needs `--dest` and `--size`, takes no `--source`. See [Push copies](#push-copies-to-a-unc-destination) |
| `--size` | 0 | Destination size in bytes, for `--prealloc-only`. See [Push copies](#push-copies-to-a-unc-destination) |
| `--no-prealloc` | false | Write into a destination that already exists at exactly the source size. See [Push copies](#push-copies-to-a-unc-destination) |
| `--require-svd` | false | Fail with exit 8 instead of falling back to the zero-fill pre-allocation when `SetFileValidData` does not take effect. See [Push copies](#push-copies-to-a-unc-destination) |
| `--zero-fill` | false | Pre-allocate by writing zeros instead of using `SetFileValidData`, without requesting `SeManageVolumePrivilege`. The destination never holds old disk content; the cost is one extra write of the full size before the copy. Not with `--require-svd`, `--no-prealloc` or `--resume` (exit code 3) |

The tool refuses a destination that is the source file under another name (exit code 3). On file systems without file IDs it compares resolved paths only, see [SECURITY.md](SECURITY.md#paths-links-and-reparse-points).

### Resume an interrupted copy

ParallelCopy records each finished chunk in `<dest>.parallelcopy.checkpoint`. To continue an interrupted copy, run the same command with `--resume` instead of `--force`:

```powershell
ParallelCopy.exe --source D:\backups\db.mdf --dest E:\restore\db.mdf --resume --verify
```

`--resume` never allocates or truncates the destination. It stops with exit code 9 if

- the destination is missing or its size differs from the source (with `--no-prealloc`: exit code 7),
- there is no checkpoint (for example the run stopped before copying began), or it is corrupt, from another version, or a link or other reparse point,
- the checkpoint belongs to a different copy: the source path, size or last-write time changed, the destination path changed, the destination was deleted and recreated, or the `--threads` value gives another chunk plan. A path spelled differently on the two runs also counts as a change (drive letter and UNC path, or short 8.3 name and long name).

The message names what differs. Where the file system has no file IDs, a changed creation time of the destination also gives exit 9. Some non-Windows SMB servers can cause this as a false alarm. There is no override. Even if you are sure that nothing changed, the only way on is to start over with `--force`.

`--resume` cannot be combined with `--force`, `--no-checkpoint`, `--verify-only` or `--prealloc-only` (exit code 3). It trusts the checkpoint for the chunks listed as done, so add `--verify`; without it the tool prints a warning.

What happens to the checkpoint:

- **Runs without `--resume`** that write remove an existing checkpoint before the first write. If it cannot be removed, the run exits 1 and writes nothing. A Ctrl+C before that point leaves destination and checkpoint as they were.
- **It stays** after a failed chunk without `--delete-on-error` and after Ctrl+C during the copy.
- **It is removed** after a size or hash mismatch of a copy or `--resume` run. If the tool cannot remove it, it prints an error naming the file: delete it before any `--resume`.
- **`--verify-only` never touches it**, so that a half-copied destination stays resumable. If it reports a mismatch on a finished copy, start over with `--force`.

Up to version 1.1.x, `--force` also resumed. It no longer does, and `--resume` does not accept a checkpoint written by 1.1.x.

`--resume` needs no additional free space. With `--force`, the space of the existing destination counts as free.

### Cancelling with Ctrl+C

If this run pre-allocated the destination (new, or overwritten with `--force`) and Ctrl+C comes before the copy has written to it, the destination is removed. A destination that already held data (`--resume`, `--no-prealloc`) is kept, and so is one cancelled during `--verify` after the copy; `--verify-only` can repeat the check. Ctrl+C after the work is done still exits 0. A second Ctrl+C or Ctrl+Break, or Ctrl+C before the run starts, kills the process (exit code -1073741510, 0xC000013A).

### Exit Codes

| Code | Meaning |
|------|---------|
| 0 | Success |
| 1 | A chunk failed after all retries or the copy is otherwise incomplete, pre-allocation failed, an old checkpoint cannot be removed, or an unexpected error |
| 2 | Size or SHA256 mismatch (file corrupt) |
| 3 | Invalid command line (unknown option, non-numeric or out-of-range value, missing `--source` or `--dest`), invalid path, source not found or access denied, source and destination are the same file, options that exclude each other, source locked or empty, destination directory missing, or the `--log` file cannot be opened |
| 4 | Dest exists (without `--force` or `--resume`) |
| 5 | Not enough disk space |
| 6 | Cancelled by Ctrl+C. See [Cancelling](#cancelling-with-ctrlc) |
| 7 | `--no-prealloc`: destination missing or of the wrong size |
| 8 | `--require-svd`: `SetFileValidData` did not take effect; the destination was removed |
| 9 | `--resume` is not possible: no matching checkpoint, or the destination is missing or of the wrong size. Use `--force` to start over |

### Push copies to a UNC destination

Pre-allocation uses `SetFileValidData`, which the SMB redirector does not
support. Writing to a UNC destination therefore falls back to zero-filling the
whole file, and over a network that fallback crosses the wire: for a multi-TB
database file it roughly doubles the transfer.

Split the work instead. Get the size in bytes on the sending host with `(Get-Item D:\data\db.mdf).Length`. Then, on the receiving host, where the write is local:

```
ParallelCopy.exe --prealloc-only --dest E:\data\db.mdf --size 107374182400 --require-svd --log C:\temp\prealloc.log
```

Then on the sending host, which only writes data:

```
ParallelCopy.exe --source D:\data\db.mdf --dest \\TARGET\E$\data\db.mdf --no-prealloc --force --no-checkpoint --threads 32
```

`--force` is needed because the pre-allocated destination exists; with `--no-prealloc` it never re-allocates.

This also makes the direction of the TCP connection selectable. The copy runs
wherever the process is started, so a push has the sender open the connection to
the receiver on 445 - which matters when firewall rules exist for only one
direction.

`--no-prealloc` refuses to run if the destination is missing or its size differs
from the source (exit 7). It never re-allocates: a size mismatch means the two
sides disagree about the file, and silently fixing that would restart the
zero-fill this whole split exists to avoid. The free-space check is skipped in
this mode, because the pre-allocated file already holds the space it needs.
`--delete-on-error` is rejected together with it (exit 3): the destination
belongs to the receiving side, and deleting it makes every retry fail with
exit 7.

`--require-svd` on the pre-allocation step is what makes the split provable.
Without it, exit 0 covers both the instant allocation and the zero-fill
fallback - the very case the split exists to avoid - and the only evidence is a
line in the logfile. With it, a failed `SetFileValidData` is exit 8, the
half-made destination is removed, and nothing spends hours writing zeros before
anyone notices. It fails on a missing `SeManageVolumePrivilege` (error 1314)
and on compressed, encrypted or sparse destinations, so probe it per target
directory rather than once per host.

If old disk content must never be readable in the receiving directory, pre-allocate
with `--zero-fill` instead of `--require-svd`. The zeros are written locally, so
they do not cross the wire, but the pre-allocation takes as long as writing the
whole file once.

Under `--no-checkpoint` no checkpoint file is written at all. In a push copy the
checkpoint would be created over SMB in the data directory of the destination
database, once per completed chunk. Leave the option out if you want to be able
to resume an interrupted push with `--resume --no-prealloc`.

Give each concurrent copy its own `--log` path. Several processes can share one
logfile since v1.1.1, but their lines then interleave.

## Features

- **Parallel byte-range copy** -- splits file into aligned chunks, copies concurrently
- **Resume** -- `--resume` continues from a checkpoint bound to source and destination, see [Resume](#resume-an-interrupted-copy)
- **Retry with backoff** -- transient I/O errors retry with exponential backoff (2^n seconds)
- **Pre-allocation** -- `SetFileValidData` for instant allocation (admin) with zero-fill fallback, or `--zero-fill` to always write zeros
- **NFS-safe** -- `Flush(true)` after each chunk forces OS write-cache flush

## Build

Needs the .NET 10 SDK (pinned in `global.json`).

```powershell
dotnet build                                     # Debug build
dotnet test                                      # Run tests
dotnet build ParallelCopy.sln -c ReleaseDeploy   # Release folder (exe + DLLs)
```

Output: `ParallelCopy\bin\ReleaseDeploy\net48\`. The `Release` configuration packs the DLLs into a single exe; it is not published yet.

## Code signing policy

Releases are **not code signed** yet. Windows SmartScreen may warn about the download, and Smart App Control may block the exe. Until signing is in place, check a download with `SHA256SUMS` and the build attestation, see [Install](#install).

Signing through the SignPath Foundation is planned; the application has not been approved yet. Once it is, signed releases carry this attribution:

> Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

Team roles:

- Committers and reviewers: [tkronawitter](https://github.com/tkronawitter)
- Approvers: [tkronawitter](https://github.com/tkronawitter)

Release files are built from this repository by the GitHub Actions workflow [`release.yml`](.github/workflows/release.yml) and published only after manual approval.

Privacy: This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## License

[MIT](LICENSE). Third-party components and their licenses: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
