namespace Hypera.Persistence;

internal static class StreamReads
{
    /// <summary>
    /// The next <paramref name="length"/> bytes, or null when the stream ends before. A file states
    /// lengths that it may not have, so the buffer only grows as the bytes arrive.
    /// </summary>
    public static byte[]? Bytes(Stream stream, int length)
    {
        byte[] buffer = new byte[Math.Min(length, 64 * 1024)];
        int filled = 0;
        while (filled < length)
        {
            if (filled == buffer.Length)
            {
                Array.Resize(ref buffer, (int)Math.Min(length, buffer.Length * 2L));
            }

            int read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read <= 0)
            {
                return null;
            }

            filled += read;
        }

        return buffer;
    }
}
