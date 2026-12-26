using System.Text;
using Hypera.Configuration;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginWrapTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private static string Colored(EmueraEngine engine)
    {
        var text = new StringBuilder();
        foreach (DisplayOperation operation in engine.CaptureSnapshot().Operations)
        {
            if (operation.Kind == DisplayOperationKind.PrintTextSpan)
            {
                text.Append('[').Append((operation.ColorRgba >> 8).ToString("X6")).Append(']').Append(operation.Text);
            }
            else if (operation.Kind == DisplayOperationKind.NewLine)
            {
                text.Append('\n');
            }
        }

        return text.ToString();
    }

    private PluginPackage A() => _kit.Plugin(
        "alice.warn",
        """
        @ON_TRY(NAME)
        #DIMS NAME
        SETCOLOR 0xFF0000
        PRINTFORML warning: %NAME%
        HPR_CALL_BASE
        RESETCOLOR
        """,
        wraps: ["TRYCALLFORM=ON_TRY", "TRYCCALLFORM=ON_TRY"]);

    private PluginPackage B() => _kit.Plugin(
        "bob.yellow",
        """
        @ON_TRY
        SETCOLOR 0xFFFF00
        DISABLE_SETCOLOR = 1
        DISABLE_RESETCOLOR = 1
        HPR_CALL_BASE
        DISABLE_SETCOLOR = 0
        DISABLE_RESETCOLOR = 0
        RESETCOLOR

        @ON_SETCOLOR(COLOR)
        #DIM COLOR
        SIF !DISABLE_SETCOLOR
            HPR_CALL_BASE

        @ON_RESETCOLOR
        SIF !DISABLE_RESETCOLOR
            HPR_CALL_BASE
        """,
        header: "#DIM DISABLE_SETCOLOR\n#DIM DISABLE_RESETCOLOR\n",
        wraps: ["TRYCALLFORM=ON_TRY", "TRYCCALLFORM=ON_TRY", "SETCOLOR=ON_SETCOLOR", "RESETCOLOR=ON_RESETCOLOR"]);

    private const string AcidGame = """
        @MAIN
        #DIM VALUES, 3
        #DIM K
        VALUES:1 = 5
        K = 7
        TRYCALLFORM WORK_{K}, 11, "text", VALUES
        PRINTFORML result {RESULT} {RESULT:1} %RESULTS% {VALUES:1}
        TRYCCALLFORM MISSING_{K}, 1
            PRINTL found
        CATCH
            PRINTL caught
        ENDCATCH
        SETCOLOR 0x00FF00
        PRINTL end

        @WORK_7(N, S, VALUES)
        #DIM N
        #DIMS S
        #DIM REF VALUES, 0
        PRINTFORML work {N} %S% {VALUES:1}
        VALUES:1 = 99
        RESULT:1 = 42
        RESULTS = answer
        RETURN 3
        """;

    private static string RunColored(HyperaGameHost host)
    {
        Run(host);
        return Colored(host.Engine);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void AcidTest(BytecodeOptimizationProfile profile)
    {
        CompilerOptions options = CompilerOptions.Default with { IgnoreUncalledFunction = false, OptimizationProfile = profile };
        using HyperaGameHost plain = Game(AcidGame, options: options);
        using HyperaGameHost one = Game(AcidGame, plugins: [A()], options: options);
        using HyperaGameHost both = Game(AcidGame, plugins: [B(), A()], options: options);

        Assert.Equal(
            """
            [C0C0C0]work 11 text 5
            [C0C0C0]result 3 42 answer 99
            [C0C0C0]caught
            [00FF00]end

            """.ReplaceLineEndings("\n"),
            RunColored(plain));
        Assert.Equal(
            """
            [FF0000]warning: WORK_7
            [FF0000]work 11 text 5
            [C0C0C0]result 3 42 answer 99
            [FF0000]warning: MISSING_7
            [C0C0C0]caught
            [00FF00]end

            """.ReplaceLineEndings("\n"),
            RunColored(one));
        Assert.Equal(
            """
            [FFFF00]warning: WORK_7
            [FFFF00]work 11 text 5
            [C0C0C0]result 3 42 answer 99
            [FFFF00]warning: MISSING_7
            [C0C0C0]caught
            [00FF00]end

            """.ReplaceLineEndings("\n"),
            RunColored(both));
        Assert.Equal(plain.Engine.ComputeModuleFingerprint(), one.Engine.ComputeModuleFingerprint());
        Assert.Equal(plain.Engine.ComputeModuleFingerprint(), both.Engine.ComputeModuleFingerprint());
        Assert.Equal("bob.yellow,alice.warn", string.Join(",", both.Binding.Wraps.Single(w => w.Target == "TRYCALLFORM").Plugins));
    }

    private PluginPackage Prefix(string id) => _kit.Plugin(
        id, $"@ON(TEXT)\n#DIMS TEXT\nHPR_CALL_BASE \"{id} \" + TEXT\n", wraps: ["PRINTL=ON"]);

    [Fact]
    public void TheFirstPlugin_IsTheOutermostLayer()
    {
        PluginPackage alice = Prefix("alice");
        PluginPackage bob = Prefix("bob");
        using HyperaGameHost aliceFirst = Game("@MAIN\nPRINTL x\n", plugins: [alice, bob]);
        using HyperaGameHost bobFirst = Game("@MAIN\nPRINTL x\n", plugins: [bob, alice]);

        Assert.Equal("bob alice x\n", Run(aliceFirst));
        Assert.Equal("alice bob x\n", Run(bobFirst));
    }

    [Fact]
    public void SoundAndFonts_UnderTwoLayers()
    {
        PluginPackage Layer(string id, int bit) => _kit.Plugin(
            id,
            $"""
            @ON_SOUND(FILE, TIMES_, CHANNEL)
            #DIMS FILE
            #DIM TIMES_
            #DIM CHANNEL
            SIF HPR_ARGCOUNT() == 3
                HPR_CALL_BASE FILE + "+", TIMES_, CHANNEL + 1
            SIF HPR_ARGCOUNT() == 1
                HPR_CALL_BASE

            @ON_STYLE(STYLE)
            #DIM STYLE
            HPR_CALL_BASE STYLE | {bit}
            """,
            wraps: ["PLAYSOUND=ON_SOUND", "FONTSTYLE=ON_STYLE"]);
        using HyperaGameHost host = Game(
            "@MAIN\nPLAYSOUND \"a.wav\", 2, 3\nPLAYSOUND \"b.wav\"\nFONTSTYLE 1\nPRINTFORML {GETSTYLE()}\nFONTREGULAR\nPRINTFORML {GETSTYLE()}\n",
            plugins: [Layer("alice", 2), Layer("bob", 4)]);

        Assert.Equal("7\n6\n", Run(host));
        Assert.Equal("a.wav++", host.Engine.Audio.GetSoundEffectChannel(5).VirtualPath);
        Assert.True(host.Engine.Audio.GetSoundEffectChannel(5).IsLooping);
        Assert.Equal("b.wav", host.Engine.Audio.GetSoundEffectChannel(0).VirtualPath);
    }

    [Fact]
    public void GraphicsFunctions_ReturnThroughEachLayer_AndLeaveResultAlone()
    {
        PluginPackage Layer(string id) => _kit.Plugin(
            id,
            """
            @ON_CREATE(ID, W, H)
            #FUNCTION
            #DIM ID
            #DIM W
            #DIM H
            HPR_CALL_BASE ID, W * 2, H
            RETURNF RESULT + 100
            """,
            wraps: ["GCREATE=ON_CREATE"]);
        const string game = """
            @MAIN
            RESULT = 77
            PRINTFORML {GCREATE(5, 10, 20) + 1} {GWIDTH(5)} {GHEIGHT(5)} {RESULT}
            GCREATE 6, 3, 3
            PRINTFORML {RESULT} {GWIDTH(6)}
            """;
        using HyperaGameHost host = Game(game, plugins: [Layer("alice"), Layer("bob")]);

        Assert.Equal("202 40 20 77\n201 12\n", Run(host));
    }

    [Fact]
    public void ManyArguments_AndAColorMatrix_ReachTheRealInstruction()
    {
        const string names = "ID, SRC, DX, DY, DW, DH, SX, SY, SW, SH, CM";
        string dims = string.Concat(names.Split(", ")[..^1].Select(static n => $"#DIM {n}\n")) + "#DIM REF CM, 0, 0\n";
        PluginPackage passes = _kit.Plugin("alice", $"@ON({names})\n#FUNCTION\n{dims}HPR_CALL_BASE {names}\nRETURNF RESULT\n", wraps: ["GDRAWG=ON"]);
        PluginPackage silent = _kit.Plugin("bob", "@ON\n#FUNCTION\nHPR_CALL_BASE\nRETURNF RESULT\n", wraps: ["GDRAWG=ON"]);
        const string game = """
            @MAIN
            #DIM CM, 5, 5
            GCREATE 1, 4, 4
            GCREATE 2, 4, 4
            GCLEAR 2, 0xFFFF8000
            CM:0:2 = 256
            CM:1:1 = 128
            CM:3:3 = 256
            GDRAWG 1, 2, 0, 0, 4, 4, 0, 0, 4, 4, CM
            PRINTFORML {RESULT} {GGETCOLOR(1, 1, 1)}
            """;
        using HyperaGameHost plain = Game(game);
        using HyperaGameHost wrapped = Game(game, plugins: [passes, silent]);

        string expected = Run(plain);
        Assert.StartsWith("1 ", expected);
        Assert.NotEqual("1 0\n", expected);
        Assert.Equal(expected, Run(wrapped));
    }

    [Fact]
    public void Resets_Pictures_AndButtons_KeepWhatTheGameWrote()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice",
            """
            @ON_NOTHING
            HPR_CALL_BASE

            @ON_BUTTON(LABEL)
            #DIMS LABEL
            HPR_CALL_BASE "[" + LABEL + "]"

            @ON_BAR(VALUE, MAXIMUM, LENGTH)
            #DIM VALUE
            #DIM MAXIMUM
            #DIM LENGTH
            HPR_CALL_BASE VALUE, MAXIMUM, LENGTH + 2

            @ON_RECT(X, Y, W, H)
            #DIM X
            #DIM Y
            #DIM W
            #DIM H
            HPR_CALL_BASE X, Y, W * 2, H
            """,
            wraps:
            [
                "RESETCOLOR=ON_NOTHING", "RESETBGCOLOR=ON_NOTHING", "SETFONT=ON_NOTHING", "ALIGNMENT=ON_NOTHING", "DRAWLINE=ON_NOTHING",
                "CUSTOMDRAWLINE=ON_NOTHING", "PRINT_IMG=ON_NOTHING", "PRINT_SPACE=ON_NOTHING", "HTML_PRINT=ON_NOTHING", "CLEARLINE=ON_NOTHING",
                "REUSELASTLINE=ON_NOTHING", "PRINTSINGLE=ON_NOTHING", "PRINTC=ON_NOTHING", "PRINTLC=ON_NOTHING", "HTML_PRINT_ISLAND=ON_NOTHING",
                "PRINTBUTTON=ON_BUTTON", "BAR=ON_BAR", "PRINT_RECT=ON_RECT",
            ]);
        const string game = """
            @MAIN
            #DIM N
            N = 4
            SETCOLOR 0x112233
            RESETCOLOR
            SETBGCOLOR 0x112233
            RESETBGCOLOR
            ALIGNMENT CENTER
            PRINTFORML {GETCOLOR()} {GETBGCOLOR()}
            ALIGNMENT LEFT
            DRAWLINE
            CUSTOMDRAWLINE *
            PRINT_IMG "face", , , 20, 30, 5
            PRINT_SPACE 50
            HTML_PRINT "<b>bold</b>"
            HTML_PRINT_ISLAND "<b>island</b>", N
            PRINTSINGLEFORM one{N}
            PRINTC c
            PRINTLC lc
            PRINTL
            PRINTL gone
            CLEARLINE 1
            PRINTL last
            REUSELASTLINE again
            """;
        const string changed = "@MAIN\nPRINTBUTTON \"yes\", 7\nPRINTBUTTON \"no\", \"n\"\nPRINTL\nBAR 1, 2, 4\nPRINTL\nPRINT_RECT 1, 2, 3, 4\n";
        using HyperaGameHost plain = Game(game);
        using HyperaGameHost wrapped = Game(game, plugins: [plugin]);
        Run(plain);
        Run(wrapped);
        Assert.Equal(
            plain.Engine.CaptureSnapshot().Operations.Select(static o => o.ToString()),
            wrapped.Engine.CaptureSnapshot().Operations.Select(static o => o.ToString()));

        using HyperaGameHost other = Game(changed, plugins: [plugin]);
        Assert.Equal("[yes][no]\n[***...]\n\n", Run(other));
        Assert.Equal(["7", "n"], other.Engine.CaptureSnapshot().Operations
            .Where(static o => o.Kind == DisplayOperationKind.PrintButtonSpan)
            .Select(static o => o.ButtonStrValue ?? o.ButtonIntValue.ToString()));
        Assert.Equal(6, other.Engine.CaptureSnapshot().Operations.Single(static o => o.Kind == DisplayOperationKind.DrawShape).Bounds.Width);
        ConsoleRenderPart rectPart = Assert.Single(
            other.Engine.ConsoleBuffer.CaptureScene().VisibleLines.SelectMany(static l => l.Parts),
            static p => p.Kind == ConsolePartKind.RectShape);
        Assert.True(rectPart.Width > 0f);
    }

    [Fact]
    public void Events_AndSystemFunctions_CanBeWrapped()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice",
            """
            @ON_END
            PRINTL before
            HPR_CALL_BASE
            PRINTL after

            @ON_STATUS
            PRINTL status
            HPR_CALL_BASE
            """,
            wraps: ["@EVENTTURNEND=ON_END", "@EVENTEND=ON_END", "@SHOW_STATUS=ON_STATUS"]);
        const string game = """
            @MAIN
            CALLEVENT EVENTTURNEND
            PRINTL done

            @EVENTTURNEND
            PRINTL one

            @EVENTTURNEND
            #LATER
            PRINTL two

            @SHOW_STATUS
            PRINTL real
            """;
        using HyperaGameHost host = Game(game, plugins: [plugin]);
        Assert.Equal("before\none\ntwo\nafter\ndone\n", Run(host));

        using HyperaGameHost called = Game(game, plugins: [plugin]);
        Assert.True(called.Engine.TryPushNamedFunction("SHOW_STATUS"));
        called.Engine.Step(100_000);
        Assert.True(called.Engine.TryPushEventGroup("EVENTEND"));
        called.Engine.Step(100_000);
        Assert.Equal("status\nreal\n", Output(called.Engine));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExtensionInstructions_CanBeWrapped_WhereverTheirProviderStands(bool wrapperFirst)
    {
        PluginPackage provider = _kit.Plugin(
            "alice",
            """
            @FADE_MAIN(C, M)
            #DIM C
            #DIM M
            PRINTFORML fade {C} {M} {HPR_ARGCOUNT()}

            @LEVEL_OF(N)
            #FUNCTION
            #DIM N
            RETURNF N * 10
            """,
            ["FADE(INT color, INT ms?)=FADE_MAIN", "INT LEVEL(INT n)=LEVEL_OF"]);
        PluginPackage wrapper = _kit.Plugin(
            "bob",
            """
            @ON_FADE(C)
            #DIM C
            PRINTFORML wrap {C}
            HPR_CALL_BASE

            @ON_LEVEL(N)
            #FUNCTION
            #DIM N
            HPR_CALL_BASE N + 1
            RETURNF RESULT + 5
            """,
            wraps: ["FADE=ON_FADE", "LEVEL=ON_LEVEL"]);
        using HyperaGameHost host = Game(
            "@MAIN\nFADE 5, 7\nFADE 6\nPRINTFORML {LEVEL(2)}\n",
            "#HPR_INSTR FADE(INT color, INT ms?)\n#HPR_FUNC LEVEL(INT n)\n",
            wrapperFirst ? [wrapper, provider] : [provider, wrapper]);

        Assert.Equal("wrap 5\nfade 5 7 2\nwrap 6\nfade 6 0 1\n35\n", Run(host));
        Assert.All(host.Binding.Plugins, static p => Assert.Equal(PluginBindingState.Linked, p.State));
    }

    [Fact]
    public void SkippedDisplay_SkipsTheWrappersToo()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice", "@ON(TEXT)\n#DIMS TEXT\nCOUNTED ++\nHPR_CALL_BASE TEXT + @\" {COUNTED}\"\n", header: "#DIM COUNTED\n", wraps: ["PRINTL=ON"]);
        using HyperaGameHost host = Game(
            "@MAIN\n#DIM N\nN = 3\nPRINTL a\nSKIPDISP 1\nPRINTL b\nPRINTFORML c {N}\nPRINTFORML d {N} %RESULTS%\nSKIPDISP 0\nPRINTFORML e {N} %\"x\"%\n",
            plugins: [plugin]);

        Assert.Equal("a 1\ne 3 x 2\n", Run(host));
    }

    [Fact]
    public void Results_AreTheGames_WhateverAWrapperDoes()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice",
            """
            @ON_PRINT
            RESULT:3 = 1000
            RESULTS:2 = clobbered
            HPR_CALL_BASE
            RESULT:4 = 2000

            @ON_CALL
            RESULT:3 = 1000
            HPR_CALL_BASE
            RESULT:3 = 1000

            @ON_ANSWER
            HPR_CALL_BASE
            RETURN RESULT * 2

            @ON_REPLACED
            RESULT = 5
            """,
            wraps: ["PRINTL=ON_PRINT", "@SEES=ON_CALL", "@ANSWER=ON_ANSWER", "@REPLACED=ON_REPLACED"]);
        const string game = """
            @MAIN
            RESULT:3 = 9
            RESULTS:2 = kept
            PRINTL a
            CALL SEES
            CALL ANSWER
            PRINTFORML {RESULT} {RESULT:1} {RESULT:3}
            CALL REPLACED
            PRINTFORML {RESULT}

            @SEES
            PRINTFORML {RESULT:3} {RESULT:4} %RESULTS:2%
            RESULT:3 = 10

            @ANSWER
            RETURN 21, 22

            @REPLACED
            RETURN 1
            """;
        using HyperaGameHost host = Game(game, plugins: [plugin]);

        Assert.Equal("a\n9 0 kept\n42 22 10\n0\n", Run(host));
    }

    [Fact]
    public void SideConsole_AndTextThatRunsAsScript_GoThroughTheWrappersToo()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice",
            """
            @ON_PRINT(TEXT)
            #DIMS TEXT
            HPR_CALL_BASE "<" + TEXT + ">"

            @ON_CREATE(ID, W, H)
            #FUNCTION
            #DIM ID
            #DIM W
            #DIM H
            HPR_CALL_BASE ID, W * 2, H
            RETURNF RESULT + 4

            @ON_NUMBER(N)
            #FUNCTION
            #DIM N
            HPR_CALL_BASE N + 1
            RETURNF RESULT
            """,
            wraps: ["PRINTL=ON_PRINT", "GCREATE=ON_CREATE", "@NUMBER=ON_NUMBER"]);
        const string game = """
            @MAIN
            #DIMS CODE
            CODE = GCREATE(5, 10, 20)
            PRINTFORMSL "{" + CODE + "} {GWIDTH(5)} {NUMBER(3)}"
            INPUT

            @NUMBER(N)
            #FUNCTION
            #DIM N
            RETURNF N * 10
            """;
        using HyperaGameHost host = Game(game, plugins: [plugin]);
        Start(host);

        Assert.Equal("<5 20 40>\n", Output(host.Engine));
        SideConsoleExecutionResult result = host.Engine.ExecuteSideConsole("PRINTL typed\nPRINTFORML {NUMBER(1)}");
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("<typed>\n<20>", result.OutputText.ReplaceLineEndings("\n").Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TextThatCallsItselfForever_EndsInAFault_NotInACrash(bool wrapped)
    {
        PluginPackage plugin = _kit.Plugin("alice", "@ON\n#FUNCTION\nHPR_CALL_BASE\nRETURNF RESULT\n", wraps: ["@AGAIN=ON"]);
        using HyperaGameHost host = Game(
            "@MAIN\nPRINTFORML {AGAIN(1)}\n\n@AGAIN(N)\n#FUNCTION\n#DIM N\nRETURNF TOINT(STRFORM(\"{AGAIN(1)}\"))\n",
            plugins: wrapped ? [plugin] : []);

        Assert.Equal(EngineStepStatus.Faulted, Start(host));
        Assert.Contains("AGAIN", host.Engine.FaultException!.ToString());
    }

    [Fact]
    public void AWrapperThatRunsInsideItselfForever_EndsInAFault_ThatNamesIt()
    {
        PluginPackage plugin = _kit.Plugin("alice", "@ON\nHPR_CALL_BASE_AS \"MAIN\"\n", wraps: ["TRYCALLFORM=ON"]);
        using HyperaGameHost host = Game("@MAIN\n#DIM N\nTRYCALLFORM NOWHERE_{N}\n", plugins: [plugin]);

        Assert.Equal(EngineStepStatus.Faulted, Start(host));
        PluginFaultException fault = Assert.IsType<PluginFaultException>(host.Engine.FaultException);
        Assert.Equal(("alice", 2L), (fault.PluginId, fault.Line));
        Assert.Contains("TRYCALLFORM", fault.Message);
    }

    [Fact]
    public void AJumpInsideAWrappedFunction_StaysInsideItsWrapper()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice",
            "@ON_LOOP\nPRINT [\nHPR_CALL_BASE\nPRINT ]\n\n@ON_OTHER\nPRINT (\nHPR_CALL_BASE\nPRINT )\n",
            wraps: ["@LOOP=ON_LOOP", "@OTHER=ON_OTHER"]);
        const string game = """
            @MAIN
            CALL LOOP, 0
            PRINTFORML {RESULT}

            @LOOP(N)
            #DIM N
            SIF N >= 5000
                RETURN N
            JUMP BETWEEN, N + 1

            @BETWEEN(N)
            #DIM N
            #DIM KIND
            #DIMS NAMES = "OTHER", "LOOP", "LOOP"
            KIND = N % 3
            JUMPFORM %NAMES:KIND%, N + 1

            @OTHER(N)
            #DIM N
            JUMP LOOP, N + 1
            """;
        using HyperaGameHost host = Game(game, plugins: [plugin]);

        Assert.Equal("[()]5000\n", Run(host));
    }

    [Fact]
    public void AJump_ThenAnOrdinaryCall_OfAWrappedFunction()
    {
        PluginPackage plugin = _kit.Plugin("alice", "@ON\nPRINT <\nHPR_CALL_BASE\nPRINT >\n", wraps: ["@SHOW=ON"]);
        const string game = """
            @MAIN
            CALL HOP
            PRINTFORML hop {RESULT}
            CALL SHOW, 2
            PRINTFORML call {RESULT}
            CALL HOP
            PRINTFORML hop {RESULT}

            @HOP
            JUMP SHOW, 1
            PRINTL never

            @SHOW(N)
            #DIM N
            PRINTFORM show {N}
            RETURN N
            """;
        using HyperaGameHost host = Game(game, plugins: [plugin]);

        Assert.Equal("<show 1>hop 1\n<show 2>call 2\n<show 1>hop 1\n", Run(host));
    }

    [Fact]
    public void Functions_Methods_AndJumps()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice.fn",
            """
            @ON_SHOW(N)
            #DIM N
            PRINTFORML before {N}
            HPR_CALL_BASE
            PRINTFORML after {RESULT}
            RESULT = 1234

            @ON_DOUBLE(N)
            #FUNCTION
            #DIM N
            HPR_CALL_BASE
            FLAG:0 = RESULT + 1
            RETURNF RESULT + 1

            @ON_NAME(N)
            #FUNCTIONS
            #DIM N
            HPR_CALL_BASE N + 1
            RETURNF "<" + RESULTS + ">"

            @ON_SKIP
            PRINTL skipped
            """,
            wraps: ["@SHOW=ON_SHOW", "@DOUBLE=ON_DOUBLE", "@NAME=ON_NAME", "@SKIP=ON_SKIP"]);
        const string game = """
            @MAIN
            CALL SHOW, 3
            PRINTFORML r {RESULT}
            TRYCALLFORM SHOW, 4
            PRINTFORML r {RESULT}
            RESULT = 77
            PRINTFORML {DOUBLE(5)} %NAME(6)% {RESULT}
            CALL SKIP
            CALL HOP
            PRINTFORML hop {RESULT}
            CALLFORMF DOUBLE, 8
            PRINTFORML callformf {FLAG:0} {RESULT}
            PRINTFORMS "strform {DOUBLE(1)}"
            PRINTL

            @HOP
            JUMP SHOW, 9

            @SHOW(N)
            #DIM N
            PRINTFORML show {N}
            RETURN N * 10

            @DOUBLE(N)
            #FUNCTION
            #DIM N
            RETURNF N * 2

            @NAME(N)
            #FUNCTIONS
            #DIM N
            RETURNF @"n{N}"

            @SKIP
            PRINTL never
            """;
        using HyperaGameHost host = Game(game, plugins: [plugin]);
        Assert.Equal(
            """
            before 3
            show 3
            after 30
            r 30
            before 4
            show 4
            after 40
            r 40
            11 <n7> 77
            skipped
            before 9
            show 9
            after 90
            hop 90
            callformf 17 90
            strform 3

            """.ReplaceLineEndings("\n"),
            Run(host));
    }

    [Fact]
    public void Printing_FromInsideAHook_NeverLoops()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.print", "@ON_PRINTL(TEXT)\n#DIMS TEXT\nPRINTFORML a(%TEXT%)\n", wraps: ["PRINTL=ON_PRINTL"]);
        PluginPackage bob = _kit.Plugin(
            "bob.print", "@ON_PRINTL(TEXT)\n#DIMS TEXT\nPRINTFORML b(%TEXT%)\nHPR_CALL_BASE \"base \" + TEXT\n", wraps: ["PRINTL=ON_PRINTL"]);
        const string game = "@MAIN\n#DIM X\nX = 3\nPRINTL one\nPRINTFORML two {X}\n";
        using HyperaGameHost first = Game(game, plugins: [alice]);
        using HyperaGameHost both = Game(game, plugins: [bob, alice]);

        Assert.Equal("a(one)\na(two 3)\n", Run(first));
        Assert.Equal("a(b(one))\na(base one)\na(b(two 3))\na(base two 3)\n", Run(both));
    }

    [Fact]
    public void RedirectLoop_EndsInAFault()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice.loop", "@ON_TRY\nHPR_CALL_BASE_AS \"AGAIN\"\n", wraps: ["TRYCALLFORM=ON_TRY"]);
        using HyperaGameHost host = Game("@MAIN\n#DIM K\nTRYCALLFORM AGAIN{K}\n\n@AGAIN\n#DIM K\nTRYCALLFORM OTHER{K}\n", plugins: [plugin]);
        Exception fault = Assert.ThrowsAny<Exception>(() => Run(host));
        Assert.Contains("alice.loop", fault.Message);
    }
}
