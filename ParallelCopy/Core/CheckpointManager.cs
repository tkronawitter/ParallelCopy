using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace ParallelCopy.Core
{
    internal class CheckpointData
    {
        public long FileSize { get; set; }
        public int ChunkCount { get; set; }
        public List<CompletedChunkEntry> CompletedChunks { get; set; } = new List<CompletedChunkEntry>();
    }

    internal class CompletedChunkEntry
    {
        public int Index { get; set; }
    }

    internal class CheckpointManager
    {
        private readonly string _checkpointPath;
        private readonly string _tempPath;
        private readonly Logger _logger;
        private readonly bool _verbose;
        private readonly object _saveLock = new object();

        public CheckpointManager(string destPath, Logger logger, bool verbose = false)
        {
            _checkpointPath = destPath + ".parallelcopy.checkpoint";
            _tempPath = _checkpointPath + ".tmp";
            _logger = logger;
            _verbose = verbose;
        }

        public void Save(long fileSize, int chunkCount, IEnumerable<int> completedChunkIndices)
        {
            lock (_saveLock)
            {
                var data = new CheckpointData
                {
                    FileSize = fileSize,
                    ChunkCount = chunkCount,
                    CompletedChunks = completedChunkIndices.Select(i => new CompletedChunkEntry { Index = i }).ToList()
                };

                string json = JsonConvert.SerializeObject(data, Formatting.Indented);

                // Atomic write: write to temp, then rename
                File.WriteAllText(_tempPath, json);
                if (File.Exists(_checkpointPath))
                    File.Delete(_checkpointPath);
                File.Move(_tempPath, _checkpointPath);

                _logger?.Log("Checkpoint saved: " + data.CompletedChunks.Count + "/" + chunkCount + " chunks complete.");
            }
        }

        public HashSet<int> Load(long expectedFileSize, int expectedChunkCount)
        {
            if (!File.Exists(_checkpointPath))
                return new HashSet<int>();

            try
            {
                string json = File.ReadAllText(_checkpointPath);
                var data = JsonConvert.DeserializeObject<CheckpointData>(json);

                if (data == null)
                {
                    _logger?.Log("Checkpoint file is empty, starting fresh.");
                    return new HashSet<int>();
                }

                if (data.FileSize != expectedFileSize || data.ChunkCount != expectedChunkCount)
                {
                    _logger?.Log("Checkpoint mismatch (size=" + data.FileSize + " vs " + expectedFileSize +
                                 ", chunks=" + data.ChunkCount + " vs " + expectedChunkCount + "). Starting fresh.");
                    if (_verbose)
                        Console.WriteLine("WARNING: Checkpoint mismatch (size=" + data.FileSize + " vs " + expectedFileSize +
                                          ", chunks=" + data.ChunkCount + " vs " + expectedChunkCount + "), starting fresh.");
                    else
                        Console.WriteLine("WARNING: Checkpoint mismatch, starting fresh.");
                    return new HashSet<int>();
                }

                var completed = new HashSet<int>(data.CompletedChunks.Select(c => c.Index));
                _logger?.Log("Checkpoint loaded: " + completed.Count + "/" + expectedChunkCount + " chunks already complete.");
                Console.WriteLine("Resuming: " + completed.Count + "/" + expectedChunkCount + " chunks already complete.");
                return completed;
            }
            catch (Exception ex)
            {
                _logger?.LogError("Corrupt checkpoint: " + ex.Message + ". Starting fresh.");
                Console.WriteLine("WARNING: Corrupt checkpoint file, starting fresh.");
                return new HashSet<int>();
            }
        }

        public void Delete()
        {
            try { File.Delete(_checkpointPath); } catch { }
            try { File.Delete(_tempPath); } catch { }
        }
    }
}
