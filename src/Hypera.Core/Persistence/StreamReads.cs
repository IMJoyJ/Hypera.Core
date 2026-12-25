namespace Hypera.Persistence;

internal static class StreamReads
{
    /// <summary>
    /// The next <paramref name="length"/> bytes, or null when the stream ends before. A file states
    /// lengths that it may not have, so the buffer only grows as the bytes arrive.
    /// </summary>
    public static byte[]? Bytes(Stream stream, int length)
    {
        const int First = 64 * 1024;
        if (length <= First || (stream.CanSeek && stream.Length - stream.Position >= length))
        {
            byte[] exact = new byte[length];
            return stream.ReadAtLeast(exact, length, throwOnEndOfStream: false) == length ? exact : null;
        }

        var pool = System.Buffers.ArrayPool<byte>.Shared;
        byte[] buffer = pool.Rent(First);
        try
        {
            int filled = 0;
            while (filled < length)
            {
                if (filled == buffer.Length)
                {
                    byte[] bigger = pool.Rent((int)Math.Min(length, buffer.Length * 2L));
                    buffer.AsSpan(0, filled).CopyTo(bigger);
                    pool.Return(buffer);
                    buffer = bigger;
                }

                int read = stream.Read(buffer, filled, Math.Min(buffer.Length, length) - filled);
                if (read <= 0)
                {
                    return null;
                }

                filled += read;
            }

            return buffer.AsSpan(0, length).ToArray();
        }
        finally
        {
            pool.Return(buffer);
        }
    }
}
