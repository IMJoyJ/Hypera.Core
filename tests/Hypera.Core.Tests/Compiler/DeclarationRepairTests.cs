using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Plugins;
using Xunit;

namespace Hypera.Tests.Compiler;

public class DeclarationRepairTests
{
    private static CompilationResult Compile(string erb, string erh = "")
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/GAME.ERB", erb);
        if (erh.Length > 0)
        {
            vfs.AddFile("ERB/DECL.ERH", erh);
        }

        return new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: false);
    }

    private static IEnumerable<Diagnostic> Errors(CompilationResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);

    private const string Broken = "@UP\nIF 1\nPRINTL x\n";

    [Theory]
    [InlineData("PRINTS \"10% UP 20%\"", "")]
    [InlineData("PRINTS \"{UP}\"", "")]
    [InlineData("PRINTS \"UP\"", "")]
    [InlineData("PRINTL \"%UP%\"", "")]
    [InlineData("LOCALS = %STRFORM(\"x\")%", "")]
    [InlineData("PRINTFORMS \"x\"", "")]
    [InlineData("PRINTL ok", "#DEFINE UNUSED UP")]
    public void ABrokenFunctionThatIsOnlyMentioned_DoesNotStopTheGame(string statement, string erh)
    {
        CompilationResult result = Compile($"@SYSTEM_TITLE\n{statement}\nPRINTL end\nQUIT\n{Broken}", erh);

        Assert.Empty(Errors(result));
    }

    [Theory]
    [InlineData("PRINTFORML \"{UP()}\"", "#FUNCTION")]
    [InlineData("PRINTFORML %@\"<%UP()%>\"%", "#FUNCTIONS")]
    [InlineData("LOCALS = @\"%UP()%\"", "#FUNCTIONS")]
    [InlineData("PRINTFORML \"\\@ 1 ? %UP()% # no \\@\"", "#FUNCTIONS")]
    public void ABrokenFunctionThatIsCalledFromQuotedFormText_IsLeftOut(string statement, string directive)
    {
        CompilationResult result = Compile($"@SYSTEM_TITLE\n{statement}\nQUIT\n@UP\n{directive}\nIF 1\n");

        Assert.Empty(Errors(result));
        Assert.True(Omitted(result, "UP"));
    }

    [Fact]
    public void WhatOnlyAMentionedFunctionCalls_DoesNotStopTheGameEither()
    {
        CompilationResult result = Compile("@SYSTEM_TITLE\nPRINTS \"%UP%\"\nQUIT\n@UP\nCALL DEEP\n@DEEP\nIF 1\n");

        Assert.Empty(Errors(result));
        Assert.False(Omitted(result, "UP"));
        Assert.True(Omitted(result, "DEEP"));
    }

    private static bool Omitted(CompilationResult result, string name) =>
        (result.Module.Functions.First(f => f.Name == name).Attributes & FunctionAttributes.BodyOmitted) != 0;

    [Theory]
    [InlineData("CALL F, 1, \n2", "@F(ARG, ARG:1)\nPRINTFORML {ARG}:{ARG:1}", "1:2\n")]
    [InlineData("LOCALS = x\ny\nPRINTFORML [%LOCALS%]", "", "[x y]\n")]
    public void AContinuedLineOfAPlugin_IsJoinedAsInAGame(string block, string more, string expected)
    {
        string[] lines = block.Split('\n');
        string joined = block.Contains("PRINTFORML") ? "{\n" + lines[0] + "\n" + lines[1] + "\n}\n" + lines[2] : "{\n" + block + "\n}";
        using var kit = new LinkerTestKit();
        PluginPackage plugin = kit.Plugin("p.one", $"@DO\n{joined}\n{more}\n", ["GO()=DO"]);

        using HyperaGameHost asPlugin = LinkerTestKit.Game("@MAIN\nGO\nQUIT\n", "#HPR_INSTR GO()", [plugin]);
        // A game without configuration.
        using HyperaGameHost asGame = HyperaGameHost.LoadFromVfs(new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", $"@MAIN\n{joined}\nQUIT\n{more}\n"));

        Assert.Equal(expected, LinkerTestKit.Run(asGame));
        Assert.Equal(expected, LinkerTestKit.Run(asPlugin));
    }

    [Theory]
    [InlineData("ABS", "-6", "")]
    [InlineData("EF", "6, 7", "#HPR_FUNC EF(INT a, INT b?)")]
    public void CallF_TakesEveryFormForBuiltinAndExtensionFunctions(string name, string arguments, string erh)
    {
        foreach (string keyword in new[] { "CALLF", "TRYCALLF" })
        {
            foreach (string at in new[] { "", "@" })
            {
                foreach (string statement in new[] { $"{keyword} {at}{name}({arguments})", $"{keyword} {at}{name}, {arguments}" })
                {
                    // A function of the game named like the end of the other must not be called.
                    CompilationResult result = Compile($"@SYSTEM_TITLE\n{statement}\nQUIT\n@F\n#FUNCTION\nRETURNF 1\n@S\n#FUNCTION\nRETURNF 1\n", erh);

                    Assert.Empty(Errors(result));
                    // Only what was named is called: nothing of the game, and the extension once.
                    Assert.Equal(
                        name == "EF" ? [OpCode.CallExtension] : [],
                        result.Module.Instructions.Select(i => i.Op).Where(o => o is OpCode.Call or OpCode.CallExtension).ToArray());
                }
            }
        }
    }

    [Fact]
    public void ANameLookedUpInTheGame_IsListedOnceForEachVariable()
    {
        CompilationResult result = new ErbProjectCompiler(
            CompilerOptions.Default, new CompilerExternalContext { IsPluginUnit = true })
            .CompileProject(new CompilerMemoryVfs().AddFile("ERB/P.ERB", "@DO\nFLAG:金 = 1\nABL:0:金 = 1\nFLAG:金 += 1\n"), throwOnError: false);

        Assert.Equal(
            ["FLAG", "ABL"],
            result.Diagnostics.Where(d => d.Code == "ERA1936").Select(d => d.Arguments[1]));
    }

    [Theory]
    [InlineData("@SYSTEM_TITLE\nRETURN =\n", "ERA1599")]
    [InlineData("@SYSTEM_TITLE\nQUIT\n@F, )\n", "ERA")]
    [InlineData("@SYSTEM_TITLE\nQUIT\n@F, A, )\n", "ERA")]
    public void OddArguments_AreAnOrdinaryDiagnostic(string erb, string code)
    {
        CompilationResult result = Compile(erb);

        Assert.Contains(result.Diagnostics, d => d.Code.StartsWith(code, StringComparison.Ordinal) && d.Severity != DiagnosticSeverity.Info);
    }
}
