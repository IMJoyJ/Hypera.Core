using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using ZstdSharp;

namespace Hypera.VirtualFs;

public static partial class HepPackageWriter
{
    /// <summary>
    /// Writes a <c>.hep</c> v2 archive with Zstd compression, optional auto-trained game dictionary
    /// (guarded by strict net-gain gate), UTF-8 Manifest JSON, compressed v2 index, and CNSA 2.0
    /// streaming SHA-512 + optional FIPS 204 ML-DSA-87 signature trailer.
    /// </summary>
    public static HepHeaderV2 PackEntriesV2(
        IEnumerable<(string VirtualPath, byte[] Data)> entries,
        Stream outputStream,
        HepWriteOptions? options = null,
        bool includesPrebuiltBytecode = false,
        string prebuiltBytecodeVirtualPath = DefaultPrebuiltBytecodePath)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(outputStream);
        if (!outputStream.CanSeek || !outputStream.CanWrite || !outputStream.CanRead)
        {
            throw new ArgumentException("Output stream for .hep v2 must support reading, seeking, and writing.", nameof(outputStream));
        }

        HepWriteOptions opts = options ?? HepWriteOptions.Default;
        if (opts.FormatVersion != HepHeaderV2.CurrentVersion)
        {
            throw new ArgumentException(
                $"PackEntriesV2 requires FormatVersion == {HepHeaderV2.CurrentVersion}, got {opts.FormatVersion}.",
                nameof(options));
        }

        List<NormalizedEntry> prepared = PrepareAndValidateEntries(entries);
        string normBytecodePath = VfsPathNormalizer.Normalize(prebuiltBytecodeVirtualPath);

        // 1. Classify entries, inspect plugins & GameBase.csv, and determine compression plan.
        var plugins = new List<HepPluginManifestEntry>();
        GameBaseData? parsedGameBase = null;
        byte[]? embeddedHebBytes = null;
        var candidateIndices = new List<int>();
        long totalCandidateRawBytes = 0;

        for (int i = 0; i < prepared.Count; i++)
        {
            NormalizedEntry item = prepared[i];
            if (item.IsDirectoryMarker)
            {
                continue;
            }

            if (parsedGameBase is null && VfsPathNormalizer.Comparer.Equals(item.NormalizedPath, "csv/GameBase.csv") && item.Data.Length > 0)
            {
                string csvText = EncodingDetector.Default.Decode(item.Data, out _);
                parsedGameBase = CsvGameDataLoader.ParseGameBase(csvText);
            }

            if (includesPrebuiltBytecode && normBytecodePath.Length > 0 && item.Data.Length > 0 && VfsPathNormalizer.Comparer.Equals(item.NormalizedPath, normBytecodePath))
            {
                embeddedHebBytes = item.Data;
            }

            if (IsPluginBinaryPath(item.NormalizedPath))
            {
                string sha512 = Convert.ToHexStringLower(SHA512.HashData(item.Data));
                plugins.Add(new HepPluginManifestEntry(item.NormalizedPath, item.Data.Length, sha512));
            }

            if (opts.Compress
                && item.Data.Length > 0
                && item.Data.Length <= opts.SmallEntryThresholdBytes
                && !IsPrecompressedMediaExtension(item.NormalizedPath)
                && IsDictionaryEligibleExtension(item.NormalizedPath))
            {
                candidateIndices.Add(i);
                totalCandidateRawBytes += item.Data.Length;
            }
        }

        // 2. Plan Zstd compression + optional auto-trained dictionary with strict net-gain gate.
        byte[]? embeddedDictionary = null;
        var precompressedPayloads = new Dictionary<int, (byte[] Payload, HepCompressionMethod Method)>();

        if (opts.Compress && candidateIndices.Count > 0)
        {
            using var plainCompressor = new Compressor(opts.ZstdCompressionLevel);
            var plainResults = new (byte[] Payload, HepCompressionMethod Method)[candidateIndices.Count];
            long plainTotalBytes = 0;

            for (int c = 0; c < candidateIndices.Count; c++)
            {
                byte[] raw = prepared[candidateIndices[c]].Data;
                byte[] compressed = ZstdCompress(plainCompressor, raw);
                if (compressed.Length < raw.Length)
                {
                    plainResults[c] = (compressed, HepCompressionMethod.Zstd);
                    plainTotalBytes += compressed.Length;
                }
                else
                {
                    plainResults[c] = (raw, HepCompressionMethod.Stored);
                    plainTotalBytes += raw.Length;
                }
            }

            bool usedDict = false;
            if (opts.UseAutoDictionary
                && candidateIndices.Count >= opts.MinDictionarySampleCount
                && totalCandidateRawBytes >= opts.MinDictionarySampleTotalBytes)
            {
                var trainingSamples = new List<byte[]>(candidateIndices.Count + 16);
                for (int c = 0; c < candidateIndices.Count; c++)
                {
                    trainingSamples.Add(prepared[candidateIndices[c]].Data);
                }

                if (opts.CompiledBytecodeModule is not null)
                {
                    trainingSamples.AddRange(HepZstdDictionaryTrainer.ExtractBytecodeSymbolSamples(opts.CompiledBytecodeModule));
                }

                if (HepZstdDictionaryTrainer.TryTrainDictionary(trainingSamples, opts.TargetDictionaryBytes, out byte[] trainedDict, out _))
                {
                    using var dictCompressor = new Compressor(opts.ZstdCompressionLevel);
                    dictCompressor.LoadDictionary(trainedDict);

                    var dictResults = new (byte[] Payload, HepCompressionMethod Method)[candidateIndices.Count];
                    long dictPayloadsTotalBytes = 0;

                    for (int c = 0; c < candidateIndices.Count; c++)
                    {
                        byte[] raw = prepared[candidateIndices[c]].Data;
                        byte[] withDict = ZstdCompress(dictCompressor, raw);
                        (byte[] plainPayload, HepCompressionMethod plainMethod) = plainResults[c];

                        if (withDict.Length < plainPayload.Length && withDict.Length < raw.Length)
                        {
                            dictResults[c] = (withDict, HepCompressionMethod.ZstdWithDict);
                            dictPayloadsTotalBytes += withDict.Length;
                        }
                        else
                        {
                            dictResults[c] = (plainPayload, plainMethod);
                            dictPayloadsTotalBytes += plainPayload.Length;
                        }
                    }

                    // Strict net-gain gate: ONLY embed dictionary if dict + payloads < plain payloads!
                    if ((long)trainedDict.Length + dictPayloadsTotalBytes < plainTotalBytes)
                    {
                        embeddedDictionary = trainedDict;
                        usedDict = true;
                        for (int c = 0; c < candidateIndices.Count; c++)
                        {
                            precompressedPayloads[candidateIndices[c]] = dictResults[c];
                        }
                    }
                }
            }

            if (!usedDict)
            {
                for (int c = 0; c < candidateIndices.Count; c++)
                {
                    precompressedPayloads[candidateIndices[c]] = plainResults[c];
                }
            }
        }

        // 3. Write 80-byte placeholder header, then payloads sequentially.
        long startPosition = outputStream.Position;
        Span<byte> headerBuffer = stackalloc byte[HepHeaderV2.SizeInBytes];
        headerBuffer.Clear();
        outputStream.Write(headerBuffer);

        var descriptors = new List<ArchiveEntryDescriptor>(prepared.Count);
        ulong totalUncompressedBytes = 0;
        using Compressor? generalCompressor = opts.Compress ? new Compressor(opts.ZstdCompressionLevel) : null;

        for (int i = 0; i < prepared.Count; i++)
        {
            NormalizedEntry item = prepared[i];
            byte[] uncompressed = item.Data;
            uint crc32 = Crc32Helper.Compute(uncompressed);
            ulong payloadOffset = (ulong)(outputStream.Position - startPosition);

            HepEntryFlags entryFlags = HepEntryFlags.None;
            if (item.IsDirectoryMarker)
            {
                entryFlags |= HepEntryFlags.DirectoryMarker;
            }
            else
            {
                if (includesPrebuiltBytecode && normBytecodePath.Length > 0 && uncompressed.Length > 0 && VfsPathNormalizer.Comparer.Equals(item.NormalizedPath, normBytecodePath))
                {
                    entryFlags |= HepEntryFlags.PrebuiltBytecode;
                }

                if (IsPluginBinaryPath(item.NormalizedPath))
                {
                    entryFlags |= HepEntryFlags.PluginBinary;
                }
            }

            byte[] payloadToWrite;
            HepCompressionMethod method;

            if (item.IsDirectoryMarker || uncompressed.Length == 0 || !opts.Compress || IsPrecompressedMediaExtension(item.NormalizedPath))
            {
                payloadToWrite = uncompressed;
                method = HepCompressionMethod.Stored;
            }
            else if (precompressedPayloads.TryGetValue(i, out (byte[] Payload, HepCompressionMethod Method) planned))
            {
                payloadToWrite = planned.Payload;
                method = planned.Method;
            }
            else
            {
                byte[] compressed = ZstdCompress(generalCompressor!, uncompressed);
                if (compressed.Length < uncompressed.Length)
                {
                    payloadToWrite = compressed;
                    method = HepCompressionMethod.Zstd;
                }
                else
                {
                    payloadToWrite = uncompressed;
                    method = HepCompressionMethod.Stored;
                }
            }

            if (payloadToWrite.Length > 0)
            {
                outputStream.Write(payloadToWrite, 0, payloadToWrite.Length);
            }

            totalUncompressedBytes = checked(totalUncompressedBytes + (ulong)uncompressed.Length);
            descriptors.Add(new ArchiveEntryDescriptor(
                NormalizedPath: item.StoredPath,
                PayloadOffset: payloadOffset,
                StoredByteLength: (ulong)payloadToWrite.Length,
                UncompressedByteLength: (ulong)uncompressed.Length,
                Crc32: crc32,
                IsCompressed: method != HepCompressionMethod.Stored,
                CompressionMethod: method,
                EntryFlags: entryFlags));
        }

        // 4. Write optional Zstd Dictionary section.
        ulong dictOffset = 0;
        ulong dictByteLength = 0;
        if (embeddedDictionary is { Length: > 0 })
        {
            dictOffset = (ulong)(outputStream.Position - startPosition);
            outputStream.Write(embeddedDictionary, 0, embeddedDictionary.Length);
            dictByteLength = (ulong)embeddedDictionary.Length;
        }

        // 5. Build and write UTF-8 Manifest JSON section.
        HepCompilerOptionsSummary? compilerSummary = ResolveCompilerOptionsSummary(opts, embeddedHebBytes);
        string? title = opts.Title ?? (!string.IsNullOrWhiteSpace(parsedGameBase?.Title) ? parsedGameBase.Title : null);
        string? author = opts.Author ?? (!string.IsNullOrWhiteSpace(parsedGameBase?.Author) ? parsedGameBase.Author : null);
        string? gameVersion = opts.GameVersion ?? ResolveGameVersion(parsedGameBase);
        long? gameCode = opts.GameCode ?? (parsedGameBase is not null ? parsedGameBase.Code : null);

        var manifest = new HepPackageManifest
        {
            SchemaVersion = HepPackageManifest.CurrentSchemaVersion,
            CoreVersion = HepPackageManifest.ResolveDefaultCoreVersion(),
            BytecodeFormatVersion = BytecodeModuleHeader.CurrentVersion,
            BuiltAtUtc = opts.BuiltAtUtc,
            Title = title,
            Author = author,
            GameVersion = gameVersion,
            GameCode = gameCode,
            CompiledOnly = opts.CompiledOnly,
            CompilerOptionsSummary = compilerSummary,
            Plugins = plugins,
        };

        byte[] manifestBytes = manifest.ToUtf8JsonBytes();
        ulong manifestOffset = (ulong)(outputStream.Position - startPosition);
        outputStream.Write(manifestBytes, 0, manifestBytes.Length);
        ulong manifestByteLength = (ulong)manifestBytes.Length;

        // 6. Serialize v2 Index Table (compress with Zstd if smaller).
        byte[] rawIndexBytes = SerializeIndexTableV2(descriptors);
        byte[] indexBytesToWrite = rawIndexBytes;
        bool indexCompressed = false;
        if (opts.Compress && rawIndexBytes.Length > 0 && generalCompressor is not null)
        {
            byte[] compressedIndex = ZstdCompress(generalCompressor, rawIndexBytes);
            if (compressedIndex.Length < rawIndexBytes.Length)
            {
                indexBytesToWrite = compressedIndex;
                indexCompressed = true;
            }
        }

        ulong indexOffset = (ulong)(outputStream.Position - startPosition);
        if (indexBytesToWrite.Length > 0)
        {
            outputStream.Write(indexBytesToWrite, 0, indexBytesToWrite.Length);
        }

        ulong indexByteLength = (ulong)indexBytesToWrite.Length;
        ulong trailerOffset = (ulong)(outputStream.Position - startPosition);

        // 7. Assemble flags and patch 80-byte Header BEFORE computing CNSA 2.0 streaming digest.
        bool hasSignature = opts.SigningPrivateKey.HasValue || opts.SignTranscript is not null;
        HepV2Flags flags = HepV2Flags.HasManifest;
        if (includesPrebuiltBytecode) flags |= HepV2Flags.IncludesPrebuiltBytecode;
        if (opts.CompiledOnly) flags |= HepV2Flags.CompiledOnly;
        if (dictByteLength > 0) flags |= HepV2Flags.HasZstdDictionary;
        if (indexCompressed) flags |= HepV2Flags.IndexCompressed;
        if (plugins.Count > 0) flags |= HepV2Flags.HasPlugins;
        if (hasSignature) flags |= HepV2Flags.HasSignature;

        HepHeaderV2 headerV2 = HepHeaderV2.Create(
            flags: flags,
            entryCount: checked((uint)descriptors.Count),
            dictOffset: dictOffset,
            dictByteLength: dictByteLength,
            manifestOffset: manifestOffset,
            manifestByteLength: manifestByteLength,
            indexOffset: indexOffset,
            indexByteLength: indexByteLength,
            totalUncompressedBytes: totalUncompressedBytes,
            trailerOffset: trailerOffset);

        outputStream.Position = startPosition;
        headerV2.WriteTo(headerBuffer);
        outputStream.Write(headerBuffer);
        outputStream.Flush();

        // 8. Stream [startPosition .. startPosition + trailerOffset) through SHA-512 / SHA-384 (O(1) memory).
        byte[] digest = ComputeStreamingHash(outputStream, startPosition, checked((long)trailerOffset), opts.HashAlgorithm);

        // 9. Optionally compute FIPS 204 ML-DSA-87 signature over domain-separated transcript.
        HepSignatureAlgorithm sigAlg = HepSignatureAlgorithm.None;
        string? keyId = null;
        byte[]? signature = null;

        if (hasSignature)
        {
            sigAlg = HepSignatureAlgorithm.MlDsa87;
            ReadOnlySpan<byte> privKey = opts.SigningPrivateKey.GetValueOrDefault().Span;
            byte[] transcript = HepPqcSigner.BuildSigningTranscript(headerBuffer, opts.HashAlgorithm, digest);
            signature = opts.SignTranscript?.Invoke(transcript) ?? HepPqcSigner.Sign(transcript, privKey, opts.PqcBackend);

            if (!string.IsNullOrEmpty(opts.SigningKeyId))
            {
                keyId = opts.SigningKeyId;
            }
            else if (opts.SigningPublicKey.HasValue)
            {
                keyId = HepPqcSigner.ComputeKeyId(opts.SigningPublicKey.Value.Span);
            }
            else
            {
                byte[] derivedPub = HepPqcSigner.DerivePublicKey(privKey, opts.PqcBackend);
                keyId = HepPqcSigner.ComputeKeyId(derivedPub);
            }
        }

        // 10. Write HEPT Trailer at trailerOffset.
        outputStream.Position = checked(startPosition + (long)trailerOffset);
        var trailer = new HepTrailerV2(
            HashAlgorithm: opts.HashAlgorithm,
            SignatureAlgorithm: sigAlg,
            Reserved: 0,
            Digest: digest,
            KeyId: keyId,
            Signature: signature);
        trailer.WriteTo(outputStream);
        outputStream.Flush();

        return headerV2;
    }

    internal static byte[] ComputeStreamingHash(Stream stream, long offset, long byteLength, HepHashAlgorithm algorithm)
    {
        HashAlgorithmName hashName = algorithm switch
        {
            HepHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
            HepHashAlgorithm.Sha384 => HashAlgorithmName.SHA384,
            _ => throw new InvalidDataException($"Unsupported .hep v2 hash algorithm: {(byte)algorithm}."),
        };

        using var hasher = IncrementalHash.CreateHash(hashName);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            stream.Position = offset;
            long remaining = byteLength;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(chunk.Length, remaining);
                int read = stream.Read(chunk, 0, toRead);
                if (read == 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while computing .hep v2 integrity digest.");
                }

                hasher.AppendData(chunk, 0, read);
                remaining -= read;
            }

            return hasher.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static bool IsPluginBinaryPath(string normalizedPath) =>
        normalizedPath.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase)
        && normalizedPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveGameVersion(GameBaseData? gameBase)
    {
        if (gameBase is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(gameBase.VersionName))
        {
            return gameBase.VersionName;
        }

        return gameBase.Version != 0
            ? gameBase.Version.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static HepCompilerOptionsSummary? ResolveCompilerOptionsSummary(HepWriteOptions opts, byte[]? embeddedHebBytes)
    {
        if (opts.CompilerOptions is not null)
        {
            return HepCompilerOptionsSummary.FromCompilerOptions(opts.CompilerOptions);
        }

        if (opts.CompiledBytecodeModule is not null)
        {
            return HepCompilerOptionsSummary.FromCompilerOptions(opts.CompiledBytecodeModule.CompilerOptions);
        }

        if (embeddedHebBytes is { Length: >= BytecodeModuleHeader.SizeInBytes }
            && Persistence.BytecodeSerializer.TryReadCompilerOptions(embeddedHebBytes, out CompilerOptions? parsed)
            && parsed is not null)
        {
            return HepCompilerOptionsSummary.FromCompilerOptions(parsed);
        }

        return null;
    }

    private static byte[] ZstdCompress(Compressor compressor, ReadOnlySpan<byte> uncompressed)
    {
        int bound = Compressor.GetCompressBound(uncompressed.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(bound);
        try
        {
            int written = compressor.Wrap(uncompressed, rented.AsSpan(0, bound));
            return rented.AsSpan(0, written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] SerializeIndexTableV2(IReadOnlyList<ArchiveEntryDescriptor> descriptors)
    {
        using var ms = new MemoryStream(descriptors.Count * 64);
        Span<byte> fixedFields = stackalloc byte[30]; // 8+8+8+4+1+1
        Span<byte> lengthPrefix = stackalloc byte[4];

        foreach (ArchiveEntryDescriptor desc in descriptors)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(desc.NormalizedPath);
            BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, pathBytes.Length);
            ms.Write(lengthPrefix);
            ms.Write(pathBytes, 0, pathBytes.Length);

            BinaryPrimitives.WriteUInt64LittleEndian(fixedFields[0..8], desc.PayloadOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedFields[8..16], desc.StoredByteLength);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedFields[16..24], desc.UncompressedByteLength);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedFields[24..28], desc.Crc32);
            fixedFields[28] = (byte)desc.CompressionMethod;
            fixedFields[29] = (byte)desc.EntryFlags;
            ms.Write(fixedFields);
        }

        return ms.ToArray();
    }
}
