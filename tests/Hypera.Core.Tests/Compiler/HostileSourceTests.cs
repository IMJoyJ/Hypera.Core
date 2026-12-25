using System.Text;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Localization;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class HostileSourceTests
{
    private const int ChainParts = 20_000;

    [Theory]
    [InlineData("paren", 100)]
    [InlineData("call", 66)]
    [InlineData("usercall", 66)]
    [InlineData("subscript", 66)]
    [InlineData("unary", 200)]
    [InlineData("ternary", 200)]
    [InlineData("form", 66)]
    [InlineData("callForm", 66)]
    [InlineData("formBraces", 33)]
    [InlineData("yenAt", 33)]
    [InlineData("default", 100)]
    [InlineData("define", 100)]
    [InlineData("constant", 100)]
    [InlineData("select", 1024)]
    public void Nesting_CompilesAtTheLimit_AndIsAnErrorBeyondIt(string construct, int limit)
    {
        OnSmallStack(() =>
        {
            Assert.Empty(Problems(Constructs[construct](limit)));

            foreach (int depth in new[] { limit + 1, 20_000 })
            {
                Diagnostic first = Problems(Constructs[construct](depth))[0];
                Assert.Contains(first.Code, new[] { "ERA1125", "ERA1129" });
                Assert.True(first.Span.StartLine > 0);
            }
        });
    }

    [Theory]
    [InlineData("parenLeft")]
    [InlineData("parenRight")]
    [InlineData("subscriptCall")]
    [InlineData("ternaryParen")]
    [InlineData("condition")]
    [InlineData("mixed")]
    [InlineData("width")]
    [InlineData("textCall")]
    [InlineData("caseParen")]
    [InlineData("argument")]
    public void Nesting_OfSeveralConstructsTogether_IsAnErrorWhenDeep(string construct)
    {
        OnSmallStack(() =>
        {
            int deepest = 1;
            while (Problems(Constructs[construct](deepest + 1)).Count == 0)
            {
                deepest++;
            }

            Assert.True(deepest >= 12, $"{construct}: {deepest}");
            Assert.Contains(Problems(Constructs[construct](deepest + 1))[0].Code, new[] { "ERA1125", "ERA1126" });
            Assert.Contains(Problems(Constructs[construct](20_000))[0].Code, new[] { "ERA1124", "ERA1125", "ERA1126" });
        });
    }

    [Fact]
    public void ConstantPatternThatBacktracksForEver_DoesNotStopTheCompiler()
    {
        string subject = new string('a', 60) + "!";
        string header = string.Concat(Enumerable.Range(0, 200)
            .Select(i => $"#DIMS CONST K{i} = REPLACE(\"{subject}\", \"^(a|aa)+$\", \"x\")\n"));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        List<Diagnostic> problems = Problems((header, "@SYSTEM_TITLE\nQUIT\n"));

        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 30);
        Assert.Contains(problems, d => d.Message.Contains("take too long", StringComparison.Ordinal));
    }

    [Fact]
    public void RefBeforeTheFirstFunctionOfAPlugin_IsAnError()
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "#DIMS REF P3, ,\n@F\nP3:3 += 58\n");

        CompilationResult result = CompilerTestHarness.Compile(vfs, throwOnError: false);

        Assert.Equal("ERA1509", result.Diagnostics[0].Code);
    }

    [Theory]
    [InlineData("if")]
    [InlineData("preprocessorIf")]
    [InlineData("html")]
    public void Nesting_WithoutRecursion_HasNoLimit(string construct) =>
        OnSmallStack(() => Assert.Empty(Problems(Constructs[construct](20_000))));

    [Fact]
    public void FlatChains_CompileAndRun()
    {
        OnSmallStack(() =>
        {
            Assert.Equal(ChainParts, Run("A = 1\nR = " + Join("+", _ => "A")));
            Assert.Equal(2 - ChainParts, Run("A = 1\nR = " + Join("-", _ => "A")));
            Assert.Equal(1, Run("A = 1\nR = " + Join("&&", _ => "A")));
            Assert.Equal(0, Run("R = " + Join("||", _ => "A")));
            Assert.Equal(1, Run("A = 1\nIF " + Join("&&", _ => "A == 1") + "\nR = 1\nENDIF"));
            Assert.Equal(ChainParts - 1, Run(
                $"A = {ChainParts}\nIF A == 0\n" + Join("", i => $"ELSEIF A == {i + 1}\nR = {i}\n") + "ENDIF"));
            Assert.Equal(1, Run($"A = {ChainParts - 1}\nSELECTCASE A\nCASE " + Join(",", i => $"{i}") + "\nR = 1\nENDSELECT"));
            Assert.Equal(1, Run("SS = a5\nSELECTCASE SS\nCASE " + Join(",", i => $"\"a{i}\"") + "\nR = 1\nENDSELECT"));
            Assert.Equal(ChainParts - 1, Run(
                $"A = {ChainParts}\nR = " + Join(" ", i => $"A == {i + 1} ? {i} #") + " 7"));
            Assert.Equal(ChainParts, Run("SS = x\nSSS '= " + Join("+", _ => "SS") + "\nR = STRLENS(SSS)"));
            Assert.Equal(ChainParts, Run("SS = x\nSSS = " + Join("", _ => "%SS%") + "\nR = STRLENS(SSS)"));
        });
    }

    [Fact]
    public void GotoRing_Compiles() => OnSmallStack(() => Assert.Empty(Problems(
        Title(Join("", i => $"$L{i}\nGOTO L{(i + 1) % ChainParts}\n")))));

    [Fact]
    public void StrayParenthesisAfterFunctionName_IsReportedOnce() =>
        Assert.Single(Problems(Title("", rest: "@F, 1)\n")), d => d.Code == "ERA1109");

    [Fact]
    public void MacroAndRepetitionOnOneLine_AreAnError()
    {
        string ones = Repeat("+1", 300_000);
        List<Diagnostic> problems = Problems(("#DEFINE MAC 1" + ones + "\n", "@SYSTEM_TITLE\nR = MAC" + ones + "\n"));

        Assert.Equal("ERA1124", problems[0].Code);
    }

    [Fact]
    public void MacroBombSpreadOverManyLines_IsAnError()
    {
        string lines = Repeat("A = BIG\n", 2_000);

        Assert.Contains(Problems(("#DEFINE BIG 1" + Repeat("+1", 50_000) + "\n", "@SYSTEM_TITLE\n" + lines)), d => d.Code == "ERA1127");
    }

    [Fact]
    public void MacroThatAGameFileCannotHold_IsAnErrorAtItsDefinition()
    {
        const string source = "@SYSTEM_TITLE\nQUIT\n";
        string longest = "#DEFINE BIG \"" + Repeat("a", (64 * 1024) - 2) + "\"\n";

        Assert.Empty(Problems((longest, source)));
        Diagnostic problem = Problems((longest.Replace("a\"", "aa\""), source))[0];

        Assert.Equal("ERA1131", problem.Code);
        Assert.Equal(2, problem.Span.StartLine); // after the line that Problems puts first
    }

    [Fact]
    public void OrdinaryMacroUse_HasNoTotalLimit() => Assert.Empty(Problems((
        "#DEFINE SUM 1" + Repeat("+A", 100) + "\n",
        "@SYSTEM_TITLE\n" + Repeat("R = SUM\n", 25_000))));

    [Fact]
    public void MacrosThatMultiplyInADeclaration_AreAnError()
    {
        string header = "#DEFINE BIG " + Repeat("SELF ", 100) + "\n#DEFINE SELF " + Repeat("+1", 20_000) + "\n#DIM CONST K = BIG\n";

        Assert.Equal("ERA1124", Problems((header, "@SYSTEM_TITLE\nQUIT\n"))[0].Code);
    }

    [Fact]
    public void LimitErrors_AreLocalized()
    {
        (string Header, string Source)[] scripts =
        [
            ("", "@SYSTEM_TITLE\nR = 1" + Repeat("+1", 300_000) + "+A" + Repeat("+A", 300_000) + "\n"),
            Constructs["paren"](1_000),
            Constructs["mixed"](25),
            ("#DEFINE BIG 1" + Repeat("+1", 30_000) + "\n", "@SYSTEM_TITLE\n" + Repeat("A = BIG\n", 2_000)),
            ("#DEFINE BIG 1" + Repeat("+1", 50_000) + "\n", "@SYSTEM_TITLE\n"),
            Title("CALL F" + Repeat(", 1", 70_000), rest: "@F\n"),
            Constructs["select"](1_100),
            Title(Repeat("REPEAT 1\n", 1_100)),
        ];
        using var localizer = new HyperaLocalizer();
        var seen = new HashSet<string>();
        foreach ((string Header, string Source) script in scripts)
        {
            Diagnostic problem = Problems(script).First(d => string.CompareOrdinal(d.Code, "ERA1124") >= 0 && string.CompareOrdinal(d.Code, "ERA1131") <= 0);
            seen.Add(problem.Code);
            foreach (string locale in new[] { "en", "ja", "zh-CN" })
            {
                Assert.DoesNotContain("{0}", problem.FormatMessage(localizer, locale));
            }

            Assert.NotEqual(problem.FormatMessage(localizer, "en"), problem.FormatMessage(localizer, "ja"));
            Assert.NotEqual(problem.FormatMessage(localizer, "en"), problem.FormatMessage(localizer, "zh-CN"));
        }

        Assert.Equal(["ERA1124", "ERA1125", "ERA1126", "ERA1127", "ERA1128", "ERA1129", "ERA1130", "ERA1131"], seen.Order());
    }

    [Theory]
    [InlineData("FOR A, 0, 1", "NEXT")]
    [InlineData("REPEAT 1", "REND")]
    [InlineData("NOSKIP", "ENDNOSKIP")]
    public void Blocks_ThatHoldRegisters_HaveADepthLimit(string open, string close)
    {
        Assert.Empty(Problems(Title(Repeat(open + "\n", 1_024) + Repeat(close + "\n", 1_024))));
        Assert.Equal("ERA1130", Problems(Title(Repeat(open + "\n", 30_000) + "CALL F\n", rest: "@F\n"))[0].Code);
    }

    [Theory]
    [InlineData("#DIMS CONST LIST = \"\"")]
    [InlineData("#DIMS CONST PART = \"\"\n#DIMS CONST LIST = \"\" + PART")]
    public void ALongTextConstantOfManyParts_IsNotAnError(string start)
    {
        string parts = string.Concat(Enumerable.Range(0, 1_500).Select(static i => $" + \"[{i:D4}:{new string('x', 120)}]\""));

        Assert.Empty(Problems((start + parts + "\n", "@SYSTEM_TITLE\nR = STRLENS(LIST)\n")));
    }

    [Fact]
    public void ManySumsOfOneLongConstant_CountEachTime()
    {
        string header = "#DIMS CONST LONG = \"" + new string('x', 60_000) + "\"\n#DIMS CONST TWICE, 700 = "
            + string.Join(", ", Enumerable.Range(0, 700).Select(static i => $"LONG + \"{i}\"")) + "\n";

        Assert.Contains(Problems((header, "@SYSTEM_TITLE\n")), d => d.Code == "ERA1521");
    }

    [Fact]
    public void DoublingTextConstants_StopAtTheLimit()
    {
        var header = new StringBuilder("#DIMS CONST K0 = \"0123456789\"\n");
        for (int i = 1; i <= 40; i++)
        {
            header.Append($"#DIMS CONST K{i} = K{i - 1} + K{i - 1}\n");
        }

        Assert.Contains(Problems((header.ToString(), "@SYSTEM_TITLE\nQUIT\n")), d => d.Code == "ERA1521");
    }

    [Theory]
    [InlineData("SS = %\"x\" * 4096 * 4096 * 64%")]
    [InlineData("A = 2000000000\nSS = %\"x\", A%")]
    [InlineData("A = 2000000000\nSS '= \"x\" * A")]
    public void AbsurdTextSizes_AreScriptErrors(string body)
    {
        Exception error = Assert.ThrowsAny<Exception>(() => Run(body));

        Assert.IsNotType<OutOfMemoryException>(error);
    }

    [Fact]
    public void DeepTextGivenToStrFormAtRunTime_DoesNotEndTheProcess() => OnSmallStack(() => Record.Exception(
        () => Run("SS '= \"{\" + \"ABS(\" * 3000 + \"1\" + \")\" * 3000 + \"}\"\nSSS = %STRFORM(SS)%")));

    [Fact]
    public void CallWithMoreArgumentsThanRegisters_IsAnError() =>
        Assert.Equal("ERA1128", Problems(Title("CALL F" + Repeat(", 1", 70_000), rest: "@F\n"))[0].Code);

    [Fact]
    public void LongChainOfConstantsUsingLaterOnes_Resolves()
    {
        string header = string.Concat(Enumerable.Range(0, ChainParts).Select(i => $"#DIM CONST N{i} = N{i + 1} + 1\n"))
            + $"#DIM CONST N{ChainParts} = 0\n";

        Assert.Equal(ChainParts, CompilerTestHarness.CompileAndRun("@MAIN\nR = N0\n", erhSource: header).GetInt("R", 0));
    }

    [Fact]
    public void RefInAHeader_IsAnErrorOnItsLine()
    {
        Diagnostic problem = Problems(("#DIMS REF P3, ,\n", "@SYSTEM_TITLE\nCALL F\n@F\nP3:3 += 58\n"))[0];

        Assert.Equal("ERA1509", problem.Code);
        Assert.Equal(2, problem.Span.StartLine);
    }

    private static long Run(string body) => CompilerTestHarness
        .CompileAndRun("@MAIN\n" + body + "\n", erhSource: "#DIMS SS\n#DIMS SSS\n").GetInt("R", 0);

    private static string Join(string separator, Func<int, string> part) =>
        string.Join(separator, Enumerable.Range(0, ChainParts).Select(part));

    private static readonly Dictionary<string, Func<int, (string Header, string Source)>> Constructs = new()
    {
        ["paren"] = n => Title("R = " + Wrap("(", "A", ")", n)),
        ["parenLeft"] = n => Title("R = " + Wrap("(", "A", " * 2 + A)", n)),
        ["parenRight"] = n => Title("R = " + Wrap("A + (", "A", ")", n)),
        ["subscriptCall"] = n => Title("R = " + Wrap("A:ABS(", "0", ")", n)),
        ["ternaryParen"] = n => Title("R = " + Wrap("(A ? ", "1", " # 0)", n)),
        ["condition"] = n => Title("R = " + Wrap("TOINT(\\@ ", "A", " ? 1 # 0 \\@)", n)),
        ["mixed"] = n => Title("R = " + Wrap("A || A && A | A ^ A & A == A < A << A + A * ABS(!(", "A", "))", n)),
        ["width"] = n => Title("PRINTFORML " + Wrap("{ABS(TOINT(@\"", "1", "\")),3}", n)),
        ["textCall"] = n => Title("SS '= " + Wrap("TOSTR(TOINT(", "SS", "))", n)),
        ["caseParen"] = n => Title("SELECTCASE A\nCASE " + Wrap("(", "1", ")", n) + "\nENDSELECT"),
        ["argument"] = n => Title("CALL F, " + Wrap("(", "1", ")", n), rest: "@F(ARG)\n"),
        ["call"] = n => Title("R = " + Wrap("ABS(", "A", ")", n)),
        ["usercall"] = n => Title("R = " + Wrap("F(", "A", ")", n), rest: "@F(ARG)\n#FUNCTION\nRETURNF ARG\n"),
        ["subscript"] = n => Title("R = " + Wrap("A:(", "0", ")", n)),
        ["unary"] = n => Title("R = " + Repeat("!", n) + "A"),
        ["ternary"] = n => Title("R = " + Wrap("A ? ", "1", " # 0", n)),
        ["form"] = n => Title("SS '= " + Wrap("@\"%", "SS", "%\"", n)),
        ["formBraces"] = n => Title("SS '= @\"" + Wrap("{TOINT(@\"", "1", "\")}", n) + "\""),
        ["yenAt"] = n => Title("PRINTFORML " + Wrap("\\@ A ? y # %@\"", "x", "\"% \\@", n)),
        ["callForm"] = n => Title("CALLFORM F%" + Wrap("@\"%", "SS", "%\"", n) + "%", rest: "@F\n"),
        ["default"] = n => Title("CALL F", rest: "@F(ARG = " + Wrap("(", "1", ")", n) + ")\n"),
        ["define"] = n => ("#DEFINE MM " + Wrap("(", "1", ")", n) + "\n", "@SYSTEM_TITLE\nR = MM\n"),
        ["constant"] = n => ("#DIM CONST KK = " + Wrap("(", "1", ")", n) + "\n", "@SYSTEM_TITLE\nR = KK\n"),
        ["select"] = n => Title(Repeat("SELECTCASE A\nCASE 0\n", n) + "R = 1\n" + Repeat("ENDSELECT\n", n)),
        ["if"] = n => Title(Repeat("IF A == 0\n", n) + "R = 1\n" + Repeat("ENDIF\n", n)),
        ["preprocessorIf"] = n => Title(Repeat("[IF_DEBUG]\n", n) + "R = 1\n" + Repeat("[ENDIF]\n", n)),
        ["html"] = n => Title("HTML_PRINT \"" + Wrap("<b>", "x", "</b>", n) + "\""),
    };

    private static (string Header, string Source) Title(string body, string rest = "") =>
        ("", "@SYSTEM_TITLE\n" + body + "\n" + rest);

    private static string Repeat(string part, int times) => new StringBuilder().Insert(0, part, times).ToString();

    private static string Wrap(string open, string middle, string close, int times) =>
        Repeat(open, times) + middle + Repeat(close, times);

    private static List<Diagnostic> Problems((string Header, string Source) script)
    {
        CompilationResult result = CompilerTestHarness.CompileSingleErb(
            script.Source, "#DIMS SS\n" + script.Header, throwOnError: false);
        return [.. result.Diagnostics];
    }

    // The compiler runs on whatever thread the program around it has; 1 MB is the smallest of them.
    private static void OnSmallStack(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            },
            1024 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}
