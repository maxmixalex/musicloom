using System.Buffers;

namespace MusicLoom.Core.Planning;

internal static class FileContent
{
    // Only compare when the caller cannot prove identity from its state.
    // One pooled buffer pair avoids per-track large object allocations.
    public static async Task<bool> EqualsAsync(
        string leftPath, string rightPath, CancellationToken cancellationToken)
    {
        const int blockSize = 128 * 1024;
        const FileOptions options = FileOptions.Asynchronous | FileOptions.SequentialScan;
        await using FileStream left = new(leftPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, options);
        await using FileStream right = new(rightPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, options);
        long remaining = left.Length;
        if (right.Length != remaining) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(blockSize * 2);
        try
        {
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, blockSize);
                Memory<byte> a = buffer.AsMemory(0, count);
                Memory<byte> b = buffer.AsMemory(blockSize, count);
                await left.ReadExactlyAsync(a, cancellationToken);
                await right.ReadExactlyAsync(b, cancellationToken);
                if (!a.Span.SequenceEqual(b.Span)) return false;
                remaining -= count;
            }
            return left.Position == left.Length && right.Position == right.Length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
