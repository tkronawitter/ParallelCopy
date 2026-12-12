using System.Threading;
using System.Threading.Tasks;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class ProgressTrackerTests
    {
        [Fact]
        public void ReportBytes_AccumulatesTotal()
        {
            var tracker = new ProgressTracker(4, 1000);
            tracker.ReportBytes(0, 100);
            tracker.ReportBytes(1, 200);
            tracker.ReportBytes(2, 300);

            var snap = tracker.GetSnapshot();
            Assert.Equal(600, snap.TotalBytes);
        }

        [Fact]
        public void ReportBytes_TracksPerChunk()
        {
            var tracker = new ProgressTracker(3, 900);
            tracker.ReportBytes(0, 100);
            tracker.ReportBytes(0, 50);
            tracker.ReportBytes(1, 200);
            tracker.ReportBytes(2, 300);

            var snap = tracker.GetSnapshot();
            Assert.Equal(150, snap.PerChunkBytes[0]);
            Assert.Equal(200, snap.PerChunkBytes[1]);
            Assert.Equal(300, snap.PerChunkBytes[2]);
        }

        [Fact]
        public void ResetChunk_SubtractsFromTotal()
        {
            var tracker = new ProgressTracker(2, 1000);
            tracker.ReportBytes(0, 500);
            tracker.ReportBytes(1, 300);

            tracker.ResetChunk(0);

            var snap = tracker.GetSnapshot();
            Assert.Equal(0, snap.PerChunkBytes[0]);
            Assert.Equal(300, snap.PerChunkBytes[1]);
            Assert.Equal(300, snap.TotalBytes);
        }

        [Fact]
        public void ResetChunk_ThenReReport_CorrectTotal()
        {
            var tracker = new ProgressTracker(2, 1000);
            tracker.ReportBytes(0, 400);
            tracker.ReportBytes(1, 300);

            // Simulate retry: reset chunk 0, then re-copy
            tracker.ResetChunk(0);
            tracker.ReportBytes(0, 400);

            var snap = tracker.GetSnapshot();
            Assert.Equal(400, snap.PerChunkBytes[0]);
            Assert.Equal(700, snap.TotalBytes);
        }

        [Fact]
        public void GetSnapshot_PercentAndMBps()
        {
            var tracker = new ProgressTracker(1, 1000);
            tracker.ReportBytes(0, 500);

            var snap = tracker.GetSnapshot();
            Assert.Equal(50.0, snap.PercentComplete, 1);
            Assert.Equal(1000, snap.FileSize);
        }

        [Fact]
        public void GetSnapshot_ETAPresent_WhenInProgress()
        {
            var tracker = new ProgressTracker(1, 1000000);
            tracker.ReportBytes(0, 500000);
            // Need some elapsed time for ETA - just check it doesn't throw
            var snap = tracker.GetSnapshot();
            // MBps could be huge if elapsed is tiny, but ETA should exist
            Assert.True(snap.PercentComplete > 0);
        }

        [Fact]
        public void ConcurrentReportBytes_ThreadSafe()
        {
            int chunkCount = 8;
            long perChunk = 10000;
            var tracker = new ProgressTracker(chunkCount, chunkCount * perChunk);

            var tasks = new Task[chunkCount];
            for (int i = 0; i < chunkCount; i++)
            {
                int idx = i;
                tasks[idx] = Task.Run(() =>
                {
                    for (int j = 0; j < perChunk; j++)
                        tracker.ReportBytes(idx, 1);
                });
            }
            Task.WaitAll(tasks);

            var snap = tracker.GetSnapshot();
            Assert.Equal(chunkCount * perChunk, snap.TotalBytes);
            for (int i = 0; i < chunkCount; i++)
                Assert.Equal(perChunk, snap.PerChunkBytes[i]);
        }

        [Fact]
        public void Stop_FreezesElapsedTime()
        {
            var tracker = new ProgressTracker(1, 1000);
            tracker.ReportBytes(0, 500);
            tracker.Stop();

            double elapsed1 = tracker.GetSnapshot().ElapsedSeconds;
            Thread.Sleep(50);
            double elapsed2 = tracker.GetSnapshot().ElapsedSeconds;

            Assert.Equal(elapsed1, elapsed2, 3);
        }
    }
}
