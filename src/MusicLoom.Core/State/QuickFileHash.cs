using System.Buffers;
using System.IO.Hashing;

namespace MusicLoom.Core.State;

public static class QuickFileHash
{
    private const int BlockSize = 32 * 1024;
    private const int MaximumProbeSize = BlockSize * 2;

    public static ulong Compute(string path)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaximumProbeSize);
        try
        {
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.RandomAccess);

            long length = stream.Length;
            int total = (int)Math.Min(length, BlockSize);
            stream.ReadExactly(buffer.AsSpan(0, total));
            if (length > BlockSize)
            {
                // Existing databases hash two complete blocks even when they
                // overlap. Reuse the bytes already read for short audio files.
                int overlap = (int)Math.Max(0, MaximumProbeSize - length);
                if (overlap != 0)
                    buffer.AsSpan(BlockSize - overlap, overlap).CopyTo(buffer.AsSpan(BlockSize));
                else if (length > MaximumProbeSize)
                    stream.Seek(length - BlockSize, SeekOrigin.Begin);
                stream.ReadExactly(buffer.AsSpan(BlockSize + overlap, BlockSize - overlap));
                total = MaximumProbeSize;
            }

            return XxHash3.HashToUInt64(buffer.AsSpan(0, total));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
