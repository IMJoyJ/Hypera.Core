using System.Buffers.Binary;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class SaveStateCodecTests
{
    private static (EmueraEngine Engine, BytecodeModule Module, CompilerMemoryVfs Vfs) CompileEngine(
        string erbSource,
        string? erhSource = null,
        long gameCode = 7153,
        string gameTitle = "SaveStateCodecTest")
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erbSource);
        if (!string.IsNullOrEmpty(erhSource))
        {
            vfs.AddFile("ERB/DEFS.ERH", erhSource);
        }

        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.ApplyGameData(CreateMinimalGameData(gameCode, gameTitle, 200));
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        return (engine, compiled.Module, vfs);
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

    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 20 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    [Fact]
    public void HssCodec_FullRoundTrip_PreservesVariablesContainersConsoleGraphicsSpritesAndAudio()
    {
        const string erh = """
#DIM BIG_SPARSE, 10000
#DIMS BIG_STR_SPARSE, 5000
#DIM GRID2D, 3, 4
#DIM CUBE3D, 2, 2, 2
""";
        const string erb = """
@MAIN
DAY = 14
MONEY = 54321
FLAG:10 = 777
STR:2 '= "Hello-SaveState"
BIG_SPARSE:0 = 11
BIG_SPARSE:9500 = 9999
BIG_STR_SPARSE:4500 '= "FarString"
GRID2D:2:3 = 230
CUBE3D:1:0:1 = 1010
ADDVOIDCHARA
ADDVOIDCHARA
CFLAG:0:5 = 314
CFLAG:1:8 = 271
CSTR:0:1 '= "Heroine"
CALLF DT_CREATE("INVENTORY")
CALLF DT_COLUMN_ADD("INVENTORY", "NAME", "string")
CALLF DT_COLUMN_ADD("INVENTORY", "QTY", "int64")
CALLF DT_ROW_ADD("INVENTORY", "NAME", "Potion", "QTY", 5)
CALLF DT_CREATE("EMPTY_TABLE")
CALLF DT_COLUMN_ADD("EMPTY_TABLE", "TAG", "string")
CALLF XML_DOCUMENT(1, "<root><item id='a'>alpha</item></root>")
CALLF MAP_CREATE("QUESTS")
CALLF MAP_SET("QUESTS", "Q1", "ACTIVE")
GCREATE 20, 6, 4
GCLEAR 20, 0xFF112233
GSETCOLOR 20, 0xFFAABBCC, 2, 1
GSETBRUSH 20, 0xFF445566
GSETPEN 20, 0xFF778899, 3
GSETFONT 20, "MS Gothic", 20, 1
GSAVE 20, 4
SPRITECREATE "ICON_STATIC", 20, 0, 0, 6, 4
SPRITESETPOS "ICON_STATIC", 12, -4
SPRITEANIMECREATE "ICON_ANIM", 6, 4
SPRITEANIMEADDFRAME "ICON_ANIM", 20, 0, 0, 3, 4, 1, 2, 120
SPRITEANIMEADDFRAME "ICON_ANIM", 20, 3, 0, 3, 4, 3, 4, 180
HTML_PRINT "<div rect='10px,20px,120px,40px' color='#334455'><button value='1' title='Tip1'>[1] Go</button></div>"
HTML_PRINT_ISLAND "<p align='center'>Island Overlay</p>", 5
SETBGIMAGE "ICON_STATIC", 2
CBGSETG 20, 5, 6, 3
PRINT [2] PendingChoice
INPUT
FLAG:99 = RAND(100000000) + RESULT
RETURN
""";

        (EmueraEngine src, BytecodeModule module, CompilerMemoryVfs vfs) = CompileEngine(erb, erh);
        using (src)
        {
            StepUntilNotRunning(src);
            Assert.Equal(EngineStepStatus.WaitingInput, src.Status);

            // Exercise BGM + RegisterDecodedFrames static-bitmap sprite + Tooltip state as well.
            src.Audio.PlayBgm("sound/theme.ogg", volume: 72, loop: true);
            using (var bmp = new SKBitmap(2, 2, SKColorType.Bgra8888, SKAlphaType.Premul))
            {
                bmp.Erase(new SKColor(0x10, 0x20, 0x30, 0xFF));
                src.Sprites.RegisterDecodedFrames("MEM_SPRITE", [new DecodedImageFrame(bmp.Copy(), 100)], posX: 7, posY: 9);
            }

            src.ConsoleBuffer.Tooltip = src.ConsoleBuffer.Tooltip with { ActiveText = "HoverTip", DelayMs = 250 };

            // Capture and serialize to .hss bytes.
            DateTimeOffset savedAt = new(2026, 12, 4, 12, 34, 56, TimeSpan.Zero);
            byte[] hssBytes = src.ExportSaveState(new SaveStateCaptureOptions
            {
                Summary = "Codec Full Test",
                SavedAtUtc = savedAt,
            });

            // Verify magic "HSS1" and version 1 directly in header.
            Assert.Equal("HSS1"u8.ToArray(), hssBytes[0..4]);
            Assert.Equal(SaveStateCodec.CurrentFormatVersion, BinaryPrimitives.ReadUInt16LittleEndian(hssBytes.AsSpan(4, 2)));

            // Verify PeekMetadata reads only header without decompressing or consuming the full stream.
            using (var ms = new MemoryStream(hssBytes, writable: false))
            {
                SaveStateMetadata peeked = SaveStateCodec.PeekMetadata(ms);
                Assert.True(ms.Position < hssBytes.Length);
                Assert.Equal(src.ComputeGameKey(), peeked.GameKey);
                Assert.Equal("SaveStateCodecTest", peeked.GameTitle);
                Assert.Equal(7153L, peeked.GameCode);
                Assert.Equal(src.ComputeModuleFingerprint(), peeked.ModuleFingerprint);
                Assert.Equal(SaveStateCodec.CurrentFormatVersion, peeked.FormatVersion);
                Assert.Equal(savedAt, peeked.SavedAtUtc);
                Assert.Equal("Codec Full Test", peeked.Summary);
                Assert.Equal("MAIN", peeked.FunctionName);
                Assert.Equal(14L, peeked.DayValue);
                Assert.True(peeked.UncompressedPayloadBytes > 0);
                Assert.True(hssBytes.Length < peeked.UncompressedPayloadBytes); // Zstd compression active
            }

            // Compute expected deterministic SFMT outcome from src before restoring into dst.
            src.SubmitInput(new InputResponse(src.PendingInputRequest!.GenerationId, IntValue: 5));
            StepUntilNotRunning(src);
            long expectedRandOutcome = src.FastVariables!.GetInt("FLAG", 99);

            // Restore .hss into a completely fresh EmueraEngine instance from the same BytecodeModule.
            using var dst = new EmueraEngine(module, vfs, RuntimeOptions.Default);
            dst.ApplyGameData(CreateMinimalGameData(7153, "SaveStateCodecTest", 200));

            SaveStateRestoreResult restore = dst.ImportSaveState(hssBytes, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
            Assert.True(restore.Succeeded, restore.ErrorMessage);
            Assert.NotNull(restore.Metadata);
            Assert.Equal("Codec Full Test", restore.Metadata!.Summary);

            // Verify all variables (0D/1D/2D/3D/paged sparse int & str).
            Assert.Equal(14L, dst.FastVariables!.GetInt("DAY", 0));
            Assert.Equal(54321L, dst.FastVariables.GetInt("MONEY", 0));
            Assert.Equal(777L, dst.FastVariables.GetInt("FLAG", 10));
            Assert.Equal("Hello-SaveState", dst.FastVariables.GetStr("STR", 2));
            Assert.Equal(11L, dst.FastVariables.GetInt("BIG_SPARSE", 0));
            Assert.Equal(9999L, dst.FastVariables.GetInt("BIG_SPARSE", 9500));
            Assert.Equal(0L, dst.FastVariables.GetInt("BIG_SPARSE", 5000));
            Assert.Equal("FarString", dst.FastVariables.GetStr("BIG_STR_SPARSE", 4500));
            Assert.Equal(230L, dst.FastVariables.GetInt("GRID2D", 2, 3));
            Assert.Equal(1010L, dst.FastVariables.GetInt("CUBE3D", 1, 0, 1));

            // Verify Characters.
            Assert.Equal(2, dst.Characters!.Count);
            Assert.Equal(314L, dst.FastVariables.GetInt("CFLAG", 0, 5));
            Assert.Equal(271L, dst.FastVariables.GetInt("CFLAG", 1, 8));
            Assert.Equal("Heroine", dst.FastVariables.GetStr("CSTR", 0, 1));

            // Verify DataTables (populated + empty), XML, Map.
            Assert.Equal(1L, dst.FastVariables.DataTables.RowLength("INVENTORY"));
            Assert.Equal("Potion", dst.FastVariables.DataTables.GetCellStr("INVENTORY", 0, "NAME", asId: false));
            Assert.Equal(5L, dst.FastVariables.DataTables.GetCellInt("INVENTORY", 0, "QTY", asId: false));
            Assert.NotNull(dst.FastVariables.DataTables.TryGetTable("EMPTY_TABLE"));
            Assert.Equal(0L, dst.FastVariables.DataTables.RowLength("EMPTY_TABLE"));
            Assert.Contains("alpha", dst.FastVariables.Xmls.ToStr(1));
            Assert.Equal("ACTIVE", dst.FastVariables.Maps.Get("QUESTS", "Q1"));

            // Verify Graphics surface pixels, style properties, and GSAVE memory image.
            Assert.True(dst.Graphics.IsCreated(20));
            Assert.Equal(6, dst.Graphics.GetWidth(20));
            Assert.Equal(4, dst.Graphics.GetHeight(20));
            Assert.Equal(0xFF112233L, dst.Graphics.GetColor(20, 0, 0));
            Assert.Equal(0xFFAABBCCL, dst.Graphics.GetColor(20, 2, 1));
            Assert.Equal(0xFF445566L, dst.Graphics.GetBrush(20));
            Assert.Equal(0xFF778899L, dst.Graphics.GetPen(20));
            Assert.Equal(3, dst.Graphics.GetPenWidth(20));
            Assert.Equal("MS Gothic", dst.Graphics.GetFont(20));
            Assert.Equal(20, dst.Graphics.GetFontSize(20));
            Assert.Equal(FontStyleFlags.Bold, dst.Graphics.GetFontStyle(20));
            Assert.True(dst.Graphics.Load(21, 4));
            Assert.Equal(0xFFAABBCCL, dst.Graphics.GetColor(21, 2, 1));

            // Verify Dynamic Sprites (static, animated, memory-decoded).
            Assert.True(dst.Sprites.Exists("ICON_STATIC"));
            Assert.Equal(12, dst.Sprites.GetPosX("ICON_STATIC"));
            Assert.Equal(-4, dst.Sprites.GetPosY("ICON_STATIC"));
            Assert.True(dst.Sprites.TryGetDefinition("ICON_ANIM", out SpriteDefinition animDef));
            Assert.True(animDef.IsAnimated);
            Assert.Equal(2, animDef.Frames.Count);
            Assert.Equal(120, animDef.Frames[0].DelayMs);
            Assert.Equal(180, animDef.Frames[1].DelayMs);
            Assert.True(dst.Sprites.Exists("MEM_SPRITE"));
            Assert.Equal(7, dst.Sprites.GetPosX("MEM_SPRITE"));
            Assert.Equal(0xFF102030u, dst.Sprites.GetColor("MEM_SPRITE", 0, 0));

            // Verify ConsoleBuffer layers, HTML div/button, tooltip, and BGM channel.
            ConsoleScene scene = dst.ConsoleBuffer.CaptureScene();
            Assert.Single(scene.BackgroundImages);
            Assert.Single(scene.CbgLayers);
            Assert.Single(scene.IslandLayers);
            Assert.Equal("HoverTip", scene.Tooltip.ActiveText);
            Assert.Equal(250, scene.Tooltip.DelayMs);
            Assert.Contains(dst.ConsoleBuffer.PhysicalLines, l => l.Parts.Any(p => p.Kind == ConsolePartKind.Div));

            AudioChannelSnapshot bgm = dst.Audio.GetBgmChannel();
            Assert.True(bgm.IsPlaying);
            Assert.Equal("sound/theme.ogg", bgm.VirtualPath);
            Assert.Equal(72, bgm.Volume);
            Assert.True(bgm.IsLooping);

            // Verify resumed execution & exact SFMT determinism!
            Assert.Equal(EngineStepStatus.WaitingInput, dst.Status);
            Assert.NotNull(dst.PendingInputRequest);
            dst.SubmitInput(new InputResponse(dst.PendingInputRequest!.GenerationId, IntValue: 5));
            StepUntilNotRunning(dst);
            Assert.Equal(EngineStepStatus.Completed, dst.Status);
            Assert.Equal(expectedRandOutcome, dst.FastVariables.GetInt("FLAG", 99));
        }
    }

    [Fact]
    public void HssCodec_InvalidVersionCorruptPayloadAndBounds_RejectedCleanly()
    {
        const string erb = """
@MAIN
FLAG:0 = 88
INPUT
RETURN
""";
        (EmueraEngine engine, _, _) = CompileEngine(erb);
        using (engine)
        {
            StepUntilNotRunning(engine);
            byte[] valid = engine.ExportSaveState();

            // 1. Bad magic
            byte[] badMagic = [.. valid];
            badMagic[0] = (byte)'X';
            SaveStateRestoreResult r1 = engine.ImportSaveState(badMagic);
            Assert.False(r1.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.InvalidFormat, r1.FailureReason);

            // 2. Unsupported format version
            byte[] badVer = [.. valid];
            BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
            SaveStateRestoreResult r2 = engine.ImportSaveState(badVer);
            Assert.False(r2.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.UnsupportedFormatVersion, r2.FailureReason);

            // 3. Corrupted compressed payload byte -> CRC-32 / Zstd failure
            byte[] flipped = [.. valid];
            flipped[^1] ^= 0xFF;
            SaveStateRestoreResult r3 = engine.ImportSaveState(flipped);
            Assert.False(r3.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.CorruptPayload, r3.FailureReason);

            // 4. Truncated stream
            SaveStateRestoreResult r4 = engine.ImportSaveState(valid.AsSpan(0, 8));
            Assert.False(r4.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.InvalidFormat, r4.FailureReason);

            // 5. Strict MaxUncompressedPayloadBytes cap rejects oversized payloads before allocation.
            Assert.Throws<SaveStateFormatException>(() => SaveStateCodec.Deserialize(
                valid,
                new SaveStateReadOptions { MaxUncompressedPayloadBytes = 16 }));

            // Live engine state remains completely intact after all failed imports.
            Assert.Equal(88L, engine.FastVariables!.GetInt("FLAG", 0));
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        }
    }

    [Fact]
    public void EngineSaveState_Dispose_IsIdempotentAndRejectsSubsequentRestoreOrSerialize()
    {
        const string erb = """
@MAIN
GCREATE 1, 8, 8
GCLEAR 1, 0xFFFF00FF
INPUT
RETURN
""";
        (EmueraEngine engine, _, _) = CompileEngine(erb);
        using (engine)
        {
            StepUntilNotRunning(engine);
            EngineSaveState state = engine.CaptureSaveState();
            Assert.False(state.IsDisposed);

            state.Dispose();
            state.Dispose(); // idempotent
            Assert.True(state.IsDisposed);

            SaveStateRestoreResult res = engine.RestoreSaveState(state);
            Assert.False(res.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.StateDisposed, res.FailureReason);
            Assert.Throws<ObjectDisposedException>(() => SaveStateCodec.Serialize(state));
        }
    }
}
