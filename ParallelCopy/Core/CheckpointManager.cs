using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace ParallelCopy.Core
{
    /// <summary>
    /// What a checkpoint is valid for. A checkpoint is only used by --resume,
    /// and only when every field matches the current run: the same source file
    /// (path, length, last write time), the same destination (path, file ID),
    /// and the same chunk plan.
    /// </summary>
    internal sealed class CheckpointBinding
    {
        public string SourcePath { get; }
        public long SourceLength { get; }
        public long SourceLastWriteUtcTicks { get; }
        public string DestPath { get; }

        /// <summary>Persistent file ID of the destination; null if the file system reports none.</summary>
        public string DestFileId { get; }

        public long DestCreationUtcTicks { get; }
        public int ChunkCount { get; }
        public int Alignment { get; }

        public CheckpointBinding(string sourcePath, long sourceLength, long sourceLastWriteUtcTicks,
                                 string destPath, string destFileId, long destCreationUtcTicks,
                                 int chunkCount, int alignment)
        {
            SourcePath = sourcePath;
            SourceLength = sourceLength;
            SourceLastWriteUtcTicks = sourceLastWriteUtcTicks;
            DestPath = destPath;
            DestFileId = destFileId;
            DestCreationUtcTicks = destCreationUtcTicks;
            ChunkCount = chunkCount;
            Alignment = alignment;
        }
    }

    internal class CheckpointData
    {
        public int SchemaVersion { get; set; }
        public string SourcePath { get; set; }
        public long SourceLength { get; set; }
        public long SourceLastWriteUtcTicks { get; set; }
        public string DestPath { get; set; }
        public string DestFileId { get; set; }
        public long DestCreationUtcTicks { get; set; }
        public int ChunkCount { get; set; }
        public int Alignment { get; set; }
        public List<CompletedChunkEntry> CompletedChunks { get; set; } = new List<CompletedChunkEntry>();
    }

    internal class CompletedChunkEntry
    {
        public int Index { get; set; }
    }

    internal enum CheckpointLoadStatus
    {
        Ok,
        Missing,
        Corrupt,
        OldSchema,
        Mismatch,
        ReparsePoint
    }

    internal sealed class CheckpointLoadResult
    {
        public CheckpointLoadStatus Status { get; }

        /// <summary>For Mismatch: the field that differs, with both values. For Corrupt: the reason.</summary>
        public string Detail { get; }

        public HashSet<int> Completed { get; }

        public CheckpointLoadResult(CheckpointLoadStatus status, string detail = null, HashSet<int> completed = null)
        {
            Status = status;
            Detail = detail;
            Completed = completed ?? new HashSet<int>();
        }
    }

    /// <summary>
    /// Reads and writes <c>&lt;dest&gt;.parallelcopy.checkpoint</c>. Writes no
    /// console output: the orchestrator decides what the user sees (and honours
    /// --quiet); this class only logs.
    /// </summary>
    internal class CheckpointManager
    {
        public const int CurrentSchemaVersion = 2;

        private readonly string _checkpointPath;
        private readonly string _tempPath;
        private readonly Logger _logger;
        private readonly object _saveLock = new object();

        public CheckpointManager(string destPath, Logger logger)
        {
            _checkpointPath = destPath + ".parallelcopy.checkpoint";
            _tempPath = _checkpointPath + ".tmp";
            _logger = logger;
        }

        public string CheckpointPath => _checkpointPath;

        public bool Exists => File.Exists(_checkpointPath);

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Writes the checkpoint atomically: temp file, then File.Replace (or a
        /// move when there is nothing to replace). <paramref name="getCompleted"/>
        /// is read inside the lock, so a later save can never be overwritten by an
        /// earlier, smaller set.
        /// </summary>
        /// <exception cref="IOException">
        /// The checkpoint or its temp file is a reparse point (link or junction):
        /// the tool refuses to write through it. Other I/O errors propagate too;
        /// the caller stops checkpointing and keeps copying.
        /// </exception>
        public void Save(CheckpointBinding binding, Func<IEnumerable<int>> getCompleted)
        {
            lock (_saveLock)
            {
                if (IsReparsePoint(_checkpointPath) || IsReparsePoint(_tempPath))
                    throw new IOException("Checkpoint path is a reparse point (link or junction); not writing through it: " + _checkpointPath);

                var data = new CheckpointData
                {
                    SchemaVersion = CurrentSchemaVersion,
                    SourcePath = binding.SourcePath,
                    SourceLength = binding.SourceLength,
                    SourceLastWriteUtcTicks = binding.SourceLastWriteUtcTicks,
                    DestPath = binding.DestPath,
                    DestFileId = binding.DestFileId,
                    DestCreationUtcTicks = binding.DestCreationUtcTicks,
                    ChunkCount = binding.ChunkCount,
                    Alignment = binding.Alignment,
                    CompletedChunks = getCompleted().OrderBy(i => i).Select(i => new CompletedChunkEntry { Index = i }).ToList()
                };

                string json = JsonConvert.SerializeObject(data, Formatting.Indented);
                File.WriteAllText(_tempPath, json);

                if (File.Exists(_checkpointPath))
                {
                    try
                    {
                        // Atomic on NTFS; the target is never missing.
                        File.Replace(_tempPath, _checkpointPath, null);
                    }
                    catch (Exception ex) when (ex is IOException || ex is PlatformNotSupportedException || ex is UnauthorizedAccessException)
                    {
                        // Some SMB servers do not support ReplaceFile. Fall back to
                        // delete + move: a crash in between leaves only the .tmp,
                        // which Load treats as "no checkpoint" (--resume: exit 9).
                        _logger?.Log("File.Replace failed for checkpoint (" + ex.Message + "), using delete + move.");
                        File.Delete(_checkpointPath);
                        File.Move(_tempPath, _checkpointPath);
                    }
                }
                else
                {
                    File.Move(_tempPath, _checkpointPath);
                }

                _logger?.Log("Checkpoint saved: " + data.CompletedChunks.Count + "/" + binding.ChunkCount + " chunks complete.");
            }
        }

        public CheckpointLoadResult Load(CheckpointBinding expected)
        {
            if (IsReparsePoint(_checkpointPath))
            {
                _logger?.LogError("Checkpoint is a reparse point (link or junction), not read: " + _checkpointPath);
                return new CheckpointLoadResult(CheckpointLoadStatus.ReparsePoint, _checkpointPath);
            }

            if (!File.Exists(_checkpointPath))
                return new CheckpointLoadResult(CheckpointLoadStatus.Missing);

            CheckpointData data;
            try
            {
                data = JsonConvert.DeserializeObject<CheckpointData>(File.ReadAllText(_checkpointPath));
            }
            catch (Exception ex)
            {
                _logger?.LogError("Corrupt checkpoint: " + ex.Message);
                return new CheckpointLoadResult(CheckpointLoadStatus.Corrupt, ex.Message);
            }

            if (data == null)
                return new CheckpointLoadResult(CheckpointLoadStatus.Corrupt, "empty file");

            if (data.SchemaVersion != CurrentSchemaVersion)
                return new CheckpointLoadResult(CheckpointLoadStatus.OldSchema,
                    "schema " + data.SchemaVersion + ", expected " + CurrentSchemaVersion);

            string mismatch =
                Differs("SourcePath", data.SourcePath, expected.SourcePath) ??
                Differs("SourceLength", data.SourceLength, expected.SourceLength) ??
                Differs("SourceLastWriteUtc", data.SourceLastWriteUtcTicks, expected.SourceLastWriteUtcTicks) ??
                Differs("DestPath", data.DestPath, expected.DestPath) ??
                Differs("ChunkCount", data.ChunkCount, expected.ChunkCount) ??
                Differs("Alignment", data.Alignment, expected.Alignment);

            // The file ID decides when both runs have one: it catches a delete and
            // recreate even when NTFS tunneling keeps the creation time. Without
            // an ID on both sides, the creation time decides. A recreated
            // destination must never be resumed into exit 0; on some non-Windows
            // SMB servers that can be a false alarm, which costs a restart with
            // --force, never data.
            if (data.DestFileId != null && expected.DestFileId != null)
            {
                mismatch = mismatch ?? Differs("DestFileId", data.DestFileId, expected.DestFileId);
            }
            else if (mismatch == null && data.DestCreationUtcTicks != expected.DestCreationUtcTicks)
            {
                mismatch = Differs("DestCreationTime", data.DestCreationUtcTicks, expected.DestCreationUtcTicks) +
                           "; no file ID was available to decide, so the creation time did. On some non-Windows SMB" +
                           " servers this can be a false alarm. There is no override: if you are sure the destination" +
                           " is unchanged, restart with --force";
            }

            if (mismatch != null)
            {
                _logger?.Log("Checkpoint mismatch: " + mismatch);
                return new CheckpointLoadResult(CheckpointLoadStatus.Mismatch, mismatch);
            }

            var completed = new HashSet<int>();
            foreach (var entry in data.CompletedChunks ?? new List<CompletedChunkEntry>())
            {
                if (entry == null || entry.Index < 0 || entry.Index >= expected.ChunkCount)
                    return new CheckpointLoadResult(CheckpointLoadStatus.Corrupt,
                        "chunk index " + (entry?.Index.ToString() ?? "null") + " outside 0.." + (expected.ChunkCount - 1));
                if (!completed.Add(entry.Index))
                    return new CheckpointLoadResult(CheckpointLoadStatus.Corrupt, "duplicate chunk index " + entry.Index);
            }

            _logger?.Log("Checkpoint loaded: " + completed.Count + "/" + expected.ChunkCount + " chunks already complete.");
            return new CheckpointLoadResult(CheckpointLoadStatus.Ok, null, completed);
        }

        private static string Differs(string field, string stored, string current)
        {
            return string.Equals(stored, current, StringComparison.OrdinalIgnoreCase)
                ? null
                : field + " (checkpoint: " + (stored ?? "none") + ", now: " + (current ?? "none") + ")";
        }

        private static string Differs(string field, long stored, long current)
        {
            return stored == current ? null : field + " (checkpoint: " + stored + ", now: " + current + ")";
        }

        /// <summary>
        /// Deletes the checkpoint and its temp file. A link is deleted, never its
        /// target. Returns false if the checkpoint is still there afterwards, so
        /// a caller about to re-allocate the destination can stop instead of
        /// leaving a checkpoint that would match the new file.
        /// </summary>
        public bool Delete()
        {
            try { File.Delete(_checkpointPath); } catch (Exception ex) { _logger?.LogError("Could not delete checkpoint: " + ex.Message); }
            try { File.Delete(_tempPath); } catch { }
            return !File.Exists(_checkpointPath);
        }
    }
}
