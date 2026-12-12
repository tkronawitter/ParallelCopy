using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

        private CheckpointBinding Binding(long size = 1000000, int chunks = 8, string destFileId = "64:00000001:0000000000000001")
        {
            return new CheckpointBinding(@"C:\src\a.bin", size, 1234567890L, _destPath, destFileId, 42L, chunks, 4096);
        }

        [Fact]
        public void SaveLoad_RoundTrip()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Binding(), () => new[] { 0, 2, 5 });

            var loaded = mgr.Load(Binding());
            Assert.Equal(CheckpointLoadStatus.Ok, loaded.Status);
            Assert.Equal(3, loaded.Completed.Count);
            Assert.Contains(0, loaded.Completed);
            Assert.Contains(2, loaded.Completed);
            Assert.Contains(5, loaded.Completed);
        }

        [Fact]
        public void Load_NoCheckpoint_ReturnsMissing()
        {
            var mgr = new CheckpointManager(_destPath, null);
            var loaded = mgr.Load(Binding());
            Assert.Equal(CheckpointLoadStatus.Missing, loaded.Status);
            Assert.Empty(loaded.Completed);
        }

        [Fact]
        public void Load_SizeMismatch_ReturnsMismatch()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Binding(size: 1000000), () => new[] { 0, 1 });

            var loaded = mgr.Load(Binding(size: 2000000));
            Assert.Equal(CheckpointLoadStatus.Mismatch, loaded.Status);
            Assert.Contains("SourceLength", loaded.Detail);
        }

        [Fact]
        public void Load_ChunkCountMismatch_ReturnsMismatch()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Binding(chunks: 8), () => new[] { 0, 1 });

            var loaded = mgr.Load(Binding(chunks: 4));
            Assert.Equal(CheckpointLoadStatus.Mismatch, loaded.Status);
            Assert.Contains("ChunkCount", loaded.Detail);
        }

        [Fact]
        public void Load_CorruptJson_ReturnsCorrupt()
        {
            var mgr = new CheckpointManager(_destPath, null);
            File.WriteAllText(_destPath + ".parallelcopy.checkpoint", "not valid json {{{{");

            var loaded = mgr.Load(Binding());
            Assert.Equal(CheckpointLoadStatus.Corrupt, loaded.Status);
            Assert.Empty(loaded.Completed);
        }

        [Fact]
        public void Delete_RemovesCheckpointFiles()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Binding(), () => new[] { 0 });

            string checkpointPath = _destPath + ".parallelcopy.checkpoint";
            Assert.True(File.Exists(checkpointPath));

            Assert.True(mgr.Delete());
            Assert.False(File.Exists(checkpointPath));
        }

        [Fact]
        public void Save_AtomicWrite_NoPartialCheckpoint()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Binding(), () => Enumerable.Range(0, 5));
            mgr.Save(Binding(), () => Enumerable.Range(0, 6)); // second save goes through File.Replace

            Assert.False(File.Exists(_destPath + ".parallelcopy.checkpoint.tmp"));
            Assert.Equal(6, mgr.Load(Binding()).Completed.Count);
        }

        // ---- extended coverage ----

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CreateSymbolicLink(string lpSymlinkFileName, string lpTargetFileName, int dwFlags);

        private string CheckpointFile => _destPath + ".parallelcopy.checkpoint";

        private CheckpointBinding Full(string src = @"C:\src\a.bin", long len = 1000000, long lw = 1234567890L,
                                       string dest = null, string id = "ID-A", long created = 42L,
                                       int chunks = 8, int align = 4096)
        {
            return new CheckpointBinding(src, len, lw, dest ?? _destPath, id, created, chunks, align);
        }

        [Theory]
        [InlineData("SourcePath")]
        [InlineData("SourceLength")]
        [InlineData("SourceLastWriteUtc")]
        [InlineData("DestPath")]
        [InlineData("ChunkCount")]
        [InlineData("Alignment")]
        [InlineData("DestFileId")]
        public void Load_EachBindingFieldMismatch_ReturnsMismatchNamingField(string field)
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(), () => new[] { 0, 1 });

            CheckpointBinding changed;
            switch (field)
            {
                case "SourcePath": changed = Full(src: @"C:\src\other.bin"); break;
                case "SourceLength": changed = Full(len: 999); break;
                case "SourceLastWriteUtc": changed = Full(lw: 1L); break;
                case "DestPath": changed = Full(dest: _destPath + ".other"); break;
                case "ChunkCount": changed = Full(chunks: 4); break;
                case "Alignment": changed = Full(align: 512); break;
                default: changed = Full(id: "ID-B"); break;
            }

            var loaded = mgr.Load(changed);
            Assert.Equal(CheckpointLoadStatus.Mismatch, loaded.Status);
            Assert.Contains(field, loaded.Detail);
        }

        [Fact]
        public void Load_PathsCompareCaseInsensitive()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(), () => new[] { 0 });

            var loaded = mgr.Load(Full(src: @"c:\SRC\A.BIN", dest: _destPath.ToUpperInvariant()));
            Assert.Equal(CheckpointLoadStatus.Ok, loaded.Status);
        }

        [Fact]
        public void Load_NoFileId_CreationTimeDiffers_Mismatch()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(id: null, created: 42L), () => new[] { 0 });

            var loaded = mgr.Load(Full(id: null, created: 99L));
            Assert.Equal(CheckpointLoadStatus.Mismatch, loaded.Status);
            Assert.Contains("DestCreationTime", loaded.Detail);
        }

        [Fact]
        public void Load_NoFileId_CreationTimeEqual_Ok()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(id: null, created: 42L), () => new[] { 0 });

            var loaded = mgr.Load(Full(id: null, created: 42L));
            Assert.Equal(CheckpointLoadStatus.Ok, loaded.Status);
        }

        [Fact]
        public void Load_FileIdOnOneSideOnly_CreationTimeDiffers_Mismatch()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(id: "ID-A", created: 42L), () => new[] { 0 });

            var loaded = mgr.Load(Full(id: null, created: 99L));
            Assert.Equal(CheckpointLoadStatus.Mismatch, loaded.Status);
            Assert.Contains("DestCreationTime", loaded.Detail);
        }

        [Fact]
        public void Load_BothFileIdsEqual_CreationTimeDiffers_FileIdDecides()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(id: "ID-A", created: 42L), () => new[] { 0 });

            var loaded = mgr.Load(Full(id: "ID-A", created: 99L));
            Assert.Equal(CheckpointLoadStatus.Ok, loaded.Status);
        }

        [Fact]
        public void Load_NoSchemaVersion_ReturnsOldSchema()
        {
            File.WriteAllText(CheckpointFile, "{\"FileSize\":1000,\"ChunkCount\":4,\"CompletedChunks\":[{\"Index\":0}]}");
            var loaded = new CheckpointManager(_destPath, null).Load(Full());
            Assert.Equal(CheckpointLoadStatus.OldSchema, loaded.Status);
        }

        [Fact]
        public void Load_NewerSchema_ReturnsOldSchema()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(), () => new[] { 0 });
            string json = File.ReadAllText(CheckpointFile);
            Assert.Contains("\"SchemaVersion\": 2", json);
            File.WriteAllText(CheckpointFile, json.Replace("\"SchemaVersion\": 2", "\"SchemaVersion\": 3"));

            Assert.Equal(CheckpointLoadStatus.OldSchema, mgr.Load(Full()).Status);
        }

        [Theory]
        [InlineData(8)]   // equal to ChunkCount
        [InlineData(-1)]  // negative
        public void Load_ChunkIndexOutOfRange_ReturnsCorrupt(int badIndex)
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(chunks: 8), () => new[] { 0, badIndex });

            var loaded = mgr.Load(Full(chunks: 8));
            Assert.Equal(CheckpointLoadStatus.Corrupt, loaded.Status);
            Assert.False(string.IsNullOrEmpty(loaded.Detail));
        }

        [Fact]
        public void Load_DuplicateChunkIndex_ReturnsCorrupt()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(), () => new[] { 1, 1 });

            var loaded = mgr.Load(Full());
            Assert.Equal(CheckpointLoadStatus.Corrupt, loaded.Status);
            Assert.False(string.IsNullOrEmpty(loaded.Detail));
        }

        [Fact]
        public void Load_JsonNullLiteral_ReturnsCorrupt()
        {
            File.WriteAllText(CheckpointFile, "null");
            var loaded = new CheckpointManager(_destPath, null).Load(Full());
            Assert.Equal(CheckpointLoadStatus.Corrupt, loaded.Status);
            Assert.False(string.IsNullOrEmpty(loaded.Detail));
        }

        [Fact]
        public void ReparsePoint_LoadSaveDelete()
        {
            string target = Path.Combine(_testDir, "target.txt");
            File.WriteAllText(target, "ORIGINAL");

            bool created;
            try { created = CreateSymbolicLink(CheckpointFile, target, 0x2); }
            catch (Exception) { created = false; }
            if (!created)
                return; // no privilege / developer mode: cannot create a symlink here

            var mgr = new CheckpointManager(_destPath, null);

            Assert.Equal(CheckpointLoadStatus.ReparsePoint, mgr.Load(Full()).Status);
            Assert.Throws<IOException>(() => mgr.Save(Full(), () => new[] { 0 }));
            Assert.Equal("ORIGINAL", File.ReadAllText(target));

            Assert.True(mgr.Delete());
            Assert.False(File.Exists(CheckpointFile));
            Assert.True(File.Exists(target));
            Assert.Equal("ORIGINAL", File.ReadAllText(target));
        }

        [Fact]
        public void Delete_ReturnsFalseWhileHeldOpen_TrueAfterRelease()
        {
            var mgr = new CheckpointManager(_destPath, null);
            mgr.Save(Full(), () => new[] { 0 });

            using (var held = new FileStream(CheckpointFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(mgr.Delete());
                Assert.True(File.Exists(CheckpointFile));
            }

            Assert.True(mgr.Delete());
            Assert.False(File.Exists(CheckpointFile));
        }

        [Fact]
        public void Save_NewestSetWins_AndDelegateInvokedOncePerSave()
        {
            var mgr = new CheckpointManager(_destPath, null);
            int calls = 0;

            mgr.Save(Full(), () => { calls++; return new[] { 0 }; });
            Assert.Equal(1, calls);
            Assert.Single(mgr.Load(Full()).Completed);

            mgr.Save(Full(), () => { calls++; return new[] { 0, 1, 2 }; });
            Assert.Equal(2, calls);
            Assert.Equal(3, mgr.Load(Full()).Completed.Count);
        }
    }
    [Collection("Console")]
    public class CheckpointManagerConsoleTests : IDisposable
    {
        private readonly string _testDir;
        private readonly string _destPath;

        public CheckpointManagerConsoleTests()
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
        public void SaveAndLoad_WriteNoConsoleOutput()
        {
            var binding = new CheckpointBinding(@"C:\src\a.bin", 1000000, 1L, _destPath, "ID", 42L, 8, 4096);
            var mgr = new CheckpointManager(_destPath, null);
            var original = Console.Out;
            var capture = new StringWriter();
            try
            {
                Console.SetOut(capture);
                mgr.Save(binding, () => new[] { 0, 1 });
                mgr.Load(binding);
                File.WriteAllText(_destPath + ".parallelcopy.checkpoint", "not json {{{");
                Assert.Equal(CheckpointLoadStatus.Corrupt, mgr.Load(binding).Status);
            }
            finally
            {
                Console.SetOut(original);
            }

            Assert.DoesNotContain("checkpoint", capture.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
