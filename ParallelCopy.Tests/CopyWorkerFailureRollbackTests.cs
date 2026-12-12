using System;
using System.IO;
using System.Threading;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    /// <summary>
    /// Regression coverage for the finding that a chunk's bytes were reported to
    /// ProgressTracker (and therefore counted toward fileSize) BEFORE the failure
    /// that ends the chunk's last attempt, and CopyWorker never rolled that count
    /// back except before a subsequent retry. A permanent failure on the last
    /// attempt - most importantly dst.Flush(true) throwing after every buffer was
    /// already written and reported - left the chunk's byte count at chunk.Length
    /// with nothing durable on disk, and FileCopyOrchestrator's old exit-code
    /// logic (byte-total only, never reading the per-chunk CopyResult[]) could
    /// then report DONE / exit 0 for a chunk that never completed.
    ///
    /// These tests exercise the reachable half of that scenario deterministically
    /// (a chunk overrunning past the real source content, so several buffers are
    /// read/reported before the defensive "Unexpected end of source" throw) for
    /// both the serial and the overlapped path, and assert the fix: ResetChunk
    /// brings the byte count back to zero on every non-success return, not only
    /// before a retry.
    /// </summary>
    public class CopyWorkerFailureRollbackTests : IDisposable
    {
        private readonly string _testDir;

        public CopyWorkerFailureRollbackTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { }
        }

        private (string src, string dst, ChunkDefinition chunk) SetUpOverrunChunk(int realSourceBytes, int chunkLength)
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            var data = new byte[realSourceBytes];
            new Random(7).NextBytes(data);
            File.WriteAllBytes(src, data);

            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(chunkLength);

            // Chunk claims more bytes than the source actually has, so the reader
            // reports several buffers successfully and then hits the "Unexpected
            // end of source" throw partway through the last attempt - the same
            // shape as a late failure after most/all bytes were reported.
            var chunk = new ChunkDefinition(0, chunkLength, 0);
            return (src, dst, chunk);
        }

        [Fact]
        public void Copy_Serial_LateFailure_RollsBackReportedBytes()
        {
            var (src, dst, chunk) = SetUpOverrunChunk(realSourceBytes: 3 * 1024 * 1024, chunkLength: 4 * 1024 * 1024);
            var tracker = new ProgressTracker(1, chunk.Length);
            var cts = new CancellationTokenSource();

            var result = CopyWorker.Copy(src, dst, chunk, bufferSize: 512 * 1024, maxRetries: 0, tracker, null, cts, serial: true);

            Assert.False(result.Success);

            var snapshot = tracker.GetSnapshot();
            Assert.Equal(0, snapshot.TotalBytes);
            Assert.Equal(0, snapshot.PerChunkBytes[0]);
        }

        [Fact]
        public void Copy_Overlapped_LateFailure_RollsBackReportedBytes()
        {
            var (src, dst, chunk) = SetUpOverrunChunk(realSourceBytes: 3 * 1024 * 1024, chunkLength: 4 * 1024 * 1024);
            var tracker = new ProgressTracker(1, chunk.Length);
            var cts = new CancellationTokenSource();

            var result = CopyWorker.Copy(src, dst, chunk, bufferSize: 512 * 1024, maxRetries: 0, tracker, null, cts, serial: false);

            Assert.False(result.Success);

            var snapshot = tracker.GetSnapshot();
            Assert.Equal(0, snapshot.TotalBytes);
            Assert.Equal(0, snapshot.PerChunkBytes[0]);
        }

        [Fact]
        public void Copy_LateFailure_AfterExhaustedRetries_StillRollsBack()
        {
            // With retries > 0, every failed attempt except possibly the very last
            // was already followed by an attempt>0 ResetChunk before this fix. The
            // scenario this fix targets is specifically the LAST attempt's failure,
            // which used to fall straight into "permanently failed" with no reset.
            var (src, dst, chunk) = SetUpOverrunChunk(realSourceBytes: 3 * 1024 * 1024, chunkLength: 4 * 1024 * 1024);
            var tracker = new ProgressTracker(1, chunk.Length);
            var cts = new CancellationTokenSource();

            var result = CopyWorker.Copy(src, dst, chunk, bufferSize: 512 * 1024, maxRetries: 2, tracker, null, cts, serial: true);

            Assert.False(result.Success);

            var snapshot = tracker.GetSnapshot();
            Assert.Equal(0, snapshot.TotalBytes);
        }
    }
}
