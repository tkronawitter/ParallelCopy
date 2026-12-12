using System;
using System.IO;
using System.Linq;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    /// <summary>
    /// Three holes of the old checkpoint code. Only uses options that exist on
    /// the previous version; the checkpoint is written by hand in the old format.
    /// </summary>
    public class CheckpointHoleRegressionTests : IDisposable
    {
        private const int Size = 256 * 1024;

        private readonly string _testDir;
        private readonly string _src;
        private readonly string _dst;
        private readonly byte[] _srcData;

        public CheckpointHoleRegressionTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
            _src = Path.Combine(_testDir, "src.bin");
            _dst = Path.Combine(_testDir, "dst.bin");
            _srcData = new byte[Size];
            new Random(11).NextBytes(_srcData);
            File.WriteAllBytes(_src, _srcData);
        }

        public void Dispose()
        {
            foreach (var f in Directory.GetFiles(_testDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
            try { Directory.Delete(_testDir, true); } catch { }
        }

        private string CheckpointFile => _dst + ".parallelcopy.checkpoint";

        private void WriteOldCheckpoint()
        {
            File.WriteAllText(CheckpointFile,
                "{\"FileSize\":" + Size + ",\"ChunkCount\":1,\"CompletedChunks\":[{\"Index\":0}]}");
        }

        // H1: exit 2, then --force without --verify must really copy.
        [Fact]
        public void H1_ForceOverZeroedDestWithAllDoneCheckpoint_ActuallyCopies()
        {
            File.WriteAllBytes(_dst, new byte[Size]);
            WriteOldCheckpoint();

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = _src,
                Dest = _dst,
                Threads = 1,
                BufferMb = 1,
                Force = true,
                Quiet = true
            });

            Assert.True(File.Exists(_dst));
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(_srcData),
                "dest does not equal source (exit code " + result + "): checkpoint skipped the copy");
        }

        // H2: checkpoint says all done, dest missing.
        [Fact]
        public void H2_AllDoneCheckpointDestMissing_NoFalseSuccess()
        {
            WriteOldCheckpoint();
            Assert.False(File.Exists(_dst));

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = _src,
                Dest = _dst,
                Threads = 1,
                BufferMb = 1,
                Quiet = true
            });

            bool equal = File.Exists(_dst) && File.ReadAllBytes(_dst).SequenceEqual(_srcData);
            Assert.True(result != 0 || equal,
                "exit 0 reported but dest " + (File.Exists(_dst) ? "differs from source" : "does not exist"));
        }

        // H3: a stale checkpoint must not survive --prealloc-only --force.
        [Fact]
        public void H3_PreallocOnlyForce_RemovesStaleCheckpoint()
        {
            File.WriteAllBytes(_dst, new byte[Size]);
            WriteOldCheckpoint();

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = _dst,
                Size = Size,
                PreallocOnly = true,
                Force = true,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.False(File.Exists(CheckpointFile));
        }
    }
}
