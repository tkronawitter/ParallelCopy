using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace ParallelCopy.Core
{
    /// <summary>
    /// Copies one chunk with reading and writing overlapped.
    ///
    /// The serial path in CopyWorker.CopyChunkSerial reads 16 MiB, then writes
    /// 16 MiB, so one side always idles. Its throughput is the harmonic mean of
    /// the two rates. Overlapped, the slower side alone decides.
    ///
    /// Queue capacity is 2 on purpose. Double buffering is all the overlap
    /// needs, and the destination volume degrades with a deeper queue: diskspd
    /// on the test destination showed throughput dropping sharply above one
    /// outstanding write per thread. The writer therefore keeps exactly one
    /// write in flight.
    /// </summary>
    internal static class CopyChunkPipeline
    {
        private const int QueueCapacity = 2;

        // Bound on how long ReleaseReader waits for the reader thread to notice
        // CompleteAdding/cancellation and exit. A reader blocked inside a hung
        // (not reset) SMB read has no way to observe either - FileStream.Read
        // has no timeout - so without this bound the worker Task, Task.WaitAll
        // in FileCopyOrchestrator, and therefore the whole process would hang
        // indefinitely with no operator-visible signal. The thread is
        // IsBackground = true, so abandoning it here does not itself block
        // process exit; the queue it may still touch later is not disposed
        // until this method's using block, and the reader's own generic
        // catch(Exception) already tolerates a disposed queue.
        private static readonly TimeSpan ReaderJoinTimeout = TimeSpan.FromMinutes(2);

        /// <summary>Holder so the reader's exception can cross threads through Volatile.</summary>
        private sealed class ReaderState
        {
            public Exception Error;
        }

        public static void Run(
            string source,
            string dest,
            ChunkDefinition chunk,
            int bufferSize,
            ProgressTracker tracker,
            Logger logger,
            CancellationToken ct)
        {
            using (var queue = new BlockingCollection<FilledBuffer>(QueueCapacity))
            {
                var state = new ReaderState();
                var reader = StartReader(source, chunk, bufferSize, queue, state, ct);

                try
                {
                    using (var dst = new FileStream(dest, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
                               bufferSize: 4096, FileOptions.None))
                    {
                        dst.Seek(chunk.Start, SeekOrigin.Begin);

                        foreach (var item in queue.GetConsumingEnumerable(ct))
                        {
                            try
                            {
                                dst.Write(item.Array, 0, item.Count);

                                // Progress counts written bytes, not read bytes.
                                // The checkpoint is taken once this worker returns,
                                // so both must mean "durably on the destination".
                                tracker.ReportBytes(chunk.Index, item.Count);
                            }
                            finally
                            {
                                BufferPool.Return(item.Array);
                            }
                        }

                        // Before the flush, not after: a truncated chunk must
                        // never be reported as complete.
                        var readerError = Volatile.Read(ref state.Error);
                        if (readerError != null)
                            throw readerError;

                        // Mandatory flush for NFS safety
                        dst.Flush(true);
                    }
                }
                finally
                {
                    ReleaseReader(queue, reader, chunk.Index, logger);
                }
            }
        }

        private static Thread StartReader(
            string source,
            ChunkDefinition chunk,
            int bufferSize,
            BlockingCollection<FilledBuffer> queue,
            ReaderState state,
            CancellationToken ct)
        {
            var reader = new Thread(() =>
            {
                byte[] pending = null;
                try
                {
                    using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                               bufferSize: 4096, FileOptions.SequentialScan))
                    {
                        src.Seek(chunk.Start, SeekOrigin.Begin);
                        long remaining = chunk.Length;

                        while (remaining > 0)
                        {
                            ct.ThrowIfCancellationRequested();

                            pending = BufferPool.Rent(bufferSize);
                            int toRead = (int)Math.Min(remaining, bufferSize);
                            int bytesRead = src.Read(pending, 0, toRead);

                            if (bytesRead == 0)
                                throw new IOException("Unexpected end of source at offset " +
                                    (chunk.Start + chunk.Length - remaining) + ", " + remaining +
                                    " bytes remaining in chunk " + chunk.Index);

                            queue.Add(new FilledBuffer(pending, bytesRead), ct);
                            pending = null;
                            remaining -= bytesRead;
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Must not escape. An unhandled exception on a background
                    // thread tears down the whole process. The writer rethrows it
                    // on the worker thread, where the retry logic can see it.
                    Volatile.Write(ref state.Error, ex);
                }
                finally
                {
                    // Add throws once the collection is completed, so a buffer
                    // may still be held here.
                    BufferPool.Return(pending);
                    queue.CompleteAdding();
                }
            });

            reader.IsBackground = true;
            reader.Name = "pc-reader-" + chunk.Index;
            reader.Start();
            return reader;
        }

        /// <summary>
        /// Unblocks and joins the reader, returning every buffer still in flight.
        /// Runs on the success path too, where it finds an empty, already
        /// completed queue and returns at once.
        /// </summary>
        private static void ReleaseReader(BlockingCollection<FilledBuffer> queue, Thread reader, int chunkIndex, Logger logger)
        {
            // If the writer threw, the reader can be parked in Add with a full
            // queue. CompleteAdding makes that Add throw, which the reader
            // catches, so the Join below cannot deadlock on THAT wait. Calling
            // it twice is safe, the reader's own finally does the same.
            try { queue.CompleteAdding(); }
            catch (ObjectDisposedException) { }

            FilledBuffer leftover;
            while (queue.TryTake(out leftover))
                BufferPool.Return(leftover.Array);

            // Bounded: a reader blocked in a hung FileStream.Read cannot observe
            // CompleteAdding or the cancellation token at all - there is no
            // timeout on a synchronous file read. An unbounded Join here hangs
            // the worker Task, Task.WaitAll, and the whole process with no
            // operator-visible signal on a long unattended run.
            if (!reader.Join(ReaderJoinTimeout))
            {
                logger?.LogError("Chunk " + chunkIndex + ": reader thread did not exit within " +
                    ReaderJoinTimeout.TotalMinutes + " min (likely a hung read), abandoning it. " +
                    "Its pending buffer will not be returned to the pool.");
            }

            while (queue.TryTake(out leftover))
                BufferPool.Return(leftover.Array);
        }
    }
}
