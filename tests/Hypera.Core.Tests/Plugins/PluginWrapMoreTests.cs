using Hypera.Configuration;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginWrapMoreTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    [Fact]
    public void AList_OfFunctionsToTry_KeepsItsMeaning_AndItsFunctionsKeepTheirWrappers()
    {
        PluginPackage[] plugins = [_kit.Plugin("a.one", "@ON_REAL(N)\n#DIM N\nPRINTFORML around {N}\nHPR_CALL_BASE\n", wraps: ["@REAL=ON_REAL"])];

        using HyperaGameHost host = Game(
            "@MAIN\nTRYCALLLIST\nFUNC MISSING, 1\nFUNC REAL, 2\nFUNC OTHER, 3\nENDFUNC\nPRINTL end\n"
            + "@REAL(N)\n#DIM N\nPRINTFORML real {N}\n@OTHER(N)\n#DIM N\nPRINTFORML other {N}\n",
            plugins: plugins);

        Assert.Equal("around 2\nreal 2\nend\n", Run(host));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("(A)\n#FUNCTION\n#DIM A", "(S)\n#FUNCTIONS\n#DIMS S")]
    public void AFunctionCalledByItsName_PassesItsArgumentsThroughAWrapper(string number, string text)
    {
        const string game = "@MAIN\nPRINTFORML {GETMETH(\"F\", -1, 4)} %GETMETHS(\"H\", \"none\", \"q\")% {GETMETH(\"MISSING\", -1)} {F(4)}\n"
            + "@F(A)\n#FUNCTION\n#DIM A\nRETURNF A * 2\n@H(S)\n#FUNCTIONS\n#DIMS S\nRETURNF \"[\" + S + \"]\"\n";
        PluginPackage plugin = _kit.Plugin(
            "a.pass",
            $"@W{(number.Length == 0 ? "\n#FUNCTION" : number)}\nHPR_CALL_BASE\nRETURNF RESULT\n@WS{(text.Length == 0 ? "\n#FUNCTIONS" : text)}\nHPR_CALL_BASE\nRETURNF RESULTS\n",
            wraps: ["@F=W", "@H=WS"]);

        using HyperaGameHost plain = Game(game);
        using HyperaGameHost wrapped = Game(game, plugins: [plugin]);

        Assert.Equal("8 [q] -1 8\n", Run(plain));
        Assert.Equal("8 [q] -1 8\n", Run(wrapped));
    }

    [Theory]
    [InlineData("CALL F, N - 1", "@F=W")]
    [InlineData("TRYCALLFORM F%\"\"%(N - 1)", "TRYCALLFORM=W")]
    public void AWrapperThatOnlyPassesOn_LeavesTheGameItsRecursion(string call, string wrap)
    {
        PluginPackage plugin = _kit.Plugin("a.pass", "@W\nHPR_CALL_BASE\n", wraps: [wrap]);

        using HyperaGameHost host = Game(
            $"@MAIN\nCALL F, 3000\nPRINTFORML done {{RESULT}} {{X}}\n@F(N)\n#DIM DYNAMIC N\nX += 1\nIF N > 0\n{call}\nENDIF\nRETURN 1\n",
            plugins: [plugin]);

        Assert.Equal("done 1 3001\n", Run(host));
    }

    [Fact]
    public void ANameThatAWrapperGives_IsLookedUpAsInItsOwnPlugin()
    {
        const string game = "@MAIN\nTRYCCALLFORM T_%\"X\"%\nCATCH\nPRINTL caught\nENDCATCH\nGO\n@T_X\nPRINTL game x\n@T_Y\nPRINTL game y\n";
        PluginPackage other = _kit.Plugin(
            "b.other", "@GO\nTRYCCALLFORM HID%\"DEN\"%\nCATCH\nPRINTL not there\nENDCATCH\n@HIDDEN\nPRINTL hidden\n@SECRET\nPRINTL secret\n", ["GO()=GO"]);
        string With(string handler)
        {
            using HyperaGameHost host = Game(
                game, "#HPR_INSTR GO()\n", [_kit.Plugin("a.wrap", handler, wraps: ["TRYCCALLFORM=ON_TRY"]), other]);
            return Run(host).Replace('\n', '|');
        }

        Assert.Equal("mine|mine|", With("@ON_TRY\nHPR_CALL_BASE_AS \"MINE\"\n@MINE\nPRINTL mine\n"));
        Assert.Equal("game y|game y|", With("@ON_TRY\nHPR_CALL_BASE_AS \"T_Y\"\n"));
        Assert.Equal("game x|hidden|", With("@ON_TRY(NAME)\n#DIMS NAME\nHPR_CALL_BASE_AS NAME\n@HIDDEN\nPRINTL mine\n"));
        Assert.Equal("caught|not there|", With("@ON_TRY\nHPR_CALL_BASE_AS \"SECRET\"\n"));
    }

    [Theory]
    [InlineData("KEPT", "around kept|kept|")]
    [InlineData("OPENED", "opened|")]
    [InlineData("DROPPED", "caught|")]
    [InlineData("METHOD", "caught|")]
    [InlineData("EVENTTURNEND", "caught|")]
    [InlineData("HIDDEN", "caught|")]
    public void ANameThatAWrapperGives_MeansTheSame_WhoeverMadeTheCall(string name, string expected)
    {
        const string call = "TRYCCALL MISSING\nCATCH\nPRINTL caught\nENDCATCH\n";
        PluginPackage[] plugins =
        [
            _kit.Plugin("a.wrap", $"@ON_TRY\nHPR_CALL_BASE_AS \"{name}\"\n@METHOD\n#FUNCTION\nRETURNF 1\n", wraps: ["TRYCCALLFORM=ON_TRY"]),
            _kit.Plugin("b.caller", $"@GO\n{call}@HIDDEN\nPRINTL hidden\n", ["GO()=GO"]),
            _kit.Plugin("c.around", "@ON_KEPT\nPRINTL around kept\nHPR_CALL_BASE\n", wraps: ["@KEPT=ON_KEPT"]),
        ];

        using HyperaGameHost host = Game(
            $"@SYSTEM_TITLE\n{call}GO\nIF X\nCALL KEPT\nENDIF\nQUIT\n@KEPT\nPRINTL kept\n@OPENED\n#HPR_EXPORT\nPRINTL opened\n"
            + "@DROPPED\nPRINTL dropped\n@METHOD\nPRINTL method of the game\n@EVENTTURNEND\nPRINTL event\n",
            "#HPR_INSTR GO()\n",
            plugins,
            CompilerOptions.Default with { IgnoreUncalledFunction = true });
        Start(host, "SYSTEM_TITLE");

        Assert.Equal(expected + expected, Output(host.Engine).Replace('\n', '|'));
        Assert.Null(host.Engine.FaultException);
    }

    [Theory]
    [InlineData("DROPPED", "#HPR_EXPORT")]
    [InlineData("NOWHERE", "@NOWHERE")]
    public void ANameThatNoFunctionHas_IsTheMistakeOfTheWrapperThatGaveIt(string name, string expected)
    {
        PluginPackage[] plugins =
        [
            _kit.Plugin("a.wrap", $"@ON_CALL\nHPR_CALL_BASE_AS \"{name}\"\n", wraps: ["CALLFORM=ON_CALL"]),
            _kit.Plugin("b.caller", "@GO\n#DIM K\nCALLFORM T_{K}\n", ["GO()=GO"]),
        ];

        using HyperaGameHost host = Game(
            "@SYSTEM_TITLE\nGO\nQUIT\n@DROPPED\nPRINTL dropped\n", "#HPR_INSTR GO()\n", plugins,
            CompilerOptions.Default with { IgnoreUncalledFunction = true });
        Start(host, "SYSTEM_TITLE");

        Assert.IsType<KeyNotFoundException>(Assert.IsType<PluginFaultException>(host.Engine.FaultException).InnerException);
        Assert.Contains(expected, host.Engine.FaultException!.Message, StringComparison.Ordinal);
        Assert.Contains("a.wrap", host.Engine.FaultException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACatch_BelongsToOneCall_AlsoWhenAWrapperCalledAnotherFunction()
    {
        PluginPackage plugin = _kit.Plugin("a.wrap", "@ON_TRY\nHPR_CALL_BASE_AS \"OTHER\"\n", wraps: ["TRYCCALLFORM=ON_TRY"]);

        using HyperaGameHost host = Game(
            "@MAIN\nTRYCCALLFORM T_{X}\nCATCH\nPRINTL caught\nENDCATCH\nTRYCALLFORM T_{X}\nPRINTL end\n@OTHER\nPRINTL other\n", plugins: [plugin]);

        Assert.Equal("other\nend\n", Run(host));
    }

    [Fact]
    public void ACallWithAFixedName_ThatTheGameLacks_ComesWithoutItsName()
    {
        PluginPackage plugin = _kit.Plugin("a.log", "@ON_TRY(NAME)\n#DIMS NAME\nPRINTFORML <%NAME%>\nHPR_CALL_BASE\n", wraps: ["TRYCCALLFORM=ON_TRY"]);

        using HyperaGameHost host = Game(
            "@MAIN\nTRYCCALL MISSING\nCATCH\nPRINTL caught\nENDCATCH\nTRYCCALL THERE\nCATCH\nPRINTL caught\nENDCATCH\n@THERE\nPRINTL there\n", plugins: [plugin]);

        Assert.Equal("<>\ncaught\n<THERE>\nthere\n", Run(host));
    }

    [Fact]
    public void AJumpIntoAnotherHandler_CannotUseItsBase()
    {
        PluginPackage plugin = _kit.Plugin(
            "a.jump", "@W\nJUMP H2\n@H2\nHPR_CALL_BASE 1, 2, 3, 4, 5, 6\n", wraps: ["PRINT_SPACE=W", "HPR_LAYER_TRANSFORM=H2"]);

        using HyperaGameHost host = Game("@MAIN\nPRINT_SPACE 100\n", plugins: [plugin]);
        Start(host);

        Assert.IsType<InvalidOperationException>(Assert.IsType<PluginFaultException>(host.Engine.FaultException).InnerException);
        Assert.Contains("HPR_CALL_BASE", host.Engine.DescribeFault(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "one sees NAME\ntwo\nbob says NAME\n")]
    [InlineData(true, "two\none sees NAME\nbob says NAME\n")]
    public void AnInstructionOfAGroup_IsWrappedInThePlayersOrder(bool swapped, string expected)
    {
        PluginPackage provider = _kit.Plugin(
            "b.provider", "@SAY(A)\n#DIMS A\nPRINTFORML bob says %A%\n@HUSH\nPRINTL hush\n", ["SAY(STR a)=SAY", "HUSH()=HUSH"]);
        PluginPackage one = _kit.Plugin("a.one", "@ON_SAY(A)\n#DIMS A\nPRINTFORML one sees %A%\nHPR_CALL_BASE\n", wraps: ["SAY=ON_SAY"]);
        PluginPackage two = _kit.Plugin("a.two", "@ON_SAY\nPRINTL two\nHPR_CALL_BASE\n", wraps: ["SAY=ON_SAY"]);

        using HyperaGameHost host = Game(
            "@MAIN\nSAY \"NAME\"\n", "#HPR_INSTR SAY(STR a)\n#HPR_INSTR HUSH()\n", swapped ? [two, one, provider] : [one, two, provider]);

        Assert.Equal(expected, Run(host));
    }

    [Theory]
    [InlineData(false, "[FFFF00]warning: FOO|[FFFF00]foo 1|[C0C0C0]end|")]
    [InlineData(true, "[FF0000]warning: FOO|[FFFF00]foo 1|[C0C0C0]end|")]
    public void TheOrderOfTheTwoColorPlugins_DecidesTheColorOfTheWarning(bool warnFirst, string expected)
    {
        PluginPackage warn = _kit.Plugin(
            "alice.warn", "@ON_TRY(NAME)\n#DIMS NAME\nSETCOLOR 0xFF0000\nPRINTFORML warning: %NAME%\nHPR_CALL_BASE\nRESETCOLOR\n", wraps: ["TRYCALLFORM=ON_TRY"]);
        PluginPackage yellow = _kit.Plugin(
            "bob.yellow",
            "@ON_TRY\nSETCOLOR 0xFFFF00\nSTAY = 1\nHPR_CALL_BASE\nSTAY = 0\nRESETCOLOR\n"
            + "@ON_COLOR\nIF !STAY\nHPR_CALL_BASE\nENDIF\n",
            header: "#DIM STAY\n",
            wraps: ["TRYCALLFORM=ON_TRY", "SETCOLOR=ON_COLOR", "RESETCOLOR=ON_COLOR"]);

        using HyperaGameHost host = Game(
            "@MAIN\nTRYCALLFORM F%\"OO\"%(1)\nPRINTL end\n@FOO(N)\n#DIM N\nPRINTFORML foo {N}\n", plugins: warnFirst ? [warn, yellow] : [yellow, warn]);
        Start(host);

        Assert.Null(host.Engine.FaultException);
        Assert.Equal(expected, string.Concat(host.Engine.CaptureSnapshot().Operations.Select(o =>
            o.Kind == DisplayOperationKind.PrintTextSpan ? $"[{o.ColorRgba >> 8:X6}]{o.Text}"
            : o.Kind == DisplayOperationKind.NewLine ? "|" : "")));
    }
}
