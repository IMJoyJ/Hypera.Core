using System.Buffers;
using System.IO.Compression;
using ZstdSharp;

namespace Hypera.VirtualFs;

public sealed partial class HepArchiveVfs
{
    private BoundedCrcDecompressionStream OpenEntryStreamCore(
        ArchiveEntryDescriptor desc,
        string normalized,
        Action<long, long>? byteProgress,
        CancellationToken cancellationToken)
    {
        long payloadOffset = checked((long)desc.PayloadOffset);
        long storedLength = checked((long)desc.StoredByteLength);
        long declaredUncompressedLength = checked((long)desc.UncompressedByteLength);

        var sliceStream = new SynchronizedArchiveSliceStream(this, payloadOffset, storedLength);
        switch (desc.CompressionMethod)
        {
            case HepCompressionMethod.Stored:
                return new BoundedCrcDecompressionStream(
                    sliceStream,
                    RootDescription,
                    normalized,
                    _packageFingerprint,
                    storedLength,
                    declaredUncompressedLength,
                    desc.Crc32,
                    probeTrailingByte: false,
                    byteProgress: byteProgress,
                    cancellationToken: cancellationToken);

            case HepCompressionMethod.Deflate:
            {
                DeflateStream deflate;
                try
                {
                    deflate = new DeflateStream(sliceStream, CompressionMode.Decompress, leaveOpen: false);
                }
                catch
                {
                    sliceStream.Dispose();
                    throw;
                }

                return new BoundedCrcDecompressionStream(
                    deflate,
                    RootDescription,
                    normalized,
                    _packageFingerprint,
                    storedLength,
                    declaredUncompressedLength,
                    desc.Crc32,
                    probeTrailingByte: true,
                    byteProgress: byteProgress,
                    cancellationToken: cancellationToken);
            }

            case HepCompressionMethod.Zstd:
            {
                DecompressionStream zstd;
                try
                {
                    zstd = new DecompressionStream(sliceStream, bufferSize: 0, checkEndOfStream: true, leaveOpen: false);
                }
                catch (ZstdException ex)
                {
                    sliceStream.Dispose();
                    throw new InvalidDataException($"Corrupt Zstd payload reading '{normalized}' from .hep archive.", ex);
                }
                catch
                {
                    sliceStream.Dispose();
                    throw;
                }

                return new BoundedCrcDecompressionStream(
                    zstd,
                    RootDescription,
                    normalized,
                    _packageFingerprint,
                    storedLength,
                    declaredUncompressedLength,
                    desc.Crc32,
                    probeTrailingByte: true,
                    byteProgress: byteProgress,
                    cancellationToken: cancellationToken);
            }

            case HepCompressionMethod.ZstdWithDict:
            {
                if (_zstdDictionary is null || _zstdDictionary.Length == 0)
                {
                    sliceStream.Dispose();
                    throw new InvalidDataException($"Entry '{normalized}' requires a Zstd dictionary, but none is present in archive.");
                }

                Decompressor decompressor = RentDictDecompressor();
                DecompressionStream zstd;
                try
                {
                    zstd = new DecompressionStream(
                        sliceStream,
                        decompressor,
                        bufferSize: 0,
                        checkEndOfStream: true,
                        preserveDecompressor: true,
                        leaveOpen: false);
                }
                catch (ZstdException ex)
                {
                    sliceStream.Dispose();
                    decompressor.Dispose();
                    throw new InvalidDataException($"Corrupt Zstd-dictionary payload reading '{normalized}' from .hep archive.", ex);
                }
                catch
                {
                    sliceStream.Dispose();
                    decompressor.Dispose();
                    throw;
                }

                return new BoundedCrcDecompressionStream(
                    zstd,
                    RootDescription,
                    normalized,
                    _packageFingerprint,
                    storedLength,
                    declaredUncompressedLength,
                    desc.Crc32,
                    probeTrailingByte: true,
                    byteProgress: byteProgress,
                    cancellationToken: cancellationToken,
                    onDispose: cleanVerified => ReturnOrDisposeDictDecompressor(decompressor, cleanVerified));
            }

            default:
                sliceStream.Dispose();
                throw new InvalidDataException($"Unsupported compression method {(byte)desc.CompressionMethod} for '{normalized}'.");
        }
    }

    private static byte[] DrainBoundedStreamToArray(
        BoundedCrcDecompressionStream entryStream,
        int declaredUncompressedLen,
        CancellationToken cancellationToken)
    {
        const int ChunkBytes = 64 * 1024;
        int initialCapacity = Math.Min(declaredUncompressedLen, ChunkBytes);
        using var output = new MemoryStream(initialCapacity);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = entryStream.Read(chunk, 0, chunk.Length);
                if (read == 0)
                {
                    break;
                }

                output.Write(chunk, 0, read);
            }

            entryStream.VerifyToEnd(cancellationToken);
            if (output.TryGetBuffer(out ArraySegment<byte> seg) && seg.Offset == 0 && seg.Array is not null && seg.Count == seg.Array.Length)
            {
                return seg.Array;
            }

            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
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
                if (totalRead > maxIndexBytes || totalRead > ResourceLimitPolicy.HardMaxByteArrayLength)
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

    private void ReturnOrDisposeDictDecompressor(Decompressor decompressor, bool cleanVerified)
    {
        if (cleanVerified && !_disposed)
        {
            try
            {
                decompressor.ResetStream();
                if (!_disposed)
                {
                    _dictDecompressorPool.Add(decompressor);
                    return;
                }
            }
            catch (ZstdException)
            {
                // Fall through and dispose damaged decompressor instance.
            }
        }

        decompressor.Dispose();
    }

    private void EnsureSingleEntrySoftLimitApproved(ArchiveEntryDescriptor desc, string normalized)
    {
        if (desc.UncompressedByteLength <= (ulong)_options.MaxSingleEntryUncompressedBytes)
        {
            return;
        }

        if (_approvedSingleEntries.ContainsKey(normalized))
        {
            return;
        }

        long compressedBytes = (long)Math.Min(desc.StoredByteLength, (ulong)long.MaxValue);
        long uncompressedBytes = checked((long)desc.UncompressedByteLength);
        var context = new ResourceLimitPromptContext(
            Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
            PackagePath: RootDescription,
            EntryPath: normalized,
            PackageFingerprint: _packageFingerprint,
            CompressedBytes: compressedBytes,
            UncompressedBytes: uncompressedBytes,
            CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(uncompressedBytes, compressedBytes),
            LimitBytesOrCount: _options.MaxSingleEntryUncompressedBytes,
            ActualBytesOrCount: uncompressedBytes,
            UnitLabel: "bytes");

        ResourceLimitPolicy.EnforceSoftLimit(
            context,
            _options.SoftLimitApprovalCallback,
            $"Entry '{normalized}' uncompressed size ({desc.UncompressedByteLength}) exceeds MaxSingleEntryUncompressedBytes ({_options.MaxSingleEntryUncompressedBytes}).");

        _approvedSingleEntries[normalized] = 1;
    }

    private sealed class SynchronizedArchiveSliceStream(HepArchiveVfs owner, long payloadOffset, long storedLength) : Stream
    {
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed && !owner._disposed;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return storedLength;
            }
        }

        public override long Position
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _position;
            }
            set => throw new NotSupportedException("Archive slice stream does not support seeking.");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ObjectDisposedException.ThrowIf(owner._disposed, owner);

            long remaining = storedLength - _position;
            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read;
            lock (owner._syncLock)
            {
                ObjectDisposedException.ThrowIf(owner._disposed, owner);
                owner._stream.Position = payloadOffset + _position;
                read = owner._stream.Read(buffer[..toRead]);
            }

            _position += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException("Archive slice stream does not support seeking.");

        public override void SetLength(long value) =>
            throw new NotSupportedException("Archive slice stream is read-only.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("Archive slice stream is read-only.");

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
