using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class Phase1FrontendOptTests
{
    private static readonly BytecodeOptimizationProfile[] AllProfiles =
    [
        BytecodeOptimizationProfile.DebugUnoptimized,
        BytecodeOptimizationProfile.DebugOptimized,
        BytecodeOptimizationProfile.Release,
    ];

    private static IEnumerable<Instruction> GetFunctionInstructions(BytecodeModule module, string functionName)
    {
        FunctionDescriptor fn = module.Functions.First(f => f.Name.Equals(functionName, StringComparison.OrdinalIgnoreCase));
        return module.Instructions.Skip(fn.EntryPc).Take(fn.InstructionCount);
    }

    private static ExecutedRun RunWithProfile(
        string erb,
        BytecodeOptimizationProfile profile,
        Func<CompilerOptions, CompilerOptions>? configure = null,
        string? erh = null,
        CompilerExternalContext? external = null,
        GameData? gameData = null)
    {
        CompilerOptions baseOpts = CompilerOptions.Default with { OptimizationProfile = profile };
        CompilerOptions opts = configure is not null ? configure(baseOpts) : baseOpts;
        return CompilerTestHarness.CompileAndRun(
            erb,
            entryFunctionName: "MAIN",
            erhSource: erh,
            options: opts,
            external: external,
            gameData: gameData);
    }

    [Fact]
    public void LogicalOperators_ShortCircuitSideEffectsAndValueNormalization_MatchAcrossAllProfiles()
    {
        const string erb = """
#DIM SIDE_COUNT, 1
#DIM VAL_FIVE, 1
#DIM VAL_NINE, 1
#DIM VAL_ZERO, 1

@TOUCH(RET_VAL)
#FUNCTION
#DIM DYNAMIC RET_VAL
SIDE_COUNT:0 += 1
RETURNF RET_VAL

@MAIN
VAL_FIVE:0 = 5
VAL_NINE:0 = 9
VAL_ZERO:0 = 0
SIDE_COUNT:0 = 0

; Value-context normalization & short-circuit checks
A:0 = VAL_FIVE:0 || TOUCH(1)
A:1 = SIDE_COUNT:0
A:2 = VAL_ZERO:0 && TOUCH(1)
A:3 = SIDE_COUNT:0
A:4 = VAL_FIVE:0 && TOUCH(9)
A:5 = SIDE_COUNT:0
A:6 = VAL_FIVE:0 && (VAL_NINE:0 == 9)
A:7 = VAL_ZERO:0 || (VAL_NINE:0 == 9)
A:8 = VAL_ZERO:0 !& TOUCH(1)
A:9 = SIDE_COUNT:0
A:10 = VAL_FIVE:0 !& TOUCH(7)
A:11 = SIDE_COUNT:0
A:12 = VAL_FIVE:0 !& TOUCH(0)
A:13 = SIDE_COUNT:0
A:14 = VAL_FIVE:0 !| TOUCH(1)
A:15 = SIDE_COUNT:0
A:16 = VAL_ZERO:0 !| TOUCH(8)
A:17 = SIDE_COUNT:0
A:18 = VAL_ZERO:0 !| TOUCH(0)
A:19 = SIDE_COUNT:0

; Branch-context ternary & conditional StrForm using EmitBranchIfFalse / EmitBranchIfTrue
A:20 = (VAL_ZERO:0 && TOUCH(1)) ? 100 # 200
A:21 = SIDE_COUNT:0
A:22 = (VAL_FIVE:0 || TOUCH(1)) ? 300 # 400
A:23 = SIDE_COUNT:0
A:24 = !(VAL_FIVE:0 && VAL_NINE:0) ? 11 # 22
A:25 = !(VAL_ZERO:0 || !VAL_FIVE:0) ? 33 # 44
A:26 = (VAL_ZERO:0 !& TOUCH(1)) ? 55 # 66
A:27 = SIDE_COUNT:0
A:28 = (VAL_FIVE:0 !| TOUCH(1)) ? 77 # 88
A:29 = SIDE_COUNT:0
A:30 = ((VAL_FIVE:0 && VAL_NINE:0) && (VAL_ZERO:0 || TOUCH(3))) ? 91 # 92
A:31 = SIDE_COUNT:0

; IF / ELSEIF branch lowering parity
IF VAL_ZERO:0 && TOUCH(1)
    A:32 = 1
ELSEIF (VAL_FIVE:0 || TOUCH(1)) && !(VAL_ZERO:0)
    A:32 = 2
ELSE
    A:32 = 3
ENDIF
A:33 = SIDE_COUNT:0
RETURN
""";
        var runs = AllProfiles.Select(p => RunWithProfile(erb, p)).ToArray();
        ExecutedRun baseline = runs[0];

        Assert.Equal(1L, baseline.GetInt("A", 0)); // 5 || x MUST normalize to 1, NOT 5!
        Assert.Equal(0L, baseline.GetInt("A", 1)); // short-circuited
        Assert.Equal(0L, baseline.GetInt("A", 2)); // 0 && x == 0
        Assert.Equal(0L, baseline.GetInt("A", 3)); // short-circuited
        Assert.Equal(1L, baseline.GetInt("A", 4)); // 5 && 9 == 1
        Assert.Equal(1L, baseline.GetInt("A", 5));
        Assert.Equal(1L, baseline.GetInt("A", 6));
        Assert.Equal(1L, baseline.GetInt("A", 7));
        Assert.Equal(1L, baseline.GetInt("A", 8));  // 0 !& x == 1
        Assert.Equal(1L, baseline.GetInt("A", 9));  // short-circuited
        Assert.Equal(0L, baseline.GetInt("A", 10)); // 5 !& 7 == 0
        Assert.Equal(2L, baseline.GetInt("A", 11));
        Assert.Equal(1L, baseline.GetInt("A", 12)); // 5 !& 0 == 1
        Assert.Equal(3L, baseline.GetInt("A", 13));
        Assert.Equal(0L, baseline.GetInt("A", 14)); // 5 !| x == 0
        Assert.Equal(3L, baseline.GetInt("A", 15)); // short-circuited
        Assert.Equal(0L, baseline.GetInt("A", 16)); // 0 !| 8 == 0
        Assert.Equal(4L, baseline.GetInt("A", 17));
        Assert.Equal(1L, baseline.GetInt("A", 18)); // 0 !| 0 == 1
        Assert.Equal(5L, baseline.GetInt("A", 19));
        Assert.Equal(200L, baseline.GetInt("A", 20));
        Assert.Equal(5L, baseline.GetInt("A", 21));
        Assert.Equal(300L, baseline.GetInt("A", 22));
        Assert.Equal(5L, baseline.GetInt("A", 23));
        Assert.Equal(22L, baseline.GetInt("A", 24));
        Assert.Equal(33L, baseline.GetInt("A", 25));
        Assert.Equal(55L, baseline.GetInt("A", 26));
        Assert.Equal(5L, baseline.GetInt("A", 27));
        Assert.Equal(88L, baseline.GetInt("A", 28));
        Assert.Equal(5L, baseline.GetInt("A", 29));
        Assert.Equal(91L, baseline.GetInt("A", 30));
        Assert.Equal(6L, baseline.GetInt("A", 31));
        Assert.Equal(2L, baseline.GetInt("A", 32));
        Assert.Equal(6L, baseline.GetInt("A", 33));

        for (int p = 1; p < runs.Length; p++)
        {
            for (int i = 0; i <= 33; i++)
            {
                Assert.Equal(baseline.GetInt("A", i), runs[p].GetInt("A", i));
            }
        }

        // Optimized profile emits strictly fewer instructions than DebugUnoptimized for MAIN.
        int unoptCount = GetFunctionInstructions(runs[0].Compilation.Module, "MAIN").Count();
        int optCount = GetFunctionInstructions(runs[1].Compilation.Module, "MAIN").Count();
        Assert.True(optCount < unoptCount, $"Expected DebugOptimized ({optCount}) < DebugUnoptimized ({unoptCount}).");

        foreach (ExecutedRun r in runs)
        {
            r.Engine.Dispose();
        }
    }

    [Fact]
    public void SkiaReal_NegativeZeroAndNaN_LogicalNotAndBranching_MatchAcrossAllProfiles()
    {
        const string erb = """
#DIMF NEG_ZERO, 1
#DIMF POS_VAL, 1

@MAIN
NEG_ZERO:0 = -0.0
POS_VAL:0 = 2.5
A:0 = !NEG_ZERO:0
A:1 = !POS_VAL:0
A:2 = (!NEG_ZERO:0) ? 10 # 20
A:3 = (NEG_ZERO:0 && POS_VAL:0) ? 1 # 0
A:4 = (NEG_ZERO:0 || POS_VAL:0) ? 1 # 0
RETURN
""";
        var runs = AllProfiles.Select(p => RunWithProfile(
            erb,
            p,
            o => o with { SkiaRealNumericProfile = true })).ToArray();

        try
        {
            ExecutedRun baseline = runs[0];
            Assert.Equal(1L, baseline.GetInt("A", 0)); // !-0.0 == 1
            Assert.Equal(0L, baseline.GetInt("A", 1)); // !2.5 == 0
            Assert.Equal(10L, baseline.GetInt("A", 2));
            Assert.Equal(0L, baseline.GetInt("A", 3));
            Assert.Equal(1L, baseline.GetInt("A", 4));

            for (int p = 1; p < runs.Length; p++)
            {
                for (int i = 0; i <= 4; i++)
                {
                    Assert.Equal(baseline.GetInt("A", i), runs[p].GetInt("A", i));
                }
            }
        }
        finally
        {
            foreach (ExecutedRun r in runs)
            {
                r.Engine.Dispose();
            }
        }
    }

    [Fact]
    public void StrForm_SingleSegmentEliminationAndConditionalUnnesting_PreserveSemanticsAndWidth()
    {
        const string erb = """
#DIM COND_SIDE, 1

@MAKE_TAG(NUM_IN)
#FUNCTIONS
#DIM DYNAMIC NUM_IN
RETURNF @"[tag:{NUM_IN}]"

@BUMP_COND(RES_IN)
#FUNCTION
#DIM DYNAMIC RES_IN
COND_SIDE:0 += 1
RETURNF RES_IN

@SINGLE_SEG_STR
TSTR:0 '= @"%STR:1%"
RETURN

@SINGLE_SEG_INT
TSTR:1 '= @"{FLAG:1}"
RETURN

@SINGLE_SEG_WIDTH
TSTR:2 '= @"{FLAG:1, 5, RIGHT}"
RETURN

@NESTED_COND_FORM
TSTR:3 '= @"P:\@ FLAG:1 > 5 ? %MAKE_TAG(FLAG:1)%-ok # low \@:S"
TSTR:4 '= @"X:\@ FLAG:2 ? onlytrue \@:Y"
TSTR:5 '= @"U:\@ FLAG:1 < 0 ?#onlyfalse\@:V"
TSTR:6 '= @"E:\@ BUMP_COND(1) ?#\@:Z"
RETURN

@MAIN
STR:1 '= "hello"
FLAG:1 = 42
FLAG:2 = 1
COND_SIDE:0 = 0
CALL SINGLE_SEG_STR
CALL SINGLE_SEG_INT
CALL SINGLE_SEG_WIDTH
CALL NESTED_COND_FORM
TSTR:7 '= @"%MAKE_TAG(7)%"
A:0 = COND_SIDE:0
FLAG:2 = 0
TSTR:8 '= @"X:\@ FLAG:2 ? onlytrue \@:Y"
RETURN
""";
        var runs = AllProfiles.Select(p => RunWithProfile(erb, p)).ToArray();
        try
        {
            ExecutedRun baseline = runs[0];
            Assert.Equal("hello", baseline.GetStr("TSTR", 0));
            Assert.Equal("42", baseline.GetStr("TSTR", 1));
            Assert.Equal("   42", baseline.GetStr("TSTR", 2));
            Assert.Equal("P:[tag:42]-ok:S", baseline.GetStr("TSTR", 3));
            Assert.Equal("X:onlytrue:Y", baseline.GetStr("TSTR", 4));
            Assert.Equal("U:onlyfalse:V", baseline.GetStr("TSTR", 5));
            Assert.Equal("E::Z", baseline.GetStr("TSTR", 6));
            Assert.Equal("[tag:7]", baseline.GetStr("TSTR", 7));
            Assert.Equal("X::Y", baseline.GetStr("TSTR", 8));
            Assert.Equal(1L, baseline.GetInt("A", 0));

            for (int p = 1; p < runs.Length; p++)
            {
                for (int i = 0; i <= 8; i++)
                {
                    Assert.Equal(baseline.GetStr("TSTR", i), runs[p].GetStr("TSTR", i));
                }

                Assert.Equal(baseline.GetInt("A", 0), runs[p].GetInt("A", 0));
            }

            // Bytecode shape checks on DebugOptimized:
            BytecodeModule optMod = runs[1].Compilation.Module;
            Assert.DoesNotContain(GetFunctionInstructions(optMod, "SINGLE_SEG_STR"), i => i.Op == OpCode.StrFormBegin);
            Assert.DoesNotContain(GetFunctionInstructions(optMod, "SINGLE_SEG_INT"), i => i.Op == OpCode.StrFormBegin);
            Assert.Contains(GetFunctionInstructions(optMod, "SINGLE_SEG_INT"), i => i.Op == OpCode.ToStr);
            Assert.Contains(GetFunctionInstructions(optMod, "SINGLE_SEG_WIDTH"), i => i.Op == OpCode.StrFormAppendFormatted);

            // Unnested ConditionalFormSegment: 0 explicit StrFormBegin (all 4 start with literal segments using StrFormImplicitBeginBit)
            // and exactly 4 total StrForm starts (one per outer assignment, zero nested!).
            Instruction[] optNestedInsns = GetFunctionInstructions(optMod, "NESTED_COND_FORM").ToArray();
            int unoptBegins = GetFunctionInstructions(runs[0].Compilation.Module, "NESTED_COND_FORM").Count(i => i.Op == OpCode.StrFormBegin);
            int optExplicitBegins = optNestedInsns.Count(i => i.Op == OpCode.StrFormBegin);
            int optTotalBegins = optExplicitBegins + optNestedInsns.Count(i =>
                i.Op is OpCode.StrFormAppendLiteral or OpCode.StrFormAppendInt or OpCode.StrFormAppendStr or OpCode.StrFormAppendFormatted or OpCode.StrFormAppendReal
                && i.Aux != 0xFFFE
                && (i.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0);
            Assert.Equal(0, optExplicitBegins);
            Assert.Equal(4, optTotalBegins);
            Assert.True(optTotalBegins < unoptBegins, $"Expected unnested StrForm start count ({optTotalBegins}) < unoptimized ({unoptBegins}).");
        }
        finally
        {
            foreach (ExecutedRun r in runs)
            {
                r.Engine.Dispose();
            }
        }
    }

    [Fact]
    public void CallSiteDefaultArgTrimming_PreservesDefaultsSkiaRealBitsGlobalParamsAndEliminatesSpill()
    {
        const string erb = """
#DIMF OUT_REAL, 2
#DIM G_PARAM, 4

@WIDE_FN(P0, P1 = 10, P2 = 20, P3 = 30, P4 = 40, P5 = 50, P6 = 60, P7 = 70, P8 = 80, P9 = 90)
#FUNCTION
#DIM DYNAMIC P0
#DIM DYNAMIC P1
#DIM DYNAMIC P2
#DIM DYNAMIC P3
#DIM DYNAMIC P4
#DIM DYNAMIC P5
#DIM DYNAMIC P6
#DIM DYNAMIC P7
#DIM DYNAMIC P8
#DIM DYNAMIC P9
RETURNF P0 + P1 + P2 + P3 + P4 + P5 + P6 + P7 + P8 + P9

@REAL_DEF_FN(FLOAT R0 = -0.0, FLOAT R1 = 3.25)
#FUNCTIONF
RETURNF R0

@GLOBAL_BIND_FN(G_PARAM:0 = 77, G_PARAM:1)
#FUNCTION
RETURNF G_PARAM:0 * 100 + G_PARAM:1

@STR_DEF_FN(S0 = "alpha", S1 = "beta")
#FUNCTIONS
#DIMS DYNAMIC S0
#DIMS DYNAMIC S1
RETURNF S0 + "-" + S1

@MAIN
G_PARAM:0 = 5
G_PARAM:1 = 9
A:0 = WIDE_FN(1)
A:1 = WIDE_FN(1, , 200)
A:2 = GLOBAL_BIND_FN()
STR:0 '= STR_DEF_FN()
STR:1 '= STR_DEF_FN(, "gamma")
OUT_REAL:0 = REAL_DEF_FN()
OUT_REAL:1 = REAL_DEF_FN(1.5)
RETURN
""";
        var runs = AllProfiles.Select(p => RunWithProfile(
            erb,
            p,
            o => o with
            {
                SkiaRealNumericProfile = true,
                CompatiFuncArgOptional = true,
            })).ToArray();

        try
        {
            ExecutedRun baseline = runs[0];
            Assert.Equal(451L, baseline.GetInt("A", 0)); // 1 + 10+20+...+90
            Assert.Equal(631L, baseline.GetInt("A", 1)); // 1 + 10 + 200 + 30+...+90
            Assert.Equal(7709L, baseline.GetInt("A", 2)); // G_PARAM:0 gets default 77, G_PARAM:1 keeps 9
            Assert.Equal("alpha-beta", baseline.GetStr("STR", 0));
            Assert.Equal("alpha-gamma", baseline.GetStr("STR", 1));

            long negZeroBits = BitConverter.DoubleToInt64Bits(-0.0);
            Assert.Equal(negZeroBits, baseline.GetInt("OUT_REAL", 0));
            Assert.Equal(BitConverter.DoubleToInt64Bits(1.5), baseline.GetInt("OUT_REAL", 1));

            for (int p = 1; p < runs.Length; p++)
            {
                Assert.Equal(baseline.GetInt("A", 0), runs[p].GetInt("A", 0));
                Assert.Equal(baseline.GetInt("A", 1), runs[p].GetInt("A", 1));
                Assert.Equal(baseline.GetInt("A", 2), runs[p].GetInt("A", 2));
                Assert.Equal(baseline.GetStr("STR", 0), runs[p].GetStr("STR", 0));
                Assert.Equal(baseline.GetStr("STR", 1), runs[p].GetStr("STR", 1));
                Assert.Equal(negZeroBits, runs[p].GetInt("OUT_REAL", 0));
                Assert.Equal(baseline.GetInt("OUT_REAL", 1), runs[p].GetInt("OUT_REAL", 1));
            }

            // Verify WIDE_FN(1) passedCount shrunk from 10 (spilled > 7) to 1 (inline <= 7)!
            FunctionDescriptor wideUnopt = runs[0].Compilation.Module.Functions.First(f => f.Name.Equals("WIDE_FN", StringComparison.OrdinalIgnoreCase));
            FunctionDescriptor wideOpt = runs[1].Compilation.Module.Functions.First(f => f.Name.Equals("WIDE_FN", StringComparison.OrdinalIgnoreCase));
            List<ushort> unoptArgCounts = GetFunctionInstructions(runs[0].Compilation.Module, "MAIN")
                .Where(i => i.Op == OpCode.Call && i.Immediate == wideUnopt.FunctionId)
                .Select(i => i.D)
                .ToList();
            List<ushort> optArgCounts = GetFunctionInstructions(runs[1].Compilation.Module, "MAIN")
                .Where(i => i.Op == OpCode.Call && i.Immediate == wideOpt.FunctionId)
                .Select(i => i.D)
                .ToList();

            Assert.Equal<ushort>([10, 10], unoptArgCounts);
            Assert.Equal<ushort>([1, 3], optArgCounts);
        }
        finally
        {
            foreach (ExecutedRun r in runs)
            {
                r.Engine.Dispose();
            }
        }
    }

    [Fact]
    public void Bare1DZeroLowering_AndIncDecMoveElimination_ExcludeRandAndPreserveAliasing()
    {
        const string erb = """
#DIM ARR_DATA, 10
#DIM SUB_IDX, 1

@BARE_ZERO_FN
#DIM DYNAMIC LOC_ONE
LOC_ONE = 12
A = LOC_ONE + 3
STR '= "ok"
A:1 = RAND:10
RETURN

@INCDEC_FN
ARR_DATA:0 = 10
ARR_DATA:1 = 20
ARR_DATA:2 = 30
SUB_IDX:0 = 1
B:0 = ARR_DATA:0++
B:1 = ++ARR_DATA:0
B:2 = ARR_DATA:(SUB_IDX:0++)++
B:3 = SUB_IDX:0
B:4 = ARR_DATA:1
B:5 = ARR_DATA:2
RETURN

@MAIN
CALL BARE_ZERO_FN
CALL INCDEC_FN
RETURN
""";
        var runs = AllProfiles.Select(p => RunWithProfile(erb, p)).ToArray();
        try
        {
            ExecutedRun baseline = runs[0];
            Assert.Equal(15L, baseline.GetInt("A", 0));
            Assert.Equal("ok", baseline.GetStr("STR", 0));
            Assert.Equal(10L, baseline.GetInt("B", 0));
            Assert.Equal(12L, baseline.GetInt("B", 1));
            Assert.Equal(20L, baseline.GetInt("B", 2));
            Assert.Equal(2L, baseline.GetInt("B", 3));
            Assert.Equal(21L, baseline.GetInt("B", 4));
            Assert.Equal(30L, baseline.GetInt("B", 5));

            for (int p = 1; p < runs.Length; p++)
            {
                Assert.Equal(baseline.GetInt("A", 0), runs[p].GetInt("A", 0));
                Assert.Equal(baseline.GetStr("STR", 0), runs[p].GetStr("STR", 0));
                for (int i = 0; i <= 5; i++)
                {
                    Assert.Equal(baseline.GetInt("B", i), runs[p].GetInt("B", i));
                }
            }

            // DebugOptimized lowers bare :0 int/str loads & stores to 0D, while keeping RAND:10 (and bare RAND:0 under CompatiRAND) as 1D!
            List<Instruction> bareOptInsns = GetFunctionInstructions(runs[1].Compilation.Module, "BARE_ZERO_FN").ToList();
            Assert.Contains(bareOptInsns, i => i.Op == OpCode.LoadStaticInt);
            Assert.Contains(bareOptInsns, i => i.Op == OpCode.StoreStaticInt);
            Assert.Contains(bareOptInsns, i => i.Op == OpCode.StoreStaticStr);
            Assert.True(runs[1].Variables.TryResolveExistingSlot("RAND", out int randSlot));
            Assert.Contains(bareOptInsns, i => i.Op == OpCode.LoadStaticInt1D && i.Immediate == randSlot);

            ExecutedRun compatiRandRun = RunWithProfile(
                "@MAIN\nA:0 = RAND:0\nRETURN\n",
                BytecodeOptimizationProfile.DebugOptimized,
                o => o with { CompatiRAND = true });
            using (compatiRandRun.Engine)
            {
                Assert.True(compatiRandRun.Variables.TryResolveExistingSlot("RAND", out int compatiRandSlot));
                Assert.Contains(
                    GetFunctionInstructions(compatiRandRun.Compilation.Module, "MAIN"),
                    i => i.Op == OpCode.LoadStaticInt1D && i.Immediate == compatiRandSlot);
                Assert.DoesNotContain(
                    GetFunctionInstructions(compatiRandRun.Compilation.Module, "MAIN"),
                    i => i.Op == OpCode.LoadStaticInt && i.Immediate == compatiRandSlot);
            }

            // IncDec in DebugOptimized emits ZERO MoveInt instructions!
            int unoptMoves = GetFunctionInstructions(runs[0].Compilation.Module, "INCDEC_FN").Count(i => i.Op == OpCode.MoveInt);
            int optMoves = GetFunctionInstructions(runs[1].Compilation.Module, "INCDEC_FN").Count(i => i.Op == OpCode.MoveInt);
            Assert.True(unoptMoves > 0);
            Assert.Equal(0, optMoves);
        }
        finally
        {
            foreach (ExecutedRun r in runs)
            {
                r.Engine.Dispose();
            }
        }
    }

    [Fact]
    public void ConstantFolding_GetNumColorFromRgbNameLineFileAndGetBit_WorkAndKeepRuntimeErrors()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("csv/Abl.csv", "5,Focus\n");
        vfs.AddFile("csv/Flag.csv", "12,FlagKey\n");
        vfs.AddFile("erb/Defs.erh", "#DIM GRID_2D, 4, 4\n");
        vfs.AddFile("erb/GRID_2D@1.erd", "1,RowOnly\n");
        vfs.AddFile("erb/GRID_2D@2.erd", "3,ColOnly\n");
        vfs.AddFile("erb/Main.erb", """
@MAIN
A:0 = GETNUM(ABL, "Focus")
A:1 = GETNUM(FLAG, "FlagKey")
A:2 = GETNUM(ABL, "MissingKey")
A:3 = GETNUM(GRID_2D, "ColOnly", 2)
A:4 = GETNUM(GRID_2D, "RowOnly", 2)
A:5 = COLOR_FROMRGB(18, 52, 86)
A:6 = COLOR_FROMNAME("red")
A:7 = COLOR_FROMNAME("not_a_real_color_name")
A:8 = __LINE__
STR:0 '= __FILE__

; Out-of-range COLOR_FROMRGB & GETBIT in dead branch MUST still compile with zero errors!
IF FLAG:0 == 9999
    A:9 = COLOR_FROMRGB(256, 0, 0)
    A:10 = COLOR_FROMRGB(-1, 0, 0)
    A:11 = GETBIT(FLAG:1, -1)
    A:12 = GETBIT(FLAG:1, 64)
ENDIF

; Dynamic GETBIT lowering: bit 0, bit 5, bit 63 on long.MinValue, long.MaxValue, -1, 0
B:0 = __INT_MIN__
B:1 = __INT_MAX__
B:2 = -1
B:3 = 32
A:13 = GETBIT(B:0, 63)
A:14 = GETBIT(B:0, 0)
A:15 = GETBIT(B:1, 63)
A:16 = GETBIT(B:2, 63)
A:17 = GETBIT(B:3, 5)
A:18 = GETBIT(B:2, 0)
RETURN
""");

        GameData gd = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default with { UseERD = true });
        var runs = AllProfiles.Select(p =>
        {
            CompilerOptions opts = CompilerOptions.Default with { OptimizationProfile = p, UseERD = true };
            CompilerExternalContext ext = CompilerExternalContext.FromGameData(gd, opts.IgnoreCase);
            return CompilerTestHarness.CompileAndRunVfs(vfs, "MAIN", opts, ext, gameData: gd);
        }).ToArray();

        try
        {
            ExecutedRun baseline = runs[0];
            Assert.Equal(5L, baseline.GetInt("A", 0));
            Assert.Equal(12L, baseline.GetInt("A", 1));
            Assert.Equal(-1L, baseline.GetInt("A", 2));
            Assert.Equal(3L, baseline.GetInt("A", 3));
            Assert.Equal(-1L, baseline.GetInt("A", 4)); // RowOnly is dim 1, NOT dim 2!
            Assert.Equal(0x123456L, baseline.GetInt("A", 5));
            Assert.Equal(0xFF0000L, baseline.GetInt("A", 6));
            Assert.Equal(-1L, baseline.GetInt("A", 7));
            Assert.Equal(10L, baseline.GetInt("A", 8));
            Assert.Equal("Main.erb", baseline.GetStr("STR", 0), ignoreCase: true);
            Assert.Equal(1L, baseline.GetInt("A", 13)); // long.MinValue bit 63 == 1
            Assert.Equal(0L, baseline.GetInt("A", 14)); // long.MinValue bit 0 == 0
            Assert.Equal(0L, baseline.GetInt("A", 15)); // long.MaxValue bit 63 == 0
            Assert.Equal(1L, baseline.GetInt("A", 16)); // -1 bit 63 == 1
            Assert.Equal(1L, baseline.GetInt("A", 17)); // 32 bit 5 == 1
            Assert.Equal(1L, baseline.GetInt("A", 18)); // -1 bit 0 == 1

            for (int p = 1; p < runs.Length; p++)
            {
                for (int i = 0; i <= 18; i++)
                {
                    Assert.Equal(baseline.GetInt("A", i), runs[p].GetInt("A", i));
                }

                Assert.Equal(baseline.GetStr("STR", 0), runs[p].GetStr("STR", 0));
            }

            // Bytecode shape: in DebugOptimized, valid COLOR_FROMNAME folded away; valid GETBIT lowered to ShiftRight+BitAnd; __LINE__/__FILE__ folded!
            List<Instruction> optInsns = GetFunctionInstructions(runs[1].Compilation.Module, "MAIN").ToList();
            Assert.DoesNotContain(optInsns, i => i.Op == OpCode.BuiltinCallInt && i.Immediate == (int)BuiltinMethodKind.COLOR_FROMNAME);
            Assert.True(runs[1].Variables.TryResolveExistingSlot("__LINE__", out int lineSlot));
            Assert.True(runs[1].Variables.TryResolveExistingSlot("__FILE__", out int fileSlot));
            Assert.DoesNotContain(optInsns, i => i.Op == OpCode.LoadStaticInt && i.Immediate == lineSlot);
            Assert.DoesNotContain(optInsns, i => i.Op == OpCode.LoadStaticStr && i.Immediate == fileSlot);
            Assert.Contains(optInsns, i => i.Op == OpCode.ShiftRight);
            Assert.Contains(optInsns, i => i.Op == OpCode.BitAnd);

            // Only the 2 out-of-range COLOR_FROMRGB calls (256, -1) and 2 out-of-range GETBIT calls (-1, 64) remain as BuiltinCallInt!
            Assert.Equal(2, optInsns.Count(i => i.Op == OpCode.BuiltinCallInt && i.Immediate == (int)BuiltinMethodKind.COLOR_FROMRGB));
            Assert.Equal(2, optInsns.Count(i => i.Op == OpCode.BuiltinCallInt && i.Immediate == (int)BuiltinMethodKind.GETBIT));
        }
        finally
        {
            foreach (ExecutedRun r in runs)
            {
                r.Engine.Dispose();
            }
        }

        // Executed out-of-range COLOR_FROMRGB and GETBIT MUST fault with ArgumentOutOfRangeException at runtime!
        AssertRuntimeFault<ArgumentOutOfRangeException>("@MAIN\nA:0 = COLOR_FROMRGB(256, 0, 0)\nRETURN\n");
        AssertRuntimeFault<ArgumentOutOfRangeException>("@MAIN\nA:0 = GETBIT(FLAG:0, -1)\nRETURN\n");
        AssertRuntimeFault<ArgumentOutOfRangeException>("@MAIN\nA:0 = GETBIT(FLAG:0, 64)\nRETURN\n");

        // GETNUM compiled WITHOUT KeywordResolver MUST NOT fold to -1 so later runtime ApplyGameData succeeds!
        var noExtVfs = new CompilerMemoryVfs().AddFile("erb/Main.erb", "@MAIN\nA:0 = GETNUM(ABL, \"Focus\")\nRETURN\n");
        CompilationResult noExtCompiled = CompilerTestHarness.Compile(
            noExtVfs,
            CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.DebugOptimized });
        using var lateEngine = new EmueraEngine(noExtCompiled.Module, noExtVfs, RuntimeOptions.Default);
        lateEngine.ApplyGameData(gd);
        lateEngine.PushEntryFrame(noExtCompiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, lateEngine.Step(100_000));
        Assert.Equal(5L, lateEngine.FastVariables!.GetInt("A", 0));
    }

    [Fact]
    public void BitInstructions_ValidIndicesDeadBranchesAndComplexTargets_WorkAcrossAllProfiles()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("erb/Defs.erh", "#DIM GRID_2D, 4, 4\n");
        vfs.AddFile("erb/Main.erb", """
@MAIN
; Out-of-range literals in dead branch MUST still compile with zero errors!
IF FLAG:0 == 9999
    SETBIT A:0, -1
    SETBIT A:0, 64
    SETBIT A:0, __INT_MIN__
    SETBIT A:0, __INT_MAX__
    CLEARBIT A:0, -1
    CLEARBIT A:0, 64
    CLEARBIT A:0, __INT_MIN__
    CLEARBIT A:0, __INT_MAX__
    INVERTBIT A:0, -1
    INVERTBIT A:0, 64
    INVERTBIT A:0, __INT_MIN__
    INVERTBIT A:0, __INT_MAX__
ENDIF

; Valid literal 0 and 63
A:0 = 0
SETBIT A:0, 0, 63
A:1 = A:0
CLEARBIT A:1, 0
A:2 = A:1
INVERTBIT A:2, 0, 63

; Valid dynamic 0 and 63
B:0 = 0
B:1 = 63
A:3 = 0
SETBIT A:3, B:0, B:1
A:4 = A:3
CLEARBIT A:4, B:1
A:5 = A:4
INVERTBIT A:5, B:0, B:1

; 2D array target (literal + dynamic)
GRID_2D:1:2 = 0
SETBIT GRID_2D:1:2, 0, B:1
CLEARBIT GRID_2D:1:2, B:0
INVERTBIT GRID_2D:1:2, 63, 2
A:6 = GRID_2D:1:2

; Character variable target (literal + dynamic)
ADDVOIDCHARA
CFLAG:0:5 = 0
SETBIT CFLAG:0:5, B:0, 63
CLEARBIT CFLAG:0:5, 0
INVERTBIT CFLAG:0:5, B:1, 3
A:7 = CFLAG:0:5
RETURN

@FAST_LITERAL_BITS
SETBIT A:10, 0
CLEARBIT A:10, 63
INVERTBIT A:10, 5
RETURN
""");

        ExecutedRun[] runs = AllProfiles
            .Select(p => CompilerTestHarness.CompileAndRunVfs(
                vfs,
                "MAIN",
                CompilerOptions.Default with { OptimizationProfile = p }))
            .ToArray();

        try
        {
            const long bit0And63 = 1L | long.MinValue;
            ExecutedRun baseline = runs[0];
            Assert.Equal(bit0And63, baseline.GetInt("A", 0));
            Assert.Equal(long.MinValue, baseline.GetInt("A", 1));
            Assert.Equal(1L, baseline.GetInt("A", 2));
            Assert.Equal(bit0And63, baseline.GetInt("A", 3));
            Assert.Equal(1L, baseline.GetInt("A", 4));
            Assert.Equal(long.MinValue, baseline.GetInt("A", 5));
            Assert.Equal(1L << 2, baseline.GetInt("A", 6));
            Assert.Equal(1L << 3, baseline.GetInt("A", 7));

            for (int p = 1; p < runs.Length; p++)
            {
                for (int i = 0; i <= 7; i++)
                {
                    Assert.Equal(baseline.GetInt("A", i), runs[p].GetInt("A", i));
                }
            }

            // Valid literal indices in 0..63 keep zero-branch inline shift bytecode.
            List<Instruction> fastInsns = GetFunctionInstructions(runs[1].Compilation.Module, "FAST_LITERAL_BITS").ToList();
            Assert.Contains(fastInsns, i => i.Op == OpCode.ShiftLeft);
            Assert.DoesNotContain(fastInsns, i => i.Op == OpCode.JumpIfCmpImm);
            Assert.DoesNotContain(fastInsns, i => i.Op == OpCode.BuiltinInstruction);
        }
        finally
        {
            foreach (ExecutedRun r in runs)
            {
                r.Engine.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("SETBIT")]
    [InlineData("CLEARBIT")]
    [InlineData("INVERTBIT")]
    public void BitInstructions_OutOfRangeIndices_FaultWithoutMutatingTarget(string op)
    {
        string[] invalidExprs = ["-1", "64", "__INT_MIN__", "__INT_MAX__"];

        foreach (BytecodeOptimizationProfile profile in AllProfiles)
        {
            foreach (string expr in invalidExprs)
            {
                // Literal / constant-folded out-of-range index must fault without mutating A:0.
                AssertBitInstructionFault(
                    $"@MAIN\nA:0 = 0x55AA\n{op} A:0, {expr}\nRETURN\n",
                    profile,
                    vars => Assert.Equal(0x55AAL, vars.GetInt("A", 0)));

                // Dynamic out-of-range index must fault without mutating A:0.
                AssertBitInstructionFault(
                    $"@MAIN\nA:0 = 0x55AA\nB:0 = {expr}\n{op} A:0, B:0\nRETURN\n",
                    profile,
                    vars => Assert.Equal(0x55AAL, vars.GetInt("A", 0)));
            }

            // Multi-argument left-to-right: valid bit 1 applies, invalid bit 64 faults without wrapping to bit 0.
            long expectedAfterBit1 = op switch
            {
                "SETBIT" => 0x55AAL | (1L << 1),
                "CLEARBIT" => 0x55AAL & ~(1L << 1),
                _ => 0x55AAL ^ (1L << 1),
            };
            AssertBitInstructionFault(
                $"@MAIN\nA:0 = 0x55AA\n{op} A:0, 1, 64\nRETURN\n",
                profile,
                vars => Assert.Equal(expectedAfterBit1, vars.GetInt("A", 0)));
            AssertBitInstructionFault(
                $"@MAIN\nA:0 = 0x55AA\nB:0 = 64\n{op} A:0, 1, B:0\nRETURN\n",
                profile,
                vars => Assert.Equal(expectedAfterBit1, vars.GetInt("A", 0)));

            // 2D array target faults without mutating cell.
            AssertBitInstructionFault(
                $"#DIM GRID_2D, 4, 4\n@MAIN\nGRID_2D:1:2 = 0x55AA\nB:0 = -1\n{op} GRID_2D:1:2, B:0\nRETURN\n",
                profile,
                vars => Assert.Equal(0x55AAL, vars.GetInt("GRID_2D", 1, 2)));

            // Character variable target faults without mutating cell.
            AssertBitInstructionFault(
                $"@MAIN\nADDVOIDCHARA\nCFLAG:0:5 = 0x55AA\nB:0 = 64\n{op} CFLAG:0:5, B:0\nRETURN\n",
                profile,
                vars =>
                {
                    Assert.True(vars.TryResolveExistingSlot("CFLAG", out int slot));
                    Assert.Equal(0x55AAL, vars.Characters.GetInt1D(0, slot, 5));
                });
        }
    }

    private static void AssertBitInstructionFault(
        string erb,
        BytecodeOptimizationProfile profile,
        Action<VariableStore> assertState)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { OptimizationProfile = profile });
        using var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Faulted, engine.Step(100_000));
        Assert.IsType<ArgumentOutOfRangeException>(engine.FaultException);
        assertState(engine.FastVariables!);
    }

    [Fact]
    public void DynamicEvaluatorFormatting_TryGetRealDoesNotMaterialize_AndExplicitScopeDoesNotFallBack()
    {
        const string erb = """
#DIMF UNWRITTEN_REAL, 8
#DIMF DEFAULT_REAL, 4 = 1.5, 2.5

@MAIN
RETURN

@EXISTING_REAL_FN
RETURN
""";
        CompilerOptions opts = CompilerOptions.Default with { SkiaRealNumericProfile = true };
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = CompilerTestHarness.Compile(vfs, opts);

        ImmutableArray<VariableSlotDescriptor> stripped =
            [.. compiled.Module.StaticVariables.Where(static v =>
                !v.Name.Equals("LOCALF@EXISTING_REAL_FN", StringComparison.OrdinalIgnoreCase))];
        var module = new BytecodeModule
        {
            Header = compiled.Module.Header with { StaticVariableCount = (uint)stripped.Length },
            CompilerOptions = compiled.Module.CompilerOptions,
            ReplaceConfig = compiled.Module.ReplaceConfig,
            Instructions = compiled.Module.Instructions,
            IntConstants = compiled.Module.IntConstants,
            StringConstants = compiled.Module.StringConstants,
            Functions = compiled.Module.Functions,
            EventGroups = compiled.Module.EventGroups,
            StaticVariables = stripped,
            DefinedMacros = compiled.Module.DefinedMacros,
            SourceMap = compiled.Module.SourceMap,
            DefaultFunctionStaticSizes = compiled.Module.DefaultFunctionStaticSizes,
        };

        using var engine = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        VariableStore vars = engine.FastVariables!;
        FunctionDescriptor mainDesc = module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        var activeFrame = new CallFrame(mainDesc.FunctionId, mainDesc.Name, mainDesc.EntryPc, 1, 1);

        Assert.True(vars.TryResolveExistingSlot("UNWRITTEN_REAL", out int unwrittenSlot));
        Assert.True(vars.TryResolveExistingSlot("DEFAULT_REAL", out int defaultSlot));
        Assert.Null(vars.TryGetMaterializedSlot(unwrittenSlot));
        Assert.Null(vars.TryGetMaterializedSlot(defaultSlot));

        int slotCountBefore = vars.SlotCount;
        long dynVersionBefore = vars.DynamicSlotVersion;

        DefaultRuntimeDynamicEvaluator eval = DefaultRuntimeDynamicEvaluator.Instance;
        Assert.Equal("0", eval.EvaluateStrForm(engine, activeFrame, "{UNWRITTEN_REAL:0}"));
        Assert.Equal("2.5", eval.EvaluateStrForm(engine, activeFrame, "{DEFAULT_REAL:1}"));
        Assert.Equal("0", eval.EvaluateStrForm(engine, activeFrame, "{LOCALF@EXISTING_REAL_FN:3}"));
        Assert.Null(vars.TryGetMaterializedSlot(unwrittenSlot));
        Assert.Null(vars.TryGetMaterializedSlot(defaultSlot));
        Assert.False(vars.TryResolveExistingSlot("LOCALF@EXISTING_REAL_FN", out _));
        Assert.Equal(slotCountBefore, vars.SlotCount);
        Assert.Equal(dynVersionBefore, vars.DynamicSlotVersion);

        // Explicit VAR@NONEXISTENT must NOT allocate a slot and must NOT fall back to activeFrame (LOCAL@MAIN).
        string resolved = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, activeFrame, "LOCAL", "NONEXISTENT_FN");
        Assert.Equal("LOCAL@NONEXISTENT_FN", resolved);
        string resolvedEmptyScope = DefaultRuntimeDynamicEvaluator.ResolveLookupVariableName(vars, activeFrame, "LOCAL", string.Empty);
        Assert.Equal("LOCAL@", resolvedEmptyScope);
        Assert.Equal(slotCountBefore, vars.SlotCount);
        Assert.Equal(dynVersionBefore, vars.DynamicSlotVersion);
    }

    private static void AssertRuntimeFault<TException>(string erb)
        where TException : Exception
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.DebugOptimized });
        using var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Faulted, engine.Step(100_000));
        Assert.IsType<TException>(engine.FaultException);
    }
}
