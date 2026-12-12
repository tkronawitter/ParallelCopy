using System;
using System.Diagnostics;
using System.Threading;

namespace ParallelCopy.Core
{
    internal class ProgressSnapshot
    {
        public long TotalBytes { get; }
        public long[] PerChunkBytes { get; }
        public double ElapsedSeconds { get; }
        public double MBps { get; }
        public double PercentComplete { get; }
        public long FileSize { get; }
        public TimeSpan? ETA { get; }

        public ProgressSnapshot(long totalBytes, long[] perChunkBytes, double elapsedSeconds, long fileSize)
        {
            TotalBytes = totalBytes;
            PerChunkBytes = perChunkBytes;
            ElapsedSeconds = elapsedSeconds;
            FileSize = fileSize;
            MBps = elapsedSeconds > 0 ? totalBytes / elapsedSeconds / 1048576.0 : 0;
            PercentComplete = fileSize > 0 ? totalBytes * 100.0 / fileSize : 0;

            if (MBps > 0 && totalBytes < fileSize)
            {
                double remainingMB = (fileSize - totalBytes) / 1048576.0;
                ETA = TimeSpan.FromSeconds(remainingMB / MBps);
            }
        }
    }

    internal class ProgressTracker
    {
        private readonly long[] _perChunkBytes;
        private readonly long _fileSize;
        private long _totalBytes;
        private readonly Stopwatch _stopwatch;

        public ProgressTracker(int chunkCount, long fileSize)
        {
            _perChunkBytes = new long[chunkCount];
            _fileSize = fileSize;
            _stopwatch = Stopwatch.StartNew();
        }

        public void ReportBytes(int chunkIndex, long bytes)
        {
            Interlocked.Add(ref _perChunkBytes[chunkIndex], bytes);
            Interlocked.Add(ref _totalBytes, bytes);
        }

        public void ResetChunk(int chunkIndex)
        {
            long previous = Interlocked.Exchange(ref _perChunkBytes[chunkIndex], 0);
            Interlocked.Add(ref _totalBytes, -previous);
        }

        public ProgressSnapshot GetSnapshot()
        {
            long total = Interlocked.Read(ref _totalBytes);
            var perChunk = new long[_perChunkBytes.Length];
            for (int i = 0; i < _perChunkBytes.Length; i++)
                perChunk[i] = Interlocked.Read(ref _perChunkBytes[i]);

            return new ProgressSnapshot(total, perChunk, _stopwatch.Elapsed.TotalSeconds, _fileSize);
        }

        public void Stop() => _stopwatch.Stop();
    }
}
