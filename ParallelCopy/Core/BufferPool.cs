using System;
using System.Buffers;
using System.Threading;

namespace ParallelCopy.Core
{
    /// <summary>
    /// Wrapper around a dedicated ArrayPool so read buffers are reused instead of
    /// allocated per read. Without reuse those arrays go to the Large Object Heap
    /// and fragment it: 32 workers times one allocation per 16 MiB block, which
    /// for a multi-TiB run means hundreds of thousands of allocations.
    ///
    /// <c>ArrayPool&lt;byte&gt;.Shared</c> does NOT do this job: its DefaultArrayPool
    /// implementation caps pooled arrays at 1 MiB (DefaultMaxArrayLength). A Rent
    /// above that allocates fresh every time and the matching Return silently
    /// drops the array - verified against the exact System.Buffers 4.5.1 assembly
    /// this project ships (net48, bin\ReleaseDeploy\net48\System.Buffers.dll):
    /// Rent(16 MiB) -> Return -> Rent(16 MiB) never returns the same array; the
    /// same round-trip at 1 MiB does. This class instead builds its own
    /// ArrayPool via ArrayPool&lt;byte&gt;.Create, sized to the buffer size and
    /// worker count the run actually uses, so 16 MiB (or whatever --buffer-mb
    /// selects, up to the documented 1-1024 MB range) is pooled for real.
    ///
    /// Rent may return an array LARGER than requested. Never use buffer.Length
    /// as the payload size, always carry the byte count separately. FilledBuffer
    /// exists for exactly that reason.
    /// </summary>
    internal static class BufferPool
    {
        // Fallback pool used only if Configure was never called (e.g. a unit test
        // that exercises Rent/Return directly without going through the
        // orchestrator). Sized generously enough to still pool a full --buffer-mb
        // 1024 request so tests observe real reuse rather than the ArrayPool.Shared
        // trap this class exists to avoid.
        private const int DefaultMaxArrayLength = 1024 * 1024 * 1024; // 1 GiB, ArrayPool.Create's own ceiling
        private const int DefaultMaxArraysPerBucket = 64;

        private static ArrayPool<byte> _pool = ArrayPool<byte>.Create(DefaultMaxArrayLength, DefaultMaxArraysPerBucket);

        /// <summary>
        /// Configures the pool for the buffers this run will actually request.
        /// Call once, before any worker starts renting, with the configured
        /// --buffer-mb size and the peak number of buffers concurrently in flight
        /// (4 per worker: the reader's pending buffer, 2 in the bounded queue,
        /// and the one the writer holds during dst.Write).
        /// Safe to call more than once;
        /// the previous pool is simply replaced, which only matters if it is
        /// still holding rented arrays from a prior configuration (it is not,
        /// in this codebase - Configure runs once per process before any chunk
        /// starts).
        /// </summary>
        public static void Configure(int bufferSizeBytes, int maxConcurrentBuffers)
        {
            int maxArrayLength = Math.Max(bufferSizeBytes, 1);
            int maxArraysPerBucket = Math.Max(maxConcurrentBuffers, 1);
            Interlocked.Exchange(ref _pool, ArrayPool<byte>.Create(maxArrayLength, maxArraysPerBucket));
        }

        public static byte[] Rent(int minimumSize)
        {
            return _pool.Rent(minimumSize);
        }

        /// <summary>
        /// Returns a buffer to the pool. Null is accepted so callers can hand
        /// back unconditionally from a finally block. Contents are not cleared:
        /// every byte is overwritten before it is read again, and clearing 16 MiB
        /// per chunk would cost throughput for no benefit.
        /// </summary>
        public static void Return(byte[] buffer)
        {
            if (buffer == null)
                return;

            _pool.Return(buffer, clearArray: false);
        }
    }

    /// <summary>
    /// A pooled buffer together with the number of bytes actually filled.
    /// </summary>
    internal struct FilledBuffer
    {
        public readonly byte[] Array;
        public readonly int Count;

        public FilledBuffer(byte[] array, int count)
        {
            Array = array;
            Count = count;
        }
    }
}
