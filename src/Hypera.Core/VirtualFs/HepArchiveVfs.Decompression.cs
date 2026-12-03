using System.Buffers;
using ZstdSharp;

namespace Hypera.VirtualFs;

public sealed partial class HepArchiveVfs
{
    private byte[] ReadRawPayloadBytes(ArchiveEntryDescriptor desc, string normalized)
    {
        if (desc.StoredByteLength > int.MaxValue)
        {
            throw new InvalidDataException($"Compressed payload length ({desc.StoredByteLength}) for '{normalized}' exceeds supported limit.");
        }

        byte[] storedBytes = new byte[(int)desc.StoredByteLength];
        if (storedBytes.Length == 0)
        {
            return storedBytes;
        }

        lock (_syncLock)
        {
            _stream.Position = checked((long)desc.PayloadOffset);
            _stream.ReadExactly(storedBytes);
        }

        return storedBytes;
    }

    private byte[] ReadStoredBounded(
        ArchiveEntryDescriptor desc,
        int uncompressedLen,
        string normalized,
        Action<long, long>? byteProgress,
        CancellationToken cancellationToken,
        out uint actualCrc)
    {
        if (uncompressedLen == 0)
        {
            actualCrc = Crc32Helper.Finalize(Crc32Helper.Initial);
            return [];
        }

        byte[] result = new byte[uncompressedLen];
        uint runningCrc = Crc32Helper.Initial;
        int offset = 0;
        const int ChunkBytes = 256 * 1024;
        long totalBytes = uncompressedLen;
        long reportStep = byteProgress is not null ? Math.Max(256 * 1024L, totalBytes / 64) : long.MaxValue;
        long nextReportAt = reportStep;

        lock (_syncLock)
        {
            _stream.Position = checked((long)desc.PayloadOffset);
            while (offset < uncompressedLen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = Math.Min(ChunkBytes, uncompressedLen - offset);
                int read = _stream.Read(result, offset, toRead);
                if (read == 0)
                {
                    throw new InvalidDataException(
                        $"Unexpected end of stream reading '{normalized}' from .hep archive ({offset}/{uncompressedLen} bytes).");
                }

                runningCrc = Crc32Helper.Update(runningCrc, result.AsSpan(offset, read));
                offset += read;

                if (byteProgress is not null && offset >= nextReportAt)
                {
                    byteProgress(offset, totalBytes);
                    nextReportAt = offset + reportStep;
                }
            }
        }

        actualCrc = Crc32Helper.Finalize(runningCrc);
        return result;
    }

    private static byte[] DecompressBoundedStream(
        Stream decompressorStream,
        int declaredUncompressedLen,
        string normalized,
        Action<long, long>? byteProgress,
        CancellationToken cancellationToken,
        out uint actualCrc)
    {
        const int ChunkBytes = 64 * 1024;
        int initialCapacity = Math.Min(declaredUncompressedLen, ChunkBytes);
        using var output = new MemoryStream(initialCapacity);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            uint runningCrc = Crc32Helper.Initial;
            long totalRead = 0;
            long totalBytes = declaredUncompressedLen;
            long reportStep = byteProgress is not null ? Math.Max(256 * 1024L, totalBytes / 64) : long.MaxValue;
            long nextReportAt = reportStep;

            while (totalRead < declaredUncompressedLen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(ChunkBytes, declaredUncompressedLen - totalRead);
                int read = decompressorStream.Read(chunk, 0, toRead);
                if (read == 0)
                {
                    throw new InvalidDataException(
                        $"Unexpected end of compressed stream reading '{normalized}' ({totalRead}/{declaredUncompressedLen} bytes).");
                }

                output.Write(chunk, 0, read);
                runningCrc = Crc32Helper.Update(runningCrc, chunk.AsSpan(0, read));
                totalRead += read;

                if (byteProgress is not null && totalRead >= nextReportAt)
                {
                    byteProgress(totalRead, totalBytes);
                    nextReportAt = totalRead + reportStep;
                }
            }

            // Probe 1 extra byte to verify true EOF (rejects decompression bombs & hidden trailing payloads).
            int trailing = decompressorStream.Read(chunk, 0, 1);
            if (trailing != 0)
            {
                throw new InvalidDataException(
                    $"Compressed stream for '{normalized}' produced more bytes than declared UncompressedByteLength ({declaredUncompressedLen}).");
            }

            actualCrc = Crc32Helper.Finalize(runningCrc);
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static byte[] DecompressBoundedIndexZstd(byte[] storedIndexBytes, long maxIndexBytes)
    {
        const int ChunkBytes = 64 * 1024;
        int initialCapacity = (int)Math.Min(Math.Max(storedIndexBytes.Length * 2L, 256L), ChunkBytes);
        using var output = new MemoryStream(initialCapacity);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            using var compressed = new MemoryStream(storedIndexBytes, writable: false);
            using var zstd = new DecompressionStream(compressed, bufferSize: 0, checkEndOfStream: true, leaveOpen: true);

            long totalRead = 0;
            while (true)
            {
                long remainingAllowed = maxIndexBytes - totalRead;
                int toRead = (int)Math.Min(ChunkBytes, remainingAllowed + 1);
                int read = zstd.Read(chunk, 0, toRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxIndexBytes || totalRead > int.MaxValue)
                {
                    throw new InvalidDataException(
                        $"Decompressed .hep v2 index table exceeds MaxIndexBytes ({maxIndexBytes}).");
                }

                output.Write(chunk, 0, read);
            }

            return output.ToArray();
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException("Corrupt Zstd-compressed .hep v2 index table.", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private Decompressor RentDictDecompressor()
    {
        if (_dictDecompressorPool.TryTake(out Decompressor? pooled))
        {
            return pooled;
        }

        var d = new Decompressor();
        d.LoadDictionary(_zstdDictionary!);
        return d;
    }
}
