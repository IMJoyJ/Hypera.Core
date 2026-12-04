using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class SaveStateSlotStoreTests : IDisposable
{
    private readonly string _tempRoot;

    public SaveStateSlotStoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "hypera_savestate_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static EmueraEngine CreateGameEngine(string erb, long gameCode, string gameTitle)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.ApplyGameData(CreateMinimalGameData(gameCode, gameTitle, 100));
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        for (int i = 0; i < 10 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(100_000);
        }

        return engine;
    }

    private static GameData CreateMinimalGameData(long code, string title, long version) =>
        new()
        {
            GameBase = new GameBaseData { Code = code, Title = title, Version = version },
            ReplaceConfig = ReplaceConfiguration.Default,
            RenameDictionary = new Dictionary<string, string>(),
            VariableSizes = new Dictionary<string, int[]>(),
            NameTables = new Dictionary<string, CsvNameTable>(),
            ItemPrices = [],
            Characters = new Dictionary<int, CharacterTemplate>(),
            SpCharacters = new Dictionary<int, CharacterTemplate>(),
            ErdDefinitions = [],
            VarExtDefinitions = [],
            Resources = ResourceCatalog.Empty,
        };

    [Fact]
    public void GameIdentity_DeterministicAndFilesystemSafe()
    {
        string key1 = SaveStateGameIdentity.ComputeGameKey(new GameBaseData { Code = 7153, Title = "eraOCG2: Duel/Edition?" });
        string key2 = SaveStateGameIdentity.ComputeGameKey(new GameBaseData { Code = 7153, Title = "eraOCG2: Duel/Edition?" });
        string keyOther = SaveStateGameIdentity.ComputeGameKey(new GameBaseData { Code = 7154, Title = "eraOCG2: Duel/Edition?" });
        string keyUnicode = SaveStateGameIdentity.ComputeGameKey(new GameBaseData { Code = 42, Title = "日本語タイトル" });

        Assert.Equal(key1, key2);
        Assert.NotEqual(key1, keyOther);
        Assert.DoesNotContain('/', key1);
        Assert.DoesNotContain('\\', key1);
        Assert.DoesNotContain(':', key1);
        Assert.DoesNotContain('?', key1);
        Assert.StartsWith("g7153_", key1, StringComparison.Ordinal);
        Assert.StartsWith("g42_", keyUnicode, StringComparison.Ordinal);

        // Windows reserved device names get neutralized cleanly.
        string sanitizedReserved = SaveStateGameIdentity.SanitizeGameKeyForPath("CON");
        Assert.NotEqual("CON", sanitizedReserved, StringComparer.OrdinalIgnoreCase);

        // Path traversal is strictly rejected.
        Assert.Throws<UnauthorizedAccessException>(() => SaveStateGameIdentity.SanitizeGameKeyForPath("../escape"));
        Assert.Throws<UnauthorizedAccessException>(() => SaveStateGameIdentity.SanitizeGameKeyForPath("game/sub"));
        Assert.Throws<UnauthorizedAccessException>(() => SaveStateGameIdentity.SanitizeGameKeyForPath(@"game\sub"));
        Assert.Throws<ArgumentException>(() => SaveStateGameIdentity.SanitizeGameKeyForPath("   "));
    }

    [Fact]
    public async Task DiskStore_TenSlots_MultiGameIsolation_AtomicOverwrite_AndFastPeek()
    {
        const string erbA = """
@MAIN
DAY = 7
FLAG:0 = 101
PRINTL Game A Prompt
INPUT
RETURN
""";
        const string erbB = """
@MAIN
DAY = 99
FLAG:0 = 202
PRINTL Game B Prompt
INPUT
RETURN
""";

        using EmueraEngine gameA = CreateGameEngine(erbA, 1001, "Alpha Game");
        using EmueraEngine gameB = CreateGameEngine(erbB, 2002, "Beta Game");

        string keyA = gameA.ComputeGameKey();
        string keyB = gameB.ComputeGameKey();
        Assert.NotEqual(keyA, keyB);

        var store = new DiskSaveStateSlotStore(_tempRoot);

        // Initially all 10 slots empty for both games.
        IReadOnlyList<SaveStateSlotInfo> emptySlots = await store.ListSlotsAsync(keyA, slotCount: 10);
        Assert.Equal(10, emptySlots.Count);
        Assert.All(emptySlots, s => Assert.False(s.Exists));

        // Save slots 0 and 9 for Game A, and slot 0 for Game B.
        byte[] aSlot0 = gameA.ExportSaveState(new SaveStateCaptureOptions { Summary = "Alpha Slot 0" });
        byte[] aSlot9 = gameA.ExportSaveState(new SaveStateCaptureOptions { Summary = "Alpha Slot 9" });
        byte[] bSlot0 = gameB.ExportSaveState(new SaveStateCaptureOptions { Summary = "Beta Slot 0" });

        await store.SaveSlotAsync(keyA, 0, aSlot0);
        await store.SaveSlotAsync(keyA, 9, aSlot9);
        await store.SaveSlotAsync(keyB, 0, bSlot0);

        // Verify expected on-disk directory layout: <root>/savestates/<gameKey>/slot_{0..9}.hss
        string expectedPathA0 = Path.Combine(_tempRoot, "savestates", keyA, "slot_0.hss");
        string expectedPathB0 = Path.Combine(_tempRoot, "savestates", keyB, "slot_0.hss");
        Assert.True(File.Exists(expectedPathA0));
        Assert.True(File.Exists(expectedPathB0));

        // Atomic overwrite of Game A slot 0 with updated summary and zero leftover .tmp files.
        byte[] aSlot0Updated = gameA.ExportSaveState(new SaveStateCaptureOptions { Summary = "Alpha Slot 0 v2" });
        await store.SaveSlotAsync(keyA, 0, aSlot0Updated);
        Assert.Empty(Directory.GetFiles(Path.Combine(_tempRoot, "savestates", keyA), "*.tmp"));

        IReadOnlyList<SaveStateSlotInfo> listA = await store.ListSlotsAsync(keyA, slotCount: 10);
        Assert.True(listA[0].Exists);
        Assert.False(listA[0].IsCorrupt);
        Assert.Equal("Alpha Slot 0 v2", listA[0].Metadata!.Summary);
        Assert.Equal(7L, listA[0].Metadata!.DayValue);
        Assert.Equal(1001L, listA[0].Metadata!.GameCode);
        Assert.True(listA[0].Metadata!.UncompressedPayloadBytes > 0);
        Assert.False(listA[1].Exists);
        Assert.True(listA[9].Exists);
        Assert.Equal("Alpha Slot 9", listA[9].Metadata!.Summary);

        // Multi-game isolation: Game B slot 0 is completely unaffected by Game A writes/deletes.
        IReadOnlyList<SaveStateSlotInfo> listB = await store.ListSlotsAsync(keyB, slotCount: 10);
        Assert.True(listB[0].Exists);
        Assert.Equal("Beta Slot 0", listB[0].Metadata!.Summary);
        Assert.Equal(99L, listB[0].Metadata!.DayValue);
        Assert.False(listB[9].Exists);

        // Load & verify bytes match exactly.
        byte[]? loadedB0 = await store.LoadSlotAsync(keyB, 0);
        Assert.NotNull(loadedB0);
        Assert.Equal(bSlot0, loadedB0);
        Assert.Null(await store.LoadSlotAsync(keyB, 5));

        // Corrupt one slot file on disk and ensure ListSlotsAsync reports IsCorrupt without crashing healthy slots.
        string corruptSlot3 = store.GetSlotFilePath(keyA, 3);
        await File.WriteAllBytesAsync(corruptSlot3, "NOT_A_VALID_HSS_FILE"u8.ToArray());
        IReadOnlyList<SaveStateSlotInfo> listWithCorrupt = await store.ListSlotsAsync(keyA, slotCount: 10);
        Assert.True(listWithCorrupt[0].Exists && !listWithCorrupt[0].IsCorrupt);
        Assert.True(listWithCorrupt[3].Exists && listWithCorrupt[3].IsCorrupt);
        Assert.Null(listWithCorrupt[3].Metadata);

        // Delete works and is isolated.
        Assert.True(await store.DeleteSlotAsync(keyA, 0));
        Assert.False(await store.DeleteSlotAsync(keyA, 0));
        Assert.Null(await store.LoadSlotAsync(keyA, 0));
        Assert.NotNull(await store.LoadSlotAsync(keyB, 0));
    }

    [Fact]
    public async Task InMemoryStore_MultiGameIsolation_AndRoundTrip()
    {
        const string erb = """
@MAIN
FLAG:0 = 55
INPUT
RETURN
""";
        using EmueraEngine engine = CreateGameEngine(erb, 777, "MemGame");
        var store = new InMemorySaveStateSlotStore();
        string key1 = engine.ComputeGameKey();
        const string key2 = "g888_other_abcdef012345";

        byte[] hss = engine.ExportSaveState(new SaveStateCaptureOptions { Summary = "InMem Snapshot" });
        await store.SaveSlotAsync(key1, 2, hss);

        // Mutating caller buffer after SaveSlotAsync does not corrupt store.
        hss[0] = 0x00;

        IReadOnlyList<SaveStateSlotInfo> slots1 = await store.ListSlotsAsync(key1, 10);
        IReadOnlyList<SaveStateSlotInfo> slots2 = await store.ListSlotsAsync(key2, 10);

        Assert.True(slots1[2].Exists);
        Assert.Equal("InMem Snapshot", slots1[2].Metadata!.Summary);
        Assert.False(slots2[2].Exists);

        byte[]? loaded = await store.LoadSlotAsync(key1, 2);
        Assert.NotNull(loaded);
        Assert.Equal((byte)'H', loaded![0]);
        Assert.True(await store.DeleteSlotAsync(key1, 2));
        Assert.False(await store.DeleteSlotAsync(key1, 2));
    }

    [Fact]
    public async Task DiskStore_RejectsPathTraversalAndOutOfRangeSlots()
    {
        var store = new DiskSaveStateSlotStore(_tempRoot, maxSlotCount: 10);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.SaveSlotAsync("../evil", 0, new byte[] { 1, 2, 3, 4 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveSlotAsync("g1_ok_000000000000", -1, new byte[] { 1, 2, 3, 4 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveSlotAsync("g1_ok_000000000000", 10, new byte[] { 1, 2, 3, 4 }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveSlotAsync("g1_ok_000000000000", 0, ReadOnlyMemory<byte>.Empty));
    }
}
