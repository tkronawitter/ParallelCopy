using System;
using System.IO;
using System.Linq;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class ResumeTests : IDisposable
    {
        private const int Size = 4 * 1024 * 1024;
        private const byte Marker = 0xAB;

        private readonly string _testDir;
        private readonly string _src;
        private readonly string _dst;
        private readonly byte[] _srcData;
        private readonly ChunkDefinition[] _chunks;

        public ResumeTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
            _src = Path.Combine(_testDir, "src.bin");
            _dst = Path.Combine(_testDir, "dst.bin");
            _srcData = new byte[Size];
            new Random(7).NextBytes(_srcData);
            File.WriteAllBytes(_src, _srcData);
            _chunks = ChunkPlanner.Plan(Size, 4);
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

        private CopyOptions Opts(Action<CopyOptions> tweak = null)
        {
            var o = new CopyOptions
            {
                Source = _src,
                Dest = _dst,
                Threads = 4,
                BufferMb = 1,
                Quiet = true,
                SingleStreamThreshold = 0
            };
            tweak?.Invoke(o);
            return o;
        }

        private CheckpointBinding Binding(int chunkCount = 4)
        {
            return new CheckpointBinding(Path.GetFullPath(_src), new FileInfo(_src).Length,
                File.GetLastWriteTimeUtc(_src).Ticks, Path.GetFullPath(_dst),
                FileIdentity.FromPath(_dst, out _)?.ToPersistentId(),
                File.GetCreationTimeUtc(_dst).Ticks, chunkCount, 4096);
        }

        private void FullCopy()
        {
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts()));
            Assert.Equal(_srcData.Length, new FileInfo(_dst).Length);
        }

        private void Fill(int chunkIndex, byte value)
        {
            var c = _chunks[chunkIndex];
            using (var fs = new FileStream(_dst, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Seek(c.Start, SeekOrigin.Begin);
                var buf = new byte[c.Length];
                if (value != 0)
                    for (int i = 0; i < buf.Length; i++) buf[i] = value;
                fs.Write(buf, 0, buf.Length);
            }
        }

        /// <summary>
        /// Interrupted copy: chunks 0-1 hold the marker and are listed as done,
        /// chunks 2-3 are zeros.
        /// </summary>
        private void MakeInterrupted()
        {
            FullCopy();
            Fill(0, Marker);
            Fill(1, Marker);
            Fill(2, 0);
            Fill(3, 0);
            new CheckpointManager(_dst, null).Save(Binding(), () => new[] { 0, 1 });
            Assert.True(File.Exists(CheckpointFile));
        }

        private byte[] Range(int chunkIndex)
        {
            var c = _chunks[chunkIndex];
            var all = File.ReadAllBytes(_dst);
            return all.Skip((int)c.Start).Take((int)c.Length).ToArray();
        }

        private byte[] SrcRange(int chunkIndex)
        {
            var c = _chunks[chunkIndex];
            return _srcData.Skip((int)c.Start).Take((int)c.Length).ToArray();
        }

        private void AssertMarker(int chunkIndex)
        {
            Assert.True(Range(chunkIndex).All(b => b == Marker), "chunk " + chunkIndex + " lost the marker");
        }

        private void AssertChunkEqualsSource(int chunkIndex)
        {
            Assert.True(Range(chunkIndex).SequenceEqual(SrcRange(chunkIndex)), "chunk " + chunkIndex + " differs from source");
        }

        private void AssertWholeEqualsSource()
        {
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(_srcData), "dest differs from source");
        }

        // 1
        [Fact]
        public void Resume_ValidCheckpoint_SkipsDoneChunks()
        {
            MakeInterrupted();
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
            AssertMarker(0);
            AssertMarker(1);
            AssertChunkEqualsSource(2);
            AssertChunkEqualsSource(3);
            Assert.False(File.Exists(CheckpointFile));
        }

        // 2
        [Fact]
        public void Resume_WithVerify_DetectsMarkerAndKeepsDest()
        {
            MakeInterrupted();
            Assert.Equal(2, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.Verify = true; })));
            Assert.False(File.Exists(CheckpointFile));
            Assert.True(File.Exists(_dst));
        }

        [Fact]
        public void Resume_WithVerifyAndDeleteOnError_DeletesDest()
        {
            MakeInterrupted();
            Assert.Equal(2, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.Verify = true; o.DeleteOnError = true; })));
            Assert.False(File.Exists(CheckpointFile));
            Assert.False(File.Exists(_dst));
        }

        // 3
        [Fact]
        public void Force_OverInterruptedState_CopiesEverything()
        {
            MakeInterrupted();
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => o.Force = true)));
            AssertWholeEqualsSource();
            Assert.False(File.Exists(CheckpointFile));
        }

        // 4
        [Fact]
        public void NoFlags_DestAndCheckpointExist_Returns4AndTouchesNothing()
        {
            MakeInterrupted();
            var destBefore = File.ReadAllBytes(_dst);
            var cpBefore = File.ReadAllText(CheckpointFile);
            Assert.Equal(4, FileCopyOrchestrator.Execute(Opts()));
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(destBefore));
            Assert.Equal(cpBefore, File.ReadAllText(CheckpointFile));
        }

        // 5
        [Fact]
        public void Resume_NoCheckpoint_Returns9AndDestUntouched()
        {
            FullCopy();
            var before = File.ReadAllBytes(_dst);
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(before));
        }

        [Fact]
        public void Resume_DestMissing_Returns9()
        {
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
            Assert.False(File.Exists(_dst));
        }

        [Fact]
        public void Resume_DestTruncated_Returns9AndLengthUnchanged()
        {
            MakeInterrupted();
            using (var fs = new FileStream(_dst, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                fs.SetLength(Size - 4096);
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
            Assert.Equal(Size - 4096, new FileInfo(_dst).Length);
        }

        // 6
        [Fact]
        public void Resume_SourceLastWriteChanged_Returns9()
        {
            MakeInterrupted();
            File.SetLastWriteTimeUtc(_src, File.GetLastWriteTimeUtc(_src).AddMinutes(5));
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
        }

        [Fact]
        public void Resume_DifferentThreadCount_Returns9()
        {
            MakeInterrupted();
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.Threads = 2; })));
        }

        // 7
        [Fact]
        public void Resume_DestRecreatedAtSameLength_Returns9()
        {
            MakeInterrupted();
            File.Delete(_dst);
            using (var fs = new FileStream(_dst, FileMode.CreateNew, FileAccess.Write))
                fs.SetLength(Size);
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
        }

        // 8
        private void MakeAllDoneMarkerFile()
        {
            FullCopy();
            for (int i = 0; i < 4; i++) Fill(i, Marker);
            new CheckpointManager(_dst, null).Save(Binding(), () => new[] { 0, 1, 2, 3 });
        }

        [Fact]
        public void Resume_AllChunksDone_WithoutVerify_TrustsCheckpoint()
        {
            MakeAllDoneMarkerFile();
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
            Assert.False(File.Exists(CheckpointFile));
            for (int i = 0; i < 4; i++) AssertMarker(i);
        }

        [Fact]
        public void Resume_AllChunksDone_WithVerify_Returns2()
        {
            MakeAllDoneMarkerFile();
            Assert.Equal(2, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.Verify = true; })));
            Assert.False(File.Exists(CheckpointFile));
        }

        // 9
        [Fact]
        public void Resume_Conflicts_Return3()
        {
            Assert.Equal(3, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.Force = true; })));
            Assert.Equal(3, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.NoCheckpoint = true; })));
            Assert.Equal(3, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.VerifyOnly = true; })));
            Assert.Equal(3, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.PreallocOnly = true; o.Size = Size; })));
            Assert.False(File.Exists(_dst));
        }

        // 10
        [Fact]
        public void DryRun_Resume_ValidCheckpoint_ChangesNothing()
        {
            MakeInterrupted();
            var destBefore = File.ReadAllBytes(_dst);
            var cpBefore = File.ReadAllText(CheckpointFile);
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => { o.DryRun = true; o.Resume = true; })));
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(destBefore));
            Assert.Equal(cpBefore, File.ReadAllText(CheckpointFile));
        }

        [Fact]
        public void DryRun_Resume_NoCheckpoint_Returns9()
        {
            FullCopy();
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => { o.DryRun = true; o.Resume = true; })));
        }

        [Fact]
        public void DryRun_Force_KeepsCheckpoint()
        {
            MakeInterrupted();
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => { o.DryRun = true; o.Force = true; })));
            Assert.True(File.Exists(CheckpointFile));
        }

        // 11
        [Fact]
        public void OrphanCheckpoint_DestMissing_FreshCopy()
        {
            MakeInterrupted();
            File.Delete(_dst);
            Assert.True(File.Exists(CheckpointFile));
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts()));
            AssertWholeEqualsSource();
            Assert.False(File.Exists(CheckpointFile));
        }

        // 12
        [Fact]
        public void PreallocOnly_Force_RemovesStaleCheckpoint()
        {
            MakeInterrupted();
            Assert.Equal(0, FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = _dst,
                Size = Size,
                PreallocOnly = true,
                Force = true,
                Quiet = true
            }));
            Assert.False(File.Exists(CheckpointFile));
        }

        // 13
        [Fact]
        public void NoCheckpoint_NeverWritesCheckpoint()
        {
            bool existedAtVerify = true;
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o =>
            {
                o.NoCheckpoint = true;
                o.Verify = true;
                o.PhaseHook = phase => { if (phase == "verify") existedAtVerify = File.Exists(CheckpointFile); };
            })));
            Assert.False(existedAtVerify);
            Assert.False(File.Exists(CheckpointFile));
        }

        [Fact]
        public void WithoutNoCheckpoint_CheckpointPresentAtVerify()
        {
            bool existedAtVerify = false;
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o =>
            {
                o.Verify = true;
                o.PhaseHook = phase => { if (phase == "verify") existedAtVerify = File.Exists(CheckpointFile); };
            })));
            Assert.True(existedAtVerify);
            Assert.False(File.Exists(CheckpointFile));
        }

        // 14
        [Fact]
        public void Resume_WithNoPrealloc_KeepsMarker()
        {
            MakeInterrupted();
            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.NoPrealloc = true; })));
            AssertMarker(0);
            AssertMarker(1);
            AssertChunkEqualsSource(2);
            AssertChunkEqualsSource(3);
        }

        // 15
        [Fact]
        public void Resume_CorruptCheckpoint_Returns9()
        {
            MakeInterrupted();
            File.WriteAllText(CheckpointFile, "this is not json {{{");
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
        }

        // ---- review follow-ups ----

        private static Action<string> CancelOn(string phase, System.Threading.CancellationTokenSource cts)
        {
            return p => { if (p == phase) cts.Cancel(); };
        }

        [Fact]
        public void OwnCheckpoint_CancelDuringVerify_ThenResumeVerify_Completes()
        {
            // The checkpoint here is written by the orchestrator itself, not by
            // the test, so a drift between BuildBinding and Load would fail.
            using (var cts = new System.Threading.CancellationTokenSource())
            {
                Assert.Equal(6, FileCopyOrchestrator.Execute(Opts(o =>
                {
                    o.Verify = true;
                    o.TestCancelToken = cts.Token;
                    o.PhaseHook = CancelOn("verify", cts);
                })));
            }
            Assert.True(File.Exists(CheckpointFile), "exit 6 during verify must keep the checkpoint");

            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(o => { o.Resume = true; o.Verify = true; })));
            Assert.False(File.Exists(CheckpointFile));
            AssertWholeEqualsSource();
        }

        [Fact]
        public void ForceNoPrealloc_CancelAtCopyStart_CheckpointAlreadyGone()
        {
            // Proves the checkpoint is removed before the first write, not only
            // at the end of a successful run.
            MakeInterrupted();
            using (var cts = new System.Threading.CancellationTokenSource())
            {
                Assert.Equal(6, FileCopyOrchestrator.Execute(Opts(o =>
                {
                    o.Force = true;
                    o.NoPrealloc = true;
                    o.TestCancelToken = cts.Token;
                    o.PhaseHook = CancelOn("copy", cts);
                })));
            }
            Assert.False(File.Exists(CheckpointFile));
            Assert.True(File.Exists(_dst), "--no-prealloc destination must be kept on cancel");
            Assert.Equal(9, FileCopyOrchestrator.Execute(Opts(o => o.Resume = true)));
        }

        [Fact]
        public void Force_CheckpointCannotBeDeleted_Returns1AndDestUntouched()
        {
            MakeInterrupted();
            byte[] before = File.ReadAllBytes(_dst);
            // Open without FILE_SHARE_DELETE: File.Delete on the checkpoint fails.
            using (new FileStream(CheckpointFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal(1, FileCopyOrchestrator.Execute(Opts(o => o.Force = true)));
            }
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(before), "destination must not be written");
            Assert.True(File.Exists(CheckpointFile));
        }

        private Action<string> TruncateSourceOnCopy()
        {
            return p =>
            {
                if (p != "copy") return;
                using (var fs = new FileStream(_src, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    fs.SetLength(Size / 2);
            };
        }

        [Fact]
        public void ChunkFailure_KeepsCheckpointWrittenBeforeFirstChunk()
        {
            Assert.Equal(1, FileCopyOrchestrator.Execute(Opts(o =>
            {
                o.Retries = 0;
                o.PhaseHook = TruncateSourceOnCopy();
            })));
            Assert.True(File.Exists(_dst));
            Assert.True(File.Exists(CheckpointFile), "exit 1 without --delete-on-error must keep the checkpoint");
        }

        [Fact]
        public void ChunkFailure_DeleteOnError_RemovesDestAndCheckpoint()
        {
            Assert.Equal(1, FileCopyOrchestrator.Execute(Opts(o =>
            {
                o.Retries = 0;
                o.DeleteOnError = true;
                o.PhaseHook = TruncateSourceOnCopy();
            })));
            Assert.False(File.Exists(_dst));
            Assert.False(File.Exists(CheckpointFile));
        }

        [Fact]
        public void PreallocOnly_DryRun_Returns3AndTouchesNothing()
        {
            MakeInterrupted();
            byte[] before = File.ReadAllBytes(_dst);
            Assert.Equal(3, FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = _dst,
                Size = Size,
                PreallocOnly = true,
                DryRun = true,
                Force = true,
                Quiet = true
            }));
            Assert.True(File.ReadAllBytes(_dst).SequenceEqual(before));
            Assert.True(File.Exists(CheckpointFile));
        }
    }
}
