using System;
using System.IO;
using System.Security.AccessControl;

namespace ParallelCopy.Core
{
    internal class Logger : IDisposable
    {
        private readonly StreamWriter _writer;
        private readonly object _lock = new object();
        private bool _disposed;

        public Logger(string filePath)
        {
            if (!string.IsNullOrEmpty(filePath))
            {
                // A push copy runs one ParallelCopy process per database file.
                // Two of them on one log path used to leave the second dead in
                // this constructor - before ExecuteCore, with exit 1,
                // indistinguishable from a copy error - because
                // StreamWriter(path, append) opens with FileShare.Read.
                //
                // FileShare.ReadWrite alone is not enough: FileMode.Append seeks
                // to the end once, at open time, so two handles would both sit at
                // offset 0 and the second writer would overwrite the first.
                // FileSystemRights.AppendData asks the OS for FILE_APPEND_DATA,
                // which puts every write at the current end of file, whoever else
                // is writing.
                //
                // Callers should still prefer one log path per file; this only
                // makes the collision survivable and the result readable.
                var fs = new FileStream(filePath, FileMode.Append, FileSystemRights.AppendData,
                                        FileShare.ReadWrite, 4096, FileOptions.None);
                _writer = new StreamWriter(fs) { AutoFlush = true };
            }
        }

        public void Log(string message)
        {
            if (_writer == null) return;
            lock (_lock)
            {
                if (!_disposed)
                    _writer.WriteLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + message);
            }
        }

        public void LogError(string message)
        {
            Log("ERROR " + message);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _writer?.Flush();
                _writer?.Dispose();
            }
        }
    }
}
