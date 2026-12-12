using System;
using System.IO;
using System.Security.Cryptography;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class OrchestratorTests : IDisposable
    {
        private readonly string _testDir;

        public OrchestratorTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            // Clean up checkpoint files too
            foreach (var f in Directory.GetFiles(_testDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
            try { Directory.Delete(_testDir, true); } catch { }
        }

        private byte[] CreateTestFile(string name, int size, int seed = 42)
        {
            string path = Path.Combine(_testDir, name);
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(path, data);
            return data;
        }

        // --- Exit code 0: Success ---

        [Fact]
        public void Execute_BasicCopy_ReturnsZero()
        {
            CreateTestFile("src.bin", 512 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 2,
                BufferMb = 1,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.True(File.Exists(Path.Combine(_testDir, "dst.bin")));
        }

        [Fact]
        public void Execute_WithVerify_ReturnsZero()
        {
            CreateTestFile("src.bin", 256 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 2,
                BufferMb = 1,
                Verify = true,
                Quiet = true
            });

            Assert.Equal(0, result);
        }

        [Fact]
        public void Execute_WithVerify_FilesMatch()
        {
            CreateTestFile("src.bin", 1024 * 1024);
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 4,
                BufferMb = 1,
                Verify = true,
                Quiet = true
            });

            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        // --- Exit code 0: Verify-only ---

        [Fact]
        public void Execute_VerifyOnly_MatchingFiles_ReturnsZero()
        {
            var data = CreateTestFile("src.bin", 128 * 1024);
            File.WriteAllBytes(Path.Combine(_testDir, "dst.bin"), data);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                VerifyOnly = true,
                Quiet = true
            });

            Assert.Equal(0, result);
        }

        [Fact]
        public void Execute_VerifyOnly_MismatchingFiles_ReturnsTwo()
        {
            CreateTestFile("src.bin", 128 * 1024, seed: 1);
            CreateTestFile("dst.bin", 128 * 1024, seed: 2);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                VerifyOnly = true,
                Quiet = true
            });

            Assert.Equal(2, result);
        }

        [Fact]
        public void Execute_VerifyOnly_DestMissing_ReturnsThree()
        {
            CreateTestFile("src.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "nonexistent.bin"),
                VerifyOnly = true,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        // --- Exit code 0: Dry run ---

        [Fact]
        public void Execute_DryRun_DoesNotCreateDest()
        {
            CreateTestFile("src.bin", 64 * 1024);
            string dst = Path.Combine(_testDir, "dst.bin");

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = dst,
                DryRun = true,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.False(File.Exists(dst));
        }

        // --- Exit code 3: Invalid parameters ---

        [Fact]
        public void Execute_SourceNotFound_ReturnsThree()
        {
            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "nonexistent.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_SourceEqualsDesc_ReturnsThree()
        {
            CreateTestFile("src.bin", 1024);
            string path = Path.Combine(_testDir, "src.bin");

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = path,
                Dest = path,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_EmptySource_ReturnsThree()
        {
            File.WriteAllBytes(Path.Combine(_testDir, "empty.bin"), Array.Empty<byte>());

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "empty.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_InvalidThreadCount_ReturnsThree()
        {
            CreateTestFile("src.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 0,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_InvalidBufferMb_ReturnsThree()
        {
            CreateTestFile("src.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                BufferMb = 2048,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_NegativeRetries_ReturnsThree()
        {
            CreateTestFile("src.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Retries = -1,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_DestDirNotFound_ReturnsThree()
        {
            CreateTestFile("src.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = @"C:\temp\nonexistent_dir_12345\dst.bin",
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        // --- Exit code 4: Dest exists without --force ---

        [Fact]
        public void Execute_DestExists_NoForce_ReturnsFour()
        {
            CreateTestFile("src.bin", 1024);
            CreateTestFile("dst.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Force = false,
                Quiet = true
            });

            Assert.Equal(4, result);
        }

        [Fact]
        public void Execute_DestExists_WithForce_ReturnsZero()
        {
            CreateTestFile("src.bin", 64 * 1024);
            CreateTestFile("dst.bin", 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Force = true,
                Threads = 1,
                BufferMb = 1,
                Quiet = true
            });

            Assert.Equal(0, result);
        }

        // --- Checkpoint cleanup ---

        [Fact]
        public void Execute_Success_DeletesCheckpoint()
        {
            CreateTestFile("src.bin", 256 * 1024);
            string dst = Path.Combine(_testDir, "dst.bin");

            FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = dst,
                Threads = 2,
                BufferMb = 1,
                Quiet = true
            });

            Assert.False(File.Exists(dst + ".parallelcopy.checkpoint"));
        }

        // --- Logfile ---

        [Fact]
        public void Execute_WithLog_CreatesLogfile()
        {
            CreateTestFile("src.bin", 64 * 1024);
            string logPath = Path.Combine(_testDir, "copy.log");

            FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 1,
                BufferMb = 1,
                LogPath = logPath,
                Quiet = true
            });

            Assert.True(File.Exists(logPath));
            string logContent = File.ReadAllText(logPath);
            Assert.Contains("Plan:", logContent);
            Assert.Contains("Copy complete", logContent);
        }

        // --- Verbose flag ---

        [Fact]
        public void Execute_Verbose_ReturnsZero()
        {
            CreateTestFile("src.bin", 64 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 2,
                BufferMb = 1,
                Verbose = true,
                Quiet = true
            });

            Assert.Equal(0, result);
        }

        [Fact]
        public void Execute_Verbose_LogContainsSetFileValidData()
        {
            CreateTestFile("src.bin", 64 * 1024);
            string logPath = Path.Combine(_testDir, "verbose.log");

            FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 1,
                BufferMb = 1,
                Verbose = true,
                LogPath = logPath,
                Quiet = true
            });

            string logContent = File.ReadAllText(logPath);
            Assert.Contains("SetFileValidData", logContent);
        }

        [Fact]
        public void Execute_NotVerbose_LogStillContainsDiagnostics()
        {
            // Logger always gets diagnostics regardless of verbose
            CreateTestFile("src.bin", 64 * 1024);
            string logPath = Path.Combine(_testDir, "normal.log");

            FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 1,
                BufferMb = 1,
                Verbose = false,
                LogPath = logPath,
                Quiet = true
            });

            string logContent = File.ReadAllText(logPath);
            Assert.Contains("SetFileValidData", logContent);
        }

        [Fact]
        public void Execute_Verbose_DryRun_ReturnsZero()
        {
            CreateTestFile("src.bin", 64 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                DryRun = true,
                Verbose = true,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.False(File.Exists(Path.Combine(_testDir, "dst.bin")));
        }

        [Fact]
        public void Execute_Verbose_WithVerify_ReturnsZero()
        {
            CreateTestFile("src.bin", 128 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 2,
                BufferMb = 1,
                Verify = true,
                Verbose = true,
                Quiet = true
            });

            Assert.Equal(0, result);
        }

        [Fact]
        public void Execute_Verbose_ForceOverwrite_ReturnsZero()
        {
            // Simulate partial copy then resume with verbose
            var data = CreateTestFile("src.bin", 256 * 1024);
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");

            // First copy (creates dest)
            FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 4,
                BufferMb = 1,
                Quiet = true
            });

            // Second copy with force + verbose (overwrites)
            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 4,
                BufferMb = 1,
                Force = true,
                Verbose = true,
                Verify = true,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        // --- Push mode: --prealloc-only and --no-prealloc ---

        [Fact]
        public void Execute_PreallocOnly_CreatesFileOfExactSize_WithoutSource()
        {
            string dst = Path.Combine(_testDir, "prealloc.bin");

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = dst,
                PreallocOnly = true,
                Size = 1024 * 1024,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.Equal(1024L * 1024, new FileInfo(dst).Length);
        }

        [Fact]
        public void Execute_PreallocOnly_WithoutSize_ReturnsThree()
        {
            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = Path.Combine(_testDir, "prealloc.bin"),
                PreallocOnly = true,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_PreallocOnly_WithNoPrealloc_ReturnsThree()
        {
            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = Path.Combine(_testDir, "prealloc.bin"),
                PreallocOnly = true,
                NoPrealloc = true,
                Size = 1024,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_PreallocOnly_DestExists_NoForce_ReturnsFour()
        {
            string dst = Path.Combine(_testDir, "prealloc.bin");
            File.WriteAllBytes(dst, new byte[16]);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = dst,
                PreallocOnly = true,
                Size = 1024,
                Quiet = true
            });

            Assert.Equal(4, result);
        }

        [Fact]
        public void Execute_NoPrealloc_DestMissing_ReturnsSeven()
        {
            CreateTestFile("src.bin", 256 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 2,
                BufferMb = 1,
                NoPrealloc = true,
                Force = true,
                Quiet = true
            });

            Assert.Equal(7, result);
        }

        [Fact]
        public void Execute_NoPrealloc_DestWrongSize_ReturnsSeven()
        {
            CreateTestFile("src.bin", 256 * 1024);
            string dst = Path.Combine(_testDir, "dst.bin");
            File.WriteAllBytes(dst, new byte[128 * 1024]);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = dst,
                Threads = 2,
                BufferMb = 1,
                NoPrealloc = true,
                Force = true,
                Quiet = true
            });

            Assert.Equal(7, result);
        }

        [Fact]
        public void Execute_NoPrealloc_PreallocatedDest_CopiesByteIdentical()
        {
            // The real push sequence: the receiving side pre-allocates, the
            // sending side writes into that file without touching its size.
            string src = Path.Combine(_testDir, "src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");
            CreateTestFile("src.bin", 512 * 1024);

            int prealloc = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = dst,
                PreallocOnly = true,
                Size = new FileInfo(src).Length,
                Quiet = true
            });
            Assert.Equal(0, prealloc);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = src,
                Dest = dst,
                Threads = 2,
                BufferMb = 1,
                NoPrealloc = true,
                NoCheckpoint = true,
                Force = true,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.Equal(new FileInfo(src).Length, new FileInfo(dst).Length);
            Assert.Equal(ComputeHash(src), ComputeHash(dst));
        }

        // --- Regression tests for push mode ---

        [Fact]
        public void Logger_TwoInstancesOnSameFile_BothWrite()
        {
            // A push copy runs one process per database file. Two of them on one
            // log path used to leave the second dead in the Logger constructor,
            // with exit 1 and no way to tell it from a copy error.
            string log = Path.Combine(_testDir, "shared.log");

            using (var first = new Logger(log))
            using (var second = new Logger(log))
            {
                first.Log("from-first");
                second.Log("from-second");
            }

            string text = File.ReadAllText(log);
            Assert.Contains("from-first", text);
            Assert.Contains("from-second", text);
        }

        [Fact]
        public void Execute_WithLog_SecondProcessOnSameLogStillCopies()
        {
            string log = Path.Combine(_testDir, "shared-run.log");
            CreateTestFile("src.bin", 256 * 1024);

            using (var holder = new Logger(log))
            {
                holder.Log("holding the log open");

                int result = FileCopyOrchestrator.Execute(new CopyOptions
                {
                    Source = Path.Combine(_testDir, "src.bin"),
                    Dest = Path.Combine(_testDir, "dst.bin"),
                    Threads = 2,
                    BufferMb = 1,
                    LogPath = log,
                    Quiet = true
                });

                Assert.Equal(0, result);
            }
        }

        [Fact]
        public void Execute_PreallocOnly_RequireSvd_NeverZeroFills()
        {
            // The exit code has to distinguish the instant allocation from the
            // zero-fill fallback, because on a push copy to a remote host the fallback means
            // writing the whole file size over the wire. Whether
            // SetFileValidData is available depends on the privileges of the
            // test host, so the invariant is asserted rather than one of the two
            // outcomes: either it worked, or the run failed with exit 8 and left
            // nothing behind. What must never happen is a zero-fill.
            string dst = Path.Combine(_testDir, "prealloc.bin");
            string log = Path.Combine(_testDir, "prealloc.log");

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = dst,
                PreallocOnly = true,
                Size = 1024 * 1024,
                RequireSvd = true,
                LogPath = log,
                Quiet = true
            });

            string text = File.ReadAllText(log);
            Assert.DoesNotContain("Falling back to zero-fill", text);

            if (result == 0)
            {
                Assert.Contains("svd=True", text);
                Assert.True(File.Exists(dst));
                Assert.Equal(1024 * 1024, new FileInfo(dst).Length);
            }
            else
            {
                Assert.Equal(8, result);
                Assert.Contains("svd=False", text);
                Assert.False(File.Exists(dst));
            }
        }

        [Fact]
        public void Execute_PreallocOnly_WithoutRequireSvd_AlwaysSucceeds()
        {
            // The fallback stays the default: --require-svd must not change what
            // a caller that did not ask for it gets.
            string dst = Path.Combine(_testDir, "prealloc-default.bin");

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = dst,
                PreallocOnly = true,
                Size = 256 * 1024,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.Equal(256 * 1024, new FileInfo(dst).Length);
        }

        [Fact]
        public void Execute_NoCheckpoint_WritesNoCheckpoint()
        {
            // The checkpoint is dead weight under --noresume, and in a push copy
            // it lands over SMB in the data directory of the target database.
            string log = Path.Combine(_testDir, "noresume.log");
            CreateTestFile("src.bin", 512 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 4,
                BufferMb = 1,
                NoCheckpoint = true,
                LogPath = log,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.DoesNotContain("Checkpoint saved", File.ReadAllText(log));
            Assert.False(File.Exists(Path.Combine(_testDir, "dst.bin.parallelcopy.checkpoint")));
            Assert.False(File.Exists(Path.Combine(_testDir, "dst.bin.parallelcopy.checkpoint.tmp")));
        }

        [Fact]
        public void Execute_WithCheckpointing_WritesCheckpoint()
        {
            // Counterpart to the test above: the guard must not disable the
            // checkpoint for runs that can actually use it.
            string log = Path.Combine(_testDir, "resume.log");
            CreateTestFile("src.bin", 512 * 1024);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = Path.Combine(_testDir, "dst.bin"),
                Threads = 4,
                BufferMb = 1,
                LogPath = log,
                Quiet = true
            });

            Assert.Equal(0, result);
            Assert.Contains("Checkpoint saved", File.ReadAllText(log));
        }

        [Fact]
        public void Execute_NoPrealloc_WithDeleteOnError_ReturnsThree()
        {
            // Deleting a destination the receiving side created turns every
            // retry into exit 7.
            CreateTestFile("src.bin", 256 * 1024);
            string dst = Path.Combine(_testDir, "dst.bin");

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = dst,
                Threads = 2,
                BufferMb = 1,
                NoPrealloc = true,
                DeleteOnError = true,
                Force = true,
                Quiet = true
            });

            Assert.Equal(3, result);
        }

        [Fact]
        public void Execute_NoPrealloc_WithDeleteOnError_RejectedBeforeTouchingDest()
        {
            // The rejection has to come before the copy, not after: a
            // pre-allocated destination must survive it untouched.
            CreateTestFile("src.bin", 256 * 1024);
            string dst = Path.Combine(_testDir, "dst.bin");
            File.WriteAllBytes(dst, new byte[256 * 1024]);

            int result = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = Path.Combine(_testDir, "src.bin"),
                Dest = dst,
                Threads = 2,
                BufferMb = 1,
                NoPrealloc = true,
                DeleteOnError = true,
                Force = true,
                Quiet = true
            });

            Assert.Equal(3, result);
            Assert.True(File.Exists(dst));
            Assert.Equal(256 * 1024, new FileInfo(dst).Length);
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
