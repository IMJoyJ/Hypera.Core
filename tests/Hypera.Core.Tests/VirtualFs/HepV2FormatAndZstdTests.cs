using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.VirtualFs;

public sealed class HepV2FormatAndZstdTests
{
    static HepV2FormatAndZstdTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void HepHeaderV2_HasExact80ByteAlignedLayoutAndRoundTrips()
    {
        Assert.Equal(80, HepHeaderV2.SizeInBytes);
        Assert.Equal(2, HepHeaderV2.CurrentVersion);
        Assert.Equal(HepHeaderV2.ExpectedMagic, BinaryPrimitives.ReadUInt32LittleEndian("HEPK"u8));

        HepV2Flags flags = HepV2Flags.IncludesPrebuiltBytecode
            | HepV2Flags.CompiledOnly
            | HepV2Flags.HasZstdDictionary
            | HepV2Flags.HasManifest
            | HepV2Flags.IndexCompressed
            | HepV2Flags.HasPlugins
            | HepV2Flags.HasSignature;

        HepHeaderV2 original = HepHeaderV2.Create(
            flags: flags,
            entryCount: 42,
            dictOffset: 1024,
            dictByteLength: 32768,
            manifestOffset: 33792,
            manifestByteLength: 512,
            indexOffset: 34304,
            indexByteLength: 2048,
            totalUncompressedBytes: 987654321UL,
            trailerOffset: 36352);

        byte[] raw = new byte[HepHeaderV2.SizeInBytes];
        original.WriteTo(raw);

        Assert.Equal("HEPK"u8.ToArray(), raw[0..4]);
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4, 2)));
        Assert.Equal((ushort)80, BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(6, 2)));
        Assert.Equal((uint)flags, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8, 4)));
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(12, 4)));
        Assert.Equal(1024UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(16, 8)));
        Assert.Equal(32768UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(24, 8)));
        Assert.Equal(33792UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(32, 8)));
        Assert.Equal(512UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(40, 8)));
        Assert.Equal(34304UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(48, 8)));
        Assert.Equal(2048UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(56, 8)));
        Assert.Equal(987654321UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(64, 8)));
        Assert.Equal(36352UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(72, 8)));

        Assert.True(HepHeaderV2.TryRead(raw, out HepHeaderV2 decoded));
        Assert.Equal(original, decoded);

        // Wrong HeaderSize must fail TryRead
        byte[] badHeaderSize = (byte[])raw.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badHeaderSize.AsSpan(6, 2), 64);
        Assert.False(HepHeaderV2.TryRead(badHeaderSize, out _));
    }

    [Fact]
    public void HepV1_ReadOnlyBackwardCompatibility_RoundTripsDeflateStoredAndDirectoryMarkers()
    {
        byte[] repeatedScript = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("PRINTL Legacy v1 test line\r\n", 200)));
        byte[] smallRaw = [1, 2, 3, 4];
        byte[] fakeHeb = [0x48, 0x45, 0x42, 0x43, 3, 0, 0, 0];

        using var ms = new MemoryStream();
        ArchivePackageHeader v1Header = HepPackageWriter.PackEntriesV1(
            [
                ("ERB/Main.erb", repeatedScript),
                ("data/tiny.bin", smallRaw),
                ("game.heb", fakeHeb),
                ("resources/EMPTY_DIR/", []),
            ],
            ms,
            compress: true,
            includesPrebuiltBytecode: true);

        Assert.Equal((ushort)1, v1Header.Version);
        Assert.True(v1Header.Flags.HasFlag(ArchivePackageFlags.DeflateCompressed));
        Assert.True(v1Header.Flags.HasFlag(ArchivePackageFlags.IncludesPrebuiltBytecode));

        ms.Position = 0;
        using var vfs = new HepArchiveVfs(ms, "legacy.hep", leaveOpen: true);
        Assert.Equal((ushort)1, vfs.FormatVersion);
        Assert.Null(vfs.HeaderV2);
        Assert.Null(vfs.Manifest);
        Assert.Null(vfs.Trailer);
        Assert.True(vfs.HasPrebuiltBytecode);
        Assert.False(vfs.HasZstdDictionary);
        Assert.True(vfs.DirectoryExists("resources/EMPTY_DIR"));
        Assert.Equal(repeatedScript, vfs.ReadAllBytes("erb/main.erb"));
        Assert.Equal(smallRaw, vfs.ReadAllBytes("data/tiny.bin"));
        Assert.Equal(fakeHeb, vfs.ReadAllBytes("game.heb"));

        Assert.True(vfs.TryGetDescriptor("erb/main.erb", out ArchiveEntryDescriptor erbDesc));
        Assert.Equal(HepCompressionMethod.Deflate, erbDesc.CompressionMethod);
        Assert.True(erbDesc.IsCompressed);

        // Validator accepts v1 when signature not required, rejects when RequireSignature = true
        ms.Position = 0;
        HepArchiveValidationResult v1Ok = HepArchiveValidator.ValidateStream(ms);
        Assert.True(v1Ok.IsValid);
        Assert.Equal((ushort)1, v1Ok.FormatVersion);

        ms.Position = 0;
        HepArchiveValidationResult v1SigRequired = HepArchiveValidator.ValidateStream(ms, new HepReadOptions { RequireSignature = true });
        Assert.False(v1SigRequired.IsValid);
    }

    [Fact]
    public void HepV2_PrecompressedMediaAlwaysStored_AndLargeEntriesUsePlainZstd_NeverDeflate()
    {
        // Even highly compressible repeating bytes inside media extensions MUST be Stored (0) for zero-decompression Range streaming!
        byte[] compressibleMedia = new byte[16 * 1024];
        Array.Fill(compressibleMedia, (byte)'A');

        string[] mediaPaths =
        [
            "resources/a.webp", "resources/b.png", "resources/c.jpg", "resources/d.jpeg",
            "resources/e.gif", "sound/f.mp3", "sound/g.ogg", "sound/h.opus",
            "sound/i.m4a", "sound/j.aac", "sound/k.flac", "video/l.mp4",
        ];

        // Large entry (> 64 KiB) uses plain Zstd (2)
        byte[] largeHeb = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("HYPERA_BYTECODE_PAYLOAD_BLOCK_0123456789\n", 3000)));
        Assert.True(largeHeb.Length > 64 * 1024);

        var entries = new List<(string, byte[])>
        {
            ("game.heb", largeHeb),
            ("resources/empty_slot.dat", []),
            ("resources/empty_folder/", []),
        };
        foreach (string p in mediaPaths)
        {
            entries.Add((p, compressibleMedia));
        }

        using var ms = new MemoryStream();
        HepHeaderV2 header = HepPackageWriter.PackEntriesV2(
            entries,
            ms,
            HepWriteOptions.Default,
            includesPrebuiltBytecode: true);

        Assert.Equal((ushort)2, header.Version);
        Assert.Equal((ushort)80, header.HeaderSize);

        ms.Position = 0;
        using var vfs = new HepArchiveVfs(ms, "media.hep", leaveOpen: true);
        Assert.Equal((ushort)2, vfs.FormatVersion);
        Assert.True(vfs.VerifyIntegrityDigest());
        Assert.True(vfs.DirectoryExists("resources/empty_folder"));
        Assert.Empty(vfs.ReadAllBytes("resources/empty_slot.dat"));

        foreach (ArchiveEntryDescriptor desc in vfs.Entries)
        {
            Assert.NotEqual(HepCompressionMethod.Deflate, desc.CompressionMethod);
        }

        foreach (string p in mediaPaths)
        {
            Assert.True(vfs.TryGetDescriptor(p, out ArchiveEntryDescriptor desc));
            Assert.Equal(HepCompressionMethod.Stored, desc.CompressionMethod);
            Assert.False(desc.IsCompressed);
            Assert.Equal((ulong)compressibleMedia.Length, desc.StoredByteLength);
            Assert.Equal(compressibleMedia, vfs.ReadAllBytes(p));
        }

        Assert.True(vfs.TryGetDescriptor("game.heb", out ArchiveEntryDescriptor hebDesc));
        Assert.Equal(HepCompressionMethod.Zstd, hebDesc.CompressionMethod);
        Assert.True(hebDesc.EntryFlags.HasFlag(HepEntryFlags.PrebuiltBytecode));
        Assert.True(hebDesc.StoredByteLength < hebDesc.UncompressedByteLength);
        Assert.Equal(largeHeb, vfs.ReadAllBytes("game.heb"));
    }

    [Fact]
    public void HepV2_AutoTrainedZstdDictionary_AchievesStrictNetCompressionGainAndRoundTrips()
    {
        // Build an Era-like game corpus of 120 small CSV/ERD/ALS files (~1.5 KB each, ~180 KB total)
        // sharing realistic Era vocabulary so per-file plain Zstd repeats headers while a trained dict shrinks total bytes!
        var entries = new List<(string Path, byte[] Data)>();
        for (int i = 0; i < 120; i++)
        {
            var sb = new StringBuilder(1600);
            sb.AppendLine($"; Era Character Definition Template #{i:D4} — Hypera Dictionary Corpus");
            sb.AppendLine($"番号,{i}");
            sb.AppendLine($"名前,キャラクター_{i:D4}");
            sb.AppendLine($"呼び名,キャラ_{i:D4}");
            sb.AppendLine("基礎,体力,2000");
            sb.AppendLine("基礎,気力,1500");
            sb.AppendLine("基礎,精力,1000");
            sb.AppendLine("能力,従順,2");
            sb.AppendLine("能力,欲望,1");
            sb.AppendLine("能力,技巧,3");
            sb.AppendLine("素質,処女,1");
            sb.AppendLine("素質,臆病,1");
            sb.AppendLine("素質,プライド高い,1");
            sb.AppendLine("素質,好奇心,1");
            sb.AppendLine("素質,習得早い,1");
            sb.AppendLine("経験,会話経験,15");
            sb.AppendLine("経験,戦闘経験,40");
            sb.AppendLine("フラグ,初期好感度,100");
            sb.AppendLine("フラグ,イベント進行度,0");
            sb.AppendLine("フラグ,所属ギルド番号,12");
            sb.AppendLine($"CSTR,プロフィール,冒険者ギルド所属の探索者_{i:D4}。魔法学院卒業後に王都へ赴任した。");
            sb.AppendLine($"CSTR,口調テンプレート,敬語ベース_通常パターン_{i % 7}");
            sb.AppendLine($"CSTR,装備プリセット,ミスリルソード/星詠みのローブ/守護の指輪_{i % 5}");
            sb.AppendLine($"CSTR,固有スキル名,アストラル・ブレイク_Lv{(i % 9) + 1}");
            entries.Add(($"csv/Chara{i:D4}.csv", Encoding.UTF8.GetBytes(sb.ToString())));
        }

        // Also include a compiled BytecodeModule to exercise symbol-name feeding into the dictionary trainer!
        BytecodeModule sampleModule = CompileSmallSampleModule();

        using var withDictStream = new MemoryStream();
        HepHeaderV2 dictHeader = HepPackageWriter.PackEntriesV2(
            entries,
            withDictStream,
            new HepWriteOptions
            {
                Compress = true,
                UseAutoDictionary = true,
                CompiledBytecodeModule = sampleModule,
                BuiltAtUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
            });

        using var plainZstdStream = new MemoryStream();
        HepHeaderV2 plainHeader = HepPackageWriter.PackEntriesV2(
            entries,
            plainZstdStream,
            new HepWriteOptions
            {
                Compress = true,
                UseAutoDictionary = false,
                BuiltAtUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
            });

        Assert.True(dictHeader.Flags.HasFlag(HepV2Flags.HasZstdDictionary));
        Assert.True(dictHeader.Flags.HasFlag(HepV2Flags.IndexCompressed));
        Assert.InRange(dictHeader.DictByteLength, 1UL, (ulong)HepZstdDictionaryTrainer.MaxDictionaryBytes);
        Assert.False(plainHeader.Flags.HasFlag(HepV2Flags.HasZstdDictionary));

        // Net archive size WITH dictionary + dict payloads MUST be strictly smaller than plain Zstd!
        Assert.True(
            withDictStream.Length < plainZstdStream.Length,
            $"Expected dictionary archive ({withDictStream.Length} B) < plain Zstd archive ({plainZstdStream.Length} B).");

        // Verify full roundtrip & ZstdWithDict descriptors
        withDictStream.Position = 0;
        using var vfs = new HepArchiveVfs(withDictStream, "dict_game.hep", leaveOpen: true);
        Assert.True(vfs.HasZstdDictionary);
        Assert.True(vfs.VerifyIntegrityDigest());

        int dictEntryCount = vfs.Entries.Count(e => e.CompressionMethod == HepCompressionMethod.ZstdWithDict);
        Assert.True(dictEntryCount > 50, $"Expected > 50 entries compressed with ZstdWithDict, got {dictEntryCount}.");

        foreach ((string path, byte[] expected) in entries)
        {
            Assert.Equal(expected, vfs.ReadAllBytes(path));
        }
    }

    [Fact]
    public void HepV2_NetGainGate_RejectsDictionaryWhenTinyOrIncompressibleGameWouldRegressSize()
    {
        // 18 small files (~2 KB each = 36 KB) of deterministic high-entropy bytes labeled .txt:
        // passes count (>=16) and byte (>=32 KB) thresholds, but a 32-64 KB dictionary cannot save bytes!
        var rng = new Random(123456);
        var entries = new List<(string Path, byte[] Data)>();
        for (int i = 0; i < 18; i++)
        {
            byte[] buf = new byte[2048];
            rng.NextBytes(buf);
            entries.Add(($"data/chunk_{i:D2}.txt", buf));
        }

        using var autoStream = new MemoryStream();
        HepHeaderV2 autoHeader = HepPackageWriter.PackEntriesV2(
            entries,
            autoStream,
            new HepWriteOptions
            {
                Compress = true,
                UseAutoDictionary = true,
                BuiltAtUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
            });

        using var noDictStream = new MemoryStream();
        _ = HepPackageWriter.PackEntriesV2(
            entries,
            noDictStream,
            new HepWriteOptions
            {
                Compress = true,
                UseAutoDictionary = false,
                BuiltAtUtc = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
            });

        Assert.False(autoHeader.Flags.HasFlag(HepV2Flags.HasZstdDictionary));
        Assert.Equal(0UL, autoHeader.DictOffset);
        Assert.Equal(0UL, autoHeader.DictByteLength);
        Assert.Equal(noDictStream.Length, autoStream.Length);
    }

    [Fact]
    public void HepV2_ManifestJson_ExtractsGameBasePluginsSha512AndCompilerOptionsSummary()
    {
        BytecodeModule module = CompileSmallSampleModule();
        byte[] hebBytes = BytecodeSerializer.Serialize(module);

        // Shift-JIS GameBase.csv to verify encoding detection in manifest extraction
        string gameBaseText =
            "コード,777001\r\n" +
            "バージョン,1200\r\n" +
            "バージョン名,1.2.0-rc1\r\n" +
            "タイトル,テスト幻想物語\r\n" +
            "作者,Hypera Author\r\n";
        byte[] gameBaseSjis = Encoding.GetEncoding(932).GetBytes(gameBaseText);

        byte[] pluginA = Encoding.ASCII.GetBytes("MZ_FAKE_PLUGIN_ALPHA_PAYLOAD_v1");
        byte[] pluginB = Encoding.ASCII.GetBytes("MZ_FAKE_PLUGIN_BETA_PAYLOAD_v2_LONGER");
        string expectedShaA = Convert.ToHexStringLower(SHA512.HashData(pluginA));
        string expectedShaB = Convert.ToHexStringLower(SHA512.HashData(pluginB));

        DateTimeOffset buildTime = new(2026, 12, 3, 12, 34, 56, TimeSpan.Zero);

        using var ms = new MemoryStream();
        HepHeaderV2 header = HepPackageWriter.PackEntriesV2(
            [
                ("CSV/GameBase.csv", gameBaseSjis),
                ("game.heb", hebBytes),
                ("Plugins/Alpha.dll", pluginA),
                ("Plugins/Sub/Beta.dll", pluginB),
                ("Plugins/readme.txt", Encoding.UTF8.GetBytes("not a dll")),
            ],
            ms,
            new HepWriteOptions
            {
                CompiledOnly = true,
                BuiltAtUtc = buildTime,
            },
            includesPrebuiltBytecode: true);

        Assert.True(header.Flags.HasFlag(HepV2Flags.HasManifest));
        Assert.True(header.Flags.HasFlag(HepV2Flags.HasPlugins));
        Assert.True(header.Flags.HasFlag(HepV2Flags.CompiledOnly));
        Assert.True(header.Flags.HasFlag(HepV2Flags.IncludesPrebuiltBytecode));

        ms.Position = 0;
        using var vfs = new HepArchiveVfs(ms, "manifest_test.hep", leaveOpen: true);
        HepPackageManifest? manifest = vfs.Manifest;
        Assert.NotNull(manifest);
        Assert.Equal(1, manifest.SchemaVersion);
        Assert.False(string.IsNullOrWhiteSpace(manifest.CoreVersion));
        Assert.Equal(BytecodeModuleHeader.CurrentVersion, manifest.BytecodeFormatVersion);
        Assert.Equal(buildTime, manifest.BuiltAtUtc);
        Assert.Equal("テスト幻想物語", manifest.Title);
        Assert.Equal("Hypera Author", manifest.Author);
        Assert.Equal("1.2.0-rc1", manifest.GameVersion);
        Assert.Equal(777001L, manifest.GameCode);
        Assert.True(manifest.CompiledOnly);

        Assert.NotNull(manifest.CompilerOptionsSummary);
        Assert.True(manifest.CompilerOptionsSummary.SkiaRealNumericProfile);
        Assert.True(manifest.CompilerOptionsSummary.UseNewRandom);
        Assert.Equal(ReduceArgumentOnLoadFlag.YES.ToString(), manifest.CompilerOptionsSummary.ReduceArgumentOnLoad);

        Assert.Equal(2, manifest.Plugins.Count);
        Assert.Equal("Plugins/Alpha.dll", manifest.Plugins[0].Path);
        Assert.Equal(pluginA.Length, manifest.Plugins[0].Size);
        Assert.Equal(expectedShaA, manifest.Plugins[0].Sha512);
        Assert.Equal("Plugins/Sub/Beta.dll", manifest.Plugins[1].Path);
        Assert.Equal(pluginB.Length, manifest.Plugins[1].Size);
        Assert.Equal(expectedShaB, manifest.Plugins[1].Sha512);

        Assert.True(vfs.TryGetDescriptor("Plugins/Alpha.dll", out ArchiveEntryDescriptor alphaDesc));
        Assert.True(alphaDesc.EntryFlags.HasFlag(HepEntryFlags.PluginBinary));
        Assert.True(vfs.TryGetDescriptor("Plugins/readme.txt", out ArchiveEntryDescriptor readmeDesc));
        Assert.False(readmeDesc.EntryFlags.HasFlag(HepEntryFlags.PluginBinary));
    }

    [Fact]
    public void SingleFileBundleCodec_HyprBndl_SupportsSignedHepV2ZeroCopyRoundTrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_bndl_v2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            HepPqcKeyPair keyPair = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);
            string hepPath = Path.Combine(tempDir, "game.hep");
            string hostPath = Path.Combine(tempDir, "host.bin");
            string exePath = Path.Combine(tempDir, "GameBundle.exe");

            File.WriteAllBytes(hostPath, Encoding.ASCII.GetBytes("FAKE_HOST_APPHOST_STUB_HEADER_BYTES_1234567890"));

            using (var fs = new FileStream(hepPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                HepPackageWriter.PackEntriesV2(
                    [
                        ("CSV/GameBase.csv", Encoding.UTF8.GetBytes("タイトル,BundledV2\nコード,42\n")),
                        ("ERB/Main.erb", Encoding.UTF8.GetBytes("@SYSTEM_TITLE\nPRINTL Bundled\nQUIT\n")),
                    ],
                    fs,
                    new HepWriteOptions
                    {
                        SigningPrivateKey = keyPair.PrivateKey,
                        SigningPublicKey = keyPair.PublicKey,
                        PqcBackend = HepPqcBackend.BouncyCastle,
                    });
            }

            BundleTrailer trailer = SingleFileBundleCodec.PackBundle(hepPath, hostPath, exePath);
            Assert.Equal(BundlePayloadKind.Hep, trailer.PayloadKind);
            Assert.True(SingleFileBundleCodec.TryDetectTrailer(exePath, out BundleTrailer detected));
            Assert.Equal(trailer, detected);

            using Stream payloadStream = SingleFileBundleCodec.OpenPayloadStream(exePath, detected);
            HepArchiveValidationResult validation = HepArchiveValidator.ValidateStream(
                payloadStream,
                new HepReadOptions
                {
                    RequireSignature = true,
                    TrustedPublicKey = keyPair.PublicKey,
                    PqcBackend = HepPqcBackend.BouncyCastle,
                });

            Assert.True(validation.IsValid, validation.ErrorMessage);
            Assert.Equal((ushort)2, validation.FormatVersion);
            Assert.True(validation.IntegrityDigestVerified);
            Assert.True(validation.SignatureVerified);
            Assert.Equal("BundledV2", validation.Manifest?.Title);

            payloadStream.Position = 0;
            using var vfs = new HepArchiveVfs(payloadStream, exePath, leaveOpen: true);
            Assert.Contains("PRINTL Bundled", vfs.ReadAllText("ERB/Main.erb"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static BytecodeModule CompileSmallSampleModule()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_compile_v2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(tempDir, "ERB"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "CSV", "GameBase.csv"), "タイトル,Sample\nコード,1\nバージョン,1\n");
            File.WriteAllText(Path.Combine(tempDir, "ERB", "Main.erb"), "@SYSTEM_TITLE\nPRINTL Hello\nQUIT\n");

            using var vfs = new PhysicalDirectoryVfs(tempDir);
            CompilerOptions compilerOpts = CompilerOptions.Default with
            {
                SkiaRealNumericProfile = true,
                UseNewRandom = true,
                ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES,
            };
            ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
            GameData data = CsvGameDataLoader.Default.Load(vfs, compilerOpts);
            var external = CompilerExternalContext.FromGameData(data, compilerOpts.IgnoreCase);
            var compiler = new ErbProjectCompiler(compilerOpts, external, config, data);
            return compiler.CompileProject(vfs, throwOnError: true).Module;
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
