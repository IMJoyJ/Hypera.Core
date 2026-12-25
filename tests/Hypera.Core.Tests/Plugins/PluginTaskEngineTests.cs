using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginTaskEngineTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private PluginPackage Probe(string body, params string[] instructions) =>
        _kit.Plugin("net.one", body, instructions, "#DIM MINE\n#DIM OTHER\n", fields: Reaches);

    [Fact]
    public void WaitAny_WithTheSameTaskTwice_GivesEachPieceOnce()
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE, 1
            HPR_TASK_WAITANY -1, MINE, MINE
            HPR_TASK_WAIT MINE
            PRINTFORML {RESULT} [%HPR_TASK_TEXT(MINE)%]

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Play("@MAIN\nGO\n", "#HPR_INSTR GO()\n", new() { Network = network }, [Probe(body, "GO()=GO")]);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
        TestCall call = network.Next().Start().Text("one ");
        WaitUntilReady(engine);
        engine.Step(100_000);
        call.Text("two");
        call.End();
        Assert.True(SpinWait.SpinUntil(() => { engine.Step(100_000); return engine.Status == EngineStepStatus.Completed; }, TimeSpan.FromSeconds(10)), "stuck in " + engine.Status);
        Assert.Equal("3 [one two]", Lines(engine));
    }

    [Fact]
    public void WaitAny_WithATaskThatHasEnded_GivesItAtOnce_AndOtherwiseStaysPending()
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE
            HPR_TASK_WAIT MINE
            HPR_TASK_NEXT MINE
            OTHER = HPR_HTTP("GET", "https://api.example.com/b")
            HPR_HTTP_SEND OTHER, 1
            HPR_TASK_WAITANY -1, OTHER, MINE
            PRINTFORML {RESULT == MINE}
            HPR_TASK_WAITANY -1, OTHER
            PRINTFORML {RESULT == OTHER} [%HPR_TASK_TEXT(OTHER)%]

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Play("@MAIN\nGO\n", "#HPR_INSTR GO()\n", new() { Network = network }, [Probe(body, "GO()=GO")]);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
        network.Next().Start().Text("first").End();
        StepUntilShown(engine, "1");
        TestCall other = network.Next();
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
        Task ready = engine.WhenAsyncReady();
        Assert.False(ready.IsCompleted);
        other.Start().Text("second");
        Assert.Equal("1\n1 [second]", Finish(host));
        Assert.True(SpinWait.SpinUntil(() => ready.IsCompleted, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void DetachingInsideAWait_ThenWhenAsyncReady_Completes()
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE
            HPR_TASK_WAIT MINE
            PRINTFORML {RESULT}

            """;
        PluginPackage plugin = Probe(body, "GO()=GO");
        ReplayTape tape;
        using (HyperaGameHost host = Play("@MAIN\nGO\n", "#HPR_INSTR GO()\n", new() { Network = new TestNetwork() }, [plugin]))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
            tape = recorder.BuildTape();
        }

        using HyperaGameHost again = Play("@MAIN\nGO\n", "#HPR_INSTR GO()\n", null, [plugin]);
        using var player = new ReplayPlayer(again.Engine, tape);
        player.Initialize();
        Assert.True(player.RunToEnd().Succeeded);
        player.DetachAndResumeLive();
        Assert.Equal(EngineStepStatus.WaitingAsync, again.Engine.Status);
        Task ready = again.Engine.WhenAsyncReady();
        Assert.True(SpinWait.SpinUntil(() => ready.IsCompleted, TimeSpan.FromSeconds(5)), "WhenAsyncReady never completes");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void AReplay_WithDefaultLimits_OfARecordingWithOtherLimits_ShowsTheSame(int kept)
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE
            HPR_TASK_WAIT MINE
            OTHER = HPR_HTTP("GET", "https://api.example.com/b")
            PRINTFORML {HPR_TASK_STATE(MINE)}

            """;
        PluginPackage plugin = Probe(body, "GO()=GO");
        var network = new TestNetwork { Answer = static call => call.Start().Text("x") };
        ReplayTape tape;
        string recorded;
        using (HyperaGameHost host = Play("@MAIN\nGO\n", "#HPR_INSTR GO()\n", new() { Network = network, Limits = new() { KeptTasks = kept } }, [plugin]))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            recorded = Finish(host);
            tape = recorder.BuildTape();
        }

        using HyperaGameHost again = Play("@MAIN\nGO\n", "#HPR_INSTR GO()\n", null, [plugin]);
        using var player = new ReplayPlayer(again.Engine, tape);
        player.Initialize();
        ReplayRunResult result = player.RunToEnd();
        Assert.True(result.Succeeded, result.Divergence?.ToString());
        Assert.Equal(recorded, Lines(again.Engine));
    }

    [Fact]
    public void ASideConsoleThatIsCutOffInASave_DoesNotEatTheNextSave()
    {
        const string body = """
            @KEEP(TEXT)
            #DIMS TEXT
            HPR_STORE_SAVE "k", TEXT

            """;
        var storage = new TestStorage();
        var gate = new TaskCompletionSource();
        storage.Gate = gate.Task;
        const string script = "@MAIN\nINPUT\nKEEP \"new\"\n";
        using HyperaGameHost host = Play(script, "#HPR_INSTR KEEP(STR text)\n", new() { Storage = storage }, [Probe(body, "KEEP(STR text)=KEEP")]);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingInput, StepToStop(engine));
        SideConsoleExecutionResult side = engine.ExecuteSideConsole("KEEP \"old\"");
        Assert.True(side.InterruptedByInteractiveOrFlow, side.ErrorMessage);
        Answer(engine, 1);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
        gate.SetResult();
        Finish(host);
        Assert.Equal("new", storage.Texts.Values.Single());
    }

    [Fact]
    public void ASaveState_AfterAStreamedLineWithEffectsWasCleared_Loads()
    {
        const string script = """
            @MAIN
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HTML_PRINT "Alice says ", 1
            HPR_TEXT_OUTLINE 0, 0
            HPR_PRINT_STREAM "hello"
            CLEARLINE 1
            INPUT

            """;
        using HyperaGameHost host = Play(script, null, null, []);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingInput, StepToStop(engine));
        byte[] bytes = engine.ExportSaveState(new SaveStateCaptureOptions());
        SaveStateRestoreResult result = engine.ImportSaveState(bytes, null);
        Assert.True(result.Succeeded, result.ErrorMessage);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void SeveralTasks_PolledWaitedCanceled_ReplayTheSame(int seed, bool digests)
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE, 1
            OTHER = HPR_HTTP("GET", "https://api.example.com/b")
            HPR_HTTP_SEND OTHER, 1
            @TURN
            FOR TURNNO, 0, 40
                SELECTCASE RAND(8)
                    CASE 0
                        PRINTFORM s{HPR_TASK_STATE(MINE)};
                    CASE 1
                        HPR_TASK_NEXT OTHER, 0
                        PRINTFORM n{RESULT}%RESULTS%;
                    CASE 2
                        HPR_TASK_NEXT MINE, 3
                        PRINTFORM m{RESULT}{RESULT:1}%RESULTS%;
                    CASE 3
                        HPR_TASK_WAITANY 2, MINE, OTHER
                        PRINTFORM a{RESULT == MINE}{RESULT == OTHER};
                    CASE 4
                        PRINTFORM t%HPR_TASK_TEXT(OTHER)%;
                    CASE 5
                        HPR_TASK_WAIT OTHER, 1
                        PRINTFORM w{RESULT}{RESULT:1};
                    CASE 6
                        IF RAND(6) == 0
                            HPR_TASK_CANCEL OTHER
                        ENDIF
                    CASE 7
                        HPR_TASK_NEXT MINE
                        PRINTFORM f{RESULT}%RESULTS%;
                ENDSELECT
            NEXT
            PRINTL

            """;
        const string script = "@MAIN\nGO\nINPUT\nTURN\nINPUT\nTURN\nINPUT\nTURN\nINPUT\nPRINTL end\n";
        const string header = "#HPR_INSTR GO()\n#HPR_INSTR TURN()\n";
        PluginPackage plugin = _kit.Plugin("net.one", body, ["GO()=GO", "TURN()=TURN"], "#DIM MINE\n#DIM OTHER\n#DIM TURNNO\n", fields: Reaches);
        var network = new TestNetwork
        {
            Answer = call =>
            {
                var random = new Random(seed * 31 + call.Exchange.Address.AbsolutePath[1]);
                call.Start();
                for (int i = 0; i < 25; i++)
                {
                    Thread.Sleep(random.Next(4));
                    call.Text(i + ",");
                }
            },
        };
        ReplayTape tape;
        string output;
        using (HyperaGameHost host = Play(script, header, new() { Network = network }, [plugin]))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions { KeyframeIntervalInputs = 1, CaptureStateDigests = digests });
            for (int i = 1; StepOverWaits(host.Engine) == EngineStepStatus.WaitingInput; i++)
            {
                Thread.Sleep(seed);
                Answer(host.Engine, i);
            }

            Assert.Null(host.Engine.FaultException);
            output = Lines(host.Engine);
            tape = ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
        }

        foreach (ReplayTape played in new[] { tape, tape.TrimForMinimalRepro(2), tape.TrimForMinimalRepro(1) })
        {
            using HyperaGameHost again = Play(script, header, null, [plugin]);
            using var player = new ReplayPlayer(again.Engine, played);
            player.Initialize();
            ReplayRunResult result = player.RunToEnd();
            Assert.True(result.Succeeded, result.Divergence?.ToString());
            Assert.Equal(output, Lines(again.Engine));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void UndoAndLoadingWhileCallsRun_NeverLeaveAWaitThatCannotEnd(int seed)
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE, 1
            OTHER = HPR_HTTP("GET", "wss://api.example.com/b")
            HPR_HTTP_SEND OTHER
            @TURN
            HPR_WS_SEND OTHER, "x"
            HPR_TASK_NEXT MINE, 2
            PRINTFORM %RESULTS%
            HPR_TASK_WAITANY 3, MINE, OTHER
            HPR_TASK_NEXT OTHER, 1
            HPR_STORE_SAVE "k", "v"
            HPR_STORE_LOAD "k"
            HPR_TASK_WAIT MINE, 4
            HPR_PRINT_STREAM TOSTR(RESULT)
            HPR_TASK_WAIT MINE
            PRINTFORML end {RESULT}

            """;
        const string script = "@MAIN\nGO\nWHILE 1\nINPUT\nTURN\nWEND\n";
        const string header = "#HPR_INSTR GO()\n#HPR_INSTR TURN()\n";
        PluginPackage plugin = _kit.Plugin("net.one", body, ["GO()=GO", "TURN()=TURN"], "#DIM MINE\n#DIM OTHER\n", fields: Reaches);
        var network = new TestNetwork
        {
            Answer = call =>
            {
                call.Start(call.Exchange.IsSocket ? 101 : 200);
                for (int i = 0; i < 20 && !call.Canceled.IsCancellationRequested; i++)
                {
                    Thread.Sleep(3);
                    if (call.Exchange.IsSocket)
                    {
                        call.Message("m");
                    }
                    else
                    {
                        call.Text("p");
                    }
                }
            },
        };
        using HyperaGameHost host = Play(script, header, new() { Network = network, Storage = new TestStorage() }, [plugin]);
        EmueraEngine engine = host.Engine;
        engine.MaxUndoSteps = 5;
        var random = new Random(seed);
        var saved = new List<byte[]>();
        for (int step = 0; step < 600; step++)
        {
            switch (random.Next(12))
            {
                case 0:
                    saved.Add(engine.ExportSaveState(new SaveStateCaptureOptions()));
                    break;
                case 1 when saved.Count > 0:
                    SaveStateRestoreResult result = engine.ImportSaveState(saved[random.Next(saved.Count)], null);
                    Assert.True(result.Succeeded, result.ErrorMessage);
                    break;
                case 2:
                    engine.TryUndo();
                    break;
                case 3 when random.Next(10) == 0:
                    engine.CancelTasks();
                    break;
                default:
                    if (engine.Status == EngineStepStatus.WaitingInput)
                    {
                        Answer(engine, 1);
                    }
                    else if (engine.Status == EngineStepStatus.WaitingAsync)
                    {
                        if (engine.AsyncWait!.Remaining is null || random.Next(2) == 0)
                        {
                            Task ready = engine.WhenAsyncReady();
                            Assert.True(SpinWait.SpinUntil(() => ready.IsCompleted, TimeSpan.FromSeconds(10)), $"hang at step {step}");
                        }

                        engine.Step(random.Next(1, 200));
                    }
                    else
                    {
                        engine.Step(random.Next(1, 20));
                    }

                    break;
            }

            Assert.True(engine.FaultException is null, engine.FaultException?.ToString());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ARecordingThatStartsInTheMiddleOfAnAnswer_ReplaysTheSame(int stepsBefore)
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE, 1
            @TAKE
            HPR_TASK_NEXT MINE
            PRINTFORM %RESULTS%
            HPR_TASK_NEXT MINE, 1000
            PRINTFORM %RESULTS%
            HPR_TASK_WAIT MINE
            PRINTFORML {RESULT} [%HPR_TASK_TEXT(MINE)%]

            """;
        const string script = "@MAIN\nGO\nTAKE\n";
        const string header = "#HPR_INSTR GO()\n#HPR_INSTR TAKE()\n";
        PluginPackage plugin = _kit.Plugin("net.one", body, ["GO()=GO", "TAKE()=TAKE"], "#DIM MINE\n", fields: Reaches);
        var network = new TestNetwork();
        ReplayTape tape;
        string output;
        using (HyperaGameHost host = Play(script, header, new() { Network = network }, [plugin]))
        {
            EmueraEngine engine = host.Engine;
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
            TestCall call = network.Next().Start().Text("a").Text("b").Text("c");
            for (int i = 0; i < stepsBefore; i++)
            {
                engine.Step(1);
            }

            using var recorder = new ReplayRecorder(engine);
            call.Text("d");
            call.End();
            Finish(host);
            output = Lines(engine);
            tape = ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
        }

        using HyperaGameHost again = Play(script, header, null, [plugin]);
        using var player = new ReplayPlayer(again.Engine, tape);
        player.Initialize();
        ReplayRunResult result = player.RunToEnd();
        Assert.True(result.Succeeded, result.Divergence?.ToString());
        Assert.Equal(output, Lines(again.Engine));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARequestThatIsSentAgainAfterGoingBack_GetsItsOwnAnswer(bool load)
    {
        const string body = """
            @PREPARE
            MINE = HPR_HTTP("POST", "https://api.example.com/a")
            @ASK(TEXT)
            #DIMS TEXT
            HPR_HTTP_BODY MINE, TEXT
            HPR_HTTP_SEND MINE
            HPR_TASK_WAIT MINE
            PRINTFORML {RESULT} %HPR_TASK_TEXT(MINE)%

            """;
        const string script = "@MAIN\nPREPARE\nINPUT\nASK TOSTR(RESULT)\nINPUT\n";
        var network = new TestNetwork();
        using HyperaGameHost host = Play(
            script, "#HPR_INSTR PREPARE()\n#HPR_INSTR ASK(STR text)\n", new() { Network = network },
            [Probe(body, "PREPARE()=PREPARE", "ASK(STR text)=ASK")]);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingInput, StepToStop(engine));
        byte[] saved = engine.ExportSaveState(new SaveStateCaptureOptions());
        Answer(engine, 1);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
        TestCall first = network.Next().Start().Text("answer to 1");
        first.End();
        StepOverWaits(engine);
        Assert.Contains("3 answer to 1", Lines(engine), StringComparison.Ordinal);

        if (load)
        {
            Assert.True(engine.ImportSaveState(saved, null).Succeeded);
        }
        else
        {
            Assert.True(engine.TryUndo());
        }

        Answer(engine, 2);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
        TestCall second = network.Next().Start().Text("answer to 2");
        second.End();
        StepOverWaits(engine);
        Assert.Contains("3 answer to 2", Lines(engine), StringComparison.Ordinal);
    }

    [Fact]
    public void ASaveState_AfterAnOutlinedStreamedLineLeftTheLog_Loads()
    {
        const string script = """
            @MAIN
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HTML_PRINT "Alice says ", 1
            HPR_TEXT_OUTLINE 0, 0
            HPR_PRINT_STREAM "hello"
            FOR LOCAL, 0, 600
                PRINTL x
            NEXT
            INPUT

            """;
        using HyperaGameHost host = LinkerTestKit.Game(script, runtime: RuntimeOptions.Default with { MaxLog = 500 });
        LinkerTestKit.Start(host);
        EmueraEngine engine = host.Engine;
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        byte[] bytes = engine.ExportSaveState(new SaveStateCaptureOptions());
        SaveStateRestoreResult result = engine.ImportSaveState(bytes, null);
        Assert.True(result.Succeeded, result.ErrorMessage);
    }

    [Fact]
    public void AReplay_WithSkipsAndSettingsThatChangeBetweenInputs_ShowsTheSame()
    {
        const string body = """
            @GO
            MINE = HPR_HTTP("GET", "https://api.example.com/a")
            HPR_HTTP_SEND MINE
            @TURN
            HPR_TASK_WAIT MINE, -1, 1
            PRINTFORML {RESULT} {RESULT:1} %HPR_CFG_GETS("name")%

            """;
        const string script = "@MAIN\nGO\nTURN\nINPUT\nTURN\nINPUT\nTURN\n";
        const string header = "#HPR_INSTR GO()\n#HPR_INSTR TURN()\n";
        const string fields = "\"capabilities\":{\"network\":[\"api.example.com\"]},\"config\":[{\"key\":\"name\",\"type\":\"string\",\"default\":\"d\"}]";
        PluginPackage plugin = _kit.Plugin("net.one", body, ["GO()=GO", "TURN()=TURN"], "#DIM MINE\n", fields: fields);
        ReplayTape tape;
        string output;
        using (HyperaGameHost host = Play(script, header, new() { Network = new TestNetwork() }, [plugin]))
        {
            EmueraEngine engine = host.Engine;
            using var recorder = new ReplayRecorder(engine, new ReplayRecordingOptions { KeyframeIntervalInputs = 1 });
            for (int i = 1; i < 4; i++)
            {
                Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(engine));
                Assert.True(engine.SkipAsyncWait());
                engine.Step(100_000);
                if (StepToStop(engine) != EngineStepStatus.WaitingInput)
                {
                    break;
                }

                engine.PluginConfig = PluginConfigValues.Empty.With(plugin.Manifest, "name", "n" + i);
                Answer(engine, i);
            }

            Assert.Null(engine.FaultException);
            output = Lines(engine);
            tape = ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
        }

        Assert.Contains("2 2 n2", output, StringComparison.Ordinal);
        foreach (ReplayTape played in new[] { tape, tape.TrimForMinimalRepro(1) })
        {
            using HyperaGameHost again = Play(script, header, null, [plugin]);
            using var player = new ReplayPlayer(again.Engine, played);
            player.Initialize();
            ReplayRunResult result = player.RunToEnd();
            Assert.True(result.Succeeded, result.Divergence?.ToString());
            Assert.Equal(output, Lines(again.Engine));
        }
    }

    [Fact]
    public void AWait_InEventsShopTitleAndTryCallForm_EndsAndStreamsInOrder()
    {
        const string body = """
            @ASK(NAME)
            #DIMS NAME
            #DIM T
            T = HPR_HTTP("GET", "https://api.example.com/" + NAME)
            HPR_HTTP_SEND T, 1
            SKIPDISP 0
            REDRAW 0
            HPR_TASK_NEXT T
            WHILE RESULT
                HPR_PRINT_STREAM RESULTS
                HPR_TASK_NEXT T
            WEND
            HPR_PRINT_STREAM_END
            FORCEWAIT

            """;
        const string script = """
            @SYSTEM_TITLE
            ASK "title"
            BEGIN SHOP
            @EVENTSHOP
            #PRI
            ASK "pri"
            @EVENTSHOP
            #LATER
            ASK "later"
            @SHOW_SHOP
            TRYCCALLFORM SUB_%"X"%
            CATCH
            ENDCATCH
            QUIT
            @SUB_X
            ASK "form"

            """;
        const string header = "#HPR_INSTR ASK(STR name)\n";
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR name)=ASK"], fields: Reaches);
        var network = new TestNetwork
        {
            Answer = static call =>
            {
                call.Start();
                foreach (char letter in call.Exchange.Address.AbsolutePath[1..])
                {
                    Thread.Sleep(3);
                    call.Text(letter.ToString());
                }
            },
        };
        using HyperaGameHost host = Play(script, header, new() { Network = network }, [plugin]);
        EmueraEngine engine = host.Engine;
        engine.InternalCallStack.Clear();
        engine.StartSystemFlow();
        for (int i = 0; i < 20 && StepOverWaits(engine) == EngineStepStatus.WaitingInput; i++)
        {
            Answer(engine);
        }

        Assert.Null(engine.FaultException);
        Assert.Equal("title\npri\nlater\nform", Lines(engine));
    }

    [Theory]
    [InlineData("CALL")]
    [InlineData("CALLFORM")]
    [InlineData("TRYCALLFORM")]
    public void AWaitInAWrapper_HoldsUpOnlyTheCallThatItWraps(string call)
    {
        const string body = """
            @ON_LINE(TEXT)
            #DIMS TEXT
            #DIM T
            T = HPR_HTTP("GET", "https://api.example.com/" + TEXT)
            HPR_HTTP_SEND T, 1
            HPR_CALL_BASE
            HPR_TASK_NEXT T
            WHILE RESULT
                HPR_PRINT_STREAM RESULTS
                HPR_TASK_NEXT T
            WEND

            """;
        PluginPackage plugin = _kit.Plugin(
            "net.one", body, [], fields: Reaches, wraps: ["PRINTL=ON_LINE"]);
        var network = new TestNetwork
        {
            Answer = static c => c.Start().Text("(").Text(c.Exchange.Address.AbsolutePath[1..]).Text(")"),
        };
        using HyperaGameHost host = Play(
            $"@MAIN\nPRINTL one\n{call} SUB\nPRINTFORML {{RESULT}}\n@SUB\nPRINTL two\nRETURN 7\n", null, new() { Network = network }, [plugin]);
        Assert.Equal("one\n(one)\ntwo\n(two)\n7\n(7)", Finish(host));
    }

    [Fact]
    public void TwoPluginsThatStreamInTurn_KeepTheirLinesApart()
    {
        const string body = """
            @SAY(TEXT)
            #DIMS TEXT
            HPR_PRINT_STREAM TEXT
            HPR_PRINT_STREAM TEXT
            HPR_PRINT_STREAM_END

            """;
        PluginPackage[] plugins =
        [
            _kit.Plugin("net.one", body, ["ONE(STR text)=SAY"], fields: Reaches),
            _kit.Plugin("net.two", body, ["TWO(STR text)=SAY"], fields: Reaches),
        ];
        using HyperaGameHost host = Play(
            "@MAIN\nONE \"a\"\nTWO \"b\"\nONE \"c\"\nPRINTFORML {LINECOUNT}\n", "#HPR_INSTR ONE(STR text)\n#HPR_INSTR TWO(STR text)\n", null, plugins);
        Assert.Equal("aa\nbb\ncc\n3", Finish(host));
    }

    [Fact]
    public void AnswersThatArriveAfterTheEngineIsGone_AreIgnored()
    {
        var network = new TestNetwork();
        HyperaGameHost host = Play(
            "@MAIN\nGO\n", "#HPR_INSTR GO()\n", new() { Network = network },
            [Probe("@GO\nMINE = HPR_HTTP(\"GET\", \"https://api.example.com/a\")\nHPR_HTTP_SEND MINE, 1\nHPR_TASK_WAIT MINE\n", "GO()=GO")]);
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        TestCall call = network.Next().Start().Text("a");
        Task ready = host.Engine.WhenAsyncReady();
        host.Dispose();
        call.Text("b");
        call.Fail(new IOException());
        Assert.True(SpinWait.SpinUntil(() => ready.IsCompleted && call.Canceled.IsCancellationRequested, TimeSpan.FromSeconds(10)));
    }
}
