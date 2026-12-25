using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class ExtensionDeclarationTests
{
    private const string Declarations = """
        #HPR_INSTR SCREEN_FADE(INT color, INT alpha, INT ms?) ; a comment, with (parentheses)
        #HPR_INSTR SAY(STR who, FORM text?)
        #HPR_INSTR SHOUT(FORM text)
        #HPR_INSTR FILL(REF numbers, REFS words)
        #HPR_INSTR MANY(INT a, INT b, INT c, INT d, INT e, INT f, INT g, STR h, REF i)
        #HPR_INSTR TAIL(STR first, INT... rest)
        #HPR_INSTR UNUSED()
        #HPR_FUNC SCREEN_ALPHA()
        #HPR_FUNCS TRANSLATE(STR text, STR lang?)
        """;

    private static CompilationResult Compile(string erh, string erb, CompilerOptions? options = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/GAME.ERB", erb);
        if (erh.Length > 0)
        {
            vfs.AddFile("ERB/DECL.ERH", erh);
        }

        return new ErbProjectCompiler(options).CompileProject(vfs, throwOnError: false);
    }

    private static CompilationResult CompileClean(string erb, string erh = Declarations, CompilerOptions? options = null)
    {
        CompilationResult result = Compile(erh, erb, options);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        return result;
    }

    private static (EmueraEngine Engine, EngineStepStatus Status) Run(CompilationResult compiled, HyperaEnvironment? environment = null)
    {
        var engine = new EmueraEngine(compiled.Module, new CompilerMemoryVfs());
        if (environment is not null)
        {
            engine.HostEnvironment = environment;
        }

        compiled.ApplyStaticInitializers(engine.FastVariables!);
        new RuntimeDynamicCompiler(compiled.Module).AttachTo(engine);
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name == "MAIN"));
        return (engine, engine.Step(10_000));
    }

    private static string Output(EmueraEngine engine) => string.Join("\n", engine.ConsoleBuffer.GetAllPlainTextLines());

    /// <summary>Runs until the first extension instruction and returns what a plugin would be given.</summary>
    private static (string Name, object?[] Arguments) FirstCall(string erb, CompilerOptions? options = null, string erh = Declarations)
    {
        CompilationResult compiled = CompileClean(erb, erh, options);
        (EmueraEngine engine, EngineStepStatus status) = Run(compiled);
        Assert.Equal(EngineStepStatus.Faulted, status);
        CallFrame frame = engine.CallStack[^1];
        Instruction call = compiled.Module.Instructions[frame.ProgramCounter - 1].Op == OpCode.CallExtension
            ? compiled.Module.Instructions[frame.ProgramCounter - 1]
            : compiled.Module.Instructions[frame.ProgramCounter];
        Assert.Equal(OpCode.CallExtension, call.Op);
        string name = compiled.Module.ExtensionImports[call.Immediate].Signature.Name;
        Assert.Contains(name, engine.FaultException!.Message);

        int count = call.D;
        var arguments = new object?[count];
        for (int i = 0; i < count; i++)
        {
            CallArgTag tag = count > BytecodeAbi.MaxInlineUserCallArgs
                ? (CallArgTag)frame.IntRegisters[call.B + count + i]
                : (CallArgTag)((call.Aux >> (i * 2)) & 3);
            arguments[i] = tag switch
            {
                CallArgTag.Int => frame.IntRegisters[call.B + i],
                CallArgTag.Str => frame.StrRegisters[call.C + i],
                CallArgTag.ByRef => "ref",
                _ => null,
            };
        }

        return (name, arguments);
    }

    [Fact]
    public void WithoutADeclaration_TheSameSourceDoesNotCompile()
    {
        const string Erb = "@MAIN\nSCREEN_FADE 1, 2\nRETURN\n";

        Assert.Contains(Compile("", Erb).Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        CompileClean(Erb);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void StatementArguments_ReachTheCall(BytecodeOptimizationProfile profile)
    {
        var options = new CompilerOptions { OptimizationProfile = profile };

        (string name, object?[] args) = FirstCall("@MAIN\nA = 4\nSCREEN_FADE A * 2, (1 + 2), 3 ; fade\nRETURN\n", options);
        Assert.Equal("SCREEN_FADE", name);
        Assert.Equal(new object?[] { 8L, 3L, 3L }, args);

        Assert.Equal(new object?[] { 1L, 2L }, FirstCall("@MAIN\nSCREEN_FADE 1, 2,\nRETURN\n", options).Arguments);

        (name, args) = FirstCall("@MAIN\nMANY 1,2,3,4,5,6,7,\"eight\", FLAG\nRETURN\n", options);
        Assert.Equal(new object?[] { 1L, 2L, 3L, 4L, 5L, 6L, 7L, "eight", "ref" }, args);

        Assert.Equal(new object?[] { "a" }, FirstCall("@MAIN\nTAIL \"a\"\nRETURN\n", options).Arguments);
        Assert.Equal(new object?[] { "a", 1L, 2L, 3L }, FirstCall("@MAIN\nTAIL \"a\", 1, 2, 3\nRETURN\n", options).Arguments);
        Assert.Equal(new object?[] { "ref", "ref" }, FirstCall("@MAIN\n#DIM N, 3\nFILL N, RESULTS\nRETURN\n", options).Arguments);
    }

    [Theory]
    [InlineData("SHOUT  two {1 + 1} %\"x\"%, (y) ; kept", " two 2 x, (y) ; kept")]
    [InlineData("SHOUT", "")]
    public void FormOnly_TakesTheRestOfTheLineAsPrintformDoes(string line, string expected)
    {
        Assert.Equal(new object?[] { expected }, FirstCall($"@MAIN\n{line}\nRETURN\n").Arguments);
    }

    [Fact]
    public void FormAfterOtherArguments_StartsAfterTheirComma()
    {
        Assert.Equal(new object?[] { "a,b", "hi {x}, 3" }, FirstCall("@MAIN\nSAY \"a,b\", hi \\{x\\}, {3}\nRETURN\n").Arguments);
        Assert.Equal(new object?[] { "who" }, FirstCall("@MAIN\nSAY \"who\" ; no text\nRETURN\n").Arguments);
        Assert.Equal(new object?[] { "who" }, FirstCall("@MAIN\nSAY \"who\",\nRETURN\n").Arguments);
    }

    [Fact]
    public void FormTextWithEqualsSigns_IsNotAnAssignment()
    {
        Assert.Equal(new object?[] { "== a = b ==" }, FirstCall("@MAIN\nSHOUT == a = b ==\nRETURN\n").Arguments);
        Assert.Equal(new object?[] { "a", "x = 1" }, FirstCall("@MAIN\nSAY \"a\", x = 1\nRETURN\n").Arguments);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void Statement_HasTheLayoutOfCall(BytecodeOptimizationProfile profile)
    {
        var options = new CompilerOptions { OptimizationProfile = profile };
        Instruction Emitted(string line, OpCode op) => Assert.Single(
            CompileClean($"@MAIN\n#DIM A\nA = 1\n{line}\nPRINTVL A\nRETURN\n@OTHER, ARG, ARG:1\nPRINTVL ARG + ARG:1\nRETURN\n", options: options).Module.Instructions,
            i => i.Op == op);

        Instruction call = Emitted("CALL OTHER, 1, 2", OpCode.Call);
        Instruction extension = Emitted("SCREEN_FADE 1, 2", OpCode.CallExtension);

        Assert.Equal(call with { Op = OpCode.CallExtension, Immediate = extension.Immediate }, extension);
    }

    [Theory]
    [InlineData("X = SCREEN_ALPHA()", "SCREEN_ALPHA")]
    [InlineData("SCREEN_ALPHA()", "SCREEN_ALPHA")]
    [InlineData("SCREEN_ALPHA", "SCREEN_ALPHA")]
    [InlineData("RESULTS = %TRANSLATE(\"a\")%", "TRANSLATE")]
    [InlineData("PRINTFORML {SCREEN_ALPHA() + 1}", "SCREEN_ALPHA")]
    [InlineData("IF SCREEN_ALPHA() > 0\nENDIF", "SCREEN_ALPHA")]
    [InlineData("SIF 1\nUNUSED", "UNUSED")]
    [InlineData("IF 1\nUNUSED\nENDIF", "UNUSED")]
    [InlineData("SELECTCASE 1\nCASE 1\nUNUSED\nENDSELECT", "UNUSED")]
    [InlineData("FOR LOCAL, 0, 3\nUNUSED\nNEXT", "UNUSED")]
    public void EveryPlaceOfUse_CompilesAndStopsAtTheUnboundInstruction(string body, string name)
    {
        foreach (BytecodeOptimizationProfile profile in Enum.GetValues<BytecodeOptimizationProfile>())
        {
            CompilationResult compiled = CompileClean($"@MAIN\n{body}\nRETURN\n", options: new CompilerOptions { OptimizationProfile = profile });

            (EmueraEngine engine, EngineStepStatus status) = Run(compiled);

            Assert.Equal(EngineStepStatus.Faulted, status);
            Assert.Contains(name, engine.FaultException!.Message);
            Assert.Contains(compiled.Module.ExtensionImports, i => i.Signature.Name == name && i.IsUsed);
        }
    }

    [Fact]
    public void Imports_ListEveryDeclarationByNameAndMarkDirectUse()
    {
        const string Erb = """
            #DIM CONST ASKED = 1
            @MAIN
            SCREEN_FADE 1, 2
            SIF HPR_HASINSTR("TRANSLATE")
              PRINTL never
            RETURN
            """;

        ImmutableArray<ExtensionImport> imports = CompileClean(Erb).Module.ExtensionImports;

        Assert.Equal(
            ["FILL", "MANY", "SAY", "SCREEN_ALPHA", "SCREEN_FADE", "SHOUT", "TAIL", "TRANSLATE", "UNUSED"],
            imports.Select(i => i.Signature.Name));
        Assert.Equal(["SCREEN_FADE", "TRANSLATE"], imports.Where(i => i.IsUsed).Select(i => i.Signature.Name));
        Assert.Equal(["SAY", "SHOUT"], imports.Where(i => i.IsForm).Select(i => i.Signature.Name));
    }

    [Fact]
    public void TwoCompilations_GiveTheSameBytesAndImports()
    {
        const string Erb = "@MAIN\nSCREEN_FADE 1, 2\nSHOUT {SCREEN_ALPHA()}\nRETURN\n";

        BytecodeModule first = CompileClean(Erb).Module;
        BytecodeModule second = CompileClean(Erb).Module;

        Assert.Equal(BytecodeSerializer.Serialize(first), BytecodeSerializer.Serialize(second));
        Assert.Equal(first.ExtensionImports.AsEnumerable(), second.ExtensionImports.AsEnumerable());
    }

    [Theory]
    [InlineData("#HPR_INSTR (INT a)", "ERA1910", 12)]
    [InlineData("#HPR_INSTR FOO", "ERA1911", 15)]
    [InlineData("#HPR_INSTR FOO(INT a ; )", "ERA1912", 22)]
    [InlineData("#HPR_INSTR FOO(INT a) b", "ERA1914", 23)]
    [InlineData("#HPR_INSTR FOO(NUM a)", "ERA1913", 16)]
    [InlineData("#HPR_FUNC FOO(FORM a)", "ERA1913", 15)]
    [InlineData("#HPR_INSTR FOO(INT a?, INT b)", "ERA1913", 24)]
    [InlineData("#HPR_INSTR FOO(INT a,)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(INT)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(INT 1a)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(INT a b)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(REF... a)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(INT... a?)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(INT... a, INT b)", "ERA1913", null)]
    [InlineData("#HPR_INSTR FOO(FORM a, INT b)", "ERA1913", null)]
    [InlineData("#HPR_INSTR HPR_FOO()", "ERA1915", 12)]
    [InlineData("#HPR_INSTR PRINTL()", "ERA1917", 12)]
    [InlineData("#HPR_INSTR STRLENS()", "ERA1917", 12)]
    [InlineData("#HPR_INSTR FLAG()", "ERA1917", 12)]
    [InlineData("#HPR_INSTR FOO()\n#HPR_FUNC FOO()", "ERA1916", 11)]
    [InlineData("#HPR_INSTR FOO(STR a)\n#HPR_INSTR FOO(FORM a)", "ERA1916", 12)]
    [InlineData("#DEFINE FOO 1\n#HPR_INSTR FOO()", "ERA1918", 12)]
    [InlineData("#HPR_INSTR FOO()\n#DIM FOO", "ERA1919", null)]
    [InlineData("#DEFINE HPR_X 1", "ERA1915", null)]
    [InlineData("#DIM HPR_X", "ERA1915", null)]
    public void WrongDeclaration_IsReportedWhereItIsWrong(string erh, string code, int? column)
    {
        Diagnostic error = Assert.Single(Compile(erh, "@MAIN\nRETURN\n").Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        Assert.Equal(code, error.Code);
        if (column is int expected)
        {
            Assert.Equal(expected, error.Span.StartColumn);
        }

        AssertLocalized(error);
    }

    [Fact]
    public void TheSameDeclarationTwice_IsAccepted()
    {
        CompilationResult result = CompileClean("@MAIN\nRETURN\n", "#HPR_INSTR FOO(INT a)\n#HPR_INSTR foo(INT other)");

        Assert.Single(result.Module.ExtensionImports);
    }

    [Theory]
    [InlineData("@FOO\nRETURN", "ERA1920")]
    [InlineData("@MAIN\n#DIM FOO\nRETURN", "ERA1919")]
    [InlineData("@MAIN\nVARI FOO\nRETURN", "ERA1919")]
    [InlineData("@HPR_X\nRETURN", "ERA1915")]
    [InlineData("@MAIN\n#DIM HPR_X\nRETURN", "ERA1915")]
    [InlineData("#HPR_INSTR BAR()\n@MAIN\nRETURN", "ERA1921")]
    [InlineData("@MAIN\n#HPR_EXPORT now\nRETURN", "ERA1927")]
    public void ClashWithTheScripts_IsReported(string erb, string code)
    {
        CompilationResult result = Compile("#HPR_INSTR FOO()", erb + "\n", new CompilerOptions { UseScopedVariableInstruction = true });

        Diagnostic error = result.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(code, error.Code);
        AssertLocalized(error);
    }

    [Theory]
    [InlineData("SCREEN_FADE 1", "ERA1922")]
    [InlineData("SCREEN_FADE 1, 2, 3, 4", "ERA1922")]
    [InlineData("X = SCREEN_ALPHA(1)", "ERA1922")]
    [InlineData("SCREEN_FADE \"red\", 2", "ERA1923")]
    [InlineData("SAY 1, text", "ERA1923")]
    [InlineData("FILL RESULTS, RESULTS", "ERA1923")]
    [InlineData("TAIL \"a\", \"b\"", "ERA1923")]
    [InlineData("FILL 1, RESULTS", "ERA1924")]
    [InlineData("FILL DA, RESULTS", "ERA1924")]
    [InlineData("FILL CDFLAG, RESULTS", "ERA1924")]
    [InlineData("SCREEN_FADE , 2", "ERA1925")]
    [InlineData("TAIL \"a\", 1,, 2", "ERA1925")]
    [InlineData("X = SCREEN_FADE(1, 2)", "ERA1926")]
    [InlineData("SCREEN_FADE(1, 2)", "ERA1506")]
    public void WrongUse_IsACompileError(string line, string code)
    {
        // An expression follows the game's ReduceArgumentOnLoad, like any other function call.
        CompilationResult result = Compile(Declarations, $"@MAIN\n{line}\nRETURN\n", new CompilerOptions
        {
            ReduceArgumentOnLoad = line.StartsWith("X =", StringComparison.Ordinal) ? ReduceArgumentOnLoadFlag.YES : ReduceArgumentOnLoadFlag.NO,
        });

        Diagnostic error = result.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(code, error.Code);
        if (code.StartsWith("ERA192", StringComparison.Ordinal))
        {
            Assert.Contains("#HPR_", error.Message);
        }

        AssertLocalized(error);
    }

    /// <summary>
    /// Stands in for the linker: every extension call goes to the script function named after the instruction.
    /// </summary>
    private static CompilationResult CompileBound(string erb, string erh, CompilerOptions? options = null)
    {
        CompilationResult compiled = CompileClean(erb, erh, options);
        Instruction[] code = ImmutableCollectionsMarshal.AsArray(compiled.Module.Instructions)!;
        for (int i = 0; i < code.Length; i++)
        {
            if (code[i].Op == OpCode.CallExtension)
            {
                string handler = compiled.Module.ExtensionImports[code[i].Immediate].Signature.Name + "_IMPL";
                code[i] = code[i] with { Op = OpCode.Call, Immediate = compiled.Module.Functions.First(f => f.Name == handler).FunctionId };
            }
        }

        return compiled;
    }

    private static void Answer(EmueraEngine engine, long value)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: value));
        engine.Step(10_000);
    }

    private const string WaitingHandler = """
        @F
        #FUNCTION
        ASK
        RETURNF RESULT * 2

        @ASK_IMPL
        #HPR_EXPORT
        INPUT
        RETURN RESULT + 1
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHandlerThatWaits_InsideAnExpressionFunction_SuspendsTheGame(bool release)
    {
        CompilerOptions options = release
            ? new CompilerOptions { OptimizationProfile = BytecodeOptimizationProfile.Release, IgnoreUncalledFunction = true, CompactInstructions = true }
            : new CompilerOptions();
        CompilationResult compiled = CompileBound(
            "@MAIN\n#HPR_EXPORT\nX = 1000 + F()\nPRINTFORML X={X} RESULT={RESULT}\nRETURN\n" + WaitingHandler, "#HPR_INSTR ASK()", options);

        (EmueraEngine engine, EngineStepStatus status) = Run(compiled);
        Assert.Equal(EngineStepStatus.WaitingInput, status);
        byte[] saved = engine.ExportSaveState();
        (EmueraEngine restored, _) = Run(compiled);
        SaveStateRestoreResult restore = restored.ImportSaveState(saved);
        Assert.True(restore.Succeeded, restore.ErrorMessage);

        foreach (EmueraEngine each in new[] { engine, restored })
        {
            Answer(each, 20);
            // The handler's RETURN writes RESULT, F reads it, and MAIN sees it too.
            Assert.Contains("X=1042 RESULT=21", Output(each));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResultIsReadAgainAfterAnExpressionFunctionRanAnInstruction(bool release)
    {
        CompilerOptions options = release
            ? new CompilerOptions { OptimizationProfile = BytecodeOptimizationProfile.Release, CompactInstructions = true }
            : new CompilerOptions();
        CompilationResult compiled = CompileBound(
            """
            @MAIN
            #HPR_EXPORT
            RESULT = 100
            X = RESULT + F() + RESULT
            PRINTFORML X={X}
            RETURN
            @F
            #FUNCTION
            FIVE
            RETURNF 1
            @FIVE_IMPL
            #HPR_EXPORT
            RETURN 5
            """,
            "#HPR_INSTR FIVE()",
            options);

        Assert.Contains("X=106", Output(Run(compiled).Engine));
    }

    [Theory]
    [InlineData("PRINTFORML %STRFORM(\"{F()}\")%")]
    [InlineData("PRINTFORML {GETMETH(\"F\")}")]
    public void AWaitInAValueThatIsNeededAtOnce_IsAnError(string statement)
    {
        CompilationResult compiled = CompileBound(
            "@MAIN\n#HPR_EXPORT\nIF 0\nX = F()\nENDIF\n" + statement + "\nRETURN\n" + WaitingHandler, "#HPR_INSTR ASK()");

        (EmueraEngine engine, EngineStepStatus status) = Run(compiled);

        Assert.Equal(EngineStepStatus.Faulted, status);
        Assert.Contains("'@F'", engine.FaultException!.Message);
        Assert.Null(engine.PendingInputRequest);
    }

    [Fact]
    public void AWaitInTheDebugConsole_IsAnError_AndTheGameKeepsItsOwnWait()
    {
        CompilationResult compiled = CompileBound(
            "@MAIN\n#HPR_EXPORT\nINPUT\nPRINTFORML GOT={RESULT}\nRETURN\n@KEEP\n#HPR_EXPORT\nX = F()\n" + WaitingHandler, "#HPR_INSTR ASK()");
        (EmueraEngine engine, _) = Run(compiled);
        InputRequest asked = engine.PendingInputRequest!;

        bool evaluated = engine.TryEvaluateDebugExpression("F()", out string answer);

        Assert.False(evaluated);
        Assert.Contains("'@F'", answer);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(asked, engine.PendingInputRequest);
        Answer(engine, 7);
        Assert.Contains("GOT=7", Output(engine));
    }

    [Theory]
    [InlineData("SAY @\"n{A % 3}\", hello", "n1", "hello")]
    [InlineData("SAY @\"n{A % 3}\", LOCALS", "n1", "LOCALS")]
    [InlineData("SAY \\@ A > 1 ? yes, sir # no \\@, hello", "yes, sir", "hello")]
    [InlineData("SAY \"a;b\", x, y ; z", "a;b", "x, y ; z")]
    [InlineData("SAY MIN(1, 2) == 1 ? \"a\" # \"b\", t", "a", "t")]
    public void FormText_BeginsWhereTheNextArgumentWouldBegin(string statement, string who, string text)
    {
        (_, object?[] arguments) = FirstCall($"@MAIN\nA = 7\nLOCALS = no\n{statement}\nRETURN\n");

        Assert.Equal(new object?[] { who, text }, arguments);
    }

    [Fact]
    public void AMacroThatExpandsToTwoArguments_CountsAsTwo()
    {
        (_, object?[] arguments) = FirstCall(
            "@MAIN\nPAIR TWO, rest, of the line\nRETURN\n",
            erh: "#DEFINE TWO 1, 2\n#HPR_INSTR PAIR(INT a, INT b, FORM text)");

        Assert.Equal(new object?[] { 1L, 2L, "rest, of the line" }, arguments);
    }

    [Theory]
    [InlineData("CALLF EF(6)")]
    [InlineData("TRYCALLF EF(6)")]
    public void CallF_KnowsDeclaredFunctions(string statement)
    {
        (string name, object?[] arguments) = FirstCall($"@MAIN\n{statement}\nRETURN\n", erh: "#HPR_FUNC EF(INT a)");

        Assert.Equal("EF", name);
        Assert.Equal(new object?[] { 6L }, arguments);
    }

    [Theory]
    [InlineData("EA(1)", "ERA1506")]
    [InlineData("EA\u30001", "ERA1505")]
    public void AWrongSeparator_IsReportedAtItsColumn(string statement, string code)
    {
        CompilationResult result = Compile(
            "#HPR_INSTR EA(INT a)", $"@MAIN\n  {statement}\nRETURN\n", new CompilerOptions { SystemAllowFullSpace = false });

        Diagnostic error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal((code, 2, 5), (error.Code, error.Span.StartLine, error.Span.StartColumn));
        AssertLocalized(error);
    }

    [Fact]
    public void ExtensionNames_DoNotDependOnCase()
    {
        var caseSensitive = new CompilerOptions { IgnoreCase = false };

        CompilationResult same = CompileClean("@MAIN\nea 1\nEa 2\nRETURN\n", "#HPR_INSTR EA(INT a)\n#HPR_INSTR ea(INT a)", caseSensitive);

        Assert.True(Assert.Single(same.Module.ExtensionImports).IsUsed);
    }

    [Theory]
    [InlineData("#HPR_INSTR EA(INT a)\n#HPR_INSTR ea(STR a)", "ERA1916")]
    [InlineData("#HPR_INSTR print()", "ERA1917")]
    [InlineData("#HPR_INSTR local()", "ERA1917")]
    [InlineData("#HPR_INSTR EA()\n#DIM ea", "ERA1919")]
    [InlineData("#DEFINE ea 1\n#HPR_INSTR EA()", "ERA1918")]
    public void ExtensionNames_ClashWithoutRegardToCase(string erh, string code)
    {
        CompilationResult result = Compile(erh, "@MAIN\nRETURN\n", new CompilerOptions { IgnoreCase = false });

        Assert.Equal(code, Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error).Code);
    }

    [Fact]
    public void AVariableWithTheNameOfAnInstruction_IsReportedAtTheVariable()
    {
        CompilationResult result = Compile("#HPR_INSTR FOO()\n\n#DIM FOO", "@MAIN\nRETURN\n");

        Diagnostic error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(("ERA1919", 3), (error.Code, error.Span.StartLine));
    }

    [Theory]
    [InlineData("PRINTFORML \"%F()%\"", "#FUNCTIONS\nRETURNF \"1\"")]
    [InlineData("PRINTFORML say \"{F() % 2}, {F()}", "#FUNCTION\nRETURNF 1")]
    [InlineData("LOCALS = %@\"<%F()%>\"%\nPRINTFORML %LOCALS%", "#FUNCTIONS\nRETURNF \"1\"")]
    [InlineData("PRINTFORML \"\\@ 1 ? %F()% # no \\@\"", "#FUNCTIONS\nRETURNF \"1\"")]
    public void AFunctionNamedOnlyInQuotedFormText_KeepsItsBody(string statement, string function)
    {
        CompilationResult compiled = CompileClean(
            $"@MAIN\n#HPR_EXPORT\n{statement}\nRETURN\n@F\n{function}\n", "", new CompilerOptions { IgnoreUncalledFunction = true });

        (EmueraEngine engine, EngineStepStatus status) = Run(compiled);

        Assert.True(status != EngineStepStatus.Faulted, engine.FaultException?.Message);
        Assert.Contains("1", Output(engine));
    }

    [Theory]
    [InlineData("#DIMS CONST ASKED = \"EA\"", "ASKED")]
    [InlineData("#DIMS CONST ASKED = \"x\", \"EA\"", "ASKED:1")]
    [InlineData("#DEFINE ASKED \"EA\"", "ASKED")]
    [InlineData("", "\"E\" + \"A\"")]
    public void AskingForAConstantName_CountsAsUse(string erh, string argument)
    {
        CompilationResult result = CompileClean($"@MAIN\nA = HPR_HASINSTR({argument})\nRETURN\n", "#HPR_INSTR EA()\n" + erh);

        Assert.True(Assert.Single(result.Module.ExtensionImports).IsUsed);
    }

    [Theory]
    [InlineData("#DIM CONST X = SCREEN_ALPHA()")]
    [InlineData("#DIM CONST X = HPR_ENV_PLUGINS")]
    [InlineData("#DIM CONST X = HPR_ENV_NETWORK")]
    [InlineData("#DIMS CONST X = HPR_ENV_HOST")]
    [InlineData("#DIM CONST X = HPR_HASINSTR(\"PRINTL\")")]
    public void RunTimeValues_AreNotConstants(string erh)
    {
        Assert.Contains(Compile(Declarations + "\n" + erh, "@MAIN\nRETURN\n").Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Environment_IsReadWhenTheGameRuns()
    {
        CompilationResult compiled = CompileClean(
            "@MAIN\nPRINTFORML [%HPR_ENV_HOST%] {HPR_ENV_PLUGINS}{HPR_ENV_NETWORK} {HPR_HASINSTR(\"PRINTL\")}{HPR_HASINSTR(\"strlens\")}{HPR_HASINSTR(\"SCREEN_ALPHA\")}{HPR_HASINSTR(\"NOPE\")}\nRETURN\n");

        Assert.Contains("[] 00 1100", Output(Run(compiled).Engine));
        Assert.Contains("[server] 10 1100", Output(Run(compiled, new HyperaEnvironment("server", PluginsAllowed: true)).Engine));

        (EmueraEngine engine, _) = Run(compiled);
        engine.IsExtensionBound = name => name == "SCREEN_ALPHA";
        engine.PushEntryFrame(compiled.Module.Functions[0]);
        engine.Step(10_000);
        Assert.Contains("[] 00 1110", Output(engine));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunTimeStringsAndSideConsole_FindTheDeclarationsWithoutSource(bool keepSymbols)
    {
        CompilationResult compiled = CompileClean("@MAIN\nLOCALS = \\{SCREEN_ALPHA()\\}\nPRINTFORMS LOCALS\nRETURN\n");
        var engine = new EmueraEngine(compiled.Module, new CompilerMemoryVfs());
        new RuntimeDynamicCompiler(compiled.Module, keepSymbols ? compiled.Symbols : null).AttachTo(engine);

        engine.PushEntryFrame(compiled.Module.Functions[0]);

        Assert.Equal(EngineStepStatus.Faulted, engine.Step(10_000));
        Assert.Contains("SCREEN_ALPHA", engine.FaultException!.Message);

        foreach (string code in (string[])["SCREEN_ALPHA()", "X = SCREEN_ALPHA()", "SCREEN_FADE 1, 2", "SHOUT hi", "IF 1\nUNUSED\nENDIF"])
        {
            SideConsoleExecutionResult result = engine.ExecuteSideConsole(code);
            Assert.False(result.Success);
            Assert.DoesNotContain("ERA", result.ErrorMessage);
            string name = code.Contains("ALPHA") ? "SCREEN_ALPHA" : code.Contains("FADE") ? "SCREEN_FADE" : code.Contains("SHOUT") ? "SHOUT" : "UNUSED";
            Assert.Contains(name, result.ErrorMessage);
        }

        Assert.Contains("ERA1922", engine.ExecuteSideConsole("SCREEN_FADE 1").ErrorMessage);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void ExportedFunctions_AreCompiledWithWhatTheyCall(BytecodeOptimizationProfile profile)
    {
        var options = new CompilerOptions { IgnoreUncalledFunction = true, OptimizationProfile = profile };
        const string Erb = "@MAIN\nRETURN\n@API\n#HPR_EXPORT\nCALL HELPER\nRETURN\n@HELPER\nPRINTL helped\nRETURN\n@DEAD\nPRINTL dead\nRETURN\n";

        CompilationResult compiled = CompileClean(Erb, options: options);
        FunctionDescriptor Function(string name) => compiled.Module.Functions.First(f => f.Name == name);

        Assert.Equal(FunctionAttributes.Exported, Function("API").Attributes);
        Assert.Equal(FunctionAttributes.None, Function("HELPER").Attributes);
        Assert.Equal(FunctionAttributes.BodyOmitted, Function("DEAD").Attributes);
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Code == "ERA1707" && d.Message.Contains("@API", StringComparison.Ordinal));
        var engine = new EmueraEngine(compiled.Module, new CompilerMemoryVfs());
        engine.PushEntryFrame(Function("API"));
        engine.Step(10_000);
        Assert.Contains("helped", Output(engine));
    }

    [Fact]
    public void ExportedFunction_KeepsItsArgumentsInRelease()
    {
        const string Erb = "@SYSTEM_TITLE\nRETURN\n@API, ARG\n#HPR_EXPORT\nRETURN\n";

        BytecodeModule module = CompileClean(Erb, options: new CompilerOptions { OptimizationProfile = BytecodeOptimizationProfile.Release }).Module;

        Assert.Contains(module.StaticVariables, v => v.Name == "ARG@API");
    }

    [Theory]
    [InlineData("CALLFORM DEAD")]
    [InlineData("TRYCALLFORM DEAD")]
    [InlineData("PRINTFORML {F()}")]
    public void LookingUpAnOmittedBodyByName_FailsInsteadOfRunningTheNextFunction(string body)
    {
        // DEAD and F have no code, so their entry point is that of NEXT_ONE.
        var options = new CompilerOptions { IgnoreUncalledFunction = true };
        CompilationResult compiled = CompileClean(
            "@SYSTEM_TITLE\nCALL NEXT_ONE\nRETURN\n@DEAD\nRETURN\n@F\n#FUNCTION\nRETURNF 1\n@NEXT_ONE\nPRINTL wrong\nRETURN\n",
            options: options);
        var engine = new EmueraEngine(compiled.Module, new CompilerMemoryVfs());
        new RuntimeDynamicCompiler(compiled.Module).AttachTo(engine);

        SideConsoleExecutionResult result = engine.ExecuteSideConsole(body);

        Assert.False(result.Success);
        Assert.Contains("#HPR_EXPORT", result.ErrorMessage);
        Assert.DoesNotContain("wrong", Output(engine));
    }

    [Fact]
    public void RequiredFeatures_FollowFromTheFeatureTable()
    {
        const string Erb = "@MAIN\nX = ABS(1)\nSCREEN_FADE 1, 2\nRETURN\n";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/GAME.ERB", Erb).AddFile("ERB/DECL.ERH", Declarations);
        FeatureTable fake = FeatureTable.Current with
        {
            OpCodes = new Dictionary<OpCode, string> { [OpCode.CallExtension] = "test.feature" }.ToFrozenDictionary(),
        };
        var options = new CompilerOptions();
        var compiler = new ErbProjectCompiler(options, CompilerExternalContext.Empty with { Features = fake });

        Assert.Equal(new[] { "test.feature" }, compiler.CompileProject(vfs).Module.RequiredFeatures.AsEnumerable());
        Assert.Empty(CompileClean(Erb).Module.RequiredFeatures);
    }

    private static void AssertLocalized(Diagnostic diagnostic)
    {
        foreach (string culture in (string[])["en", "ja", "zh-CN"])
        {
            string message = diagnostic.FormatMessage(HyperaLocalizer.Default, culture);
            Assert.DoesNotContain("{0}", message);
            Assert.DoesNotContain("{1}", message);
            if (culture != "en")
            {
                Assert.NotEqual(diagnostic.Message, message);
            }
        }
    }
}
