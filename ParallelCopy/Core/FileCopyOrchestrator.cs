using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ParallelCopy.Core
{
    internal class CopyOptions
    {
        public string Source { get; set; }
        public string Dest { get; set; }
        public int Threads { get; set; } = 8;
        public int BufferMb { get; set; } = 16;
        public int Retries { get; set; } = 3;
        public bool Force { get; set; }
        /// <summary>
        /// Write no checkpoint (--no-checkpoint, alias --noresume). An existing
        /// checkpoint is still removed, as on every run without --resume.
        /// </summary>
        public bool NoCheckpoint { get; set; }

        /// <summary>
        /// Continue an interrupted copy from its checkpoint. Never allocates or
        /// truncates; a missing or non-matching checkpoint, or a destination
        /// that is missing or of the wrong size, is exit 9.
        /// </summary>
        public bool Resume { get; set; }
        public bool DeleteOnError { get; set; }
        public bool DryRun { get; set; }
        public bool Verify { get; set; }
        public bool VerifyOnly { get; set; }
        public string LogPath { get; set; }
        public bool Quiet { get; set; }
        public bool Verbose { get; set; }

        /// <summary>
        /// Opt-in: use the new overlapped read/write pipeline instead of the
        /// default legacy serial path (CopyWorker.CopyChunkSerial). Default is
        /// false so the shipped binary's behaviour does not change until this
        /// path has been benchmarked and explicitly enabled by
        /// every caller.
        /// </summary>
        public bool Overlapped { get; set; }

        /// <summary>
        /// Skip pre-allocation entirely and write into a destination file that
        /// already exists at exactly the source's size. For push copies to a UNC
        /// destination: the SMB redirector does not support SetFileValidData, so
        /// FileAllocator would fall back to writing the full file size as zeros
        /// over the wire. The receiving side pre-allocates locally instead (see
        /// PreallocOnly) and this option makes the sender write data only.
        /// A destination that is missing or of the wrong size is exit 7, never a
        /// silent re-allocation.
        /// </summary>
        public bool NoPrealloc { get; set; }

        /// <summary>
        /// Create and pre-allocate the destination only, then exit. Takes no
        /// source: it is meant to run ON the receiving host, which in a push
        /// setup cannot reach the source at all. Requires Size. The counterpart
        /// to NoPrealloc.
        /// </summary>
        public bool PreallocOnly { get; set; }

        /// <summary>
        /// Destination size in bytes for PreallocOnly. Ignored otherwise; the
        /// size of a real copy always comes from the source file.
        /// </summary>
        public long Size { get; set; }

        /// <summary>
        /// Treat a failed SetFileValidData as an error (exit 8) instead of
        /// falling back to writing the full file size as zeros. Without it the
        /// exit code cannot tell the instant allocation apart from the hours-long
        /// fallback, and the push design rests on the former.
        /// </summary>
        public bool RequireSvd { get; set; }

        /// <summary>
        /// Pre-allocate by writing zeros instead of SetFileValidData, and never
        /// request SeManageVolumePrivilege. Closes the window in which the
        /// destination exposes old disk content, at the cost of writing the
        /// full size once before the copy.
        /// </summary>
        public bool ZeroFill { get; set; }

        /// <summary>
        /// Test hook: called with "allocate", "copy" and "verify" when that
        /// phase starts. Null in normal runs.
        /// </summary>
        internal Action<string> PhaseHook { get; set; }

        /// <summary>
        /// Test hook standing in for Ctrl+C: cancelling it is treated exactly
        /// like the user pressing Ctrl+C once. <c>default</c> in normal runs.
        /// </summary>
        internal CancellationToken TestCancelToken { get; set; }

        /// <summary>
        /// Files below this size are copied as one stream. A knob only so tests
        /// can build multi-chunk plans from small files.
        /// </summary>
        internal long SingleStreamThreshold { get; set; } = 1L * 1024 * 1024 * 1024;
    }

    internal static class FileCopyOrchestrator
    {
        public static int Execute(CopyOptions options)
        {
            // A --log path that cannot be opened is a parameter error (3), not a
            // copy error: nothing has been touched yet.
            Logger logger;
            try
            {
                logger = new Logger(options.LogPath);
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                WriteError("Cannot open log file: " + ex.Message, null, options.Quiet);
                return 3;
            }

            // Registered before the first check, so Ctrl+C in any phase - not
            // only during the copy - ends with exit 6 instead of the process
            // being killed with STATUS_CONTROL_C_EXIT.
            using (logger)
            using (var cancel = new UserCancel(logger, options.Quiet, options.TestCancelToken))
            {
                return ExecuteCore(options, logger, cancel);
            }
        }

        /// <summary>
        /// Exceptions a bad path or missing permission raises while opening or
        /// resolving a file. During validation they mean exit 3.
        /// </summary>
        private static bool IsPathException(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                   ex is NotSupportedException || ex is System.Security.SecurityException;
        }

        private static int Cancelled(string where, Logger logger, bool quiet)
        {
            if (!quiet) Console.WriteLine("CANCELLED " + where + ".");
            logger?.Log("Cancelled " + where + ".");
            return 6;
        }

        /// <summary>
        /// Creates the destination at its final size and exits. Runs on the
        /// receiving host of a push copy, where the write is local and
        /// SetFileValidData therefore works.
        /// </summary>
        private static int ExecutePreallocOnly(CopyOptions options, Logger logger, UserCancel cancel)
        {
            if (options.NoPrealloc)
            {
                WriteError("--prealloc-only and --no-prealloc are mutually exclusive.", logger, options.Quiet);
                return 3;
            }
            if (string.IsNullOrEmpty(options.Dest))
            {
                WriteError("--dest is required for --prealloc-only.", logger, options.Quiet);
                return 3;
            }
            if (options.Size <= 0)
            {
                WriteError("--size must be greater than zero for --prealloc-only.", logger, options.Quiet);
                return 3;
            }

            string destPath;
            try
            {
                destPath = Path.GetFullPath(options.Dest);
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                WriteError("Invalid destination path: " + ex.Message, logger, options.Quiet);
                return 3;
            }
            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
            {
                WriteError("Destination directory does not exist: " + destDir, logger, options.Quiet);
                return 3;
            }

            if (File.Exists(destPath) && !options.Force)
            {
                WriteError("Destination file already exists. Use --force to overwrite.", logger, options.Quiet);
                return 4;
            }

            if (!string.IsNullOrEmpty(destDir))
            {
                ulong freeBytes = FileAllocator.GetAvailableDiskSpace(destDir);
                // An existing destination is recreated, not extended, so the
                // space it currently holds counts as available.
                long existing = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
                if (freeBytes > 0 && (long)freeBytes + existing < options.Size)
                {
                    WriteError("Not enough space. Need " + FormatBytes(options.Size) + ", have " + FormatBytes((long)freeBytes + existing) + ".", logger, options.Quiet);
                    return 5;
                }
            }

            logger?.Log("Prealloc-only: " + destPath + ", " + FormatBytes(options.Size));
            if (!options.Quiet)
            {
                Console.WriteLine("Dest:  " + destPath);
                Console.WriteLine("Size:  " + FormatBytes(options.Size));
            }

            options.PhaseHook?.Invoke("allocate");
            if (cancel.Requested)
                return Cancelled("before pre-allocation", logger, options.Quiet);

            // Re-allocating with FileMode.Create keeps the destination's file ID
            // and creation time, so a checkpoint from an earlier copy would still
            // match the zeroed file and a later --resume would skip chunks that
            // hold no data. It must be gone before the allocation. (On the
            // receiving host this is the same file the sender writes over SMB.)
            var checkpointMgr = new CheckpointManager(destPath, logger);
            if (!checkpointMgr.Delete())
            {
                WriteError("Cannot remove the old checkpoint " + checkpointMgr.CheckpointPath + "; not re-allocating the destination while it exists.", logger, options.Quiet);
                return 1;
            }

            try
            {
                FileAllocator.Allocate(destPath, options.Size, logger, options.Verbose, options.RequireSvd, cancel.Cts.Token, options.ZeroFill, options.Quiet);
            }
            catch (OperationCanceledException)
            {
                // A half zero-filled file at full size would pass the size check
                // of the --no-prealloc copy that follows. It goes.
                TryDelete(destPath);
                return Cancelled("during pre-allocation, destination removed", logger, options.Quiet);
            }
            catch (ValidDataUnavailableException ex)
            {
                // The file exists at full size with a valid data length of 0. Left
                // in place it would satisfy the size check of a later
                // --no-prealloc copy while still forcing the destination to zero
                // every byte ahead of the first write, so it goes.
                TryDelete(destPath);
                WriteError("Pre-allocation could not use SetFileValidData: " + ex.Message +
                           " Destination removed. Check SeManageVolumePrivilege for the account and the attributes of the target directory - compressed, encrypted and sparse files have no valid data length to set.",
                           logger, options.Quiet);
                return 8;
            }
            catch (Exception ex)
            {
                WriteError("Pre-allocation failed: " + ex.Message, logger, options.Quiet);
                return 1;
            }

            // SetFileValidData is instant and has no cancel point; a Ctrl+C that
            // arrived during it is honoured here.
            if (cancel.Requested)
            {
                TryDelete(destPath);
                return Cancelled("after pre-allocation, destination removed", logger, options.Quiet);
            }

            return 0;
        }

        private static int ExecuteCore(CopyOptions options, Logger logger, UserCancel cancel)
        {
            // --resume never truncates and needs a source and a checkpoint, so it
            // excludes every option that does the opposite.
            if (options.Resume)
            {
                string conflict = options.Force ? "--force" :
                                  options.NoCheckpoint ? "--no-checkpoint" :
                                  options.VerifyOnly ? "--verify-only" :
                                  options.PreallocOnly ? "--prealloc-only" : null;
                if (conflict != null)
                {
                    WriteError("--resume and " + conflict + " are mutually exclusive.", logger, options.Quiet);
                    return 3;
                }
            }

            // --zero-fill decides how this run allocates. These options demand
            // SetFileValidData or skip allocation by design, so the combination
            // is a contradiction. (--verify-only and --dry-run also allocate
            // nothing but are read-only checks; the flag is harmless there.)
            if (options.ZeroFill)
            {
                string conflict = options.RequireSvd ? "--require-svd" :
                                  options.NoPrealloc ? "--no-prealloc" :
                                  options.Resume ? "--resume" : null;
                if (conflict != null)
                {
                    WriteError("--zero-fill and " + conflict + " are mutually exclusive.", logger, options.Quiet);
                    return 3;
                }
            }

            // --prealloc-only has no plan to show; with --dry-run it would
            // still truncate and re-allocate the destination.
            if (options.PreallocOnly && options.DryRun)
            {
                WriteError("--prealloc-only and --dry-run are mutually exclusive.", logger, options.Quiet);
                return 3;
            }

            // ---- Phase 0: prealloc-only ----
            // Deliberately ahead of every source check. This mode runs on the
            // receiving host of a push copy, which has no route to the source at
            // all - touching options.Source here would fail on exactly the host
            // where this has to work.
            if (options.PreallocOnly)
                return ExecutePreallocOnly(options, logger, cancel);

            // ---- Phase 1: Validate ----
            // --delete-on-error would remove a destination this process did not
            // create. Under --no-prealloc that file comes from the receiving
            // side, and deleting it turns every retry into exit 7.
            if (options.NoPrealloc && options.DeleteOnError)
            {
                WriteError("--no-prealloc and --delete-on-error are mutually exclusive: the destination was created by the receiving side, and deleting it makes every retry fail with exit 7.", logger, options.Quiet);
                return 3;
            }
            if (options.Threads < 1 || options.Threads > 128)
            {
                WriteError("Thread count must be 1-128.", logger, options.Quiet);
                return 3;
            }
            if (options.BufferMb < 1 || options.BufferMb > 1024)
            {
                WriteError("Buffer size must be 1-1024 MB.", logger, options.Quiet);
                return 3;
            }
            if (options.Retries < 0 || options.Retries > 100)
            {
                WriteError("Retries must be 0-100.", logger, options.Quiet);
                return 3;
            }

            string sourcePath, destPath;
            try
            {
                sourcePath = Path.GetFullPath(options.Source);
                destPath = Path.GetFullPath(options.Dest);
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                WriteError("Invalid source or destination path: " + ex.Message, logger, options.Quiet);
                return 3;
            }

            if (!File.Exists(sourcePath))
            {
                WriteError("Source file not found: " + sourcePath, logger, options.Quiet);
                return 3;
            }

            if (string.Equals(sourcePath, destPath, StringComparison.OrdinalIgnoreCase))
            {
                WriteError("Source and destination are the same file.", logger, options.Quiet);
                return 3;
            }

            var sourceRoot = Path.GetPathRoot(sourcePath);
            var destRoot = Path.GetPathRoot(destPath);
            if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
            {
                WriteWarning("Source and destination are on the same volume.", logger, options.Quiet);
            }

            // Source readability + lock check
            long fileSize;
            FileIdentity sourceIdentity;
            try
            {
                using (var testStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    fileSize = testStream.Length;
                    sourceIdentity = FileIdentity.FromHandle(testStream.SafeFileHandle);
                }
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
            {
                WriteError("Source file is locked by another process.", logger, options.Quiet);
                WriteError("For SQL Server databases, stop the instance or detach the database first.", logger, options.Quiet);
                return 3;
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                WriteError("Cannot open source file: " + ex.Message, logger, options.Quiet);
                return 3;
            }

            if (fileSize == 0)
            {
                WriteError("Source file is empty.", logger, options.Quiet);
                return 3;
            }

            // The path compare above misses every other name for the source:
            // 8.3 names, a UNC path to a local share, mapped or subst drives,
            // links, junctions, hard links. With --force, pre-allocation would
            // then truncate the source. Compare file identities before anything
            // is written; a destination that does not exist cannot be the source.
            if (File.Exists(destPath))
            {
                var destIdentity = FileIdentity.FromPath(destPath, out int openError);
                if (destIdentity == null)
                {
                    logger?.Log("Same-file check: destination could not be opened for attribute access (err=" +
                                openError + "); identity not compared.");
                    // 2/3: the file vanished between File.Exists and the open,
                    // so it cannot be the source. Anything else (access denied,
                    // sharing) leaves the question open; under --force the next
                    // step truncates, so refuse rather than guess.
                    if (options.Force && openError != 2 && openError != 3)
                    {
                        WriteError("Cannot read the destination's file identity (Win32 error " + openError +
                                   "), so it cannot be ruled out that it is the source file. Not overwriting it.", logger, options.Quiet);
                        return 3;
                    }
                    if (options.Verbose)
                        WriteWarning("Could not read the destination's file identity; source and destination were compared by path only.", logger, options.Quiet);
                }
                else
                {
                    var verdict = FileIdentity.Compare(sourceIdentity, destIdentity, out bool usedFallback);
                    logger?.Log("Same-file check: source " + sourceIdentity + ", dest " + destIdentity +
                                (usedFallback ? " (no file id, final paths compared)" : "") + " -> " + verdict);
                    if (verdict == SameFileVerdict.Same)
                    {
                        WriteError("Source and destination are the same file.", logger, options.Quiet);
                        return 3;
                    }
                    if (usedFallback && options.Verbose)
                        WriteWarning("The file system reports no file ID; source and destination were compared by resolved path only.", logger, options.Quiet);
                }
            }

            // Small files: single stream (parallel overhead not worth it below 1 GB)
            if (fileSize < options.SingleStreamThreshold && options.Threads > 1)
            {
                if (options.Verbose && !options.Quiet)
                    Console.WriteLine("File < 1 GB, using single stream.");
                options.Threads = 1;
            }

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
            {
                WriteError("Destination directory does not exist: " + destDir, logger, options.Quiet);
                return 3;
            }

            // --verify-only: skip dest-exists and space checks, jump to verify
            if (options.VerifyOnly)
            {
                if (!File.Exists(destPath))
                {
                    WriteError("Destination file not found for verify-only: " + destPath, logger, options.Quiet);
                    return 3;
                }
                options.PhaseHook?.Invoke("verify");
                return RunVerify(sourcePath, destPath, fileSize, logger, options.Quiet, options.Verbose, cancel.Cts.Token);
            }

            var checkpointMgr = new CheckpointManager(destPath, logger);
            bool destExists = File.Exists(destPath);

            if (destExists && !options.Force && !options.Resume)
            {
                if (checkpointMgr.Exists)
                    WriteError("Destination file already exists and a checkpoint of an interrupted copy is present. Use --resume to continue it or --force to start over.", logger, options.Quiet);
                else
                    WriteError("Destination file already exists. Use --force to overwrite.", logger, options.Quiet);
                return 4;
            }

            // --no-prealloc: the receiving side created the file at its final
            // size. A destination that is missing or of the wrong size is a hard
            // stop, never a silent re-allocation: it means the pre-allocation step
            // and this copy disagree about the file. Checked before the checkpoint
            // is read, so an old checkpoint can never skip this check.
            if (options.NoPrealloc)
            {
                if (!destExists)
                {
                    WriteError("--no-prealloc: destination does not exist: " + destPath, logger, options.Quiet);
                    return 7;
                }
                long noPreallocLen = new FileInfo(destPath).Length;
                if (noPreallocLen != fileSize)
                {
                    WriteError("--no-prealloc: destination size " + noPreallocLen.ToString("N0") + " does not match source " + fileSize.ToString("N0") + ".", logger, options.Quiet);
                    return 7;
                }
            }

            // --resume never allocates or truncates: what is there must be the
            // half-copied destination, at its final size.
            if (options.Resume)
            {
                if (!destExists)
                {
                    WriteError("Nothing to resume: the destination does not exist. Start a new copy without --resume.", logger, options.Quiet);
                    return 9;
                }
                long resumeLen = new FileInfo(destPath).Length;
                if (resumeLen != fileSize)
                {
                    WriteError("Cannot resume: destination size " + resumeLen.ToString("N0") + " does not match source " + fileSize.ToString("N0") + ". Use --force to start over.", logger, options.Quiet);
                    return 9;
                }
            }

            // Space check. Skipped when nothing is allocated (--no-prealloc,
            // --resume): the destination already holds its full size, so the
            // space it needs is gone from the free figure. Under --force the
            // existing destination is recreated, so its size counts as free.
            if (!string.IsNullOrEmpty(destDir) && !options.NoPrealloc && !options.Resume)
            {
                ulong freeBytes = FileAllocator.GetAvailableDiskSpace(destDir);
                long reusable = destExists ? new FileInfo(destPath).Length : 0;
                if (freeBytes > 0 && (long)freeBytes + reusable < fileSize)
                {
                    WriteError("Not enough space. Need " + FormatBytes(fileSize) + ", have " + FormatBytes((long)freeBytes + reusable) + ".", logger, options.Quiet);
                    return 5;
                }
            }

            // ---- Phase 2: Plan ----
            int bufferSize = options.BufferMb * 1024 * 1024;
            var chunks = ChunkPlanner.Plan(fileSize, options.Threads);

            // Print plan
            if (!options.Quiet)
            {
                Console.WriteLine("Source:  " + sourcePath);
                Console.WriteLine("Dest:    " + destPath);
                Console.WriteLine("Size:    " + FormatBytes(fileSize));
                Console.WriteLine("Chunks:  " + chunks.Length + " x ~" + FormatBytes(chunks[0].Length));
                Console.WriteLine("Buffer:  " + options.BufferMb + " MB per stream");
                Console.WriteLine("Threads: " + options.Threads);
                Console.WriteLine("Retries: " + options.Retries);
                Console.WriteLine();
            }
            logger?.Log("Plan: " + chunks.Length + " chunks, " + FormatBytes(fileSize) + ", buffer=" + options.BufferMb + "MB, threads=" + options.Threads);

            // ---- Phase 3: Resume ----
            long sourceLastWrite = File.GetLastWriteTimeUtc(sourcePath).Ticks;
            var completedChunks = new HashSet<int>();

            if (options.Resume)
            {
                var expected = BuildBinding(sourcePath, fileSize, sourceLastWrite, destPath, chunks.Length);
                var load = checkpointMgr.Load(expected);
                if (load.Status != CheckpointLoadStatus.Ok)
                {
                    WriteError("Cannot resume: " + DescribeLoadFailure(load) + " Use --force to start over.", logger, options.Quiet);
                    return 9;
                }
                if (!options.Verify)
                    WriteWarning("--resume without --verify trusts the checkpoint for the chunks it lists as done. Add --verify to check the whole file.", logger, options.Quiet);
                completedChunks = load.Completed;
                if (!options.Quiet)
                    Console.WriteLine("Resuming: " + completedChunks.Count + "/" + chunks.Length + " chunks already complete.");
            }

            if (options.DryRun)
            {
                if (!options.Quiet)
                {
                    Console.WriteLine("Dry run -- no data written.");
                    if (options.Verbose)
                    {
                        for (int i = 0; i < chunks.Length; i++)
                            Console.WriteLine("  Chunk " + i + ": offset " + chunks[i].Start.ToString("N0") + " length " + chunks[i].Length.ToString("N0") +
                                              (completedChunks.Contains(i) ? " (done)" : ""));
                    }
                }
                return 0;
            }

            var pendingChunks = chunks.Where(c => !completedChunks.Contains(c.Index)).ToArray();

            bool allocatedThisRun = false;
            if (pendingChunks.Length > 0)
            {
                options.PhaseHook?.Invoke("allocate");
                if (cancel.Requested)
                    return Cancelled("before pre-allocation", logger, options.Quiet);

                if (!options.Resume)
                {
                    // A run that does not resume starts over: any checkpoint for
                    // this destination is stale from here on. It must be gone
                    // before the first write - FileMode.Create keeps the file ID
                    // and creation time of an existing destination, so a
                    // surviving checkpoint would still match the new file.
                    // After the cancel check, so a Ctrl+C before this point
                    // leaves both destination and checkpoint as they were.
                    bool hadCheckpoint = checkpointMgr.Exists;
                    if (!checkpointMgr.Delete())
                    {
                        WriteError("Cannot remove the old checkpoint " + checkpointMgr.CheckpointPath + "; not overwriting the destination while it exists.", logger, options.Quiet);
                        return 1;
                    }
                    if (hadCheckpoint)
                        logger?.Log("Removed the checkpoint of an earlier run (no --resume).");
                }

                // ---- Phase 4: Allocate ----
                // Not under --no-prealloc (the receiving side did it; checked
                // above) and never under --resume (checked above).
                if (options.NoPrealloc)
                {
                    logger?.Log("Pre-allocation skipped (--no-prealloc), destination verified at " + FormatBytes(fileSize) + ".");
                    if (!options.Quiet) Console.WriteLine("Pre-allocation skipped, destination already at full size.");
                }
                else if (!options.Resume)
                {
                    if (!options.Quiet) Console.WriteLine("Pre-allocating destination file...");
                    try
                    {
                        FileAllocator.Allocate(destPath, fileSize, logger, options.Verbose, options.RequireSvd, cancel.Cts.Token, options.ZeroFill, options.Quiet);
                    }
                    catch (OperationCanceledException)
                    {
                        // This run created the file (FileMode.Create); half zero-filled
                        // it holds nothing worth keeping.
                        TryDelete(destPath);
                        return Cancelled("during pre-allocation, destination removed", logger, options.Quiet);
                    }
                    catch (ValidDataUnavailableException ex)
                    {
                        TryDelete(destPath);
                        WriteError("Pre-allocation could not use SetFileValidData: " + ex.Message, logger, options.Quiet);
                        return 8;
                    }
                    catch (Exception ex)
                    {
                        WriteError("Pre-allocation failed: " + ex.Message, logger, options.Quiet);
                        return 1;
                    }
                    allocatedThisRun = true;
                }

                int copyResult = RunCopy(options, logger, cancel, checkpointMgr, sourcePath, destPath, fileSize, sourceLastWrite,
                                         chunks, pendingChunks, completedChunks, bufferSize, allocatedThisRun);
                if (copyResult != 0)
                    return copyResult;
            }
            else
            {
                // --resume, and the checkpoint lists every chunk as done.
                if (!options.Quiet) Console.WriteLine("All chunks already complete (from checkpoint).");
            }

            return FinishCopy(options, logger, cancel, checkpointMgr, sourcePath, destPath, fileSize);
        }

        private static CheckpointBinding BuildBinding(string sourcePath, long fileSize, long sourceLastWrite, string destPath, int chunkCount)
        {
            var destIdentity = FileIdentity.FromPath(destPath, out _);
            long destCreation = File.Exists(destPath) ? File.GetCreationTimeUtc(destPath).Ticks : 0;
            return new CheckpointBinding(sourcePath, fileSize, sourceLastWrite, destPath,
                                         destIdentity?.ToPersistentId(), destCreation, chunkCount, ChunkPlanner.DefaultAlignment);
        }

        private static string DescribeLoadFailure(CheckpointLoadResult load)
        {
            switch (load.Status)
            {
                case CheckpointLoadStatus.Missing:
                    return "no checkpoint found next to the destination.";
                case CheckpointLoadStatus.Corrupt:
                    return "the checkpoint is corrupt (" + load.Detail + ").";
                case CheckpointLoadStatus.OldSchema:
                    return "the checkpoint was written by another version of the tool (" + load.Detail + ").";
                case CheckpointLoadStatus.ReparsePoint:
                    return "the checkpoint is a link or junction and is not trusted.";
                case CheckpointLoadStatus.Mismatch:
                    return "the checkpoint belongs to a different copy: " + load.Detail + "." +
                           " Usual causes: the source changed, a different --threads value or a file under 1 GB (single stream)," +
                           " the destination was recreated, or the two runs spelled a path differently" +
                           " (a drive letter vs. a UNC path, a short 8.3 name vs. the long name).";
                default:
                    return load.Status.ToString();
            }
        }

        /// <summary>
        /// Copies the pending chunks. Returns 0 when every chunk completed and the
        /// run was not cancelled; otherwise the exit code (1 or 6).
        /// </summary>
        private static int RunCopy(CopyOptions options, Logger logger, UserCancel cancel, CheckpointManager checkpointMgr,
                                   string sourcePath, string destPath, long fileSize, long sourceLastWrite,
                                   ChunkDefinition[] chunks, ChunkDefinition[] pendingChunks, HashSet<int> completedChunks,
                                   int bufferSize, bool allocatedThisRun)
        {
            // ---- Phase 5: Copy ----
            // Size the buffer pool for what this run actually requests, before any
            // worker starts renting. ArrayPool<byte>.Shared would silently refuse
            // to pool anything above 1 MiB - see BufferPool.cs. 4 buffers per
            // worker is the measured peak (reader's pending buffer, 2 queued,
            // 1 held by the writer during dst.Write), not 3.
            BufferPool.Configure(bufferSize, pendingChunks.Length * 4);

            options.PhaseHook?.Invoke("copy");
            // SetFileValidData has no cancel point. A Ctrl+C during it, or
            // before the first worker starts, is honoured here: a file this run
            // allocated holds only stale disk data, so it goes. A destination
            // that already held data (resume, --no-prealloc) is kept.
            if (cancel.Requested)
            {
                if (allocatedThisRun)
                {
                    TryDelete(destPath);
                    return Cancelled("before the copy started, destination removed", logger, options.Quiet);
                }
                return Cancelled("before the copy started", logger, options.Quiet);
            }

            // The binding is taken now: after allocation the destination's file
            // ID and creation time are final for this copy.
            var binding = options.NoCheckpoint ? null : BuildBinding(sourcePath, fileSize, sourceLastWrite, destPath, chunks.Length);
            int checkpointBroken = 0;

            // Written once before the first chunk, so a run killed before any
            // chunk finishes (with large chunks that can be minutes) can still be
            // resumed instead of ending in exit 9.
            if (binding != null)
            {
                try
                {
                    checkpointMgr.Save(binding, () => completedChunks);
                }
                catch (Exception ex)
                {
                    checkpointBroken = 1;
                    WriteWarning("Checkpoint could not be written, continuing without it: " + ex.Message, logger, options.Quiet);
                }
            }

            if (!options.Quiet) Console.WriteLine("Copying...");
            // Shared with the workers; a worker that fails for good cancels it
            // too, so the exit code below goes by cancel.Requested, not by the
            // token.
            var cts = cancel.Cts;

            var tracker = new ProgressTracker(chunks.Length, fileSize);
            // Pre-populate tracker with already-completed chunk bytes
            foreach (int idx in completedChunks)
                tracker.ReportBytes(idx, chunks[idx].Length);

            var results = new CopyResult[pendingChunks.Length];

            using (var reporter = new ConsoleReporter(tracker, chunks, options.Quiet, options.Verbose))
            {
                var completedSet = new ConcurrentDictionary<int, bool>();
                foreach (int idx in completedChunks)
                    completedSet[idx] = true;

                var tasks = new Task[pendingChunks.Length];

                for (int i = 0; i < pendingChunks.Length; i++)
                {
                    int taskIdx = i;
                    var chunk = pendingChunks[taskIdx];
                    tasks[taskIdx] = Task.Run(() =>
                    {
                        results[taskIdx] = CopyWorker.Copy(
                            sourcePath, destPath, chunk, bufferSize,
                            options.Retries, tracker, logger, cts,
                            serial: !options.Overlapped);

                        // ---- Phase 6: Checkpoint after each chunk ----
                        // Under --no-checkpoint nothing ever reads this back. In a
                        // push copy it would be written over SMB into the data
                        // directory of the destination database, once per chunk,
                        // for nothing.
                        if (results[taskIdx].Success)
                        {
                            completedSet[chunk.Index] = true;
                            if (binding != null && Volatile.Read(ref checkpointBroken) == 0)
                            {
                                try
                                {
                                    checkpointMgr.Save(binding, () => completedSet.Keys);
                                }
                                catch (Exception ex)
                                {
                                    // The checkpoint only saves work on a later
                                    // --resume; the copy itself goes on.
                                    if (Interlocked.Exchange(ref checkpointBroken, 1) == 0)
                                        WriteWarning("Checkpoint could not be written, continuing without it: " + ex.Message, logger, options.Quiet);
                                }
                            }
                        }
                    });
                }

                try
                {
                    Task.WaitAll(tasks);
                }
                catch (AggregateException)
                {
                    // Errors already captured in results
                }

                tracker.Stop();
                reporter.FinalRender();
            }

            // Check results. Only a user cancel is exit 6: a chunk that fails for
            // good also cancels cts (CopyWorker) to stop the other workers, and
            // that is a copy error, exit 1 - where --delete-on-error applies.
            bool cancelled = cancel.Requested;

            // Read the snapshot to see total bytes
            var finalSnap = tracker.GetSnapshot();

            // A chunk's writer reports its bytes to the tracker BEFORE dst.Flush(true)
            // runs (CopyChunkPipeline.Run / CopyWorker.CopyChunkSerial), so a chunk
            // whose flush fails on its last retry attempt can still leave
            // finalSnap.TotalBytes == fileSize even though nothing durable landed for
            // that chunk. The byte-total check below cannot see that. The per-chunk
            // result is authoritative and is checked first for exactly this reason -
            // do not remove this in favour of the byte check alone.
            bool anyChunkFailed = results.Any(r => r == null || !r.Success);
            if (anyChunkFailed)
            {
                // The chunk that failed for good, not one of the others it
                // cancelled ("Cancelled.").
                var failed = results.Where(r => r == null || !r.Success)
                    .Select(r => r?.ErrorMessage ?? "worker task did not complete")
                    .ToList();
                string firstError = failed.FirstOrDefault(m => !m.StartsWith("Cancelled", StringComparison.Ordinal))
                                    ?? failed.FirstOrDefault();

                if (cancelled)
                {
                    if (!options.Quiet)
                        Console.WriteLine("CANCELLED after " + finalSnap.ElapsedSeconds.ToString("F1") + "s. Copied " +
                                          FormatBytes(finalSnap.TotalBytes) + " at " + finalSnap.MBps.ToString("F0") + " MB/s avg.");
                    logger?.Log("Cancelled.");
                    // A chunk can fail for good while the Ctrl+C is in flight;
                    // the user cancel wins the exit code, but the failure is
                    // still worth seeing.
                    bool realFailure = failed.Any(m => !m.StartsWith("Cancelled", StringComparison.Ordinal));
                    if (realFailure)
                        WriteWarning("A chunk had also failed: " + firstError, logger, options.Quiet);
                    return 6;
                }

                WriteError("Copy incomplete: chunk failure (" + firstError + ").", logger, options.Quiet);
                DeleteOnError(options, destPath, checkpointMgr);
                return 1;
            }

            if (cancelled && finalSnap.TotalBytes < fileSize)
            {
                if (!options.Quiet)
                    Console.WriteLine("CANCELLED after " + finalSnap.ElapsedSeconds.ToString("F1") + "s. Copied " +
                                      FormatBytes(finalSnap.TotalBytes) + " at " + finalSnap.MBps.ToString("F0") + " MB/s avg.");
                logger?.Log("Cancelled.");
                return 6;
            }

            // Check if we got all bytes
            if (finalSnap.TotalBytes < fileSize && !cancelled)
            {
                WriteError("Copy incomplete: " + FormatBytes(finalSnap.TotalBytes) + " of " + FormatBytes(fileSize), logger, options.Quiet);
                DeleteOnError(options, destPath, checkpointMgr);
                return 1;
            }

            if (!options.Quiet)
                Console.WriteLine("DONE in " + finalSnap.ElapsedSeconds.ToString("F1") + "s. Copied " +
                                  FormatBytes(finalSnap.TotalBytes) + " at " + finalSnap.MBps.ToString("F0") + " MB/s avg.");
            logger?.Log("Copy complete: " + FormatBytes(finalSnap.TotalBytes) + " in " + finalSnap.ElapsedSeconds.ToString("F1") + "s (" + finalSnap.MBps.ToString("F0") + " MB/s).");
            return 0;
        }

        /// <summary>
        /// The common end of a copy and of a --resume whose checkpoint lists
        /// every chunk as done: size check, optional verify, checkpoint cleanup.
        /// Exit 2 deletes the checkpoint - a destination known to be wrong must
        /// never be "resumed" into a success.
        /// </summary>
        private static int FinishCopy(CopyOptions options, Logger logger, UserCancel cancel, CheckpointManager checkpointMgr,
                                      string sourcePath, string destPath, long fileSize)
        {
            if (!File.Exists(destPath))
            {
                WriteError("Destination disappeared: " + destPath, logger, options.Quiet);
                DropCheckpointAfterMismatch(checkpointMgr, logger, options.Quiet);
                return 2;
            }

            var destInfo = new FileInfo(destPath);
            if (destInfo.Length != fileSize)
            {
                WriteError("Size mismatch! Source=" + fileSize + " Dest=" + destInfo.Length, logger, options.Quiet);
                DropCheckpointAfterMismatch(checkpointMgr, logger, options.Quiet);
                if (options.DeleteOnError) TryDelete(destPath);
                return 2;
            }

            // ---- Phase 7: Verify ----
            if (options.Verify)
            {
                options.PhaseHook?.Invoke("verify");
                int verifyResult = RunVerify(sourcePath, destPath, fileSize, logger, options.Quiet, options.Verbose, cancel.Cts.Token);
                // Exit 6 keeps the destination and the checkpoint: the copy
                // itself completed, only the check was interrupted, and
                // --verify-only (or --resume --verify) can repeat it.
                if (verifyResult == 6)
                    return 6;
                if (verifyResult != 0)
                {
                    DropCheckpointAfterMismatch(checkpointMgr, logger, options.Quiet);
                    if (options.DeleteOnError) TryDelete(destPath);
                    return verifyResult;
                }
            }

            // ---- Phase 8: Cleanup ----
            if (!checkpointMgr.Delete())
                WriteWarning("Could not remove the checkpoint " + checkpointMgr.CheckpointPath + "; delete it by hand.", logger, options.Quiet);

            // DBCC recommendation for SQL files
            string ext = Path.GetExtension(destPath)?.ToLowerInvariant();
            if (ext == ".mdf" || ext == ".ldf" || ext == ".ndf")
            {
                if (options.Verbose && !options.Quiet)
                    Console.WriteLine("TIP: After attaching this database, run DBCC CHECKDB to verify integrity.");
            }

            return 0;
        }

        /// <summary>
        /// After exit 2 the checkpoint must not survive: it lists every chunk as
        /// done, and a later --resume without --verify would turn the known-bad
        /// destination into exit 0. If it cannot be removed (an antivirus or
        /// backup agent holding it), the operator has to hear about it.
        /// </summary>
        private static void DropCheckpointAfterMismatch(CheckpointManager checkpointMgr, Logger logger, bool quiet)
        {
            if (!checkpointMgr.Delete())
                WriteError("Could not remove the checkpoint " + checkpointMgr.CheckpointPath +
                           ". Delete it before any --resume: it would treat this bad destination as complete.", logger, quiet);
        }

        /// <summary>
        /// --delete-on-error after exit 1: the destination goes, and with it the
        /// checkpoint that described it.
        /// </summary>
        private static void DeleteOnError(CopyOptions options, string destPath, CheckpointManager checkpointMgr)
        {
            if (!options.DeleteOnError)
                return;
            TryDelete(destPath);
            checkpointMgr.Delete();
        }

        private static bool HasConsoleBuffer()
        {
            try
            {
                _ = Console.CursorTop;
                return true;
            }
            catch { return false; }
        }

        private static int RunVerify(string sourcePath, string destPath, long fileSize, Logger logger, bool quiet, bool verbose, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return Cancelled("before verification", logger, quiet);

            if (!quiet) Console.WriteLine("Verifying SHA256... (reads both files single-threaded, may take longer than parallel copy)");
            logger?.Log("Starting SHA256 verification.");

            var verifySw = Stopwatch.StartNew();
            string sourceHash = null;
            string destHash = null;

            // Use same progress display as copy phase: 2 "chunks" (source + dest)
            var verifyChunks = new[]
            {
                new ChunkDefinition(0, fileSize, 0),
                new ChunkDefinition(0, fileSize, 1),
            };
            var tracker = new ProgressTracker(2, fileSize * 2);
            using (var reporter = new ConsoleReporter(tracker, verifyChunks, quiet, verbose))
            {
                var srcTask = Task.Run(() => { sourceHash = HashFile(sourcePath, fileSize, tracker, 0, ct); });
                var dstTask = Task.Run(() => { destHash = HashFile(destPath, fileSize, tracker, 1, ct); });
                try
                {
                    Task.WaitAll(srcTask, dstTask);
                }
                catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e => e is OperationCanceledException))
                {
                    tracker.Stop();
                    reporter.FinalRender();
                    return Cancelled("during verification", logger, quiet);
                }
                reporter.FinalRender();
            }
            verifySw.Stop();

            if (!quiet)
            {
                Console.WriteLine("  Source: " + sourceHash);
                Console.WriteLine("  Dest:   " + destHash);
                Console.WriteLine("  Verify: " + verifySw.Elapsed.TotalSeconds.ToString("F1") + "s");
            }
            logger?.Log("Source SHA256: " + sourceHash);
            logger?.Log("Dest   SHA256: " + destHash);

            if (!string.Equals(sourceHash, destHash, StringComparison.OrdinalIgnoreCase))
            {
                WriteError("SHA256 MISMATCH! Destination file is corrupt.", logger, quiet);
                return 2;
            }

            if (!quiet) Console.WriteLine("SHA256 OK.");
            logger?.Log("SHA256 match confirmed.");
            return 0;
        }

        private static string HashFile(string path, long fileSize, ProgressTracker tracker, int chunkIndex, CancellationToken ct)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                       bufferSize: 4096, FileOptions.SequentialScan))
            {
                var buffer = new byte[16 * 1024 * 1024];
                int bytesRead;
                while ((bytesRead = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, bytesRead, null, 0);
                    tracker.ReportBytes(chunkIndex, bytesRead);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1L << 40) return (bytes / (double)(1L << 40)).ToString("F2") + " TB";
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("F2") + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("F1") + " MB";
            return (bytes / 1024.0).ToString("F0") + " KB";
        }

        private static void WriteError(string message, Logger logger, bool quiet)
        {
            if (!quiet) Console.WriteLine("ERROR: " + message);
            logger?.LogError(message);
        }

        private static void WriteWarning(string message, Logger logger, bool quiet)
        {
            if (!quiet) Console.WriteLine("WARNING: " + message);
            logger?.Log("WARNING: " + message);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch { /* best effort */ }
        }
    }
}
