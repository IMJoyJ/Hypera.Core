using System.Buffers.Binary;
using System.Text;

namespace Hypera.VirtualFs;

public sealed partial class HepArchiveVfs
{
    internal static bool TryValidateRange(ulong offset, ulong length, ulong totalLength, out long checkedOffset, out long checkedLength)
    {
        checkedOffset = 0;
        checkedLength = 0;
        if (offset > totalLength || length > totalLength - offset)
        {
            return false;
        }

        if (offset > long.MaxValue || length > long.MaxValue)
        {
            return false;
        }

        checkedOffset = (long)offset;
        checkedLength = (long)length;
        return true;
    }

    private ArchivePackageHeader ReadAndValidateArchive()
    {
        long streamLenLong = _stream.Length;
        if (streamLenLong < 6)
        {
            throw new InvalidDataException("Stream is too short to contain a valid .hep header.");
        }

        ulong streamLen = (ulong)streamLenLong;
        _stream.Position = 0;
        Span<byte> probe = stackalloc byte[6];
        _stream.ReadExactly(probe);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(probe[0..4]);
        if (magic != ArchivePackageHeader.ExpectedMagic)
        {
            throw new InvalidDataException($"Invalid .hep archive magic: 0x{magic:X8}.");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(probe[4..6]);
        return version switch
        {
            ArchivePackageHeader.CurrentVersion => ReadV1Archive(streamLen),
            HepHeaderV2.CurrentVersion => ReadV2Archive(streamLen),
            _ => throw new InvalidDataException($"Unsupported .hep archive version: {version}."),
        };
    }

    private ArchivePackageHeader ReadV1Archive(ulong streamLen)
    {
        if (_options.RequireSignature)
        {
            throw new InvalidDataException(".hep v1 archives do not support CNSA 2.0 / ML-DSA-87 signatures.");
        }

        if (streamLen < ArchivePackageHeader.SizeInBytes)
        {
            throw new InvalidDataException("Stream is too short to contain a valid .hep v1 header.");
        }

        _stream.Position = 0;
        Span<byte> headerBytes = stackalloc byte[ArchivePackageHeader.SizeInBytes];
        _stream.ReadExactly(headerBytes);
        if (!ArchivePackageHeader.TryRead(headerBytes, out ArchivePackageHeader header))
        {
            throw new InvalidDataException("Invalid .hep v1 archive header.");
        }

        FormatVersion = ArchivePackageHeader.CurrentVersion;

        if (header.IndexOffset < ArchivePackageHeader.SizeInBytes
            || !TryValidateRange(header.IndexOffset, header.IndexByteLength, streamLen, out long indexOffsetLong, out long indexLenLong))
        {
            throw new InvalidDataException(".hep v1 archive index table bounds are invalid or out of range.");
        }

        // Each v1 index entry requires at least 4B path length + 1B path + 29B fixed fields = 34 bytes.
        const ulong MinV1IndexEntryBytes = 34UL;
        if ((ulong)header.EntryCount > header.IndexByteLength / MinV1IndexEntryBytes)
        {
            throw new InvalidDataException(
                $"Truncated or malformed .hep v1 index table: declared EntryCount ({header.EntryCount}) exceeds IndexByteLength ({header.IndexByteLength}).");
        }

        ValidateEntryCount(header.EntryCount, streamLen);

        if (indexLenLong > _options.MaxIndexBytes || indexLenLong > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $".hep v1 index size ({indexLenLong} bytes) exceeds MaxIndexBytes ({_options.MaxIndexBytes}).");
        }

        byte[] indexBytes = new byte[(int)indexLenLong];
        if (indexBytes.Length > 0)
        {
            _stream.Position = indexOffsetLong;
            _stream.ReadExactly(indexBytes);
        }

        var usedRanges = new List<(ulong Start, ulong End, string Label)>(Math.Min((int)header.EntryCount, 65_536) + 2)
        {
            (0UL, ArchivePackageHeader.SizeInBytes, "Header"),
        };
        if (header.IndexByteLength > 0)
        {
            usedRanges.Add((header.IndexOffset, header.IndexOffset + header.IndexByteLength, "Index"));
        }

        ParseIndexTableV1(indexBytes, header.EntryCount, streamLen, usedRanges);
        ValidateNonOverlappingRanges(usedRanges);
        ValidateNoFileDirectoryCollisions();
        BuildEnumerationCaches();
        return header;
    }

    private ArchivePackageHeader ReadV2Archive(ulong streamLen)
    {
        if (streamLen < HepHeaderV2.SizeInBytes + HepTrailerV2.FixedPrefixBytes)
        {
            throw new InvalidDataException("Stream is too short to contain a valid .hep v2 header and trailer.");
        }

        _stream.Position = 0;
        byte[] headerBytes = new byte[HepHeaderV2.SizeInBytes];
        _stream.ReadExactly(headerBytes);
        if (!HepHeaderV2.TryRead(headerBytes, out HepHeaderV2 header))
        {
            throw new InvalidDataException("Invalid .hep v2 archive header (magic, version, or header size mismatch).");
        }

        FormatVersion = HepHeaderV2.CurrentVersion;
        HeaderV2 = header;
        _rawHeaderV2Bytes = headerBytes;

        // Validate & read Trailer first so PackageFingerprint is available for any soft-limit prompt context
        // and all other sections are strictly bounded within [HeaderSize .. TrailerOffset).
        if (header.TrailerOffset < HepHeaderV2.SizeInBytes || header.TrailerOffset >= streamLen)
        {
            throw new InvalidDataException(".hep v2 TrailerOffset is out of range.");
        }

        ulong trailerByteLen = streamLen - header.TrailerOffset;
        if (trailerByteLen < HepTrailerV2.FixedPrefixBytes
            || trailerByteLen > HepTrailerV2.FixedPrefixBytes + 64 + 2 + HepTrailerV2.MaxKeyIdBytes + 4 + HepTrailerV2.MaxSignatureBytes)
        {
            throw new InvalidDataException($".hep v2 trailer length ({trailerByteLen} bytes) is invalid.");
        }

        byte[] trailerBytes = new byte[(int)trailerByteLen];
        _stream.Position = checked((long)header.TrailerOffset);
        _stream.ReadExactly(trailerBytes);
        HepTrailerV2 trailer = HepTrailerV2.ReadFrom(trailerBytes);
        Trailer = trailer;
        _packageFingerprint = Convert.ToHexStringLower(trailer.Digest);

        bool headerSaysSigned = header.Flags.HasFlag(HepV2Flags.HasSignature);
        bool trailerIsSigned = trailer.SignatureAlgorithm != HepSignatureAlgorithm.None;
        if (headerSaysSigned != trailerIsSigned)
        {
            throw new InvalidDataException(".hep v2 header HasSignature flag does not match trailer SignatureAlgorithm.");
        }

        if (_options.RequireSignature && !trailerIsSigned)
        {
            throw new InvalidDataException(".hep v2 archive is unsigned, but ReadOptions.RequireSignature is enabled.");
        }

        // Validate Index table structural bounds before evaluating soft resource limits so corrupt headers
        // always fail with a hard InvalidDataException and never invoke SoftLimitApprovalCallback.
        ulong dataRegionEnd = header.TrailerOffset;
        if (header.IndexOffset < HepHeaderV2.SizeInBytes
            || !TryValidateRange(header.IndexOffset, header.IndexByteLength, dataRegionEnd, out long indexOffsetLong, out long indexLenLong))
        {
            throw new InvalidDataException(".hep v2 index table bounds are invalid or exceed TrailerOffset.");
        }

        if (!header.Flags.HasFlag(HepV2Flags.IndexCompressed))
        {
            const ulong MinV2IndexEntryBytes = 35UL; // 4B pathLen + 1B path + 30B fixed fields
            if ((ulong)header.EntryCount > header.IndexByteLength / MinV2IndexEntryBytes)
            {
                throw new InvalidDataException(
                    $"Truncated or malformed .hep v2 index table: declared EntryCount ({header.EntryCount}) exceeds IndexByteLength ({header.IndexByteLength}).");
            }
        }

        ValidateEntryCount(header.EntryCount, header.TrailerOffset);

        if (header.TotalUncompressedBytes > (ulong)ResourceLimitPolicy.HardMaxStreamEntryBytes)
        {
            throw new InvalidDataException(
                $".hep v2 declared TotalUncompressedBytes ({header.TotalUncompressedBytes}) exceeds supported hard limit.");
        }

        if (header.TotalUncompressedBytes > (ulong)_options.MaxTotalUncompressedBytes)
        {
            long compressedTotal = (long)Math.Min(header.TrailerOffset, (ulong)long.MaxValue);
            long declaredTotal = (long)header.TotalUncompressedBytes;
            var context = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepTotalUncompressedBytes,
                PackagePath: RootDescription,
                EntryPath: null,
                PackageFingerprint: _packageFingerprint,
                CompressedBytes: compressedTotal,
                UncompressedBytes: declaredTotal,
                CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(declaredTotal, compressedTotal),
                LimitBytesOrCount: _options.MaxTotalUncompressedBytes,
                ActualBytesOrCount: declaredTotal,
                UnitLabel: "bytes");

            ResourceLimitPolicy.EnforceSoftLimit(
                context,
                _options.SoftLimitApprovalCallback,
                $".hep v2 declared TotalUncompressedBytes ({header.TotalUncompressedBytes}) exceeds MaxTotalUncompressedBytes ({_options.MaxTotalUncompressedBytes}).");

            _approvedTotalUncompressedBytes = header.TotalUncompressedBytes;
        }

        var usedRanges = new List<(ulong Start, ulong End, string Label)>(Math.Min((int)header.EntryCount, 65_536) + 5)
        {
            (0UL, HepHeaderV2.SizeInBytes, "Header"),
            (header.TrailerOffset, streamLen, "Trailer"),
        };

        // Validate & load optional Zstd dictionary.
        bool hasDictFlag = header.Flags.HasFlag(HepV2Flags.HasZstdDictionary);
        if (hasDictFlag)
        {
            if (header.DictByteLength == 0
                || header.DictOffset < HepHeaderV2.SizeInBytes
                || !TryValidateRange(header.DictOffset, header.DictByteLength, dataRegionEnd, out long dictOffsetLong, out long dictLenLong))
            {
                throw new InvalidDataException(".hep v2 Zstd dictionary section bounds are invalid.");
            }

            if (dictLenLong > _options.MaxDictionaryBytes || dictLenLong > ResourceLimitPolicy.HardMaxByteArrayLength)
            {
                throw new InvalidDataException(
                    $".hep v2 Zstd dictionary size ({dictLenLong} bytes) exceeds MaxDictionaryBytes ({_options.MaxDictionaryBytes}).");
            }

            _zstdDictionary = new byte[(int)dictLenLong];
            _stream.Position = dictOffsetLong;
            _stream.ReadExactly(_zstdDictionary);
            usedRanges.Add((header.DictOffset, header.DictOffset + header.DictByteLength, "Dictionary"));
        }
        else if (header.DictOffset != 0 || header.DictByteLength != 0)
        {
            throw new InvalidDataException(".hep v2 header specifies non-zero dictionary bounds without HasZstdDictionary flag.");
        }

        // Validate & load optional Manifest JSON.
        bool hasManifestFlag = header.Flags.HasFlag(HepV2Flags.HasManifest);
        if (hasManifestFlag)
        {
            if (header.ManifestByteLength == 0
                || header.ManifestOffset < HepHeaderV2.SizeInBytes
                || !TryValidateRange(header.ManifestOffset, header.ManifestByteLength, dataRegionEnd, out long manifestOffsetLong, out long manifestLenLong))
            {
                throw new InvalidDataException(".hep v2 Manifest section bounds are invalid.");
            }

            if (manifestLenLong > _options.MaxManifestBytes || manifestLenLong > ResourceLimitPolicy.HardMaxByteArrayLength)
            {
                throw new InvalidDataException(
                    $".hep v2 Manifest size ({manifestLenLong} bytes) exceeds MaxManifestBytes ({_options.MaxManifestBytes}).");
            }

            byte[] manifestBytes = new byte[(int)manifestLenLong];
            _stream.Position = manifestOffsetLong;
            _stream.ReadExactly(manifestBytes);
            Manifest = HepPackageManifest.FromUtf8JsonBytes(manifestBytes);
            usedRanges.Add((header.ManifestOffset, header.ManifestOffset + header.ManifestByteLength, "Manifest"));
        }
        else if (header.ManifestOffset != 0 || header.ManifestByteLength != 0)
        {
            throw new InvalidDataException(".hep v2 header specifies non-zero manifest bounds without HasManifest flag.");
        }

        // Validate & load Index Table (bounds already verified above; streaming bounded Zstd decompression if IndexCompressed).
        if (indexLenLong > _options.MaxIndexBytes || indexLenLong > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $".hep v2 stored index size ({indexLenLong} bytes) exceeds MaxIndexBytes ({_options.MaxIndexBytes}).");
        }

        if (header.IndexByteLength > 0)
        {
            usedRanges.Add((header.IndexOffset, header.IndexOffset + header.IndexByteLength, "Index"));
        }

        byte[] storedIndexBytes = new byte[(int)indexLenLong];
        if (storedIndexBytes.Length > 0)
        {
            _stream.Position = indexOffsetLong;
            _stream.ReadExactly(storedIndexBytes);
        }

        byte[] rawIndexBytes;
        if (header.Flags.HasFlag(HepV2Flags.IndexCompressed))
        {
            rawIndexBytes = DecompressBoundedIndexZstd(storedIndexBytes, _options.MaxIndexBytes);
        }
        else
        {
            rawIndexBytes = storedIndexBytes;
        }

        ulong computedTotalUncompressed = ParseIndexTableV2(rawIndexBytes, header.EntryCount, dataRegionEnd, hasDictFlag, usedRanges);
        if (computedTotalUncompressed != header.TotalUncompressedBytes)
        {
            throw new InvalidDataException(
                $".hep v2 TotalUncompressedBytes mismatch: header={header.TotalUncompressedBytes}, indexSum={computedTotalUncompressed}.");
        }

        ValidateNonOverlappingRanges(usedRanges);
        ValidateNoFileDirectoryCollisions();
        BuildEnumerationCaches();

        // Optional on-open integrity & signature verification.
        bool mustVerifyIntegrity = _options.VerifyIntegrityOnOpen || _options.RequireSignature;
        if (mustVerifyIntegrity && !VerifyIntegrityDigest())
        {
            throw new InvalidDataException(".hep v2 CNSA 2.0 integrity digest verification failed (archive is corrupted or tampered).");
        }

        if (_options.RequireSignature || (_options.VerifyIntegrityOnOpen && _options.TrustedPublicKey.HasValue && trailerIsSigned))
        {
            if (!_options.TrustedPublicKey.HasValue)
            {
                throw new InvalidDataException("TrustedPublicKey must be supplied when RequireSignature is enabled.");
            }

            if (trailer.SignatureAlgorithm != HepSignatureAlgorithm.MlDsa87 || trailer.Signature is null)
            {
                throw new InvalidDataException($"Unsupported or missing .hep v2 signature algorithm: {trailer.SignatureAlgorithm}.");
            }

            byte[] transcript = HepPqcSigner.BuildSigningTranscript(headerBytes, trailer.HashAlgorithm, trailer.Digest);
            if (!HepPqcSigner.Verify(transcript, trailer.Signature, _options.TrustedPublicKey.Value.Span, _options.PqcBackend))
            {
                throw new InvalidDataException(".hep v2 ML-DSA-87 signature verification failed.");
            }
        }

        return header.ToSummaryHeader();
    }

    private void ParseIndexTableV1(
        ReadOnlySpan<byte> span,
        uint entryCount,
        ulong streamLen,
        List<(ulong Start, ulong End, string Label)> usedRanges)
    {
        int offset = 0;
        ulong runningTotalUncompressed = 0;
        var seenDirs = new HashSet<string>(VfsPathNormalizer.Comparer);

        for (uint i = 0; i < entryCount; i++)
        {
            if (span.Length - offset < 4)
            {
                throw new InvalidDataException("Truncated .hep v1 index table (missing path length).");
            }

            int pathLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (pathLen <= 0 || pathLen > span.Length - offset || span.Length - offset - pathLen < 29)
            {
                throw new InvalidDataException("Truncated or malformed .hep v1 index table entry.");
            }

            string rawPath = Encoding.UTF8.GetString(span.Slice(offset, pathLen));
            offset += pathLen;

            ulong payloadOffset = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
            ulong storedLength = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset + 8, 8));
            ulong uncompressedLength = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset + 16, 8));
            uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 24, 4));
            byte compByte = span[offset + 28];
            offset += 29;

            if (compByte > 1)
            {
                throw new InvalidDataException($"Invalid .hep v1 compression flag byte {compByte} for '{rawPath}'.");
            }

            bool isCompressed = compByte != 0;
            HepCompressionMethod method = isCompressed ? HepCompressionMethod.Deflate : HepCompressionMethod.Stored;

            string normalized = ValidateAndNormalizeIndexPath(rawPath, out bool isDirMarker);

            ValidateEntryPayloadBounds(
                normalized,
                isDirMarker,
                payloadOffset,
                storedLength,
                uncompressedLength,
                method,
                ArchivePackageHeader.SizeInBytes,
                streamLen,
                usedRanges,
                ref runningTotalUncompressed);

            if (isDirMarker)
            {
                if (!seenDirs.Add(normalized))
                {
                    throw new InvalidDataException($"Duplicate directory marker in .hep v1 archive: '{normalized}/'.");
                }

                AddDirectoryHierarchy(normalized);
                continue;
            }

            var desc = new ArchiveEntryDescriptor(
                normalized,
                payloadOffset,
                storedLength,
                uncompressedLength,
                crc32,
                isCompressed,
                method,
                HepEntryFlags.None);

            if (!_entryIndex.TryAdd(normalized, desc))
            {
                throw new InvalidDataException($"Duplicate entry path in .hep v1 archive: '{normalized}'.");
            }

            AddDirectoryHierarchy(VfsPathNormalizer.GetDirectoryName(normalized));
        }

        if (offset != span.Length)
        {
            throw new InvalidDataException($"Unexpected trailing bytes ({span.Length - offset}) in .hep v1 index table.");
        }
    }

    private ulong ParseIndexTableV2(
        ReadOnlySpan<byte> span,
        uint entryCount,
        ulong dataRegionEnd,
        bool hasDictionary,
        List<(ulong Start, ulong End, string Label)> usedRanges)
    {
        int offset = 0;
        ulong runningTotalUncompressed = 0;
        var seenDirs = new HashSet<string>(VfsPathNormalizer.Comparer);

        for (uint i = 0; i < entryCount; i++)
        {
            if (span.Length - offset < 4)
            {
                throw new InvalidDataException("Truncated .hep v2 index table (missing path length).");
            }

            int pathLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            if (pathLen <= 0 || pathLen > span.Length - offset || span.Length - offset - pathLen < 30)
            {
                throw new InvalidDataException("Truncated or malformed .hep v2 index table entry.");
            }

            string rawPath = Encoding.UTF8.GetString(span.Slice(offset, pathLen));
            offset += pathLen;

            ulong payloadOffset = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
            ulong storedLength = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset + 8, 8));
            ulong uncompressedLength = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset + 16, 8));
            uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 24, 4));
            var method = (HepCompressionMethod)span[offset + 28];
            var entryFlags = (HepEntryFlags)span[offset + 29];
            offset += 30;

            if (method is not (HepCompressionMethod.Stored or HepCompressionMethod.Zstd or HepCompressionMethod.ZstdWithDict))
            {
                throw new InvalidDataException(
                    $"Invalid or unsupported .hep v2 compression method {(byte)method} for '{rawPath}'.");
            }

            if (method == HepCompressionMethod.ZstdWithDict && !hasDictionary)
            {
                throw new InvalidDataException(
                    $"Entry '{rawPath}' uses ZstdWithDict, but .hep v2 archive contains no Zstd dictionary.");
            }

            string normalized = ValidateAndNormalizeIndexPath(rawPath, out bool pathHasTrailingSlash);
            bool isDirMarker = pathHasTrailingSlash || entryFlags.HasFlag(HepEntryFlags.DirectoryMarker);
            if (pathHasTrailingSlash != entryFlags.HasFlag(HepEntryFlags.DirectoryMarker))
            {
                throw new InvalidDataException(
                    $"DirectoryMarker flag mismatch for entry '{rawPath}' in .hep v2 index.");
            }

            ValidateEntryPayloadBounds(
                normalized,
                isDirMarker,
                payloadOffset,
                storedLength,
                uncompressedLength,
                method,
                HepHeaderV2.SizeInBytes,
                dataRegionEnd,
                usedRanges,
                ref runningTotalUncompressed);

            if (isDirMarker)
            {
                if (!seenDirs.Add(normalized))
                {
                    throw new InvalidDataException($"Duplicate directory marker in .hep v2 archive: '{normalized}/'.");
                }

                AddDirectoryHierarchy(normalized);
                continue;
            }

            var desc = new ArchiveEntryDescriptor(
                normalized,
                payloadOffset,
                storedLength,
                uncompressedLength,
                crc32,
                IsCompressed: method != HepCompressionMethod.Stored,
                CompressionMethod: method,
                EntryFlags: entryFlags);

            if (!_entryIndex.TryAdd(normalized, desc))
            {
                throw new InvalidDataException($"Duplicate entry path in .hep v2 archive: '{normalized}'.");
            }

            AddDirectoryHierarchy(VfsPathNormalizer.GetDirectoryName(normalized));
        }

        if (offset != span.Length)
        {
            throw new InvalidDataException($"Unexpected trailing bytes ({span.Length - offset}) in .hep v2 index table.");
        }

        return runningTotalUncompressed;
    }

    private string ValidateAndNormalizeIndexPath(string rawPath, out bool isDirectoryMarker)
    {
        if (_options.StrictPathValidation)
        {
            return VfsPathNormalizer.ValidateStrictArchivePath(rawPath, out isDirectoryMarker, _options.MaxPathLength);
        }

        if (string.IsNullOrEmpty(rawPath) || rawPath.Length > _options.MaxPathLength)
        {
            throw new InvalidDataException($"Invalid .hep entry path length for '{rawPath}'.");
        }

        isDirectoryMarker = rawPath.EndsWith('/') || rawPath.EndsWith('\\');
        string normalized;
        try
        {
            normalized = VfsPathNormalizer.Normalize(rawPath);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid .hep entry path '{rawPath}'.", ex);
        }

        if (normalized.Length == 0)
        {
            throw new InvalidDataException($"Invalid empty normalized .hep entry path '{rawPath}'.");
        }

        return normalized;
    }

    private void ValidateEntryPayloadBounds(
        string normalized,
        bool isDirMarker,
        ulong payloadOffset,
        ulong storedLength,
        ulong uncompressedLength,
        HepCompressionMethod method,
        ulong minDataOffset,
        ulong dataRegionEnd,
        List<(ulong Start, ulong End, string Label)> usedRanges,
        ref ulong runningTotalUncompressed)
    {
        if (isDirMarker)
        {
            if (storedLength != 0 || uncompressedLength != 0 || method != HepCompressionMethod.Stored)
            {
                throw new InvalidDataException($"Directory marker '{normalized}/' must have zero stored/uncompressed length and Stored method.");
            }

            if (payloadOffset < minDataOffset || payloadOffset > dataRegionEnd)
            {
                throw new InvalidDataException($"Directory marker '{normalized}/' has out-of-range payload offset {payloadOffset}.");
            }

            return;
        }

        if (method == HepCompressionMethod.Stored && storedLength != uncompressedLength)
        {
            throw new InvalidDataException(
                $"Stored entry '{normalized}' has mismatched StoredByteLength ({storedLength}) and UncompressedByteLength ({uncompressedLength}).");
        }

        if (payloadOffset < minDataOffset || !TryValidateRange(payloadOffset, storedLength, dataRegionEnd, out _, out _))
        {
            throw new InvalidDataException(
                $"Entry '{normalized}' payload range [{payloadOffset}..+{storedLength}) is out of bounds (allowed [{minDataOffset}..{dataRegionEnd})).");
        }

        // Hard non-bypassable ceiling & overflow checks before evaluating configurable soft caps.
        if (uncompressedLength > (ulong)ResourceLimitPolicy.HardMaxStreamEntryBytes)
        {
            throw new InvalidDataException(
                $"Entry '{normalized}' uncompressed size ({uncompressedLength}) exceeds maximum supported hard limit.");
        }

        if (uncompressedLength > (ulong)ResourceLimitPolicy.HardMaxStreamEntryBytes - runningTotalUncompressed)
        {
            throw new InvalidDataException(
                $"Cumulative uncompressed size overflow at entry '{normalized}'.");
        }

        if (uncompressedLength > (ulong)_options.MaxSingleEntryUncompressedBytes)
        {
            long compressedEntry = (long)Math.Min(storedLength, (ulong)long.MaxValue);
            long uncompressedEntry = (long)uncompressedLength;
            var entryContext = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepSingleEntryUncompressedBytes,
                PackagePath: RootDescription,
                EntryPath: normalized,
                PackageFingerprint: _packageFingerprint,
                CompressedBytes: compressedEntry,
                UncompressedBytes: uncompressedEntry,
                CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(uncompressedEntry, compressedEntry),
                LimitBytesOrCount: _options.MaxSingleEntryUncompressedBytes,
                ActualBytesOrCount: uncompressedEntry,
                UnitLabel: "bytes");

            ResourceLimitPolicy.EnforceSoftLimit(
                entryContext,
                _options.SoftLimitApprovalCallback,
                $"Entry '{normalized}' uncompressed size ({uncompressedLength}) exceeds MaxSingleEntryUncompressedBytes ({_options.MaxSingleEntryUncompressedBytes}).");

            _approvedSingleEntries[normalized] = 1;
        }

        ulong newTotalUncompressed = runningTotalUncompressed + uncompressedLength;
        ulong effectiveMaxTotal = Math.Max((ulong)_options.MaxTotalUncompressedBytes, _approvedTotalUncompressedBytes);
        if (!_totalUncompressedSoftLimitApproved && newTotalUncompressed > effectiveMaxTotal)
        {
            long compressedRegion = (long)Math.Min(dataRegionEnd, (ulong)long.MaxValue);
            long uncompressedTotal = (long)newTotalUncompressed;
            var totalContext = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepTotalUncompressedBytes,
                PackagePath: RootDescription,
                EntryPath: normalized,
                PackageFingerprint: _packageFingerprint,
                CompressedBytes: compressedRegion,
                UncompressedBytes: uncompressedTotal,
                CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(uncompressedTotal, compressedRegion),
                LimitBytesOrCount: _options.MaxTotalUncompressedBytes,
                ActualBytesOrCount: uncompressedTotal,
                UnitLabel: "bytes");

            ResourceLimitPolicy.EnforceSoftLimit(
                totalContext,
                _options.SoftLimitApprovalCallback,
                $"Cumulative uncompressed size ({newTotalUncompressed}) exceeds MaxTotalUncompressedBytes ({_options.MaxTotalUncompressedBytes}).");

            _totalUncompressedSoftLimitApproved = true;
            _approvedTotalUncompressedBytes = Math.Max(_approvedTotalUncompressedBytes, newTotalUncompressed);
        }

        runningTotalUncompressed = newTotalUncompressed;

        if (storedLength > 0)
        {
            usedRanges.Add((payloadOffset, payloadOffset + storedLength, normalized));
        }
    }

    private static void ValidateNonOverlappingRanges(List<(ulong Start, ulong End, string Label)> usedRanges)
    {
        if (usedRanges.Count <= 1)
        {
            return;
        }

        usedRanges.Sort(static (a, b) =>
        {
            int cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.End.CompareTo(b.End);
        });

        for (int i = 1; i < usedRanges.Count; i++)
        {
            (ulong prevStart, ulong prevEnd, string prevLabel) = usedRanges[i - 1];
            (ulong curStart, ulong _, string curLabel) = usedRanges[i];
            if (prevEnd > curStart)
            {
                throw new InvalidDataException(
                    $"Overlapping .hep archive regions detected: '{prevLabel}' [{prevStart}..{prevEnd}) overlaps '{curLabel}' starting at {curStart}.");
            }
        }
    }

    private void ValidateNoFileDirectoryCollisions()
    {
        foreach (string filePath in _entryIndex.Keys)
        {
            if (_directoryIndex.Contains(filePath))
            {
                throw new InvalidDataException($"File/directory path collision in .hep archive: '{filePath}'.");
            }
        }
    }

    private void ValidateEntryCount(uint entryCount, ulong archiveCompressedBytes)
    {
        if (entryCount > (uint)ResourceLimitPolicy.HardMaxHepEntryCount)
        {
            throw new InvalidDataException(
                $".hep archive entry count ({entryCount}) exceeds hard maximum ({ResourceLimitPolicy.HardMaxHepEntryCount}).");
        }

        if (entryCount > (uint)_options.MaxEntryCount)
        {
            long compressed = (long)Math.Min(archiveCompressedBytes, (ulong)long.MaxValue);
            var context = new ResourceLimitPromptContext(
                Kind: ResourceLimitKind.HepEntryCount,
                PackagePath: RootDescription,
                EntryPath: null,
                PackageFingerprint: _packageFingerprint,
                CompressedBytes: compressed,
                UncompressedBytes: 0L,
                CompressionRatio: 0.0,
                LimitBytesOrCount: _options.MaxEntryCount,
                ActualBytesOrCount: entryCount,
                UnitLabel: "entries");

            ResourceLimitPolicy.EnforceSoftLimit(
                context,
                _options.SoftLimitApprovalCallback,
                $".hep archive entry count ({entryCount}) exceeds MaxEntryCount ({_options.MaxEntryCount}).");
        }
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
}
