# ParallelCopy v0.1 - PoC Validation Results

**Server:** a Windows Server test server
**Source:** 25 GiB random data file on an iSCSI volume
**Dest:** VMDK, NTFS
**Run as:** Administrator with SeManageVolumePrivilege (SetFileValidData instant pre-allocation)

Throughput figures are MiB/s (file size in MiB divided by wall-clock seconds).

## Results

| Method | Time | Throughput (MiB/s) | Speedup |
|--------|------|--------------------|---------|
| Copy-Item (baseline) | 185.7s | 138 | 1.0x |
| ParallelCopy 1 thread | 94.4s | 271 | 2.0x |
| ParallelCopy 2 threads | 51.8s | 494 | 3.6x |
| ParallelCopy 4 threads | 47.5s | 539 | 3.9x |
| ParallelCopy 8 threads | 49.2s | 520 | 3.8x |

## Integrity Verification

SHA256 hash verification was performed on the 25 GiB test file after parallel copy. Source and destination hashes matched; no data corruption detected.

SHA256 hashing throughput on the test server was ~52 MiB/s (no SHA-NI CPU extensions), making a full verify pass impractical for multi-TB files. For SQL Server database files, DBCC CHECKDB after attaching is the practical integrity check instead.

## Projection for Larger Files

| File Size | Copy-Item (est.) | ParallelCopy 8T (est.) | Time Saved |
|-----------|-------------------|------------------------|------------|
| 500 GB | ~58 min | ~15 min | ~43 min |
| 2 TB | ~3.8 h | ~1.0 h | ~2.8 h |
| 5 TB | ~9.6 h | ~2.5 h | ~7.1 h |

## Configuration

- .NET Framework 4.8
- Buffer: 16 MB per stream
- Pre-allocation: SetFileValidData (requires admin + SeManageVolumePrivilege)
- Optimal thread count: 4 (peak 539 MiB/s; 8 threads slightly slower due to storage contention)

## Conclusion

Parallel byte-range copy delivered 3.9x the throughput of single-threaded Copy-Item on this storage configuration.
