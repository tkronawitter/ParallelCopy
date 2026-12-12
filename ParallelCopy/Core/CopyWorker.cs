using System;
using System.IO;
using System.Threading;

namespace ParallelCopy.Core
{
    internal static class CopyWorker
    {
        public static CopyResult Copy(
            string source,
            string dest,
            ChunkDefinition chunk,
            int bufferSize,
            int maxRetries,
            ProgressTracker tracker,
            Logger logger,
            CancellationTokenSource cts,
            bool serial = false)
        {
            Exception lastException = null;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (cts.IsCancellationRequested)
                    return CopyResult.Fail(chunk.Index, "Cancelled.");

                if (attempt > 0)
                {
                    // Capped: Math.Pow(2, attempt) overflows int at attempt 31+
                    // (validated Retries range is 0-100), which previously produced
                    // a negative delay swallowed by the bare catch below and turned
                    // the retry loop into a hot spin.
                    int delaySec = (int)Math.Min(Math.Pow(2, attempt), 300);
                    logger?.Log("Chunk " + chunk.Index + " retry " + attempt + "/" + maxRetries + " after " + delaySec + "s.");
                    try { cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(delaySec)); }
                    catch { }
                    if (cts.IsCancellationRequested)
                        return CopyResult.Fail(chunk.Index, "Cancelled during retry wait.");

                    // Reset per-chunk progress so retry doesn't double-count bytes
                    tracker.ResetChunk(chunk.Index);
                }

                try
                {
                    if (serial)
                        CopyChunkSerial(source, dest, chunk, bufferSize, tracker, cts.Token);
                    else
                        CopyChunkPipeline.Run(source, dest, chunk, bufferSize, tracker, logger, cts.Token);

                    logger?.Log("Chunk " + chunk.Index + " completed (" + chunk.Length + " bytes).");
                    return CopyResult.Ok(chunk.Index);
                }
                catch (OperationCanceledException)
                {
                    // The writer may have reported bytes for buffers it wrote before
                    // cancellation was observed. Roll them back so a chunk that did
                    // not durably complete never counts toward fileSize.
                    tracker.ResetChunk(chunk.Index);
                    return CopyResult.Fail(chunk.Index, "Cancelled.");
                }
                catch (Exception ex)
                {
                    // The writer reports bytes to the tracker BEFORE dst.Flush(true)
                    // (see CopyChunkPipeline.Run / CopyChunkSerial), so a failure here
                    // - including a flush failure after every buffer was written and
                    // reported - can leave this chunk's byte count at chunk.Length with
                    // nothing durable on disk. Reset immediately, not just before the
                    // next retry attempt: if this was the last attempt, the loop exits
                    // without reaching the attempt>0 reset below, and the orchestrator
                    // would otherwise see finalSnap.TotalBytes == fileSize and report
                    // success. ResetChunk is idempotent (Interlocked.Exchange to 0), so
                    // a second call from the next iteration's attempt>0 branch is safe.
                    tracker.ResetChunk(chunk.Index);
                    lastException = ex;
                    logger?.LogError("Chunk " + chunk.Index + " attempt " + attempt + " failed: " + ex.Message);
                }
            }

            // Permanent failure - cancel all workers
            logger?.LogError("Chunk " + chunk.Index + " permanently failed after " + (maxRetries + 1) + " attempts.");
            cts.Cancel();
            return CopyResult.Fail(chunk.Index, lastException?.Message ?? "Unknown error");
        }

        /// <summary>
        /// Legacy path: read a buffer, then write it, strictly alternating.
        /// Throughput is the harmonic mean of read and write rate instead of the
        /// slower of the two. This is the default path; --overlapped opts into
        /// the read/write pipeline instead.
        /// </summary>
        private static void CopyChunkSerial(
            string source,
            string dest,
            ChunkDefinition chunk,
            int bufferSize,
            ProgressTracker tracker,
            CancellationToken ct)
        {
            // Re-open streams on each attempt (handles transient FS errors)
            using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                       bufferSize: 4096, FileOptions.SequentialScan))
            using (var dst = new FileStream(dest, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
                       bufferSize: 4096, FileOptions.None))
            {
                src.Seek(chunk.Start, SeekOrigin.Begin);
                dst.Seek(chunk.Start, SeekOrigin.Begin);

                var buffer = new byte[bufferSize];
                long remaining = chunk.Length;

                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    int toRead = (int)Math.Min(remaining, bufferSize);
                    int bytesRead = src.Read(buffer, 0, toRead);
                    if (bytesRead == 0)
                        throw new IOException("Unexpected end of source at offset " +
                            (chunk.Start + chunk.Length - remaining) + ", " + remaining + " bytes remaining in chunk " + chunk.Index);

                    dst.Write(buffer, 0, bytesRead);
                    remaining -= bytesRead;
                    tracker.ReportBytes(chunk.Index, bytesRead);
                }

                // Mandatory flush for NFS safety
                dst.Flush(true);
            }
        }
    }
}
