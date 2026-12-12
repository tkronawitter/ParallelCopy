using System;
using System.IO;
using System.Threading;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class CancelAndFailureExitTests : IDisposable
    {
        private readonly string _testDir;

        public CancelAndFailureExitTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            foreach (var f in Directory.GetFiles(_testDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
            try { Directory.Delete(_testDir, true); } catch { }
        }

        private string P(string name)
        {
            return Path.Combine(_testDir, name);
        }

        private byte[] CreateTestFile(string name, int size, int seed = 42)
        {
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(P(name), data);
            return data;
        }

        private static void TruncateToHalf(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.SetLength(fs.Length / 2);
            }
        }

        private static CopyOptions Opts(string src, string dst)
        {
            return new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 1,
                BufferMb = 1,
                Quiet = true
            };
        }

        private static Action<string> CancelOn(string phase, CancellationTokenSource cts)
        {
            return p => { if (p == phase) cts.Cancel(); };
        }

        // --- Permanent chunk failure: exit 1, never 6 ---

        [Fact]
        public void ChunkFailure_ReturnsOneNotSix()
        {
            CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");
            var o = Opts(src, P("dst.bin"));
            o.Retries = 0;
            o.PhaseHook = p => { if (p == "copy") TruncateToHalf(src); };

            Assert.Equal(1, FileCopyOrchestrator.Execute(o));
        }

        [Fact]
        public void ChunkFailure_DeleteOnError_ReturnsOneAndDeletesDest()
        {
            CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");
            string dst = P("dst.bin");
            var o = Opts(src, dst);
            o.Retries = 0;
            o.DeleteOnError = true;
            o.PhaseHook = p => { if (p == "copy") TruncateToHalf(src); };

            Assert.Equal(1, FileCopyOrchestrator.Execute(o));
            Assert.False(File.Exists(dst));
        }

        [Fact]
        public void ChunkFailure_WithoutDeleteOnError_KeepsDest()
        {
            CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");
            string dst = P("dst.bin");
            var o = Opts(src, dst);
            o.Retries = 0;
            o.PhaseHook = p => { if (p == "copy") TruncateToHalf(src); };

            Assert.Equal(1, FileCopyOrchestrator.Execute(o));
            Assert.True(File.Exists(dst));
            // The checkpoint file may or may not exist; deliberately not asserted.
        }

        // --- Cancel ---

        [Fact]
        public void Cancel_BeforeAllocation_ReturnsSixAndNoDest()
        {
            CreateTestFile("src.bin", 512 * 1024);
            string dst = P("dst.bin");
            using (var cts = new CancellationTokenSource())
            {
                var o = Opts(P("src.bin"), dst);
                o.TestCancelToken = cts.Token;
                o.PhaseHook = CancelOn("allocate", cts);

                Assert.Equal(6, FileCopyOrchestrator.Execute(o));
                Assert.False(File.Exists(dst));
            }
        }

        [Fact]
        public void Cancel_AfterAllocation_ReturnsSixRemovesFreshDestSourceUnchanged()
        {
            // Ctrl+C after this run allocated the dest (SetFileValidData has no
            // cancel point) but before any data was written: the file holds only
            // stale disk data and is removed.
            byte[] original = CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");
            string dst = P("dst.bin");
            using (var cts = new CancellationTokenSource())
            {
                var o = Opts(src, dst);
                o.TestCancelToken = cts.Token;
                o.PhaseHook = CancelOn("copy", cts);

                Assert.Equal(6, FileCopyOrchestrator.Execute(o));
                Assert.False(File.Exists(dst));
                Assert.Equal(original, File.ReadAllBytes(src));
            }
        }

        [Fact]
        public void Cancel_AtCopyStart_NoPrealloc_ReturnsSixKeepsDest()
        {
            // Under --no-prealloc the receiving side created the dest; a cancel
            // must never delete it.
            CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");
            string dst = P("dst.bin");
            using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write))
                fs.SetLength(512 * 1024);
            using (var cts = new CancellationTokenSource())
            {
                var o = Opts(src, dst);
                o.NoPrealloc = true;
                o.Force = true;
                o.TestCancelToken = cts.Token;
                o.PhaseHook = CancelOn("copy", cts);

                Assert.Equal(6, FileCopyOrchestrator.Execute(o));
                Assert.True(File.Exists(dst));
                Assert.Equal(512 * 1024, new FileInfo(dst).Length);
            }
        }

        [Fact]
        public void Cancel_DuringVerifyAfterCompleteCopy_ReturnsSixAndKeepsDest()
        {
            byte[] original = CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");
            string dst = P("dst.bin");
            using (var cts = new CancellationTokenSource())
            {
                var o = Opts(src, dst);
                o.Verify = true;
                o.DeleteOnError = true;
                o.TestCancelToken = cts.Token;
                o.PhaseHook = CancelOn("verify", cts);

                Assert.Equal(6, FileCopyOrchestrator.Execute(o));
                Assert.True(File.Exists(dst));
                Assert.Equal(original, File.ReadAllBytes(dst));
            }
        }

        [Fact]
        public void Cancel_VerifyOnly_ReturnsSix()
        {
            byte[] data = CreateTestFile("src.bin", 256 * 1024);
            File.WriteAllBytes(P("dst.bin"), data);
            using (var cts = new CancellationTokenSource())
            {
                var o = Opts(P("src.bin"), P("dst.bin"));
                o.VerifyOnly = true;
                o.TestCancelToken = cts.Token;
                o.PhaseHook = CancelOn("verify", cts);

                Assert.Equal(6, FileCopyOrchestrator.Execute(o));
            }
        }

        [Fact]
        public void Cancel_PreallocOnly_ReturnsSixAndNoDest()
        {
            string dst = P("pre.bin");
            using (var cts = new CancellationTokenSource())
            {
                var o = new CopyOptions
                {
                    Dest = dst,
                    PreallocOnly = true,
                    Size = 1024 * 1024,
                    Quiet = true,
                    TestCancelToken = cts.Token,
                    PhaseHook = null
                };
                o.PhaseHook = CancelOn("allocate", cts);

                Assert.Equal(6, FileCopyOrchestrator.Execute(o));
                Assert.False(File.Exists(dst));
            }
        }

        // --- State must not leak between runs ---

        [Fact]
        public void CancelledRun_ThenNormalRun_ReturnsSixThenZero()
        {
            byte[] original = CreateTestFile("src.bin", 512 * 1024);
            string src = P("src.bin");

            int first;
            using (var cts1 = new CancellationTokenSource())
            {
                var o1 = Opts(src, P("dst1.bin"));
                o1.TestCancelToken = cts1.Token;
                o1.PhaseHook = CancelOn("allocate", cts1);
                first = FileCopyOrchestrator.Execute(o1);
            }

            int second;
            using (var cts2 = new CancellationTokenSource())
            {
                var o2 = Opts(src, P("dst2.bin"));
                o2.TestCancelToken = cts2.Token;
                second = FileCopyOrchestrator.Execute(o2);
            }

            Assert.Equal(6, first);
            Assert.Equal(0, second);
            Assert.Equal(original, File.ReadAllBytes(P("dst2.bin")));
        }

        // --- Control ---

        [Fact]
        public void NormalCopy_NoHook_ReturnsZero()
        {
            byte[] original = CreateTestFile("src.bin", 512 * 1024);

            Assert.Equal(0, FileCopyOrchestrator.Execute(Opts(P("src.bin"), P("dst.bin"))));
            Assert.Equal(original, File.ReadAllBytes(P("dst.bin")));
        }
    }
}
