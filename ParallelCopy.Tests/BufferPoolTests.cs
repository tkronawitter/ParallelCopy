using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    /// <summary>
    /// Regression coverage for the finding that ArrayPool&lt;byte&gt;.Shared silently
    /// refuses to pool arrays above 1 MiB (DefaultArrayPool.DefaultMaxArrayLength),
    /// which made the original BufferPool a no-op at the 16 MiB default buffer
    /// size - every Rent allocated fresh and every Return was dropped. BufferPool
    /// now builds its own ArrayPool via ArrayPool.Create, configured for the
    /// actual buffer size in use, so this must actually reuse arrays.
    /// </summary>
    public class BufferPoolTests
    {
        [Fact]
        public void Rent_AtSixteenMebibytes_IsReusedAfterConfigure()
        {
            const int sixteenMiB = 16 * 1024 * 1024;
            BufferPool.Configure(sixteenMiB, maxConcurrentBuffers: 4);

            var first = BufferPool.Rent(sixteenMiB);
            BufferPool.Return(first);
            var second = BufferPool.Rent(sixteenMiB);

            Assert.Same(first, second);

            BufferPool.Return(second);
        }

        [Fact]
        public void Rent_ReturnsArrayAtLeastAsLargeAsRequested()
        {
            const int size = 5 * 1024 * 1024;
            BufferPool.Configure(size, maxConcurrentBuffers: 2);

            var buffer = BufferPool.Rent(size);
            try
            {
                Assert.True(buffer.Length >= size);
            }
            finally
            {
                BufferPool.Return(buffer);
            }
        }

        [Fact]
        public void Return_AcceptsNull()
        {
            // Callers hand back unconditionally from a finally block, including
            // the case where nothing was ever rented (e.g. reader thread threw
            // before its first Rent).
            BufferPool.Return(null);
        }
    }
}
