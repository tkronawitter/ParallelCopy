using System;
using System.Collections.Generic;

namespace ParallelCopy.Core
{
    internal class ChunkDefinition
    {
        public long Start { get; }
        public long Length { get; }
        public int Index { get; }

        public ChunkDefinition(long start, long length, int index)
        {
            Start = start;
            Length = length;
            Index = index;
        }
    }

    internal static class ChunkPlanner
    {
        /// <summary>NTFS cluster and NetApp WAFL block size. Recorded in the checkpoint.</summary>
        public const int DefaultAlignment = 4096;

        public static ChunkDefinition[] Plan(long fileSize, int threadCount, int alignment = DefaultAlignment)
        {
            if (fileSize <= 0)
                throw new ArgumentException("File size must be greater than zero.", nameof(fileSize));
            if (threadCount <= 0)
                throw new ArgumentException("Thread count must be greater than zero.", nameof(threadCount));

            long baseChunkSize = fileSize / threadCount;
            baseChunkSize = baseChunkSize / alignment * alignment;

            // If file is smaller than one aligned chunk per thread, use single chunk
            if (baseChunkSize == 0)
            {
                return new[] { new ChunkDefinition(0, fileSize, 0) };
            }

            var chunks = new List<ChunkDefinition>();
            long offset = 0;
            for (int i = 0; i < threadCount; i++)
            {
                long length = (i == threadCount - 1) ? (fileSize - offset) : baseChunkSize;
                if (length <= 0) break;
                chunks.Add(new ChunkDefinition(offset, length, i));
                offset += length;
            }

            return chunks.ToArray();
        }
    }
}
