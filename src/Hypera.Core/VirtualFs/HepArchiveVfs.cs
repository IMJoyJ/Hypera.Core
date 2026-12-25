using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using ZstdSharp;

namespace Hypera.VirtualFs;

/// <summary>
/// Read-only <see cref="IVirtualFileSystem"/> backed by a single-file Hypera Engine Package (<c>.hep</c>, magic <c>"HEPK"</c>),
/// supporting BOTH legacy v1 (Deflate) and v2 (Stored / Zstd / ZstdWithDict + Manifest JSON + CNSA 2.0 SHA-512 &amp; ML-DSA-87)
/// with overflow-safe bounds checks, non-overlap validation, strict path validation, and streaming bounded decompression.
/// </summary>
public sealed partial class HepArchiveVfs : IVirtualFileSystem
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly IEncodingDetector _encodingDetector;
    private readonly HepReadOptions _options;
    private readonly Dictionary<string, ArchiveEntryDescriptor> _entryIndex;
    private readonly HashSet<string> _directoryIndex;
    private readonly ConcurrentBag<Decompressor> _dictDecompressorPool = [];
    private readonly ConcurrentDictionary<string, byte> _approvedSingleEntries = new(VfsPathNormalizer.Comparer);
    private byte[]? _zstdDictionary;
    private byte[]? _rawHeaderV2Bytes;
    private string? _packageFingerprint;
    private ulong _approvedTotalUncompressedBytes;
    private bool _totalUncompressedSoftLimitApproved;
    private string[] _sortedPaths = [];
    private Dictionary<string, string[]> _directFilesByDir = new(VfsPathNormalizer.Comparer);
    private readonly object _syncLock = new();
    private bool _disposed;

    public HepArchiveVfs(
        string archivePath,
        IEncodingDetector? encodingDetector = null,
        HepReadOptions? options = null)
        : this(
            new FileStream(
                Path.GetFullPath(archivePath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read),
            Path.GetFullPath(archivePath),
            leaveOpen: false,
            encodingDetector: encodingDetector,
            options: options)
    {
    }

    public HepArchiveVfs(
        Stream stream,
        string rootDescription = "memory.hep",
        bool leaveOpen = false,
        IEncodingDetector? encodingDetector = null,
        HepReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek || !stream.CanRead)
        {
            throw new ArgumentException("HEP archive stream must support reading and seeking.", nameof(stream));
        }

        _stream = stream;
        _leaveOpen = leaveOpen;
        RootDescription = rootDescription;
        _encodingDetector = encodingDetector ?? EncodingDetector.Default;
        _options = options ?? HepReadOptions.Default;
        ValidateReadOptions(_options);

        _entryIndex = new Dictionary<string, ArchiveEntryDescriptor>(VfsPathNormalizer.Comparer);
        _directoryIndex = new HashSet<string>(VfsPathNormalizer.Comparer) { string.Empty };

        try
        {
            Header = ReadAndValidateArchive();
        }
        catch
        {
            if (!_leaveOpen)
            {
                _stream.Dispose();
            }

            throw;
        }
    }

    public string RootDescription { get; }

    public ushort FormatVersion { get; private set; }

    public ArchivePackageHeader Header { get; }

    public HepHeaderV2? HeaderV2 { get; private set; }

    public HepPackageManifest? Manifest { get; private set; }

    public HepTrailerV2? Trailer { get; private set; }

    public HepReadOptions ReadOptions => _options;

    /// <summary>
    /// Lowercase hexadecimal CNSA 2.0 trailer digest for <c>.hep</c> v2 archives, or <see langword="null"/> for v1.
    /// </summary>
    public string? PackageFingerprint => _packageFingerprint;

    public bool HasPrebuiltBytecode => FormatVersion == HepHeaderV2.CurrentVersion
        ? HeaderV2!.Value.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode)
        : Header.Flags.HasFlag(ArchivePackageFlags.IncludesPrebuiltBytecode);

    public bool HasZstdDictionary => _zstdDictionary is { Length: > 0 };

    public ulong DictionaryByteLength => HeaderV2?.DictByteLength ?? 0UL;

    public bool HasSignature => HeaderV2?.Flags.HasFlag(HepV2Flags.HasSignature) ?? false;

    public IReadOnlyCollection<ArchiveEntryDescriptor> Entries => _entryIndex.Values;

    public IReadOnlyCollection<string> Directories => _directoryIndex;

    public bool TryGetDescriptor(string virtualPath, out ArchiveEntryDescriptor descriptor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        return _entryIndex.TryGetValue(normalized, out descriptor);
    }

    public bool FileExists(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        return normalized.Length > 0 && _entryIndex.ContainsKey(normalized);
    }

    public bool DirectoryExists(string virtualPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        return _directoryIndex.Contains(normalized);
    }

    /// <summary>
    /// Streams <c>[0 .. TrailerOffset)</c> in O(1) memory and verifies the CNSA 2.0 digest recorded in
    /// <see cref="Trailer"/>. Returns <see langword="false"/> for v1 archives (which have no whole-archive trailer)
    /// or when the digest does not match.
    /// </summary>
    public bool VerifyIntegrityDigest()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (FormatVersion != HepHeaderV2.CurrentVersion || HeaderV2 is not { } h2 || Trailer is not { } trailer)
        {
            return false;
        }

        byte[] actualDigest;
        lock (_syncLock)
        {
            actualDigest = HepPackageWriter.ComputeStreamingHash(_stream, 0L, checked((long)h2.TrailerOffset), trailer.HashAlgorithm);
        }

        return CryptographicOperations.FixedTimeEquals(actualDigest, trailer.Digest);
    }

    /// <summary>
    /// Verifies BOTH the streaming CNSA 2.0 trailer digest AND the FIPS 204 ML-DSA-87 signature against
    /// <paramref name="trustedPublicKeyOrSpki"/>.
    /// </summary>
    public bool VerifySignature(ReadOnlySpan<byte> trustedPublicKeyOrSpki, HepPqcBackend? backend = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (FormatVersion != HepHeaderV2.CurrentVersion
            || HeaderV2 is not { } h2
            || Trailer is not { } trailer
            || _rawHeaderV2Bytes is null)
        {
            return false;
        }

        if (trailer.SignatureAlgorithm != HepSignatureAlgorithm.MlDsa87 || trailer.Signature is null)
        {
            return false;
        }

        if (!VerifyIntegrityDigest())
        {
            return false;
        }

        return HepPqcSigner.Verify(SigningTranscript(), trailer.Signature, trustedPublicKeyOrSpki, backend ?? _options.PqcBackend);
    }

    internal byte[] SigningTranscript() =>
        HepPqcSigner.BuildSigningTranscript(_rawHeaderV2Bytes, Trailer!.HashAlgorithm, Trailer.Digest);

    public Stream OpenRead(string virtualPath) =>
        OpenEntryStream(virtualPath, byteProgress: null, cancellationToken: default);

    /// <summary>
    /// Opens a forward-only streaming reader over an archive entry without materializing a full <c>byte[]</c>.
    /// Enforces declared uncompressed byte limits, probes +1 byte past EOF on compressed codecs to defeat
    /// decompression bombs, and verifies CRC-32 against the archive index before EOF completes.
    /// </summary>
    public BoundedCrcDecompressionStream OpenEntryStream(
        string virtualPath,
        Action<long, long>? byteProgress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        if (!_entryIndex.TryGetValue(normalized, out ArchiveEntryDescriptor desc))
        {
            throw new FileNotFoundException($"Virtual file not found in .hep archive: '{normalized}'.", normalized);
        }

        if (desc.UncompressedByteLength > (ulong)ResourceLimitPolicy.HardMaxStreamEntryBytes)
        {
            throw new InvalidDataException(
                $"Entry '{normalized}' uncompressed size ({desc.UncompressedByteLength}) exceeds maximum supported stream length.");
        }

        EnsureSingleEntrySoftLimitApproved(desc, normalized);
        return OpenEntryStreamCore(desc, normalized, byteProgress, cancellationToken);
    }

    public byte[] ReadAllBytes(string virtualPath) =>
        ReadAllBytes(virtualPath, byteProgress: null, cancellationToken: default);

    public byte[] ReadAllBytes(
        string virtualPath,
        Action<long, long>? byteProgress,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        string normalized = VfsPathNormalizer.Normalize(virtualPath);
        if (!_entryIndex.TryGetValue(normalized, out ArchiveEntryDescriptor desc))
        {
            throw new FileNotFoundException($"Virtual file not found in .hep archive: '{normalized}'.", normalized);
        }

        if (desc.UncompressedByteLength > (ulong)ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $"Entry '{normalized}' uncompressed size ({desc.UncompressedByteLength} bytes) exceeds CLR byte[] hard limit ({ResourceLimitPolicy.HardMaxByteArrayLength} bytes). Use OpenRead or OpenEntryStream for streaming access.");
        }

        EnsureSingleEntrySoftLimitApproved(desc, normalized);

        int uncompressedLen = (int)desc.UncompressedByteLength;
        if (desc.CompressionMethod == HepCompressionMethod.Stored)
        {
            long totalBytes = uncompressedLen;
            byteProgress?.Invoke(0L, totalBytes);
            byte[] storedResult = ReadStoredBounded(desc, uncompressedLen, normalized, byteProgress, cancellationToken, out uint actualCrc);
            if (actualCrc != desc.Crc32)
            {
                throw new InvalidDataException(
                    $"CRC32 mismatch reading '{normalized}' from .hep archive (expected 0x{desc.Crc32:X8}, got 0x{actualCrc:X8}).");
            }

            byteProgress?.Invoke(totalBytes, totalBytes);
            return storedResult;
        }

        using BoundedCrcDecompressionStream entryStream = OpenEntryStreamCore(desc, normalized, byteProgress, cancellationToken);
        if (uncompressedLen == 0)
        {
            entryStream.VerifyToEnd(cancellationToken);
            return [];
        }

        return DrainBoundedStreamToArray(entryStream, uncompressedLen, cancellationToken);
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

        if (!recursive)
        {
            if (!_directFilesByDir.TryGetValue(prefix, out string[]? directFiles) || directFiles.Length == 0)
            {
                yield break;
            }

            bool matchAll = searchPattern == "*";
            for (int i = 0; i < directFiles.Length; i++)
            {
                string normalizedPath = directFiles[i];
                if (matchAll || FileSystemName.MatchesSimpleExpression(searchPattern, VfsPathNormalizer.GetFileName(normalizedPath), ignoreCase: true))
                {
                    yield return normalizedPath;
                }
            }

            yield break;
        }

        string prefixWithSlash = prefix.Length == 0 ? string.Empty : prefix + "/";
        bool matchAllRec = searchPattern == "*";
        string[] all = _sortedPaths;

        int startIndex = 0;
        if (prefixWithSlash.Length > 0)
        {
            startIndex = Array.BinarySearch(all, prefixWithSlash, VfsPathNormalizer.Comparer);
            if (startIndex < 0)
            {
                startIndex = ~startIndex;
            }
        }

        for (int i = startIndex; i < all.Length; i++)
        {
            string normalizedPath = all[i];
            if (prefixWithSlash.Length > 0 && !normalizedPath.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (matchAllRec || FileSystemName.MatchesSimpleExpression(searchPattern, VfsPathNormalizer.GetFileName(normalizedPath), ignoreCase: true))
            {
                yield return normalizedPath;
            }
        }
    }

    private void BuildEnumerationCaches()
    {
        string[] sorted = new string[_entryIndex.Count];
        _entryIndex.Keys.CopyTo(sorted, 0);
        Array.Sort(sorted, VfsPathNormalizer.Comparer);
        _sortedPaths = sorted;

        var byDirLists = new Dictionary<string, List<string>>(VfsPathNormalizer.Comparer);
        for (int i = 0; i < sorted.Length; i++)
        {
            string path = sorted[i];
            string dir = VfsPathNormalizer.GetDirectoryName(path);
            if (!byDirLists.TryGetValue(dir, out List<string>? list))
            {
                list = [];
                byDirLists[dir] = list;
            }

            list.Add(path);
        }

        var directMap = new Dictionary<string, string[]>(byDirLists.Count, VfsPathNormalizer.Comparer);
        foreach (KeyValuePair<string, List<string>> kv in byDirLists)
        {
            directMap[kv.Key] = [.. kv.Value];
        }

        _directFilesByDir = directMap;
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
        while (_dictDecompressorPool.TryTake(out Decompressor? decompressor))
        {
            decompressor.Dispose();
        }

        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }
}
