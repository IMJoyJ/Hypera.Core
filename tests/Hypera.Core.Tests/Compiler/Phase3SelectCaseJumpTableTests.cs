using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class Phase3SelectCaseJumpTableTests
{
    private static CompilerOptions MakeOptions(
        BytecodeOptimizationProfile profile,
        bool compatiErrorLine = false,
        bool skiaRealNumericProfile = false) =>
        new()
        {
            IgnoreUncalledFunction = false,
            OptimizationProfile = profile,
            CompatiErrorLine = compatiErrorLine,
            SkiaRealNumericProfile = skiaRealNumericProfile,
        };

    private static FunctionDescriptor GetFunction(BytecodeModule module, string name) =>
        module.Functions.First(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static Instruction[] GetFunctionInstructions(BytecodeModule module, string name)
    {
        FunctionDescriptor fn = GetFunction(module, name);
        return module.Instructions.AsSpan(fn.EntryPc, fn.InstructionCount).ToArray();
    }

    private static (BytecodeModule Reloaded, VariableStore Vars, string Printed) RoundTripAndRun(
        BytecodeModule compiled,
        string entryFunctionName = "MAIN",
        Action<VariableStore>? beforeRun = null)
    {
        BytecodeVerifier.Verify(compiled);
        byte[] bytes = BytecodeSerializer.Serialize(compiled);
        BytecodeModule reloaded = BytecodeSerializer.Deserialize(bytes);
        BytecodeVerifier.Verify(reloaded);

        Assert.Equal(compiled.ModuleFlags, reloaded.ModuleFlags);
        Assert.Equal(compiled.DenseIntJumpTables.Length, reloaded.DenseIntJumpTables.Length);
        Assert.Equal(compiled.SparseIntJumpTables.Length, reloaded.SparseIntJumpTables.Length);
        Assert.Equal(compiled.StringJumpTables.Length, reloaded.StringJumpTables.Length);

        var engine = new EmueraEngine(reloaded, new CompilerMemoryVfs());
        var vars = (VariableStore)engine.Variables!;
        beforeRun?.Invoke(vars);
        _ = new RuntimeDynamicCompiler(reloaded).AttachTo(engine);
        engine.PushEntryFrame(GetFunction(reloaded, entryFunctionName));

        EngineStepStatus status = engine.Step(2_000_000);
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

        return (reloaded, vars, sb.ToString());
    }

    [Fact]
    public void OpCodeTraits_ClassifiesJumpTableAndJumpTableStr()
    {
        Assert.False(OpCodeTraits.HasPcImmediate(OpCode.JumpTable));
        Assert.False(OpCodeTraits.HasPcImmediate(OpCode.JumpTableStr));
        Assert.False(OpCodeTraits.CanChaseJumpTarget(OpCode.JumpTable));
        Assert.False(OpCodeTraits.CanChaseJumpTarget(OpCode.JumpTableStr));
        Assert.True(OpCodeTraits.IsJumpTable(OpCode.JumpTable));
        Assert.True(OpCodeTraits.IsJumpTable(OpCode.JumpTableStr));
        Assert.False(OpCodeTraits.IsJumpTable(OpCode.Jump));
    }

    [Fact]
    public void DenseInt_SelectCase_ZeroBased_Negative_SmallRangeTo_AndHugeRangeNoBlowup()
    {
        const string erb = """
            @SW_ZERO(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 0
                    RETURNF 100
                CASE 1
                    RETURNF 101
                CASE 2
                    RETURNF 102
                CASE 3
                    RETURNF 103
                CASE 4
                    RETURNF 104
                CASE 5
                    RETURNF 105
                CASE 6
                    RETURNF 106
                CASE 7
                    RETURNF 107
                CASE 8
                    RETURNF 108
                CASE 9
                    RETURNF 109
                CASE 10
                    RETURNF 110
                CASEELSE
                    RETURNF -1
            ENDSELECT

            @SW_NEG(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE -5
                    RETURNF 50
                CASE -3
                    RETURNF 30
                CASE -1
                    RETURNF 10
                CASE 0
                    RETURNF 0
                CASE 2
                    RETURNF 20
                CASE 5
                    RETURNF 55
                CASEELSE
                    RETURNF -9
            ENDSELECT

            @SW_RANGE(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 20 TO 18
                    RETURNF 999
                CASE 10 TO 15
                    RETURNF 42
                CASE 16, 17
                    RETURNF 43
                CASEELSE
                    RETURNF 0
            ENDSELECT

            @SW_HUGE(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 1 TO 1000000
                    RETURNF 7
                CASEELSE
                    RETURNF 8
            ENDSELECT

            @MAIN
            A:0 = SW_ZERO(0)
            A:1 = SW_ZERO(5)
            A:2 = SW_ZERO(10)
            A:3 = SW_ZERO(-1)
            A:4 = SW_ZERO(11)
            A:5 = SW_NEG(-5)
            A:6 = SW_NEG(-4)
            A:7 = SW_NEG(0)
            A:8 = SW_NEG(5)
            A:9 = SW_NEG(6)
            A:10 = SW_RANGE(9)
            A:11 = SW_RANGE(10)
            A:12 = SW_RANGE(15)
            A:13 = SW_RANGE(17)
            A:14 = SW_RANGE(19)
            A:15 = SW_HUGE(0)
            A:16 = SW_HUGE(500000)
            A:17 = SW_HUGE(1000001)
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugOptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        // DebugUnoptimized keeps plain linear dispatch (no JumpTable for SELECTCASE).
        Assert.Empty(unopt.Compilation.Module.DenseIntJumpTables);
        Assert.DoesNotContain(unopt.Compilation.Module.Instructions, i => i.Op == OpCode.JumpTable);

        // DebugOptimized & Release emit DenseIntJumpTables for SW_ZERO, SW_NEG, SW_RANGE, and NOT for SW_HUGE!
        foreach (BytecodeModule mod in new[] { opt.Compilation.Module, rel.Compilation.Module })
        {
            Assert.True((mod.ModuleFlags & BytecodeModuleFlags.HasJumpTablesSection) != 0);
            Assert.Contains(GetFunctionInstructions(mod, "SW_ZERO"), i => i.Op == OpCode.JumpTable && i.Aux == 0 && i.B == 0);
            Assert.Contains(GetFunctionInstructions(mod, "SW_NEG"), i => i.Op == OpCode.JumpTable && i.Aux == 0 && i.B == 0);
            Assert.Contains(GetFunctionInstructions(mod, "SW_RANGE"), i => i.Op == OpCode.JumpTable && i.Aux == 0 && i.B == 0);
            Assert.DoesNotContain(GetFunctionInstructions(mod, "SW_HUGE"), i => i.Op == OpCode.JumpTable);
            Assert.All(mod.DenseIntJumpTables, t => Assert.True(t.Count <= 16));
            Assert.Contains(mod.DenseIntJumpTables, t => t.MinKey == -5L && t.Count == 11);
            Assert.Contains(mod.DenseIntJumpTables, t => t.MinKey == 0L && t.Count == 11);
        }

        (_, VariableStore rtVars, _) = RoundTripAndRun(rel.Compilation.Module);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        for (int i = 0; i <= 17; i++)
        {
            long expected = unopt.GetInt("A", i);
            Assert.Equal(expected, opt.GetInt("A", i));
            Assert.Equal(expected, rel.GetInt("A", i));
            Assert.Equal(expected, rtVars.GetInt(aSlot, [i]));
        }
    }

    [Fact]
    public void OutlierClustering_ExtractsDenseSubrangeAndInlineOutlierChecks()
    {
        var sb = new StringBuilder();
        sb.AppendLine("@SW_OUTLIER(ARG)");
        sb.AppendLine("#FUNCTION");
        sb.AppendLine("SELECTCASE ARG");
        for (int k = 0; k <= 20; k++)
        {
            sb.AppendLine($"    CASE {k}");
            sb.AppendLine($"        RETURNF {k + 100}");
        }

        sb.AppendLine("    CASE 44949");
        sb.AppendLine("        RETURNF 449");
        sb.AppendLine("    CASE 9223372036854775807");
        sb.AppendLine("        RETURNF 777");
        sb.AppendLine("    CASEELSE");
        sb.AppendLine("        RETURNF -1");
        sb.AppendLine("ENDSELECT");
        sb.AppendLine("@MAIN");
        sb.AppendLine("A:0 = SW_OUTLIER(0)");
        sb.AppendLine("A:1 = SW_OUTLIER(13)");
        sb.AppendLine("A:2 = SW_OUTLIER(20)");
        sb.AppendLine("A:3 = SW_OUTLIER(21)");
        sb.AppendLine("A:4 = SW_OUTLIER(44949)");
        sb.AppendLine("A:5 = SW_OUTLIER(9223372036854775807)");
        sb.AppendLine("A:6 = SW_OUTLIER(-5)");
        sb.AppendLine("RETURN 0");

        string erb = sb.ToString();
        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        BytecodeModule mod = rel.Compilation.Module;
        DenseIntJumpTable dense = Assert.Single(mod.DenseIntJumpTables);
        Assert.Equal(0L, dense.MinKey);
        Assert.Equal(21, dense.Count); // 0..20 clustered tightly, NOT bloated to 44950!
        Assert.Empty(mod.SparseIntJumpTables);

        Instruction[] swInsns = GetFunctionInstructions(mod, "SW_OUTLIER");
        Assert.Contains(swInsns, i => i.Op == OpCode.JumpIfCmpImm && i.Aux == (ushort)CmpPredicate.Eq
            && BytecodeAbi.UnpackInt32FromRegs(i.B, i.C) == 44949);
        Assert.Contains(swInsns, i => i.Op == OpCode.JumpIfCmpInt && i.Aux == (ushort)CmpPredicate.Eq);

        (_, VariableStore rtVars, _) = RoundTripAndRun(mod);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        for (int i = 0; i <= 6; i++)
        {
            Assert.Equal(unopt.GetInt("A", i), rel.GetInt("A", i));
            Assert.Equal(unopt.GetInt("A", i), rtVars.GetInt(aSlot, [i]));
        }

        Assert.Equal(449L, rel.GetInt("A", 4));
        Assert.Equal(777L, rel.GetInt("A", 5));
        Assert.Equal(-1L, rel.GetInt("A", 6));
    }

    [Fact]
    public void DuplicateKeys_FirstMatchWins_ForExactAndOverlappingRangeTo()
    {
        const string erb = """
            @SW_DUP(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 0
                    RETURNF 10
                CASE 1 TO 5
                    RETURNF 20
                CASE 3
                    RETURNF 999
                CASE 0
                    RETURNF 888
                CASE 6
                    RETURNF 60
                CASEELSE
                    RETURNF -1
            ENDSELECT

            @MAIN
            A:0 = SW_DUP(0)
            A:1 = SW_DUP(1)
            A:2 = SW_DUP(3)
            A:3 = SW_DUP(5)
            A:4 = SW_DUP(6)
            A:5 = SW_DUP(7)
            RETURN 0
            """;

        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        Assert.Single(rel.Compilation.Module.DenseIntJumpTables);
        Assert.Equal(10L, rel.GetInt("A", 0));
        Assert.Equal(20L, rel.GetInt("A", 1));
        Assert.Equal(20L, rel.GetInt("A", 2));
        Assert.Equal(20L, rel.GetInt("A", 3));
        Assert.Equal(60L, rel.GetInt("A", 4));
        Assert.Equal(-1L, rel.GetInt("A", 5));

        _ = RoundTripAndRun(rel.Compilation.Module);
    }

    [Fact]
    public void PrefixTruncation_StopsAtIsRelational_NonConstant_AndCompatiErrorLineTrap()
    {
        const string erb = """
            @SW_MIXED(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 0
                    RETURNF 10
                CASE 1
                    RETURNF 11
                CASE 2
                    RETURNF 12
                CASE 3
                    RETURNF 13
                CASE 4
                    RETURNF 14
                CASE IS > 2
                    RETURNF 500
                CASEELSE
                    RETURNF -1
            ENDSELECT

            @SW_DYN(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 0
                    RETURNF 100
                CASE 1
                    RETURNF 101
                CASE 2
                    RETURNF 102
                CASE 3
                    RETURNF 103
                CASE 9, B:0
                    RETURNF 200
                CASE 9
                    RETURNF 999
                CASEELSE
                    RETURNF -2
            ENDSELECT

            @MAIN
            B:0 = 2
            A:0 = SW_MIXED(3)
            A:1 = SW_MIXED(5)
            A:2 = SW_MIXED(-1)
            A:3 = SW_DYN(2)
            A:4 = SW_DYN(9)
            B:0 = 77
            A:5 = SW_DYN(77)
            A:6 = SW_DYN(88)
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));

        Assert.Contains(GetFunctionInstructions(rel.Compilation.Module, "SW_MIXED"), i => i.Op == OpCode.JumpTable && i.Aux == 0);
        Assert.Contains(GetFunctionInstructions(rel.Compilation.Module, "SW_DYN"), i => i.Op == OpCode.JumpTable && i.Aux == 0);
        for (int i = 0; i <= 6; i++)
        {
            Assert.Equal(unopt.GetInt("A", i), rel.GetInt("A", i));
        }

        Assert.Equal(13L, rel.GetInt("A", 0));
        Assert.Equal(500L, rel.GetInt("A", 1));
        Assert.Equal(102L, rel.GetInt("A", 3));
        Assert.Equal(200L, rel.GetInt("A", 4));
        Assert.Equal(200L, rel.GetInt("A", 5));

        // CompatiErrorLine header trap after a valid dense prefix: prefix keys succeed, unmatched hits THROW!
        const string trapErb = """
            @SW_TRAP(ARG)
            SELECTCASE ARG
                CASE 0
                    A:0 = 10
                CASE 1
                    A:0 = 11
                CASE 2
                    A:0 = 12
                CASE 3
                    A:0 = 13
                CASE +++
                    A:0 = 99
            ENDSELECT
            RETURN 0

            @MAIN_OK
            CALL SW_TRAP, 2
            RETURN 0

            @MAIN_TRAP
            CALL SW_TRAP, 50
            RETURN 0
            """;

        CompilerOptions compatiRel = MakeOptions(BytecodeOptimizationProfile.Release, compatiErrorLine: true);
        ExecutedRun okRun = CompilerTestHarness.CompileAndRun(trapErb, entryFunctionName: "MAIN_OK", options: compatiRel);
        Assert.Contains(GetFunctionInstructions(okRun.Compilation.Module, "SW_TRAP"), i => i.Op == OpCode.JumpTable && i.Aux == 0);
        Assert.Equal(12L, okRun.GetInt("A", 0));

        Assert.ThrowsAny<Exception>(() =>
            CompilerTestHarness.CompileAndRun(trapErb, entryFunctionName: "MAIN_TRAP", options: compatiRel));
    }

    [Fact]
    public void SparseInt_EmitsAtEightKeysWithExtremeInt64_StaysLinearBelowEight()
    {
        const string erb = """
            @SW_SPARSE(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 9223372036854775807
                    RETURNF 8
                CASE -9223372036854775807 - 1
                    RETURNF 1
                CASE -10000000000
                    RETURNF 2
                CASE 0
                    RETURNF 3
                CASE 1000000
                    RETURNF 4
                CASE 2000000
                    RETURNF 5
                CASE 3000000
                    RETURNF 6
                CASE 4000000
                    RETURNF 7
                CASEELSE
                    RETURNF -1
            ENDSELECT

            @SW_SMALL_SPARSE(ARG)
            #FUNCTION
            SELECTCASE ARG
                CASE 1000000
                    RETURNF 1
                CASE 2000000
                    RETURNF 2
                CASE 3000000
                    RETURNF 3
                CASE 4000000
                    RETURNF 4
                CASE 5000000
                    RETURNF 5
                CASEELSE
                    RETURNF 0
            ENDSELECT

            @MAIN
            A:0 = SW_SPARSE(-9223372036854775807 - 1)
            A:1 = SW_SPARSE(-10000000000)
            A:2 = SW_SPARSE(0)
            A:3 = SW_SPARSE(2000000)
            A:4 = SW_SPARSE(9223372036854775807)
            A:5 = SW_SPARSE(1500000)
            A:6 = SW_SMALL_SPARSE(3000000)
            A:7 = SW_SMALL_SPARSE(999)
            RETURN 0
            """;

        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Compilation.Module;

        SparseIntJumpTable sparse = Assert.Single(mod.SparseIntJumpTables);
        Assert.Equal(8, sparse.Count);
        Assert.Equal(long.MinValue, sparse.Keys[0]);
        Assert.Equal(long.MaxValue, sparse.Keys[^1]);
        Assert.Contains(GetFunctionInstructions(mod, "SW_SPARSE"), i => i.Op == OpCode.JumpTable && i.Aux == 1);
        Assert.DoesNotContain(GetFunctionInstructions(mod, "SW_SMALL_SPARSE"), i => i.Op == OpCode.JumpTable);

        Assert.Equal(1L, rel.GetInt("A", 0));
        Assert.Equal(2L, rel.GetInt("A", 1));
        Assert.Equal(3L, rel.GetInt("A", 2));
        Assert.Equal(5L, rel.GetInt("A", 3));
        Assert.Equal(8L, rel.GetInt("A", 4));
        Assert.Equal(-1L, rel.GetInt("A", 5));
        Assert.Equal(3L, rel.GetInt("A", 6));
        Assert.Equal(0L, rel.GetInt("A", 7));

        (_, VariableStore rtVars, _) = RoundTripAndRun(mod);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        Assert.Equal(1L, rtVars.GetInt(aSlot, [0]));
        Assert.Equal(8L, rtVars.GetInt(aSlot, [4]));
    }

    [Fact]
    public void SkiaReal_SelectCase_NeverEmitsJumpTable_PreservesSignedZeroAndNaN()
    {
        const string erh = "#DIMF R_IN, 4\n";
        const string erb = """
            @SW_REAL
            SELECTCASE R_IN:0
                CASE 0.0
                    A:0 = 10
                CASE 1.0
                    A:0 = 11
                CASE 2.0
                    A:0 = 12
                CASE 3.0
                    A:0 = 13
                CASE 4.0
                    A:0 = 14
                CASE 5.0
                    A:0 = 15
                CASEELSE
                    A:0 = -1
            ENDSELECT
            RETURN 0

            @MAIN
            CALL SW_REAL
            RETURN 0
            """;

        CompilerOptions relOpts = MakeOptions(BytecodeOptimizationProfile.Release, skiaRealNumericProfile: true);
        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(erb, erhSource: erh, options: relOpts);
        BytecodeModule mod = compiled.Module;

        // STRICTLY no jump table emitted for SkiaReal!
        Assert.Empty(mod.DenseIntJumpTables);
        Assert.Empty(mod.SparseIntJumpTables);
        Assert.DoesNotContain(mod.Instructions, i => i.Op == OpCode.JumpTable);

        // -0.0 must match CASE 0.0 (bit pattern 0x8000_0000_0000_0000 != 0L).
        (_, VariableStore negZeroVars, _) = RoundTripAndRun(mod, beforeRun: vars =>
        {
            Assert.True(vars.TryResolveSlot("R_IN", out int rSlot));
            vars.SetInt(rSlot, BitConverter.DoubleToInt64Bits(-0.0), [0]);
        });
        Assert.True(negZeroVars.TryResolveSlot("A", out int aSlot0));
        Assert.Equal(10L, negZeroVars.GetInt(aSlot0, [0]));

        // +0.0 matches CASE 0.0.
        (_, VariableStore posZeroVars, _) = RoundTripAndRun(mod, beforeRun: vars =>
        {
            Assert.True(vars.TryResolveSlot("R_IN", out int rSlot));
            vars.SetInt(rSlot, BitConverter.DoubleToInt64Bits(0.0), [0]);
        });
        Assert.Equal(10L, posZeroVars.GetInt(aSlot0, [0]));

        // NaN matches nothing -> CASEELSE (-1).
        (_, VariableStore nanVars, _) = RoundTripAndRun(mod, beforeRun: vars =>
        {
            Assert.True(vars.TryResolveSlot("R_IN", out int rSlot));
            vars.SetInt(rSlot, BitConverter.DoubleToInt64Bits(double.NaN), [0]);
        });
        Assert.Equal(-1L, nanVars.GetInt(aSlot0, [0]));
    }

    [Fact]
    public void StringSelectCase_EmitsJumpTableStrAtSixKeys_StrictOrdinal_Empty_Cjk_AndDupFirstMatch()
    {
        const string erb = """
            @SW_STR(ARGS)
            #FUNCTION
            SELECTCASE ARGS
                CASE ""
                    RETURNF 1
                CASE "abc"
                    RETURNF 2
                CASE "ABC"
                    RETURNF 3
                CASE "日本語"
                    RETURNF 4
                CASE "alpha"
                    RETURNF 5
                CASE "beta"
                    RETURNF 6
                CASE "abc"
                    RETURNF 999
                CASEELSE
                    RETURNF -1
            ENDSELECT

            @SW_STR_SMALL(ARGS)
            #FUNCTION
            SELECTCASE ARGS
                CASE "a"
                    RETURNF 1
                CASE "b"
                    RETURNF 2
                CASE "c"
                    RETURNF 3
                CASE "d"
                    RETURNF 4
                CASE "e"
                    RETURNF 5
                CASEELSE
                    RETURNF 0
            ENDSELECT

            @MAIN
            A:0 = SW_STR("")
            A:1 = SW_STR("abc")
            A:2 = SW_STR("ABC")
            A:3 = SW_STR("日本語")
            A:4 = SW_STR("alpha")
            A:5 = SW_STR("beta")
            A:6 = SW_STR("missing")
            A:7 = SW_STR_SMALL("c")
            A:8 = SW_STR_SMALL("z")
            RETURN 0
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.DebugUnoptimized));
        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Compilation.Module;

        Assert.Empty(unopt.Compilation.Module.StringJumpTables);
        StringJumpTable strTbl = Assert.Single(mod.StringJumpTables);
        Assert.Equal(6, strTbl.Count); // duplicate "abc" deduplicated, first-match kept!
        Assert.Contains(GetFunctionInstructions(mod, "SW_STR"), i => i.Op == OpCode.JumpTableStr);
        Assert.DoesNotContain(GetFunctionInstructions(mod, "SW_STR_SMALL"), i => i.Op == OpCode.JumpTableStr);

        (_, VariableStore rtVars, _) = RoundTripAndRun(mod);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        long[] expected = [1, 2, 3, 4, 5, 6, -1, 3, 0];
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], unopt.GetInt("A", i));
            Assert.Equal(expected[i], rel.GetInt("A", i));
            Assert.Equal(expected[i], rtVars.GetInt(aSlot, [i]));
        }
    }

    [Fact]
    public void EmptyPureSelectCase_WithJumpTables_CollapsesUnderAdceAndClearsSectionFlag()
    {
        const string erb = """
            @MAIN
            SELECTCASE FLAG:0
                CASE 0
                CASE 1
                CASE 2
                CASE 3
                CASE 4
                CASE 5
            ENDSELECT
            SELECTCASE SAVESTR:0
                CASE "k0"
                CASE "k1"
                CASE "k2"
                CASE "k3"
                CASE "k4"
                CASE "k5"
            ENDSELECT
            RETURN
            """;

        CompilationResult rel = CompilerTestHarness.CompileSingleErb(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Module;
        BytecodeVerifier.Verify(mod);

        Instruction[] mainInsns = GetFunctionInstructions(mod, "MAIN");
        Instruction only = Assert.Single(mainInsns);
        Assert.Equal(OpCode.ReturnVoid, only.Op);
        Assert.Empty(mod.DenseIntJumpTables);
        Assert.Empty(mod.SparseIntJumpTables);
        Assert.Empty(mod.StringJumpTables);
        Assert.True((mod.ModuleFlags & BytecodeModuleFlags.HasJumpTablesSection) == 0);
    }

    [Fact]
    public void ReleaseStrictIcf_MergesIdenticalSelectCaseFunctions_AndDeduplicatesTables()
    {
        const string erb = """
            @INT_SW_A(X)
            #DIM DYNAMIC X
            SELECTCASE X
                CASE 0
                    A:0 = 10
                CASE 1
                    A:0 = 20
                CASE 2
                    A:0 = 30
                CASE 3
                    A:0 = 40
            ENDSELECT
            SAVESTR:0 '= __FUNCTION__
            RETURN 0

            @INT_SW_B(X)
            #DIM DYNAMIC X
            SELECTCASE X
                CASE 0
                    A:0 = 10
                CASE 1
                    A:0 = 20
                CASE 2
                    A:0 = 30
                CASE 3
                    A:0 = 40
            ENDSELECT
            SAVESTR:0 '= __FUNCTION__
            RETURN 0

            @STR_SW_A(S)
            #DIMS DYNAMIC S
            SELECTCASE S
                CASE "a"
                    A:1 = 1
                CASE "b"
                    A:1 = 2
                CASE "c"
                    A:1 = 3
                CASE "d"
                    A:1 = 4
                CASE "e"
                    A:1 = 5
                CASE "f"
                    A:1 = 6
            ENDSELECT
            SAVESTR:1 '= __FUNCTION__
            RETURN 0

            @STR_SW_B(S)
            #DIMS DYNAMIC S
            SELECTCASE S
                CASE "a"
                    A:1 = 1
                CASE "b"
                    A:1 = 2
                CASE "c"
                    A:1 = 3
                CASE "d"
                    A:1 = 4
                CASE "e"
                    A:1 = 5
                CASE "f"
                    A:1 = 6
            ENDSELECT
            SAVESTR:1 '= __FUNCTION__
            RETURN 0

            @MAIN
            CALL INT_SW_A, 2
            A:10 = A:0
            SAVESTR:10 '= SAVESTR:0
            CALL INT_SW_B, 3
            A:11 = A:0
            SAVESTR:11 '= SAVESTR:0
            CALL STR_SW_A, "d"
            A:12 = A:1
            SAVESTR:12 '= SAVESTR:1
            CALL STR_SW_B, "f"
            A:13 = A:1
            SAVESTR:13 '= SAVESTR:1
            RETURN 0
            """;

        ExecutedRun rel = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule mod = rel.Compilation.Module;

        Assert.True((mod.ModuleFlags & BytecodeModuleFlags.HasMergedFunctions) != 0);
        Assert.Equal(GetFunction(mod, "INT_SW_A").EntryPc, GetFunction(mod, "INT_SW_B").EntryPc);
        Assert.Equal(GetFunction(mod, "STR_SW_A").EntryPc, GetFunction(mod, "STR_SW_B").EntryPc);
        Assert.Single(mod.DenseIntJumpTables);
        Assert.Single(mod.StringJumpTables);

        Assert.Equal(30L, rel.GetInt("A", 10));
        Assert.Equal("INT_SW_A", rel.GetStr("SAVESTR", 10));
        Assert.Equal(40L, rel.GetInt("A", 11));
        Assert.Equal("INT_SW_B", rel.GetStr("SAVESTR", 11));
        Assert.Equal(4L, rel.GetInt("A", 12));
        Assert.Equal("STR_SW_A", rel.GetStr("SAVESTR", 12));
        Assert.Equal(6L, rel.GetInt("A", 13));
        Assert.Equal("STR_SW_B", rel.GetStr("SAVESTR", 13));

        _ = RoundTripAndRun(mod);
    }

    [Fact]
    public void PrintDataAndStrData_UseDenseIntJumpTable_ZeroPcsInIntConstants_AndSupportsPcAbove65535()
    {
        const string erb = """
            @MAIN
            PRINTDATAL A:0
                DATA alpha
                DATA beta
                DATA gamma
            ENDDATA
            STRDATA SAVESTR:0
                DATA s1
                DATA s2
                DATA s3
            ENDDATA
            RETURN 0
            """;

        foreach (BytecodeOptimizationProfile profile in new[]
        {
            BytecodeOptimizationProfile.DebugUnoptimized,
            BytecodeOptimizationProfile.DebugOptimized,
            BytecodeOptimizationProfile.Release,
        })
        {
            ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, options: MakeOptions(profile));
            BytecodeModule mod = run.Compilation.Module;
            Assert.True((mod.ModuleFlags & BytecodeModuleFlags.HasJumpTablesSection) != 0);
            Assert.Empty(mod.IntConstants); // ZERO 8-byte jump-table PCs stored in IntConstants!
            Assert.True(mod.DenseIntJumpTables.Length >= 2);
            Assert.All(mod.Instructions.Where(i => i.Op == OpCode.JumpTable), i =>
            {
                Assert.Equal((ushort)0, i.Aux);
                Assert.Equal((ushort)0, i.B);
            });
            Assert.InRange(run.GetInt("A", 0), 0L, 2L);
            Assert.Contains(run.GetStr("SAVESTR", 0), new[] { "s1", "s2", "s3" });
            _ = RoundTripAndRun(mod);
        }

        // Verify PRINTDATA + SELECTCASE function placed beyond PC 65535 (no ushort truncation!).
        var big = new StringBuilder(1_600_000);
        big.AppendLine("@PADDER");
        for (int i = 0; i < 34_000; i++)
        {
            // Two instructions per line under Release (StoreStaticInt1DImm or LoadIntImm+StoreStaticInt1DImm) -> > 68,000 insns.
            big.Append("A:1 = ").Append(i).Append('\n');
        }

        big.AppendLine("RETURN 0");
        big.AppendLine("@MAIN");
        big.AppendLine("STRDATA SAVESTR:0");
        big.AppendLine("    DATA hi0");
        big.AppendLine("    DATA hi1");
        big.AppendLine("    DATA hi2");
        big.AppendLine("ENDDATA");
        big.AppendLine("A:2 = 3");
        big.AppendLine("SELECTCASE A:2");
        big.AppendLine("    CASE 0");
        big.AppendLine("        A:3 = 10");
        big.AppendLine("    CASE 1");
        big.AppendLine("        A:3 = 11");
        big.AppendLine("    CASE 2");
        big.AppendLine("        A:3 = 12");
        big.AppendLine("    CASE 3");
        big.AppendLine("        A:3 = 33");
        big.AppendLine("ENDSELECT");
        big.AppendLine("RETURN 0");

        ExecutedRun highPcRun = CompilerTestHarness.CompileAndRun(
            big.ToString(),
            options: MakeOptions(BytecodeOptimizationProfile.Release));
        BytecodeModule highMod = highPcRun.Compilation.Module;
        FunctionDescriptor mainFn = GetFunction(highMod, "MAIN");
        Assert.True(mainFn.EntryPc > ushort.MaxValue, $"Expected MAIN.EntryPc > 65535, got {mainFn.EntryPc}.");
        Assert.Contains(highPcRun.GetStr("SAVESTR", 0), new[] { "hi0", "hi1", "hi2" });
        Assert.Equal(33L, highPcRun.GetInt("A", 3));

        (_, VariableStore rtVars, _) = RoundTripAndRun(highMod);
        Assert.True(rtVars.TryResolveSlot("A", out int aSlot));
        Assert.Equal(33L, rtVars.GetInt(aSlot, [3]));
    }
}
