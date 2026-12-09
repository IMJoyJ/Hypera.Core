using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;
using ZstdSharp;

namespace Hypera.Tests.VirtualFs;

public sealed class Phase0VfsAndResourceLimitTests
{
    static Phase0VfsAndResourceLimitTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void PackDirectoryV2_AndPackDirectory_OnControlCharEntry_PreserveExistingHepAndCleanTempFiles()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_atomic_pack_{Guid.NewGuid():N}");
        string srcDir = Path.Combine(workDir, "src");
        string outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        try
        {
            File.WriteAllText(Path.Combine(srcDir, "valid.txt"), "hello hypera");
            string outputHep = Path.Combine(outDir, "package.hep");

            // Produce an existing valid .hep archive first.
            HepPackageWriter.PackDirectoryV2(srcDir, outputHep);
            byte[] originalBytes = File.ReadAllBytes(outputHep);
            Assert.True(originalBytes.Length >= HepHeaderV2.SizeInBytes + HepTrailerV2.FixedPrefixBytes);

            // C1 control character U+0083 is accepted by NTFS/POSIX filesystems but rejected by VfsPathNormalizer.
            string invalidFile = Path.Combine(srcDir, "bad\u0083entry.txt");
            File.WriteAllText(invalidFile, "invalid path payload");

            Assert.Throws<InvalidDataException>(() => HepPackageWriter.PackDirectoryV2(srcDir, outputHep));
            Assert.Equal(originalBytes, File.ReadAllBytes(outputHep));
            Assert.Empty(Directory.GetFiles(outDir, "*.tmp.*"));

            Assert.Throws<InvalidDataException>(() => HepPackageWriter.PackDirectory(srcDir, outputHep));
            Assert.Equal(originalBytes, File.ReadAllBytes(outputHep));
            Assert.Empty(Directory.GetFiles(outDir, "*.tmp.*"));
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public void HepPackageWriter_EmptyPrebuiltBytecode_IsSkippedWithoutSettingIncludesPrebuiltFlag()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_empty_heb_{Guid.NewGuid():N}");
        string srcDir = Path.Combine(workDir, "src");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllText(Path.Combine(srcDir, "readme.txt"), "asset-only package");

            // 1. PackVfsV2 with ReadOnlyMemory<byte>.Empty
            using (var srcVfs = new PhysicalDirectoryVfs(srcDir))
            using (var ms = new MemoryStream())
            {
                HepHeaderV2 hdr = HepPackageWriter.PackVfsV2(
                    srcVfs,
                    ms,
                    HepWriteOptions.Default,
                    prebuiltBytecode: ReadOnlyMemory<byte>.Empty);

                Assert.False(hdr.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));
                ms.Position = 0;
                using var hep = new HepArchiveVfs(ms, "empty_mem.hep", leaveOpen: true);
                Assert.False(hep.HasPrebuiltBytecode);
                Assert.False(hep.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath));
                Assert.Single(hep.Entries);
            }

            // 2. PackDirectoryV2 with empty byte[] converted to ReadOnlyMemory<byte>?
            string hepV2Path = Path.Combine(workDir, "empty_v2.hep");
            ReadOnlyMemory<byte>? emptyArrayMem = Array.Empty<byte>();
            HepHeaderV2 dirHdrV2 = HepPackageWriter.PackDirectoryV2(
                srcDir,
                hepV2Path,
                HepWriteOptions.Default,
                prebuiltBytecode: emptyArrayMem);
            Assert.False(dirHdrV2.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));
            using (var hep = new HepArchiveVfs(hepV2Path))
            {
                Assert.False(hep.HasPrebuiltBytecode);
                Assert.False(hep.FileExists("game.heb"));
            }

            // 3. PackDirectory with ReadOnlyMemory<byte>.Empty
            string hepLegacyPath = Path.Combine(workDir, "empty_legacy.hep");
            ArchivePackageHeader dirHdr = HepPackageWriter.PackDirectory(
                srcDir,
                hepLegacyPath,
                prebuiltBytecode: ReadOnlyMemory<byte>.Empty);
            Assert.False(dirHdr.Flags.HasFlag(ArchivePackageFlags.IncludesPrebuiltBytecode));

            // 4. Non-empty bytecode still embeds game.heb and sets IncludesPrebuiltBytecode + entry flag
            byte[] nonEmptyHeb = BytecodeSerializer.Serialize(BytecodeModule.Empty);
            string validPath = Path.Combine(workDir, "with_heb.hep");
            HepHeaderV2 validHdr = HepPackageWriter.PackDirectoryV2(
                srcDir,
                validPath,
                prebuiltBytecode: nonEmptyHeb);
            Assert.True(validHdr.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));
            using (var hep = new HepArchiveVfs(validPath))
            {
                Assert.True(hep.HasPrebuiltBytecode);
                Assert.True(hep.TryGetDescriptor("game.heb", out ArchiveEntryDescriptor desc));
                Assert.True(desc.EntryFlags.HasFlag(HepEntryFlags.PrebuiltBytecode));
                Assert.Equal(nonEmptyHeb, hep.ReadAllBytes("game.heb"));
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public void HepArchiveVfs_SingleEntrySoftLimit_CarriesMetricsDeniesByDefaultAndApprovesOnce()
    {
        byte[] payload = Encoding.ASCII.GetBytes(new string('H', 64 * 1024));
        using var archiveStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2([("data/big.bin", payload)], archiveStream, HepWriteOptions.Default);

        // 1. Default null callback -> fail-safe ResourceLimitExceededException (subclass of IOException).
        archiveStream.Position = 0;
        var tightOpts = new HepReadOptions { MaxSingleEntryUncompressedBytes = 8 * 1024 };
        ResourceLimitExceededException ex = Assert.Throws<ResourceLimitExceededException>(
            () => new HepArchiveVfs(archiveStream, "soft_test.hep", leaveOpen: true, options: tightOpts));
        Assert.IsAssignableFrom<IOException>(ex);
        Assert.Equal(ResourceLimitKind.HepSingleEntryUncompressedBytes, ex.Context.Kind);
        Assert.Equal("soft_test.hep", ex.Context.PackagePath);
        Assert.Equal("data/big.bin", ex.Context.EntryPath);
        Assert.NotNull(ex.Context.PackageFingerprint);
        Assert.Equal(128, ex.Context.PackageFingerprint!.Length);
        Assert.Equal(payload.Length, ex.Context.UncompressedBytes);
        Assert.InRange(ex.Context.CompressedBytes, 1L, payload.Length - 1L);
        Assert.Equal(
            (double)ex.Context.UncompressedBytes / ex.Context.CompressedBytes,
            ex.Context.CompressionRatio,
            precision: 6);
        Assert.Equal(8 * 1024L, ex.Context.LimitBytesOrCount);
        Assert.Equal(payload.Length, ex.Context.ActualBytesOrCount);
        Assert.Equal("bytes", ex.Context.UnitLabel);

        // 2. Callback returning false -> denies with ResourceLimitExceededException.
        int denyCalls = 0;
        archiveStream.Position = 0;
        var denyOpts = tightOpts with
        {
            SoftLimitApprovalCallback = ctx =>
            {
                denyCalls++;
                Assert.Equal("data/big.bin", ctx.EntryPath);
                return false;
            },
        };
        Assert.Throws<ResourceLimitExceededException>(
            () => new HepArchiveVfs(archiveStream, "soft_test.hep", leaveOpen: true, options: denyOpts));
        Assert.Equal(1, denyCalls);

        // 3. Callback returning true -> approves once across open + OpenRead + ReadAllBytes.
        int approveCalls = 0;
        ResourceLimitPromptContext? captured = null;
        archiveStream.Position = 0;
        var allowOpts = tightOpts with
        {
            SoftLimitApprovalCallback = ctx =>
            {
                approveCalls++;
                captured = ctx;
                return true;
            },
        };
        using var vfs = new HepArchiveVfs(archiveStream, "soft_test.hep", leaveOpen: true, options: allowOpts);
        Assert.NotNull(captured);
        Assert.Equal(vfs.PackageFingerprint, captured!.PackageFingerprint);

        using (Stream s = vfs.OpenRead("data/big.bin"))
        {
            var bounded = Assert.IsType<BoundedCrcDecompressionStream>(s);
            Assert.False(bounded.CanSeek);
            Assert.Equal(payload, ReadAllChunked(bounded, 4096));
            Assert.True(bounded.IsVerified);
        }

        Assert.Equal(payload, vfs.ReadAllBytes("data/big.bin"));
        Assert.Equal(1, approveCalls);
    }

    [Fact]
    public void HepArchiveVfs_TotalUncompressedSoftLimit_DeniesAndApproves()
    {
        byte[] part = Encoding.ASCII.GetBytes(new string('Z', 16 * 1024));
        using var ms = new MemoryStream();
        HepPackageWriter.PackEntriesV2([("a.bin", part), ("b.bin", part)], ms);

        ms.Position = 0;
        var ex = Assert.Throws<ResourceLimitExceededException>(
            () => new HepArchiveVfs(ms, "total.hep", leaveOpen: true, options: new HepReadOptions { MaxTotalUncompressedBytes = 20_000 }));
        Assert.Equal(ResourceLimitKind.HepTotalUncompressedBytes, ex.Context.Kind);
        Assert.Equal(32 * 1024L, ex.Context.ActualBytesOrCount);
        Assert.Equal(20_000L, ex.Context.LimitBytesOrCount);
        Assert.NotNull(ex.Context.PackageFingerprint);

        int calls = 0;
        ms.Position = 0;
        using var vfs = new HepArchiveVfs(
            ms,
            "total.hep",
            leaveOpen: true,
            options: new HepReadOptions
            {
                MaxTotalUncompressedBytes = 20_000,
                SoftLimitApprovalCallback = _ =>
                {
                    calls++;
                    return true;
                },
            });
        Assert.Equal(1, calls);
        Assert.Equal(part, vfs.ReadAllBytes("a.bin"));
        Assert.Equal(part, vfs.ReadAllBytes("b.bin"));
    }

    [Fact]
    public void HepArchiveVfs_HardCapsCrcMismatchAndZipBomb_RejectedEvenWhenCallbackReturnsTrue()
    {
        int callbackCount = 0;
        HepReadOptions approveAll = new()
        {
            SoftLimitApprovalCallback = _ =>
            {
                callbackCount++;
                return true;
            },
        };

        // (a) Stored payload byte flipped -> CRC-32 mismatch rejected on exact final byte read of OpenRead.
        byte[] storedData = Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        using (var storedMs = new MemoryStream())
        {
            HepPackageWriter.PackEntriesV2(
                [("stored.png", storedData)],
                storedMs,
                new HepWriteOptions { Compress = false });
            byte[] raw = storedMs.ToArray();
            storedMs.Position = 0;
            ArchiveEntryDescriptor desc;
            using (var okVfs = new HepArchiveVfs(storedMs, "ok.hep", leaveOpen: true))
            {
                Assert.True(okVfs.TryGetDescriptor("stored.png", out desc));
            }

            raw[checked((int)desc.PayloadOffset) + storedData.Length - 1] ^= 0x01;
            using var badMs = new MemoryStream(raw, writable: false);
            using var badVfs = new HepArchiveVfs(badMs, "bad_crc.hep", options: approveAll);
            using Stream openStream = badVfs.OpenRead("stored.png");
            byte[] buf = new byte[storedData.Length];
            // Single Read of exact declaredLength MUST trigger CRC mismatch immediately before returning!
            Assert.Throws<InvalidDataException>(() => openStream.ReadExactly(buf));
        }

        // (b) Under-declared Zstd bomb (+1 byte probe) rejected even with matching prefix CRC and approving callback.
        byte[] realZeros = new byte[128 * 1024];
        byte[] zstdBomb;
        using (var comp = new Compressor(3))
        {
            zstdBomb = comp.Wrap(realZeros).ToArray();
        }

        uint crcPrefix = Crc32Helper.Compute(realZeros.AsSpan(0, 1024));
        byte[] zstdBombArchive = BuildRawV2Archive(
            [("bomb.bin", 80UL, (ulong)zstdBomb.Length, 1024UL, crcPrefix, HepCompressionMethod.Zstd, HepEntryFlags.None)],
            zstdBomb);
        using (var ms = new MemoryStream(zstdBombArchive, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "bomb_zstd.hep", options: approveAll))
        {
            using Stream s = vfs.OpenRead("bomb.bin");
            byte[] exact = new byte[1024];
            Assert.Throws<InvalidDataException>(() => s.ReadExactly(exact));
        }

        // (c) Under-declared v1 Deflate bomb rejected on OpenRead even when callback returns true.
        byte[] deflateBomb = DeflateCompress(realZeros);
        byte[] v1BombArchive = BuildRawV1Archive(
            [("bomb.bin", 32UL, (ulong)deflateBomb.Length, 1024UL, crcPrefix, 1)],
            deflateBomb);
        using (var ms = new MemoryStream(v1BombArchive, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "bomb_v1.hep", options: approveAll))
        {
            using Stream s = vfs.OpenRead("bomb.bin");
            byte[] exact = new byte[1024];
            Assert.Throws<InvalidDataException>(() => s.ReadExactly(exact));
        }

        // (d) uint64 offset wraparound rejected without ever invoking callback.
        int beforeWrap = callbackCount;
        byte[] wrapArchive = BuildRawV2Archive(
            [("wrap.bin", ulong.MaxValue - 4UL, 16UL, 16UL, 0u, HepCompressionMethod.Stored, HepEntryFlags.None)],
            []);
        using (var ms = new MemoryStream(wrapArchive, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => new HepArchiveVfs(ms, "wrap.hep", options: approveAll));
        }

        Assert.Equal(beforeWrap, callbackCount);

        // (e) CLR Array.MaxLength hard ceiling on ReadAllBytes cannot be bypassed even when callback approves soft limit.
        ulong overClrArray = (ulong)Array.MaxLength + 4096UL;
        byte[] tinyZstd;
        using (var comp = new Compressor(3))
        {
            tinyZstd = comp.Wrap("tiny"u8).ToArray();
        }

        byte[] overClrArchive = BuildRawV2Archive(
            [("giant.bin", 80UL, (ulong)tinyZstd.Length, overClrArray, 0u, HepCompressionMethod.Zstd, HepEntryFlags.None)],
            tinyZstd);
        using (var ms = new MemoryStream(overClrArchive, writable: false))
        using (var vfs = new HepArchiveVfs(ms, "over_clr.hep", options: approveAll))
        {
            Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("giant.bin"));
        }
    }

    [Fact]
    public async Task HepArchiveVfs_OpenRead_StreamsZstdWithDictVerifyToEndAndConcurrentReaders()
    {
        var entries = new List<(string Path, byte[] Data)>();
        for (int i = 0; i < 64; i++)
        {
            string body = string.Concat(
                Enumerable.Repeat($"ROW,{i:D3},COMMON_DICTIONARY_TOKEN_ALPHA_BETA_GAMMA_{i % 5}\n", 40));
            entries.Add(($"csv/item_{i:D3}.csv", Encoding.UTF8.GetBytes(body)));
        }

        entries.Add(("media/raw.png", Encoding.ASCII.GetBytes(new string('M', 8192))));
        entries.Add(("data/large.bin", Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("LARGE_ZSTD_BLOCK_1234567890\n", 4000)))));

        using var ms = new MemoryStream();
        HepPackageWriter.PackEntriesV2(entries, ms, new HepWriteOptions { Compress = true, UseAutoDictionary = true });
        ms.Position = 0;

        using var vfs = new HepArchiveVfs(ms, "concurrent.hep", leaveOpen: true);

        // Mid-stream IsVerified is false; VerifyToEnd drains and sets IsVerified = true.
        using (BoundedCrcDecompressionStream partial = vfs.OpenEntryStream("data/large.bin"))
        {
            byte[] head = new byte[128];
            partial.ReadExactly(head);
            Assert.False(partial.IsVerified);
            partial.VerifyToEnd();
            Assert.True(partial.IsVerified);
        }

        // Concurrent streaming reads across shared HepArchiveVfs must stay completely isolated.
        Task[] tasks = entries.Select(item => Task.Run(() =>
        {
            using Stream stream = vfs.OpenRead(item.Path);
            byte[] actual = ReadAllChunked(stream, 257);
            Assert.Equal(item.Data, actual);
        })).ToArray();
        await Task.WhenAll(tasks);
    }

    [Fact]
    public void HyperaGameHost_StreamsGameHebForwardsReadOptions_AndRejectsCorruptCrcAndTrailingTamper()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_host_stream_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "game");
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "タイトル,StreamHostTest\nコード,123\nバージョン,1\n");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "Main.erb"), """
                @SYSTEM_TITLE
                LOCAL = 1 + 2
                PRINTFORML Value={LOCAL}
                QUIT
                """);

            byte[] hebBytes;
            int insnCount;
            using (var srcVfs = new PhysicalDirectoryVfs(gameDir))
            {
                BytecodeModule compiled = ErbProjectCompiler.Compile(srcVfs);
                insnCount = compiled.Instructions.Length;
                Assert.True(insnCount > 2);
                hebBytes = BytecodeSerializer.Serialize(compiled);
                Assert.True(hebBytes.Length > 128);
            }

            string hepPath = Path.Combine(workDir, "stream_game.hep");
            HepPackageWriter.PackDirectoryV2(
                gameDir,
                hepPath,
                prebuiltBytecode: hebBytes,
                includeFileFilter: HepPackageWriter.CreateCompiledDistributionFilter());

            // 1. Tight HepReadOptions forwarded -> throws ResourceLimitExceededException without callback.
            Assert.Throws<ResourceLimitExceededException>(() => HyperaGameHost.LoadFromHepArchive(
                hepPath,
                new HyperaGameLoadOptions
                {
                    HepReadOptions = new HepReadOptions { MaxSingleEntryUncompressedBytes = 128 },
                }));

            // 2. Tight BytecodeReadOptions forwarded -> throws ResourceLimitExceededException with package context from stream.
            ResourceLimitExceededException bcEx = Assert.Throws<ResourceLimitExceededException>(() => HyperaGameHost.LoadFromHepArchive(
                hepPath,
                new HyperaGameLoadOptions
                {
                    BytecodeReadOptions = new BytecodeReadOptions { MaxInstructionCount = 1 },
                }));
            Assert.Equal(ResourceLimitKind.BytecodeInstructionCount, bcEx.Context.Kind);
            Assert.Equal("game.heb", bcEx.Context.EntryPath);
            Assert.Equal(Path.GetFullPath(hepPath), bcEx.Context.PackagePath);
            Assert.NotNull(bcEx.Context.PackageFingerprint);
            Assert.Equal(hebBytes.Length, bcEx.Context.UncompressedBytes);
            Assert.Equal(insnCount, bcEx.Context.ActualBytesOrCount);

            // 3. Approving both soft limits (with VerifyBytecode = true!) loads cleanly via streaming path.
            int hepApprovals = 0;
            int bcApprovals = 0;
            using (HyperaGameHost host = HyperaGameHost.LoadFromHepArchive(
                hepPath,
                new HyperaGameLoadOptions
                {
                    HepReadOptions = new HepReadOptions
                    {
                        MaxSingleEntryUncompressedBytes = 128,
                        SoftLimitApprovalCallback = _ => { hepApprovals++; return true; },
                    },
                    BytecodeReadOptions = new BytecodeReadOptions
                    {
                        MaxInstructionCount = 1,
                        VerifyBytecode = true,
                        SoftLimitApprovalCallback = _ => { bcApprovals++; return true; },
                    },
                }))
            {
                Assert.True(host.LoadedFromPrebuiltBytecode);
                Assert.Equal(insnCount, host.Module.Instructions.Length);
                Assert.Equal(1, hepApprovals);
                Assert.Equal(1, bcApprovals);
            }

            // 4. Trailing unread corrupted byte after SourceMap inside stored game.heb MUST fail CRC before Deserialize returns.
            byte[] paddedHeb = [.. hebBytes, 0xAA, 0xBB, 0xCC, 0xDD];
            using var paddedStream = new MemoryStream();
            HepPackageWriter.PackEntriesV2(
                [("game.heb", paddedHeb)],
                paddedStream,
                new HepWriteOptions { Compress = false },
                includesPrebuiltBytecode: true);
            byte[] tamperedRaw = paddedStream.ToArray();
            paddedStream.Position = 0;
            ArchiveEntryDescriptor hebDesc;
            using (var inspectVfs = new HepArchiveVfs(paddedStream, "inspect.hep", leaveOpen: true))
            {
                Assert.True(inspectVfs.TryGetDescriptor("game.heb", out hebDesc));
            }

            // Flip the very last trailing byte (never read by SourceMap parser — only caught by VerifyToEnd!).
            tamperedRaw[checked((int)hebDesc.PayloadOffset) + paddedHeb.Length - 1] ^= 0xFF;
            using var tamperedMs = new MemoryStream(tamperedRaw, writable: false);
            using var tamperedVfs = new HepArchiveVfs(tamperedMs, "tampered.hep");
            using BoundedCrcDecompressionStream entryStream = tamperedVfs.OpenEntryStream("game.heb");
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(entryStream));
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    private static byte[] ReadAllChunked(Stream stream, int chunkSize)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[chunkSize];
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            ms.Write(buf, 0, read);
        }

        return ms.ToArray();
    }

    private static byte[] DeflateCompress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }

        return ms.ToArray();
    }

    private static byte[] BuildRawV1Archive(
        IReadOnlyList<(string Path, ulong Offset, ulong StoredLen, ulong UncompLen, uint Crc, byte CompFlag)> entries,
        byte[] payloadBlob)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[ArchivePackageHeader.SizeInBytes]);
        ms.Write(payloadBlob);
        ulong idxOff = (ulong)ms.Position;
        Span<byte> lenBuf = stackalloc byte[4];
        Span<byte> fixedBuf = stackalloc byte[29];
        foreach (var e in entries)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(e.Path);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, pathBytes.Length);
            ms.Write(lenBuf);
            ms.Write(pathBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[0..8], e.Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[8..16], e.StoredLen);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[16..24], e.UncompLen);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedBuf[24..28], e.Crc);
            fixedBuf[28] = e.CompFlag;
            ms.Write(fixedBuf);
        }

        ulong idxLen = (ulong)ms.Position - idxOff;
        byte[] result = ms.ToArray();
        ArchivePackageHeader.Create((uint)entries.Count, idxOff, idxLen).WriteTo(result);
        return result;
    }

    private static byte[] BuildRawV2Archive(
        IReadOnlyList<(string Path, ulong Offset, ulong StoredLen, ulong UncompLen, uint Crc, HepCompressionMethod Method, HepEntryFlags Flags)> entries,
        byte[] payloadBlob)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[HepHeaderV2.SizeInBytes]);
        ms.Write(payloadBlob);
        ulong idxOff = (ulong)ms.Position;
        ulong totalUncomp = 0;
        Span<byte> lenBuf = stackalloc byte[4];
        Span<byte> fixedBuf = stackalloc byte[30];
        foreach (var e in entries)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(e.Path);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, pathBytes.Length);
            ms.Write(lenBuf);
            ms.Write(pathBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[0..8], e.Offset);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[8..16], e.StoredLen);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedBuf[16..24], e.UncompLen);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedBuf[24..28], e.Crc);
            fixedBuf[28] = (byte)e.Method;
            fixedBuf[29] = (byte)e.Flags;
            ms.Write(fixedBuf);
            unchecked { totalUncomp += e.UncompLen; }
        }

        ulong idxLen = (ulong)ms.Position - idxOff;
        ulong trailerOff = (ulong)ms.Position;
        byte[] prefix = ms.ToArray();
        HepHeaderV2.Create(
            HepV2Flags.None,
            (uint)entries.Count,
            0,
            0,
            0,
            0,
            idxOff,
            idxLen,
            totalUncomp,
            trailerOff).WriteTo(prefix);

        using var final = new MemoryStream();
        final.Write(prefix);
        new HepTrailerV2(HepHashAlgorithm.Sha512, HepSignatureAlgorithm.None, 0, SHA512.HashData(prefix)).WriteTo(final);
        return final.ToArray();
    }
}
