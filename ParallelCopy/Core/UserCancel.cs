using System;
using System.Threading;

namespace ParallelCopy.Core
{
    /// <summary>
    /// Ctrl+C handling for one run, from the first validation step to the end
    /// of the verify phase.
    ///
    /// <see cref="Cts"/> is shared with the copy workers, and a worker cancels
    /// it as well when its chunk fails for good (to stop the other workers).
    /// The token alone therefore cannot tell a user cancel from a chunk
    /// failure; <see cref="Requested"/> can, and decides between exit 6 and
    /// exit 1.
    /// </summary>
    internal sealed class UserCancel : IDisposable
    {
        private readonly Logger _logger;
        private readonly bool _quiet;
        private readonly CancellationTokenRegistration _externalRegistration;
        private int _presses;
        private volatile bool _requested;

        public CancellationTokenSource Cts { get; } = new CancellationTokenSource();

        /// <summary>True once the user (or the test hook) asked to cancel.</summary>
        public bool Requested => _requested;

        /// <param name="external">
        /// Test hook standing in for Ctrl+C; <c>default</c> in normal runs.
        /// </param>
        public UserCancel(Logger logger, bool quiet, CancellationToken external = default)
        {
            _logger = logger;
            _quiet = quiet;
            Console.CancelKeyPress += OnCancelKeyPress;
            if (external.CanBeCanceled)
                _externalRegistration = external.Register(() => Request("Cancel requested by test hook."));
        }

        private void OnCancelKeyPress(object sender, ConsoleCancelEventArgs e)
        {
            // Ctrl+Break stays a hard kill switch. A worker's reader thread can
            // be stuck in a hung (not reset) SMB read with no way to observe
            // cancellation - see CopyChunkPipeline.ReleaseReader - so a graceful
            // cancel can itself take up to the reader-join timeout per chunk.
            // On .NET Framework, e.Cancel = true also suppresses process
            // termination for Ctrl+Break unless explicitly excluded here, which
            // would otherwise leave the operator with no way to actually end
            // the process short of closing the window or an external kill.
            if (e.SpecialKey == ConsoleSpecialKey.ControlBreak)
            {
                _logger?.Log("Ctrl+Break received, terminating immediately.");
                e.Cancel = false;
                return;
            }

            if (Interlocked.Increment(ref _presses) >= 2)
            {
                if (!_quiet) Console.WriteLine("\nSecond Ctrl+C, terminating immediately.");
                _logger?.Log("Second Ctrl+C received, terminating immediately.");
                e.Cancel = false;
                return;
            }

            e.Cancel = true;
            if (!_quiet) Console.WriteLine("\nCancelling... waiting for the current step to stop. Ctrl+C again or Ctrl+Break to force.");
            Request("Ctrl+C received, cancelling.");
        }

        private void Request(string logMessage)
        {
            _logger?.Log(logMessage);
            _requested = true;
            try { Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            // The handler is a static event: without this every run in one
            // process (the test suite) would leave its handler behind.
            Console.CancelKeyPress -= OnCancelKeyPress;
            _externalRegistration.Dispose();
            Cts.Dispose();
        }
    }
}
