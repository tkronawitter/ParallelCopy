using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class CopyWorkerTests : IDisposable
    {
        private readonly string _testDir;

        public CopyWorkerTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { }
        }

        [Fact]
        public void Copy_SmallFile_ByteIdentical()
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            // Create 64 KB test file with random data
            var data = new byte[64 * 1024];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(src, data);

            // Pre-allocate dest
            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(data.Length);

            var chunk = new ChunkDefinition(0, data.Length, 0);
            var tracker = new ProgressTracker(1, data.Length);
            var cts = new CancellationTokenSource();

            var result = CopyWorker.Copy(src, dst, chunk, 4096, 0, tracker, null, cts);

            Assert.True(result.Success);
            Assert.Equal(0, result.ChunkIndex);

            // Verify byte-identical
            string srcHash = ComputeHash(src);
            string dstHash = ComputeHash(dst);
            Assert.Equal(srcHash, dstHash);
        }

        [Fact]
        public void Copy_TracksProgress()
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            var data = new byte[32 * 1024];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(src, data);

            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(data.Length);

            var chunk = new ChunkDefinition(0, data.Length, 0);
            var tracker = new ProgressTracker(1, data.Length);
            var cts = new CancellationTokenSource();

            CopyWorker.Copy(src, dst, chunk, 4096, 0, tracker, null, cts);

            var snap = tracker.GetSnapshot();
            Assert.Equal(data.Length, snap.TotalBytes);
        }

        [Fact]
        public void Copy_CancellationStopsWork()
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            // Create a larger file so cancellation can interrupt
            var data = new byte[1 * 1024 * 1024];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(src, data);

            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(data.Length);

            var chunk = new ChunkDefinition(0, data.Length, 0);
            var tracker = new ProgressTracker(1, data.Length);
            var cts = new CancellationTokenSource();
            cts.Cancel(); // Pre-cancel

            var result = CopyWorker.Copy(src, dst, chunk, 4096, 0, tracker, null, cts);

            Assert.False(result.Success);
        }

        [Fact]
        public void Copy_RetryOnFailure_SucceedsAfterSourceAppears()
        {
            // Simulate: source doesn't exist initially (will fail), then create it
            // CopyWorker retries with exponential backoff, source appears on retry
            string src = Path.Combine(_testDir, "src_delayed.bin");
            string dst = Path.Combine(_testDir, "dst_delayed.bin");

            var data = new byte[32 * 1024];
            new Random(42).NextBytes(data);

            // Pre-allocate dest
            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(data.Length);

            var chunk = new ChunkDefinition(0, data.Length, 0);
            var tracker = new ProgressTracker(1, data.Length);
            var cts = new CancellationTokenSource();

            // Write source before copy so retry can find it
            // (CopyWorker re-opens streams on each attempt)
            File.WriteAllBytes(src, data);

            // Lock source to cause first attempt to fail, then unlock via a timer
            FileStream lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);
            // Release lock after 1 second (retry backoff is 2^1=2s, so it'll be free by then)
            var timer = new Timer(_ =>
            {
                lockStream.Dispose();
            }, null, 1000, Timeout.Infinite);

            var result = CopyWorker.Copy(src, dst, chunk, 4096, 2, tracker, null, cts);
            timer.Dispose();

            Assert.True(result.Success, "Expected retry to succeed after lock released. Error: " + result.ErrorMessage);
            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        [Fact]
        public void Copy_PermanentFailure_CancelsAllWorkers()
        {
            string src = Path.Combine(_testDir, "nonexistent.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            // Pre-allocate dest
            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(1024);

            var chunk = new ChunkDefinition(0, 1024, 0);
            var tracker = new ProgressTracker(1, 1024);
            var cts = new CancellationTokenSource();

            // Source doesn't exist - all retries will fail
            var result = CopyWorker.Copy(src, dst, chunk, 4096, 0, tracker, null, cts);

            Assert.False(result.Success);
            Assert.True(cts.IsCancellationRequested, "CTS should be cancelled on permanent failure");
        }

        [Fact]
        public void Copy_RetryResetsProgress()
        {
            // Verify that ResetChunk is called on retry so progress doesn't double-count
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            var data = new byte[32 * 1024];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(src, data);

            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(data.Length);

            var chunk = new ChunkDefinition(0, data.Length, 0);
            var tracker = new ProgressTracker(1, data.Length);
            var cts = new CancellationTokenSource();

            // Lock source, let it fail attempt 0, release for attempt 1
            FileStream lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);
            var timer = new Timer(_ => { lockStream.Dispose(); }, null, 1000, Timeout.Infinite);

            var result = CopyWorker.Copy(src, dst, chunk, 4096, 2, tracker, null, cts);
            timer.Dispose();

            Assert.True(result.Success);
            var snap = tracker.GetSnapshot();
            // Total should equal file size, not 2x file size from double-counting
            Assert.Equal(data.Length, snap.TotalBytes);
        }

        private static string ComputeHash(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                var hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "");
            }
        }
    }
}
