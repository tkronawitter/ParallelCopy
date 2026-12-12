using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    /// <summary>
    /// --zero-fill (allocation by writing zeros) and --quiet (no console output
    /// from pre-allocation or from missing-argument errors).
    /// </summary>
    [Collection("Console")]
    public class ZeroFillAndQuietTests : IDisposable
    {
        private const string ZeroFillLine = "zero-fill (--zero-fill), SetFileValidData not used";
        private const string SvdLine = "SetFileValidData: priv=";

        private readonly string _testDir;
        private readonly System.IO.TextWriter _origOut;

        public ZeroFillAndQuietTests()
        {
            _origOut = Console.Out;
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_ZfQ_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            Console.SetOut(_origOut);
            foreach (var f in Directory.GetFiles(_testDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
            try { Directory.Delete(_testDir, true); } catch { }
        }

        private string CreateSource(string name, int size)
        {
            string path = Path.Combine(_testDir, name);
            var data = new byte[size];
            new Random(11).NextBytes(data);
            File.WriteAllBytes(path, data);
            return path;
        }

        private static CopyOptions CopyOpts(string src, string dst)
        {
            return new CopyOptions { Source = src, Dest = dst, Threads = 1, BufferMb = 1, Retries = 0 };
        }

        private static string RunCaptured(CopyOptions options, out int exit)
        {
            var original = Console.Out;
            var sw = new StringWriter();
            try
            {
                Console.SetOut(sw);
                exit = FileCopyOrchestrator.Execute(options);
            }
            finally
            {
                Console.SetOut(original);
            }
            return sw.ToString();
        }

        // ---- 1-3: log content ----

        [Fact]
        public void PreallocOnly_ZeroFill_WritesZerosAndLogsZeroFill()
        {
            string dest = Path.Combine(_testDir, "pre.bin");
            string log = Path.Combine(_testDir, "pre.log");
            long size = 3L * 1024 * 1024;

            int exit = FileCopyOrchestrator.Execute(new CopyOptions
            {
                Dest = dest, PreallocOnly = true, Size = size, ZeroFill = true, LogPath = log, Quiet = true
            });

            Assert.Equal(0, exit);
            Assert.Equal(size, new FileInfo(dest).Length);
            Assert.True(File.ReadAllBytes(dest).All(b => b == 0));
            string text = File.ReadAllText(log);
            Assert.Contains(ZeroFillLine, text);
            Assert.DoesNotContain(SvdLine, text);
        }

        [Fact]
        public void Copy_ZeroFill_CopiesAndLogsZeroFill()
        {
            string src = CreateSource("src.bin", 1024 * 1024);
            string dest = Path.Combine(_testDir, "dst.bin");
            string log = Path.Combine(_testDir, "copy.log");
            var o = CopyOpts(src, dest);
            o.ZeroFill = true;
            o.LogPath = log;
            o.Quiet = true;

            int exit = FileCopyOrchestrator.Execute(o);

            Assert.Equal(0, exit);
            Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dest));
            string text = File.ReadAllText(log);
            Assert.Contains(ZeroFillLine, text);
            Assert.DoesNotContain(SvdLine, text);
        }

        [Fact]
        public void Copy_WithoutZeroFill_LogsSetFileValidData()
        {
            string src = CreateSource("src.bin", 1024 * 1024);
            string dest = Path.Combine(_testDir, "dst.bin");
            string log = Path.Combine(_testDir, "ctl.log");
            var o = CopyOpts(src, dest);
            o.LogPath = log;
            o.Quiet = true;

            int exit = FileCopyOrchestrator.Execute(o);

            Assert.Equal(0, exit);
            Assert.Contains(SvdLine, File.ReadAllText(log));
        }

        // ---- 4: exclusive pairs ----

        [Fact]
        public void ZeroFill_WithRequireSvd_ReturnsThreeAndCreatesNoDest()
        {
            string src = CreateSource("src.bin", 4096);
            string dest = Path.Combine(_testDir, "dst.bin");
            var o = CopyOpts(src, dest);
            o.ZeroFill = true;
            o.RequireSvd = true;
            o.Quiet = true;

            Assert.Equal(3, FileCopyOrchestrator.Execute(o));
            Assert.False(File.Exists(dest));
        }

        [Fact]
        public void ZeroFill_WithNoPrealloc_ReturnsThreeAndLeavesDestUnchanged()
        {
            string src = CreateSource("src.bin", 4096);
            string dest = Path.Combine(_testDir, "dst.bin");
            var existing = new byte[4096];
            File.WriteAllBytes(dest, existing);
            var o = CopyOpts(src, dest);
            o.ZeroFill = true;
            o.NoPrealloc = true;
            o.Quiet = true;

            Assert.Equal(3, FileCopyOrchestrator.Execute(o));
            Assert.Equal(existing, File.ReadAllBytes(dest));
        }

        [Fact]
        public void ZeroFill_WithResume_ReturnsThreeAndLeavesDestUnchanged()
        {
            string src = CreateSource("src.bin", 4096);
            string dest = Path.Combine(_testDir, "dst.bin");
            var existing = new byte[4096];
            File.WriteAllBytes(dest, existing);
            var o = CopyOpts(src, dest);
            o.ZeroFill = true;
            o.Resume = true;
            o.Quiet = true;

            Assert.Equal(3, FileCopyOrchestrator.Execute(o));
            Assert.Equal(existing, File.ReadAllBytes(dest));
        }

        // ---- 5: --quiet silences pre-allocation ----

        private static void AssertNoPreallocOutput(string text)
        {
            Assert.DoesNotContain("Pre-allocation", text);
            Assert.DoesNotContain("Pre-fill", text);
            Assert.DoesNotContain("Writing zeros", text);
            Assert.DoesNotContain("SetFileValidData", text);
        }

        [Fact]
        public void Quiet_PreallocOnly_SvdPath_PrintsNothingAboutAllocation()
        {
            string dest = Path.Combine(_testDir, "q1.bin");
            string text = RunCaptured(new CopyOptions
            {
                Dest = dest, PreallocOnly = true, Size = 1024 * 1024, Quiet = true, Verbose = true
            }, out int exit);

            Assert.Equal(0, exit);
            AssertNoPreallocOutput(text);
        }

        [Fact]
        public void Quiet_PreallocOnly_ZeroFill_PrintsNothingAboutAllocation()
        {
            string dest = Path.Combine(_testDir, "q2.bin");
            string text = RunCaptured(new CopyOptions
            {
                Dest = dest, PreallocOnly = true, Size = 1024 * 1024, ZeroFill = true, Quiet = true, Verbose = true
            }, out int exit);

            Assert.Equal(0, exit);
            AssertNoPreallocOutput(text);
        }

        [Fact]
        public void Quiet_Copy_ZeroFill_PrintsNothingAboutAllocation()
        {
            string src = CreateSource("src.bin", 1024 * 1024);
            string dest = Path.Combine(_testDir, "q3.bin");
            var o = CopyOpts(src, dest);
            o.ZeroFill = true;
            o.Quiet = true;
            o.Verbose = true;

            string text = RunCaptured(o, out int exit);

            Assert.Equal(0, exit);
            AssertNoPreallocOutput(text);
        }

        [Fact]
        public void NotQuiet_PreallocOnly_ZeroFill_PrintsWritingZeros()
        {
            string dest = Path.Combine(_testDir, "q4.bin");
            string text = RunCaptured(new CopyOptions
            {
                Dest = dest, PreallocOnly = true, Size = 1024 * 1024, ZeroFill = true, Quiet = false
            }, out int exit);

            Assert.Equal(0, exit);
            Assert.Contains("Writing zeros", text);
        }

        // ---- 6-8: exe level ----

        private static (int ExitCode, string Output) RunExe(string arguments)
        {
            string exe = typeof(FileCopyOrchestrator).Assembly.Location;
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (var p = new Process { StartInfo = psi })
            {
                var sb = new System.Text.StringBuilder();
                var sync = new object();
                p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sync) sb.AppendLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sync) sb.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                bool exited = p.WaitForExit(30000);
                if (!exited)
                {
                    try { p.Kill(); } catch { }
                }
                Assert.True(exited, "Process did not exit within 30 s");
                p.WaitForExit();
                lock (sync) return (p.ExitCode, sb.ToString());
            }
        }

        private static string Quote(string s)
        {
            return "\"" + s + "\"";
        }

        [Fact]
        public void Exe_QuietWithoutSourceAndDest_ReturnsThreeWithEmptyOutput()
        {
            var r = RunExe("--quiet");

            Assert.Equal(3, r.ExitCode);
            Assert.True(string.IsNullOrWhiteSpace(r.Output), "Output was: " + r.Output);
        }

        [Fact]
        public void Exe_WithoutQuietAndWithoutSourceAndDest_ReturnsThreeWithMessage()
        {
            var r = RunExe("");

            Assert.Equal(3, r.ExitCode);
            Assert.Contains("--source and --dest are required", r.Output);
        }

        [Fact]
        public void Exe_PreallocOnlyQuietWithoutDest_ReturnsThreeWithEmptyOutput()
        {
            var r = RunExe("--prealloc-only --quiet --size 1024");

            Assert.Equal(3, r.ExitCode);
            Assert.True(string.IsNullOrWhiteSpace(r.Output), "Output was: " + r.Output);
        }

        [Fact]
        public void Exe_ZeroFillWithRequireSvd_ReturnsThree()
        {
            string src = CreateSource("src.bin", 4096);
            string dest = Path.Combine(_testDir, "dst.bin");

            var r = RunExe("--zero-fill --require-svd --source " + Quote(src) + " --dest " + Quote(dest));

            Assert.Equal(3, r.ExitCode);
            // An unregistered option would also give 3 (parse error); the
            // message proves the conflict check fired.
            Assert.Contains("--zero-fill and --require-svd are mutually exclusive", r.Output);
            Assert.False(File.Exists(dest));
        }

        [Fact]
        public void Exe_Help_MentionsZeroFill()
        {
            var r = RunExe("--help");

            Assert.Equal(0, r.ExitCode);
            Assert.Contains("--zero-fill", r.Output);
        }
    }
}
