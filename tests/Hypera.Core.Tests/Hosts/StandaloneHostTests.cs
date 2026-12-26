using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed partial class StandaloneHostTests
{
    [Fact]
    public void OverlayVirtualFileSystem_OverridesLowerFilesUnionsListingsAndLoadsPrebuiltBytecode()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_overlay_test_{Guid.NewGuid():N}");
        string sourceDir = Path.Combine(workDir, "Source");
        string overrideDir = Path.Combine(workDir, "Override");
        string hepPath = Path.Combine(workDir, "game.hep");

        try
        {
            Directory.CreateDirectory(Path.Combine(sourceDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(sourceDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(sourceDir, "resources"));
            Directory.CreateDirectory(Path.Combine(overrideDir, "resources"));

            File.WriteAllText(Path.Combine(sourceDir, "CSV", "GameBase.csv"), "コード,42\nバージョン,1000\nタイトル,OverlayGame\n");
            File.WriteAllText(Path.Combine(sourceDir, "emuera.config"), "ウィンドウ幅:800\nウィンドウ高さ:600\n");
            File.WriteAllText(Path.Combine(sourceDir, "resources", "base.txt"), "from_hep");
            File.WriteAllText(Path.Combine(sourceDir, "resources", "shared.txt"), "lower_version");
            File.WriteAllText(Path.Combine(sourceDir, "ERB", "Title.erb"), "@SYSTEM_TITLE\nPRINTL Overlay OK\nQUIT\n");

            // Compile and pack compiled-only .hep
            using (var srcVfs = new PhysicalDirectoryVfs(sourceDir))
            {
                ConfigLoadResult cfg = ConfigLoader.Default.Load(srcVfs);
                GameData gd = CsvGameDataLoader.Default.Load(srcVfs, cfg.CompilerOptions);
                var compiler = new ErbProjectCompiler(cfg.CompilerOptions, CompilerExternalContext.FromGameData(gd));
                BytecodeModule module = compiler.CompileProject(srcVfs, throwOnError: true).Module;
                byte[] hebBytes = BytecodeSerializer.Serialize(module);
                HepPackageWriter.PackDirectory(
                    sourceDir,
                    hepPath,
                    prebuiltBytecode: hebBytes,
                    compress: true,
                    includeFileFilter: HepPackageWriter.CreateCompiledDistributionFilter());
            }

            // External user overrides
            File.WriteAllText(Path.Combine(overrideDir, "emuera.config"), "ウィンドウ幅:1024\nウィンドウ高さ:720\n");
            File.WriteAllText(Path.Combine(overrideDir, "resources", "shared.txt"), "upper_override");
            File.WriteAllText(Path.Combine(overrideDir, "resources", "extra.txt"), "added_by_user");

            using var lower = new HepArchiveVfs(hepPath);
            using var upper = new PhysicalDirectoryVfs(overrideDir);
            using var overlay = new OverlayVirtualFileSystem(upper, lower, ownsUpper: false, ownsLower: false);

            Assert.Equal("from_hep", overlay.ReadAllText("resources/base.txt"));
            Assert.Equal("upper_override", overlay.ReadAllText("resources/shared.txt"));
            Assert.Equal("added_by_user", overlay.ReadAllText("resources/extra.txt"));

            string[] resFiles = overlay.EnumerateFiles("resources", "*.txt", recursive: true).ToArray();
            Assert.Equal(3, resFiles.Length);
            Assert.Contains("resources/base.txt", resFiles, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("resources/shared.txt", resFiles, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("resources/extra.txt", resFiles, StringComparer.OrdinalIgnoreCase);

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(
                overlay,
                ownsVfs: false,
                options: new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            Assert.True(host.LoadedFromPrebuiltBytecode);
            Assert.Equal(1024, host.Engine.Viewport.LogicalWidth);
            Assert.Equal(720, host.Engine.Viewport.LogicalHeight);
            Assert.Equal("OverlayGame 1.000", host.Engine.FastVariables!.WindowTitle);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void SingleFileBundleCodec_BoundedSubStreamStreamsHepWithoutFullCopy()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_bundle_substream_{Guid.NewGuid():N}");
        string hostPath = Path.Combine(workDir, "host.bin");
        string hepPath = Path.Combine(workDir, "data.hep");
        string outExe = Path.Combine(workDir, "bundled.bin");

        try
        {
            Directory.CreateDirectory(workDir);
            File.WriteAllBytes(hostPath, new byte[4096]);
            using (var fs = new FileStream(hepPath, FileMode.Create, FileAccess.ReadWrite))
            {
                HepPackageWriter.PackEntries(
                    [
                        ("CSV/GameBase.csv", "タイトル,StreamTest\n"u8.ToArray()),
                        ("resources/hello.txt", "Hello BoundedSubStream!"u8.ToArray()),
                    ],
                    fs,
                    compress: true);
            }

            BundleTrailer packed = SingleFileBundleCodec.PackBundle(hepPath, hostPath, outExe);
            Assert.Equal(BundlePayloadKind.Hep, packed.PayloadKind);
            Assert.Equal(4096L, packed.PayloadOffset);

            Assert.True(SingleFileBundleCodec.TryDetectTrailer(outExe, out BundleTrailer detected));
            Assert.Equal(packed, detected);

            using Stream subStream = SingleFileBundleCodec.OpenPayloadStream(outExe, detected);
            using var vfs = new HepArchiveVfs(subStream, outExe, leaveOpen: false);
            Assert.Equal("Hello BoundedSubStream!", vfs.ReadAllText("resources/hello.txt"));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void HepPackageWriter_CompiledDistributionFilterStripsErbSavBinariesAndExtraExcludes()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_filter_test_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string hepPath = Path.Combine(workDir, "compiled.hep");

        try
        {
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(gameDir, "resources"));
            Directory.CreateDirectory(Path.Combine(gameDir, "font"));
            Directory.CreateDirectory(Path.Combine(gameDir, "sav"));
            Directory.CreateDirectory(Path.Combine(gameDir, "資料"));

            File.WriteAllText(Path.Combine(gameDir, "ERB", "Main.erb"), "@SYSTEM_TITLE\nQUIT\n");
            File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "タイトル,FilterTest\n");
            File.WriteAllBytes(Path.Combine(gameDir, "resources", "img.png"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(gameDir, "font", "pixel.ttf"), [4, 5, 6]);
            File.WriteAllText(Path.Combine(gameDir, "emuera.config"), "ウィンドウ幅:800\n");
            File.WriteAllText(Path.Combine(gameDir, "sav", "save00.sav"), "save");
            File.WriteAllBytes(Path.Combine(gameDir, "Emuera.exe"), [0x4D, 0x5A]);
            File.WriteAllBytes(Path.Combine(gameDir, "libwebp.dll"), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(gameDir, "資料", "notes.txt"), "doc");

            Func<string, bool> filter = HepPackageWriter.CreateCompiledDistributionFilter(["資料"]);
            HepPackageWriter.PackDirectory(
                gameDir,
                hepPath,
                prebuiltBytecode: new byte[] { 0x48, 0x45, 0x42, 0x43 },
                compress: true,
                includeFileFilter: filter);

            using var vfs = new HepArchiveVfs(hepPath);
            Assert.True(vfs.FileExists("game.heb"));
            Assert.True(vfs.FileExists("CSV/GameBase.csv"));
            Assert.True(vfs.FileExists("resources/img.png"));
            Assert.True(vfs.FileExists("font/pixel.ttf"));
            Assert.True(vfs.FileExists("emuera.config"));

            Assert.False(vfs.FileExists("ERB/Main.erb"));
            Assert.False(vfs.FileExists("sav/save00.sav"));
            Assert.False(vfs.FileExists("Emuera.exe"));
            Assert.False(vfs.FileExists("libwebp.dll"));
            Assert.False(vfs.FileExists("資料/notes.txt"));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void HepPackageWriter_PreservesEmptyDirectoriesSoEnumFilesReturnsZeroNotMinusOne()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_empty_dir_hep_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "Game");
        string hepPath = Path.Combine(workDir, "game.hep");

        try
        {
            Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
            Directory.CreateDirectory(Path.Combine(gameDir, "resources", "DUEL"));
            Directory.CreateDirectory(Path.Combine(gameDir, "resources", "CHARA"));
            Directory.CreateDirectory(Path.Combine(gameDir, "sav"));

            File.WriteAllText(
                Path.Combine(gameDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                A:0 = ENUMFILES("RESOURCES/DUEL", "-1_DUEL.*")
                A:1 = ENUMFILES("RESOURCES/CHARA", "1_FACE.*")
                A:2 = ENUMFILES("RESOURCES/NONEXISTENT_DIR", "*")
                QUIT
                """);

            using (var srcVfs = new PhysicalDirectoryVfs(gameDir))
            {
                ConfigLoadResult cfg = ConfigLoader.Default.Load(srcVfs);
                GameData gd = CsvGameDataLoader.Default.Load(srcVfs, cfg.CompilerOptions);
                var compiler = new ErbProjectCompiler(cfg.CompilerOptions, CompilerExternalContext.FromGameData(gd));
                byte[] hebBytes = BytecodeSerializer.Serialize(compiler.CompileProject(srcVfs, throwOnError: true).Module);
                HepPackageWriter.PackDirectory(
                    gameDir,
                    hepPath,
                    prebuiltBytecode: hebBytes,
                    compress: true,
                    includeFileFilter: HepPackageWriter.CreateCompiledDistributionFilter());
            }

            using var hepVfs = new HepArchiveVfs(hepPath);
            Assert.True(hepVfs.DirectoryExists("resources/DUEL"));
            Assert.True(hepVfs.DirectoryExists("resources/CHARA"));
            Assert.False(hepVfs.FileExists("resources/DUEL"));
            Assert.Empty(hepVfs.EnumerateFiles("resources/DUEL", "*", recursive: true));
            Assert.False(hepVfs.DirectoryExists("ERB"));
            Assert.False(hepVfs.DirectoryExists("sav"));

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(
                hepVfs,
                ownsVfs: false,
                options: new HyperaGameLoadOptions { AutoStartSystemFlow = true });
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());

            // Existing empty dirs MUST return 0 (falsy in ERB), whereas missing dir returns -1!
            Assert.Equal(0L, host.Engine.FastVariables!.GetInt("A", 0));
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 1));
            Assert.Equal(-1L, host.Engine.FastVariables.GetInt("A", 2));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void HepPackageWriter_PackVfs_OverlayAndHepRepack_PreservesEmptyDirectoriesForEnumFiles()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_overlay_empty_dirs_{Guid.NewGuid():N}");
        string lowerDir = Path.Combine(workDir, "lower");
        string upperDir = Path.Combine(workDir, "upper");
        string hepPath1 = Path.Combine(workDir, "overlay.hep");
        string hepPath2 = Path.Combine(workDir, "repacked.hep");

        try
        {
            Directory.CreateDirectory(Path.Combine(lowerDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(lowerDir, "resources", "CHARA"));
            Directory.CreateDirectory(Path.Combine(lowerDir, "resources", "DUEL"));
            Directory.CreateDirectory(Path.Combine(lowerDir, "resources", "ROOMS"));
            Directory.CreateDirectory(Path.Combine(lowerDir, "sav"));
            File.WriteAllBytes(Path.Combine(lowerDir, "resources", "ROOMS", "01_room.png"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(lowerDir, "ERB", "Main.erb"), "@SYSTEM_TITLE\nQUIT\n");

            Directory.CreateDirectory(Path.Combine(upperDir, "ERB"));
            Directory.CreateDirectory(Path.Combine(upperDir, "resources", "CUSTOM_EMPTY"));
            File.WriteAllText(
                Path.Combine(upperDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                A:0 = ENUMFILES("RESOURCES/CHARA", "1001_*")
                A:1 = ENUMFILES("RESOURCES/DUEL", "1001_*")
                A:2 = ENUMFILES("RESOURCES/CUSTOM_EMPTY", "*")
                A:3 = ENUMFILES("RESOURCES/ROOMS", "*_room.*", 0)
                A:4 = ENUMFILES("RESOURCES", "*_room.*", 1)
                A:5 = ENUMFILES("RESOURCES/MISSING_DIR", "*")
                QUIT
                """);

            using (var upperVfs = new PhysicalDirectoryVfs(upperDir))
            using (var lowerVfs = new PhysicalDirectoryVfs(lowerDir))
            using (var overlay = new OverlayVirtualFileSystem(upperVfs, lowerVfs, ownsUpper: false, ownsLower: false))
            {
                ConfigLoadResult cfg = ConfigLoader.Default.Load(overlay);
                GameData gd = CsvGameDataLoader.Default.Load(overlay, cfg.CompilerOptions);
                var compiler = new ErbProjectCompiler(cfg.CompilerOptions, CompilerExternalContext.FromGameData(gd));
                byte[] hebBytes = BytecodeSerializer.Serialize(compiler.CompileProject(overlay, throwOnError: true).Module);
                using var fs1 = new FileStream(hepPath1, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                HepPackageWriter.PackVfs(
                    overlay,
                    fs1,
                    prebuiltBytecode: hebBytes,
                    compress: true,
                    includeFileFilter: HepPackageWriter.CreateCompiledDistributionFilter());
            }

            // Also verify repacking from HepArchiveVfs preserves empty directories
            using (var hep1 = new HepArchiveVfs(hepPath1))
            {
                Assert.True(hep1.DirectoryExists("resources/CHARA"));
                Assert.True(hep1.DirectoryExists("resources/DUEL"));
                Assert.True(hep1.DirectoryExists("resources/CUSTOM_EMPTY"));
                Assert.False(hep1.DirectoryExists("sav"));
                Assert.Single(hep1.EnumerateFiles("resources/ROOMS", "*_room.*", recursive: false));
                Assert.Single(hep1.EnumerateFiles("resources", "*_room.*", recursive: true));

                using var fs2 = new FileStream(hepPath2, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                HepPackageWriter.PackVfs(hep1, fs2, compress: true);
            }

            using var hep2 = new HepArchiveVfs(hepPath2);
            Assert.True(hep2.DirectoryExists("resources/CHARA"));
            Assert.True(hep2.DirectoryExists("resources/DUEL"));
            Assert.True(hep2.DirectoryExists("resources/CUSTOM_EMPTY"));

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(
                hep2,
                ownsVfs: false,
                options: new HyperaGameLoadOptions { AutoStartSystemFlow = true });
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());

            Assert.Equal(0L, host.Engine.FastVariables!.GetInt("A", 0));
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 1));
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 2));
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 3));
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 4));
            Assert.Equal(-1L, host.Engine.FastVariables.GetInt("A", 5));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void InMemoryWritableStorage_IsolatesAllRuntimeWritesEnforcesQuotaAndTracksDirtyDeltas()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mem_storage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "emuera.config"),
                "セーブデータをSAVフォルダ内に作成する:YES\nLOADTEXTとSAVETEXTで使える拡張子:txt\n");
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                FLAG:1 = 777
                GLOBAL:2 = 888
                SAVEDATA 0, "MemSave"
                SAVEGLOBAL
                SAVEVAR "vpack", "VarPack", FLAG
                SAVETEXT "deck_alpha", "Deck/mydeck.txt"
                OUTPUTLOG "session.log"
                GCREATE 1, 8, 8
                GCLEAR 1, 0xFFFF0000
                GSAVE 1, 5
                GDISPOSE 1
                A:0 = GLOAD(2, 5)
                A:1 = GWIDTH(2)
                A:2 = ENUMFILES("Deck", "*.txt")
                TSTR:0 '= LOADTEXT("Deck/mydeck.txt")
                FLAG:1 = 0
                LOADVAR "vpack"
                A:3 = FLAG:1
                DELDATA 0
                QUIT
                """);

            var writtenPaths = new List<string>();
            var deletedPaths = new List<string>();
            var storage = new InMemoryWritableStorage(
                storageDescription: "indexeddb://user-42/app-1",
                validTextExtensions: ["txt"],
                maxTotalBytes: 256 * 1024);
            storage.FileWritten += (p, _) => writtenPaths.Add(p);
            storage.FileDeleted += p => deletedPaths.Add(p);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions
                {
                    WritableStorage = storage,
                    AutoStartSystemFlow = true,
                });

            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());

            // 1. Verify ALL runtime writes went to InMemoryWritableStorage — ZERO files written to disk!
            Assert.False(Directory.Exists(Path.Combine(workDir, "sav")));
            Assert.False(Directory.Exists(Path.Combine(workDir, "dat")));
            Assert.False(Directory.Exists(Path.Combine(workDir, "Deck")));
            Assert.False(File.Exists(Path.Combine(workDir, "session.log")));
            Assert.False(File.Exists(Path.Combine(workDir, "img0005.png")));

            // 2. Verify all runtime reads/writes succeeded via IWritableUserStorage
            Assert.Equal(1L, host.Engine.FastVariables!.GetInt("A", 0)); // GLOAD succeeded
            Assert.Equal(8L, host.Engine.FastVariables.GetInt("A", 1));  // GWIDTH == 8
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 2));  // ENUMFILES found Deck/mydeck.txt
            Assert.Equal(777L, host.Engine.FastVariables.GetInt("A", 3)); // LOADVAR restored FLAG:1
            Assert.Equal("deck_alpha", host.Engine.FastVariables.GetStr("TSTR", 0));

            // 3. Verify change hooks & dirty delta batch (ready for async IndexedDB / DB sync!)
            Assert.Contains("sav/save00.sav", writtenPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("sav/save00.sav", deletedPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("sav/global.sav", writtenPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("dat/var_vpack.dat", writtenPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("Deck/mydeck.txt", writtenPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("session.log", writtenPaths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("img0005.png", writtenPaths, StringComparer.OrdinalIgnoreCase);

            IReadOnlyList<(string RelativePath, byte[]? DataOrNullIfDeleted)> delta = storage.DrainDirtyChanges();
            Assert.Contains(delta, static d => d.RelativePath.Equals("sav/save00.sav", StringComparison.OrdinalIgnoreCase) && d.DataOrNullIfDeleted is null);
            Assert.Contains(delta, static d => d.RelativePath.Equals("Deck/mydeck.txt", StringComparison.OrdinalIgnoreCase) && d.DataOrNullIfDeleted is { Length: > 0 });
            Assert.Empty(storage.DrainDirtyChanges());

            // 4. Verify strict quota & path traversal enforcement
            Assert.Throws<UnauthorizedAccessException>(() => storage.WriteAllBytes("/etc/passwd", new byte[] { 1 }));
            Assert.Throws<UnauthorizedAccessException>(() => storage.SaveText("evil.exe", "bad"));
            Assert.Throws<InvalidOperationException>(() => storage.WriteAllBytes("too_big.bin", new byte[300 * 1024]));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void ExistFile_ChecksInMemoryWritableStorage_ReadOnlyAssets_DeletedSaves_AndRejectsTraversal()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_mem_existfile_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(workDir, "resources"));

        try
        {
            File.WriteAllBytes(Path.Combine(workDir, "resources", "card.png"), [0x89, 0x50, 0x4E, 0x47]);
            File.WriteAllText(
                Path.Combine(workDir, "emuera.config"),
                "セーブデータをSAVフォルダ内に作成する:YES\nLOADTEXTとSAVETEXTで使える拡張子:txt\n");
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                A:0 = EXISTFILE("resources/card.png")
                A:1 = EXISTFILE("resources\\card.png")
                FLAG:1 = 777
                GLOBAL:2 = 888
                SAVEDATA 0, "MemSave"
                SAVEGLOBAL
                SAVEVAR "vpack", "VarPack", FLAG
                SAVETEXT "deck_alpha", "Deck/mydeck.txt"
                OUTPUTLOG "session.log"
                GCREATE 1, 8, 8
                GCLEAR 1, 0xFFFF0000
                GSAVE 1, 5
                GDISPOSE 1
                A:2 = EXISTFILE("sav/save00.sav")
                A:3 = EXISTFILE("sav/global.sav")
                A:4 = EXISTFILE("dat/var_vpack.dat")
                A:5 = EXISTFILE("Deck/mydeck.txt")
                A:6 = EXISTFILE("Deck\\mydeck.txt")
                A:7 = EXISTFILE("session.log")
                A:8 = EXISTFILE("img0005.png")
                DELDATA 0
                A:9 = EXISTFILE("sav/save00.sav")
                A:10 = EXISTFILE("Deck/missing.txt")
                A:11 = EXISTFILE("../escape.txt")
                A:12 = EXISTFILE("")
                QUIT
                """);

            var storage = new InMemoryWritableStorage(
                storageDescription: "indexeddb://user-42/existfile-test",
                validTextExtensions: ["txt"],
                maxTotalBytes: 256 * 1024);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions
                {
                    WritableStorage = storage,
                    AutoStartSystemFlow = true,
                });

            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());

            Assert.Equal(1L, host.Engine.FastVariables!.GetInt("A", 0));  // read-only asset
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 1));   // read-only asset with backslash
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 2));   // SAVEDATA in InMemoryWritableStorage
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 3));   // SAVEGLOBAL
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 4));   // SAVEVAR
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 5));   // SAVETEXT
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 6));   // SAVETEXT with backslash
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 7));   // OUTPUTLOG
            Assert.Equal(1L, host.Engine.FastVariables.GetInt("A", 8));   // GSAVE png
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 9));   // deleted save
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 10));  // missing file
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 11));  // traversal path
            Assert.Equal(0L, host.Engine.FastVariables.GetInt("A", 12));  // empty path
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
