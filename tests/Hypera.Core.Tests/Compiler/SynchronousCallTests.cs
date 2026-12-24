using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Plugins;
using Xunit;

namespace Hypera.Tests.Compiler;

/// <summary>
/// A run-time string, <c>GETMETH</c> and the consoles need the value of a function at once, while the function may run
/// anything.
/// </summary>
public sealed class SynchronousCallTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private HyperaGameHost Game(string instruction, string script)
    {
        // A function may not CALL, but it may run an instruction, here one that another plugin serves.
        PluginPackage handler = _kit.Plugin("p.go", $"@DO_GO\n{instruction}\n", ["GO()=DO_GO"]);
        PluginPackage function = _kit.Plugin(
            "p.xf", "@DO_XF(ARG)\n#FUNCTION\nGO\nRETURNF 1\n", ["INT XF(INT a)=DO_XF"], header: "#HPR_INSTR GO()");
        return LinkerTestKit.Game(script, "#HPR_FUNC XF(INT a)\n#HPR_INSTR GO()", [handler, function]);
    }

    [Theory]
    [InlineData("FORCE_BEGIN SHOP")]
    [InlineData("QUIT")]
    [InlineData("FORCE_QUIT")]
    [InlineData("QUIT_AND_RESTART")]
    [InlineData("FORCE_QUIT_AND_RESTART")]
    [InlineData("LOADDATA 5")]
    [InlineData("DOTRAIN 1")]
    [InlineData("SELECTCOM:1 = 1\nCALLTRAIN 1")]
    public void AChangeOfFlow_EndsTheCallerAsInADirectCall(string instruction)
    {
        (string Output, EngineStepStatus Status, bool Restart, string? Fault) Play(string statement)
        {
            using HyperaGameHost host = Game(instruction,
                $"@MAIN\nSAVEDATA 5, \"x\"\n{statement}\nPRINTL after\nQUIT\n@SHOW_SHOP\nPRINTL shop\nQUIT\n@WRAP\n#FUNCTION\nRETURNF XF(1)\n");
            host.Engine.PushEntryFrame(host.Engine.Module.Functions.First(f => f.Name == "MAIN"));
            EngineStepStatus status = host.Engine.Step(100_000);
            return (LinkerTestKit.Output(host.Engine), status, host.Engine.RestartRequested, host.Engine.FaultException?.InnerException?.Message);
        }

        var direct = Play("PRINTFORML {XF(1)}");
        Assert.DoesNotContain("after", direct.Output);

        Assert.Equal(direct, Play("PRINTFORML %STRFORM(\"{XF(1)}\")%"));
        Assert.Equal(direct, Play("PRINTFORMS \"{XF(1)}\""));
        Assert.Equal(direct, Play("PRINTFORML {GETMETH(\"WRAP\")}"));
    }

    [Theory]
    [InlineData("INPUT")]
    [InlineData("WAIT")]
    public void AWait_IsAnErrorInARunTimeString_BeforeTheHostHearsOfIt(string instruction)
    {
        using HyperaGameHost host = Game(instruction, "@MAIN\nPRINTFORML %STRFORM(\"{XF(1)}\")%\nPRINTL after\n");

        int asked = 0;
        host.Engine.InputRequested += _ => asked++;

        Assert.Equal(EngineStepStatus.Faulted, LinkerTestKit.Start(host));

        Assert.Equal(0, asked);
        Assert.Contains("DO_XF'", host.Engine.FaultException!.Message, StringComparison.Ordinal);
        Assert.Null(host.Engine.PendingInputRequest);
    }

    /// <summary>The compiler refuses these in a <c>#FUNCTION</c>, so no dialog can open over a script that cannot wait.</summary>
    [Theory]
    [InlineData("SAVEGAME")]
    [InlineData("LOADGAME")]
    public void ASaveOrLoadScreen_DoesNotOpenInARunTimeString(string instruction)
    {
        using HyperaGameHost host = Game(instruction, "@MAIN\nPRINTFORML %STRFORM(\"{XF(1)}\")%\nPRINTL after\n");

        Assert.Equal(EngineStepStatus.Faulted, LinkerTestKit.Start(host));

        Assert.Null(host.Engine.PendingInputRequest);
        Assert.DoesNotContain("after", LinkerTestKit.Output(host.Engine), StringComparison.Ordinal);
    }

    private const string Turn = """
        @MAIN
        SAVEDATA 5, "x"
        CALLEVENT EVENTTURNEND
        PRINTL last
        QUIT
        @EVENTTURNEND
        #PRI
        PRINTL e1
        TINPUT 60000, 7
        PRINTFORML e1b{RESULT}
        @EVENTTURNEND
        PRINTL e2
        """;

    private static object[] State(EmueraEngine engine) =>
    [
        engine.Status,
        engine.PendingInputRequest!,
        engine.RestartRequested,
        engine.LastAwaitMilliseconds,
        engine.SystemFlow.IsActive,
        engine.SystemFlow.State,
        engine.SystemFlow.CurrentPhase,
        engine.SystemFlow.IsCallTrainActive,
        .. engine.CallStack.SelectMany(f => new object[] { f, f.ProgramCounter }),
        .. engine.CaptureSuspendedSystemSnapshot(engine.SystemFlow.State, engine.SystemFlow.CurrentPhase).SavedEventStack,
    ];

    [Theory]
    [InlineData("BEGIN SHOP")]
    [InlineData("FORCE_BEGIN SHOP")]
    [InlineData("QUIT")]
    [InlineData("FORCE_QUIT")]
    [InlineData("QUIT_AND_RESTART")]
    [InlineData("FORCE_QUIT_AND_RESTART")]
    [InlineData("LOADDATA 5")]
    [InlineData("LOADGAME")]
    [InlineData("SAVEGAME")]
    [InlineData("DOTRAIN 1")]
    [InlineData("SELECTCOM:1 = 1\nCALLTRAIN 1")]
    [InlineData("STOPCALLTRAIN")]
    [InlineData("CALLEVENT EVENTTURNEND")]
    [InlineData("AWAIT 1")]
    [InlineData("INPUT")]
    [InlineData("INPUTS")]
    [InlineData("ONEINPUT")]
    [InlineData("ONEINPUTS")]
    [InlineData("TINPUT 50, 1")]
    [InlineData("TINPUTS 50, \"a\"")]
    [InlineData("TONEINPUT 50, 1")]
    [InlineData("TONEINPUTS 50, \"a\"")]
    [InlineData("BINPUT 1")]
    [InlineData("INPUTANY")]
    [InlineData("INPUTMOUSEKEY")]
    [InlineData("WAIT")]
    [InlineData("TWAIT 10, 0")]
    [InlineData("WAITANYKEY")]
    [InlineData("FORCEWAIT")]
    [InlineData("PRINTW w")]
    public void AnEvaluationInAConsole_LeavesTheGameWhereItWas(string instruction)
    {
        using HyperaGameHost host = Game(instruction, Turn);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingInput, LinkerTestKit.Start(host));
        object[] before = State(engine);
        int asked = 0;
        engine.InputRequested += _ => asked++;

        foreach (Action evaluate in new Action[]
        {
            () => engine.TryEvaluateDebugExpression("XF(1)", out _),
            () => engine.ExecuteSideConsole("XF(1)"),
            () => engine.ExecuteSideConsole("A = XF(1)"),
        })
        {
            evaluate();

            Assert.Equal(before, State(engine));
        }

        Assert.Equal(0, asked);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 3));
        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        Assert.EndsWith("e1b3\ne2\nlast\n", LinkerTestKit.Output(engine).Replace("\r", ""));
    }
}
