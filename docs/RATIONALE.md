# Why ParallelCopy exists

ParallelCopy copies **one very large file** as fast as the storage path allows. It splits the
file into byte ranges, copies them in parallel streams, records each finished range in a
checkpoint, and can verify the result with SHA-256. This page explains the problem it was built
for, why the usual tools did not solve it, and where it may help others.

## 1. The problem

The tool came out of moving SQL Server databases, in two ways:

- **Storage move on one server.** Database files move from iSCSI SAN volumes to virtual disks on
  NFS-backed storage. The database goes offline, the files are copied, the paths are changed, and
  the database comes back.
- **Move to a new server over the network.** The database is detached, its files are copied over
  SMB and attached on the target.

Both times the database is offline for the whole copy, so copy time is downtime. The files range
from many gigabytes to several terabytes, and the existing sequential copy managed about
150 MB/s per file. At that rate a multi-terabyte file takes many hours. The tool had to run with
nothing to install beyond .NET Framework 4.8.

### Why one stream is the bottleneck

On the SAN-to-NFS path a single stream reached about 140-170 MB/s with Explorer, `Copy-Item` and
robocopy (own measurements, 10-25 GB test files). The volumes had headroom: a synthetic
benchmark gave about 250-430 MB/s with one request in flight and about 510-970 MB/s with eight.

A sequential stream keeps about one request in flight: read a block, write a block, read the
next. Over iSCSI and NFS every request pays latency, so one stream cannot fill the path. More
streams over **different offsets of the same file** keep more requests in flight.

## 2. What ParallelCopy measured

Units: ParallelCopy figures and all figures of the network test are MiB/s. Figures for other
tools on the SAN-to-NFS path and for the synthetic benchmark are MB/s.

### SAN to NFS-backed storage

25 GiB file of random data (storage can compress or skip zeros), iSCSI volume as source, NTFS
volume on NFS-backed storage as target.

| Method | Time | MiB/s | Speedup |
|---|---|---|---|
| `Copy-Item` | 185.7 s | 138 | 1.0x |
| ParallelCopy, 1 stream | 94.4 s | 271 | 2.0x |
| ParallelCopy, 2 streams | 51.8 s | 494 | 3.6x |
| ParallelCopy, 4 streams | 47.5 s | 539 | 3.9x |
| ParallelCopy, 8 streams | 49.2 s | 520 | 3.8x |

The single-stream gain most likely comes from the large buffer (16 MiB) and the tight
read/write loop. Four streams were the sweet spot on this storage; eight were slightly slower.
In practice, moves of this kind averaged about 490 MiB/s per database.

### Over the network

Between two servers, on a path with a few milliseconds of round-trip latency, robocopy `/J`
reached about 40 MiB/s and Explorer about 50 MiB/s (both read from runs that were stopped
early). ParallelCopy with 8 to 32 streams reached about 120-160 MiB/s. A run with 48 streams did
not help and made the ranges finish much more unevenly. Identical runs shortly after one another
differed by more than a factor of two, most likely because of other load on the source storage.

**More streams help while the limit is latency per stream. They stop helping once a shared
resource is saturated.**

## 3. Why other tools did not fit

The requirements: copy **one** huge file between two file systems (local or iSCSI volume to an
NFS-backed volume or an SMB share), **in parallel inside the file**, **resume** after an abort
without starting over, **verify** the result, run **unattended** with exit codes, and need
nothing installed beyond .NET Framework 4.8.

| Tool | Parallel inside one file | Resume | Hash verify | Verdict |
|---|---|---|---|---|
| robocopy | No (`/MT` = several files at once) | Yes (`/Z`, restartable) | No | No in-file parallelism |
| xcopy, `Copy-Item` | No | xcopy `/Z`; `Copy-Item` none | xcopy `/V`, method undocumented | No in-file parallelism |
| AzCopy | Not on cited pages | Per job | MD5, download only | Target must be Azure storage |
| rclone | Yes, opt-in for local to local | No | n/a | No resume of a partial file; sparse target |
| BITS | Not documented | Yes | Not documented | No documented in-file parallelism |
| FastCopy | Not documented (reader/writer threads) | Not documented | Yes, incl. SHA-256 | Pro licence for workplaces |
| RichCopy | Option `/TP` | Pause/resume (mid-file not stated) | Compare | Never supported by Microsoft |
| TeraCopy | Not documented (free: 2 threads) | Retries failed files | Yes | Commercial licence |
| Backup/restore (striped) | Yes, across stripes | `RESTORE ... WITH RESTART` exists | Page checksums | Valid alternative, see below |
| dbatools `Copy-DbaDatabase` | No | None visible in source | No | One stream per file |
| `BACKUP TO URL` | Yes, across stripes | n/a | Page checksums | Needs Azure Blob or S3 storage |
| DFS Replication | No | n/a | n/a | Folder sync; 250 GB tested file size |
| Storage Replica | Volume level | n/a | n/a | Whole volumes, not single files |

**robocopy.** `/MT` "creates multi-threaded copies with n threads"
([robocopy](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/robocopy)),
and Microsoft explains that "by default, /MT copies eight files at a time"
([slow SMB file transfer](https://learn.microsoft.com/en-us/troubleshoot/windows-server/networking/slow-smb-file-transfer)).
Our test matches that: on one 10 GB file, `/MT:8` was slower (about 130 MB/s) than without it
(about 160 MB/s). `/Z` restarts an interrupted file "where it left off" and `/J` uses unbuffered
I/O "recommended for large files" (robocopy page). robocopy decides what to copy from name,
size, timestamps and attributes; it has no content verification.

**xcopy and Copy-Item.** xcopy has `/J` ("recommended for very large files"), `/Z` and `/V`
("verifies each file as it is written"), but no parallel option
([xcopy](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/xcopy)).
`Copy-Item` has no parameter for parallelism, resume, unbuffered I/O or verification
([Copy-Item](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.management/copy-item)).

**AzCopy** copies "to, from, or between Azure storage accounts"
([AzCopy v10](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azcopy-v10)).
It copies between local disks and Azure Blob, Azure Files or ADLS, and can read from S3 and GCS,
but the target of an upload or transfer has to be Azure storage. There is no local to local copy,
no arbitrary SMB share and no NFS-backed volume
([azcopy copy](https://github.com/Azure/azure-storage-azcopy/wiki/azcopy_copy)). `--check-md5`
is "only available when downloading" (same page).

**rclone** comes closest. It can copy one file in several streams (`--multi-thread-streams`),
but "multi-thread copies are disabled for local to local copies" unless the option is set
explicitly, and on Windows the target becomes a sparse file
([rclone docs](https://rclone.org/docs/), [local backend](https://rclone.org/local/)). Its
documentation describes no resume of a partly copied file, with or without `--inplace`; without
it, the partial file is deleted on failure. As a side note, current releases need Windows 10 or
Server 2016, and v1.63.1 is the last release for older Windows
([downloads](https://rclone.org/downloads/)).

**BITS** transfers over HTTP and SMB and resumes after a lost connection
([About BITS](https://learn.microsoft.com/en-us/windows/win32/bits/about-bits)). Background jobs
yield bandwidth by design; foreground jobs, the `Start-BitsTransfer` default, do not
([Start-BitsTransfer](https://learn.microsoft.com/en-us/powershell/module/bitstransfer/start-bitstransfer)).
Neither parallel streams inside one file nor hash verification is documented.

**FastCopy** reads and writes in separate threads and verifies with hashes including SHA-256.
Its manual describes no parallel streams inside one file, and it "requires a Pro version license
for use in non-domestic environments, such as workplaces"
([FastCopy help](https://fastcopy.jp/help/fastcopy_eng.htm)).

**RichCopy** has an option `/TP` for "the number of thread to be used to copy a file", which "is
effective to copy small number of huge file copy". Its author adds that "it is not recommended
to use more than 1 thread for a file copy as it could consume large size of system resource"
([option reference](https://learn.microsoft.com/en-us/archive/blogs/ken/command-option-update)).
It "is provided as-is, and it's not supported by Microsoft"
([TechNet Magazine](https://learn.microsoft.com/en-us/previous-versions/technet-magazine/dd547088(v=msdn.10))).

**TeraCopy** limits the free version to two threads and requires a Pro or Business licence for
commercial use ([TeraCopy](https://www.codesector.com/teracopy)). The current version supports
Windows Server 2016 to 2025; legacy 3.17 still covers older versions
([downloads](https://www.codesector.com/downloads)). It can retry failed files; resuming a
partly copied file is not described.

**SQL Server backup and restore** is the main alternative and often the better one (see below).
Backup can stripe across up to 64 devices, and a restore needs all of them
([BACKUP](https://learn.microsoft.com/en-us/sql/t-sql/statements/backup-transact-sql),
[media sets](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/media-sets-media-families-and-backup-sets-sql-server)).
For a pure move it costs two full I/O passes, backup and then restore, plus a copy of the backup
files if source and target share no storage. Restore zeroes the data files unless instant file
initialization is enabled
([IFI](https://learn.microsoft.com/en-us/sql/relational-databases/databases/database-instant-file-initialization)).
Compression usually speeds up the backup and saves bytes, but "significantly increases CPU
usage" ([backup compression](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/backup-compression-sql-server)).

**dbatools `Copy-DbaDatabase`** offers backup/restore through a shared path and detach/attach
([Copy-DbaDatabase](https://dbatools.io/Copy-DbaDatabase)). In detach/attach mode it copies the
files one after another with `Start-BitsTransfer`, falling back to `Copy-Item`
([source](https://github.com/dataplat/dbatools/blob/development/public/Copy-DbaDatabase.ps1)).
A single large file is one stream, and the source shows no resume, so expect an aborted command to start over.

**`BACKUP TO URL`** writes to Azure Blob storage, and since SQL Server 2022 to S3-compatible
storage ([backup to URL](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/sql-server-backup-to-url),
[S3](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/sql-server-backup-and-restore-with-s3-compatible-object-storage)).
Without an object store in reach, it does not apply.

**DFS Replication** synchronises folders between servers; Microsoft's tested maximum file size
is 250 GB
([DFS-R FAQ](https://learn.microsoft.com/en-us/windows-server/storage/dfs-replication/dfsr-faq)).
**Storage Replica** replicates whole volumes for disaster recovery; on Standard edition it needs
Server 2019 or later and is limited to one volume of up to 2 TB
([Storage Replica](https://learn.microsoft.com/en-us/windows-server/storage/storage-replica/storage-replica-overview)).
Neither copies a single file to a different kind of storage.

### When SQL-native methods are the better choice

Use backup/restore, log shipping or availability group seeding when you can. They keep the
source online, check pages with `CHECKSUM`, can shrink the data with compression, and log
shipping or seeding can cut the outage down to a log tail. Taking a database offline or
detaching it for a file copy means an outage for the whole copy, and attaching to a newer
version upgrades the database one way. ParallelCopy makes that copy faster; it does not by
itself make a file copy the right migration method.

## 4. What ParallelCopy does

- Splits the file into 4 KiB-aligned byte ranges and copies them in parallel, one read and one
  write stream per range, with a 16 MiB buffer per stream by default. Files under 1 GiB use one
  stream.
- Pre-allocates the target with `SetFileValidData` so NTFS does not zero-fill the file first
  (needs admin rights and `SeManageVolumePrivilege`; falls back to zero-fill).
- Flushes each range to disk before it counts as done, which matters on NFS-backed volumes.
- Records each finished range in a checkpoint bound to source and destination, so `--resume` can
  continue an interrupted copy and copy only the missing ranges. The
  [README](../README.md#resume-an-interrupted-copy) describes when that works and when to add
  `--verify`.
- Retries a failed range with exponential backoff and stops all streams on a permanent error.
- Verifies source and target with SHA-256 on request.
- Has a push mode for SMB targets: pre-allocate on the receiving host, copy from the sending
  host, because `SetFileValidData` does not work through the SMB redirector.
- Returns exit codes for scripting and needs only .NET Framework 4.8.

## 5. Where else it may help

Any copy of **few, very large files** over a path where **latency per request** limits a single
stream:

- Large virtual disk files (VHDX, VMDK) between SAN, NFS or SMB storage when the hypervisor's
  own migration is not available.
- Large backup files moved to a restore host.
- Disk images, database dumps of other systems, scientific or media files in the hundreds of GB.

### Limits

- **Fast local disks.** On local NVMe or SSD a single stream is already fast; little gain is
  expected (not measured).
- **Small files.** Below 1 GiB the tool uses one stream, and it has no folder mode. Use robocopy
  for many files.
- **Shared bottlenecks.** Once a shared resource (storage controller, link, other load) is
  saturated, more streams do not help.
- **Verification is slow.** SHA-256 runs single-threaded per file (about 50 MiB/s on a test
  server), so for multi-TB files it can take longer than the copy. For databases, run
  `DBCC CHECKDB` after attaching instead.
- **Resume granularity.** Progress is recorded only when a whole range finishes. With few, very
  large ranges, an abort can repeat a lot of work.
- **Privileges and security software.** Fast pre-allocation needs admin rights. Until a range is
  written, the pre-allocated region can contain old disk content, so restrict access to the
  target folder. Antivirus or EDR heuristics may flag the tool, see
  [antivirus false positives](antivirus-false-positives.md).
- **Windows only.**
