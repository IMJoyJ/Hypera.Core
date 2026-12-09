using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class Phase2OptimizationPipelineTests
{
    private static CompilerOptions MakeOptions(
        BytecodeOptimizationProfile profile,
        bool forceDiscardDeadArgParams = false,
        bool skiaRealNumericProfile = false) =>
        new()
        {
            IgnoreUncalledFunction = false,
            OptimizationProfile = profile,
            ForceDiscardDeadArgParams = forceDiscardDeadArgParams,
            SkiaRealNumericProfile = skiaRealNumericProfile,
        };

    private static FunctionDescriptor GetFunction(BytecodeModule module, string name) =>
        module.Functions.First(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static Instruction[] GetFunctionInstructions(BytecodeModule module, string name)
    {
        FunctionDescriptor fn = GetFunction(module, name);
        return module.Instructions.AsSpan(fn.EntryPc, fn.InstructionCount).ToArray();
    }

    private static (EmueraEngine Engine, VariableStore Vars, string Printed) RoundTripAndRun(
        BytecodeModule compiled,
        string entryFunctionName = "MAIN",
        CompilerMemoryVfs? vfs = null)
    {
        BytecodeVerifier.Verify(compiled);
        byte[] bytes = BytecodeSerializer.Serialize(compiled);
        BytecodeModule reloaded = BytecodeSerializer.Deserialize(bytes);
        BytecodeVerifier.Verify(reloaded);

        Assert.Equal(BytecodeModuleHeader.CurrentVersion, reloaded.Header.Version);
        Assert.Equal(compiled.ModuleFlags, reloaded.ModuleFlags);
        Assert.Equal((ushort)compiled.ModuleFlags, reloaded.Header.Flags);
        Assert.Equal(compiled.DefaultFunctionStaticSizes, reloaded.DefaultFunctionStaticSizes);

        CompilerMemoryVfs activeVfs = vfs ?? new CompilerMemoryVfs();
        var engine = new EmueraEngine(reloaded, activeVfs);
        var vars = (VariableStore)engine.Variables!;
        foreach (VariableSlotDescriptor desc in reloaded.StaticVariables)
        {
            if (desc.IsCharaData || desc.SlotId < 0)
            {
                continue;
            }

            if (desc.ValueKind is VariableValueKind.Int or VariableValueKind.Real
                && !desc.DefaultIntValues.IsDefaultOrEmpty)
            {
                vars.GetSlotOrThrow(desc.SlotId).ApplyInitialIntValues([.. desc.DefaultIntValues]);
            }
            else if (desc.ValueKind == VariableValueKind.Str
                && !desc.DefaultStrValues.IsDefaultOrEmpty)
            {
                vars.GetSlotOrThrow(desc.SlotId).ApplyInitialStrValues([.. desc.DefaultStrValues]);
            }
        }

        _ = new RuntimeDynamicCompiler(reloaded).AttachTo(engine);
        FunctionDescriptor entry = GetFunction(reloaded, entryFunctionName);
        engine.PushEntryFrame(entry);

        EngineStepStatus status = engine.Step(500_000);
        if (status == EngineStepStatus.Faulted && engine.FaultException is not null)
        {
            throw engine.FaultException;
        }

        DisplaySnapshot snap = engine.CaptureSnapshot();
        var sb = new StringBuilder();
        foreach (DisplayOperation op in snap.Operations)
        {
            if (op.Kind is DisplayOperationKind.PrintTextSpan or DisplayOperationKind.PrintButtonSpan)
            {
                sb.Append(op.Text);
            }
            else if (op.Kind == DisplayOperationKind.NewLine)
            {
                sb.Append('\n');
            }
        }

        return (engine, vars, sb.ToString());
    }

    [Fact]
    public void Superinstructions_AllSeventeenNewOpCodes_EmitVerifyAndMatchBaseline()
    {
        const string erb = """
            @MAIN
            ADDVOIDCHARA
            ADDVOIDCHARA
            TARGET = 0
            MASTER = 1
            A:1 = 10
            A:2 = A:1 + 5
            A:3 = A:2 - 3
            A:4 = 100 - A:3
            A:5 = A:3 * 4
            A:6 = (A:5 == 48)
            A:7 = (10 < A:1)
            SAVESTR:1 '= "hello"
            SAVESTR:2 '= "pre-" + SAVESTR:1 + "-suf"
            SAVESTR:3 '= @"val={A:2}!"
            CFLAG:5 = 77
            CFLAG:TARGET:6 = A:2
            A:8 = CFLAG:5 + CFLAG:TARGET:6
            CSTR:2 '= "tag"
            SAVESTR:4 '= CSTR:2
            CFLAG:MASTER:5 = -12
            A:9 = CFLAG:MASTER:5
            A:1 += 7
            A:10 = A:1++
            A:11 = ++A:1
            IF A:8 > 80
                A:12 = 1
            ENDIF
            IF A:2 == A:3
                A:13 = 99
            ELSE
                A:13 = 2
            ENDIF
            PRINTFORML num={A:5}
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        BytecodeModule unoptMod = unopt.Compilation.Module;
        BytecodeModule optMod = opt.Compilation.Module;
        BytecodeModule relMod = rel.Compilation.Module;

        // DebugUnoptimized must emit plain v4 baseline (NONE of the 17 Phase 2 superinstructions).
        OpCode[] all17 =
        [
            OpCode.AddIntImm,
            OpCode.SubIntImm,
            OpCode.MulIntImm,
            OpCode.CmpIntImm,
            OpCode.LoadCharaInt1DImm,
            OpCode.StoreCharaInt1DImm,
            OpCode.LoadCharaStr1DImm,
            OpCode.StoreCharaStr1DImm,
            OpCode.FormatStr1,
            OpCode.AddStoreStaticInt1DImm,
            OpCode.StoreCharaInt1DImmVal,
            OpCode.LoadStaticInt1DImm,
            OpCode.StoreStaticInt1DImm,
            OpCode.LoadStaticStr1DImm,
            OpCode.StoreStaticStr1DImm,
            OpCode.JumpIfCmpInt,
            OpCode.JumpIfCmpImm,
        ];

        foreach (OpCode op in all17)
        {
            Assert.DoesNotContain(unoptMod.Instructions, i => i.Op == op);
            Assert.Contains(optMod.Instructions, i => i.Op == op);
            Assert.Contains(relMod.Instructions, i => i.Op == op);
        }

        // Verify SubIntImm Aux=1 (imm - lhs) was emitted for `100 - A:3`.
        Assert.Contains(relMod.Instructions, i => i.Op == OpCode.SubIntImm && i.Aux == 1 && i.Immediate == 100);

        // Verify exact semantic parity across DebugUnoptimized, DebugOptimized, Release, and .heb v4 round-trip.
        (_, VariableStore rtVars, string rtPrint) = RoundTripAndRun(relMod);
        for (int idx = 1; idx <= 13; idx++)
        {
            long expected = unopt.GetInt("A", idx);
            Assert.Equal(expected, opt.GetInt("A", idx));
            Assert.Equal(expected, rel.GetInt("A", idx));
            Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
            Assert.Equal(expected, rtVars.GetInt(aSlot, [idx]));
        }

        for (int idx = 1; idx <= 4; idx++)
        {
            string expected = unopt.GetStr("SAVESTR", idx);
            Assert.Equal(expected, opt.GetStr("SAVESTR", idx));
            Assert.Equal(expected, rel.GetStr("SAVESTR", idx));
            Assert.True(rtVars.TryResolveSlot("SAVESTR", out int sSlot));
            Assert.Equal(expected, rtVars.GetStr(sSlot, [idx]));
        }

        Assert.Equal("num=48\n", unopt.PrintedOutput);
        Assert.Equal(unopt.PrintedOutput, opt.PrintedOutput);
        Assert.Equal(unopt.PrintedOutput, rel.PrintedOutput);
        Assert.Equal(unopt.PrintedOutput, rtPrint);

        // Verify baseline module flags.
        Assert.Equal(BytecodeModuleFlags.None, unoptMod.ModuleFlags & (BytecodeModuleFlags.IsOptimized | BytecodeModuleFlags.IsReleaseBuild | BytecodeModuleFlags.CompactAosInstructions | BytecodeModuleFlags.PrunedDefaultFunctionStatics | BytecodeModuleFlags.HasMergedFunctions));
        Assert.True((optMod.ModuleFlags & BytecodeModuleFlags.IsOptimized) != 0);
        Assert.True((optMod.ModuleFlags & BytecodeModuleFlags.CompactAosInstructions) != 0);
        Assert.True((optMod.ModuleFlags & BytecodeModuleFlags.HasLineSourceMap) != 0);
        Assert.True((relMod.ModuleFlags & BytecodeModuleFlags.IsReleaseBuild) != 0);
        Assert.True((relMod.ModuleFlags & BytecodeModuleFlags.IsOptimized) != 0);
        Assert.True((relMod.ModuleFlags & BytecodeModuleFlags.HasLineSourceMap) == 0);
    }

    [Fact]
    public void PrintConst_FromStrForm_ImplicitBegin_AndCondSegZeroSafety()
    {
        const string erb = """
            @MAIN
            A:0 = 7
            A:1 = 1
            PRINTL plain-const
            PRINTFORML multi-{A:0}-and-{A:1}!
            PRINTFORML \@ A:1 ? yes # no \@-tail
            A:1 = 0
            PRINTFORML \@ A:1 ? yes # no \@-tail
            PRINTVL "pv=", A:0, "!"
            HTML_PRINT "<p>hi</p>"
            HTML_PRINT_ISLAND "<p>lit</p>", 5
            HTML_PRINT_ISLAND "<p>dyn</p>", A:0
            STRDATA SAVESTR:0
                DATALIST
                    DATA line1
                    DATAFORM line-{A:0}
                ENDLIST
            ENDDATA
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        Instruction[] insns = GetFunctionInstructions(rel.Compilation.Module, "MAIN");

        // ConstString on PRINTL and non-island HTML_PRINT and dynamic-depth HTML_PRINT_ISLAND.
        Assert.Contains(insns, i => i.Op == OpCode.PrintLine && ((PrintModifierFlags)i.Aux & PrintModifierFlags.ConstString) != 0);
        Assert.Contains(insns, i => i.Op == OpCode.HtmlPrint
            && ((PrintModifierFlags)i.Aux & (PrintModifierFlags.HtmlIsland | PrintModifierFlags.ConstString)) == PrintModifierFlags.ConstString);
        Assert.Contains(insns, i => i.Op == OpCode.HtmlPrint
            && ((PrintModifierFlags)i.Aux & (PrintModifierFlags.HtmlIsland | PrintModifierFlags.HtmlIslandDepthReg | PrintModifierFlags.ConstString))
                == (PrintModifierFlags.HtmlIsland | PrintModifierFlags.HtmlIslandDepthReg | PrintModifierFlags.ConstString));

        // Literal-depth HTML_PRINT_ISLAND MUST NOT set ConstString (depth 5 lives in Immediate!).
        Assert.Contains(insns, i => i.Op == OpCode.HtmlPrint
            && ((PrintModifierFlags)i.Aux & (PrintModifierFlags.HtmlIsland | PrintModifierFlags.HtmlIslandDepthReg | PrintModifierFlags.ConstString))
                == PrintModifierFlags.HtmlIsland
            && i.Immediate == 5);

        // FromStrForm and StrFormImplicitBeginBit used for multi-segment PRINTFORML / PRINTVL / STRDATA.
        Assert.Contains(insns, i => i.Op == OpCode.PrintLine && ((PrintModifierFlags)i.Aux & PrintModifierFlags.FromStrForm) != 0);
        Assert.Contains(insns, i => i.Op is OpCode.StrFormAppendLiteral or OpCode.StrFormAppendInt or OpCode.StrFormAppendStr
            && i.Aux != 0xFFFE
            && (i.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0);

        // Segment-0 ConditionalFormSegment MUST emit explicit StrFormBegin before branching.
        Assert.Contains(insns, i => i.Op == OpCode.StrFormBegin);

        (_, VariableStore rtVars, string rtPrint) = RoundTripAndRun(rel.Compilation.Module);
        Assert.Equal(unopt.PrintedOutput, rel.PrintedOutput);
        Assert.Equal(unopt.PrintedOutput, rtPrint);
        Assert.Equal("line1\nline-7", unopt.GetStr("SAVESTR", 0));
        Assert.Equal("line1\nline-7", rel.GetStr("SAVESTR", 0));
        Assert.True(rtVars.TryResolveSlot("SAVESTR", out int sSlot));
        Assert.Equal("line1\nline-7", rtVars.GetStr(sSlot, [0]));
    }

    [Fact]
    public void ReturnImmediates_EmitForIntAndStr_NeverForSkiaReal()
    {
        const string erb = """
            @RET_INT_CONST
            #FUNCTION
            RETURNF 42

            @RET_INT_EMPTY
            #FUNCTION
            RETURNF

            @RET_STR_CONST
            #FUNCTIONS
            RETURNF "ok"

            @RET_STR_EMPTY
            #FUNCTIONS
            RETURNF

            @RET_REAL_ZERO
            #FUNCTIONF
            RETURNF 0.0

            @RET_REAL_VAL
            #FUNCTIONF
            RETURNF 3.5

            @RET_REAL_EMPTY
            #FUNCTIONF
            RETURNF

            @RET_MULTI
            RETURN 11, 22, 33

            @MAIN
            A:0 = RET_INT_CONST()
            A:1 = RET_INT_EMPTY()
            SAVESTR:0 '= RET_STR_CONST()
            SAVESTR:1 '= RET_STR_EMPTY()
            LOCALF:0 = RET_REAL_ZERO() + RET_REAL_VAL() + RET_REAL_EMPTY()
            A:2 = LOCALF:0 == 3.5
            CALL RET_MULTI
            A:3 = RESULT:0
            A:4 = RESULT:1
            A:5 = RESULT:2
            RETURN 0
            """;

        CompilerOptions relOpts = MakeOptions(BytecodeOptimizationProfile.Release, skiaRealNumericProfile: true);
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: relOpts);
        BytecodeModule mod = rel.Compilation.Module;

        Assert.Contains(GetFunctionInstructions(mod, "RET_INT_CONST"), i => i.Op == OpCode.ReturnInt && i.Aux == 1 && i.Immediate == 42);
        Assert.Contains(GetFunctionInstructions(mod, "RET_INT_EMPTY"), i => i.Op == OpCode.ReturnInt && i.Aux == 1 && i.Immediate == 0);
        Assert.Contains(GetFunctionInstructions(mod, "RET_STR_CONST"), i => i.Op == OpCode.ReturnStr && i.Aux == 1 && mod.StringConstants[i.Immediate] == "ok");
        Assert.Contains(GetFunctionInstructions(mod, "RET_STR_EMPTY"), i => i.Op == OpCode.ReturnStr && i.Aux == 1 && mod.StringConstants[i.Immediate] == string.Empty);

        // SkiaReal #FUNCTIONF methods MUST NEVER use ReturnInt Aux == 1!
        Assert.DoesNotContain(GetFunctionInstructions(mod, "RET_REAL_ZERO"), i => i.Op == OpCode.ReturnInt && i.Aux == 1);
        Assert.DoesNotContain(GetFunctionInstructions(mod, "RET_REAL_VAL"), i => i.Op == OpCode.ReturnInt && i.Aux == 1);
        Assert.DoesNotContain(GetFunctionInstructions(mod, "RET_REAL_EMPTY"), i => i.Op == OpCode.ReturnInt && i.Aux == 1);

        // Multi-value RETURN stores tail RESULT:i via StoreStaticInt1DImm.
        Assert.Contains(GetFunctionInstructions(mod, "RET_MULTI"), i => i.Op == OpCode.StoreStaticInt1DImm);
        Assert.Contains(GetFunctionInstructions(mod, "RET_MULTI"), i => i.Op == OpCode.ReturnInt && i.Aux == 1 && i.Immediate == 11);

        Assert.Equal(42L, rel.GetInt("A", 0));
        Assert.Equal(0L, rel.GetInt("A", 1));
        Assert.Equal("ok", rel.GetStr("SAVESTR", 0));
        Assert.Equal(string.Empty, rel.GetStr("SAVESTR", 1));
        Assert.Equal(1L, rel.GetInt("A", 2));
        Assert.Equal(11L, rel.GetInt("A", 3));
        Assert.Equal(22L, rel.GetInt("A", 4));
        Assert.Equal(33L, rel.GetInt("A", 5));

        _ = RoundTripAndRun(mod);
    }

    [Fact]
    public void ImplicitCharaGuard_SnapshotsTargetWhenSubscriptOrCompoundRhsMutatesTarget()
    {
        const string erb = """
            @MUTATE_IDX
            #FUNCTION
            TARGET = 1
            RETURNF 5

            @MUTATE_ADD
            #FUNCTION
            TARGET = 1
            RETURNF 10

            @MAIN
            ADDVOIDCHARA
            ADDVOIDCHARA
            CFLAG:0:5 = 100
            CFLAG:1:5 = 200

            ; Subscript mutates TARGET from 0 -> 1: MUST still read chara 0 (100)!
            TARGET = 0
            A:0 = CFLAG:TARGET:(MUTATE_IDX())
            A:1 = TARGET

            ; Compound += RHS mutates TARGET from 0 -> 1: MUST still load & store chara 0 (100 + 10 = 110)!
            TARGET = 0
            CFLAG:TARGET:5 += MUTATE_ADD()
            A:2 = CFLAG:0:5
            A:3 = CFLAG:1:5
            A:4 = TARGET
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        Assert.Equal(100L, unopt.GetInt("A", 0));
        Assert.Equal(1L, unopt.GetInt("A", 1));
        Assert.Equal(110L, unopt.GetInt("A", 2));
        Assert.Equal(200L, unopt.GetInt("A", 3));
        Assert.Equal(1L, unopt.GetInt("A", 4));

        for (int i = 0; i <= 4; i++)
        {
            Assert.Equal(unopt.GetInt("A", i), rel.GetInt("A", i));
        }

        _ = RoundTripAndRun(rel.Compilation.Module);
    }

    [Fact]
    public void AddStoreStaticInt1DImm_FallsBackOnNegatedShortMinBoundary()
    {
        const string erb = """
            @MAIN
            LOCAL:0 = 10
            LOCAL:0 += 32767
            A:0 = LOCAL:0
            LOCAL:1 = 10
            LOCAL:1 -= 32768
            A:1 = LOCAL:1
            LOCAL:2 = 10
            LOCAL:2 -= -32768
            A:2 = LOCAL:2
            LOCAL:3 = 10
            LOCAL:3 += -32768
            A:3 = LOCAL:3
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        Assert.Equal(32777L, rel.GetInt("A", 0));
        Assert.Equal(-32758L, rel.GetInt("A", 1));
        Assert.Equal(32778L, rel.GetInt("A", 2));
        Assert.Equal(-32758L, rel.GetInt("A", 3));

        for (int i = 0; i <= 3; i++)
        {
            Assert.Equal(unopt.GetInt("A", i), rel.GetInt("A", i));
        }

        // `LOCAL:2 -= -32768` (+32768 > short.MaxValue) MUST fall back to SubIntImm (not wrap to -32768!).
        Instruction[] insns = GetFunctionInstructions(rel.Compilation.Module, "MAIN");
        Assert.Contains(insns, i => i.Op == OpCode.AddStoreStaticInt1DImm);
        Assert.Contains(insns, i => i.Op == OpCode.SubIntImm && i.Immediate == -32768);

        _ = RoundTripAndRun(rel.Compilation.Module);
    }

    [Fact]
    public void FunctionStaticPruning_PreservesByRefAcrossBranches_UserDim_ExplicitSize_AndVirtualDynamicRead()
    {
        const string erb = """
            @WRITE_REF(X, ARG)
            #DIM REF X
            IF ARG
                X:0 = 555
            ENDIF
            RETURN 0

            @CALLER_BYREF
            ; LOCAL is ONLY referenced via ByRef, followed by a branching argument (A:0 && A:1)!
            A:0 = 1
            A:1 = 1
            CALL WRITE_REF, LOCAL, (A:0 && A:1)
            A:2 = GETVAR("LOCAL@CALLER_BYREF:0")
            RETURN 0

            @USER_DIM_HOLDER
            #DIM MY_STATIC_ARR, 10
            #DIMS MY_STATIC_STR, 4
            #LOCALSIZE 50
            RETURN 0

            @DYN_READ_PRUNED
            PRINTFORMS "{LOCAL}/%ARGS%"
            RETURN 0

            @WRITE_REF_9(ARG:0, ARG:1, ARG:2, ARG:3, ARG:4, ARG:5, ARG:6, ARG:7, RX)
            #DIM REF RX
            RX:0 = ARG:0 + ARG:7
            RETURN 0

            @CALLER_BYREF_SPILLED
            CALL WRITE_REF_9, 10, 0, 0, 0, 0, 0, 0, 32, LOCAL
            A:3 = GETVAR("LOCAL@CALLER_BYREF_SPILLED:0")
            RETURN 0

            @EMPTY_HELPER
            PRINTL hi
            RETURN 0

            @MAIN
            CALL CALLER_BYREF
            CALL CALLER_BYREF_SPILLED
            CALL DYN_READ_PRUNED
            CALL EMPTY_HELPER
            RETURN 0
            """;

        CompilationResult unopt = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule relMod = rel.Compilation.Module;

        Assert.True((relMod.ModuleFlags & BytecodeModuleFlags.PrunedDefaultFunctionStatics) != 0);
        Assert.True(relMod.StaticVariables.Length < unopt.Module.StaticVariables.Length);

        // User #DIM/#DIMS MUST NEVER be pruned, and non-default #LOCALSIZE 50 MUST be kept!
        FunctionDescriptor holder = GetFunction(relMod, "USER_DIM_HOLDER");
        Assert.Contains(holder.LocalVariables, v => v.Name == "MY_STATIC_ARR" && v.Scope == VariableScopeKind.FunctionStatic);
        Assert.Contains(holder.LocalVariables, v => v.Name == "MY_STATIC_STR" && v.Scope == VariableScopeKind.FunctionStatic);
        Assert.Contains(relMod.StaticVariables, v => v.Name == "LOCAL@USER_DIM_HOLDER" && v.Dimensions.Length == 1 && v.Dimensions[0] == 50);

        // EMPTY_HELPER has all 6 default FunctionStatic slots pruned from StaticVariables!
        FunctionDescriptor emptyHelper = GetFunction(relMod, "EMPTY_HELPER");
        Assert.Empty(emptyHelper.LocalVariables);
        Assert.DoesNotContain(relMod.StaticVariables, v => v.Name.EndsWith("@EMPTY_HELPER", StringComparison.Ordinal));
        Assert.Equal(-1, emptyHelper.ArgSlotId);
        Assert.Equal(-1, emptyHelper.ArgsSlotId);
        Assert.Equal(-1, emptyHelper.ArgfSlotId);

        // CALLER_BYREF's LOCAL (branching arg) and CALLER_BYREF_SPILLED's LOCAL (9th arg spilled tag) MUST survive & remap cleanly!
        Assert.Equal(555L, rel.GetInt("A", 2));
        Assert.Equal(42L, rel.GetInt("A", 3));

        // DYN_READ_PRUNED's LOCAL & ARGS were pruned from StaticVariables yet dynamic PRINTFORMS reads virtual 0 / ""!
        Assert.DoesNotContain(relMod.StaticVariables, v => v.Name is "LOCAL@DYN_READ_PRUNED" or "ARGS@DYN_READ_PRUNED");
        Assert.Equal("0/hi\n", rel.PrintedOutput);

        (_, VariableStore rtVars, string rtPrint) = RoundTripAndRun(relMod);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        Assert.Equal(555L, rtVars.GetInt(aSlot, [2]));
        Assert.Equal(42L, rtVars.GetInt(aSlot, [3]));
        Assert.Equal("0/hi\n", rtPrint);
    }

    [Fact]
    public void FunctionStaticPruning_PreservesExplicitLocalSizeZero()
    {
        // #LOCALSIZE 0 is rejected by parser (ERA1515), so verify the post-link optimizer directly on a synthetic slot.
        CompilerOptions relOpts = MakeOptions(BytecodeOptimizationProfile.Release);
        var diags = new DiagnosticBag();
        var symbols = new SymbolTable(relOpts);
        UserFunctionSymbol fn = symbols.RegisterFunction(
            "ZERO_LOCAL",
            SourceSpan.SingleLine(0, 1),
            "ERB/MAIN.ERB",
            [],
            diags);
        fn.ExplicitLocalSize = 0;
        fn.EntryPc = 0;
        fn.RestartBodyPc = 0;
        fn.InstructionCount = 1;
        symbols.BindFunctionStaticVariables();
        fn.LocalArray!.Dimensions = [0];

        var staticDescs = symbols.StaticVariables.Select(static v => v.ToDescriptor()).ToImmutableArray();
        int origLocalSlot = fn.LocalArray.SlotId;
        var desc = new FunctionDescriptor(
            FunctionId: fn.FunctionId,
            Name: "ZERO_LOCAL",
            EntryPc: 0,
            InstructionCount: 1,
            IntRegisterCount: 1,
            StrRegisterCount: 1,
            IsMethodFunction: false,
            MethodReturnKind: null,
            EventFlags: EventDirectiveFlags.None,
            Parameters: [],
            LocalVariables: [fn.LocalArray.ToDescriptor(), fn.LocalsArray!.ToDescriptor()])
        {
            HeaderFileId = 0,
            HeaderLineNo = 1,
            ArgSlotId = fn.ArgArray?.SlotId ?? -1,
            ArgsSlotId = fn.ArgsArray?.SlotId ?? -1,
            ArgfSlotId = fn.ArgfArray?.SlotId ?? -1,
        };

        var srcMap = new SourceMap([new SourceFileEntry(0, "ERB/MAIN.ERB", "MAIN.ERB")], []);
        BytecodeModule mod = BytecodePostLinkOptimizer.BuildOptimizedModule(
            relOpts,
            CompilerExternalContext.Empty,
            symbols,
            diags,
            [Instruction.Simple(OpCode.ReturnVoid)],
            [],
            [],
            [desc],
            [],
            staticDescs,
            [],
            srcMap);

        // Default LOCALS was pruned, while explicit ExplicitLocalSize = 0 LOCAL MUST be preserved!
        Assert.True(origLocalSlot >= 0);
        Assert.True(fn.LocalArray.SlotId >= 0);
        Assert.Contains(mod.StaticVariables, v => v.Name == "LOCAL@ZERO_LOCAL" && v.Dimensions.Length == 1 && v.Dimensions[0] == 0);
        Assert.DoesNotContain(mod.StaticVariables, v => v.Name == "LOCALS@ZERO_LOCAL");
        Assert.Contains(mod.Functions[0].LocalVariables, v => v.Name == "LOCAL@ZERO_LOCAL" && v.Dimensions.Length == 1 && v.Dimensions[0] == 0);
        Assert.DoesNotContain(mod.Functions[0].LocalVariables, v => v.Name == "LOCALS@ZERO_LOCAL");
    }

    [Fact]
    public void ReleaseParamDiscardGate_HandlesSafeLiterals_ExplicitAtFuncPin_Unconstrained_AndForceOverride()
    {
        // 1. Safe literals (FLAG:0 and FLAG:{I}) allow ParamBindKind.Discard with zero ERA1902.
        const string safeErb = """
            @UNUSED_ARG(ARG)
            PRINTL ok
            RETURN 0

            @MAIN
            A:0 = 1
            CALL UNUSED_ARG, 99
            A:1 = GETVAR("FLAG:0")
            A:2 = GETVAR(@"FLAG:{A:0}")
            RETURN 0
            """;

        CompilationResult safeRel = CompilerTestHarness.CompileSingleErb(safeErb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        Assert.DoesNotContain(safeRel.Diagnostics, d => d.Code == "ERA1902");
        Assert.Equal(-1, GetFunction(safeRel.Module, "UNUSED_ARG").Parameters[0].RegisterOrSlotIndex);
        BytecodeVerifier.Verify(safeRel.Module);

        // DebugOptimized NEVER discards declared params.
        CompilationResult safeO1 = CompilerTestHarness.CompileSingleErb(safeErb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        Assert.True(GetFunction(safeO1.Module, "UNUSED_ARG").Parameters[0].RegisterOrSlotIndex >= 0);

        // 2. Explicit VAR@FUNC pins ONLY the referenced target function and emits diag.opt.ERA1902.pinned.
        const string pinErb = """
            @PINNED_FN(ARG)
            RETURN 0

            @UNPINNED_FN(ARG)
            RETURN 0

            @MAIN
            CALL PINNED_FN, 123
            CALL UNPINNED_FN, 456
            A:0 = GETVAR("ARG@PINNED_FN:0")
            RETURN 0
            """;

        ExecutedRun pinRun = CompilerTestHarness.CompileAndRun(pinErb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        Diagnostic pinDiag = Assert.Single(pinRun.Compilation.Diagnostics, d => d.Code == "ERA1902");
        Assert.Equal(DiagnosticSeverity.Info, pinDiag.Severity);
        Assert.Equal("diag.opt.ERA1902.pinned", pinDiag.MessageKey);
        Assert.Equal(["1", "PINNED_FN"], pinDiag.Arguments.ToArray());
        Assert.True(GetFunction(pinRun.Compilation.Module, "PINNED_FN").Parameters[0].RegisterOrSlotIndex >= 0);
        Assert.Equal(-1, GetFunction(pinRun.Compilation.Module, "UNPINNED_FN").Parameters[0].RegisterOrSlotIndex);
        Assert.Equal(123L, pinRun.GetInt("A", 0));

        // 3. Unconstrained GETVAR(S) skips whole-program discard and emits diag.opt.ERA1902.
        const string dynErb = """
            @TARGET_FN(ARG)
            RETURN 0

            @MAIN
            SAVESTR:0 '= "ARG@TARGET_FN:0"
            CALL TARGET_FN, 789
            A:0 = GETVAR(SAVESTR:0)
            RETURN 0
            """;

        ExecutedRun dynRun = CompilerTestHarness.CompileAndRun(dynErb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        Diagnostic dynDiag = Assert.Single(dynRun.Compilation.Diagnostics, d => d.Code == "ERA1902");
        Assert.Equal(DiagnosticSeverity.Info, dynDiag.Severity);
        Assert.Equal("diag.opt.ERA1902", dynDiag.MessageKey);
        Assert.Equal(["1", "MAIN"], dynDiag.Arguments.ToArray());
        Assert.True(GetFunction(dynRun.Compilation.Module, "TARGET_FN").Parameters[0].RegisterOrSlotIndex >= 0);
        Assert.Equal(789L, dynRun.GetInt("A", 0));

        // 4. ForceDiscardDeadArgParams = true bypasses the gate without ERA1902.
        CompilationResult forcedRel = CompilerTestHarness.CompileSingleErb(
            dynErb,
            options: MakeOptions(BytecodeOptimizationProfile.Release, forceDiscardDeadArgParams: true));
        Assert.DoesNotContain(forcedRel.Diagnostics, d => d.Code == "ERA1902");
        Assert.Equal(-1, GetFunction(forcedRel.Module, "TARGET_FN").Parameters[0].RegisterOrSlotIndex);
        BytecodeVerifier.Verify(forcedRel.Module);
    }

    [Fact]
    public void ReleaseSourceMapStrip_ClearsRuns_PrunesHeaderFiles_AndPreservesStaticAndDynamicLineFile()
    {
        const string erh = "#DIM GLOBAL_ONLY_IN_HEADER\n";
        const string erb = """
            ; line 1
            ; line 2
            @MAIN
            A:0 = __LINE__
            SAVESTR:0 '= __FILE__
            A:1 = GETVAR("__LINE__")
            SAVESTR:1 '= GETVARS("__FILE__")
            RETURN 0
            """;

        var vfs = new CompilerMemoryVfs()
            .AddFile("ERH/HEADER.ERH", erh)
            .AddFile("ERB/MAIN.ERB", erb);

        ExecutedRun rel = CompilerTestHarness.CompileAndRunVfs(vfs, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Compilation.Module;

        // Release strips all per-instruction SourceMap runs and drops unreferenced ERH file entries.
        Assert.Empty(mod.SourceMap.Runs);
        SourceFileEntry kept = Assert.Single(mod.SourceMap.Files);
        Assert.Equal(0, kept.FileId);
        Assert.Equal("MAIN.ERB", kept.DisplayName);

        FunctionDescriptor mainFn = GetFunction(mod, "MAIN");
        Assert.Equal(0, mainFn.HeaderFileId);
        Assert.Equal(3, mainFn.HeaderLineNo);

        // Static __LINE__ and __FILE__ were folded at compile time (exact call-site line 4).
        Assert.Equal(4L, rel.GetInt("A", 0));
        Assert.Equal("MAIN.ERB", rel.GetStr("SAVESTR", 0));

        // Dynamic GETVAR("__LINE__") / GETVARS("__FILE__") fall back cleanly to HeaderLineNo (3) and HeaderFileId ("MAIN.ERB").
        Assert.Equal(3L, rel.GetInt("A", 1));
        Assert.Equal("MAIN.ERB", rel.GetStr("SAVESTR", 1));

        _ = RoundTripAndRun(mod, vfs: vfs);
    }

    [Fact]
    public void ReleaseStrictIcf_MergesIdenticalBodies_PreservingDistinctNamesFunctionAndMetadata()
    {
        const string erb = """
            @KOJO_A
            IF TALENT:0
            ELSEIF CFLAG:3 >= 300
            ENDIF
            RETURN

            @KOJO_B
            IF CFLAG:1 == 1 || TALENT:2
            ENDIF
            RETURN

            @WHO_AM_I_1(ARG)
            SAVESTR:1 '= __FUNCTION__
            RETURN 0

            @WHO_AM_I_2(ARG)
            SAVESTR:1 '= __FUNCTION__
            RETURN 0

            @MAIN
            ADDVOIDCHARA
            TARGET = 0
            CALL KOJO_A
            CALL KOJO_B
            CALL WHO_AM_I_1, 10
            SAVESTR:2 '= SAVESTR:1
            CALL WHO_AM_I_2, 20
            SAVESTR:3 '= SAVESTR:1
            TIMES A:0, 1.5
            RETURN 0
            """;

        CompilationResult o1 = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        Assert.True((o1.Module.ModuleFlags & BytecodeModuleFlags.HasMergedFunctions) == 0);
        Assert.NotEqual(GetFunction(o1.Module, "KOJO_A").EntryPc, GetFunction(o1.Module, "KOJO_B").EntryPc);

        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Compilation.Module;

        Assert.True((mod.ModuleFlags & BytecodeModuleFlags.HasMergedFunctions) != 0);

        FunctionDescriptor kojoA = GetFunction(mod, "KOJO_A");
        FunctionDescriptor kojoB = GetFunction(mod, "KOJO_B");
        Assert.Equal(kojoA.EntryPc, kojoB.EntryPc);
        Assert.Equal(2, kojoA.InstructionCount);
        Assert.Equal(OpCode.LoadCharaInt1DImm, mod.Instructions[kojoA.EntryPc].Op);
        Assert.Equal(ImplicitCharaKind.Target, BytecodeAbi.UnpackImplicitChara(mod.Instructions[kojoA.EntryPc].Aux));
        Assert.Equal("KOJO_A", kojoA.Name);
        Assert.Equal("KOJO_B", kojoB.Name);
        Assert.NotEqual(kojoA.HeaderLineNo, kojoB.HeaderLineNo);

        FunctionDescriptor who1 = GetFunction(mod, "WHO_AM_I_1");
        FunctionDescriptor who2 = GetFunction(mod, "WHO_AM_I_2");
        Assert.Equal(who1.EntryPc, who2.EntryPc);
        Assert.NotEqual(who1.HeaderLineNo, who2.HeaderLineNo);

        // Distinct __FUNCTION__ identities are preserved at runtime despite shared EntryPc!
        Assert.Equal("WHO_AM_I_1", rel.GetStr("SAVESTR", 2));
        Assert.Equal("WHO_AM_I_2", rel.GetStr("SAVESTR", 3));

        (_, VariableStore rtVars, _) = RoundTripAndRun(mod);
        Assert.True(rtVars.TryResolveSlot("SAVESTR", out int sSlot));
        Assert.Equal("WHO_AM_I_1", rtVars.GetStr(sSlot, [2]));
        Assert.Equal("WHO_AM_I_2", rtVars.GetStr(sSlot, [3]));
    }

    [Fact]
    public void ConstantPoolPruning_PreservesTimesFloatAndJumpTablesWhileDroppingDeadConstants()
    {
        const string erb = """
            @MAIN
            A:0 = 20
            TIMES A:0, 1.5
            IF 0
                SAVESTR:9 '= "NEVER_REFERENCED_DEAD_STRING_LITERAL_XYZ"
            ENDIF
            SELECTCASE A:0
                CASE 10
                    A:1 = 1
                CASE 20
                    A:1 = 2
                CASE 30
                    A:1 = 3
            ENDSELECT
            RETURN 0
            """;

        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Compilation.Module;

        Assert.DoesNotContain(mod.StringConstants, s => s == "NEVER_REFERENCED_DEAD_STRING_LITERAL_XYZ");
        Assert.Equal(30L, rel.GetInt("A", 0));
        Assert.Equal(3L, rel.GetInt("A", 1));

        (_, VariableStore rtVars, _) = RoundTripAndRun(mod);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        Assert.Equal(30L, rtVars.GetInt(aSlot, [0]));
        Assert.Equal(3L, rtVars.GetInt(aSlot, [1]));
    }

    [Fact]
    public void StripDebugStatements_FalseByDefault_PreservesDebugPrintAssertAndFlag()
    {
        const string erb = """
            @BUMP
            #FUNCTION
            FLAG:10 += 1
            RETURNF FLAG:10

            @MAIN
            DEBUGPRINT RAW_MSG
            DEBUGPRINTL RAW_LINE
            DEBUGCLEAR
            DEBUGPRINTFORM FORM_{BUMP()}
            DEBUGPRINTFORML _FORML_{BUMP()}
            ASSERT 1
            FLAG:0 = 77
            RETURN 0
            """;

        CompilerOptions opts = MakeOptions(BytecodeOptimizationProfile.DebugOptimized);
        Assert.False(opts.StripDebugStatements);

        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: opts);
        Assert.True((compiled.Module.ModuleFlags & BytecodeModuleFlags.DebugStatementsStripped) == 0);
        Assert.Contains(GetFunctionInstructions(compiled.Module, "MAIN"), static i => i.Op == OpCode.BeginDebugGuard);

        // Verify AlwaysCaptureDebugPrint captures DEBUGPRINT* and evaluates BUMP() when StripDebugStatements == false.
        BytecodeVerifier.Verify(compiled.Module);
        byte[] bytes = BytecodeSerializer.Serialize(compiled.Module);
        BytecodeModule reloaded = BytecodeSerializer.Deserialize(bytes);
        Assert.True((reloaded.ModuleFlags & BytecodeModuleFlags.DebugStatementsStripped) == 0);

        var engine = new EmueraEngine(reloaded, new CompilerMemoryVfs())
        {
            AlwaysCaptureDebugPrint = true,
        };
        engine.PushEntryFrame(GetFunction(reloaded, "MAIN"));
        EngineStepStatus status = engine.Step(500_000);
        Assert.Equal(EngineStepStatus.Completed, status);

        var vars = (VariableStore)engine.Variables!;
        Assert.True(vars.TryResolveSlot("FLAG", out int flagSlot));
        Assert.Equal(77L, vars.GetInt(flagSlot, [0]));
        Assert.Equal(2L, vars.GetInt(flagSlot, [10]));
        Assert.Contains(engine.DebugLog, static line => line.Contains("FORM_1_FORML_2", StringComparison.Ordinal));
        Assert.DoesNotContain(engine.DebugLog, static line => line.Contains("RAW_MSG", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void StripDebugStatements_True_StripsAllDebugInstructions_NoSideEffects_PreservesSif_AndSetsFlag(
        BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @BUMP
            #FUNCTION
            FLAG:10 += 1
            RETURNF FLAG:10

            @SIDE_COND
            #FUNCTION
            FLAG:11 += 1
            RETURNF 1

            @TRAILING_SIF
            FLAG:3 = 55
            SIF 0
                DEBUGPRINTL AT_END_OF_FUNC

            @MAIN
            DEBUGPRINT RAW_STRIPPED
            DEBUGPRINTL RAW_LINE_STRIPPED
            DEBUGPRINTFORM FORM_{BUMP()}
            DEBUGPRINTFORML FORML_{BUMP()}
            DEBUGCLEAR
            ASSERT 0
            ASSERT BUMP()
            SIF 0
                DEBUGPRINTL SIF_FALSE_STRIPPED
            FLAG:0 = 42
            SIF SIDE_COND()
                DEBUGPRINTFORML SIF_SIDE_{BUMP()}
            FLAG:1 = 99
            SIF 0
                ASSERT 0
            FLAG:2 = 123
            CALL TRAILING_SIF
            RETURN 0
            """;

        CompilerOptions opts = MakeOptions(profile) with { StripDebugStatements = true };
        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, options: opts);
        BytecodeModule mod = compiled.Module;

        // ModuleFlags must carry DebugStatementsStripped across all 3 profiles.
        Assert.True((mod.ModuleFlags & BytecodeModuleFlags.DebugStatementsStripped) != 0);

        Instruction[] mainInsns = GetFunctionInstructions(mod, "MAIN");
        Assert.DoesNotContain(mainInsns, static i => i.Op == OpCode.BeginDebugGuard);
        Assert.DoesNotContain(mainInsns, static i =>
            i.Op is OpCode.Print or OpCode.PrintLine &&
            (((PrintModifierFlags)i.Aux) & PrintModifierFlags.DebugOnly) != 0);
        Assert.DoesNotContain(mainInsns, static i =>
            i.Op == OpCode.BuiltinInstruction &&
            (BuiltinInstructionKind)i.Immediate is BuiltinInstructionKind.DEBUGCLEAR or BuiltinInstructionKind.ASSERT);
        Assert.DoesNotContain(mod.StringConstants, static s =>
            s.Contains("RAW_STRIPPED", StringComparison.Ordinal) ||
            s.Contains("SIF_FALSE_STRIPPED", StringComparison.Ordinal) ||
            s.Contains("AT_END_OF_FUNC", StringComparison.Ordinal));

        // Round-trip through HEB v4, verify, and execute with AlwaysCaptureDebugPrint=true & UseDebugCommand=true.
        BytecodeVerifier.Verify(mod);
        byte[] hebBytes = BytecodeSerializer.Serialize(mod);
        BytecodeModule reloaded = BytecodeSerializer.Deserialize(hebBytes);
        BytecodeVerifier.Verify(reloaded);

        Assert.True((reloaded.ModuleFlags & BytecodeModuleFlags.DebugStatementsStripped) != 0);
        Assert.True(((BytecodeModuleFlags)reloaded.Header.Flags & BytecodeModuleFlags.DebugStatementsStripped) != 0);
        Assert.True(reloaded.CompilerOptions.StripDebugStatements);

        var engine = new EmueraEngine(
            reloaded,
            new CompilerMemoryVfs(),
            new RuntimeOptions { UseDebugCommand = true })
        {
            AlwaysCaptureDebugPrint = true,
        };
        engine.PushEntryFrame(GetFunction(reloaded, "MAIN"));
        EngineStepStatus status = engine.Step(500_000);
        Assert.Equal(EngineStepStatus.Completed, status);

        var vars = (VariableStore)engine.Variables!;
        Assert.True(vars.TryResolveSlot("FLAG", out int flagSlot));

        // Zero side effects from stripped DEBUGPRINTFORM/ASSERT args.
        Assert.Equal(0L, vars.GetInt(flagSlot, [10]));
        // SIF condition side effects are preserved, and SIF 0 before stripped DEBUGPRINT/ASSERT does NOT swallow following lines!
        Assert.Equal(1L, vars.GetInt(flagSlot, [11]));
        Assert.Equal(42L, vars.GetInt(flagSlot, [0]));
        Assert.Equal(99L, vars.GetInt(flagSlot, [1]));
        Assert.Equal(123L, vars.GetInt(flagSlot, [2]));
        Assert.Equal(55L, vars.GetInt(flagSlot, [3]));
        Assert.Empty(engine.DebugLog);
        Assert.DoesNotContain(engine.TraceLog, static entry => entry.Category == "DEBUGPRINT");
    }
}
