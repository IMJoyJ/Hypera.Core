using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed partial class EmueraCompatibilityFixesTests
{
    [Fact]
    public void DynamicSetVarAndGetVar_WithNestedUserMethodCalls_PreserveOuterCallStack()
    {
        // Regression for RuntimeDynamicCompiler.EvalUserMethodInt/Str calling VmDispatcher.ExecuteStep
        // without a minCallDepth guard, which previously continued executing and popping caller frames.
        string erb = """
            @CALC_SLOT(ARG:0)
            #FUNCTION
            RETURNF ARG:0 + 10

            @CALC_TAG(ARGS:0)
            #FUNCTIONS
            RETURNF "TAG_" + ARGS:0

            @APPLY_DYNAMIC_WRITES
            #DIM DYNAMIC I
            FOR I, 0, 4
                SETVAR @"A:{CALC_SLOT(I)}", (I + 1) * 100
                SETVAR @"STR:{CALC_SLOT(I)}", CALC_TAG(TOSTR(I))
            NEXT
            RETURN 123

            @MAIN
            CALL APPLY_DYNAMIC_WRITES
            A:0 = RESULT:0
            A:1 = GETVAR(@"A:{CALC_SLOT(2)}")
            STR:0 '= GETVARS(@"STR:{CALC_SLOT(3)}")
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with { IgnoreUncalledFunction = false });

        Assert.Equal(123L, run.GetInt("A", 0));
        Assert.Equal(100L, run.GetInt("A", 10));
        Assert.Equal(200L, run.GetInt("A", 11));
        Assert.Equal(300L, run.GetInt("A", 12));
        Assert.Equal(400L, run.GetInt("A", 13));
        Assert.Equal(300L, run.GetInt("A", 1));
        Assert.Equal("TAG_3", run.GetStr("STR", 0));
    }

    [Fact]
    public void BytecodeHebRoundTrip_PreservesStaticInitializers_AndLargeParameterSlotIdsAboveUShortMax()
    {
        // 1. Verify #DIM/#DIMS static initializers survive .heb serialization and auto-seed VariableStore + RESETDATA.
        string erh = """
            #DIM GLOBAL_NUMS, 3 = 11, 22, 33
            #DIMS GLOBAL_TAGS, 2 = "Alpha", "Beta"
            """;

        string erb = """
            @MAIN
            GLOBAL:0 = GLOBAL_NUMS:0
            GLOBAL:1 = GLOBAL_NUMS:2
            GLOBALS:0 '= GLOBAL_TAGS:0 + ":" + GLOBAL_TAGS:1
            GLOBAL_NUMS:0 = 999
            GLOBAL_TAGS:0 '= "Mutated"
            RESETDATA
            A:2 = GLOBAL_NUMS:0
            STR:1 '= GLOBAL_TAGS:0
            """;

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, erhSource: erh);
        byte[] hebBytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule deserialized = BytecodeSerializer.Deserialize(hebBytes);

        // Execute purely from deserialized .heb WITHOUT calling compiled.ApplyStaticInitializers!
        using var vfs = new CompilerMemoryVfs();
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, preloadedModule: deserialized);
        FunctionDescriptor mainFn = deserialized.Functions.Single(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        host.Engine.PushEntryFrame(mainFn);

        EngineStepStatus status = EngineStepStatus.Yielded;
        for (int i = 0; i < 100 && status == EngineStepStatus.Yielded; i++)
        {
            status = host.Engine.Step(100_000);
        }

        Assert.Equal(EngineStepStatus.Completed, status);
        var vars = (VariableStore)host.Engine.Variables!;
        Assert.Equal(11L, vars.GetInt("GLOBAL", 0));
        Assert.Equal(33L, vars.GetInt("GLOBAL", 1));
        Assert.Equal(11L, vars.GetInt("A", 2));
        Assert.Equal("Alpha:Beta", vars.GetStr("GLOBALS", 0));
        Assert.Equal("Alpha", vars.GetStr("STR", 1));

        // 2. Verify FunctionParameterDescriptor.RegisterOrSlotIndex preserves 32-bit slot IDs > 65535 through .heb round-trip.
        const int largeSlotId = 70_000;
        var synthetic = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(1, 1, 0, 0, 1),
            Instructions = [Instruction.Simple(OpCode.ReturnVoid)],
            Functions =
            [
                new FunctionDescriptor(
                    FunctionId: 0,
                    Name: "BIG_SLOT_FN",
                    EntryPc: 0,
                    InstructionCount: 1,
                    IntRegisterCount: 1,
                    StrRegisterCount: 1,
                    IsMethodFunction: false,
                    MethodReturnKind: null,
                    EventFlags: EventDirectiveFlags.None,
                    Parameters:
                    [
                        new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, false, largeSlotId),
                    ],
                    LocalVariables: []),
            ],
            StaticVariables =
            [
                new VariableSlotDescriptor(
                    largeSlotId,
                    "ARG@BIG_SLOT_FN",
                    VariableValueKind.Int,
                    VariableScopeKind.FunctionStatic,
                    [10],
                    DefaultIntValues: [7L, 8L]),
            ],
        };

        BytecodeModule syntheticRoundTrip = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(synthetic));
        Assert.Equal(largeSlotId, syntheticRoundTrip.Functions[0].Parameters[0].RegisterOrSlotIndex);
        Assert.Equal<long>([7L, 8L], syntheticRoundTrip.StaticVariables[0].DefaultIntValues);
    }

    [Fact]
    public void StringAssignment_TrimsOuterAsciiSpacesAndTabs_WhilePreservingFullWidthAndAtFormSpaces()
    {
        // Reproduces trailing ASCII whitespace in string assignment:
        // `非ターンプレイヤー = %対面者% ` (trailing space after `%対面者%`) followed by
        // `GETVAR(@"%非ターンプレイヤー%_戦場:0")`. Original Emuera trims leading & trailing
        // ASCII spaces/tabs in `STR = ...` (SP_SET_ArgumentBuilder: SkipHalfSpace + trim=true),
        // while keeping full-width spaces (U+3000) and preserving spaces inside @"..." / PRINTFORM.
        string erh = """
            #DIM 相手_戦場, 6
            """;

        string erb =
            "@MAIN\n" +
            "#DIMS DYNAMIC 対面者 = \"相手\"\n" +
            "#DIMS DYNAMIC 非ターンプレイヤー\n" +
            "相手_戦場:0 = 777\n" +
            "非ターンプレイヤー = %対面者% \n" +
            "A:0 = GETVAR(@\"%非ターンプレイヤー%_戦場:0\")\n" +
            "STR:0 =   \t%対面者%\t   \n" +
            "STR:1 = \u3000全角保持\u3000  \n" +
            "STR:2 =    \t  \n" +
            "STR:3 '= @\" %対面者% \"\n" +
            "STR:4 '= STRFORM(\" %対面者% \")\n";

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);

        Assert.Equal(777L, run.GetInt("A", 0));
        Assert.Equal("相手", run.GetStr("STR", 0));
        Assert.Equal("\u3000全角保持\u3000", run.GetStr("STR", 1));
        Assert.Equal(string.Empty, run.GetStr("STR", 2));
        Assert.Equal(" 相手 ", run.GetStr("STR", 3));
        Assert.Equal(" 相手 ", run.GetStr("STR", 4));
    }

    [Fact]
    public void DebugPrintAndAssert_SkipEvaluationWhenDisabled_AndRecoverPassivelyWhenAlwaysCapturing()
    {
        string erb = """
            @MAIN
            #DIM DYNAMIC IDX = -1
            A:1 = 42
            DEBUGPRINTFORML valid={A:1}
            DEBUGPRINTFORML faulty={NO:IDX}_THUMB
            ASSERT NO:IDX == 0
            A:0 = 999
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, throwOnError: true);

        // 1. Normal non-debug runtime (UseDebugCommand=false, AlwaysCaptureDebugPrint=false): skips DEBUGPRINT* & ASSERT completely
        using (var engDisabled = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default with { UseDebugCommand = false }))
        {
            engDisabled.PushEntryFrame(compiled.Module.Functions[0]);
            Assert.Equal(EngineStepStatus.Completed, engDisabled.Step());
            Assert.Equal(999L, engDisabled.FastVariables!.GetInt("A", 0));
            Assert.Empty(engDisabled.DebugLog);
        }

        // 2. Standalone passive capture (UseDebugCommand=false, AlwaysCaptureDebugPrint=true): captures valid line, skips faulty line without crashing
        using (var engPassive = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default with { UseDebugCommand = false }) { Language = "en" })
        {
            engPassive.AlwaysCaptureDebugPrint = true;
            engPassive.PushEntryFrame(compiled.Module.Functions[0]);
            Assert.Equal(EngineStepStatus.Completed, engPassive.Step());
            Assert.Equal(999L, engPassive.FastVariables!.GetInt("A", 0));
            Assert.Contains(engPassive.DebugLog, static line => line == "valid=42");
            Assert.Contains(engPassive.TraceLog, static e => e.Category == "DEBUGPRINT" && e.Message.Contains("Skipped faulty DEBUGPRINT*", StringComparison.Ordinal));
        }

        // 3. Explicit debug mode (UseDebugCommand=true): evaluates DEBUGPRINTFORML normally and surfaces the fault
        using (var engDebug = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default with { UseDebugCommand = true }))
        {
            engDebug.PushEntryFrame(compiled.Module.Functions[0]);
            Assert.Equal(EngineStepStatus.Faulted, engDebug.Step());
            Assert.IsType<ArgumentOutOfRangeException>(engDebug.FaultException);
        }
    }

    [Fact]
    public void RuntimeDynamicCompiler_CachedGetVarSetVarFastPaths_HandleScalarsLoopsStaticsAndReadOnly()
    {
        string erh = """
            #DIM GLOBAL_SCALAR
            #DIMS GLOBAL_STR
            #DIM ARR, 20
            #DIMS SARR, 20
            """;

        string erb = """
            @MAIN
            #DIM DYNAMIC IDX
            #DIM DYNAMIC SUM_I
            #DIMS DYNAMIC JOIN_S

            SETVAR "GLOBAL_SCALAR", 55
            SETVAR "GLOBAL_STR", "hello"
            A:0 = GETVAR("GLOBAL_SCALAR")
            STR:0 '= GETVARS("GLOBAL_STR")

            ; Const 1D subscript fast path
            SETVAR "ARR:3", 300
            SETVAR "SARR:2", "two"
            A:1 = GETVAR("ARR:3")
            STR:1 '= GETVARS("SARR:2")

            ; Dynamic #DIM DYNAMIC loop index fast path (mutated across iterations)
            FOR IDX, 0, 10
                SETVAR @"ARR:IDX", IDX * 10
                SETVAR @"SARR:IDX", @"v{IDX}"
            NEXT
            FOR IDX, 0, 10
                SUM_I += GETVAR(@"ARR:IDX")
                JOIN_S += GETVARS(@"SARR:IDX")
            NEXT
            A:2 = SUM_I
            STR:2 '= JOIN_S

            ; Function-static LOCAL subscript fast path
            FOR LOCAL, 0, 5
                SETVAR "ARR:LOCAL", LOCAL + 100
            NEXT
            A:3 = 0
            FOR LOCAL, 0, 5
                A:3 += GETVAR("ARR:LOCAL")
            NEXT

            ; Complex expression subscript fallback (cached AST)
            IDX = 4
            A:4 = GETVAR("ARR:(IDX - 1)")
            A:5 = GETVAR("CHARANUM")
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(55L, run.GetInt("A", 0));
        Assert.Equal("hello", run.GetStr("STR", 0));
        Assert.Equal(300L, run.GetInt("A", 1));
        Assert.Equal("two", run.GetStr("STR", 1));
        Assert.Equal(450L, run.GetInt("A", 2));
        Assert.Equal("v0v1v2v3v4v5v6v7v8v9", run.GetStr("STR", 2));
        Assert.Equal(510L, run.GetInt("A", 3));
        Assert.Equal(103L, run.GetInt("A", 4));
        Assert.Equal(0L, run.GetInt("A", 5));

        // Verify read-only builtin variable (CHARANUM) still rejects SETVAR even after cached GETVAR
        string readonlyErb = """
            @MAIN
            A:0 = GETVAR("CHARANUM")
            SETVAR "CHARANUM", 999
            """;
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", readonlyErb);
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, throwOnError: true);
        using var engine = new EmueraEngine(compiled.Module, vfs);
        new RuntimeDynamicCompiler(compiled.Module, compiled.Symbols).AttachTo(engine);
        engine.PushEntryFrame(compiled.Module.Functions[0]);
        Assert.Equal(EngineStepStatus.Faulted, engine.Step());
        Assert.IsType<InvalidOperationException>(engine.FaultException);
    }

    [Fact]
    public void RuntimeDynamicCompiler_LazyHydration_PreservesFunctionIdConstDefaultsAndKeywordSubscripts()
    {
        string erh = """
            #DIM DECK_BUF, 20
            #DIM CONST CARD_A = 2120
            #DIM CONST CARD_B = 2121
            """;

        // Declare several functions BEFORE POOL_COUNT so POOL_COUNT's real FunctionId != 0/1
        string erb = """
            @DUMMY_ZERO(REF_ARG)
            #DIM REF REF_ARG
            RETURN 999

            @DUMMY_ONE
            RETURN GETVAR("")

            @MAIN
            SETVAR @"DECK_BUF:POOL_COUNT(1)", CARD_A
            SETVAR @"DECK_BUF:POOL_COUNT(0)", CARD_B
            SETVAR @"DECK_BUF:POOL_COUNT(0)", GETVAR("CARD_A") + 5
            A:0 = DECK_BUF:0
            A:1 = DECK_BUF:1
            A:2 = DECK_BUF:2
            A:3 = GETVAR("CARD_B")
            SETVAR "FLAG:CUSTOM_KEY", 77
            A:4 = GETVAR("FLAG:CUSTOM_KEY")
            RETURN 0

            @POOL_COUNT(RESET_FLAG)
            #FUNCTION
            #DIM CNT
            #DIM DYNAMIC RESET_FLAG
            IF RESET_FLAG
                CNT = 0
                RETURNF 0
            ELSE
                CNT += 1
                RETURNF CNT
            ENDIF
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/HEADER.ERH", erh);
        vfs.AddFile("ERB/MAIN.ERB", erb);

        var external = new CompilerExternalContext
        {
            KeywordResolver = (string varName, int dimIdx, string kw, out long idx) =>
            {
                if (varName.Equals("FLAG", StringComparison.OrdinalIgnoreCase) && dimIdx == 0 && kw == "CUSTOM_KEY")
                {
                    idx = 12;
                    return true;
                }

                idx = 0;
                return false;
            },
        };

        var compiler = new ErbProjectCompiler(CompilerOptions.Default, external);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);

        // Simulate loading from precompiled .heb bytecode: discard compilation.Symbols and rebuild lazily!
        SymbolTable lazySymbols = RuntimeDynamicCompiler.CreateSharedSymbolTable(compiled.Module, external);
        using var engine = new EmueraEngine(compiled.Module, vfs);
        new RuntimeDynamicCompiler(compiled.Module, lazySymbols).AttachTo(engine);

        FunctionDescriptor mainFn = compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        engine.PushEntryFrame(mainFn);
        EngineStepStatus st = engine.Step(100_000);

        Assert.Null(engine.FaultException);
        Assert.Equal(EngineStepStatus.Completed, st);
        Assert.True(engine.FastVariables!.TryResolveSlot("A", out int aSlot));
        Assert.True(engine.FastVariables.TryResolveSlot("FLAG", out int flagSlot));
        Assert.Equal(2120L, engine.FastVariables.GetInt1D(aSlot, 0));
        Assert.Equal(2121L, engine.FastVariables.GetInt1D(aSlot, 1));
        Assert.Equal(2125L, engine.FastVariables.GetInt1D(aSlot, 2));
        Assert.Equal(2121L, engine.FastVariables.GetInt1D(aSlot, 3));
        Assert.Equal(77L, engine.FastVariables.GetInt1D(aSlot, 4));
        Assert.Equal(77L, engine.FastVariables.GetInt1D(flagSlot, 12));
    }

    [Fact]
    public void ChkData_ReturnsUpstreamStatusCodes_And_ZeroedSystemDefaultsSurviveSaveLoad()
    {
        const string erb = """
            @SYSTEM_TITLE
            CALL TEST_CHKDATA
            CALL TEST_SAVE_ZERO_DEFAULTS
            QUIT

            @TEST_CHKDATA
            CHKDATA 0
            GLOBAL:0 = RESULT
            GLOBALS:0 = %RESULTS%
            CHKDATA 1
            GLOBAL:1 = RESULT
            CHKDATA 2
            GLOBAL:2 = RESULT
            CHKDATA 3
            GLOBAL:3 = RESULT
            CHKDATA 4
            GLOBAL:4 = RESULT
            RETURN 0

            @TEST_SAVE_ZERO_DEFAULTS
            TARGET = 0
            ASSI = 0
            SAVEDATA 5, "ZeroDefaults"
            TARGET = 7
            ASSI = 3
            LOADDATA 5
            RETURN 0

            @EVENTLOAD
            B:0 = TARGET
            B:1 = ASSI
            QUIT
            """;

        string tempDir = Path.Combine(Path.GetTempPath(), "hypera_chkdata_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("CSV/GameBase.csv", "コード,7153\nバージョン,900\nバージョン違い認める,600\n");
            vfs.AddFile("emuera.config", "セーブデータをバイナリ形式で保存する:YES\nセーブデータをSAVフォルダ内に作成する:YES\n");
            vfs.AddFile("ERB/MAIN.ERB", erb);

            string savDir = Path.Combine(tempDir, "sav");
            Directory.CreateDirectory(savDir);

            // Slot 0: valid old version (800 >= AllowVersion 600)
            File.WriteAllBytes(Path.Combine(savDir, "save00.sav"),
                Hypera.Persistence.EraSaveSerializer.Save(new Hypera.Persistence.EraSaveSnapshot
                {
                    Header = new Hypera.Persistence.EraSaveHeader(7153L, 800L, "ValidSlot0", Hypera.Persistence.EraSaveFileType.Normal),
                }, Hypera.Persistence.EraSaveFormat.Binary));
            // Slot 1: missing
            // Slot 2: wrong game code
            File.WriteAllBytes(Path.Combine(savDir, "save02.sav"),
                Hypera.Persistence.EraSaveSerializer.Save(new Hypera.Persistence.EraSaveSnapshot
                {
                    Header = new Hypera.Persistence.EraSaveHeader(9999L, 900L, "WrongCode", Hypera.Persistence.EraSaveFileType.Normal),
                }, Hypera.Persistence.EraSaveFormat.Binary));
            // Slot 3: version too old (500 < AllowVersion 600)
            File.WriteAllBytes(Path.Combine(savDir, "save03.sav"),
                Hypera.Persistence.EraSaveSerializer.Save(new Hypera.Persistence.EraSaveSnapshot
                {
                    Header = new Hypera.Persistence.EraSaveHeader(7153L, 500L, "TooOld", Hypera.Persistence.EraSaveFileType.Normal),
                }, Hypera.Persistence.EraSaveFormat.Binary));
            // Slot 4: corrupted binary file
            File.WriteAllBytes(Path.Combine(savDir, "save04.sav"),
                [0x89, 0x45, 0x52, 0x41, 0x0D, 0x0A, 0x1A, 0x0A, 0x10, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x99]);

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, new HyperaGameLoadOptions
            {
                SaveDirectory = tempDir,
                AutoStartSystemFlow = true,
            });

            EmueraEngine engine = host.Engine;
            for (int i = 0; i < 20 && engine.Step(100_000) == EngineStepStatus.Running; i++) { }
            Assert.Null(engine.FaultException);
            Assert.Equal(EngineStepStatus.Completed, engine.Status);

            Assert.True(engine.FastVariables!.TryResolveSlot("GLOBAL", out int gSlot));
            Assert.True(engine.FastVariables.TryResolveSlot("GLOBALS", out int gsSlot));
            Assert.Equal(0L, engine.FastVariables.GetInt1D(gSlot, 0));
            Assert.Equal("ValidSlot0", engine.FastVariables.GetStr1D(gsSlot, 0));
            Assert.Equal(1L, engine.FastVariables.GetInt1D(gSlot, 1));
            Assert.Equal(2L, engine.FastVariables.GetInt1D(gSlot, 2));
            Assert.Equal(3L, engine.FastVariables.GetInt1D(gSlot, 3));
            Assert.Equal(4L, engine.FastVariables.GetInt1D(gSlot, 4));

            Assert.True(engine.FastVariables.TryResolveSlot("B", out int bSlot));
            Assert.Equal(0L, engine.FastVariables.GetInt1D(bSlot, 0));
            Assert.Equal(0L, engine.FastVariables.GetInt1D(bSlot, 1));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ChkData_ReturnsCode4_ForEmptyAndCorruptedTextSaves_EvenWhenGameCodeAndVersionAreZero()
    {
        const string erb = """
            @SYSTEM_TITLE
            CHKDATA 0
            GLOBAL:0 = RESULT
            CHKDATA 1
            GLOBAL:1 = RESULT
            CHKDATA 2
            GLOBAL:2 = RESULT
            QUIT
            """;

        string tempDir = Path.Combine(Path.GetTempPath(), "hypera_chkdata_text_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("CSV/GameBase.csv", "コード,0\nバージョン,0\n");
            vfs.AddFile("emuera.config", "セーブデータをSAVフォルダ内に作成する:YES\n");
            vfs.AddFile("ERB/MAIN.ERB", erb);

            string savDir = Path.Combine(tempDir, "sav");
            Directory.CreateDirectory(savDir);

            // Slot 0: empty text save
            File.WriteAllText(Path.Combine(savDir, "save00.sav"), string.Empty, Encoding.UTF8);
            // Slot 1: garbage text save
            File.WriteAllText(Path.Combine(savDir, "save01.sav"), "corrupted text payload\r\nnot a save\r\n", Encoding.UTF8);
            // Slot 2: 3-line truncated text save (missing line 4)
            File.WriteAllText(Path.Combine(savDir, "save02.sav"), "0\r\n0\r\ntruncated\r\n", Encoding.UTF8);

            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, new HyperaGameLoadOptions
            {
                SaveDirectory = tempDir,
                AutoStartSystemFlow = true,
            });

            EmueraEngine engine = host.Engine;
            for (int i = 0; i < 20 && engine.Step(100_000) == EngineStepStatus.Running; i++) { }
            Assert.Null(engine.FaultException);
            Assert.Equal(EngineStepStatus.Completed, engine.Status);

            Assert.True(engine.FastVariables!.TryResolveSlot("GLOBAL", out int gSlot));
            Assert.Equal(4L, engine.FastVariables.GetInt1D(gSlot, 0));
            Assert.Equal(4L, engine.FastVariables.GetInt1D(gSlot, 1));
            Assert.Equal(4L, engine.FastVariables.GetInt1D(gSlot, 2));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ImplicitTargetCharaSubscript_ResolvesCsvTalentNotCollidingCharaName_AndRelationDim1ResolvesCharaNo()
    {
        // Regression test: Chara5514 has Name='小悪魔' AND Talent.csv has 86='小悪魔'.
        // 'TALENT:小悪魔' has 1 subscript (implicit TARGET -> final dimIndex=1), so it MUST resolve
        // against Talent.csv (86), NOT Chara5514 (5514). Meanwhile 'RELATION:小悪魔' (dimIndex=1)
        // MUST resolve against Chara5514 (5514).
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/VariableSize.csv", "TALENT,1000\nRELATION,10000\n")
            .AddFile("CSV/Talent.csv", "86,小悪魔\n")
            .AddFile("CSV/Chara0.csv", "番号,0\n名前,主人公\n呼び名,主人公\n")
            .AddFile("CSV/Chara5514.csv", "番号,5514\n名前,小悪魔\n呼び名,小悪魔\n")
            .AddFile("ERH/MY_CDATA.ERH", "#DIM CHARADATA MY_CDATA, 20\n")
            .AddFile("ERH/MY_CDATA.ERD", "7,SPECIAL_FLAG\n")
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                ADDCHARA 0
                TARGET = 0
                TALENT:小悪魔 = 1
                A:0 = TALENT:0:86
                A:1 = TALENT:TARGET:小悪魔
                A:2 = GETVAR("TALENT:小悪魔")
                SETVAR "TALENT:小悪魔", 3
                A:3 = TALENT:0:86
                RELATION:小悪魔 = 150
                A:4 = RELATION:0:5514
                A:5 = RELATION:0:小悪魔
                MY_CDATA:SPECIAL_FLAG = 42
                A:6 = MY_CDATA:0:7
                A:7 = MY_CDATA:0:SPECIAL_FLAG
                RETURN 0
                """);

        var options = CompilerOptions.Default with { UseERD = true };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, options);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, options.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: options, external: ext, gameData: gameData);
        Assert.Null(run.Engine.FaultException);
        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(1L, run.GetInt("A", 1));
        Assert.Equal(1L, run.GetInt("A", 2));
        Assert.Equal(3L, run.GetInt("A", 3));
        Assert.Equal(150L, run.GetInt("A", 4));
        Assert.Equal(150L, run.GetInt("A", 5));
        Assert.Equal(42L, run.GetInt("A", 6));
        Assert.Equal(42L, run.GetInt("A", 7));
    }

    [Fact]
    public void DynamicVarEval_ResolvesCharaErdKeywords_CdflagDimensions_AndCharaIndexVars()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/VariableSize.csv", "CDFLAG,10,10\n")
            .AddFile("CSV/CFLAG.ERD", "5,AFFECTION\n")
            .AddFile("CSV/Cdflag1.csv", "2,GROUP_A\n")
            .AddFile("CSV/Cdflag2.csv", "4,ITEM_B\n")
            .AddFile("CSV/Chara0.csv", "番号,0\n名前,主人公\n呼び名,主人公\n")
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                #DIM DYNAMIC AFFECTION = 0
                ADDCHARA 0
                TARGET = 0
                SETVAR "CFLAG:0:AFFECTION", 77
                SETVAR "CDFLAG:0:GROUP_A:ITEM_B", 88
                A:0 = GETVAR("CFLAG:0:AFFECTION")
                A:1 = GETVAR("CFLAG:AFFECTION")
                A:2 = GETVAR("CDFLAG:0:GROUP_A:ITEM_B")
                A:3 = CDFLAG:0:2:4
                A:4 = GETVAR("CFLAG:AFFECTION:AFFECTION")
                A:5 = GETNUM(CDFLAG, "GROUP_A", 1)
                A:6 = GETNUM(CDFLAG, "ITEM_B", 2)
                A:7 = GETNUM(CDFLAG, "GROUP_A", 3)
                STR:0 '= STRFORM("{CFLAG:0:AFFECTION}:{CDFLAG:0:GROUP_A:ITEM_B}")
                RETURN 0
                """);

        var options = CompilerOptions.Default with { UseERD = true };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, options);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, options.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: options, external: ext, gameData: gameData);
        Assert.Null(run.Engine.FaultException);
        Assert.Equal(77L, run.GetInt("A", 0));
        Assert.Equal(77L, run.GetInt("A", 1));
        Assert.Equal(88L, run.GetInt("A", 2));
        Assert.Equal(88L, run.GetInt("A", 3));
        Assert.Equal(77L, run.GetInt("A", 4));
        Assert.Equal(2L, run.GetInt("A", 5));
        Assert.Equal(4L, run.GetInt("A", 6));
        Assert.Equal(-1L, run.GetInt("A", 7));
        Assert.Equal("77:88", run.GetStr("STR", 0));
    }

    [Fact]
    public void MapGetKeys_TwoArgByRef_DoOutputAndMissingMapParity()
    {
        string erb = """
            @MAIN
            #DIMS DYNAMIC OUT, 4 = "old0", "old1", "old2", "old3"
            CALLF MAP_CREATE("M")
            CALLF MAP_SET("M", "k1", "v1")
            CALLF MAP_SET("M", "k2", "v2")

            ; 1. 2-arg ByRef (omitted doOutput defaults to 1): writes keys, preserves trailing slots, updates RESULT, preserves RESULTS, returns ""
            RESULT = 99
            RESULTS:0 '= "keep_res"
            STR:0 '= MAP_GETKEYS("M", OUT)
            A:0 = RESULT
            STR:1 '= OUT:0
            STR:2 '= OUT:1
            STR:3 '= OUT:2
            STR:4 '= OUT:3
            STR:5 '= RESULTS:0

            ; 2. 3-arg ByRef with doOutput == 1: writes keys, preserves trailing slots, updates RESULT, returns ""
            RESULT = 88
            OUT:0 '= "a0"
            OUT:1 '= "a1"
            OUT:2 '= "keep2"
            OUT:3 '= "keep3"
            STR:6 '= MAP_GETKEYS("M", OUT, 1)
            A:1 = RESULT
            STR:7 '= OUT:0
            STR:8 '= OUT:1
            STR:9 '= OUT:2
            STR:10 '= OUT:3

            ; 3. 3-arg ByRef with doOutput == 0: no-op (preserves OUT and RESULT, returns "")
            RESULT = 77
            OUT:0 '= "stay0"
            OUT:1 '= "stay1"
            OUT:2 '= "stay2"
            STR:11 '= MAP_GETKEYS("M", OUT, 0)
            A:2 = RESULT
            STR:12 '= OUT:0
            STR:13 '= OUT:1
            STR:14 '= OUT:2

            ; 4. 2-arg RESULTS with doOutput == 0: no-op (preserves RESULTS and RESULT, returns "")
            RESULT = 66
            RESULTS:0 '= "r0"
            RESULTS:1 '= "r1"
            RESULTS:2 '= "r2"
            STR:15 '= MAP_GETKEYS("M", 0)
            A:3 = RESULT
            STR:16 '= RESULTS:0
            STR:17 '= RESULTS:1
            STR:18 '= RESULTS:2

            ; 5. 2-arg RESULTS with doOutput == 1: writes keys to RESULTS, preserves trailing RESULTS slots, updates RESULT, returns RESULTS:0
            RESULT = 55
            STR:19 '= MAP_GETKEYS("M", 1)
            A:4 = RESULT
            STR:20 '= RESULTS:0
            STR:21 '= RESULTS:1
            STR:22 '= RESULTS:2

            ; 6. Missing map: returns "", preserves OUT/RESULTS and preserves RESULT
            RESULT = 44
            OUT:0 '= "miss_out0"
            STR:23 '= MAP_GETKEYS("NO_SUCH_MAP", OUT)
            A:5 = RESULT
            STR:24 '= OUT:0

            RESULT = 33
            STR:25 '= MAP_GETKEYS("NO_SUCH_MAP", OUT, 1)
            A:6 = RESULT
            STR:26 '= OUT:0

            RESULT = 22
            RESULTS:0 '= "miss_res0"
            STR:27 '= MAP_GETKEYS("NO_SUCH_MAP", 1)
            A:7 = RESULT
            STR:28 '= RESULTS:0
            RETURN 0
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Null(run.Engine.FaultException);

        // 1. 2-arg ByRef (omitted doOutput -> writes keys, preserves trailing slots, updates RESULT, preserves RESULTS)
        Assert.Equal(string.Empty, run.GetStr("STR", 0));
        Assert.Equal(2L, run.GetInt("A", 0));
        Assert.Equal(["k1", "k2"], new[] { run.GetStr("STR", 1), run.GetStr("STR", 2) }.OrderBy(static k => k).ToArray());
        Assert.Equal("old2", run.GetStr("STR", 3));
        Assert.Equal("old3", run.GetStr("STR", 4));
        Assert.Equal("keep_res", run.GetStr("STR", 5));

        // 2. 3-arg ByRef with doOutput == 1
        Assert.Equal(string.Empty, run.GetStr("STR", 6));
        Assert.Equal(2L, run.GetInt("A", 1));
        Assert.Equal(["k1", "k2"], new[] { run.GetStr("STR", 7), run.GetStr("STR", 8) }.OrderBy(static k => k).ToArray());
        Assert.Equal("keep2", run.GetStr("STR", 9));
        Assert.Equal("keep3", run.GetStr("STR", 10));

        // 3. 3-arg ByRef with doOutput == 0 (no-op)
        Assert.Equal(string.Empty, run.GetStr("STR", 11));
        Assert.Equal(77L, run.GetInt("A", 2));
        Assert.Equal("stay0", run.GetStr("STR", 12));
        Assert.Equal("stay1", run.GetStr("STR", 13));
        Assert.Equal("stay2", run.GetStr("STR", 14));

        // 4. 2-arg RESULTS with doOutput == 0 (no-op)
        Assert.Equal(string.Empty, run.GetStr("STR", 15));
        Assert.Equal(66L, run.GetInt("A", 3));
        Assert.Equal("r0", run.GetStr("STR", 16));
        Assert.Equal("r1", run.GetStr("STR", 17));
        Assert.Equal("r2", run.GetStr("STR", 18));

        // 5. 2-arg RESULTS with doOutput == 1
        Assert.Equal(run.GetStr("STR", 20), run.GetStr("STR", 19));
        Assert.Equal(2L, run.GetInt("A", 4));
        Assert.Equal(["k1", "k2"], new[] { run.GetStr("STR", 20), run.GetStr("STR", 21) }.OrderBy(static k => k).ToArray());
        Assert.Equal("r2", run.GetStr("STR", 22));

        // 6. Missing map (ByRef 2-arg, ByRef 3-arg, RESULTS 2-arg)
        Assert.Equal(string.Empty, run.GetStr("STR", 23));
        Assert.Equal(44L, run.GetInt("A", 5));
        Assert.Equal("miss_out0", run.GetStr("STR", 24));

        Assert.Equal(string.Empty, run.GetStr("STR", 25));
        Assert.Equal(33L, run.GetInt("A", 6));
        Assert.Equal("miss_out0", run.GetStr("STR", 26));

        Assert.Equal(string.Empty, run.GetStr("STR", 27));
        Assert.Equal(22L, run.GetInt("A", 7));
        Assert.Equal("miss_res0", run.GetStr("STR", 28));
    }

    [Fact]
    public void ArrayCopy_MultiDimStrideParity_AndValidationErrors()
    {
        // 1. 2D numeric & string stride-aware copy + 3D numeric copy + CONST source read
        string erh = """
            #DIM CONST C_ARR, 3 = 1, 2, 3
            """;

        string erb = """
            @MAIN
            #DIM DYNAMIC SRC2, 3, 2
            #DIM DYNAMIC DST2, 3, 4
            #DIMS DYNAMIC SSRC2, 3, 2
            #DIMS DYNAMIC SDST2, 3, 4
            #DIM DYNAMIC SRC3, 2, 2, 2
            #DIM DYNAMIC DST3, 2, 3, 4
            #DIM DYNAMIC FROM_CONST, 3

            SRC2:0:0 = 1
            SRC2:0:1 = 2
            SRC2:1:0 = 3
            SRC2:1:1 = 4
            SRC2:2:0 = 5
            SRC2:2:1 = 6
            DST2:0:2 = 99
            DST2:0:3 = 99
            ARRAYCOPY "SRC2", "DST2"
            A:0 = DST2:0:0
            A:1 = DST2:0:1
            A:2 = DST2:0:2
            A:3 = DST2:0:3
            A:4 = DST2:1:0
            A:5 = DST2:1:1
            A:6 = DST2:2:0
            A:7 = DST2:2:1

            SSRC2:0:0 '= "r0c0"
            SSRC2:0:1 '= "r0c1"
            SSRC2:1:0 '= "r1c0"
            SSRC2:1:1 '= "r1c1"
            SSRC2:2:0 '= "r2c0"
            SSRC2:2:1 '= "r2c1"
            SDST2:0:2 '= "KEEP"
            SDST2:0:3 '= "KEEP2"
            ARRAYCOPY "SSRC2", "SDST2"
            STR:0 '= SDST2:0:0
            STR:1 '= SDST2:0:1
            STR:2 '= SDST2:0:2
            STR:3 '= SDST2:1:0
            STR:4 '= SDST2:2:1

            SRC3:0:0:0 = 11
            SRC3:1:1:1 = 88
            ARRAYCOPY "SRC3", "DST3"
            A:10 = DST3:0:0:0
            A:11 = DST3:1:1:1
            A:12 = DST3:0:0:2
            A:13 = DST3:1:2:3

            ARRAYCOPY "C_ARR", "FROM_CONST"
            A:20 = FROM_CONST:0
            A:21 = FROM_CONST:1
            A:22 = FROM_CONST:2
            RETURN 0
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(1L, run.GetInt("A", 0));
        Assert.Equal(2L, run.GetInt("A", 1));
        Assert.Equal(99L, run.GetInt("A", 2));
        Assert.Equal(99L, run.GetInt("A", 3));
        Assert.Equal(3L, run.GetInt("A", 4));
        Assert.Equal(4L, run.GetInt("A", 5));
        Assert.Equal(5L, run.GetInt("A", 6));
        Assert.Equal(6L, run.GetInt("A", 7));

        Assert.Equal("r0c0", run.GetStr("STR", 0));
        Assert.Equal("r0c1", run.GetStr("STR", 1));
        Assert.Equal("KEEP", run.GetStr("STR", 2));
        Assert.Equal("r1c0", run.GetStr("STR", 3));
        Assert.Equal("r2c1", run.GetStr("STR", 4));

        Assert.Equal(11L, run.GetInt("A", 10));
        Assert.Equal(88L, run.GetInt("A", 11));
        Assert.Equal(0L, run.GetInt("A", 12));
        Assert.Equal(0L, run.GetInt("A", 13));

        Assert.Equal(1L, run.GetInt("A", 20));
        Assert.Equal(2L, run.GetInt("A", 21));
        Assert.Equal(3L, run.GetInt("A", 22));

        // 2. Rank mismatch (1D -> 2D) throws InvalidOperationException
        string rankMismatchErb = """
            @MAIN
            #DIM DYNAMIC SRC1, 4
            #DIM DYNAMIC DST2, 2, 2
            ARRAYCOPY "SRC1", "DST2"
            RETURN 0
            """;
        Assert.Throws<InvalidOperationException>(() => CompilerTestHarness.CompileAndRun(rankMismatchErb));

        // 3. 0D scalar source or destination (SAVEDATA_TEXT) throws InvalidOperationException
        string scalarSrcErb = """
            @MAIN
            #DIMS DYNAMIC DST1, 4
            ARRAYCOPY "SAVEDATA_TEXT", "DST1"
            RETURN 0
            """;
        Assert.Throws<InvalidOperationException>(() => CompilerTestHarness.CompileAndRun(scalarSrcErb));

        string scalarDstErb = """
            @MAIN
            #DIMS DYNAMIC SRC1, 4
            ARRAYCOPY "SRC1", "SAVEDATA_TEXT"
            RETURN 0
            """;
        Assert.Throws<InvalidOperationException>(() => CompilerTestHarness.CompileAndRun(scalarDstErb));

        // 4. Read-only / CONST destination throws InvalidOperationException
        string constTargetErb = """
            @MAIN
            #DIM DYNAMIC SRC1, 3
            SRC1:0 = 10
            ARRAYCOPY "SRC1", "C_ARR"
            RETURN 0
            """;
        Assert.Throws<InvalidOperationException>(() => CompilerTestHarness.CompileAndRun(constTargetErb, erhSource: erh));
    }
}
