namespace ParallelCopy.Core
{
    internal class CopyResult
    {
        public int ChunkIndex { get; }
        public bool Success { get; }
        public string ErrorMessage { get; }

        public CopyResult(int chunkIndex, bool success, string errorMessage = null)
        {
            ChunkIndex = chunkIndex;
            Success = success;
            ErrorMessage = errorMessage;
        }

        public static CopyResult Ok(int chunkIndex) => new CopyResult(chunkIndex, true);
        public static CopyResult Fail(int chunkIndex, string error) => new CopyResult(chunkIndex, false, error);
    }
}
