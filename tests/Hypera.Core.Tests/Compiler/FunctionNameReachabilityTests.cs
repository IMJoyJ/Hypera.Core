using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Runtime;
using Hypera.Tests.Plugins;
using Xunit;

namespace Hypera.Tests.Compiler;

/// <summary>A function keeps its body however its name looks, so that leaving out uncalled ones changes nothing.</summary>
public class FunctionNameReachabilityTests
{
    private static readonly string[] Names =
    [
        "3P_CHECK", "A-B", "1", "2-3", "X.Y", "A+B", "A=B", "A:B", "A[0]", "B)", "A%", "{A}", "A}", "\"Q\"", "Q\"", "'Q", "!NOT",
        "WHY?", "#X", "$Y", "@Z", "A@B", "&", "*", "/", "\\", "|", "~", "^", "<>", "チェック", "１番", "判定-2", "★", "（役）",
        "A", "AA", "A_A", "A-A", "P_CHECK", "CHECK", "B-A-B",
    ];

    private static IEnumerable<string> Calls(string name)
    {
        yield return $"CALL {name}";
        yield return $"CALL {name}, 1";
        yield return $"CALL {name}(1)";
        yield return $"CALL @{name}";
        yield return $"CALL　{name}";
        yield return $"TRYCALL {name}";
        yield return $"TRYCCALL {name}\nCATCH\nPRINTL missing\nENDCATCH";
        yield return $"JUMP {name}";
        yield return $"TRYJUMP {name}";
        yield return $"TRYCJUMP {name}\nCATCH\nPRINTL missing\nENDCATCH";
        yield return $"call {name.ToLowerInvariant()} ; comment";
    }

    public static TheoryData<string> EveryName() => [.. Names];

    [Theory]
    [MemberData(nameof(EveryName))]
    public void LeavingOutUncalledFunctions_ChangesNothing(string name)
    {
        // Every other name is defined too, so that a name inside another one is told apart.
        string others = string.Concat(Names.Where(n => n != name).Select(n => $"@{n}\nPRINTL wrong\n"));
        string function = $"@{name}\nPRINTL in\nRETURN 7\n";
        string[] calls = [.. Calls(name)];
        foreach (string call in calls)
        {
            // Each way of calling must keep the body by itself.
            CompilationResult result = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(
                new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", $"@SYSTEM_TITLE\n{call}\nQUIT\n{function}{others}"), throwOnError: false);

            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.True(
                (result.Module.Functions.First(f => f.Name == name).Attributes & FunctionAttributes.BodyOmitted) == 0, call);
        }

        // And all of them in one game, each from a function of its own, so that a JUMP comes back.
        string script = "@SYSTEM_TITLE\n"
            + string.Concat(calls.Select((_, i) => $"CALL CASE_{i}\nPRINTFORML {{RESULT}}\n"))
            + "QUIT\n" + string.Concat(calls.Select((call, i) => $"@CASE_{i}\n{call}\n")) + function + others;

        (string kept, bool compiled) = Run(script, leaveOut: false);
        (string left, bool compiledToo) = Run(script, leaveOut: true);

        Assert.True(compiled && compiledToo);
        Assert.Equal(kept, left);
        // A name that begins with @ is not reached by writing it, with or without the option.
        if (!name.StartsWith('@'))
        {
            Assert.Contains("in", left);
        }
    }

    [Theory]
    [InlineData("3P_CHECK")]
    [InlineData("A-B")]
    [InlineData("判定-2")]
    public void AnOddlyNamedFunction_IsCalled_AndSoIsWhatItCalls(string name)
    {
        (string output, _) = Run($"@SYSTEM_TITLE\nCALL {name}\nPRINTFORML {{RESULT}}\nQUIT\n@{name}\nCALL {name}.X\nRETURN RESULT\n@{name}.X\nRETURN 7\n", leaveOut: true);

        Assert.Equal("7\n", output);
    }

    [Fact]
    public void ABrokenFunctionWithAnOddName_DoesNotStopAGame()
    {
        (_, bool compiled) = Run("@SYSTEM_TITLE\nCALL 3UP\nQUIT\n@3UP\nIF 1\n", leaveOut: true);

        Assert.True(compiled);
    }

    [Theory]
    [InlineData("LOCALS '= @\"{BROKEN()}\"")]
    [InlineData("PRINTFORML %@\"{BROKEN()}\"%")]
    public void ABrokenFunctionThatOnlyFormTextInQuotesCalls_FailsOnlyWhenTheCallRuns(string line)
    {
        const string Broken = "@BROKEN\n#FUNCTION\nUNKNOWN_INSTRUCTION_XYZ 123\nRETURNF 1\n";

        (_, bool loads) = Run($"@SYSTEM_TITLE\nIF FLAG\n{line}\nENDIF\nQUIT\n{Broken}", leaveOut: true);
        (string output, bool loadsToo) = Run($"@SYSTEM_TITLE\n{line}\nQUIT\n{Broken}", leaveOut: true);

        Assert.True(loads && loadsToo);
        Assert.Contains("BROKEN", output);
    }

    [Theory]
    [InlineData("PRINTL x")]
    [InlineData("PRINTL \"SHOP\"")]
    public void LookingForCallsInQuotes_KeepsTheWarningForAnInstructionThatIsNeverThere(string line)
    {
        CompilationResult result = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(
            new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB",
                $"@SYSTEM_TITLE\nCALL F\nQUIT\n@F\nA = HPR_HASINSTR(\"TYPO\")\n{line}\n@SHOP\nPRINTL s\n"),
            throwOnError: true);

        Assert.Single(result.Diagnostics, d => d.Code == "ERA1937");
    }

    private static (string Output, bool Compiled) Run(string script, bool leaveOut)
    {
        var options = CompilerOptions.Default with { IgnoreUncalledFunction = leaveOut };
        try
        {
            using HyperaGameHost host = LinkerTestKit.Game(script, options: options);
            EngineStepStatus status = LinkerTestKit.Start(host, "SYSTEM_TITLE");
            return (LinkerTestKit.Output(host.Engine) + (status == EngineStepStatus.Completed ? "" : host.Engine.FaultException?.Message), true);
        }
        catch (EmueraCompileException)
        {
            return ("", false);
        }
    }
}
