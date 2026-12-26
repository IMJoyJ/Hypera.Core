using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Runtime;

/// <summary>
/// Comprehensive end-to-end regression suite verifying every newly wired Emuera/EE runtime
/// built-in expression method and statement instruction.
/// </summary>
public sealed class RuntimeBuiltinCompletenessTests
{
    [Fact]
    public void GetConfig_GetConfigS_And_GetLineStr_ReflectOptionsReplaceAndConfigRawValues()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("CSV/_Replace.csv", """
            システムメニュー0,Start Adventure
            システムメニュー1,Continue Journey
            お金の単位,GP
            DRAWLINE文字,=
            """);
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            A:0 = GETCONFIG("一行の高さ")
            A:1 = GETCONFIG("LineHeight")
            A:2 = GETCONFIG("フォントサイズ")
            A:3 = GETCONFIG("ウィンドウ幅")
            A:4 = GETCONFIG("文字色")
            A:5 = GETCONFIG("PRINTCを並べる数")
            A:6 = GETCONFIG("UPDATECHECKを許可しない")
            A:7 = GETCONFIG("MaxShopItem")
            STR:0 '= GETCONFIGS("システムメニュー0")
            STR:1 '= GETCONFIGS("システムメニュー1")
            STR:2 '= GETCONFIGS("フォント名")
            STR:3 '= GETCONFIGS("お金の単位")
            STR:4 '= GETCONFIGS("DRAWLINE文字")
            STR:5 '= GETLINESTR("-")
            STR:6 '= GETLINESTR("==")
            """);

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        var ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            ext,
            throwOnError: true);

        var runtimeOpts = RuntimeOptions.Default with
        {
            WindowX = 960,
            FontSize = 16,
            LineHeight = 20,
            PrintCPerLine = 4,
            FontName = "TestMono",
            ForeColorRgba = 0x112233FFu,
        };

        using var engine = new EmueraEngine(res.Module, vfs, runtimeOpts);
        var vars = (VariableStore)engine.Variables!;
        engine.ApplyGameData(gameData);
        engine.ConfigureConfigValues(new Dictionary<ConfigCode, object>
        {
            [ConfigCode.ForbidUpdateCheck] = true,
        });
        res.ApplyStaticInitializers(vars);
        new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        EngineStepStatus step = engine.Step(100_000);
        Assert.Equal(EngineStepStatus.Completed, step);

        Assert.Equal(20L, GetInt(vars, "A", 0));
        Assert.Equal(20L, GetInt(vars, "A", 1));
        Assert.Equal(16L, GetInt(vars, "A", 2));
        Assert.Equal(960L, GetInt(vars, "A", 3));
        Assert.Equal(0x112233L, GetInt(vars, "A", 4));
        Assert.Equal(4L, GetInt(vars, "A", 5));
        Assert.Equal(1L, GetInt(vars, "A", 6));
        Assert.Equal(gameData.ReplaceConfig.MaxShopItem, GetInt(vars, "A", 7));

        Assert.Equal("Start Adventure", GetStr(vars, "STR", 0));
        Assert.Equal("Continue Journey", GetStr(vars, "STR", 1));
        Assert.Equal("TestMono", GetStr(vars, "STR", 2));
        Assert.Equal("GP", GetStr(vars, "STR", 3));
        Assert.Equal("=", GetStr(vars, "STR", 4));

        string lineDash = GetStr(vars, "STR", 5);
        string lineEq = GetStr(vars, "STR", 6);
        Assert.True(lineDash.Length >= 40 && lineDash.All(c => c == '-'));
        Assert.True(lineEq.Length >= 40 && lineEq.Length % 2 == 0 && lineEq.All(c => c == '='));
        Assert.True(engine.Glyphs.MeasureTextWidth(lineDash, 16f, "TestMono") <= 960.5f);
        Assert.True(engine.Glyphs.MeasureTextWidth(lineDash + "-", 16f, "TestMono") > 960f);
        Assert.True(engine.Glyphs.MeasureTextWidth(lineEq, 16f, "TestMono") <= 960.5f);
        Assert.True(engine.Glyphs.MeasureTextWidth(lineEq + "==", 16f, "TestMono") > 960f);
    }

    [Fact]
    public void HtmlInspection_GetDisplayLine_TagSplit_IslandClear_And_OutputLog()
    {
        string erb = """
            @MAIN
            #DIMS DYNAMIC TAGS, 16
            #DIM DYNAMIC TAGCOUNT
            PRINTL First Line
            HTML_PRINT "<font color='#FF0000'>Second Line</font>"
            PRINT PendingChunk
            STR:0 '= HTML_POPPRINTINGSTR()
            STR:1 '= HTML_GETPRINTEDSTR(0)
            STR:2 '= HTML_GETPRINTEDSTR(1)
            STR:3 '= GETDISPLAYLINE(0)
            STR:4 '= GETDISPLAYLINE(1)
            STR:5 '= GETDISPLAYLINE(999)
            STR:6 '= HTML_SUBSTRING("<b>HelloWorld</b>", 5)
            A:0 = HTML_STRINGLINES("Alpha<br>Beta<br>Gamma", 400)

            HTML_TAGSPLIT "<font color='#00FF00'>Hi</font>"
            A:1 = RESULT
            STR:7 '= RESULTS:0
            STR:8 '= RESULTS:1
            STR:9 '= RESULTS:2

            HTML_TAGSPLIT "<b>X</b>", TAGS, TAGCOUNT
            A:2 = TAGCOUNT
            STR:10 '= TAGS:1

            HTML_PRINT_ISLAND "<p>Overlay</p>", 5
            A:3 = OUTPUTLOG("custom_run.log", 1)
            HTML_PRINT_ISLAND_CLEAR
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);

        Assert.Contains("PendingChunk", run.GetStr("STR", 0));
        Assert.Contains("Second Line", run.GetStr("STR", 1));
        Assert.Contains("First Line", run.GetStr("STR", 2));
        Assert.Equal("First Line", run.GetStr("STR", 3));
        Assert.Equal("Second Line", run.GetStr("STR", 4));
        Assert.Equal(string.Empty, run.GetStr("STR", 5));
        Assert.Equal("<b>Hello</b>", run.GetStr("STR", 6));
        Assert.Equal(3L, run.GetInt("A", 0));

        Assert.Equal(3L, run.GetInt("A", 1));
        Assert.Equal("<font color='#00FF00'>", run.GetStr("STR", 7));
        Assert.Equal("Hi", run.GetStr("STR", 8));
        Assert.Equal("</font>", run.GetStr("STR", 9));

        Assert.Equal(3L, run.GetInt("A", 2));
        Assert.Equal("X", run.GetStr("STR", 10));

        Assert.Equal(1L, run.GetInt("A", 3));
        Assert.Contains("First Line", run.Engine.LastOutputLog);
        Assert.Contains("Second Line", run.Engine.LastOutputLog);
        Assert.Empty(run.Engine.ConsoleBuffer.CaptureScene().IslandLayers);
    }

    [Fact]
    public void MacroReflection_IsDefined_EnumMacro_EnumFunc_EnumVar_And_HebV3RoundTrip()
    {
        string erh = """
            #DEFINE TEST_MACRO_ALPHA 100
            #DEFINE TEST_MACRO_BETA 200
            #DEFINE OTHER_MACRO_FLAG 1
            #DIM MY_CUSTOM_VAR_ONE
            #DIM YOUR_CUSTOM_VAR_ONE
            """;

        string erb = """
            @FOO_PREFIX_ONE
            RETURN 1

            @FOO_PREFIX_TWO
            RETURN 2

            @BAR_SUFFIX_TWO
            RETURN 3

            @MAIN
            #DIMS DYNAMIC BUF, 16
            A:0 = ISDEFINED("TEST_MACRO_ALPHA")
            A:1 = ISDEFINED("NOT_A_MACRO")
            A:2 = ENUMMACROBEGINSWITH("TEST_MACRO_")
            STR:0 '= RESULTS:0
            STR:1 '= RESULTS:1
            A:3 = ENUMMACROENDSWITH("_FLAG", BUF)
            STR:2 '= BUF:0
            A:4 = ENUMMACROWITH("MACRO")
            A:5 = ENUMFUNCBEGINSWITH("FOO_PREFIX_")
            A:6 = ENUMFUNCENDSWITH("_TWO")
            A:7 = ENUMFUNCWITH("PREFIX")
            A:8 = ENUMVARBEGINSWITH("MY_CUSTOM_VAR_")
            A:9 = ENUMVARENDSWITH("_CUSTOM_VAR_ONE")
            A:10 = ENUMVARWITH("CUSTOM_VAR")
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERH/DEFS.ERH", erh);
        vfs.AddFile("ERB/MAIN.ERB", erb);

        CompilationResult compiled = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        // Round-trip through .heb v3 serializer to verify DefinedMacros persistence.
        byte[] hebBytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(hebBytes);
        Assert.Equal(BytecodeModuleHeader.CurrentVersion, loaded.Header.Version);
        Assert.Contains("TEST_MACRO_ALPHA", loaded.DefinedMacros);

        using var engine = new EmueraEngine(loaded, vfs);
        var vars = (VariableStore)engine.Variables!;
        engine.PushEntryFrame(loaded.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

        Assert.Equal(1L, GetInt(vars, "A", 0));
        Assert.Equal(0L, GetInt(vars, "A", 1));
        Assert.Equal(2L, GetInt(vars, "A", 2));
        string[] foundMacros = [GetStr(vars, "STR", 0), GetStr(vars, "STR", 1)];
        Assert.Contains("TEST_MACRO_ALPHA", foundMacros, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("TEST_MACRO_BETA", foundMacros, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(1L, GetInt(vars, "A", 3));
        Assert.Equal("OTHER_MACRO_FLAG", GetStr(vars, "STR", 2), ignoreCase: true);
        Assert.Equal(3L, GetInt(vars, "A", 4));
        Assert.Equal(2L, GetInt(vars, "A", 5));
        Assert.Equal(2L, GetInt(vars, "A", 6));
        Assert.Equal(2L, GetInt(vars, "A", 7));
        Assert.Equal(1L, GetInt(vars, "A", 8));
        Assert.Equal(2L, GetInt(vars, "A", 9));
        Assert.Equal(2L, GetInt(vars, "A", 10));
    }

    [Fact]
    public void EnumFiles_MissingDirectoryReturnsMinusOne_AndUsesBackslashPaths()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("RESOURCES/ROOMS/1_room.png", "png1");
        vfs.AddFile("RESOURCES/ROOMS/2_room.png", "png2");
        vfs.AddFile("RESOURCES/ROOMS/SUB/3_room.png", "png3");
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            #DIMS DYNAMIC CUSTOM_OUT, 8
            A:0 = ENUMFILES("RESOURCES/NO_SUCH_DIR", "*")
            A:1 = ENUMFILES("RESOURCES/ROOMS", "*_room.*", 0)
            STR:0 '= RESULTS:0
            SPLIT RESULTS:0, "\\", LOCALS
            STR:1 '= LOCALS:(RESULT - 1)
            A:2 = ENUMFILES("RESOURCES/ROOMS", "*_room.*", 1, CUSTOM_OUT)
            STR:2 '= CUSTOM_OUT:2
            """);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs);

        Assert.Equal(-1L, run.GetInt("A", 0));
        Assert.Equal(2L, run.GetInt("A", 1));
        Assert.Contains("\\", run.GetStr("STR", 0));
        Assert.Equal("1_room.png", run.GetStr("STR", 1), ignoreCase: true);
        Assert.Equal(3L, run.GetInt("A", 2));
        Assert.EndsWith("3_room.png", run.GetStr("STR", 2), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DynamicMethods_ExistMeth_GetMeth_GetMethS_And_VarSetEx()
    {
        string erh = """
            #DIM GRID, 3, 4
            #DIM CUBE, 2, 2, 3
            """;

        string erb = """
            @NORMAL_SUB
            RETURN 0

            @CALC_SUM(X, Y = 5)
            #FUNCTION
            #DIM DYNAMIC X
            #DIM DYNAMIC Y
            RETURNF X + Y

            @GREET_USER(WHO)
            #FUNCTIONS
            #DIMS DYNAMIC WHO
            RETURNF "Hello, " + WHO

            @MAIN
            #DIM DYNAMIC LOC_ARR, 6
            #DIM DYNAMIC KEEP_ME = 999
            A:0 = EXISTMETH("CALC_SUM")
            A:1 = EXISTMETH("GREET_USER")
            A:2 = EXISTMETH("NORMAL_SUB")
            A:3 = EXISTMETH("DOES_NOT_EXIST")

            A:4 = GETMETH("CALC_SUM", -1, 10, 20)
            A:5 = GETMETH("CALC_SUM", -1, 10)
            A:6 = GETMETH("MISSING_FN", 777)
            STR:0 '= GETMETHS("GREET_USER", "fallback", "Hypera")
            STR:1 '= GETMETHS("MISSING_STR_FN", "fallback")
            A:7 = KEEP_ME

            ; VARSETEX on 1D global, 2D array, 3D array, local array, string array, and character array
            CALLF VARSETEX("FLAG", 42, 1, 2, 5)
            A:8 = FLAG:1
            A:9 = FLAG:2
            A:10 = FLAG:4
            A:11 = FLAG:5

            CALLF VARSETEX("GRID:1:0", 7, 0, 1, 3)
            A:12 = GRID:0:1
            A:13 = GRID:1:1
            A:14 = GRID:1:2
            A:15 = GRID:1:3

            CALLF VARSETEX("CUBE", 3, 1)
            A:16 = CUBE:1:1:2

            CALLF VARSETEX("LOC_ARR", 88, 1, 1, 4)
            A:17 = LOC_ARR:0
            A:18 = LOC_ARR:2
            A:19 = LOC_ARR:4

            CALLF VARSETEX("STR", "FILLED", 1, 3, 5)
            STR:2 '= STR:2
            STR:3 '= STR:3
            STR:4 '= STR:4

            ADDVOIDCHARA
            CALLF VARSETEX("ABL:0", 15, 1, 0, 2)
            A:20 = ABL:0:0
            A:21 = ABL:0:1
            A:22 = ABL:0:2
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);

        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(2L, run.GetInt("A", 1));
        Assert.Equal(0L, run.GetInt("A", 2));
        Assert.Equal(0L, run.GetInt("A", 3));

        Assert.Equal(30L, run.GetInt("A", 4));
        Assert.Equal(15L, run.GetInt("A", 5));
        Assert.Equal(777L, run.GetInt("A", 6));
        Assert.Equal("Hello, Hypera", run.GetStr("STR", 0));
        Assert.Equal("fallback", run.GetStr("STR", 1));
        Assert.Equal(999L, run.GetInt("A", 7));

        Assert.Equal(0L, run.GetInt("A", 8));
        Assert.Equal(42L, run.GetInt("A", 9));
        Assert.Equal(42L, run.GetInt("A", 10));
        Assert.Equal(0L, run.GetInt("A", 11));

        Assert.Equal(0L, run.GetInt("A", 12));
        Assert.Equal(7L, run.GetInt("A", 13));
        Assert.Equal(7L, run.GetInt("A", 14));
        Assert.Equal(0L, run.GetInt("A", 15));

        Assert.Equal(3L, run.GetInt("A", 16));
        Assert.Equal(0L, run.GetInt("A", 17));
        Assert.Equal(88L, run.GetInt("A", 18));
        Assert.Equal(0L, run.GetInt("A", 19));

        Assert.Equal(string.Empty, run.GetStr("STR", 2));
        Assert.Equal("FILLED", run.GetStr("STR", 3));
        Assert.Equal("FILLED", run.GetStr("STR", 4));

        Assert.Equal(15L, run.GetInt("A", 20));
        Assert.Equal(15L, run.GetInt("A", 21));
        Assert.Equal(0L, run.GetInt("A", 22));
    }

    [Fact]
    public void Persistence_SaveVar_LoadVar_SaveChara_LoadChara_ChkGlobal_And_SaveLoadText()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_builtin_save_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string erb = """
                @MAIN
                ; 1. SAVEVAR / CHKVARDATA / FIND_VARDATA / LOADVAR
                FLAG:10 = 12345
                STR:10 '= "SavedString"
                SAVEVAR "alpha_pack", "Alpha Vars", FLAG, STR
                FLAG:10 = 0
                STR:10 '= ""

                A:0 = CHKVARDATA("alpha_pack")
                TSTR:0 '= RESULTS:0
                A:1 = CHKVARDATA("nonexistent_pack")
                A:2 = FIND_VARDATA("alpha_*")
                TSTR:1 '= RESULTS:0

                LOADVAR "alpha_pack"
                A:3 = FLAG:10
                TSTR:2 '= STR:10

                ; 2. SAVECHARA / CHKCHARADATA / FIND_CHARADATA / LOADCHARA
                ADDVOIDCHARA
                NO:0 = 42
                NAME:0 '= "Alice"
                ABL:0:1 = 7
                CFLAG:0:2 = 55
                SAVECHARA "hero_alice", "Alice Snapshot", 0

                DELCHARA 0
                A:4 = CHARANUM
                A:5 = CHKCHARADATA("hero_alice")
                TSTR:3 '= RESULTS:0
                A:6 = FIND_CHARADATA("hero_*")
                TSTR:4 '= RESULTS:0

                LOADCHARA "hero_alice"
                A:7 = CHARANUM
                A:8 = NO:0
                TSTR:5 '= NAME:0
                A:9 = ABL:0:1
                A:10 = CFLAG:0:2

                ; 3. SAVEGLOBAL / CHKGLOBALDATA
                GLOBAL:0 = 888
                SAVEGLOBAL
                A:11 = CHKGLOBALDATA()

                ; 4. SAVETEXT / LOADTEXT (int slot & string path & CRLF strip & extension normalization)
                A:12 = SAVETEXT("Line1" + UNICODE(13) + UNICODE(10) + "Line2", 5)
                TSTR:6 '= LOADTEXT(5)
                A:13 = SAVETEXT("NoteBody", "notes/readme.txt")
                TSTR:7 '= LOADTEXT("notes/readme.txt")
                A:14 = SAVETEXT("SafeExt", "notes/script.exe")
                TSTR:8 '= LOADTEXT("notes/script.txt")
                """;

            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERB/MAIN.ERB", erb);
            CompilationResult res = CompilerTestHarness.Compile(
                vfs,
                CompilerOptions.Default with { IgnoreUncalledFunction = false },
                throwOnError: true);

            using var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default);
            engine.ConfigureSaveDirectory(new WritableSaveDirectory(tempDir, RuntimeOptions.Default.ValidExtensions));
            var vars = (VariableStore)engine.Variables!;
            res.ApplyStaticInitializers(vars);
            new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
            engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

            Assert.Equal(0L, GetInt(vars, "A", 0));
            Assert.Equal("Alpha Vars", GetStr(vars, "TSTR", 0));
            Assert.Equal(1L, GetInt(vars, "A", 1));
            Assert.Equal(1L, GetInt(vars, "A", 2));
            Assert.Equal("alpha_pack", GetStr(vars, "TSTR", 1), ignoreCase: true);
            Assert.Equal(12345L, GetInt(vars, "A", 3));
            Assert.Equal("SavedString", GetStr(vars, "TSTR", 2));

            Assert.Equal(0L, GetInt(vars, "A", 4));
            Assert.Equal(0L, GetInt(vars, "A", 5));
            Assert.Equal("Alice Snapshot", GetStr(vars, "TSTR", 3));
            Assert.Equal(1L, GetInt(vars, "A", 6));
            Assert.Equal("hero_alice", GetStr(vars, "TSTR", 4), ignoreCase: true);
            Assert.Equal(1L, GetInt(vars, "A", 7));
            Assert.Equal(42L, GetInt(vars, "A", 8));
            Assert.Equal("Alice", GetStr(vars, "TSTR", 5));
            Assert.Equal(7L, GetInt(vars, "A", 9));
            Assert.Equal(55L, GetInt(vars, "A", 10));

            Assert.Equal(0L, GetInt(vars, "A", 11));

            Assert.Equal(1L, GetInt(vars, "A", 12));
            Assert.Equal("Line1\nLine2", GetStr(vars, "TSTR", 6));
            Assert.Equal(1L, GetInt(vars, "A", 13));
            Assert.Equal("NoteBody", GetStr(vars, "TSTR", 7));
            Assert.Equal(1L, GetInt(vars, "A", 14));
            Assert.Equal("SafeExt", GetStr(vars, "TSTR", 8));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveText_LoadText_ForceUtf8_StripsLeadingBomAcrossDiskInMemoryAndVfs()
    {
        string erb = """
            @MAIN
            ; Repeated SAVETEXT -> LOADTEXT(..., forceUtf8 = 1) roundtrips on writable storage
            A:0 = SAVETEXT("Hello 世界", "notes/roundtrip.txt", 0, 1)
            TSTR:0 '= LOADTEXT("notes/roundtrip.txt", 0, 1)
            A:1 = SAVETEXT(TSTR:0, "notes/roundtrip.txt", 0, 1)
            TSTR:1 '= LOADTEXT("notes/roundtrip.txt", 0, 1)

            ; Numbered slot with forceSavDir=1, forceUtf8=1
            A:2 = SAVETEXT("SlotBody", 7, 1, 1)
            TSTR:2 '= LOADTEXT(7, 1, 1)

            ; Empty string roundtrip (file contains only UTF-8 BOM on storage)
            A:3 = SAVETEXT("", "notes/empty.txt", 0, 1)
            TSTR:3 '= LOADTEXT("notes/empty.txt", 0, 1)

            ; VFS fallback reads with forceUtf8=1 (BOM-prefixed, BOM-only, and BOM-free)
            TSTR:4 '= LOADTEXT("vfs_bom.txt", 0, 1)
            TSTR:5 '= LOADTEXT("vfs_bom_only.txt", 0, 1)
            TSTR:6 '= LOADTEXT("vfs_no_bom.txt", 0, 1)
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);
        vfs.AddBinaryFile("vfs_bom.txt", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("FromVfsBom")]);
        vfs.AddBinaryFile("vfs_bom_only.txt", [0xEF, 0xBB, 0xBF]);
        vfs.AddBinaryFile("vfs_no_bom.txt", Encoding.UTF8.GetBytes("FromVfsPlain"));

        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_loadtext_bom_{Guid.NewGuid():N}");
        try
        {
            IWritableUserStorage[] storages =
            [
                new WritableSaveDirectory(tempDir, RuntimeOptions.Default.ValidExtensions),
                new InMemoryWritableStorage(validTextExtensions: RuntimeOptions.Default.ValidExtensions),
            ];

            foreach (IWritableUserStorage storage in storages)
            {
                using var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default);
                engine.ConfigureWritableStorage(storage);
                var vars = (VariableStore)engine.Variables!;
                res.ApplyStaticInitializers(vars);
                new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
                engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
                Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

                Assert.Equal(1L, GetInt(vars, "A", 0));
                Assert.Equal("Hello 世界", GetStr(vars, "TSTR", 0));
                Assert.Equal(1L, GetInt(vars, "A", 1));
                Assert.Equal("Hello 世界", GetStr(vars, "TSTR", 1));
                Assert.Equal(1L, GetInt(vars, "A", 2));
                Assert.Equal("SlotBody", GetStr(vars, "TSTR", 2));
                Assert.Equal(1L, GetInt(vars, "A", 3));
                Assert.Equal(string.Empty, GetStr(vars, "TSTR", 3));
                Assert.Equal("FromVfsBom", GetStr(vars, "TSTR", 4));
                Assert.Equal(string.Empty, GetStr(vars, "TSTR", 5));
                Assert.Equal("FromVfsPlain", GetStr(vars, "TSTR", 6));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Graphics_Sprites_BgImage_Tooltips_And_AnimationHelpers()
    {
        string erb = """
            @MAIN
            CALLF GCREATE(1, 16, 16)
            CALLF GCLEAR(1, 0xFF336699)
            CALLF SPRITECREATE("test_spr", 1, 0, 0, 16, 16)
            A:0 = SPRITEGETCOLOR("test_spr", 4, 4)

            A:1 = GGETTEXTSIZE("Hello World", "MS Gothic", 16)
            A:2 = RESULT:1

            A:3 = SETANIMETIMER(50)
            A:4 = BITMAP_CACHE_ENABLE(1)

            SETBGIMAGE bg_one, 10, 255
            SETBGIMAGE bg_two, 20, 128
            REMOVEBGIMAGE bg_one

            TOOLTIP_SETCOLOR 0x112233, 0x445566
            TOOLTIP_SETDELAY 250
            TOOLTIP_SETDURATION 4000
            TOOLTIP_SETFONT "Consolas"
            TOOLTIP_SETFONTSIZE 14
            TOOLTIP_CUSTOM 1
            TOOLTIP_FORMAT 2
            TOOLTIP_IMG 1
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);

        Assert.Equal(0xFF336699L, run.GetInt("A", 0) & 0xFFFFFFFFL);
        Assert.True(run.GetInt("A", 1) > 0);
        Assert.True(run.GetInt("A", 2) > 0);
        Assert.Equal(1L, run.GetInt("A", 3));
        Assert.Equal(50, run.Engine.AnimeTimerIntervalMs);
        Assert.Equal(0L, run.GetInt("A", 4));
        Assert.True(run.Engine.BitmapCacheEnabledForNextLine);

        ConsoleScene scene = run.Engine.ConsoleBuffer.CaptureScene();
        BackgroundImageLayer bg = Assert.Single(scene.BackgroundImages);
        Assert.Equal("bg_two", bg.SpriteName);
        Assert.Equal(20, bg.Depth);

        TooltipState tt = scene.Tooltip;
        Assert.Equal(0x112233FFu, tt.ForeColorRgba);
        Assert.Equal(0x445566FFu, tt.BackColorRgba);
        Assert.Equal(250, tt.DelayMs);
        Assert.Equal(4000, tt.DurationMs);
        Assert.Equal("Consolas", tt.FontFamily);
        Assert.Equal(14, tt.FontSize);
        Assert.True(tt.CustomEnabled);
        Assert.Equal(2, tt.Format);
        Assert.True(tt.ImageEnabled);

        // Verify CLEARBGIMAGE clears remaining background images
        ExecutedRun clearRun = CompilerTestHarness.CompileAndRun("""
            @MAIN
            SETBGIMAGE bg_a, 1, 255
            CLEARBGIMAGE
            """);
        Assert.Empty(clearRun.Engine.ConsoleBuffer.CaptureScene().BackgroundImages);
    }

    [Fact]
    public void GDrawSprite_AppliesColorMatrix_And_PreservesDefaultWhenOmittedOrShort()
    {
        string erb = """
            @MAIN
            #DIM CM, 5, 5
            #DIM SHORT_CM, 2, 2
            CALLF GCREATE(1, 8, 8)
            CALLF GCLEAR(1, 0xFFFF0000)
            CALLF SPRITECREATE("red_spr", 1, 0, 0, 8, 8)

            ; Swap Red -> Green (256 == 1.0)
            CM:0:1 = 256
            CM:3:3 = 256

            ; 7-arg call with 5x5 ColorMatrix
            CALLF GCREATE(2, 8, 8)
            CALLF GCLEAR(2, 0x00000000)
            A:0 = GDRAWSPRITE(2, "red_spr", 0, 0, 8, 8, CM)
            A:1 = GGETCOLOR(2, 4, 4)

            ; 6-arg call (7th argument omitted) preserves original red
            CALLF GCREATE(3, 8, 8)
            CALLF GCLEAR(3, 0x00000000)
            A:2 = GDRAWSPRITE(3, "red_spr", 0, 0, 8, 8)
            A:3 = GGETCOLOR(3, 4, 4)

            ; 7-arg call with fewer than 25 elements preserves original red
            SHORT_CM:0:1 = 256
            CALLF GCREATE(4, 8, 8)
            CALLF GCLEAR(4, 0x00000000)
            A:4 = GDRAWSPRITE(4, "red_spr", 0, 0, 8, 8, SHORT_CM)
            A:5 = GGETCOLOR(4, 4, 4)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);

        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(0xFF00FF00L, run.GetInt("A", 1) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 2));
        Assert.Equal(0xFFFF0000L, run.GetInt("A", 3) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 4));
        Assert.Equal(0xFFFF0000L, run.GetInt("A", 5) & 0xFFFFFFFFL);
    }

    [Fact]
    public void GDrawGAndGDrawSprite_ColorMatrix_Respects2DStride3DSliceAndBounds()
    {
        string erb = """
            @MAIN
            #DIM CM2, 10, 10
            #DIM SMALL, 2, 15
            #DIM CM3, 3, 6, 8
            #DIM OOB_SLICE

            CALLF GCREATE(1, 4, 4)
            CALLF GCLEAR(1, 0xFFFF0000)
            CALLF GCREATE(2, 4, 4)
            CALLF SPRITECREATE("red_spr", 1, 0, 0, 4, 4)

            ; 2D 10x10 matrix: swap Red -> Green (row stride Dim1 == 10)
            CM2:0:1 = 256
            CM2:3:3 = 256

            ; Undersized 2D 2x15 matrix (30 total cells, but Dim0 < 5)
            SMALL:0:1 = 256
            SMALL:1:3 = 256

            ; 3D 3x6x8 matrix: slice 0 is zeroed, slice 2 swaps Red -> Blue (Dim2 == 8)
            CM3:2:0:2 = 256
            CM3:2:3:3 = 256

            OOB_SLICE = 3

            ; --- GDRAWG ---
            ; 1) 2D 10x10 stride
            CALLF GCLEAR(2, 0x00000000)
            A:0 = GDRAWG(2, 1, 0, 0, 4, 4, 0, 0, 4, 4, CM2)
            A:1 = GGETCOLOR(2, 2, 2)

            ; 2) Undersized 2D (Dim0 < 5) falls back to no color matrix
            CALLF GCLEAR(2, 0x00000000)
            A:2 = GDRAWG(2, 1, 0, 0, 4, 4, 0, 0, 4, 4, SMALL)
            A:3 = GGETCOLOR(2, 2, 2)

            ; 3) 3D slice 2 with Dim2 == 8 stride
            CALLF GCLEAR(2, 0x00000000)
            A:4 = GDRAWG(2, 1, 0, 0, 4, 4, 0, 0, 4, 4, CM3:2:0:0)
            A:5 = GGETCOLOR(2, 2, 2)

            ; 4) Out-of-range 3D slice index returns null without throwing
            CALLF GCLEAR(2, 0x00000000)
            A:6 = GDRAWG(2, 1, 0, 0, 4, 4, 0, 0, 4, 4, CM3:OOB_SLICE:0:0)
            A:7 = GGETCOLOR(2, 2, 2)

            ; --- GDRAWSPRITE ---
            ; 5) 2D 10x10 stride
            CALLF GCLEAR(2, 0x00000000)
            A:8 = GDRAWSPRITE(2, "red_spr", 0, 0, 4, 4, CM2)
            A:9 = GGETCOLOR(2, 2, 2)

            ; 6) Undersized 2D (Dim0 < 5) falls back to no color matrix
            CALLF GCLEAR(2, 0x00000000)
            A:10 = GDRAWSPRITE(2, "red_spr", 0, 0, 4, 4, SMALL)
            A:11 = GGETCOLOR(2, 2, 2)

            ; 7) 3D slice 2 with Dim2 == 8 stride
            CALLF GCLEAR(2, 0x00000000)
            A:12 = GDRAWSPRITE(2, "red_spr", 0, 0, 4, 4, CM3:2:0:0)
            A:13 = GGETCOLOR(2, 2, 2)

            ; 8) Out-of-range 3D slice index returns null without throwing
            CALLF GCLEAR(2, 0x00000000)
            A:14 = GDRAWSPRITE(2, "red_spr", 0, 0, 4, 4, CM3:OOB_SLICE:0:0)
            A:15 = GGETCOLOR(2, 2, 2)
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);

        // GDRAWG assertions
        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(0xFF00FF00L, run.GetInt("A", 1) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 2));
        Assert.Equal(0xFFFF0000L, run.GetInt("A", 3) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 4));
        Assert.Equal(0xFF0000FFL, run.GetInt("A", 5) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 6));
        Assert.Equal(0xFFFF0000L, run.GetInt("A", 7) & 0xFFFFFFFFL);

        // GDRAWSPRITE assertions
        Assert.Equal(1L, run.GetInt("A", 8));
        Assert.Equal(0xFF00FF00L, run.GetInt("A", 9) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 10));
        Assert.Equal(0xFFFF0000L, run.GetInt("A", 11) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 12));
        Assert.Equal(0xFF0000FFL, run.GetInt("A", 13) & 0xFFFFFFFFL);
        Assert.Equal(1L, run.GetInt("A", 14));
        Assert.Equal(0xFFFF0000L, run.GetInt("A", 15) & 0xFFFFFFFFL);
    }

    [Fact]
    public void GDrawSprite_AdvancesAnimatedSpriteFrame_WithElapsedAnimationMs()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", """
            @SETUP
            CALLF GCREATE(1, 8, 8)
            CALLF GCLEAR(1, 0xFFFF0000)
            CALLF GCREATE(2, 8, 8)
            CALLF GCLEAR(2, 0xFF0000FF)
            CALLF GCREATE(3, 8, 8)
            CALLF SPRITEANIMECREATE("anim_spr", 8, 8)
            CALLF SPRITEANIMEADDFRAME("anim_spr", 1, 0, 0, 8, 8, 0, 0, 100)
            CALLF SPRITEANIMEADDFRAME("anim_spr", 2, 0, 0, 8, 8, 0, 0, 100)

            @DRAW_FRAME
            CALLF GCLEAR(3, 0x00000000)
            A:0 = GDRAWSPRITE(3, "anim_spr", 0, 0, 8, 8)
            A:1 = GGETCOLOR(3, 4, 4)
            """);

        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        using var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);

        FunctionDescriptor setupFn = res.Module.Functions.First(f => f.Name.Equals("SETUP", StringComparison.OrdinalIgnoreCase));
        FunctionDescriptor drawFn = res.Module.Functions.First(f => f.Name.Equals("DRAW_FRAME", StringComparison.OrdinalIgnoreCase));

        engine.PushEntryFrame(setupFn);
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

        // At t = 0 ms, frame 0 (red) is drawn
        engine.ElapsedAnimationMs = 0;
        engine.PushEntryFrame(drawFn);
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.Equal(1L, GetInt(vars, "A", 0));
        Assert.Equal(0xFFFF0000L, GetInt(vars, "A", 1) & 0xFFFFFFFFL);

        // At t = 150 ms (past frame 0's 100 ms duration), frame 1 (blue) is drawn
        engine.ElapsedAnimationMs = 150;
        engine.PushEntryFrame(drawFn);
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.Equal(1L, GetInt(vars, "A", 0));
        Assert.Equal(0xFF0000FFL, GetInt(vars, "A", 1) & 0xFFFFFFFFL);
    }

    [Fact]
    public void HostInput_Window_TextBox_Memory_Hotkeys_FlowInput_ForceKana_SkipLog_DebugClear_UpdateCheck()
    {
        string erb = """
            @MAIN
            A:0 = MOUSESKIP()
            A:1 = MESSKIP()
            A:2 = MOUSEX()
            A:3 = MOUSEY()
            STR:0 '= MOUSEB()
            A:4 = ISACTIVE()
            A:5 = GETKEY(65)
            A:6 = GETKEYTRIGGERED(65)
            A:7 = GETKEYTRIGGERED(65)

            A:8 = MOVETEXTBOX(10, 20, 300)
            A:9 = SETTEXTBOX("typed_val")
            STR:1 '= GETTEXTBOX()
            CLEARTEXTBOX
            STR:2 '= GETTEXTBOX()
            A:10 = RESUMETEXTBOX()

            A:11 = GETMEMORYUSAGE()
            A:12 = CLEARMEMORY()
            A:13 = HOTKEY_STATE(1, 42)
            A:14 = HOTKEY_STATE_INIT(0)

            ; FLOWINPUT & FLOWINPUTS auto-feed INPUT / INPUTS without suspending!
            CALLF FLOWINPUT(77, 1)
            INPUT
            A:15 = RESULT
            CALLF FLOWINPUT(0, 0)

            CALLF FLOWINPUTS(1, "auto_text")
            INPUTS
            STR:3 '= RESULTS
            CALLF FLOWINPUTS(0, "")

            ; FORCEKANA 1 (katakana), 2 (hiragana), 0 (off)
            FORCEKANA 1
            PRINTKL あいう
            FORCEKANA 2
            PRINTKL カキク
            FORCEKANA 0
            PRINTKL さしす

            SKIPLOG 1
            DEBUGPRINTL SecretDebugLine
            DEBUGCLEAR
            DEBUGPRINTL FreshDebugLine
            UPDATECHECK
            A:16 = RESULT
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);
        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        using var engine = new EmueraEngine(
            res.Module,
            vfs,
            RuntimeOptions.Default with { UseDebugCommand = true });
        engine.IsMouseSkip = true;
        engine.IsMessageSkip = false;
        engine.MouseX = 320;
        engine.MouseY = 240;
        engine.HoveredButtonValue = "105";
        engine.IsWindowActive = true;
        engine.SetKeyState(65, isDown: true);
        engine.ConfigureConfigValues(new Dictionary<ConfigCode, object>
        {
            [ConfigCode.ForbidUpdateCheck] = true,
        });

        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);
        new RuntimeDynamicCompiler(res.Module, res.Symbols).AttachTo(engine);
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

        Assert.Equal(1L, GetInt(vars, "A", 0));
        Assert.Equal(0L, GetInt(vars, "A", 1));
        Assert.Equal(320L, GetInt(vars, "A", 2));
        Assert.Equal(240L - engine.Viewport.LogicalHeight, GetInt(vars, "A", 3));
        Assert.Equal("105", GetStr(vars, "STR", 0));
        Assert.Equal(1L, GetInt(vars, "A", 4));
        Assert.Equal(1L, GetInt(vars, "A", 5));
        Assert.Equal(1L, GetInt(vars, "A", 6));
        Assert.Equal(0L, GetInt(vars, "A", 7)); // consumed on first GETKEYTRIGGERED

        Assert.Equal(1L, GetInt(vars, "A", 8));
        Assert.Equal(1L, GetInt(vars, "A", 9));
        Assert.Equal("typed_val", GetStr(vars, "STR", 1));
        Assert.Equal(string.Empty, GetStr(vars, "STR", 2));
        Assert.Equal(1L, GetInt(vars, "A", 10));
        Assert.Null(engine.TextBoxBounds);

        Assert.True(GetInt(vars, "A", 11) > 0);
        Assert.True(GetInt(vars, "A", 12) >= 0);
        Assert.Equal(0L, GetInt(vars, "A", 13));
        Assert.Equal(0L, GetInt(vars, "A", 14));

        Assert.Equal(77L, GetInt(vars, "A", 15));
        Assert.Equal("auto_text", GetStr(vars, "STR", 3));

        Assert.Equal("アイウ", engine.ConsoleBuffer.GetDisplayLineTopIndexed(0));
        Assert.Equal("かきく", engine.ConsoleBuffer.GetDisplayLineTopIndexed(1));
        Assert.Equal("さしす", engine.ConsoleBuffer.GetDisplayLineTopIndexed(2));

        Assert.True(engine.SkipLogEnabled);
        string dbgLine = Assert.Single(engine.DebugLog);
        Assert.Equal("FreshDebugLine", dbgLine);
        Assert.Equal(4L, GetInt(vars, "A", 16));
    }

    [Fact]
    public void LegacyDisplayAndParamChecks_PrintStatsItemsShopItems_UpCheck_And_CUpCheck()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("CSV/ABL.CSV", "0,技巧\n");
        vfs.AddFile("CSV/TALENT.CSV", "0,処女\n");
        vfs.AddFile("CSV/MARK.CSV", "0,苦痛刻印\n");
        vfs.AddFile("CSV/EXP.CSV", "0,戦闘経験\n");
        vfs.AddFile("CSV/PALAM.CSV", "0,快Ｃ\n");
        vfs.AddFile("CSV/ITEM.CSV", "0,ポーション,500\n");
        vfs.AddFile("ERB/MAIN.ERB", """
            @MAIN
            ADDVOIDCHARA
            TARGET = 0
            ABL:0:0 = 3
            TALENT:0:0 = 1
            MARK:0:0 = 2
            EXP:0:0 = 40
            PALAM:0:0 = 100
            ITEM:0 = 2
            ITEMSALES:0 = 1

            PRINT_ABL 0
            PRINT_TALENT 0
            PRINT_MARK 0
            PRINT_EXP 0
            PRINT_PALAM 0
            PRINT_ITEM
            PRINT_SHOPITEM

            UP:0 = 50
            DOWN:0 = 10
            UPCHECK
            A:0 = PALAM:0:0
            A:1 = UP:0
            A:2 = DOWN:0

            CUP:0:0 = 25
            CDOWN:0:0 = 5
            CUPCHECK 0
            A:3 = PALAM:0:0
            A:4 = CUP:0:0
            A:5 = CDOWN:0:0
            """);

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        var ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, external: ext, gameData: gameData);

        Assert.Contains("技巧:3", run.PrintedOutput);
        Assert.Contains("[処女]", run.PrintedOutput);
        Assert.Contains("苦痛刻印:LV2", run.PrintedOutput);
        Assert.Contains("戦闘経験:40", run.PrintedOutput);
        Assert.Contains("快Ｃ", run.PrintedOutput);
        Assert.Contains("ポーション(2)", run.PrintedOutput);
        Assert.Contains("[0] ポーション", run.PrintedOutput);

        Assert.Equal(140L, run.GetInt("A", 0));
        Assert.Equal(0L, run.GetInt("A", 1));
        Assert.Equal(0L, run.GetInt("A", 2));

        Assert.Equal(160L, run.GetInt("A", 3));
        Assert.Equal(0L, run.GetInt("A", 4));
        Assert.Equal(0L, run.GetInt("A", 5));
    }

    [Fact]
    public void DynamicEvalFallbacks_ToStr_ToInt_ExistVar_GetVar_GetVarS_SetVar_InsideStrForm()
    {
        string erb = """
            @MAIN
            FLAG:5 = 321
            STR:5 '= "DynVal"
            STR:1 '= "{" + "TOINT(\"123\")}-{" + "EXISTVAR(\"FLAG\")}-{" + "GETVAR(\"FLAG:5\")}-{" + "SETVAR(\"FLAG:5\", 654)}"
            STR:2 '= "%" + "TOSTR(42)%-%" + "GETVARS(\"STR:5\")%"
            STR:0 '= STRFORM(STR:2) + "|" + STRFORM(STR:1)
            A:1 = FLAG:5
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);

        Assert.Equal("42-DynVal|123-1-321-1", run.GetStr("STR", 0));
        Assert.Equal(654L, run.GetInt("A", 1));
    }

    [Fact]
    public void ExistFile_ChecksReadOnlyVfs_MemoryTextFiles_WithoutWritableStorage_AndRejectsInvalidPaths()
    {
        const string erb = """
            @MAIN
            A:0 = EXISTFILE("resources/banner.png")
            A:1 = EXISTFILE("resources\\banner.png")
            A:2 = EXISTFILE("notes/memo.txt")
            A:3 = SAVETEXT("MemoBody", "notes/memo.txt")
            A:4 = EXISTFILE("notes/memo.txt")
            A:5 = EXISTFILE("notes\\memo.txt")
            OUTPUTLOG "logs/run.log"
            A:6 = EXISTFILE("logs/run.log")
            A:7 = EXISTFILE("logs\\run.log")
            A:8 = EXISTFILE("notes/missing.txt")
            A:9 = EXISTFILE("")
            A:10 = EXISTFILE("   ")
            A:11 = EXISTFILE(".")
            A:12 = EXISTFILE("../escape.txt")
            A:13 = EXISTFILE("notes/../../escape.txt")
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);
        vfs.AddBinaryFile("resources/banner.png", [0x89, 0x50, 0x4E, 0x47]);

        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        using var engine = new EmueraEngine(res.Module, vfs, RuntimeOptions.Default);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

        Assert.Equal(1L, GetInt(vars, "A", 0));  // read-only VFS non-text file
        Assert.Equal(1L, GetInt(vars, "A", 1));  // backslash path in read-only VFS
        Assert.Equal(0L, GetInt(vars, "A", 2));  // before SAVETEXT
        Assert.Equal(1L, GetInt(vars, "A", 3));  // SAVETEXT succeeded
        Assert.Equal(1L, GetInt(vars, "A", 4));  // _memoryTextFiles hit
        Assert.Equal(1L, GetInt(vars, "A", 5));  // _memoryTextFiles hit with backslash
        Assert.Equal(1L, GetInt(vars, "A", 6));  // OUTPUTLOG in _memoryTextFiles
        Assert.Equal(1L, GetInt(vars, "A", 7));  // OUTPUTLOG with backslash
        Assert.Equal(0L, GetInt(vars, "A", 8));  // missing file
        Assert.Equal(0L, GetInt(vars, "A", 9));  // empty path
        Assert.Equal(0L, GetInt(vars, "A", 10)); // whitespace path
        Assert.Equal(0L, GetInt(vars, "A", 11)); // root-normalizing path
        Assert.Equal(0L, GetInt(vars, "A", 12)); // traversal path
        Assert.Equal(0L, GetInt(vars, "A", 13)); // nested traversal path
    }

    [Fact]
    public void ExistFile_ChecksWritableSaveDirectory_AndDeletedSaves()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_existfile_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            const string erb = """
                @MAIN
                A:0 = EXISTFILE("resources/title.png")
                FLAG:1 = 42
                SAVEDATA 0, "SlotZero"
                A:1 = EXISTFILE("sav/save00.sav")
                A:2 = EXISTFILE("sav\\save00.sav")
                DELDATA 0
                A:3 = EXISTFILE("sav/save00.sav")
                SAVEVAR "vpack", "VarPack", FLAG
                A:4 = EXISTFILE("dat/var_vpack.dat")
                A:5 = EXISTFILE("dat\\var_vpack.dat")
                A:6 = SAVETEXT("NoteBody", "notes/readme.txt")
                A:7 = EXISTFILE("notes/readme.txt")
                A:8 = EXISTFILE("notes\\readme.txt")
                OUTPUTLOG "session.log"
                A:9 = EXISTFILE("session.log")
                A:10 = EXISTFILE("../outside.txt")
                A:11 = EXISTFILE("   ")
                """;

            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERB/MAIN.ERB", erb);
            vfs.AddBinaryFile("resources/title.png", [0x89, 0x50, 0x4E, 0x47]);

            CompilationResult res = CompilerTestHarness.Compile(
                vfs,
                CompilerOptions.Default with { IgnoreUncalledFunction = false },
                throwOnError: true);

            RuntimeOptions options = RuntimeOptions.Default with { UseSaveFolder = true };
            using var engine = new EmueraEngine(res.Module, vfs, options);
            engine.ConfigureSaveDirectory(new WritableSaveDirectory(tempDir, options.ValidExtensions));
            var vars = (VariableStore)engine.Variables!;
            res.ApplyStaticInitializers(vars);
            engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

            Assert.Equal(1L, GetInt(vars, "A", 0));  // read-only VFS asset
            Assert.Equal(1L, GetInt(vars, "A", 1));  // SAVEDATA in WritableSaveDirectory
            Assert.Equal(1L, GetInt(vars, "A", 2));  // SAVEDATA with backslash
            Assert.Equal(0L, GetInt(vars, "A", 3));  // after DELDATA 0
            Assert.Equal(1L, GetInt(vars, "A", 4));  // SAVEVAR .dat file
            Assert.Equal(1L, GetInt(vars, "A", 5));  // SAVEVAR with backslash
            Assert.Equal(1L, GetInt(vars, "A", 6));  // SAVETEXT succeeded
            Assert.Equal(1L, GetInt(vars, "A", 7));  // SAVETEXT in WritableSaveDirectory
            Assert.Equal(1L, GetInt(vars, "A", 8));  // SAVETEXT with backslash
            Assert.Equal(1L, GetInt(vars, "A", 9));  // OUTPUTLOG .log file
            Assert.Equal(0L, GetInt(vars, "A", 10)); // rejected traversal path
            Assert.Equal(0L, GetInt(vars, "A", 11)); // whitespace path
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CbgSetters_RejectZeroDepthAndMissingResources_WithoutMutatingBuffer()
    {
        const string erb = """
            @MAIN
            GCREATE 1, 16, 16
            SPRITECREATE "SPR_OK", 1, 0, 0, 16, 16

            ; Zero depth rejected (expression + statement forms)
            A:0 = CBGSETG(1, 0, 0, 0)
            CBGSETG 1, 0, 0, 0
            A:1 = RESULT
            A:2 = CBGSETSPRITE("SPR_OK", 0, 0, 0)
            CBGSETSPRITE "SPR_OK", 0, 0, 0
            A:3 = RESULT
            A:4 = CBGSETBUTTONSPRITE(10, "SPR_OK", "SPR_OK", 0, 0, 0)
            CBGSETBUTTONSPRITE 10, "SPR_OK", "SPR_OK", 0, 0, 0
            A:5 = RESULT

            ; Missing graphics / sprites rejected (expression + statement forms)
            A:6 = CBGSETG(99, 0, 0, 1)
            CBGSETG 99, 0, 0, 1
            A:7 = RESULT
            A:8 = CBGSETSPRITE("MISSING", 0, 0, 1)
            CBGSETSPRITE "MISSING", 0, 0, 1
            A:9 = RESULT
            A:10 = CBGSETSPRITE("", 0, 0, 1)
            A:11 = CBGSETBUTTONSPRITE(11, "MISSING", "", 0, 0, 1)
            A:12 = CBGSETBUTTONSPRITE(12, "", "MISSING", 0, 0, 1)
            A:13 = CBGSETBUTTONSPRITE(13, "SPR_OK", "MISSING", 0, 0, 1)
            A:14 = CBGSETBMAPG(99)
            CBGSETBMAPG 99
            A:15 = RESULT
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);

        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        using var engine = new EmueraEngine(res.Module, vfs);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));

        for (int i = 0; i <= 15; i++)
        {
            Assert.Equal(0L, GetInt(vars, "A", i));
        }

        ConsoleScene rejectedScene = engine.ConsoleBuffer.CaptureScene();
        Assert.Empty(rejectedScene.CbgLayers);
        Assert.Null(rejectedScene.CbgButtonMapGraphicsId);

        // Now exercise valid calls, non-overwrite of valid button map, and empty normal/hover sprites
        const string validErb = """
            @MAIN
            GCREATE 1, 16, 16
            SPRITECREATE "SPR_OK", 1, 0, 0, 16, 16

            A:0 = CBGSETBMAPG(1)
            A:1 = CBGSETBMAPG(99)
            CBGSETBMAPG 99
            A:2 = RESULT

            A:3 = CBGSETBUTTONSPRITE(20, "", "SPR_OK", 1, 2, -3)
            A:4 = CBGSETBUTTONSPRITE(21, "SPR_OK", "", 3, 4, -2)
            A:5 = CBGSETBUTTONSPRITE(22, "", "", 5, 6, -1)
            A:6 = CBGSETG(1, 10, 20, -5)
            A:7 = CBGSETSPRITE("SPR_OK", 30, 40, 5)
            """;

        var validVfs = new CompilerMemoryVfs();
        validVfs.AddFile("ERB/MAIN.ERB", validErb);

        CompilationResult validRes = CompilerTestHarness.Compile(
            validVfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        using var validEngine = new EmueraEngine(validRes.Module, validVfs);
        var validVars = (VariableStore)validEngine.Variables!;
        validRes.ApplyStaticInitializers(validVars);
        validEngine.PushEntryFrame(validRes.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, validEngine.Step(100_000));

        Assert.Equal(1L, GetInt(validVars, "A", 0));
        Assert.Equal(0L, GetInt(validVars, "A", 1));
        Assert.Equal(0L, GetInt(validVars, "A", 2));
        Assert.Equal(1L, GetInt(validVars, "A", 3));
        Assert.Equal(1L, GetInt(validVars, "A", 4));
        Assert.Equal(1L, GetInt(validVars, "A", 5));
        Assert.Equal(1L, GetInt(validVars, "A", 6));
        Assert.Equal(1L, GetInt(validVars, "A", 7));

        ConsoleScene validScene = validEngine.ConsoleBuffer.CaptureScene();
        Assert.Equal(1, validScene.CbgButtonMapGraphicsId);
        Assert.Equal(5, validScene.CbgLayers.Count);

        // Verify dedicated VM opcodes (OpCode.CbgSetGraphics, OpCode.CbgSetButtonMap, OpCode.CbgSetSprite)
        validEngine.ConsoleBuffer.CbgClear();
        var frame = new CallFrame(0, "OP_TEST", 0, intRegisterCount: 4, strRegisterCount: 2);

        // CbgSetGraphics: zero depth -> 0L, missing graphic -> 0L, valid -> 1L
        frame.IntRegisters[0] = -1;
        frame.IntRegisters[1] = 1;
        frame.IntRegisters[2] = 0;
        frame.IntRegisters[3] = 0;
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetGraphics, 0, A: 0, B: 1, C: 2, D: 3, Immediate: 0));
        Assert.Equal(0L, frame.IntRegisters[0]);
        Assert.Empty(validEngine.ConsoleBuffer.CaptureScene().CbgLayers);

        frame.IntRegisters[0] = -1;
        frame.IntRegisters[1] = 99;
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetGraphics, 0, A: 0, B: 1, C: 2, D: 3, Immediate: 2));
        Assert.Equal(0L, frame.IntRegisters[0]);
        Assert.Empty(validEngine.ConsoleBuffer.CaptureScene().CbgLayers);

        frame.IntRegisters[0] = -1;
        frame.IntRegisters[1] = 1;
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetGraphics, 0, A: 0, B: 1, C: 2, D: 3, Immediate: 2));
        Assert.Equal(1L, frame.IntRegisters[0]);
        Assert.Single(validEngine.ConsoleBuffer.CaptureScene().CbgLayers);

        // CbgSetSprite: zero depth -> 0L, missing sprite -> 0L, valid -> 1L
        frame.IntRegisters[0] = -1;
        frame.StrRegisters[1] = "SPR_OK";
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetSprite, 0, A: 0, B: 1, C: 2, D: 3, Immediate: 0));
        Assert.Equal(0L, frame.IntRegisters[0]);
        Assert.Single(validEngine.ConsoleBuffer.CaptureScene().CbgLayers);

        frame.IntRegisters[0] = -1;
        frame.StrRegisters[1] = "MISSING";
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetSprite, 0, A: 0, B: 1, C: 2, D: 3, Immediate: 3));
        Assert.Equal(0L, frame.IntRegisters[0]);
        Assert.Single(validEngine.ConsoleBuffer.CaptureScene().CbgLayers);

        frame.IntRegisters[0] = -1;
        frame.StrRegisters[1] = "SPR_OK";
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetSprite, 0, A: 0, B: 1, C: 2, D: 3, Immediate: 3));
        Assert.Equal(1L, frame.IntRegisters[0]);
        Assert.Equal(2, validEngine.ConsoleBuffer.CaptureScene().CbgLayers.Count);

        // CbgSetButtonMap: valid -> 1L, missing -> 0L without overwriting valid map
        frame.IntRegisters[0] = -1;
        frame.IntRegisters[1] = 1;
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetButtonMap, 0, A: 0, B: 1, C: 0, D: 0, Immediate: 0));
        Assert.Equal(1L, frame.IntRegisters[0]);
        Assert.Equal(1, validEngine.ConsoleBuffer.CaptureScene().CbgButtonMapGraphicsId);

        frame.IntRegisters[0] = -1;
        frame.IntRegisters[1] = 99;
        VmBuiltinExecutor.ExecuteGraphicsOp(validEngine, frame, new Instruction(OpCode.CbgSetButtonMap, 0, A: 0, B: 1, C: 0, D: 0, Immediate: 0));
        Assert.Equal(0L, frame.IntRegisters[0]);
        Assert.Equal(1, validEngine.ConsoleBuffer.CaptureScene().CbgButtonMapGraphicsId);
    }

    private static long GetInt(VariableStore vars, string name, params long[] indices) =>
        vars.TryResolveSlot(name, out int slot)
            ? vars.GetInt(slot, indices)
            : throw new KeyNotFoundException($"Slot '{name}' not found.");

    private static string GetStr(VariableStore vars, string name, params long[] indices) =>
        vars.TryResolveSlot(name, out int slot)
            ? vars.GetStr(slot, indices)
            : throw new KeyNotFoundException($"Slot '{name}' not found.");
}
