using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Plugins;

/// <summary>Mistakes that a game or plugin author can only repair when the message says what they are.</summary>
public sealed class PluginMessageRulesTests : IDisposable
{
    private static readonly string[] Languages = ["en", "ja", "zh-CN"];

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private static CompilationResult Compile(string script, string header = "", CompilerOptions? options = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", script);
        if (header.Length > 0)
        {
            vfs.AddFile("ERB/HEADER.ERH", header);
        }

        return new ErbProjectCompiler(options ?? CompilerOptions.Default with { IgnoreUncalledFunction = false }).CompileProject(vfs, throwOnError: false);
    }

    private static string[] Texts(Diagnostic diagnostic) =>
        [.. Languages.Select(language => diagnostic.FormatMessage(HyperaLocalizer.Default, language))];

    private const string RefHeader = "#HPR_INSTR HEAL(REF hp)\n#DIM HP, 3\n#DIM GRID, 3, 3\n#HPR_INSTR FILL(REF cells)\n";

    [Theory]
    [InlineData("HEAL HP:2", "HP")]
    [InlineData("HEAL HP:RESULT", "HP")]
    [InlineData("HEAL CFLAG:MASTER:2", "CFLAG")]
    [InlineData("HEAL CFLAG:2", "CFLAG")]
    [InlineData("HEAL CFLAG:1", "CFLAG")]
    public void IndexOnAByReferenceArgument_IsAWarningThatSaysItIsIgnored(string line, string variable)
    {
        CompilationResult result = Compile($"@MAIN\n{line}\n", RefHeader);

        Diagnostic warning = Assert.Single(result.Diagnostics, d => d.Code == "ERA1938");
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(2, warning.Span.StartLine);
        Assert.All(Texts(warning), text =>
        {
            Assert.Contains($"'{variable}'", text, StringComparison.Ordinal);
            Assert.Contains("INT", text, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("HEAL HP")]
    [InlineData("HEAL HP:0")]
    [InlineData("HEAL CFLAG")]
    [InlineData("HEAL CFLAG:MASTER:0")]
    [InlineData("HEAL CFLAG:1:0")]
    public void AByReferenceArgumentThatMeansTheWholeArray_HasNoWarning(string line) =>
        Assert.DoesNotContain(Compile($"@MAIN\n{line}\n", RefHeader).Diagnostics, d => d.Code == "ERA1938");

    [Theory]
    [InlineData("GO CFLAG:1:2")]
    [InlineData("GO CFLAG:1:0")]
    public void AByReferenceArgumentOfACharacterVariable_IsThatCharactersWholeArray(string line)
    {
        using var kit = new LinkerTestKit();
        PluginPackage plugin = kit.Plugin("a.b", "@H(V)\n#DIM REF V\nV:0 = 100\n", ["GO(REF a)=H"]);
        using HyperaGameHost host = LinkerTestKit.Game(
            $"@MAIN\nADDVOIDCHARA\nADDVOIDCHARA\nTARGET = 0\n{line}\nPRINTFORML {{CFLAG:0:0}},{{CFLAG:1:0}},{{CFLAG:1:2}}\n",
            "#HPR_INSTR GO(REF a)\n",
            [plugin]);

        Assert.Equal("0,100,0\n", LinkerTestKit.Run(host));
    }

    /// <summary>A line that is only looked at when it runs would stop the game there instead.</summary>
    [Theory]
    [InlineData("ZZ = SUM({0})")]
    [InlineData("PRINTFORML {{SUM({0})}}")]
    public void TooManyArgumentsInAnExpression_AreAnErrorWhereTheyAreWritten(string line)
    {
        string arguments = string.Join(",", Enumerable.Repeat("1", SymbolTable.HandlerArgSize + 1));
        CompilationResult result = Compile($"@MAIN\n{string.Format(line, arguments)}\n", "#HPR_FUNC SUM(INT...)\n#DIM ZZ\n");

        Assert.Equal(DiagnosticSeverity.Error, Assert.Single(result.Diagnostics, d => d.Code == "ERA1922").Severity);
    }

    [Theory]
    [InlineData("#DIM COUNT", "ERA1207")]
    [InlineData("#DIM LOCAL", "ERA1207")]
    [InlineData("#DIMS GAMEBASE_TITLE", "ERA1207")]
    [InlineData("#DIM ABS", "ERA1208")]
    [InlineData("#DIM PRINT", "ERA1208")]
    [InlineData("#DEFINE COUNT 1", "ERA1203")]
    [InlineData("#DEFINE PRINT 1", "ERA1204")]
    public void ANameOfTheEngine_IsSaidToBelongToTheEngine(string declaration, string code)
    {
        Diagnostic error = Assert.Single(Compile("@MAIN\n", declaration + "\n").Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        Assert.Equal(code, error.Code);
        AssertNamesTheEngine(error);
    }

    [Theory]
    [InlineData("@MAIN\n#DIM LOCAL\n", "ERA1504")]
    [InlineData("@MAIN\nVARI PRINTL = 1\n", "ERA1521")]
    public void ANameOfTheEngineInsideAFunction_IsSaidToBelongToTheEngine(string script, string code) =>
        AssertNamesTheEngine(Assert.Single(
            Compile(script, options: CompilerOptions.Default with { UseScopedVariableInstruction = true, IgnoreUncalledFunction = false }).Diagnostics,
            d => d.Code == code));

    [Theory]
    [InlineData("#DEFINE ABS 1")]
    [InlineData("#DEFINE LOCAL 1")]
    public void AMacroThatHidesANameOfTheEngine_IsAllowedWithAWarning(string declaration)
    {
        CompilationResult result = Compile("@MAIN\n", declaration + "\n");

        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        AssertNamesTheEngine(Assert.Single(result.Diagnostics, d => d.Code == "ERA1204"));
    }

    private static void AssertNamesTheEngine(Diagnostic diagnostic)
    {
        string[] texts = Texts(diagnostic);
        Assert.Contains("belongs to the engine", texts[0], StringComparison.Ordinal);
        Assert.Contains("エンジン", texts[1], StringComparison.Ordinal);
        Assert.Contains("引擎", texts[2], StringComparison.Ordinal);
    }

    [Fact]
    public void ANameTheGameDeclaredTwice_IsStillAlreadyDefined() =>
        Assert.Contains(
            "already defined",
            Assert.Single(Compile("@MAIN\n", "#DIM MINE\n#DIM MINE\n").Diagnostics, d => d.Code == "ERA1207").Message,
            StringComparison.Ordinal);

    [Theory]
    [InlineData("PRINTFORML 100%%")]
    [InlineData("LOCALS = 100%%")]
    [InlineData("PRINTFORML \\@ 1 ? 100%% # b \\@")]
    [InlineData("IF @\"%%\" == \"\"\nENDIF")]
    public void ABarePercentPairInAPlugin_IsAnErrorWhereItIsWritten(string line)
    {
        using var dir = new PluginTestDirectory();
        PluginLoadResult plugin = PluginPackage.Open(
            PluginTestDirectory.Plugin(dir.Root, "p", PluginTestDirectory.Manifest("a.b"), $"@H\n{line}\n"));

        Diagnostic error = Assert.Single(plugin.Problems, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Null(plugin.Package);
        Assert.Equal("ERA1302", error.Code);
        Assert.Equal(2, error.Span.StartLine);
        Assert.All(Texts(error), text => Assert.Contains("\\%", text, StringComparison.Ordinal));
    }

    /// <summary>
    /// Released games can contain it on lines that never run, and those games have to open as they did. In the
    /// condition of a block it has always been an error.
    /// </summary>
    [Theory]
    [InlineData("PRINTFORML 100%%")]
    [InlineData("LOCALS = 100%%")]
    [InlineData("PRINTFORML \\@ 1 ? 100%% # b \\@")]
    public void ABarePercentPairInAGame_IsAWarningAndStopsTheGameAtThatLine(string line)
    {
        Diagnostic warning = Assert.Single(Compile($"@MAIN\n{line}\n").Diagnostics, d => d.Code == "ERA1302");
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(2, warning.Span.StartLine);
        Assert.All(Texts(warning), text => Assert.Contains("\\%", text, StringComparison.Ordinal));

        using HyperaGameHost never = LinkerTestKit.Game($"@MAIN\nPRINTL before\nRETURN\n{line}\n");
        Assert.Equal("before\n", LinkerTestKit.Run(never));

        using HyperaGameHost reached = LinkerTestKit.Game($"@MAIN\nPRINTL before\n{line}\nPRINTL after\n");
        Assert.Equal(EngineStepStatus.Faulted, LinkerTestKit.Start(reached));
        Assert.Equal("before\n", LinkerTestKit.Output(reached.Engine));
        Assert.Contains("\\%", reached.Engine.DescribeFault(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PRINTFORML {GETVAR(\"NOPE\")}")]
    [InlineData("PRINTFORML %GETVARS(\"NOPE:1\")%")]
    [InlineData("SETVAR \"NOPE\", 1")]
    public void AWrongNameInGetVarOrSetVar_SaysThatThereIsNoSuchVariable(string line)
    {
        PluginPackage plugin = _kit.Plugin("a.b", $"@H\n{line}\n", ["GO()=H"]);
        foreach (string language in Languages)
        {
            string game = Fault(LinkerTestKit.Game($"@MAIN\n{line}\n"), language);
            string fromPlugin = Fault(LinkerTestKit.Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [plugin]), language);

            Assert.Contains("'NOPE'", game, StringComparison.Ordinal);
            Assert.Contains("'NOPE'", fromPlugin, StringComparison.Ordinal);
            Assert.DoesNotContain("dynamic-var", game + fromPlugin, StringComparison.Ordinal);
            string plugins = language switch { "en" => "plugin does not declare", "ja" => "プラグインは宣言して", _ => "插件没有声明" };
            Assert.Contains(plugins, fromPlugin, StringComparison.Ordinal);
            Assert.DoesNotContain(plugins, game, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExistVar_AnswersZeroForAWrongName()
    {
        const string Line = "PRINTFORML {EXISTVAR(\"NOPE\")}";
        PluginPackage plugin = _kit.Plugin("a.b", $"@H\n{Line}\n", ["GO()=H"]);
        using HyperaGameHost host = LinkerTestKit.Game($"@MAIN\n{Line}\nGO\n", "#HPR_INSTR GO()\n", [plugin]);

        Assert.Equal("0\n0\n", LinkerTestKit.Run(host));
    }

    private static string Fault(HyperaGameHost host, string language)
    {
        host.Engine.Language = language;
        Assert.Equal(EngineStepStatus.Faulted, LinkerTestKit.Start(host));
        return host.Engine.DescribeFault()!;
    }

    [Theory]
    [InlineData("STR", 100)]
    [InlineData("INT", 1000)]
    public void MoreRepeatedArgumentsThanAHandlerCanRead_AreAnError(string type, int limit)
    {
        string header = $"#HPR_INSTR ALL({type}...)\n";
        string Call(int count) => "@MAIN\nALL " + string.Join(", ", Enumerable.Range(1, count).Select(i => type == "STR" ? $"\"{i}\"" : $"{i}")) + "\n";
        PluginPackage plugin = _kit.Plugin("a.b", $"@H\nPRINTFORML %TOSTR(HPR_ARGCOUNT())% {(type == "STR" ? "%ARGS:99%" : "{ARG:999}")}\n", [$"ALL({type}...)=H"]);

        string output = LinkerTestKit.Run(LinkerTestKit.Game(Call(limit), header, [plugin]));
        Assert.StartsWith($"{limit} {limit}", output, StringComparison.Ordinal);

        CompilationResult tooMany = Compile(Call(limit + 1), header);
        Diagnostic error = Assert.Single(tooMany.Diagnostics, d => d.Code == "ERA1922");
        Assert.All(Texts(error), text => Assert.Contains(limit.ToString(System.Globalization.CultureInfo.InvariantCulture), text, StringComparison.Ordinal));
    }

    [Fact]
    public void TryCallOfAFunctionTheGameKeeps_LeavesOneLineInTheLog()
    {
        PluginPackage plugin = _kit.Plugin(
            "a.b",
            """
            @H
            TRYCALL SECRET
            TRYCALL SECRET
            TRYCALLFORM SEC%"RET"%
            TRYCALLLIST
                FUNC SECRET
            ENDFUNC
            TRYCALLF HIDDEN()
            TRYCALL NOWHERE
            PRINTL done
            """,
            ["GO()=H"]);
        HyperaGameHost host = LinkerTestKit.Game(
            "@MAIN\n#HPR_EXPORT\nGO\nGO\n@SECRET\nPRINTL secret\n@HIDDEN\n#FUNCTION\nRETURNF 1\n",
            "#HPR_INSTR GO()\n",
            [plugin],
            CompilerOptions.Default with { IgnoreUncalledFunction = true });

        string output = LinkerTestKit.Run(host);

        Assert.DoesNotContain("secret", output, StringComparison.Ordinal);
        string[] lines = [.. host.Engine.TraceLog.Where(e => e.Category == "PLUGIN").Select(e => e.Message)];
        Assert.Equal(2, lines.Length);
        Assert.Single(lines, l => l.Contains("@SECRET", StringComparison.Ordinal) && l.Contains("#HPR_EXPORT", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("@HIDDEN", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("LOCAL:(RESULT + 5000) = 1", "LOCAL@HELP")]
    [InlineData("ARG:(RESULT + 5000) = 1", "ARG@HELP")]
    [InlineData("CELLS:(RESULT + 9) = 1", "CELLS")]
    [InlineData("RESULT = CELLS:(RESULT - 1)", "CELLS")]
    [InlineData("PRINTFORML %STRFORM(\"{HELP(1, 2, 3)}\")%", "@HELP")]
    [InlineData("CALLFORM NEED%\"S\"%", "NEEDS")]
    public void FaultsInPluginCode_NameThingsTheWayThePluginWritesThem(string line, string name)
    {
        PluginPackage plugin = _kit.Plugin(
            "alice.ai",
            $"@H\nCALL HELP\n@HELP(ARG)\n{line}\n@NEEDS(VALUES)\n#DIM REF VALUES\n",
            ["GO()=H"],
            header: "#DIM CELLS, 3\n");

        foreach (string language in Languages)
        {
            HyperaGameHost host = LinkerTestKit.Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [plugin]);
            string text = Fault(host, language);

            Assert.Contains(name, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alice.ai!", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("PRINTFORML {GETMETH(\"WAITS\")}")]
    [InlineData("PRINTFORML %STRFORM(\"{WAITS()}\")%")]
    public void AFunctionThatWaitsWhereItsValueIsNeeded_IsNamedAsThePluginWritesIt(string line)
    {
        PluginPackage asker = _kit.Plugin(
            "alice.ai",
            $"@H\n{line}\n@WAITS\n#FUNCTION\nASK\nRETURNF 1\n",
            ["GO()=H"],
            header: "#HPR_INSTR ASK()\n");
        PluginPackage input = _kit.Plugin("bob.ui", "@ASKED\nINPUT\n", ["ASK()=ASKED"]);

        foreach (string language in Languages)
        {
            string text = Fault(LinkerTestKit.Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [asker, input]), language);

            Assert.Contains("'@WAITS'", text.Replace('“', '\'').Replace('”', '\''), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("alice.ai!", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("zh-CN", "编译失败")]
    [InlineData("ja", "コンパイルに失敗しました")]
    public async Task ErrorsOfALoad_AreInTheLanguageOfTheLoadOptions(string language, string expected)
    {
        Task<string>[] loads =
        [
            .. Enumerable.Range(0, 4).Select(i => Task.Run(() => LoadError(i % 2 == 0 ? language : "en"))),
        ];
        string[] texts = await Task.WhenAll(loads);

        Assert.Contains(expected, texts[0], StringComparison.Ordinal);
        Assert.Contains("Compilation failed", texts[1], StringComparison.Ordinal);
        Assert.Contains(expected, texts[2], StringComparison.Ordinal);
    }

    private static string LoadError(string language)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "@MAIN\nIF 1\n");
        return Assert.Throws<EmueraCompileException>(
            () => HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions { Language = language })).Message;
    }
}
