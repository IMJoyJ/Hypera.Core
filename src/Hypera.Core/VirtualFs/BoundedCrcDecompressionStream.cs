using System.Buffers;
using ZstdSharp;

namespace Hypera.VirtualFs;

/// <summary>
/// Forward-only streaming reader for <c>.hep</c> archive entries (Stored, Deflate, Zstd, ZstdWithDict)
/// that enforces exact declared uncompressed byte bounds, probes +1 byte past EOF on compressed codecs
/// to reject decompression bombs, accumulates incremental CRC-32 without materializing a full <c>byte[]</c>,
/// and verifies the CRC-32 against the entry header before EOF completes.
/// </summary>
public sealed class BoundedCrcDecompressionStream : Stream
{
    private readonly Stream _innerStream;
    private readonly long _declaredLength;
    private readonly uint _expectedCrc32;
    private readonly bool _probeTrailingByte;
    private readonly Action<long, long>? _byteProgress;
    private readonly CancellationToken _cancellationToken;
    private readonly Action<bool>? _onDispose;
    private readonly long _reportStep;
    private long _nextReportAt;
    private long _bytesRead;
    private uint _runningCrc = Crc32Helper.Initial;
    private bool _verified;
    private bool _failed;
    private bool _disposed;

    internal BoundedCrcDecompressionStream(
        Stream innerStream,
        string? packagePath,
        string entryPath,
        string? packageFingerprint,
        long compressedBytes,
        long declaredUncompressedBytes,
        uint expectedCrc32,
        bool probeTrailingByte,
        Action<long, long>? byteProgress = null,
        CancellationToken cancellationToken = default,
        Action<bool>? onDispose = null)
    {
        ArgumentNullException.ThrowIfNull(innerStream);
        ArgumentOutOfRangeException.ThrowIfNegative(declaredUncompressedBytes);

        _innerStream = innerStream;
        PackagePath = packagePath;
        EntryPath = entryPath;
        PackageFingerprint = packageFingerprint;
        CompressedBytes = compressedBytes;
        _declaredLength = declaredUncompressedBytes;
        _expectedCrc32 = expectedCrc32;
        _probeTrailingByte = probeTrailingByte;
        _byteProgress = byteProgress;
        _cancellationToken = cancellationToken;
        _onDispose = onDispose;

        _reportStep = byteProgress is not null
            ? Math.Max(256 * 1024L, _declaredLength / 64)
            : long.MaxValue;
        _nextReportAt = _reportStep;
        _byteProgress?.Invoke(0L, _declaredLength);
    }

    public string? PackagePath { get; }

    public string EntryPath { get; }

    public string? PackageFingerprint { get; }

    public long CompressedBytes { get; }

    public long DeclaredUncompressedBytes => _declaredLength;

    public long BytesRead => _bytesRead;

    public bool IsVerified => _verified;

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _declaredLength;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _bytesRead;
        }
        set => throw new NotSupportedException("BoundedCrcDecompressionStream does not support seeking.");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _cancellationToken.ThrowIfCancellationRequested();

        if (_failed)
        {
            throw new InvalidDataException($"Stream for '{EntryPath}' previously failed integrity verification.");
        }

        if (_bytesRead >= _declaredLength)
        {
            VerifyEofAndCrc();
            return 0;
        }

        if (buffer.IsEmpty)
        {
            return 0;
        }

        long remaining = _declaredLength - _bytesRead;
        int toRead = (int)Math.Min(buffer.Length, remaining);
        int read;
        try
        {
            read = _innerStream.Read(buffer[..toRead]);
        }
        catch (ZstdException ex)
        {
            _failed = true;
            throw new InvalidDataException($"Corrupt Zstd payload reading '{EntryPath}' from .hep archive.", ex);
        }
        catch (EndOfStreamException ex)
        {
            _failed = true;
            throw new InvalidDataException(
                $"Unexpected end of stream reading '{EntryPath}' from .hep archive ({_bytesRead}/{_declaredLength} bytes).",
                ex);
        }
        catch (InvalidDataException)
        {
            _failed = true;
            throw;
        }

        if (read == 0)
        {
            _failed = true;
            throw new InvalidDataException(
                $"Unexpected end of stream reading '{EntryPath}' from .hep archive ({_bytesRead}/{_declaredLength} bytes).");
        }

        _runningCrc = Crc32Helper.Update(_runningCrc, buffer[..read]);
        _bytesRead += read;

        if (_byteProgress is not null && _bytesRead >= _nextReportAt && _bytesRead < _declaredLength)
        {
            _byteProgress(_bytesRead, _declaredLength);
            _nextReportAt = _bytesRead + _reportStep;
        }

        // Verify trailing +1B bomb probe & CRC-32 immediately upon delivering the final declared byte so
        // callers that stop reading right at declaredLength (e.g. BinaryReader at end of .heb) never observe
        // an unverified payload.
        if (_bytesRead == _declaredLength)
        {
            VerifyEofAndCrc();
        }

        return read;
    }

    public override int ReadByte()
    {
        Span<byte> single = stackalloc byte[1];
        return Read(single) == 0 ? -1 : single[0];
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        try
        {
            return ValueTask.FromResult(Read(buffer.Span));
        }
        catch (OperationCanceledException oce)
        {
            return ValueTask.FromCanceled<int>(oce.CancellationToken);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    /// <summary>
    /// Drains any unread bytes up to <see cref="DeclaredUncompressedBytes"/> (catching premature EOF and
    /// decompression bombs) and guarantees CRC-32 verification has succeeded before returning.
    /// </summary>
    public void VerifyToEnd(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_verified)
        {
            return;
        }

        if (_failed)
        {
            throw new InvalidDataException($"Stream for '{EntryPath}' previously failed integrity verification.");
        }

        if (_bytesRead < _declaredLength)
        {
            int drainSize = (int)Math.Min(64 * 1024L, _declaredLength - _bytesRead);
            byte[] drainBuf = ArrayPool<byte>.Shared.Rent(drainSize);
            try
            {
                while (_bytesRead < _declaredLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(drainBuf.Length, _declaredLength - _bytesRead);
                    _ = Read(drainBuf.AsSpan(0, toRead));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(drainBuf);
            }
        }

        VerifyEofAndCrc();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("BoundedCrcDecompressionStream does not support seeking.");

    public override void SetLength(long value) =>
        throw new NotSupportedException("BoundedCrcDecompressionStream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("BoundedCrcDecompressionStream is read-only.");

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            bool cleanVerified = _verified && !_failed;
            try
            {
                _innerStream.Dispose();
            }
            finally
            {
                _onDispose?.Invoke(cleanVerified);
            }
        }

        base.Dispose(disposing);
    }

    private void VerifyEofAndCrc()
    {
        if (_verified)
        {
            return;
        }

        if (_failed)
        {
            throw new InvalidDataException($"Stream for '{EntryPath}' previously failed integrity verification.");
        }

        if (_probeTrailingByte)
        {
            Span<byte> probe = stackalloc byte[1];
            int trailing;
            try
            {
                trailing = _innerStream.Read(probe);
            }
            catch (ZstdException ex)
            {
                _failed = true;
                throw new InvalidDataException($"Corrupt Zstd payload reading '{EntryPath}' from .hep archive.", ex);
            }
            catch (EndOfStreamException ex)
            {
                _failed = true;
                throw new InvalidDataException($"Truncated compressed stream reading '{EntryPath}' from .hep archive.", ex);
            }
            catch (InvalidDataException)
            {
                _failed = true;
                throw;
            }

            if (trailing != 0)
            {
                _failed = true;
                throw new InvalidDataException(
                    $"Compressed stream for '{EntryPath}' produced more bytes than declared UncompressedByteLength ({_declaredLength}).");
            }
        }

        uint actualCrc = Crc32Helper.Finalize(_runningCrc);
        if (actualCrc != _expectedCrc32)
        {
            _failed = true;
            throw new InvalidDataException(
                $"CRC32 mismatch reading '{EntryPath}' from .hep archive (expected 0x{_expectedCrc32:X8}, got 0x{actualCrc:X8}).");
        }

        _verified = true;
        _byteProgress?.Invoke(_declaredLength, _declaredLength);
    }
}
