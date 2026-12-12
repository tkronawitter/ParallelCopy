using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    /// <summary>
    /// --dest naming the source file under another name must be refused with
    /// exit 3 before anything is written: with --force, pre-allocation would
    /// otherwise truncate the source. Every test asserts the source is intact.
    /// </summary>
    public class SameFileTests : IDisposable
    {
        private readonly string _testDir;
        private readonly string _src;
        private readonly string _srcHash;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetShortPathName(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

        public SameFileTests()
        {
            _testDir = Path.Combine(@"C:\temp", "ParallelCopy_SameFile_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_testDir);
            _src = Path.Combine(_testDir, "longsourcefilename.bin");
            var data = new byte[256 * 1024];
            new Random(7).NextBytes(data);
            File.WriteAllBytes(_src, data);
            _srcHash = Hash(_src);
        }

        public void Dispose()
        {
            // Remove junctions first so a recursive delete cannot follow them.
            foreach (var d in Directory.GetDirectories(_testDir))
            {
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
                {
                    try { Directory.Delete(d); } catch { }
                }
            }
            try { Directory.Delete(_testDir, true); } catch { }
        }

        private static string Hash(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs));
        }

        private int Run(string dest, bool force = true, bool verifyOnly = false)
        {
            return FileCopyOrchestrator.Execute(new CopyOptions
            {
                Source = _src,
                Dest = dest,
                Threads = 1,
                BufferMb = 1,
                Force = force,
                VerifyOnly = verifyOnly,
                Quiet = true
            });
        }

        private void AssertSourceIntact()
        {
            Assert.True(File.Exists(_src));
            Assert.Equal(_srcHash, Hash(_src));
        }

        [Fact]
        public void DifferentCase_ReturnsThree()
        {
            Assert.Equal(3, Run(_src.ToUpperInvariant()));
            AssertSourceIntact();
        }

        [Fact]
        public void DotDotSegment_ReturnsThree()
        {
            Directory.CreateDirectory(Path.Combine(_testDir, "sub"));
            string alias = _testDir + @"\sub\..\" + Path.GetFileName(_src);
            Assert.Equal(3, Run(alias));
            AssertSourceIntact();
        }

        [Fact]
        public void HardLink_WithForce_ReturnsThree()
        {
            string link = Path.Combine(_testDir, "hardlink.bin");
            Assert.True(CreateHardLink(link, _src, IntPtr.Zero), "CreateHardLink failed: " + Marshal.GetLastWin32Error());

            Assert.Equal(3, Run(link));
            AssertSourceIntact();
        }

        [Fact]
        public void HardLink_VerifyOnly_ReturnsThree()
        {
            string link = Path.Combine(_testDir, "hardlink.bin");
            Assert.True(CreateHardLink(link, _src, IntPtr.Zero), "CreateHardLink failed: " + Marshal.GetLastWin32Error());

            Assert.Equal(3, Run(link, force: false, verifyOnly: true));
            AssertSourceIntact();
        }

        [Fact]
        public void Junction_WithForce_ReturnsThree()
        {
            string junction = Path.Combine(_testDir, "junction");
            var psi = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + junction + "\" \"" + _testDir + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                Assert.True(p.WaitForExit(10000), "mklink /J did not finish within 10 s");
                Assert.True(p.ExitCode == 0, "mklink /J failed: " + p.StandardError.ReadToEnd());
            }

            Assert.Equal(3, Run(Path.Combine(junction, Path.GetFileName(_src))));
            AssertSourceIntact();
        }

        [Fact]
        public void ShortName_WithForce_ReturnsThree()
        {
            var sb = new StringBuilder(1024);
            uint len = GetShortPathName(_src, sb, (uint)sb.Capacity);
            Assert.True(len > 0, "GetShortPathName failed: " + Marshal.GetLastWin32Error());
            string shortPath = sb.ToString();
            // 8.3 name generation can be disabled per volume; then there is no
            // alias to test. xunit 2.4 has no dynamic skip, so this passes
            // vacuously - the hard link and junction tests cover the identity
            // compare regardless.
            if (string.Equals(shortPath, _src, StringComparison.OrdinalIgnoreCase))
                return;

            Assert.Equal(3, Run(shortPath));
            AssertSourceIntact();
        }

        [Fact]
        public void LocalAdminShareUnc_WithForce_ReturnsThree()
        {
            // \\localhost\C$ needs an administrator and the Server service.
            // Not reachable -> nothing to test here (see ShortName test note).
            string root = Path.GetPathRoot(_src); // "C:\"
            string unc = @"\\localhost\" + root.Substring(0, 1) + "$" + _src.Substring(2);
            bool reachable;
            try { reachable = File.Exists(unc); } catch { reachable = false; }
            if (!reachable)
                return;

            Assert.Equal(3, Run(unc));
            AssertSourceIntact();
        }

        [Fact]
        public void DifferentExistingFile_WithForce_Copies()
        {
            // No false positive: a real, different destination is overwritten.
            string dst = Path.Combine(_testDir, "other.bin");
            File.WriteAllBytes(dst, new byte[] { 1, 2, 3 });

            Assert.Equal(0, Run(dst));
            Assert.Equal(_srcHash, Hash(dst));
            AssertSourceIntact();
        }

        [Fact]
        public void FileIdentity_SameFileTwoHandles_HasIdAndMatches()
        {
            var a = FileIdentity.FromPath(_src, out int errA);
            var b = FileIdentity.FromPath(_src.ToUpperInvariant(), out int errB);
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.True(a.HasFileId, "NTFS should report a file id: " + a);
            Assert.Equal(SameFileVerdict.Same, FileIdentity.Compare(a, b, out bool fallback));
            Assert.False(fallback);
        }

        [Fact]
        public void FileIdentity_MissingFile_ReturnsNullWithError()
        {
            var id = FileIdentity.FromPath(Path.Combine(_testDir, "missing.bin"), out int err);
            Assert.Null(id);
            Assert.Equal(2, err); // ERROR_FILE_NOT_FOUND
        }
    }
}
