using System;
using System.IO;
using System.Linq;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class CheckpointManagerTests : IDisposable
    {
        private readonly string _testDir;
        private readonly string _destPath;

        public CheckpointManagerTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
            _destPath = Path.Combine(_testDir, "dest.bin");
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { }
        }

        [Fact]
        public void SaveLoad_RoundTrip()
        {
            var mgr = new CheckpointManager(_destPath, null);
            var completed = new[] { 0, 2, 5 };

            mgr.Save(1000000, 8, completed);

            var loaded = mgr.Load(1000000, 8);
            Assert.Equal(3, loaded.Count);
            Assert.Contains(0, loaded);
            Assert.Contains(2, loaded);
            Assert.Contains(5, loaded);
        }

        [Fact]
        public void Load_NoCheckpoint_ReturnsEmpty()
        {
            var mgr = new CheckpointManager(_destPath, null);
            var loaded = mgr.Load(1000, 4);
            Assert.Empty(loaded);
        }

        [Fact]
        public void Load_SizeMismatch_ReturnsEmpty()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(1000000, 8, new[] { 0, 1 });

            // Load with different file size
            var loaded = mgr.Load(2000000, 8);
            Assert.Empty(loaded);
        }

        [Fact]
        public void Load_ChunkCountMismatch_ReturnsEmpty()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(1000000, 8, new[] { 0, 1 });

            // Load with different chunk count
            var loaded = mgr.Load(1000000, 4);
            Assert.Empty(loaded);
        }

        [Fact]
        public void Load_CorruptJson_ReturnsEmpty()
        {
            var mgr = new CheckpointManager(_destPath, null);
            string checkpointPath = _destPath + ".parallelcopy.checkpoint";
            File.WriteAllText(checkpointPath, "not valid json {{{{");

            var loaded = mgr.Load(1000, 4);
            Assert.Empty(loaded);
        }

        [Fact]
        public void Delete_RemovesCheckpointFiles()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(1000, 4, new[] { 0 });

            string checkpointPath = _destPath + ".parallelcopy.checkpoint";
            Assert.True(File.Exists(checkpointPath));

            mgr.Delete();
            Assert.False(File.Exists(checkpointPath));
        }

        [Fact]
        public void Save_AtomicWrite_NoPartialCheckpoint()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(1000000, 8, Enumerable.Range(0, 5));

            // .tmp should not exist after successful save
            string tmpPath = _destPath + ".parallelcopy.checkpoint.tmp";
            Assert.False(File.Exists(tmpPath));
        }
    }
}
