using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginTaskStateTests : IDisposable
{
    private const string Header = "#HPR_INSTR SEND(STR url)\n#HPR_INSTR TAKE()\n#HPR_INSTR WAITFOR()\n#HPR_INSTR SHOW()\n";

    private const string Body = """
        @SEND(URL)
        #DIMS URL
        MINE = HPR_HTTP("GET", URL)
        HPR_HTTP_SEND MINE, 1
        @TAKE
        HPR_TASK_NEXT MINE
        PRINTFORML took {RESULT} %RESULTS%
        @WAITFOR
        HPR_TASK_WAIT MINE
        PRINTFORML waited {RESULT}
        @SHOW
        PRINTFORML shows {HPR_TASK_STATE(MINE)} <%HPR_TASK_TEXT(MINE)%>

        """;

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private HyperaGameHost Playing(string script, IPluginNetwork network) => Play(
        script, Header, new() { Network = network },
        [_kit.Plugin("net.one", Body, ["SEND(STR url)=SEND", "TAKE()=TAKE", "WAITFOR()=WAITFOR", "SHOW()=SHOW"], "#DIM MINE\n", fields: Reaches)]);

    [Fact]
    public void Undo_GivesBackTheAnswer_WithoutAskingAgain()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing(
            "@MAIN\nSEND \"https://api.example.com/\"\nINPUT\nTAKE\nTAKE\nINPUT\nTAKE\nSHOW\nINPUT\n", network);
        host.Engine.MaxUndoSteps = 5;
        StepToStop(host.Engine);
        TestCall call = network.Next().Start().Text("one");
        Answer(host.Engine, 1);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        call.Text("two");
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(host.Engine));
        string first = Lines(host.Engine);
        Assert.Contains("took 1 one\ntook 1 two", first, StringComparison.Ordinal);

        Assert.True(host.Engine.TryUndo());
        Assert.DoesNotContain("took", Lines(host.Engine), StringComparison.Ordinal);
        Answer(host.Engine, 1);
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(host.Engine));
        Assert.Equal(first, Lines(host.Engine));

        Answer(host.Engine, 1);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.False(call.Canceled.IsCancellationRequested);
        call.Text("three").End();
        WaitForTheEnd(host.Engine);
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(host.Engine));
        Assert.EndsWith("took 1 three\nshows 3 <>", Lines(host.Engine), StringComparison.Ordinal);
        Assert.Equal(1, network.Sent);
    }

    [Fact]
    public void Undo_StopsWhatWasSentSince()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing("@MAIN\nINPUT\nSEND \"https://api.example.com/\"\nINPUT\nWAITFOR\n", network);
        StepToStop(host.Engine);
        Answer(host.Engine, 1);
        StepToStop(host.Engine);
        TestCall gone = network.Next();
        Assert.True(host.Engine.TryUndo());
        Assert.True(gone.Canceled.WaitHandle.WaitOne(5000));
        Assert.Empty(host.Engine.GetTasks());
        Answer(host.Engine, 1);
        StepToStop(host.Engine);
        TestCall again = network.Next();
        gone.Start().Text("late").End();
        again.Start().Text("new").End();
        Answer(host.Engine, 1);
        Assert.Equal(EngineStepStatus.Completed, StepOverWaits(host.Engine));
        Assert.EndsWith("waited 3", Lines(host.Engine), StringComparison.Ordinal);
    }

    [Fact]
    public void Undo_InTheMiddleOfAWait_LeavesTheWait()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing("@MAIN\nINPUT\nSEND \"https://api.example.com/\"\nWAITFOR\n", network);
        StepToStop(host.Engine);
        Answer(host.Engine, 1);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Task waiting = host.Engine.WhenAsyncReady();
        Assert.True(host.Engine.TryUndo());
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
        Assert.Null(host.Engine.AsyncWait);
        Assert.True(SpinWait.SpinUntil(() => waiting.IsCompleted, 5000));
    }

    [Fact]
    public void ASaveState_InAWait_ComesBackAsAnInterruptedTask_WithWhatHadArrived()
    {
        var network = new TestNetwork();
        const string script = "@MAIN\nSEND \"https://api.example.com/\"\nTAKE\nWAITFOR\nSHOW\n";
        byte[] saved;
        using (HyperaGameHost host = Playing(script, network))
        {
            StepToStop(host.Engine);
            TestCall call = network.Next().Start().Text("one");
            WaitUntilReady(host.Engine);
            host.Engine.Step();
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
            call.Text("two");
            saved = host.Engine.ExportSaveState();
            Assert.Equal(EngineStepStatus.WaitingAsync, host.Engine.Status);
            call.End();
            Assert.EndsWith("waited 3\nshows 3 <two>", Finish(host), StringComparison.Ordinal);
        }

        using HyperaGameHost other = Playing(script, network);
        Assert.True(other.Engine.ImportSaveState(saved).Succeeded);
        Assert.Equal(EngineStepStatus.Running, other.Engine.Status);
        Assert.Equal("took 1 one", Lines(other.Engine));
        Assert.Equal(EngineStepStatus.Completed, StepToStop(other.Engine));
        Assert.Equal("took 1 one\nwaited -5\nshows -5 <two>", Lines(other.Engine));
        Assert.Equal(1, network.Sent);
    }

    [Fact]
    public void ASaveState_KeepsAnswersThatNobodyHasTakenYet()
    {
        var network = new TestNetwork { Answer = static call => call.Start(200, ("X-A", "b")).Text("one").Text("two") };
        const string script = "@MAIN\nSEND \"https://api.example.com/\"\nWAITFOR\nTAKE\nINPUT\nTAKE\nSHOW\n";
        using HyperaGameHost host = Playing(script, network);
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(host.Engine));
        byte[] saved = host.Engine.ExportSaveState();
        using HyperaGameHost other = Playing(script, new TestNetwork());
        Assert.True(other.Engine.ImportSaveState(saved).Succeeded);
        Answer(other.Engine, 0);
        Assert.EndsWith("took 1 two\nshows 3 <>", Finish(other), StringComparison.Ordinal);
    }

    [Fact]
    public void Loading_StopsWhatTheOldGameHadSent()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing("@MAIN\nINPUT\nSEND \"https://api.example.com/\"\nWAITFOR\n", network);
        StepToStop(host.Engine);
        byte[] saved = host.Engine.ExportSaveState();
        Answer(host.Engine, 1);
        StepToStop(host.Engine);
        TestCall call = network.Next();
        Assert.True(host.Engine.ImportSaveState(saved).Succeeded);
        Assert.True(call.Canceled.WaitHandle.WaitOne(5000));
        Assert.Empty(host.Engine.GetTasks());
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
    }

    [Theory]
    [InlineData("HPR_TASK_WAIT 1")]
    [InlineData("HPR_TASK_NEXT 1, 0")]
    [InlineData("HPR_TASK_WAITANY 0, 1")]
    [InlineData("HPR_STORE_LOAD \"a\"")]
    [InlineData("HPR_STORE_SAVE \"a\", \"b\"")]
    public void AnExpressionFunction_CannotWait_AndTheAuthorIsToldWhenItIsBuilt(string line)
    {
        PluginLoadResult loaded = _kit.Open("net.one", $"@ASKING\n#FUNCTION\n{line}\nRETURNF RESULT\n", ["INT ASKING()=ASKING"], fields: Reaches);
        Diagnostic problem = Assert.Single(loaded.Problems);
        Assert.Equal(("ERA1540", 3), (problem.Code, problem.Span.StartLine));
    }

    [Fact]
    public void AnExpressionFunction_MayStartTasksAndLookAtThem()
    {
        PluginPackage plugin = _kit.Plugin(
            "net.one",
            """
            @BEGIN_ASKING(URL)
            #FUNCTION
            #DIMS URL
            MINE = HPR_HTTP("GET", URL)
            HPR_HTTP_HEADER MINE, "X-A", "b"
            HPR_HTTP_SEND MINE
            RETURNF MINE
            @LOOK(ID)
            #FUNCTIONS
            #DIM ID
            RETURNF @"{HPR_TASK_STATE(ID)} %HPR_TASK_TEXT(ID)%"
            @FINISH_ASKING
            HPR_TASK_WAIT MINE

            """,
            ["INT BEGIN_ASKING(STR url)=BEGIN_ASKING", "STR LOOK(INT id)=LOOK", "FINISH_ASKING()=FINISH_ASKING"], "#DIM MINE\n", fields: Reaches);
        using HyperaGameHost host = Play(
            "@MAIN\nLOCAL = BEGIN_ASKING(\"https://api.example.com/\")\nFINISH_ASKING\nPRINTFORML %LOOK(LOCAL)% %STRFORM(\"%LOOK(LOCAL)%\")%\n",
            "#HPR_FUNC BEGIN_ASKING(STR url)\n#HPR_FUNCS LOOK(INT id)\n#HPR_INSTR FINISH_ASKING()\n",
            new() { Network = new TestNetwork { Answer = static c => c.Start().Text(c.Headers[0].Value) } }, [plugin]);
        Assert.Equal("3 b 3 b", Finish(host));
    }

    [Fact]
    public void TheSideConsole_DoesNotDisturbAWait()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing("@MAIN\nSEND \"https://api.example.com/\"\nWAITFOR\nSHOW\n", network);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        SideConsoleExecutionResult result = host.Engine.ExecuteSideConsole("PRINTL aside");
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(EngineStepStatus.WaitingAsync, host.Engine.Status);
        Assert.NotNull(host.Engine.AsyncWait);
        Assert.False(host.Engine.WhenAsyncReady().IsCompleted);
        network.Next().Start().Text("x").End();
        Assert.EndsWith("waited 3\nshows 3 <x>", Finish(host), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("QUIT")]
    [InlineData("BEGIN TITLE")]
    [InlineData("QUIT_AND_RESTART")]
    public void LeavingTheGame_StopsItsCalls(string way)
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing(
            $"@MAIN\nSEND \"https://api.example.com/\"\nINPUT\n{way}\n@SYSTEM_TITLE\nPRINTL title\nINPUT\n", network);
        StepToStop(host.Engine);
        TestCall call = network.Next();
        Answer(host.Engine, 1);
        StepToStop(host.Engine);
        Assert.True(call.Canceled.WaitHandle.WaitOne(5000));
        Assert.Empty(host.Engine.GetTasks());
    }

    [Fact]
    public void Checkpoints_AreNotTakenWhileATaskIsAwaited_AndTheGameKeepsItsStatus()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Playing("@MAIN\nINPUT\nSEND \"https://api.example.com/\"\nWAITFOR\nINPUT\nSHOW\n", network);
        StepToStop(host.Engine);
        Answer(host.Engine, 1);
        StepToStop(host.Engine);
        int before = host.Engine.UndoCount;
        network.Next().Start().Text("x").End();
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(host.Engine));
        Assert.Equal(before, host.Engine.UndoCount);
        Assert.True(host.Engine.TryUndo());
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
    }
}
