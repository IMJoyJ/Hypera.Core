using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Hypera.VirtualFs;

/// <summary>
/// Writes single-file Hypera Engine Packages (<c>.hep</c>, magic <c>"HEPK"</c>).
/// Defaults to <c>.hep</c> v2 (80-byte header, Zstd + auto-trained game dictionary with net-gain gate,
/// media <see cref="HepCompressionMethod.Stored"/> policy, UTF-8 Manifest JSON, Zstd-compressed v2 index,
/// and CNSA 2.0 streaming SHA-512 + optional FIPS 204 ML-DSA-87 trailer), with optional v1 legacy mode.
/// </summary>
public static partial class HepPackageWriter
{
    public const string DefaultPrebuiltBytecodePath = "game.heb";

    private static readonly HashSet<string> PrecompressedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".webp", ".png", ".jpg", ".jpeg", ".gif",
        ".mp3", ".ogg", ".opus", ".m4a", ".aac", ".flac", ".mp4",
    };

    private static readonly HashSet<string> DictionaryEligibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csv", ".erd", ".als", ".xml", ".json", ".config",
        ".erb", ".erh", ".txt", ".ini", ".cfg", ".yaml", ".yml",
        ".html", ".htm", ".md", ".tsv", ".log",
    };

    /// <summary>
    /// Returns <see langword="true"/> when the file extension denotes already-compressed media
    /// that v2 stores uncompressed (<see cref="HepCompressionMethod.Stored"/>) to avoid futile compression
    /// and enable zero-decompression Range streaming.
    /// </summary>
    public static bool IsPrecompressedMediaExtension(string virtualPath)
    {
        string ext = VfsPathNormalizer.GetExtension(virtualPath);
        return ext.Length > 0 && PrecompressedMediaExtensions.Contains(ext);
    }

    /// <summary>
    /// Returns <see langword="true"/> when the file extension denotes text/structured data eligible
    /// for Zstd dictionary training and <see cref="HepCompressionMethod.ZstdWithDict"/> compression.
    /// </summary>
    public static bool IsDictionaryEligibleExtension(string virtualPath)
    {
        string ext = VfsPathNormalizer.GetExtension(virtualPath);
        return ext.Length > 0 && DictionaryEligibleExtensions.Contains(ext);
    }

    public static ArchivePackageHeader PackDirectory(
        string sourceDirectory,
        string outputHepPath,
        ReadOnlyMemory<byte>? prebuiltBytecode = null,
        string prebuiltBytecodeVirtualPath = DefaultPrebuiltBytecodePath,
        bool compress = true,
        Func<string, bool>? includeFileFilter = null,
        bool includeDotDirectories = false)
    {
        HepWriteOptions opts = new() { Compress = compress };
        HepHeaderV2 headerV2 = PackDirectoryV2(
            sourceDirectory,
            outputHepPath,
            opts,
            prebuiltBytecode,
            prebuiltBytecodeVirtualPath,
            includeFileFilter,
            includeDotDirectories);
        return headerV2.ToSummaryHeader();
    }

    public static HepHeaderV2 PackDirectoryV2(
        string sourceDirectory,
        string outputHepPath,
        HepWriteOptions? options = null,
        ReadOnlyMemory<byte>? prebuiltBytecode = null,
        string prebuiltBytecodeVirtualPath = DefaultPrebuiltBytecodePath,
        Func<string, bool>? includeFileFilter = null,
        bool includeDotDirectories = false,
        IReadOnlyList<(string VirtualPath, byte[] Data)>? extraEntries = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputHepPath);

        using var vfs = new PhysicalDirectoryVfs(sourceDirectory, includeDotDirectories: includeDotDirectories);
        bool hasPrebuiltBytecode = prebuiltBytecode is { IsEmpty: false };
        List<(string VirtualPath, byte[] Data)> entries = CollectVfsEntries(
            vfs,
            hasPrebuiltBytecode ? prebuiltBytecode : null,
            prebuiltBytecodeVirtualPath,
            includeFileFilter,
            includeDotDirectories);
        foreach ((string path, byte[] data) in extraEntries ?? [])
        {
            string added = VfsPathNormalizer.Normalize(path);
            entries.RemoveAll(e => VfsPathNormalizer.Comparer.Equals(e.VirtualPath, added));
            entries.Add((added, data));
        }

        return WriteAtomicallyToFile(
            outputHepPath,
            minExpectedBytes: HepHeaderV2.SizeInBytes + HepTrailerV2.FixedPrefixBytes,
            fs => PackEntriesV2(
                entries,
                fs,
                options,
                includesPrebuiltBytecode: hasPrebuiltBytecode,
                prebuiltBytecodeVirtualPath: prebuiltBytecodeVirtualPath));
    }

    public static HepHeaderV2 PackDirectoryV2(
        string sourceDirectory,
        string outputHepPath,
        HepWriteOptions? options,
        ReadOnlyMemory<byte>? prebuiltBytecode,
        string prebuiltBytecodeVirtualPath,
        Func<string, bool>? includeFileFilter,
        bool includeDotDirectories)
        => PackDirectoryV2(
            sourceDirectory,
            outputHepPath,
            options,
            prebuiltBytecode,
            prebuiltBytecodeVirtualPath,
            includeFileFilter,
            includeDotDirectories,
            extraEntries: null);

    public static ArchivePackageHeader PackVfs(
        IVirtualFileSystem sourceVfs,
        Stream outputStream,
        ReadOnlyMemory<byte>? prebuiltBytecode = null,
        string prebuiltBytecodeVirtualPath = DefaultPrebuiltBytecodePath,
        bool compress = true,
        Func<string, bool>? includeFileFilter = null,
        bool includeDotDirectories = false)
    {
        HepWriteOptions opts = new() { Compress = compress };
        HepHeaderV2 headerV2 = PackVfsV2(
            sourceVfs,
            outputStream,
            opts,
            prebuiltBytecode,
            prebuiltBytecodeVirtualPath,
            includeFileFilter,
            includeDotDirectories);
        return headerV2.ToSummaryHeader();
    }

    public static HepHeaderV2 PackVfsV2(
        IVirtualFileSystem sourceVfs,
        Stream outputStream,
        HepWriteOptions? options = null,
        ReadOnlyMemory<byte>? prebuiltBytecode = null,
        string prebuiltBytecodeVirtualPath = DefaultPrebuiltBytecodePath,
        Func<string, bool>? includeFileFilter = null,
        bool includeDotDirectories = false)
    {
        ArgumentNullException.ThrowIfNull(sourceVfs);
        ArgumentNullException.ThrowIfNull(outputStream);

        bool hasPrebuiltBytecode = prebuiltBytecode is { IsEmpty: false };
        List<(string VirtualPath, byte[] Data)> entries = CollectVfsEntries(
            sourceVfs,
            hasPrebuiltBytecode ? prebuiltBytecode : null,
            prebuiltBytecodeVirtualPath,
            includeFileFilter,
            includeDotDirectories);

        return PackEntriesV2(
            entries,
            outputStream,
            options,
            includesPrebuiltBytecode: hasPrebuiltBytecode,
            prebuiltBytecodeVirtualPath: prebuiltBytecodeVirtualPath);
    }

    public static ArchivePackageHeader PackEntries(
        IEnumerable<(string VirtualPath, byte[] Data)> entries,
        Stream outputStream,
        bool compress = true,
        bool includesPrebuiltBytecode = false)
    {
        HepWriteOptions opts = new() { Compress = compress };
        HepHeaderV2 headerV2 = PackEntriesV2(
            entries,
            outputStream,
            opts,
            includesPrebuiltBytecode: includesPrebuiltBytecode);
        return headerV2.ToSummaryHeader();
    }

    /// <summary>
    /// Packs entries according to <paramref name="options"/> (v2 by default, or legacy v1 when
    /// <see cref="HepWriteOptions.FormatVersion"/> is <c>1</c>).
    /// </summary>
    public static ArchivePackageHeader PackEntries(
        IEnumerable<(string VirtualPath, byte[] Data)> entries,
        Stream outputStream,
        HepWriteOptions? options,
        bool includesPrebuiltBytecode = false,
        string prebuiltBytecodeVirtualPath = DefaultPrebuiltBytecodePath)
    {
        HepWriteOptions effective = options ?? HepWriteOptions.Default;
        if (effective.FormatVersion == ArchivePackageHeader.CurrentVersion)
        {
            return PackEntriesV1(entries, outputStream, effective.Compress, includesPrebuiltBytecode);
        }

        if (effective.FormatVersion == HepHeaderV2.CurrentVersion)
        {
            return PackEntriesV2(entries, outputStream, effective, includesPrebuiltBytecode, prebuiltBytecodeVirtualPath)
                .ToSummaryHeader();
        }

        throw new NotSupportedException($"Unsupported .hep format version: {effective.FormatVersion}.");
    }

    /// <summary>
    /// Writes a legacy <c>.hep</c> v1 archive (32-byte header, Deflate compression) for backward-compatibility tests.
    /// </summary>
    public static ArchivePackageHeader PackEntriesV1(
        IEnumerable<(string VirtualPath, byte[] Data)> entries,
        Stream outputStream,
        bool compress = true,
        bool includesPrebuiltBytecode = false)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(outputStream);
        if (!outputStream.CanSeek || !outputStream.CanWrite)
        {
            throw new ArgumentException("Output stream must support seeking and writing.", nameof(outputStream));
        }

        List<NormalizedEntry> prepared = PrepareAndValidateEntries(entries);

        long startPosition = outputStream.Position;
        Span<byte> headerBuffer = stackalloc byte[ArchivePackageHeader.SizeInBytes];
        headerBuffer.Clear();
        outputStream.Write(headerBuffer);

        var descriptors = new List<ArchiveEntryDescriptor>(prepared.Count);
        bool anyCompressed = false;

        foreach (NormalizedEntry item in prepared)
        {
            byte[] uncompressed = item.Data;
            uint crc32 = Crc32Helper.Compute(uncompressed);
            ulong payloadOffset = (ulong)(outputStream.Position - startPosition);

            byte[] payloadToWrite = uncompressed;
            bool entryCompressed = false;
            HepCompressionMethod method = HepCompressionMethod.Stored;

            if (!item.IsDirectoryMarker && compress && uncompressed.Length > 0)
            {
                byte[] compressed = DeflateCompress(uncompressed);
                if (compressed.Length < uncompressed.Length)
                {
                    payloadToWrite = compressed;
                    entryCompressed = true;
                    method = HepCompressionMethod.Deflate;
                    anyCompressed = true;
                }
            }

            if (payloadToWrite.Length > 0)
            {
                outputStream.Write(payloadToWrite, 0, payloadToWrite.Length);
            }

            descriptors.Add(new ArchiveEntryDescriptor(
                NormalizedPath: item.StoredPath,
                PayloadOffset: payloadOffset,
                StoredByteLength: (ulong)payloadToWrite.Length,
                UncompressedByteLength: (ulong)uncompressed.Length,
                Crc32: crc32,
                IsCompressed: entryCompressed,
                CompressionMethod: method,
                EntryFlags: item.IsDirectoryMarker ? HepEntryFlags.DirectoryMarker : HepEntryFlags.None));
        }

        ulong indexOffset = (ulong)(outputStream.Position - startPosition);
        WriteIndexTableV1(outputStream, descriptors);
        ulong indexByteLength = (ulong)(outputStream.Position - startPosition) - indexOffset;

        ArchivePackageFlags flags = ArchivePackageFlags.None;
        if (anyCompressed)
        {
            flags |= ArchivePackageFlags.DeflateCompressed;
        }

        if (includesPrebuiltBytecode)
        {
            flags |= ArchivePackageFlags.IncludesPrebuiltBytecode;
        }

        ArchivePackageHeader header = ArchivePackageHeader.Create(
            entryCount: checked((uint)descriptors.Count),
            indexOffset: indexOffset,
            indexByteLength: indexByteLength,
            flags: flags);

        long endPosition = outputStream.Position;
        outputStream.Position = startPosition;
        header.WriteTo(headerBuffer);
        outputStream.Write(headerBuffer);
        outputStream.Position = endPosition;
        outputStream.Flush();

        return header;
    }

    /// <summary>
    /// Returns <see langword="true"/> when any directory segment (excluding the final file name segment)
    /// of <paramref name="path"/> begins with <c>'.'</c> (for example <c>.git/HEAD</c> or <c>sub/.vscode/settings.json</c>).
    /// Root-level dot-files such as <c>.gitignore</c> return <see langword="false"/>.
    /// </summary>
    public static bool HasDotDirectorySegment(ReadOnlySpan<char> path)
    {
        int segmentStart = 0;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c is '/' or '\\')
            {
                if (IsDotSegment(path.Slice(segmentStart, i - segmentStart)))
                {
                    return true;
                }

                segmentStart = i + 1;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when any segment (including the leaf segment) of a directory path
    /// begins with <c>'.'</c> (for example <c>.git</c>, <c>.vscode</c>, or <c>sub/.hg</c>).
    /// </summary>
    public static bool IsDotDirectoryPath(ReadOnlySpan<char> directoryPath)
    {
        int segmentStart = 0;
        for (int i = 0; i < directoryPath.Length; i++)
        {
            char c = directoryPath[i];
            if (c is '/' or '\\')
            {
                if (IsDotSegment(directoryPath.Slice(segmentStart, i - segmentStart)))
                {
                    return true;
                }

                segmentStart = i + 1;
            }
        }

        return segmentStart < directoryPath.Length && IsDotSegment(directoryPath[segmentStart..]);
    }

    /// <summary>
    /// The one answer to "did the author exclude this path?": the predicate is <see langword="false"/> for exactly
    /// what <paramref name="excludes"/> names, whatever the path looks like. A name stands for the file or the folder
    /// of that name and everything in it; with a trailing slash it stands for the folder only.
    /// </summary>
    public static Func<string, bool> CreateExclusionFilter(IEnumerable<string>? excludes)
    {
        var excludedPrefixes = new List<string>();
        var excludedExact = new HashSet<string>(VfsPathNormalizer.Comparer);
        foreach (string raw in excludes ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            bool dirPrefix = raw.EndsWith('/') || raw.EndsWith('\\');
            string norm = VfsPathNormalizer.Normalize(raw);
            if (norm.Length == 0)
            {
                continue;
            }

            if (!dirPrefix)
            {
                excludedExact.Add(norm);
            }

            excludedPrefixes.Add(norm + "/");
        }

        return normalizedPath => !excludedExact.Contains(normalizedPath)
            && !excludedPrefixes.Exists(p => normalizedPath.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates an inclusion predicate for compiled standalone <c>.hep</c> distributions:
    /// strips raw <c>ERB/</c> / <c>ERH/</c> script sources (already compiled into <c>game.heb</c>) and everything
    /// else in those folders but the <see cref="SourceFolderFiles.DataExtensions"/>,
    /// runtime save folders (<c>sav/</c>, <c>*.sav</c>), host binaries (<c>*.exe</c>, <c>*.dll</c>, <c>*.pdb</c>),
    /// dot-prefixed directories (<c>.git/</c>, <c>.hg/</c>, <c>.svn/</c>, <c>.vscode/</c>, etc. unless
    /// <paramref name="includeDotDirectories"/> is <see langword="true"/>), and any caller-specified excluded
    /// path prefixes or file names.
    /// </summary>
    public static Func<string, bool> CreateCompiledDistributionFilter(
        IEnumerable<string>? extraExcludePrefixes = null,
        bool includeDotDirectories = false)
    {
        Func<string, bool> kept = CreateExclusionFilter(extraExcludePrefixes);
        return normalizedPath =>
        {
            if (!includeDotDirectories && HasDotDirectorySegment(normalizedPath))
            {
                return false;
            }

            if ((SourceFolderFiles.IsInSourceFolder(normalizedPath) && !SourceFolderFiles.IsDataFile(normalizedPath)) ||
                normalizedPath.StartsWith("sav/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string ext = VfsPathNormalizer.GetExtension(normalizedPath);
            if (ext.Equals(".erb", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".erh", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".sav", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".so", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".hep", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return kept(normalizedPath);
        };
    }

    private readonly record struct NormalizedEntry(string NormalizedPath, string StoredPath, bool IsDirectoryMarker, byte[] Data);

    private static List<NormalizedEntry> PrepareAndValidateEntries(IEnumerable<(string VirtualPath, byte[] Data)> entries)
    {
        var result = new List<NormalizedEntry>();
        var seenFilePaths = new HashSet<string>(VfsPathNormalizer.Comparer);
        var seenDirPaths = new HashSet<string>(VfsPathNormalizer.Comparer);
        var impliedDirs = new HashSet<string>(VfsPathNormalizer.Comparer);

        foreach ((string rawPath, byte[] rawData) in entries)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new ArgumentException($"Invalid empty virtual path: '{rawPath}'.", nameof(entries));
            }

            bool isDirectoryMarker = rawPath.EndsWith('/') || rawPath.EndsWith('\\');
            string normalized = VfsPathNormalizer.Normalize(rawPath);
            if (normalized.Length == 0)
            {
                throw new ArgumentException($"Invalid empty virtual path: '{rawPath}'.", nameof(entries));
            }

            string storedPath = isDirectoryMarker ? normalized + "/" : normalized;
            VfsPathNormalizer.ValidateStrictArchivePath(storedPath, out _);

            if (isDirectoryMarker)
            {
                if (!seenDirPaths.Add(normalized))
                {
                    throw new InvalidOperationException($"Duplicate virtual directory marker in .hep archive: '{storedPath}'.");
                }

                AddAncestors(impliedDirs, normalized);
                result.Add(new NormalizedEntry(normalized, storedPath, IsDirectoryMarker: true, Data: []));
            }
            else
            {
                if (!seenFilePaths.Add(normalized))
                {
                    throw new InvalidOperationException($"Duplicate virtual entry path in .hep archive: '{storedPath}'.");
                }

                AddAncestors(impliedDirs, VfsPathNormalizer.GetDirectoryName(normalized));
                result.Add(new NormalizedEntry(normalized, storedPath, IsDirectoryMarker: false, Data: rawData ?? []));
            }
        }

        foreach (string filePath in seenFilePaths)
        {
            if (seenDirPaths.Contains(filePath) || impliedDirs.Contains(filePath))
            {
                throw new InvalidOperationException($"File/directory path collision in .hep archive: '{filePath}'.");
            }
        }

        result.Sort(static (a, b) => VfsPathNormalizer.Comparer.Compare(a.StoredPath, b.StoredPath));
        return result;
    }

    private static void AddAncestors(HashSet<string> dirs, string dir)
    {
        string current = dir;
        while (current.Length > 0 && dirs.Add(current))
        {
            current = VfsPathNormalizer.GetDirectoryName(current);
        }
    }

    private static List<(string VirtualPath, byte[] Data)> CollectVfsEntries(
        IVirtualFileSystem sourceVfs,
        ReadOnlyMemory<byte>? prebuiltBytecode,
        string prebuiltBytecodeVirtualPath,
        Func<string, bool>? includeFileFilter,
        bool includeDotDirectories)
    {
        var entries = new List<(string VirtualPath, byte[] Data)>();
        var seen = new HashSet<string>(VfsPathNormalizer.Comparer);

        string normalizedBytecodePath = VfsPathNormalizer.Normalize(prebuiltBytecodeVirtualPath);
        if (prebuiltBytecode is { IsEmpty: false } bytecode)
        {
            if (normalizedBytecodePath.Length == 0)
            {
                throw new ArgumentException("Prebuilt bytecode virtual path cannot be empty.", nameof(prebuiltBytecodeVirtualPath));
            }

            entries.Add((normalizedBytecodePath, bytecode.ToArray()));
            seen.Add(normalizedBytecodePath);
        }

        var coveredDirs = new HashSet<string>(VfsPathNormalizer.Comparer) { string.Empty };

        static void MarkAncestors(HashSet<string> dirs, string filePath)
        {
            string current = VfsPathNormalizer.GetDirectoryName(filePath);
            while (current.Length > 0 && dirs.Add(current))
            {
                current = VfsPathNormalizer.GetDirectoryName(current);
            }
        }

        foreach (string path in sourceVfs.EnumerateFiles(string.Empty, "*", recursive: true))
        {
            string normalized = VfsPathNormalizer.Normalize(path);
            if (normalized.Length == 0)
            {
                continue;
            }

            if ((!includeDotDirectories && HasDotDirectorySegment(normalized)) || PhysicalDirectoryVfs.IsHostDataPath(normalized))
            {
                continue;
            }

            if (includeFileFilter is not null && !includeFileFilter(normalized))
            {
                continue;
            }

            if (!seen.Add(normalized))
            {
                continue;
            }

            entries.Add((normalized, sourceVfs.ReadAllBytes(normalized)));
            MarkAncestors(coveredDirs, normalized);
        }

        var preservedDirs = new HashSet<string>(VfsPathNormalizer.Comparer);
        CollectDirectories(sourceVfs, preservedDirs);
        if (preservedDirs.Count > 0)
        {
            foreach (string rawDir in preservedDirs.OrderBy(static d => d, VfsPathNormalizer.Comparer))
            {
                string normDir = VfsPathNormalizer.Normalize(rawDir);
                if (normDir.Length == 0 || coveredDirs.Contains(normDir))
                {
                    continue;
                }

                if ((!includeDotDirectories && IsDotDirectoryPath(normDir)) || PhysicalDirectoryVfs.IsHostDataPath(normDir))
                {
                    continue;
                }

                if (includeFileFilter is not null && !includeFileFilter(normDir + "/__dir__"))
                {
                    continue;
                }

                string dirMarker = normDir + "/";
                if (seen.Add(dirMarker))
                {
                    entries.Add((dirMarker, []));
                }
            }
        }

        return entries;
    }

    private static bool IsDotSegment(ReadOnlySpan<char> segment)
    {
        if (segment.Length == 0 || segment[0] != '.')
        {
            return false;
        }

        return !(segment.Length == 1 || (segment.Length == 2 && segment[1] == '.'));
    }

    private static void CollectDirectories(IVirtualFileSystem vfs, HashSet<string> target)
    {
        switch (vfs)
        {
            case PhysicalDirectoryVfs physVfs:
                foreach (string d in physVfs.Directories)
                {
                    target.Add(d);
                }
                break;

            case HepArchiveVfs hepVfs:
                foreach (string d in hepVfs.Directories)
                {
                    target.Add(d);
                }
                break;

            case OverlayVirtualFileSystem overlayVfs:
                CollectDirectories(overlayVfs.Upper, target);
                CollectDirectories(overlayVfs.Lower, target);
                break;
        }
    }

    private static byte[] DeflateCompress(byte[] uncompressed)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(uncompressed, 0, uncompressed.Length);
        }

        return ms.ToArray();
    }

    private static void WriteIndexTableV1(Stream stream, IReadOnlyList<ArchiveEntryDescriptor> descriptors)
    {
        Span<byte> fixedFields = stackalloc byte[29]; // 8+8+8+4+1
        Span<byte> lengthPrefix = stackalloc byte[4];

        foreach (ArchiveEntryDescriptor desc in descriptors)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(desc.NormalizedPath);
            BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, pathBytes.Length);
            stream.Write(lengthPrefix);
            stream.Write(pathBytes, 0, pathBytes.Length);

            BinaryPrimitives.WriteUInt64LittleEndian(fixedFields[0..8], desc.PayloadOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedFields[8..16], desc.StoredByteLength);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedFields[16..24], desc.UncompressedByteLength);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedFields[24..28], desc.Crc32);
            fixedFields[28] = desc.IsCompressed ? (byte)1 : (byte)0;
            stream.Write(fixedFields);
        }
    }

    private static T WriteAtomicallyToFile<T>(string outputHepPath, long minExpectedBytes, Func<FileStream, T> writeAction)
    {
        string fullOutputPath = Path.GetFullPath(outputHepPath);
        string? outDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        string tempPath = $"{fullOutputPath}.tmp.{Guid.NewGuid():N}";
        bool moved = false;
        try
        {
            T result;
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                result = writeAction(fs);
                fs.Flush(flushToDisk: true);

                if (fs.Length < minExpectedBytes)
                {
                    throw new InvalidDataException(
                        $"Generated .hep archive is unexpectedly truncated ({fs.Length} bytes; expected at least {minExpectedBytes} bytes).");
                }

                fs.Position = 0;
                Span<byte> magicProbe = stackalloc byte[4];
                fs.ReadExactly(magicProbe);
                if (BinaryPrimitives.ReadUInt32LittleEndian(magicProbe) != ArchivePackageHeader.ExpectedMagic)
                {
                    throw new InvalidDataException("Generated .hep archive failed magic header validation before atomic replace.");
                }
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
            moved = true;
            return result;
        }
        finally
        {
            if (!moved)
            {
                TryDeleteTempFile(tempPath);
            }
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup so the original packaging failure is never masked.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup so the original packaging failure is never masked.
        }
    }
}
