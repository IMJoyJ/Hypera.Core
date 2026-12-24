using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginLinkerTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Header = "#HPR_INSTR FADE(INT color, INT ms?)\n";

    private const string FadeGame = """
        @MAIN
        IF HPR_HASINSTR("FADE")
            FADE 3, 4
            PRINTFORML {RESULT}
        ELSE
            PRINTL no fade
        ENDIF
        """;

    private PluginPackage Fade(string id, string line) =>
        _kit.Plugin(id, $"@H(ARG, ARG:1)\nPRINTFORML {line}\nRETURN ARG * 10 + ARG:1\n", ["FADE(INT color, INT ms?)=H"]);

    [Fact]
    public void TwoAuthors_ServeOneInstruction_FromTheSameGame()
    {
        PluginPackage alice = Fade("alice.fade", "alice {ARG}");
        PluginPackage bob = Fade("bob.fade", "bob {ARG:1}");
        var fingerprints = new HashSet<string>();

        string Play(params PluginPackage[] plugins)
        {
            using HyperaGameHost host = Game(FadeGame, Header, plugins);
            fingerprints.Add(host.GameFingerprint);
            fingerprints.Add(host.Engine.ComputeModuleFingerprint());
            return Run(host);
        }

        Assert.Equal("alice 3\n34\n", Play(alice));
        Assert.Equal("bob 4\n34\n", Play(bob));
        Assert.Equal("alice 3\n34\n", Play(alice, bob));
        Assert.Equal("bob 4\n34\n", Play(bob, alice));
        Assert.Equal("no fade\n", Play());
        Assert.Single(fingerprints);
    }

    [Fact]
    public void Unbound_Instruction_IsNamedWithTheReason()
    {
        PluginPackage other = _kit.Plugin("carol.other", "@H(ARGS)\n", ["FADE(STR color)=H"]);
        using HyperaGameHost none = Game("@MAIN\nFADE 1\n", Header);
        using HyperaGameHost misfit = Game("@MAIN\nFADE 1\n", Header, [other]);

        Assert.Contains("'FADE'", Assert.ThrowsAny<Exception>(() => Run(none)).Message);
        string reason = Assert.Single(none.Binding.Instructions).Notes[0].FormatMessage(HyperaLocalizer.Default);
        Assert.Contains(reason, none.Engine.FaultException!.Message);
        Assert.Contains("carol.other", Assert.ThrowsAny<Exception>(() => Run(misfit)).Message);
    }

    [Fact]
    public void Linking_SharesTheGame_AndTheLinkedModuleStaysInMemory()
    {
        PluginPackage alice = _kit.Plugin("alice.fade", "@H(ARG, ARG:1)\n#DIM SEEN, 3\nSEEN:1 = ARG\nMINE = SEEN:1\n", ["FADE(INT color, INT ms?)=H"], "#DIM MINE\n");
        using HyperaGameHost plain = Game(FadeGame, Header);
        BytecodeModule game = plain.Module;

        Assert.Same(game, plain.GameModule);
        Assert.Same(game, PluginLinker.Link(game, []).Module);

        PluginLinkResult linked = PluginLinker.Link(game, [alice]);

        Assert.NotSame(game, linked.Module);
        Assert.True(game.Instructions == linked.Module.Instructions);
        Assert.Equal(game.Functions, linked.Module.Functions.Take(game.Functions.Length));
        Assert.Equal(game.StaticVariables, linked.Module.StaticVariables.Take(game.StaticVariables.Length));
        Assert.Equal(PluginBindingState.Linked, Assert.Single(linked.Binding.Plugins).State);
        Assert.Throws<InvalidOperationException>(() => BytecodeSerializer.Serialize(linked.Module));
        Assert.Throws<InvalidOperationException>(() => SaveStateGameIdentity.ComputeModuleFingerprint(linked.Module));
        Assert.False(BytecodeVerifier.TryVerify(linked.Module, null, out _));
    }

    [Fact]
    public void SharedPackage_LinksAnotherSetOfPlugins_WithoutReadingTheGameAgain()
    {
        var vfs = new Tests.Compiler.CompilerMemoryVfs();
        vfs.AddFile("ERH/HEADER.ERH", Header);
        vfs.AddFile("ERB/MAIN.ERB", "@EVENTFIRST\nFADE 1\n");
        SharedGamePackage plain = HyperaGameHost.LoadSharedPackage(vfs);
        SharedGamePackage one = plain.WithPlugins([Fade("alice.fade", "a")]);

        Assert.Same(plain.Module, plain.GameModule);
        Assert.Same(plain.Module, one.GameModule);
        Assert.NotSame(plain.Module, one.Module);
        Assert.Equal(plain.GameFingerprint, one.GameFingerprint);
        Assert.Null(Assert.Single(plain.Binding.Instructions).ProviderId);
        Assert.Equal("alice.fade", Assert.Single(one.Binding.Instructions).ProviderId);
        Assert.Same(plain.Module, one.WithPlugins([]).Module);

        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions { SharedPackage = one });
        Assert.Same(one.Module, host.Module);
        Assert.Single(host.Plugins);
        Assert.Equal("alice.fade", Assert.Single(host.Binding.Instructions).ProviderId);
    }

    [Fact]
    public void Arguments_ReachAHandlerInEveryShape()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.shapes",
            """
            @MANY(ARG, ARG:1, ARG:2, ARG:3, ARG:4, ARG:5, ARG:6, ARG:7, ARGS)
            PRINTFORML {ARG}{ARG:1}{ARG:2}{ARG:3}{ARG:4}{ARG:5}{ARG:6}{ARG:7} %ARGS% {HPR_ARGCOUNT()}
            @SUM
            #FUNCTION
            LOCAL:1 = 0
                FOR LOCAL, 0, HPR_ARGCOUNT()
                LOCAL:1 += ARG:LOCAL
            NEXT
            RETURNF LOCAL:1
            @JOIN
                FOR LOCAL, 0, HPR_ARGCOUNT()
                PRINTFORM [%ARGS:LOCAL%]
            NEXT
            PRINTFORML {HPR_ARGCOUNT()}
            @EXCHG(P, Q)
            #DIM REF P
            #DIM REF Q
            #DIM T
            T = P
            P = Q
            Q = T
            """,
            [
                "MANY(INT a, INT b, INT c, INT d, INT e, INT f, INT g, INT h, STR s)=MANY",
                "INT SUM(INT... n)=SUM",
                "JOIN(STR... s)=JOIN",
                "EXCHG(REF a, REF b)=EXCHG",
            ]);
        using HyperaGameHost host = Game(
            """
            @MAIN
            MANY 1, 2, 3, 4, 5, 6, 7, 8, "nine"
            PRINTFORML {SUM(1, 2, 3, 4, 5, 6, 7, 8, 9, 10) + SUM() + SUM(100)}
            JOIN "a", "b", "c"
            MINE = 1
            OTHER = 2
            EXCHG MINE, OTHER
            PRINTFORML {MINE} {OTHER}
            LOCALS = \{SUM(4, SUM(5, 6))\}
            PRINTFORMS LOCALS
            """,
            """
            #DIM MINE
            #DIM OTHER
            #HPR_INSTR MANY(INT a, INT b, INT c, INT d, INT e, INT f, INT g, INT h, STR s)
            #HPR_FUNC SUM(INT... n)
            #HPR_INSTR JOIN(STR... s)
            #HPR_INSTR EXCHG(REF a, REF b)
            """,
            [alice]);

        Assert.Equal("12345678 nine 9\n155\n[a][b][c]3\n2 1\n15", Run(host).TrimEnd('\n'));
    }

    [Fact]
    public void Plugins_UseEachOthersInstructions_InAChain()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.one",
            "@H(ARG)\nPRINTFORML alice {ARG}\nSECOND ARG + 1\nPRINTFORML alice again {ARG} {RESULT}\n",
            ["FIRST(INT n)=H"],
            "#HPR_INSTR SECOND(INT n)\n");
        PluginPackage bob = _kit.Plugin(
            "bob.two",
            "@H(ARG)\nPRINTFORML bob {ARG} {THIRD(ARG + 1)}\nRETURN ARG\n",
            ["SECOND(INT n)=H"],
            "#HPR_FUNC THIRD(INT n)\n");
        PluginPackage carol = _kit.Plugin("carol.three", "@H(ARG)\n#FUNCTION\nRETURNF ARG * 100\n", ["INT THIRD(INT n)=H"]);
        using HyperaGameHost host = Game("@MAIN\nFIRST 1\n", "#HPR_INSTR FIRST(INT n)\n", [alice, bob, carol]);
        using HyperaGameHost broken = Game("@MAIN\nFIRST 1\n", "#HPR_INSTR FIRST(INT n)\n", [alice]);

        Assert.Equal("alice 1\nbob 2 300\nalice again 1 2\n", Run(host));
        Assert.Contains("'SECOND'", Assert.ThrowsAny<Exception>(() => Run(broken)).Message);
    }

    [Fact]
    public void SaveState_TakenInsidePluginCode_ResumesThere_AndIsRefusedWithoutThePlugin()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.ask",
            "@H(ARG, ARG:1)\n#DIM SEEN\nSEEN = ARG\nINPUT\nPRINTFORML {SEEN} {RESULT} {HPR_ARGCOUNT()}\n",
            ["ASK(INT a, INT b?)=H"]);
        PluginPackage bob = _kit.Plugin("bob.ask", "@OTHER(ARG, ARG:1)\nPRINTL bob\n", ["ASK(INT a, INT b?)=OTHER"]);
        const string Script = "@MAIN\nASK 7\nPRINTL done\n";
        const string Declaration = "#HPR_INSTR ASK(INT a, INT b?)\n";
        using HyperaGameHost first = Game(Script, Declaration, [alice]);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(first));
        using var saved = new MemoryStream();
        saved.Write(first.Engine.ExportSaveState());

        using HyperaGameHost same = Game(Script, Declaration, [alice]);
        using HyperaGameHost other = Game(Script, Declaration, [bob]);
        using HyperaGameHost none = Game(Script, Declaration);
        using HyperaGameHost updated = Game(Script, Declaration, [_kit.Plugin(
            "alice.ask", "@H(ARG, ARG:1)\n#DIM SEEN\nPRINTL new\nSEEN = ARG\nINPUT\n", ["ASK(INT a, INT b?)=H"])]);

        saved.Position = 0;
        Assert.True(same.Engine.ImportSaveState(saved).Succeeded);
        same.Engine.SubmitInput(new InputResponse(same.Engine.PendingInputRequest!.GenerationId, IntValue: 3));
        Assert.Equal(EngineStepStatus.Completed, same.Engine.Step(10_000));
        Assert.Contains("7 3 1\ndone\n", Output(same.Engine));
        foreach (HyperaGameHost refused in new[] { other, none, updated })
        {
            saved.Position = 0;
            Assert.False(refused.Engine.ImportSaveState(saved).Succeeded);
        }
    }

    [Fact]
    public void Names_PluginSeesOwnThenGames_GameSeesOnlyItsOwn()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.names",
            """
            @H
            #DIM LOCALVAR
            MINE = 5
            PRINTFORML {MINE} {GETVAR("SHARED")} {GETVAR("MINE")} {EXISTVAR("MINE") > 0} {EXISTFUNCTION("HELPER")} {EXISTFUNCTION("GAMEONLY")}
            CALLFORM HELPER
            CALLFORM GAMEONLY
            PRINTFORML {GETMETH("TWICE", -1, 4)} {EXISTMETH("TWICE")} %__FUNCTION__% %GETDOINGFUNCTION()%
            SETVAR "MINE", 8
            SETVAR "SHARED", 9
            LOCALS = \{MINE + TWICE(SHARED)}
            PRINTFORMS LOCALS
            PRINTL
            PRINTFORML {ISDEFINED("OWNMACRO")} {ISDEFINED("GAMEMACRO")} {ENUMFUNCWITH("HELPER")} {ENUMVARWITH("MINE")}
            @HELPER
            PRINTL own helper
            """,
            ["SHOW()=H"],
            "#DIM MINE\n#DEFINE OWNMACRO 1\n");
        using HyperaGameHost host = Game(
            """
            @MAIN
            SHARED = 3
            SHOW
            PRINTFORML {SHARED} {EXISTVAR("MINE")} {EXISTFUNCTION("HELPER")} {ENUMFUNCWITH("HELPER")} {ENUMVARWITH("MINE")}
            TRYCALLFORM HELPER
            PRINTFORML {GETVAR("MINE@alice.names")}
            @GAMEONLY
            PRINTL game function
            @TWICE(ARG)
            #FUNCTION
            RETURNF ARG * 2
            """,
            "#HPR_INSTR SHOW()\n#DIM SHARED\n#DEFINE GAMEMACRO 1\n",
            [alice]);

        Exception fault = Assert.ThrowsAny<Exception>(() => Run(host));

        Assert.Equal(
            "5 3 5 1 1 1\nown helper\ngame function\n8 1 H H\n26\n1 1 1 1\n9 0 0 0 0\n",
            Output(host.Engine));
        Assert.Contains("MINE@alice", fault.Message);
    }

    [Fact]
    public void Macros_InRunTimeText_BelongToWhoeverWroteTheText()
    {
        PluginPackage plugin = _kit.Plugin(
            "a.macros",
            """
            @SHOW
            #DIM MAC_SCORE = 9
            PRINTFORMS "{MAC_SIZE},{MAC_SCORE};"
            """,
            ["SHOW()=SHOW"],
            header: "#DEFINE MAC_SIZE 7");
        using HyperaGameHost host = LinkerTestKit.Game(
            """
            @MAIN
            SHOW
            PRINTFORMS "{MAC_SIZE},{MAC_SCORE}"
            """,
            """
            #DEFINE MAC_SIZE 3
            #DEFINE MAC_SCORE 5
            #HPR_INSTR SHOW()
            """,
            [plugin]);

        Assert.Equal("7,9;3,5\n", LinkerTestKit.Run(host));
    }

    [Fact]
    public void Names_AGameAndAPluginMayBothHaveOne()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.same",
            """
            @H
            VALUE = 2
            CALL SHOWIT
            PRINTFORML {GETVAR("VALUE")} {GETMETH("TWICE")}
            @SHOWIT
            PRINTFORML plugin {VALUE}
            @TWICE
            #FUNCTION
            RETURNF 200
            """,
            ["SHOW()=H"],
            "#DIM VALUE\n");
        using HyperaGameHost host = Game(
            """
            @MAIN
            VALUE = 1
            SHOW
            CALL SHOWIT
            PRINTFORML {GETVAR("VALUE")} {GETMETH("TWICE")}
            @SHOWIT
            PRINTFORML game {VALUE}
            @TWICE
            #FUNCTION
            RETURNF 100
            """,
            "#HPR_INSTR SHOW()\n#DIM VALUE\n",
            [alice]);

        Assert.Equal("plugin 2\n2 200\ngame 1\n1 100\n", Run(host));
    }

    [Fact]
    public void Options_PluginKeepsItsOwn_AndTheCallerDecidesArgumentConversion()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.options",
            """
            @H
            MINE = 5
            PRINTFORML {GETVAR("mine")} {EXISTFUNCTION("helper")}
            LOCALS = SHOWS
            CALLFORM %LOCALS%(7)
            @HELPER
            """,
            ["SHOW()=H"],
            "#DIM MINE\n");
        using HyperaGameHost host = Game(
            """
            @MAIN
            SHOW
            CALLFORM SHOWS(7)
            PRINTFORML {EXISTFUNCTION("shows")}
            @SHOWS(ARGS)
            PRINTFORML [%ARGS%]
            """,
            "#HPR_INSTR SHOW()\n",
            [alice],
            CompilerOptions.Default with { IgnoreUncalledFunction = false, IgnoreCase = false, CompatiFuncArgAutoConvert = true });

        Assert.Equal("5 1\n[]\n[7]\n0\n", Run(host));
    }

    [Fact]
    public void PluginVariables_StartFromTheirDeclarations_AndBelongToOneSessionOnly()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.state",
            """
            @H
            #DIM OWN = 4, 5
            LOCAL:3 ++
            OWN:0 ++
            SEEN ++
            PRINTFORML {SEEN} {OWN:0} {OWN:1} {LOCAL:3}
            REPEAT 3
            REND
            """,
            ["STEP()=H"],
            "#DIM SEEN = 10\n");
        const string Script = "@MAIN\nSTEP\nSTEP\nRESETDATA\nSTEP\nPRINTFORML {COUNT}\n";
        using HyperaGameHost one = Game(Script, "#HPR_INSTR STEP()\n", [alice]);
        using HyperaGameHost two = Game(Script, "#HPR_INSTR STEP()\n", [alice]);

        string first = Run(one);

        Assert.StartsWith("11 5 5 1\n12 6 5 2\n11 ", first);
        Assert.EndsWith("\n3\n", first);
        Assert.Equal(first, Run(two));
    }

    [Fact]
    public void ErrorInPluginCode_IsReportedInThePluginsSource_AndTheSideConsoleSeesThePluginsNames()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.fail",
            "@H\n#DIM IDX\nMINE = 7\nINPUT\nIDX = 100000000\nPRINTFORML {FLAG:IDX}\n",
            ["BOOM()=H"],
            "#DIM MINE\n");
        using HyperaGameHost host = Game("@MAIN\nBOOM\n", "#HPR_INSTR BOOM()\n", [alice]);

        Assert.Equal(EngineStepStatus.WaitingInput, Start(host));
        SideConsoleExecutionResult console = host.Engine.ExecuteSideConsole("PRINTFORML {MINE} %__FUNCTION__%");
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
        EngineStepStatus status = host.Engine.Step(10_000);

        Assert.True(console.Success, console.ErrorMessage);
        Assert.Contains("7 H", console.OutputText);
        Assert.Equal(EngineStepStatus.Faulted, status);
        Assert.Equal(6, host.Engine.GetSourceStackTrace()[0].LineNo);
        Assert.Contains("main.ERB", host.Engine.GetSourceStackTrace()[0].VirtualPath);
    }

    [Fact]
    public void Plugin_WhoseNamesCollideWithTheGame_IsLeftOutWithAReason()
    {
        PluginPackage alice = _kit.Plugin("alice", "@H\nPRINTL alice\n", ["HI()=H"]);
        using HyperaGameHost host = Game(
            "@MAIN\nPRINTFORML {HPR_HASINSTR(\"HI\")}\nCALL ALICE!H\n@alice!H\nPRINTL the game's own\n",
            "#HPR_INSTR HI()\n",
            [alice],
            CompilerOptions.Default with { IgnoreUncalledFunction = false });

        Assert.Equal("0\nthe game's own\n", Run(host));
        PluginBinding binding = Assert.Single(host.Binding.Plugins);
        Assert.Equal(PluginBindingState.LeftOut, binding.State);
        Assert.Contains(binding.Notes, n => n.Code == "HPX2102");
        Assert.Same(host.GameModule, host.Module);
    }
}
