using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ParallelCopy.Core
{
    /// <summary>
    /// SetFileValidData did not take effect and the caller asked for it to be
    /// mandatory. Thrown before the zero-fill fallback runs, not after: the
    /// fallback writes the full file size and is exactly what the caller wants
    /// to avoid.
    /// </summary>
    internal class ValidDataUnavailableException : Exception
    {
        public ValidDataUnavailableException(string message) : base(message) { }
    }

    internal static class FileAllocator
    {
        /// <param name="requireSvd">
        /// Fail instead of falling back to the zero-fill path when
        /// SetFileValidData does not take effect. The push setup depends on the
        /// instant allocation working; without this the caller cannot tell the
        /// two outcomes apart from the exit code and would silently spend hours
        /// writing zeros.
        /// </param>
        /// <param name="ct">
        /// Checked once per 16 MB block of the zero-fill fallback, which can run
        /// for hours; throws OperationCanceledException. The caller deletes the
        /// half-filled file.
        /// </param>
        public static void Allocate(string path, long size, Logger logger, bool verbose = false, bool requireSvd = false,
                                    CancellationToken ct = default)
        {
            bool privOk = NativeMethods.EnableVolumeManagePrivilege();

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(size);

                NativeMethods.SetLastError(0);
                bool svdOk = NativeMethods.SetFileValidData(fs.SafeFileHandle, size);
                int svdErr = svdOk ? 0 : Marshal.GetLastWin32Error();
                fs.Flush();
                logger?.Log("SetFileValidData: priv=" + privOk + " svd=" + svdOk + (svdOk ? "" : " err=" + svdErr));
                if (verbose)
                    Console.WriteLine("  SetFileValidData: priv=" + privOk + " svd=" + svdOk + (svdOk ? "" : " err=" + svdErr));

                if (svdOk)
                {
                    Console.WriteLine("Pre-allocation done (instant).");
                    logger?.Log("Pre-allocation done (instant).");
                }
                else if (requireSvd)
                {
                    logger?.LogError("SetFileValidData required but unavailable (priv=" + privOk + " err=" + svdErr + "). Zero-fill fallback not run.");
                    throw new ValidDataUnavailableException(
                        "SetFileValidData did not take effect (priv=" + privOk + ", err=" + svdErr + ").");
                }
                else
                {
                    Console.WriteLine("Writing zeros to pre-fill destination...");
                    logger?.Log("Falling back to zero-fill pre-allocation.");
                    var zeroBuf = new byte[16 * 1024 * 1024];
                    long remaining = size;
                    var preSw = Stopwatch.StartNew();
                    while (remaining > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int toWrite = (int)Math.Min(remaining, zeroBuf.Length);
                        fs.Write(zeroBuf, 0, toWrite);
                        remaining -= toWrite;

                        if (verbose && preSw.ElapsedMilliseconds > 2000)
                        {
                            double pct = (size - remaining) * 100.0 / size;
                            double mbps = (size - remaining) / preSw.Elapsed.TotalSeconds / 1048576.0;
                            Console.Write("\r  Pre-fill: " + pct.ToString("F0") + "%  " + mbps.ToString("F0") + " MB/s  ");
                            preSw.Restart();
                        }
                    }
                    if (verbose)
                        Console.Write("\r".PadRight(50) + "\r");
                    Console.WriteLine("Pre-fill done.");
                    logger?.Log("Pre-fill done.");
                }
            }
        }

        public static ulong GetAvailableDiskSpace(string directory)
        {
            if (NativeMethods.GetDiskFreeSpaceEx(directory, out ulong freeBytes, out _, out _))
                return freeBytes;
            return 0;
        }
    }
}
