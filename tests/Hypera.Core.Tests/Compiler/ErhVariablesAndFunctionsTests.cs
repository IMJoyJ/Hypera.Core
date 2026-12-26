using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class ErhVariablesAndFunctionsTests
{
    [Fact]
    public void ErhCompiler_SupportsMultiPassConstDims_GlobalInitializers_AndDefineMacros()
    {
        // Forward reference: MATRIX uses ROWS and COLS declared BELOW it in the same .ERH!
        string erh = """
            #DEFINE BASE_UNIT (2 + 3)
            #DIM GLOBAL_SCALAR = BASE_UNIT * 10
            #DIM MATRIX, ROWS, COLS
            #DIM CONST ROWS = 3
            #DIM CONST COLS = BASE_UNIT - 1
            #DIM INIT_ARR, 4 = 11, 22, 33, 44
            #DIMS INIT_STRS, 2 = "Alpha", "Beta"
            """;

        string erb = """
            @MAIN
            A:0 = GLOBAL_SCALAR
            A:1 = INIT_ARR:2
            MATRIX:2:3 = 999
            A:2 = MATRIX:2:3
            STR:0 '= INIT_STRS:1
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(50L, run.GetInt("A", 0));
        Assert.Equal(33L, run.GetInt("A", 1));
        Assert.Equal(999L, run.GetInt("A", 2));
        Assert.Equal("Beta", run.GetStr("STR", 0));
    }

    [Fact]
    public void ErhCompiler_SameFileDefine_IsVisibleToSubsequentIfAndElseIf()
    {
        string erh = """
            #DEFINE FLAG_A
            [IF FLAG_A]
            #DIM VAL_A = 11
            [ELSE]
            #DIM VAL_A = 99
            [ENDIF]

            [IF MISSING_FLAG]
            #DIM VAL_B = 98
            [ELSEIF FLAG_A]
            #DEFINE FLAG_B
            [ENDIF]

            [IF FLAG_B]
            #DIM VAL_B = 22
            [ELSE]
            #DIM VAL_B = 97
            [ENDIF]

            [IF 0]
            #DEFINE INACTIVE_FLAG
            [ENDIF]

            [IF INACTIVE_FLAG]
            #DIM FALLBACK = 96
            [ELSE]
            #DIM FALLBACK = 33
            [ENDIF]

            {
            #DEFINE CONT_FLAG (20
                + 24)
            }
            [IF CONT_FLAG]
            #DIM VAL_CONT = CONT_FLAG
            [ELSE]
            #DIM VAL_CONT = 95
            [ENDIF]
            """;

        string erb = """
            @MAIN
            A:0 = VAL_A
            A:1 = VAL_B
            A:2 = FALLBACK
            A:3 = VAL_CONT
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            erhSource: erh,
            options: CompilerOptions.Default with { ReplaceContinuationBR = " " });
        Assert.Equal(11L, run.GetInt("A", 0));
        Assert.Equal(22L, run.GetInt("A", 1));
        Assert.Equal(33L, run.GetInt("A", 2));
        Assert.Equal(44L, run.GetInt("A", 3));
    }

    [Fact]
    public void ErhCompiler_RejectsParameterizedDefine_AndCircularMacroRecursion()
    {
        string paramMacroErh = "#DEFINE ADD_TWO(X) ((X) + 2)";
        var paramEx = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb("@MAIN\nRETURN 0", erhSource: paramMacroErh));
        Assert.Contains(paramEx.Diagnostics, d => d.Code == "ERA1506");

        string circularMacroErh = """
            #DEFINE LOOP_A LOOP_B + 1
            #DEFINE LOOP_B LOOP_A + 1
            """;
        var circEx = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.CompileSingleErb(
                "@MAIN\nA:0 = LOOP_A",
                erhSource: circularMacroErh,
                options: CompilerOptions.Default with { ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES }));
        Assert.Contains(circEx.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ScopedVariables_MaxLocalSizeAcrossDuplicateEvents_AndCrossFunctionLocalAtSyntax()
    {
        string erb = """
            @EVENTFIRST
            #LOCALSIZE 50
            LOCAL:40 = 123

            @EVENTFIRST
            #LOCALSIZE 2500
            LOCAL:2400 = 456

            @HELPER
            #LOCALSIZE 20
            LOCAL:15 = 888

            @MAIN
            CALL HELPER
            A:0 = LOCAL@HELPER:15
            LOCAL@HELPER:15 = 999
            A:1 = LOCAL@HELPER:15
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb);
        Assert.Equal(888L, run.GetInt("A", 0));
        Assert.Equal(999L, run.GetInt("A", 1));

        // Verify LOCAL@EVENTFIRST took max(50, 2500) == 2500!
        var eventLocalDesc = run.Compilation.Module.StaticVariables.First(v =>
            v.Name.Equals("LOCAL@EVENTFIRST", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([2500], [.. eventLocalDesc.Dimensions]);
    }

    [Fact]
    public void PrivateStatic_Vs_DynamicDim_And_VariVars_BehaveCorrectlyUnderRecursion()
    {
        string erb = """
            @FACTORIAL(N)
            #FUNCTION
            #DIM STATIC CALL_COUNT = 0
            #DIM DYNAMIC CUR_N
            CALL_COUNT += 1
            CUR_N = N
            IF CUR_N <= 1
                A:1 = CALL_COUNT
                RETURNF 1
            ENDIF
            RETURNF CUR_N * FACTORIAL(CUR_N - 1)

            @MAIN
            VARI SCOPED_INT = 42
            VARS SCOPED_STR = "EmueraNet"
            A:0 = FACTORIAL(5)
            A:2 = SCOPED_INT
            STR:0 '= SCOPED_STR
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(
            erb,
            options: CompilerOptions.Default with { UseScopedVariableInstruction = true });

        Assert.Equal(120L, run.GetInt("A", 0)); // 5! = 120 (proves CUR_N is frame-isolated across recursion!)
        Assert.Equal(5L, run.GetInt("A", 1));   // STATIC CALL_COUNT accumulated across all 5 recursive frames!
        Assert.Equal(42L, run.GetInt("A", 2));
        Assert.Equal("EmueraNet", run.GetStr("STR", 0));
    }

    [Fact]
    public void ByRefArrayParameters_And_Ref_RefByName_Instructions_MutateTargetArraysInPlace()
    {
        string erh = """
            #DIM GLOBAL_TARGET, 5
            """;

        string erb = """
            @FILL_TRIPLE(ARR, BASE_VAL)
            #DIM REF ARR, 0
            #DIM DYNAMIC BASE_VAL
            ARR:0 = BASE_VAL
            ARR:1 = BASE_VAL * 2
            ARR:2 = BASE_VAL * 3

            @MAIN
            #DIM DYNAMIC LOCAL_BUF, 4
            #DIM REF MY_REF, 0
            CALL FILL_TRIPLE(LOCAL_BUF, 10)
            A:0 = LOCAL_BUF:0 + LOCAL_BUF:1 + LOCAL_BUF:2

            REF MY_REF, GLOBAL_TARGET
            MY_REF:3 = 777
            A:1 = GLOBAL_TARGET:3

            REFBYNAME MY_REF, "LOCAL_BUF"
            MY_REF:3 = 555
            A:2 = LOCAL_BUF:3
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(60L, run.GetInt("A", 0));
        Assert.Equal(777L, run.GetInt("A", 1));
        Assert.Equal(555L, run.GetInt("A", 2));
    }

    [Fact]
    public void RefByName_MissingTarget_SetsResultZeroWithoutThrowing_AndPreservesExistingBinding()
    {
        string erh = """
            #DIM GLOBAL_TARGET, 4
            """;

        string erb = """
            @MAIN
            #DIM DYNAMIC LOCAL_BUF, 4
            #DIM REF MY_REF, 0

            RESULT = 99
            REFBYNAME MY_REF, "DOES_NOT_EXIST"
            A:0 = RESULT

            RESULT = 0
            REF MY_REF, GLOBAL_TARGET
            A:1 = RESULT
            MY_REF:1 = 111

            RESULT = 99
            REFBYNAME MY_REF, "ALSO_MISSING"
            A:2 = RESULT
            MY_REF:2 = 222

            RESULT = 0
            REFBYNAME MY_REF, "LOCAL_BUF"
            A:3 = RESULT
            MY_REF:0 = 333

            RESULT = 0
            REFBYNAME MY_REF, "GLOBAL_TARGET"
            A:4 = RESULT
            MY_REF:3 = 444

            RESULT = 0
            REF MY_REF, LOCAL_BUF
            A:5 = RESULT

            B:0 = GLOBAL_TARGET:1
            B:1 = GLOBAL_TARGET:2
            B:2 = GLOBAL_TARGET:3
            B:3 = LOCAL_BUF:0
            """;

        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, erhSource: erh);
        Assert.Equal(0L, run.GetInt("A", 0));
        Assert.Equal(1L, run.GetInt("A", 1));
        Assert.Equal(0L, run.GetInt("A", 2));
        Assert.Equal(1L, run.GetInt("A", 3));
        Assert.Equal(1L, run.GetInt("A", 4));
        Assert.Equal(1L, run.GetInt("A", 5));

        Assert.Equal(111L, run.GetInt("B", 0));
        Assert.Equal(222L, run.GetInt("B", 1));
        Assert.Equal(444L, run.GetInt("B", 2));
        Assert.Equal(333L, run.GetInt("B", 3));
    }

    [Fact]
    public void RefByName_TypeMismatchOrConstTarget_StillThrowsInvalidOperationException()
    {
        string typeMismatchErh = "#DIMS GLOBAL_STRS, 2";
        string typeMismatchErb = """
            @MAIN
            #DIM REF INT_REF, 0
            REFBYNAME INT_REF, "GLOBAL_STRS"
            """;

        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(typeMismatchErb, erhSource: typeMismatchErh));

        string constErh = "#DIM CONST GLOBAL_CONST, 2 = 10, 20";
        string constErb = """
            @MAIN
            #DIM REF INT_REF, 0
            REFBYNAME INT_REF, "GLOBAL_CONST"
            """;

        Assert.Throws<InvalidOperationException>(() =>
            CompilerTestHarness.CompileAndRun(constErb, erhSource: constErh));
    }

    [Fact]
    public void ExternalKeywordResolver_ResolvesCsvAndErdSubscriptNamesAtCompileTime()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/Abl.csv", "0,Ｃ感覚\n2,技巧\n")
            .AddFile("CSV/Chara0.csv", "番号,0\n名前,テストキャラ\n呼び名,テスト\n")
            .AddFile("ERH/STATS.ERD", "5,STRENGTH\n8,AGILITY\n")
            .AddFile("ERH/STATS.ERH", "#DIM STATS, 20\n")
            .AddFile("ERB/MAIN.ERB", """
                @MAIN
                ADDCHARA 0
                TARGET = 0
                ABL:技巧 = 9
                STATS:AGILITY = 77
                A:0 = ABL:0:2
                A:1 = STATS:8
                """);

        var options = CompilerOptions.Default with { UseERD = true };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, options);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, options.IgnoreCase);

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, options: options, external: ext, gameData: gameData);
        Assert.Equal(9L, run.GetInt("A", 0));
        Assert.Equal(77L, run.GetInt("A", 1));
    }

    [Theory]
    [InlineData("#DIMS", "@\"%KB%\"", "@\"%KC%\"", "\"x\"")]
    [InlineData("#DIMS", "@\"\\@ 1 ? %KB% # no \\@\"", "@\"%KC%\"", "\"x\"")]
    [InlineData("#DIM", "VARSIZE(\"KB\")", "VARSIZE(\"KC\")", "1")]
    public void ConstantsThatReachLaterOnesThroughTextLoad(string dim, string first, string second, string last)
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/HEAD.ERH", $"{dim} CONST KA = {first}\n{dim} CONST KB = {second}\n{dim} CONST KC = {last}\n")
            .AddFile("ERB/MAIN.ERB", "@SYSTEM_TITLE\nQUIT\n");

        CompilationResult result = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: false);

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }
}
