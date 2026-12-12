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
- after Ctrl+C during the copy, a failed chunk without `--delete-on-error` or a killed process, because the destination is kept
- after `--prealloc-only`, until a `--no-prealloc` copy has finished

There is currently no option to turn `SetFileValidData` off. `--delete-on-error` does not cover every case: after a cancel during the copy the file stays. Delete an unfinished destination yourself if you will not complete the copy.

## Checkpoint file

An unfinished copy can leave `<dest>.parallelcopy.checkpoint` next to the destination. On the next run it is accepted if the file size and chunk count match. Nothing inside it identifies the source, the destination or their content, and it is not signed.

A stale or planted checkpoint can therefore:

- make the tool skip chunks, which keep whatever the destination already holds
- make the tool report success (exit code 0) without copying anything, even if the destination does not exist, when it lists every chunk

Use `--noresume` to ignore and remove an existing checkpoint. Use `--verify` to compare SHA256 hashes of source and destination.

## Paths, links and reparse points

Before anything is written, the tool compares the source with an existing destination by file identity: volume serial number and file ID, read from open handles. If both are the same file, it stops with exit code 3 and the message "Source and destination are the same file". This covers other names for the source, such as a relative path, a different case, a short (8.3) name, a UNC path to a local share, a mapped or `subst` drive, a symbolic link, a junction or a hard link. It applies to copies and to `--verify-only`. `--prealloc-only` has no source and is not checked.

Some file systems return no file ID, for example some SMB servers that do not run Windows. The tool then compares the resolved final paths only, and with `--verbose` it warns that the identity check was not possible. In that case a UNC name for a local file is not detected, so check both paths before you use `--force`.

If the destination exists but cannot be opened to read its file identity (for example access denied), the tool refuses to overwrite it: with `--force` it stops with exit code 3. Without `--force` it goes on, logs the failure and compares the paths only; with `--verbose` it also warns.

Apart from that check, the tool does not look for reparse points or hard links. It opens the source and destination by path, again for each chunk and retry, and writes the checkpoint and log files by name.
