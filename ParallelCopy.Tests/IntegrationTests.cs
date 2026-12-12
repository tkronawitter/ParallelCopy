using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class IntegrationTests : IDisposable
    {
        private readonly string _testDir;

        public IntegrationTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { }
        }

        [Fact]
        public void FullCopy_4Threads_SHA256Match()
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            // 4 MB test file with random data
            int fileSize = 4 * 1024 * 1024;
            var data = new byte[fileSize];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(src, data);

            int threads = 4;
            int bufferSize = 1 * 1024 * 1024; // 1 MB buffer
            var chunks = ChunkPlanner.Plan(fileSize, threads);
            var tracker = new ProgressTracker(chunks.Length, fileSize);
            var cts = new CancellationTokenSource();

            // Pre-allocate dest
            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(fileSize);

            // Copy all chunks in parallel
            var tasks = chunks.Select(chunk => Task.Run(() =>
                CopyWorker.Copy(src, dst, chunk, bufferSize, 0, tracker, null, cts)
            )).ToArray();

            Task.WaitAll(tasks);

            // All succeeded
            var results = tasks.Select(t => t.Result).ToArray();
            Assert.All(results, r => Assert.True(r.Success));

            // SHA256 match
            string srcHash = ComputeHash(src);
            string dstHash = ComputeHash(dst);
            Assert.Equal(srcHash, dstHash);

            // Size match
            Assert.Equal(new FileInfo(src).Length, new FileInfo(dst).Length);
        }

        [Fact]
        public void FullCopy_WithCheckpoint_ResumeCompletes()
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            int fileSize = 2 * 1024 * 1024;
            var data = new byte[fileSize];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(src, data);

            int threads = 4;
            int bufferSize = 512 * 1024;
            var chunks = ChunkPlanner.Plan(fileSize, threads);

            // Pre-allocate
            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(fileSize);

            // Copy only first 2 chunks
            var tracker1 = new ProgressTracker(chunks.Length, fileSize);
            var cts1 = new CancellationTokenSource();
            for (int i = 0; i < 2; i++)
                CopyWorker.Copy(src, dst, chunks[i], bufferSize, 0, tracker1, null, cts1);

            // Save checkpoint
            var checkpointMgr = new CheckpointManager(dst, null);
            var binding = new CheckpointBinding(src, fileSize, File.GetLastWriteTimeUtc(src).Ticks,
                                                dst, null, File.GetCreationTimeUtc(dst).Ticks, chunks.Length, 4096);
            checkpointMgr.Save(binding, () => new[] { 0, 1 });

            // Load checkpoint and resume remaining chunks
            var load = checkpointMgr.Load(binding);
            Assert.Equal(CheckpointLoadStatus.Ok, load.Status);
            var completed = load.Completed;
            Assert.Equal(2, completed.Count);

            var pending = chunks.Where(c => !completed.Contains(c.Index)).ToArray();
            var tracker2 = new ProgressTracker(chunks.Length, fileSize);
            var cts2 = new CancellationTokenSource();
            foreach (var chunk in pending)
                CopyWorker.Copy(src, dst, chunk, bufferSize, 0, tracker2, null, cts2);

            // Verify
            string srcHash = ComputeHash(src);
            string dstHash = ComputeHash(dst);
            Assert.Equal(srcHash, dstHash);

            checkpointMgr.Delete();
        }

        [Fact]
        public void FullCopy_8Threads_LargerFile()
        {
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            // 16 MB
            int fileSize = 16 * 1024 * 1024;
            var data = new byte[fileSize];
            new Random(123).NextBytes(data);
            File.WriteAllBytes(src, data);

            int threads = 8;
            int bufferSize = 1 * 1024 * 1024;
            var chunks = ChunkPlanner.Plan(fileSize, threads);
            var tracker = new ProgressTracker(chunks.Length, fileSize);
            var cts = new CancellationTokenSource();

            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(fileSize);

            var tasks = chunks.Select(chunk => Task.Run(() =>
                CopyWorker.Copy(src, dst, chunk, bufferSize, 0, tracker, null, cts)
            )).ToArray();

            Task.WaitAll(tasks);

            Assert.All(tasks.Select(t => t.Result), r => Assert.True(r.Success));
            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        [Fact]
        public void SmallFile_ClampsToSingleStream()
        {
            // File under 1 GB threshold should auto-clamp to 1 thread
            string src = Path.Combine(_testDir, "small.bin");
            string dst = Path.Combine(_testDir, "small_dst.bin");

            var data = new byte[1 * 1024 * 1024]; // 1 MB
            new Random(99).NextBytes(data);
            File.WriteAllBytes(src, data);

            var options = new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 8,
                BufferMb = 1,
                Quiet = true,
            };

            int exitCode = FileCopyOrchestrator.Execute(options);

            Assert.Equal(0, exitCode);
            // Thread count should have been clamped to 1
            Assert.Equal(1, options.Threads);
            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        [Fact]
        public void SmallFile_ExplicitSingleThread_NoClamp()
        {
            // If user already set --threads 1, no clamping needed
            string src = Path.Combine(_testDir, "small2.bin");
            string dst = Path.Combine(_testDir, "small2_dst.bin");

            var data = new byte[512 * 1024]; // 512 KB
            new Random(77).NextBytes(data);
            File.WriteAllBytes(src, data);

            var options = new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 1,
                BufferMb = 1,
                Quiet = true,
            };

            int exitCode = FileCopyOrchestrator.Execute(options);

            Assert.Equal(0, exitCode);
            Assert.Equal(1, options.Threads);
            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        [Fact]
        public void OrchestratorCopy_SmallFile_WithVerify()
        {
            // End-to-end: small file + verify through orchestrator
            string src = Path.Combine(_testDir, "verify_small.bin");
            string dst = Path.Combine(_testDir, "verify_small_dst.bin");

            var data = new byte[2 * 1024 * 1024]; // 2 MB
            new Random(55).NextBytes(data);
            File.WriteAllBytes(src, data);

            var options = new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 4,
                BufferMb = 1,
                Verify = true,
                Quiet = true,
            };

            int exitCode = FileCopyOrchestrator.Execute(options);

            Assert.Equal(0, exitCode);
            Assert.Equal(1, options.Threads); // clamped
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
