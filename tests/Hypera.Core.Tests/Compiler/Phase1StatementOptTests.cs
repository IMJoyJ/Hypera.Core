using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class Phase1StatementOptTests
{
    private static CompilerOptions Unoptimized(CompilerOptions? baseOpts = null) =>
        (baseOpts ?? CompilerOptions.Default) with
        {
            IgnoreUncalledFunction = false,
            OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized,
        };

    private static CompilerOptions Optimized(CompilerOptions? baseOpts = null) =>
        (baseOpts ?? CompilerOptions.Default) with
        {
            IgnoreUncalledFunction = false,
            OptimizationProfile = BytecodeOptimizationProfile.DebugOptimized,
        };

    [Fact]
    public void HepArchiveValidator_ValidateStream_CatchesResourceLimitExceededExceptionGracefully()
    {
        byte[] payload = Encoding.ASCII.GetBytes(new string('A', 16 * 1024));
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2([("data/large.txt", payload)], hepStream);

        // 1. Archive entry soft limit exceeded -> returns IsValid=false instead of throwing.
        hepStream.Position = 0;
        HepArchiveValidationResult entryRes = HepArchiveValidator.ValidateStream(
            hepStream,
            options: new HepReadOptions { MaxSingleEntryUncompressedBytes = 1024 });
        Assert.False(entryRes.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(entryRes.ErrorMessage));

        // 2. Embedded bytecode soft limit exceeded -> returns IsValid=false instead of throwing.
        CompilationResult compiled = CompilerTestHarness.CompileSingleErb("""
            @MAIN
            LOCAL = 1 + 2 + 3
            RETURN LOCAL
            """, options: Optimized());
        byte[] heb = BytecodeSerializer.Serialize(compiled.Module);
        Assert.True(compiled.Module.Instructions.Length > 2);

        using var hebHepStream = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [("game.heb", heb)],
            hebHepStream,
            includesPrebuiltBytecode: true);

        hebHepStream.Position = 0;
        HepArchiveValidationResult bcRes = HepArchiveValidator.ValidateStream(
            hebHepStream,
            options: HepReadOptions.Default,
            bytecodeOptions: new BytecodeReadOptions { MaxInstructionCount = 1 },
            verifyEmbeddedBytecode: true);
        Assert.False(bcRes.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(bcRes.ErrorMessage));
    }

    [Fact]
    public void ConditionalsAndLoops_ComplexBooleanShortCircuit_MatchUnoptimizedWithSideEffects()
    {
        const string erb = """
            @TOUCH(ID, RETVAL)
            #FUNCTION
            #DIM DYNAMIC ID
            #DIM DYNAMIC RETVAL
            STR:0 += TOSTR(ID) + ","
            A:99 += 1
            RETURNF RETVAL

            @MAIN
            STR:0 =
            A:99 = 0

            ; IF / ELSEIF / ELSE with &&, ||, !&, !|, !
            IF TOUCH(1, 0) && TOUCH(2, 1)
                PRINTL BAD1
            ELSEIF TOUCH(3, 1) || TOUCH(4, 0)
                PRINTL HIT_ELSEIF_1
            ELSE
                PRINTL BAD2
            ENDIF

            IF (TOUCH(5, 1) && TOUCH(6, 0)) || (TOUCH(7, 1) && !TOUCH(8, 0))
                PRINTL HIT_IF_2
            ENDIF

            IF TOUCH(9, 1) !& TOUCH(10, 1)
                PRINTL BAD_NAND
            ELSEIF TOUCH(11, 0) !& TOUCH(12, 1)
                PRINTL HIT_NAND_SHORT
            ENDIF

            IF TOUCH(13, 1) !| TOUCH(14, 0)
                PRINTL BAD_NOR
            ELSEIF TOUCH(15, 0) !| TOUCH(16, 0)
                PRINTL HIT_NOR
            ENDIF

            ; SIF with short-circuit && and ||
            SIF TOUCH(17, 0) && TOUCH(18, 1)
                PRINTL BAD_SIF
            SIF TOUCH(19, 1) || TOUCH(20, 0)
                PRINTL HIT_SIF

            ; WHILE with compound condition
            LOCAL = 0
            WHILE LOCAL < 4 && (LOCAL != 2 || TOUCH(21, 1))
                PRINTFORML W={LOCAL}
                LOCAL += 1
            WEND

            ; DO ... LOOP with compound condition
            LOCAL:1 = 0
            DO
                PRINTFORML D={LOCAL:1}
                LOCAL:1 += 1
            LOOP LOCAL:1 < 3 && TOUCH(22, 1) || LOCAL:1 == 3 && TOUCH(23, 0)

            PRINTFORML TRACE=%STR:0% COUNT={A:99}
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: Unoptimized());
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, options: Optimized());

        BytecodeVerifier.Verify(unopt.Compilation.Module);
        BytecodeVerifier.Verify(opt.Compilation.Module);

        Assert.Equal(unopt.PrintedOutput, opt.PrintedOutput);
        Assert.Equal(unopt.GetStr("STR", 0), opt.GetStr("STR", 0));
        Assert.Equal(unopt.GetInt("A", 99), opt.GetInt("A", 99));
        Assert.Contains("HIT_ELSEIF_1", opt.PrintedOutput, StringComparison.Ordinal);
        Assert.Contains("HIT_IF_2", opt.PrintedOutput, StringComparison.Ordinal);
        Assert.Contains("HIT_NAND_SHORT", opt.PrintedOutput, StringComparison.Ordinal);
        Assert.Contains("HIT_NOR", opt.PrintedOutput, StringComparison.Ordinal);
        Assert.Contains("HIT_SIF", opt.PrintedOutput, StringComparison.Ordinal);
        Assert.True(
            opt.Compilation.Module.Instructions.Length < unopt.Compilation.Module.Instructions.Length,
            $"Expected optimized instructions ({opt.Compilation.Module.Instructions.Length}) < unoptimized ({unopt.Compilation.Module.Instructions.Length}).");
    }

    [Fact]
    public void Conditionals_UnclosedIfAndWhileWithCompoundConditions_CompatiErrorLine_VerifyCleanly()
    {
        const string erb = """
            @MAIN
            IF FLAG:0 == 1 && FLAG:1 == 2 && FLAG:2 == 3
                WHILE FLAG:3 == 1 && FLAG:4 == 2
                    PRINTL INSIDE
            """;

        CompilerOptions opts = Optimized(CompilerOptions.Default with { CompatiErrorLine = true });
        CompilationResult res = CompilerTestHarness.CompileSingleErb(erb, options: opts, throwOnError: true);
        BytecodeVerifier.Verify(res.Module);
    }

    [Fact]
    public void SelectCase_TailInversion_MatchesUnoptimizedAndPreservesSkiaRealNaN()
    {
        const string erb = """
            @CLASSIFY_INT(X)
            #FUNCTION
            SELECTCASE X
                CASE 1
                    RETURNF 10
                CASE 2, 4, 6
                    RETURNF 20
                CASE 10 TO 20
                    RETURNF 30
                CASE IS < 0
                    RETURNF -1
                CASEELSE
                    RETURNF 99
            ENDSELECT

            @CLASSIFY_STR(S)
            #FUNCTIONS
            #DIMS S
            SELECTCASE S
                CASE "alpha", "beta"
                    RETURNF "ab"
                CASE "gamma"
                    RETURNF "g"
                CASEELSE
                    RETURNF "other"
            ENDSELECT

            @MAIN
            PRINTFORML I={CLASSIFY_INT(-5)},{CLASSIFY_INT(1)},{CLASSIFY_INT(4)},{CLASSIFY_INT(6)},{CLASSIFY_INT(15)},{CLASSIFY_INT(7)}
            PRINTFORML S=%CLASSIFY_STR("alpha")%,%CLASSIFY_STR("beta")%,%CLASSIFY_STR("gamma")%,%CLASSIFY_STR("z")%
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: Unoptimized());
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, options: Optimized());

        BytecodeVerifier.Verify(unopt.Compilation.Module);
        BytecodeVerifier.Verify(opt.Compilation.Module);
        Assert.Equal(unopt.PrintedOutput, opt.PrintedOutput);

        int unoptJumps = unopt.Compilation.Module.Instructions.Count(static i => i.Op == OpCode.Jump);
        int optJumps = opt.Compilation.Module.Instructions.Count(static i => i.Op == OpCode.Jump);
        Assert.True(optJumps < unoptJumps, $"Expected tail inversion to reduce Jump count ({optJumps} < {unoptJumps}).");

        // SkiaReal NaN differential test: NaN must NOT match Exact, <, >=, or RangeTo, and MUST match IS != 0.0.
        const string realErh = "#DIMF GLOBAL_R, 2\n";
        const string realErb = """
            @MAIN
            SELECTCASE GLOBAL_R:0
                CASE 0.0
                    A:0 = 1
                CASE IS < 1.0
                    A:0 = 2
                CASE IS >= 1.0
                    A:0 = 3
                CASE -10.0 TO 10.0
                    A:0 = 4
                CASEELSE
                    A:0 = 5
            ENDSELECT

            SELECTCASE GLOBAL_R:0
                CASE IS != 0.0
                    A:1 = 77
                CASEELSE
                    A:1 = 88
            ENDSELECT
            """;

        CompilerOptions realBase = CompilerOptions.Default with { SkiaRealNumericProfile = true };
        (long r0Unopt, long r1Unopt) = RunWithGlobalReal(realErb, realErh, Unoptimized(realBase), double.NaN);
        (long r0Opt, long r1Opt) = RunWithGlobalReal(realErb, realErh, Optimized(realBase), double.NaN);
        Assert.Equal(5L, r0Unopt);
        Assert.Equal(77L, r1Unopt);
        Assert.Equal(r0Unopt, r0Opt);
        Assert.Equal(r1Unopt, r1Opt);

        (long n0Unopt, long n1Unopt) = RunWithGlobalReal(realErb, realErh, Unoptimized(realBase), 0.5);
        (long n0Opt, long n1Opt) = RunWithGlobalReal(realErb, realErh, Optimized(realBase), 0.5);
        Assert.Equal(n0Unopt, n0Opt);
        Assert.Equal(n1Unopt, n1Opt);
    }

    [Fact]
    public void ConstantCallFormStaticization_MatchesUnoptimizedAndPreservesDeadBadArgsAndEdgeCases()
    {
        const string erb = """
            @ADD_PAIR(X, Y = 100)
            RETURN X + Y

            @SUM_IMPLICIT
            RETURN ARG:0 + ARG:1

            @TAKES_STR(S)
            #DIMS S
            STR:1 = %S%
            RETURN 1

            @INT_METHOD(V)
            #FUNCTION
            B:0 += V * 3
            RETURNF V * 3

            @STR_METHOD
            #FUNCTIONS
            STR:2 = %STR:2%ok
            RETURNF "ok_str"

            @JUMP_TARGET(V)
            A:5 = V + 1
            RETURN 9

            @DO_JUMP
            JUMPFORM JUMP_TARGET, 41

            @EVENTTURNEND
            A:6 += 10
            RETURN

            @MAIN
            CALLFORM ADD_PAIR, 5, 6
            A:0 = RESULT

            CALLFORM @ADD_PAIR, 7
            A:1 = RESULT

            CALLFORM SUM_IMPLICIT, 11, 22
            A:2 = RESULT

            TRYCALLFORM ADD_PAIR, 2, 3
            A:3 = RESULT

            TRYCALLFORM NO_SUCH_FUNC, 1, 2

            TRYCCALLFORM ADD_PAIR, 4, 5
                A:4 = RESULT
            CATCH
                A:4 = -999
            ENDCATCH

            TRYCCALLFORM MISSING_CATCH_TARGET
                A:7 = -1
            CATCH
                A:7 = 55
            ENDCATCH

            CALL DO_JUMP

            CALLFORMF INT_METHOD, 8
            A:8 = RESULT

            TRYCALLFORMF INT_METHOD, 9
            A:9 = RESULT

            TRYCALLFORMF MISSING_METHOD_F, 1

            ; #FUNCTIONS via CALLFORMF preserves RESULT on both paths
            RESULT = 123
            CALLFORMF STR_METHOD
            A:10 = RESULT

            ; Dead branch with bad CALLFORM arguments MUST NOT become compile errors!
            IF 0
                CALLFORM ADD_PAIR, 1, 2, 3
                CALLFORM ADD_PAIR, "wrong_type"
                CALLFORM ADD_PAIR
                CALLFORM INT_METHOD, 1
            ENDIF

            ; CompatiCallEvent-gated #EVENT call stays on CallDynamic
            TRYCCALLFORM EVENTTURNEND
                A:11 = 1
            CATCH
                A:11 = 2
            ENDCATCH
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: Unoptimized());
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, options: Optimized());

        BytecodeVerifier.Verify(unopt.Compilation.Module);
        BytecodeVerifier.Verify(opt.Compilation.Module);

        for (int i = 0; i <= 11; i++)
        {
            Assert.Equal(unopt.GetInt("A", i), opt.GetInt("A", i));
        }

        Assert.Equal(11L, opt.GetInt("A", 0));
        Assert.Equal(107L, opt.GetInt("A", 1));
        Assert.Equal(33L, opt.GetInt("A", 2));
        Assert.Equal(5L, opt.GetInt("A", 3));
        Assert.Equal(9L, opt.GetInt("A", 4));
        Assert.Equal(42L, opt.GetInt("A", 5));
        Assert.Equal(0L, opt.GetInt("A", 6));
        Assert.Equal(55L, opt.GetInt("A", 7));
        Assert.Equal(9L, opt.GetInt("A", 8));
        Assert.Equal(9L, opt.GetInt("A", 9));
        Assert.Equal(123L, opt.GetInt("A", 10));
        Assert.Equal(2L, opt.GetInt("A", 11));
        Assert.Equal(51L, opt.GetInt("B", 0));
        Assert.Equal(unopt.GetInt("B", 0), opt.GetInt("B", 0));
        Assert.Equal("ok", opt.GetStr("STR", 2));
        Assert.Equal(unopt.GetStr("STR", 2), opt.GetStr("STR", 2));

        int unoptDyn = unopt.Compilation.Module.Instructions.Count(static i => i.Op is OpCode.CallDynamic or OpCode.JumpFuncDynamic);
        int optDyn = opt.Compilation.Module.Instructions.Count(static i => i.Op is OpCode.CallDynamic or OpCode.JumpFuncDynamic);
        Assert.True(optDyn < unoptDyn, $"Expected constant CALLFORM staticization to reduce dynamic calls ({optDyn} < {unoptDyn}).");

        // Verify CompatiCallEvent = true with CALLFORM targeting #EVENT still dispatches event handler identically.
        CompilerOptions evOpts = CompilerOptions.Default with { CompatiCallEvent = true };
        ExecutedRun evUnopt = CompilerTestHarness.CompileAndRun(erb, options: Unoptimized(evOpts));
        ExecutedRun evOpt = CompilerTestHarness.CompileAndRun(erb, options: Optimized(evOpts));
        Assert.Equal(10L, evUnopt.GetInt("A", 6));
        Assert.Equal(evUnopt.GetInt("A", 6), evOpt.GetInt("A", 6));
        Assert.Equal(evUnopt.GetInt("A", 11), evOpt.GetInt("A", 11));

        // Verify CompatiFuncArgAutoConvert = true staticizes Int -> Str identically.
        const string autoConvErb = """
            @TAKES_STR(S)
            #DIMS S
            STR:0 = %S%
            RETURN 0

            @MAIN
            LOCAL = 77
            CALLFORM TAKES_STR, 42
            STR:1 = %STR:0%
            CALLFORM TAKES_STR, LOCAL
            STR:2 = %STR:0%
            """;
        CompilerOptions acBase = CompilerOptions.Default with { CompatiFuncArgAutoConvert = true };
        ExecutedRun acUnopt = CompilerTestHarness.CompileAndRun(autoConvErb, options: Unoptimized(acBase));
        ExecutedRun acOpt = CompilerTestHarness.CompileAndRun(autoConvErb, options: Optimized(acBase));
        Assert.Equal("42", acOpt.GetStr("STR", 1));
        Assert.Equal("77", acOpt.GetStr("STR", 2));
        Assert.Equal(acUnopt.GetStr("STR", 1), acOpt.GetStr("STR", 1));
        Assert.Equal(acUnopt.GetStr("STR", 2), acOpt.GetStr("STR", 2));
        Assert.Equal(0, acOpt.Compilation.Module.Instructions.Count(static i => i.Op == OpCode.CallDynamic));

        // Verify CompatiFunctionNoIgnoreCase = true does NOT erroneously staticize mismatched-case CALLFORM.
        const string caseSensErb = """
            @MIXED_CASE
            A:0 = 1
            RETURN

            @MAIN
            TRYCCALLFORM mixed_case
                A:1 = 1
            CATCH
                A:1 = 2
            ENDCATCH
            """;
        CompilerOptions csBase = CompilerOptions.Default with { IgnoreCase = true, CompatiFunctionNoIgnoreCase = true };
        ExecutedRun csUnopt = CompilerTestHarness.CompileAndRun(caseSensErb, options: Unoptimized(csBase));
        ExecutedRun csOpt = CompilerTestHarness.CompileAndRun(caseSensErb, options: Optimized(csBase));
        Assert.Equal(csUnopt.GetInt("A", 0), csOpt.GetInt("A", 0));
        Assert.Equal(csUnopt.GetInt("A", 1), csOpt.GetInt("A", 1));
        Assert.Equal(2L, csOpt.GetInt("A", 1));
    }

    [Fact]
    public void BulkArrayAssignment_ConstantStart_PreservesAliasingAndSingleLeadingSubscriptEval()
    {
        const string erh = """
            #DIM GRID, 4, 4
            #DIMS SGRID, 4, 4
            """;
        const string erb = """
            @NEXT_ROW
            #FUNCTION
            A:50 += 1
            STR:50 += "R"
            RETURNF A:50

            @RHS_TAG(V)
            #FUNCTION
            STR:50 += "V"
            RETURNF V

            @MAIN
            ; Aliasing: RHS reads old A:0 (3) before any store writes 10!
            A:0 = 3
            A:0 = 10, A:0 + 1, A:0 + 2

            ; Bare 1D array bulk assign (starts at 0)
            B = 5, 6, 7

            ; Non-zero constant start
            C:2 = 20, 30, 40

            ; 2D bulk assign: all RHS values evaluate BEFORE NEXT_ROW(), and NEXT_ROW() runs ONCE
            A:50 = 0
            STR:50 =
            GRID:(NEXT_ROW()):1 = RHS_TAG(100), RHS_TAG(200), RHS_TAG(300)

            ; String 1D aliasing & 2D bulk assign ('= is ERB expression-mode string assignment)
            STR:0 = hi
            STR:0 '= "first", STR:0 + "_two", "third"
            SGRID:(NEXT_ROW()):0 '= "p", "q"
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, erhSource: erh, options: Unoptimized());
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, erhSource: erh, options: Optimized());

        BytecodeVerifier.Verify(unopt.Compilation.Module);
        BytecodeVerifier.Verify(opt.Compilation.Module);

        Assert.Equal<long>([10L, 4L, 5L], [opt.GetInt("A", 0), opt.GetInt("A", 1), opt.GetInt("A", 2)]);
        Assert.Equal<long>([5L, 6L, 7L], [opt.GetInt("B", 0), opt.GetInt("B", 1), opt.GetInt("B", 2)]);
        Assert.Equal<long>([20L, 30L, 40L], [opt.GetInt("C", 2), opt.GetInt("C", 3), opt.GetInt("C", 4)]);
        Assert.Equal(2L, opt.GetInt("A", 50));
        Assert.Equal("VVVRR", opt.GetStr("STR", 50));
        Assert.Equal<long>([100L, 200L, 300L], [opt.GetInt("GRID", 1, 1), opt.GetInt("GRID", 1, 2), opt.GetInt("GRID", 1, 3)]);
        Assert.Equal<string>(["first", "hi_two", "third"], [opt.GetStr("STR", 0), opt.GetStr("STR", 1), opt.GetStr("STR", 2)]);
        Assert.Equal<string>(["p", "q"], [opt.GetStr("SGRID", 2, 0), opt.GetStr("SGRID", 2, 1)]);

        Assert.Equal(unopt.GetStr("STR", 50), opt.GetStr("STR", 50));
        Assert.Equal(unopt.GetInt("A", 1), opt.GetInt("A", 1));
        Assert.Equal(unopt.GetStr("STR", 1), opt.GetStr("STR", 1));

        // Constant-start bulk assign emits zero AddInt increment ops on pure constant script.
        const string pureBulk = """
            @MAIN
            A:0 = 1, 2, 3, 4
            STR:0 '= "a", "b", "c"
            """;
        CompilationResult pureUnopt = CompilerTestHarness.CompileSingleErb(pureBulk, options: Unoptimized());
        CompilationResult pureOpt = CompilerTestHarness.CompileSingleErb(pureBulk, options: Optimized());
        Assert.True(pureUnopt.Module.Instructions.Any(static i => i.Op == OpCode.AddInt));
        Assert.DoesNotContain(pureOpt.Module.Instructions, static i => i.Op == OpCode.AddInt);
        Assert.DoesNotContain(pureOpt.Module.Instructions, static i => i.Op == OpCode.MoveInt);
    }

    [Fact]
    public void PrintDataAndStrData_TailCleanupAndSingleItem_MatchUnoptimizedAndAdvanceRand()
    {
        const string erb = """
            @MAIN
            RANDOMIZE 424242

            ; 1-item PRINTDATAL MUST still advance RAND(1) state and write target var!
            A:0 = 99
            PRINTDATAL A:0
                DATA ONLY_ONE
            ENDDATA
            A:1 = RAND(1000000)

            ; 1-item STRDATA MUST still advance RAND(1)!
            STRDATA STR:0
                DATA SINGLE_STR
            ENDDATA
            A:2 = RAND(1000000)

            ; Multi-entry PRINTDATAL with DATALIST & empty DATALIST
            REPEAT 6
                PRINTDATAL
                    DATA ALPHA
                    DATALIST
                        DATA BETA_1
                        DATA BETA_2
                    ENDLIST
                    DATALIST
                    ENDLIST
                ENDDATA
            REND

            ; PRINTDATA (no newline) followed by PRINTL
            PRINTDATA
                DATA P_A
                DATA P_B
            ENDDATA
            PRINTL _END

            ; PRINTDATADL (DefaultColor + NewLine)
            PRINTDATADL
                DATA DEF_1
                DATA DEF_2
            ENDDATA

            A:3 = RAND(1000000)
            """;

        ExecutedRun unopt = CompilerTestHarness.CompileAndRun(erb, options: Unoptimized());
        ExecutedRun opt = CompilerTestHarness.CompileAndRun(erb, options: Optimized());

        BytecodeVerifier.Verify(unopt.Compilation.Module);
        BytecodeVerifier.Verify(opt.Compilation.Module);

        Assert.Equal(unopt.PrintedOutput, opt.PrintedOutput);
        Assert.Equal(unopt.GetStr("STR", 0), opt.GetStr("STR", 0));
        Assert.Equal(0L, opt.GetInt("A", 0));
        Assert.Equal(unopt.GetInt("A", 1), opt.GetInt("A", 1));
        Assert.Equal(unopt.GetInt("A", 2), opt.GetInt("A", 2));
        Assert.Equal(unopt.GetInt("A", 3), opt.GetInt("A", 3));

        // 1-item PRINTDATA/STRDATA omit JumpTable while preserving RAND(1).
        const string singleOnly = """
            @MAIN
            PRINTDATAL
                DATA SOLO
            ENDDATA
            """;
        CompilationResult sUnopt = CompilerTestHarness.CompileSingleErb(singleOnly, options: Unoptimized());
        CompilationResult sOpt = CompilerTestHarness.CompileSingleErb(singleOnly, options: Optimized());
        Assert.Contains(sUnopt.Module.Instructions, static i => i.Op == OpCode.JumpTable);
        Assert.DoesNotContain(sOpt.Module.Instructions, static i => i.Op == OpCode.JumpTable);
        Assert.Contains(sOpt.Module.Instructions, static i => i.Op == OpCode.BuiltinCallInt);
        Assert.DoesNotContain(sOpt.Module.Instructions, static i => i.Op == OpCode.Jump);

        // PRINTDATAW with normal & empty DATALIST suspends for wait input and produces identical text.
        const string waitErb = """
            @MAIN
            RANDOMIZE 777
            PRINTDATAW
                DATA WAIT_TEXT
            ENDDATA
            PRINTDATAW
                DATALIST
                ENDLIST
            ENDDATA
            PRINTL AFTER_WAIT
            """;

        (string waitUnoptOut, int waitUnoptCount) = RunSteppingWaits(waitErb, Unoptimized());
        (string waitOptOut, int waitOptCount) = RunSteppingWaits(waitErb, Optimized());
        Assert.Equal(2, waitUnoptCount);
        Assert.Equal(waitUnoptCount, waitOptCount);
        Assert.Equal(waitUnoptOut, waitOptOut);
    }

    private static (long A0, long A1) RunWithGlobalReal(string erb, string erh, CompilerOptions options, double value)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERH/HEADER.ERH", erh);
        vfs.AddFile("ERB/MAIN.ERB", erb);
        CompilationResult res = CompilerTestHarness.Compile(vfs, options, throwOnError: true);
        BytecodeVerifier.Verify(res.Module);

        using var engine = new EmueraEngine(res.Module, vfs);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);
        vars.SetInt("GLOBAL_R", BitConverter.DoubleToInt64Bits(value), 0L);

        FunctionDescriptor entry = res.Module.Functions.First(static f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        engine.PushEntryFrame(entry);
        EngineStepStatus st = engine.Step(100_000);
        Assert.Equal(EngineStepStatus.Completed, st);

        int aSlot = vars.TryResolveSlot("A", out int slot) ? slot : throw new KeyNotFoundException("A");
        return (vars.GetInt(aSlot, [0L]), vars.GetInt(aSlot, [1L]));
    }

    private static (string Output, int WaitCount) RunSteppingWaits(string erb, CompilerOptions options)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);
        CompilationResult res = CompilerTestHarness.Compile(vfs, options, throwOnError: true);
        BytecodeVerifier.Verify(res.Module);

        using var engine = new EmueraEngine(res.Module, vfs);
        var vars = (VariableStore)engine.Variables!;
        res.ApplyStaticInitializers(vars);

        FunctionDescriptor entry = res.Module.Functions.First(static f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase));
        engine.PushEntryFrame(entry);

        int waits = 0;
        while (true)
        {
            EngineStepStatus st = engine.Step(100_000);
            if (st == EngineStepStatus.WaitingInput)
            {
                waits++;
                engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId));
                continue;
            }

            Assert.Equal(EngineStepStatus.Completed, st);
            break;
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

        return (sb.ToString(), waits);
    }
}
