using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    /// <summary>
    /// Runs the built exe as a child process and checks the process exit code.
    /// </summary>
    public class CliExitCodeTests : IDisposable
    {
        private readonly string _testDir;

        public CliExitCodeTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_Cli_" + Guid.NewGuid().ToString("N").Substring(0, 8));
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

        private static string Quote(string s)
        {
            return "\"" + s + "\"";
        }

        private static (int ExitCode, string Output) Run(string arguments)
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
                p.WaitForExit(); // flush async output
                lock (sync) return (p.ExitCode, sb.ToString());
            }
        }

        private string CreateSmallFile(string name, int size = 4096)
        {
            string path = Path.Combine(_testDir, name);
            var data = new byte[size];
            new Random(7).NextBytes(data);
            File.WriteAllBytes(path, data);
            return path;
        }

        [Fact]
        public void UnknownOption_ReturnsThree()
        {
            var r = Run("--bogus");
            Assert.Equal(3, r.ExitCode);
        }

        [Fact]
        public void InvalidThreadsValue_ReturnsThree()
        {
            var r = Run("--source X --dest Y --threads abc");
            Assert.Equal(3, r.ExitCode);
        }

        [Fact]
        public void Help_ReturnsZeroAndMentionsSource()
        {
            var r = Run("--help");
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("--source", r.Output);
        }

        [Fact]
        public void Version_ReturnsZeroAndStartsWithName()
        {
            var r = Run("--version");
            Assert.Equal(0, r.ExitCode);
            Assert.StartsWith("ParallelCopy v", r.Output);
        }

        [Fact]
        public void NoArguments_ReturnsThree()
        {
            var r = Run("");
            Assert.Equal(3, r.ExitCode);
        }

        [Fact]
        public void UnopenableLogPath_ReturnsThreeAndDoesNotCreateDest()
        {
            string src = CreateSmallFile("src.bin");
            string dst = Path.Combine(_testDir, "dst.bin");
            string log = Path.Combine(_testDir, "no", "such", "dir", "x.log");

            var r = Run("--source " + Quote(src) + " --dest " + Quote(dst) + " --log " + Quote(log) + " --quiet");

            Assert.Equal(3, r.ExitCode);
            Assert.False(File.Exists(dst));
        }

        [Fact]
        public void IllegalCharInSourcePath_ReturnsThree()
        {
            string src = _testDir + @"\a<b.bin";
            string dst = Path.Combine(_testDir, "dst.bin");

            var r = Run("--source " + Quote(src) + " --dest " + Quote(dst) + " --quiet");

            Assert.Equal(3, r.ExitCode);
            Assert.False(File.Exists(dst));
        }

        [Fact]
        public void UnreadableSource_ReturnsThree()
        {
            string src = CreateSmallFile("locked.bin");
            string dst = Path.Combine(_testDir, "dst.bin");
            var sid = WindowsIdentity.GetCurrent().User;
            var rule = new FileSystemAccessRule(sid, FileSystemRights.ReadData, AccessControlType.Deny);

            try
            {
                try
                {
                    var acl = File.GetAccessControl(src);
                    acl.AddAccessRule(rule);
                    File.SetAccessControl(src, acl);
                }
                catch (Exception ex)
                {
                    throw new Xunit.Sdk.XunitException("Could not set deny-read ACL on test file: " + ex);
                }

                var r = Run("--source " + Quote(src) + " --dest " + Quote(dst) + " --quiet");

                Assert.Equal(3, r.ExitCode);
            }
            finally
            {
                try
                {
                    var acl = File.GetAccessControl(src);
                    acl.RemoveAccessRule(rule);
                    File.SetAccessControl(src, acl);
                }
                catch { }
            }
        }

        [Fact]
        public void HappyPath_CopiesFileAndReturnsZero()
        {
            string src = CreateSmallFile("src.bin", 64 * 1024);
            string dst = Path.Combine(_testDir, "dst.bin");

            var r = Run("--source " + Quote(src) + " --dest " + Quote(dst) + " --threads 2 --buffer-mb 1 --quiet");

            Assert.Equal(0, r.ExitCode);
            Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));
        }
    }
}
