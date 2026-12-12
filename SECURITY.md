# Security policy

## Reporting a vulnerability

Use GitHub private vulnerability reporting: open the Security tab of `tkronawitter/ParallelCopy` and choose "Report a vulnerability", or go to <https://github.com/tkronawitter/ParallelCopy/security/advisories/new>. Please do not describe a vulnerability in a public issue.

## Supported versions

Only the latest release is supported.

## Run it only in trusted directories

The destination can hold old disk content, and `--resume` trusts the checkpoint next to it (see below). Use the tool only with destination and log directories that only operators can write to. The same applies to the source if you rely on the copy's content.

## Privileged operations

- Instant pre-allocation needs an account that holds `SeManageVolumePrivilege`.
- The tool enables `SeManageVolumePrivilege` on its own process token only right before it calls `SetFileValidData`, that is, only in runs that pre-allocate without `--zero-fill`. This works only if the account already holds the privilege. It then stays enabled until the process exits. Runs with `--zero-fill`, `--no-prealloc`, `--resume`, `--verify-only` or `--dry-run` leave the token unchanged.
- By default, pre-allocation calls `SetFileValidData`. If that call fails, the tool writes zeros over the whole destination instead. With `--require-svd` it stops with exit code 8 and removes the destination.

## Old disk content in the destination

After a successful `SetFileValidData`, the parts of the destination that have not been written yet can contain old data from the disk, including data from deleted files. Anyone who can read the destination file can read it. This applies:

- while the copy runs
- after Ctrl+C during the copy, a failed chunk without `--delete-on-error` or a killed process, because the destination is kept until you finish the copy with `--resume` (only possible if a checkpoint was written), overwrite it or delete it
- after `--prealloc-only`, until a `--no-prealloc` copy has finished

`--zero-fill` removes this window: the tool writes zeros over the whole destination and never calls `SetFileValidData`, so parts not yet copied hold zeros during the copy, after an interruption and after `--prealloc-only`. Use it where others can read the destination directory or where old disk content is sensitive. It costs one extra write of the full size.

`--delete-on-error` does not cover every case: after a cancel during the copy the file stays. Delete an unfinished destination yourself if you will not complete the copy.

## Checkpoint file

An unfinished copy can leave `<dest>.parallelcopy.checkpoint` next to the destination. Only `--resume` reads it. It is bound to the source path, size and last-write time, the destination path and file ID, and the chunk plan. This catches accidental reuse: a changed source, other arguments, a recreated destination.

It is not signed and does not identify any content. Someone who can write to the destination directory and read the metadata of the source can forge one. `--resume` then skips the listed chunks, which keep whatever the destination holds, and without `--verify` it can report success (exit code 0) after only a size check, without copying anything. Keep the destination directory operator-only.

`--resume` without `--verify` trusts the checkpoint. That includes a checkpoint left in place after `--verify-only` reported a mismatch, because `--verify-only` never changes it. Use `--resume --verify`.

A checkpoint that is a link or other reparse point is not read (`--resume` exits 9). A run without `--resume` deletes the link itself, never its target. A link that appears during the copy is not written through: the copy continues without a checkpoint and warns. Hard links are not detected.

Limits of the destination check:

- A re-allocation in place keeps the file ID. The tool removes the checkpoint before every allocation of its own, but it does not detect a re-allocation by another program.
- Without a file ID, the creation time of the destination decides.
- Some SMB server setups and redirected paths do not keep a stable file ID. A legitimate `--resume` then stops with exit code 9; start over with `--force`.

## Paths, links and reparse points

Before anything is written, the tool compares the source with an existing destination by file identity: volume serial number and file ID, read from open handles. If both are the same file, it stops with exit code 3 and the message "Source and destination are the same file". This covers other names for the source, such as a relative path, a different case, a short (8.3) name, a UNC path to a local share, a mapped or `subst` drive, a symbolic link, a junction or a hard link. It applies to copies and to `--verify-only`. `--prealloc-only` has no source and is not checked.

Some file systems return no file ID, for example some SMB servers that do not run Windows. The tool then compares the resolved final paths only, and with `--verbose` it warns that the identity check was not possible. In that case a UNC name for a local file is not detected, so check both paths before you use `--force`.

If the destination exists but cannot be opened to read its file identity (for example access denied), the tool refuses to overwrite it: with `--force` it stops with exit code 3. Without `--force` it goes on, logs the failure and compares the paths only; with `--verbose` it also warns.

Apart from that check, the tool does not look for reparse points or hard links. It opens the source and destination by path, again for each chunk and retry, and writes the log file by name. The checkpoint is handled as described [above](#checkpoint-file).
