using Hypera.Localization;
using System.Buffers;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Text;

namespace Hypera.VirtualFs;

/// <summary>
/// Read-only <see cref="IVirtualFileSystem"/> backed by a standard ZIP archive (.zip)
/// with case-insensitive normalized path resolution, configurable <see cref="HepReadOptions"/>
/// resource caps, and bounded chunked decompression with incremental CRC-32 verification.
/// </summary>
public sealed class ZipArchiveVfs : IVirtualFileSystem
{
    private const int ReadChunkBytes = 64 * 1024;

    private readonly ZipArchive _archive;
    private readonly IEncodingDetector _encodingDetector;
    private readonly HepReadOptions _options;
    private readonly long _archiveCompressedBytes;
    private readonly Dictionary<string, ZipArchiveEntry> _fileIndex;
    private readonly HashSet<string> _directoryIndex;
    private readonly HashSet<string> _approvedSingleEntries;
    private readonly Dictionary<string, long> _measuredEntryBytes;
    private readonly object _syncLock = new();
    private long _approvedTotalUncompressedBytes;
    private bool _totalUncompressedSoftLimitApproved;
    private bool _totalActualSoftLimitApproved;
    private long _cumulativeActualDecompressedBytes;
    private bool _disposed;

    public ZipArchiveVfs(
        string zipPath,
        IEncodingDetector? encodingDetector = null,
        HepReadOptions? options = null)
        : this(
            OpenZipFileStream(zipPath, options),
            Path.GetFullPath(zipPath),
            leaveOpen: false,
            encodingDetector: encodingDetector,
            options: options)
    {
    }

    public ZipArchiveVfs(
        Stream stream,
        string rootDescription = "memory.zip",
        bool leaveOpen = false,
        IEncodingDetector? encodingDetector = null,
        HepReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ZipArchive? archive = null;
        try
        {
            RootDescription = rootDescription;
            _encodingDetector = encodingDetector ?? EncodingDetector.Default;
            _options = options ?? HepReadOptions.Default;
            ValidateReadOptions(_options);
            _archiveCompressedBytes = stream.CanSeek ? Math.Max(0L, stream.Length) : 0L;
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen);
            _archive = archive;
            _fileIndex = new Dictionary<string, ZipArchiveEntry>(VfsPathNormalizer.Comparer);
            _directoryIndex = new HashSet<string>(VfsPathNormalizer.Comparer) { string.Empty };
            _approvedSingleEntries = new HashSet<string>(VfsPathNormalizer.Comparer);
            _measuredEntryBytes = new Dictionary<string, long>(VfsPathNormalizer.Comparer);

            BuildIndex();
        }
        catch
        {
            _disposed = true;
            if (archive is not null)
            {
                archive.Dispose();
            }
            else if (!leaveOpen)
            {
                stream.Dispose();
            }

            throw;
        }
    }

    public string RootDescription { get; }

    public HepReadOptions ReadOptions => _options;

    public int EntryCount => _fileIndex.Count;

    public bool FileExists(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        return normalized.Length > 0 && _fileIndex.ContainsKey(normalized);
    }

    public bool DirectoryExists(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        return _directoryIndex.Contains(normalized);
    }

    public Stream OpenRead(string virtualPath)
    {
        byte[] data = ReadAllBytes(virtualPath);
        return new MemoryStream(data, writable: false);
    }

    public byte[] ReadAllBytes(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        if (!_fileIndex.TryGetValue(normalized, out ZipArchiveEntry? entry))
        {
            throw new FileNotFoundException(EngineText.Of("diag.runtime.zip_file_missing", normalized), normalized);
        }

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            long declaredLength = entry.Length;
            long compressedBytes = Math.Max(0L, entry.CompressedLength);
            using Stream entryStream = entry.Open();
            return ReadBoundedEntryStreamCore(entryStream, normalized, declaredLength, compressedBytes, entry.Crc32);
        }
    }

    internal byte[] ReadBoundedEntryStreamCore(
        Stream entryStream,
        string normalized,
        long declaredLength,
        long compressedBytes,
        uint expectedCrc32)
    {
        if (declaredLength < 0 || declaredLength > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $"ZIP entry '{normalized}' uncompressed size ({declaredLength}) is invalid or exceeds CLR byte[] hard limit ({ResourceLimitPolicy.HardMaxByteArrayLength} bytes).");
        }

        bool singleEntryApproved = _approvedSingleEntries.Contains(normalized);
        if (!singleEntryApproved && declaredLength > _options.MaxSingleEntryUncompressedBytes)
        {
            EnforceSingleEntrySoftLimit(normalized, compressedBytes, declaredLength);
            singleEntryApproved = true;
        }

        long effectiveSingleLimit = singleEntryApproved
            ? ResourceLimitPolicy.HardMaxByteArrayLength
            : Math.Min(_options.MaxSingleEntryUncompressedBytes, ResourceLimitPolicy.HardMaxByteArrayLength);

        int initialCapacity = (int)Math.Min(Math.Max(declaredLength, 0L), ReadChunkBytes);
        using var ms = new MemoryStream(initialCapacity);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        try
        {
            long entryActualBytes = 0;
            uint runningCrc = Crc32Helper.Initial;
            long previouslyMeasured = _measuredEntryBytes.GetValueOrDefault(normalized);

            while (true)
            {
                long remainingBeforeHard = ResourceLimitPolicy.HardMaxByteArrayLength - entryActualBytes;
                int toRead = (int)Math.Min(ReadChunkBytes, remainingBeforeHard + 1);
                if (!singleEntryApproved)
                {
                    long remainingBeforeSoft = effectiveSingleLimit - entryActualBytes;
                    if (remainingBeforeSoft >= 0)
                    {
                        toRead = (int)Math.Min(toRead, remainingBeforeSoft + 1);
                    }
                }

                int read = entryStream.Read(chunk, 0, Math.Max(1, toRead));
                if (read <= 0)
                {
                    break;
                }

                entryActualBytes += read;
                if (entryActualBytes > ResourceLimitPolicy.HardMaxByteArrayLength)
                {
                    throw new InvalidDataException(
                        $"ZIP entry '{normalized}' decompressed size exceeds CLR byte[] hard limit ({ResourceLimitPolicy.HardMaxByteArrayLength} bytes).");
                }

                if (!singleEntryApproved && entryActualBytes > _options.MaxSingleEntryUncompressedBytes)
                {
                    EnforceSingleEntrySoftLimit(normalized, compressedBytes, entryActualBytes);
                    singleEntryApproved = true;
                    effectiveSingleLimit = ResourceLimitPolicy.HardMaxByteArrayLength;
                }

                if (entryActualBytes > previouslyMeasured)
                {
                    long delta = entryActualBytes - previouslyMeasured;
                    if (delta > ResourceLimitPolicy.HardMaxStreamEntryBytes - _cumulativeActualDecompressedBytes)
                    {
                        throw new InvalidDataException(
                            $"Cumulative uncompressed size overflow reading ZIP entry '{normalized}'.");
                    }

                    long newTotal = _cumulativeActualDecompressedBytes + delta;
                    long effectiveTotalLimit = _totalUncompressedSoftLimitApproved
                        ? Math.Max(_options.MaxTotalUncompressedBytes, _approvedTotalUncompressedBytes)
                        : _options.MaxTotalUncompressedBytes;

                    if (!_totalActualSoftLimitApproved && newTotal > effectiveTotalLimit)
                    {
                        EnforceTotalUncompressedSoftLimit(normalized, newTotal);
                        _totalActualSoftLimitApproved = true;
                        _totalUncompressedSoftLimitApproved = true;
                        _approvedTotalUncompressedBytes = Math.Max(_approvedTotalUncompressedBytes, newTotal);
                    }

                    _cumulativeActualDecompressedBytes = newTotal;
                    _measuredEntryBytes[normalized] = entryActualBytes;
                    previouslyMeasured = entryActualBytes;
                }

                runningCrc = Crc32Helper.Update(runningCrc, chunk.AsSpan(0, read));
                ms.Write(chunk, 0, read);
            }

            // ZipArchive hands out damaged bytes without a word.
            if (Crc32Helper.Finalize(runningCrc) != expectedCrc32)
            {
                throw new InvalidDataException(EngineText.Of("diag.runtime.zip_entry_damaged", normalized));
            }

            if (ms.Length == 0)
            {
                return [];
            }

            if (ms.TryGetBuffer(out ArraySegment<byte> seg)
                && seg.Offset == 0
                && seg.Array is not null
                && seg.Count == seg.Array.Length)
            {
                return seg.Array;
            }

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null)
    {
        byte[] bytes = ReadAllBytes(virtualPath);
        if (overrideEncoding is not null)
        {
            return overrideEncoding.GetString(bytes);
        }

        return _encodingDetector.Decode(bytes, out _);
    }

    public IEnumerable<string> EnumerateFiles(
        string directoryVirtualPath = "",
        string searchPattern = "*",
        bool recursive = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string prefix = VfsPathNormalizer.Normalize(directoryVirtualPath);
        string prefixWithSlash = prefix.Length == 0 ? string.Empty : prefix + "/";

        foreach (string normalizedPath in _fileIndex.Keys.OrderBy(static k => k, VfsPathNormalizer.Comparer))
        {
            if (prefix.Length > 0 && !normalizedPath.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ReadOnlySpan<char> relativeToDir = prefix.Length == 0
                ? normalizedPath.AsSpan()
                : normalizedPath.AsSpan(prefixWithSlash.Length);

            if (!recursive && relativeToDir.Contains('/'))
            {
                continue;
            }

            ReadOnlySpan<char> fileName = VfsPathNormalizer.GetFileName(normalizedPath);
            if (searchPattern == "*" || FileSystemName.MatchesSimpleExpression(searchPattern, fileName, ignoreCase: true))
            {
                yield return normalizedPath;
            }
        }
    }

    private void BuildIndex()
    {
        int totalEntryCount = _archive.Entries.Count;
        ValidateEntryCount(totalEntryCount);

        long runningDeclaredTotal = 0;

        foreach (ZipArchiveEntry entry in _archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            bool isDirectoryEntry = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            string normalized = VfsPathNormalizer.Normalize(entry.FullName);
            if (normalized.Length == 0 || PhysicalDirectoryVfs.IsHostDataPath(normalized))
            {
                continue;
            }

            if (isDirectoryEntry)
            {
                AddDirectoryHierarchy(normalized);
                continue;
            }

            long declaredLength = entry.Length;
            if (declaredLength < 0 || declaredLength > ResourceLimitPolicy.HardMaxByteArrayLength)
            {
                throw new InvalidDataException(
                    $"ZIP entry '{normalized}' uncompressed size ({declaredLength}) is invalid or exceeds CLR byte[] hard limit ({ResourceLimitPolicy.HardMaxByteArrayLength} bytes).");
            }

            if (!_fileIndex.TryAdd(normalized, entry))
            {
                continue;
            }

            if (declaredLength > _options.MaxSingleEntryUncompressedBytes)
            {
                long compressedBytes = Math.Max(0L, entry.CompressedLength);
                EnforceSingleEntrySoftLimit(normalized, compressedBytes, declaredLength);
            }

            if (declaredLength > ResourceLimitPolicy.HardMaxStreamEntryBytes - runningDeclaredTotal)
            {
                throw new InvalidDataException(
                    $"Cumulative uncompressed size overflow at ZIP entry '{normalized}'.");
            }

            runningDeclaredTotal += declaredLength;

            string parent = VfsPathNormalizer.GetDirectoryName(normalized);
            if (parent.Length > 0)
            {
                AddDirectoryHierarchy(parent);
            }
        }

        if (runningDeclaredTotal > _options.MaxTotalUncompressedBytes)
        {
            EnforceTotalUncompressedSoftLimit(entryPath: null, runningDeclaredTotal);
            _totalUncompressedSoftLimitApproved = true;
            _approvedTotalUncompressedBytes = runningDeclaredTotal;
        }
    }

    private void ValidateEntryCount(int entryCount)
    {
        if (entryCount > ResourceLimitPolicy.HardMaxHepEntryCount)
        {
            throw new InvalidDataException(
                $"ZIP archive entry count ({entryCount}) exceeds hard maximum ({ResourceLimitPolicy.HardMaxHepEntryCount}).");
        }

        if (entryCount > _options.MaxEntryCount)
        {
            var context = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepEntryCount,
                PackagePath: RootDescription,
                EntryPath: null,
                PackageFingerprint: null,
                CompressedBytes: _archiveCompressedBytes,
                UncompressedBytes: 0L,
                CompressionRatio: 0.0,
                LimitBytesOrCount: _options.MaxEntryCount,
                ActualBytesOrCount: entryCount,
                UnitLabel: "entries");

            ResourceLimitPolicy.EnforceSoftLimit(
                context,
                _options.SoftLimitApprovalCallback,
                $"ZIP archive entry count ({entryCount}) exceeds MaxEntryCount ({_options.MaxEntryCount}).");
        }
    }

    private void EnforceSingleEntrySoftLimit(string normalized, long compressedBytes, long uncompressedBytes)
    {
        var context = new ResourceLimitPromptContext(
            Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
            PackagePath: RootDescription,
            EntryPath: normalized,
            PackageFingerprint: null,
            CompressedBytes: compressedBytes,
            UncompressedBytes: uncompressedBytes,
            CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(uncompressedBytes, compressedBytes),
            LimitBytesOrCount: _options.MaxSingleEntryUncompressedBytes,
            ActualBytesOrCount: uncompressedBytes,
            UnitLabel: "bytes");

        ResourceLimitPolicy.EnforceSoftLimit(
            context,
            _options.SoftLimitApprovalCallback,
            $"ZIP entry '{normalized}' uncompressed size ({uncompressedBytes}) exceeds MaxSingleEntryUncompressedBytes ({_options.MaxSingleEntryUncompressedBytes}).");

        _approvedSingleEntries.Add(normalized);
    }

    private void EnforceTotalUncompressedSoftLimit(string? entryPath, long totalUncompressedBytes)
    {
        var context = new ResourceLimitPromptContext(
            Kind: ResourceLimitKind.HepTotalUncompressedBytes,
            PackagePath: RootDescription,
            EntryPath: entryPath,
            PackageFingerprint: null,
            CompressedBytes: _archiveCompressedBytes,
            UncompressedBytes: totalUncompressedBytes,
            CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(totalUncompressedBytes, _archiveCompressedBytes),
            LimitBytesOrCount: _options.MaxTotalUncompressedBytes,
            ActualBytesOrCount: totalUncompressedBytes,
            UnitLabel: "bytes");

        ResourceLimitPolicy.EnforceSoftLimit(
            context,
            _options.SoftLimitApprovalCallback,
            $"ZIP cumulative uncompressed size ({totalUncompressedBytes}) exceeds MaxTotalUncompressedBytes ({_options.MaxTotalUncompressedBytes}).");
    }

    private static FileStream OpenZipFileStream(string zipPath, HepReadOptions? options)
    {
        ArgumentNullException.ThrowIfNull(zipPath);
        ValidateReadOptions(options ?? HepReadOptions.Default);
        return new FileStream(
            Path.GetFullPath(zipPath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
    }

    private static void ValidateReadOptions(HepReadOptions options)
    {
        if (options.MaxEntryCount < 0
            || options.MaxIndexBytes < 0
            || options.MaxManifestBytes < 0
            || options.MaxDictionaryBytes < 0
            || options.MaxSingleEntryUncompressedBytes < 0
            || options.MaxTotalUncompressedBytes < 0
            || options.MaxPathLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HepReadOptions limits must be non-negative (and MaxPathLength > 0).");
        }
    }

    private void AddDirectoryHierarchy(string normalizedDir)
    {
        string current = normalizedDir;
        while (current.Length > 0 && _directoryIndex.Add(current))
        {
            current = VfsPathNormalizer.GetDirectoryName(current);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _archive.Dispose();
    }
}
