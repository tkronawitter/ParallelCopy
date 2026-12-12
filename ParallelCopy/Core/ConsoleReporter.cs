using System;
using System.Threading;

namespace ParallelCopy.Core
{
    internal class ConsoleReporter : IDisposable
    {
        private readonly ProgressTracker _tracker;
        private readonly ChunkDefinition[] _chunks;
        private readonly Timer _timer;
        private readonly bool _verbose;
        private readonly bool _canSetCursor;
        private int _baseRow;
        private bool _initialized;
        private bool _disposed;

        public ConsoleReporter(ProgressTracker tracker, ChunkDefinition[] chunks, bool quiet, bool verbose)
        {
            _tracker = tracker;
            _chunks = chunks;
            _verbose = !quiet && verbose;
            _canSetCursor = _verbose && HasConsoleBuffer();

            if (_verbose)
            {
                if (!_canSetCursor)
                    Console.WriteLine("  (Console buffer not available, falling back to standard output)");
                _timer = new Timer(OnTick, null, 500, 500);
            }
        }

        private static bool HasConsoleBuffer()
        {
            try
            {
                _ = Console.CursorTop;
                return true;
            }
            catch { return false; }
        }

        private void OnTick(object state)
        {
            if (_disposed || !_verbose) return;

            try
            {
                var snap = _tracker.GetSnapshot();
                if (_canSetCursor)
                    RenderCursorProgress(snap);
                else
                    RenderFallbackProgress(snap);
            }
            catch
            {
                // Swallow console errors (redirected output, etc.)
            }
        }

        private void RenderCursorProgress(ProgressSnapshot snap)
        {
            if (!_initialized)
            {
                _baseRow = Console.CursorTop;
                // Reserve lines: one per chunk + one total line
                for (int i = 0; i < _chunks.Length + 1; i++)
                    Console.WriteLine();
                _initialized = true;
            }

            int row = _baseRow;

            // Per-chunk progress
            for (int i = 0; i < _chunks.Length; i++)
            {
                long chunkBytes = snap.PerChunkBytes[i];
                long chunkTotal = _chunks[i].Length;
                double chunkPct = chunkTotal > 0 ? chunkBytes * 100.0 / chunkTotal : 0;
                string bar = BuildBar(chunkPct, 20);

                Console.SetCursorPosition(0, row + i);
                Console.Write("  T" + i.ToString().PadLeft(2) + " " + bar + " " + chunkPct.ToString("F0").PadLeft(4) + "%  ");
            }

            // Total line
            Console.SetCursorPosition(0, row + _chunks.Length);
            string totalBar = BuildBar(snap.PercentComplete, 20);
            string eta = snap.ETA.HasValue
                ? " ETA " + snap.ETA.Value.ToString(@"hh\:mm\:ss")
                : "";
            Console.Write("  ALL " + totalBar + " " + snap.PercentComplete.ToString("F1").PadLeft(5) + "% "
                          + snap.MBps.ToString("F0").PadLeft(5) + " MB/s" + eta + "    ");
        }

        private void RenderFallbackProgress(ProgressSnapshot snap)
        {
            string totalBar = BuildBar(snap.PercentComplete, 20);
            string eta = snap.ETA.HasValue
                ? " ETA " + snap.ETA.Value.ToString(@"hh\:mm\:ss")
                : "";
            string line = "  " + totalBar + " " + snap.PercentComplete.ToString("F1").PadLeft(5) + "% "
                          + snap.MBps.ToString("F0").PadLeft(5) + " MB/s" + eta;
            Console.Write("\r" + line.PadRight(70));
        }

        private static string BuildBar(double pct, int width)
        {
            int filled = (int)(pct / 100.0 * width);
            if (filled > width) filled = width;
            if (filled < 0) filled = 0;
            return "[" + new string('#', filled) + new string('-', width - filled) + "]";
        }

        public void FinalRender()
        {
            if (!_verbose || _disposed) return;
            try
            {
                var snap = _tracker.GetSnapshot();
                if (_canSetCursor)
                {
                    RenderCursorProgress(snap);
                    Console.SetCursorPosition(0, _baseRow + _chunks.Length + 1);
                }
                else
                {
                    RenderFallbackProgress(snap);
                    Console.WriteLine();
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            _timer?.Dispose();
        }
    }
}
