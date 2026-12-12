# Security policy

## Reporting a vulnerability

Use GitHub private vulnerability reporting: open the Security tab of `tkronawitter/ParallelCopy` and choose "Report a vulnerability", or go to <https://github.com/tkronawitter/ParallelCopy/security/advisories/new>. Please do not describe a vulnerability in a public issue.

## Supported versions

Only the latest release is supported.

## Run it only in trusted directories

Instant pre-allocation needs an account that holds `SeManageVolumePrivilege`. Use the tool only with destination and log directories that only operators can write to. The same applies to the source if you rely on the copy's content.

## Privileged operations

- At startup the tool enables `SeManageVolumePrivilege` on its own process token. This works only if the account already holds the privilege. It stays enabled until the process exits.
- Pre-allocation calls `SetFileValidData`. If that call fails, the tool writes zeros over the whole destination instead. With `--require-svd` it stops with exit code 8 and removes the destination.

## Old disk content in the destination

After a successful `SetFileValidData`, the parts of the destination that have not been written yet can contain old data from the disk, including data from deleted files. Anyone who can read the destination file can read it. This applies:

- while the copy runs
- after Ctrl+C, a failed chunk or a killed process, because the destination is kept
- after `--prealloc-only`, until a `--no-prealloc` copy has finished

There is currently no option to turn `SetFileValidData` off. `--delete-on-error` does not cover every failure: after a cancel or a failed chunk the file stays. Delete an unfinished destination yourself if you will not complete the copy.

## Checkpoint file

An unfinished copy can leave `<dest>.parallelcopy.checkpoint` next to the destination. On the next run it is accepted if the file size and chunk count match. Nothing inside it identifies the source, the destination or their content, and it is not signed.

A stale or planted checkpoint can therefore:

- make the tool skip chunks, which keep whatever the destination already holds
- make the tool report success (exit code 0) without copying anything, even if the destination does not exist, when it lists every chunk

Use `--noresume` to ignore and remove an existing checkpoint. Use `--verify` to compare SHA256 hashes of source and destination.

## Paths, links and reparse points

The tool does not check for reparse points (symbolic links, junctions) or hard links. It opens the source and destination by path, again for each chunk and retry, and writes the checkpoint and log files by name.

The check that source and destination differ only compares the two full path strings. If `--dest` is another name for the source file (for example a UNC path, a mapped drive or a link) and you pass `--force`, pre-allocation truncates the source. Check both paths before you use `--force`.
