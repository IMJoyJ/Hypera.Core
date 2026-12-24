using Hypera.Runtime.Inspection;
using Hypera.Configuration;
using Hypera.Compiler;
using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginLinkerParityTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Header = """
        #DIM GRID, 3, 4
        #DIM NUMBERS = 5, 1, 4
        #DIM COPY, 3
        #DIM CONST TOP_END = 4
        #DIMS WORDS = "a", "b"
        #DIM BIG
        """;

    private const string Body = """
        @BODY
        #DIM KEPT, 3
        #DIM DYNAMIC TEMP, 2
        FOR LOCAL, 0, TOP_END
            GRID:2:LOCAL = LOCAL * 10
            KEPT:1 += LOCAL
        NEXT
        BIG = 123456789012
        TEMP:1 = 7
        PRINTFORML {GRID:2:3} {KEPT:1} {BIG} {TEMP:1} %WORDS:1%
        SELECTCASE KEPT:1
            CASE 1, 2
                PRINTL low
            CASE 3 TO 9
                PRINTL middle
            CASEELSE
                PRINTL high
        ENDSELECT
        REPEAT 3
            LOCALS += TOSTR(COUNT)
        REND
        PRINTFORML %LOCALS%
        ARRAYCOPY "NUMBERS", "COPY"
        ARRAYSORT NUMBERS
        VARSET GRID, 2
        PRINTFORML {NUMBERS:0}{NUMBERS:1}{NUMBERS:2} {COPY:0}{COPY:1}{COPY:2} {GRID:1:1} {VARSIZE("GRID", 1)}
        CALL FILL(KEPT)
        CALL FILL(LOCAL)
        PRINTFORML {KEPT:2} {LOCAL:2} {GETVAR("LOCAL:2")} {GETVAR("LOCAL@BODY:2")}
        LOCALS:1 = NUMBERS
        PRINTFORML {GETVAR(LOCALS:1 + ":2")} {EXISTVAR("GRID") > 0} {FACT(5)} %TWICE("x")%
        LOCALS:2 = DEFAULTS
        CALLFORM %LOCALS:2%
        CALL DEFAULTS(1)
        TRYCCALL MISSING
            PRINTL found
        CATCH
            PRINTL missing
        ENDCATCH
        TFLAG:2 = 9
        PRINTFORML {TFLAG:2} {GETVAR("TFLAG:2")}
        STRLEN abc
        PRINTFORML {RESULT} {MATCH(NUMBERS, 4)}
        GOTO DONE
        PRINTL skipped
        $DONE
        PRINTFORML %__FUNCTION__%

        @FILL(VALUES)
        #DIM REF VALUES
        VALUES:2 = 99

        @DEFAULTS(ARG = 6, ARG:1 = 7)
        PRINTFORML {ARG} {ARG:1}

        @FACT(ARG)
        #FUNCTION
        IF ARG <= 1
            RETURNF 1
        ENDIF
        RETURNF ARG * FACT(ARG - 1)

        @TWICE(ARGS)
        #FUNCTIONS
        RETURNF ARGS + ARGS
        """;

    private static CompilerOptions Profile(BytecodeOptimizationProfile profile) => CompilerOptions.Default with
    {
        IgnoreUncalledFunction = false,
        OptimizationProfile = profile,
        AdceElideBoundsChecks = profile == BytecodeOptimizationProfile.Release,
        CompactInstructions = profile == BytecodeOptimizationProfile.Release,
    };

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void TheSameSource_BehavesTheSameAsAGameAndAsAPlugin(BytecodeOptimizationProfile profile)
    {
        PluginPackage alice = _kit.Plugin("alice.parity", "@H\nCALL BODY\n" + Body, ["GO()=H"], Header);
        using HyperaGameHost asGame = Game("@MAIN\nCALL BODY\n" + Body, Header, options: Profile(profile));
        using HyperaGameHost asPlugin = Game(
            "@MAIN\nGO\n@BODY\nPRINTL the game's body\n",
            "#HPR_INSTR GO()\n#DIM GRID, 9\n#DIM NUMBERS, 9\n",
            [alice],
            Profile(profile));

        string expected = Run(asGame);

        Assert.Contains("missing", expected);
        Assert.Equal(expected, Run(asPlugin));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void ArgumentCount_IsTheNumberTheCallerWrote(BytecodeOptimizationProfile profile)
    {
        PluginPackage alice = _kit.Plugin("alice.count", "@H(ARG, ARG:1)\nPRINTFORM {HPR_ARGCOUNT()}\n", ["COUNTIT(INT a?, INT b?)=H"]);
        using HyperaGameHost host = Game(
            "@MAIN\nCALL COUNTED\nCALL COUNTED(1)\nCALL COUNTED(1, 2)\nCALLFORM COUNTED(1)\nCOUNTIT\nCOUNTIT 1\nCOUNTIT 1, 2\n@COUNTED(ARG = 6, ARG:1 = 7)\nPRINTFORM {HPR_ARGCOUNT()}\n",
            "#HPR_INSTR COUNTIT(INT a?, INT b?)\n",
            [alice],
            Profile(profile));

        Assert.Equal("0121012", Run(host).TrimEnd('\n'));
    }

    [Fact]
    public void GameSlots_KeepTheirNumbers_WithPluginsThatCreateMoreWhileRunning()
    {
        PluginPackage alice = _kit.Plugin("alice.slots", "@H\nCALL NOARGS, 8, 9\n@NOARGS\nPRINTFORML {ARG}{ARG:1}\n", ["GO()=H"]);
        const string Script = "@MAIN\nGO\nCALL LATE, 1\n@LATE\nPRINTFORML {LOCAL:0}{ARG}\n";
        using HyperaGameHost plain = Game(Script, "#HPR_INSTR GO()\n");
        using HyperaGameHost linked = Game(Script, "#HPR_INSTR GO()\n", [alice]);
        Start(plain);
        Assert.Equal("89\n01\n", Run(linked));

        var names = (VariableStore)plain.Engine.Variables!;
        var linkedNames = (VariableStore)linked.Engine.Variables!;
        foreach (string name in new[] { "RESULT", "FLAG", "LOCAL@LATE", "ARG@LATE" })
        {
            Assert.Equal(names.TryResolveSlot(name, out int a) ? a : -1, linkedNames.TryResolveSlot(name, out int b) ? b : -1);
        }
    }

    [Fact]
    public void SaveState_TakenInTheGame_KeepsEachPluginsValuesItsOwn()
    {
        PluginPackage alice = _kit.Plugin("alice.keep", "@H\nSEEN += 5\nPRINTFORML {SEEN}\n", ["GO()=H"], "#DIM SEEN\n");
        PluginPackage bob = _kit.Plugin("bob.keep", "@H\nSEEN += 1\nPRINTFORML {SEEN}\n", ["GO()=H"], "#DIM SEEN\n");
        const string Script = "@MAIN\nGO\nMINE = 3\nINPUT\nPRINTFORML {MINE}\nGO\n";
        const string Declarations = "#HPR_INSTR GO()\n#DIM MINE\n";
        using HyperaGameHost first = Game(Script, Declarations, [alice]);
        Start(first);
        byte[] saved = first.Engine.ExportSaveState();

        string Resume(params PluginPackage[] plugins)
        {
            using HyperaGameHost host = Game(Script, Declarations, plugins);
            var result = host.Engine.ImportSaveState(saved);
            Assert.True(result.Succeeded, result.ErrorMessage);
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
            host.Engine.Step(10_000);
            return Output(host.Engine);
        }

        Assert.Equal("3\n10\n", Resume(alice));
        Assert.Equal("3\n1\n", Resume(bob));
        Assert.Equal("3\n1\n", Resume(bob, alice));
        Assert.Equal("3\n", Resume());
    }

    [Fact]
    public void Groups_GoToOnePlugin_AndAMisfitDoesNotServe()
    {
        PluginPackage alice = _kit.Plugin("alice.pair", "@A\nPRINTL alice open\n@B\nPRINTL alice close\n", ["OPEN()=A", "CLOSE()=B"]);
        PluginPackage bob = _kit.Plugin("bob.half", "@A\nPRINTL bob open\n", ["OPEN()=A"]);
        PluginPackage carol = _kit.Plugin("carol.wrong", "@A(ARGS)\nPRINTL carol\n", ["OPEN(STR s)=A"]);
        using HyperaGameHost host = Game(
            "@MAIN\nOPEN\nCLOSE\n",
            "#HPR_INSTR OPEN()\n#HPR_INSTR CLOSE()\n",
            [carol, alice, bob]);

        Assert.Equal("alice open\nalice close\n", Run(host));
        Assert.DoesNotContain(host.Binding.Instructions, i => i.ProviderId != "alice.pair");
    }

    [Fact]
    public void Undo_InsidePluginCode_KeepsTheFrameThePlugins()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.undo",
            "@H\nMINE = 1\nINPUT\nMINE += RESULT\nNEXTONE\nPRINTFORML {GETVAR(\"MINE\")}\nINPUT\n",
            ["GO()=H"],
            "#HPR_INSTR NEXTONE()\n#DIM MINE\n");
        PluginPackage bob = _kit.Plugin("bob.undo", "@H\nPRINTL bob\n", ["NEXTONE()=H"]);
        using HyperaGameHost host = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [alice, bob]);
        EmueraEngine engine = host.Engine;
        engine.MaxUndoSteps = 4;
        void Answer(long value)
        {
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: value));
            engine.Step(10_000);
        }

        Start(host);
        Answer(5);
        Assert.True(engine.TryUndo());
        Answer(2);

        Assert.Null(engine.FaultException);
        Assert.EndsWith("bob\n3\n", Output(engine));
    }

    [Fact]
    public void SaveState_AfterAPluginChangedAVariable_KeepsTheNewShapeWithTheOldValues()
    {
        PluginPackage Version(string declaration) =>
            _kit.Plugin("alice.shape", "@H\nSEEN:1 = 7\n@R\nPRINTFORML {VARSIZE(\"SEEN\")} {SEEN:1}\n", ["SET()=H", "SHOW()=R"], declaration);
        const string Script = "@MAIN\nSET\nINPUT\nSHOW\n";
        const string Declarations = "#HPR_INSTR SET()\n#HPR_INSTR SHOW()\n";
        using HyperaGameHost first = Game(Script, Declarations, [Version("#DIM SEEN, 3\n")]);
        Start(first);
        byte[] saved = first.Engine.ExportSaveState();
        using HyperaGameHost updated = Game(Script, Declarations, [Version("#DIM SEEN, 5\n")]);

        var result = updated.Engine.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);
        updated.Engine.SubmitInput(new InputResponse(updated.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
        updated.Engine.Step(10_000);

        Assert.Equal("5 7\n", Output(updated.Engine));
    }

    [Fact]
    public void SaveVar_InPluginCode_RoundTripsThePluginsOwnVariable()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.dat",
            "@H\nMINE = 4\nSAVEVAR \"keep\", \"d\", MINE\nMINE = 0\nLOADVAR \"keep\"\nPRINTFORML {MINE}\n",
            ["GO()=H"],
            "#DIM MINE\n");
        using HyperaGameHost host = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [alice]);

        Assert.Equal("4\n", Run(host));
    }

    [Fact]
    public void SaveState_TakenInASaveDialogOpenedByAPlugin_ReturnsIntoThePlugin()
    {
        PluginPackage alice = _kit.Plugin("alice.dialog", "@H\n#DIM SEEN\nSEEN = 8\nSAVEGAME\nPRINTFORML back {SEEN}\n", ["GO()=H"]);
        using HyperaGameHost first = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [alice]);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(first));
        byte[] saved = first.Engine.ExportSaveState();
        using HyperaGameHost second = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [alice]);

        var result = second.Engine.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);
        second.Engine.SubmitInput(new InputResponse(second.Engine.PendingInputRequest!.GenerationId, IntValue: 100));
        second.Engine.Step(10_000);

        Assert.Null(second.Engine.FaultException);
        Assert.Contains("back 8", Output(second.Engine));
    }

    [Fact]
    public void Inspector_FindsAPluginsVariable_AndAPreloadedGameKeepsItsFingerprint()
    {
        PluginPackage alice = _kit.Plugin("alice.scan", "@H\nMINE = 4321\n", ["GO()=H"], "#DIM MINE\n");
        using HyperaGameHost plain = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n");
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(
            plain.FileSystem, options: new HyperaGameLoadOptions { Plugins = [alice] }, preloadedModule: plain.Module);
        Run(host);

        VariableScanResult found = new VariableScanSession().FirstScan(host.Engine, new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 4321));

        Assert.Single(found.Candidates);
        Assert.Equal(plain.GameFingerprint, host.GameFingerprint);
    }

    [Fact]
    public void Plugin_ThatTreatsDecimalsDifferently_IsLeftOut()
    {
        PluginPackage alice = _kit.Plugin("alice.real", "@H\nPRINTL a\n", ["GO()=H"]);
        using HyperaGameHost host = Game(
            "@MAIN\nPRINTFORML {HPR_HASINSTR(\"GO\")}\n",
            "#HPR_INSTR GO()\n",
            [alice],
            CompilerOptions.Default with { IgnoreUncalledFunction = false, SkiaRealNumericProfile = true });

        Assert.Equal("0\n", Run(host));
        Assert.Contains(Assert.Single(host.Binding.Plugins).Notes, n => n.Code == "HPX2101");
    }
}
