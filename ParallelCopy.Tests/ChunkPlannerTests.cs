using System;
using System.Linq;
using ParallelCopy.Core;
using Xunit;

namespace ParallelCopy.Tests
{
    public class ChunkPlannerTests
    {
        [Fact]
        public void Plan_EvenSplit_CoversEntireFile()
        {
            long fileSize = 4096 * 100; // 409600 bytes
            var chunks = ChunkPlanner.Plan(fileSize, 4);

            Assert.Equal(4, chunks.Length);
            Assert.Equal(0L, chunks[0].Start);
            long totalLength = chunks.Sum(c => c.Length);
            Assert.Equal(fileSize, totalLength);
        }

        [Fact]
        public void Plan_UnevenSplit_LastChunkGetsRemainder()
        {
            long fileSize = 4096 * 10 + 1000; // 41960 bytes, not evenly divisible
            var chunks = ChunkPlanner.Plan(fileSize, 4);

            Assert.Equal(4, chunks.Length);
            long totalLength = chunks.Sum(c => c.Length);
            Assert.Equal(fileSize, totalLength);
            // Last chunk should be larger (gets remainder)
            Assert.True(chunks[3].Length >= chunks[0].Length);
        }

        [Fact]
        public void Plan_TinyFile_SingleChunk()
        {
            long fileSize = 100; // smaller than alignment
            var chunks = ChunkPlanner.Plan(fileSize, 8);

            // File too small for aligned splitting → single chunk
            Assert.Single(chunks);
            Assert.Equal(0L, chunks[0].Start);
            Assert.Equal(fileSize, chunks[0].Length);
        }

        [Fact]
        public void Plan_FileExactlyOneAlignment_SingleThread()
        {
            long fileSize = 4096;
            var chunks = ChunkPlanner.Plan(fileSize, 1);

            Assert.Single(chunks);
            Assert.Equal(fileSize, chunks[0].Length);
        }

        [Fact]
        public void Plan_ChunksAreAligned()
        {
            long fileSize = 4096 * 1000;
            var chunks = ChunkPlanner.Plan(fileSize, 8);

            // All chunk starts should be aligned to 4096
            foreach (var chunk in chunks)
                Assert.Equal(0, chunk.Start % 4096);
        }

        [Fact]
        public void Plan_IndicesAreSequential()
        {
            var chunks = ChunkPlanner.Plan(4096 * 100, 4);
            for (int i = 0; i < chunks.Length; i++)
                Assert.Equal(i, chunks[i].Index);
        }

        [Fact]
        public void Plan_ChunksAreContiguous()
        {
            var chunks = ChunkPlanner.Plan(4096 * 100, 4);
            for (int i = 1; i < chunks.Length; i++)
                Assert.Equal(chunks[i - 1].Start + chunks[i - 1].Length, chunks[i].Start);
        }

        [Fact]
        public void Plan_InvalidFileSize_Throws()
        {
            Assert.Throws<ArgumentException>(() => ChunkPlanner.Plan(0, 4));
            Assert.Throws<ArgumentException>(() => ChunkPlanner.Plan(-1, 4));
        }

        [Fact]
        public void Plan_InvalidThreadCount_Throws()
        {
            Assert.Throws<ArgumentException>(() => ChunkPlanner.Plan(4096, 0));
            Assert.Throws<ArgumentException>(() => ChunkPlanner.Plan(4096, -1));
        }

        [Fact]
        public void Plan_SingleThread_OneChunk()
        {
            long fileSize = 4096 * 100;
            var chunks = ChunkPlanner.Plan(fileSize, 1);

            Assert.Single(chunks);
            Assert.Equal(fileSize, chunks[0].Length);
        }

        [Fact]
        public void Plan_LargeFile_CorrectCoverage()
        {
            long fileSize = 8L * 1024 * 1024 * 1024 * 1024; // 8 TiB
            var chunks = ChunkPlanner.Plan(fileSize, 8);

            Assert.Equal(8, chunks.Length);
            Assert.Equal(fileSize, chunks.Sum(c => c.Length));
        }
    }
}
