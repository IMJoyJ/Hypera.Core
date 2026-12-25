using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginTaskReplayTests : IDisposable
{
    private const string Header = "#HPR_INSTR CHAT(STR url)\n#HPR_INSTR POLL()\n#HPR_INSTR KEEP()\n#HPR_INSTR TALK()\n";

    private const string Body = """
        @CHAT(URL)
        #DIMS URL
        MINE = HPR_HTTP("POST", URL)
        HPR_HTTP_SECRET MINE, "Authorization", "Bearer ", "apiKey"
        HPR_HTTP_BODY MINE, HPR_JSON_SET("", "/n", RAND(1000))
        HPR_HTTP_SEND MINE, 1
        HPR_TASK_NEXT MINE
        WHILE RESULT
            HPR_PRINT_STREAM RESULTS
            HPR_TASK_NEXT MINE
        WEND
        HPR_PRINT_STREAM_END
        PRINTFORML {HPR_HTTP_STATUS(MINE)} {HPR_TASK_STATE(MINE)} {RAND:1000}
        @POLL
        MINE = HPR_HTTP("GET", "https://api.example.com/poll")
        HPR_HTTP_SEND MINE
        WHILE HPR_TASK_STATE(MINE) == 2
            HPR_TASK_WAIT MINE, 5
            TURNS += RESULT:1
            IF RESULT:1 && TURNS == 1
                OTHER = HPR_HTTP("GET", "https://api.example.com/waited")
                HPR_HTTP_SEND OTHER
            ENDIF
        WEND
        PRINTFORML polled %HPR_TASK_TEXT(MINE)% {TURNS > 0}
        @KEEP
        HPR_STORE_SAVE "count", TOSTR(TURNS > 0)
        HPR_STORE_LOAD "count"
        PRINTFORML stored {RESULT} %RESULTS%
        @TALK
        MINE = HPR_HTTP("GET", "wss://api.example.com/talk")
        HPR_HTTP_SEND MINE
        HPR_WS_SEND MINE, "hello"
        HPR_TASK_NEXT MINE
        PRINTFORML heard %RESULTS%
        HPR_TASK_CANCEL MINE
        HPR_TASK_WAIT MINE
        PRINTFORML {RESULT}

        """;

    private const string Script = """
        @MAIN
        CHAT "https://api.example.com/chat"
        INPUT
        PRINTFORML in {RESULT}
        POLL
        INPUT
        KEEP
        INPUT
        TALK
        INPUT
        PRINTL end

        """;

    private const string Fields =
        "\"capabilities\":{\"network\":[\"api.example.com\"],\"storage\":true},\"config\":[{\"key\":\"apiKey\",\"type\":\"secret\"}]";

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private PluginPackage Chat(string body = Body) => _kit.Plugin(
        "net.chat", body, ["CHAT(STR url)=CHAT", "POLL()=POLL", "KEEP()=KEEP", "TALK()=TALK"], "#DIM MINE\n#DIM OTHER\n#DIM TURNS\n", fields: Fields);

    private static TestNetwork Service()
    {
        var waited = new ManualResetEventSlim();
        var network = new TestNetwork
        {
            Answer = call =>
            {
                string echo = call.Headers.IsEmpty ? "nothing" : call.Headers[0].Value["Bearer ".Length..];
                if (call.Exchange.IsSocket)
                {
                    call.Start(101);
                    foreach (string message in call.Said)
                    {
                        call.Message("echo " + message);
                    }

                    return;
                }

                if (call.Exchange.Address.AbsolutePath == "/waited")
                {
                    waited.Set();
                }
                else if (call.Exchange.Address.AbsolutePath == "/poll")
                {
                    waited.Wait(TimeSpan.FromSeconds(20));
                }

                call.Start(200, ("X-Echo", echo));
                foreach (string piece in new[] { "The quick ", echo[..5], echo[5..], " fox\njumps", " over" })
                {
                    call.Text(piece);
                    Thread.Sleep(5);
                }
            },
        };
        network.Secrets["net.chat/apiKey"] = "canary-7f3a9";
        return network;
    }

    private (ReplayTape Tape, string Output, string Digest) Record(PluginPackage plugin, int keyframeEvery = 10)
    {
        using HyperaGameHost host = Play(Script, Header, new() { Network = Service(), Storage = new TestStorage() }, [plugin]);
        using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions { KeyframeIntervalInputs = keyframeEvery });
        for (int i = 1; StepOverWaits(host.Engine) == EngineStepStatus.WaitingInput; i++)
        {
            Answer(host.Engine, i);
        }

        Assert.Null(host.Engine.FaultException);
        Assert.Equal(EngineStepStatus.Completed, host.Engine.Status);
        return (recorder.BuildTape(), Lines(host.Engine), host.Engine.ComputeDeterministicStateDigestHex());
    }

    [Fact]
    public void AReplay_ShowsTheSame_WithoutNetworkStorageOrTime()
    {
        PluginPackage plugin = Chat();
        (ReplayTape tape, string output, string digest) = Record(plugin);
        Assert.Contains("The quick *** fox\njumps over\n200 3 ", output, StringComparison.Ordinal);
        Assert.Contains("polled The quick nothing fox\njumps over 1", output, StringComparison.Ordinal);
        Assert.Contains("stored 1 1", output, StringComparison.Ordinal);
        Assert.Contains("heard echo hello\n-4", output, StringComparison.Ordinal);

        ReplayTape read = ReplayCodec.Deserialize(ReplayCodec.Serialize(tape));
        using HyperaGameHost host = Play(Script, Header, null, [plugin]);
        using var player = new ReplayPlayer(host.Engine, read);
        player.Initialize();
        ReplayRunResult result = player.RunToEnd();
        Assert.True(result.Succeeded, result.Divergence?.ToString());
        Assert.Equal(output, Lines(host.Engine));
        Assert.Equal(digest, host.Engine.ComputeDeterministicStateDigestHex());
    }

    [Fact]
    public void NoTape_HoldsTheSecret()
    {
        (ReplayTape tape, _, _) = Record(Chat());
        string all = System.Text.Encoding.Latin1.GetString(ReplayCodec.Serialize(tape, compressionLevel: 0))
            + string.Join('\n', tape.Events.Select(static e => e.StringValue + System.Text.Encoding.UTF8.GetString(e.BinaryPayload ?? [])));
        Assert.Contains("PluginConfig", string.Join(' ', tape.Events.Select(static e => e.Kind)), StringComparison.Ordinal);
        Assert.DoesNotContain("canary", all, StringComparison.Ordinal);
    }

    [Fact]
    public void SeekingToAnyInput_GivesWhatPlayingGives_AlsoInTheMiddleOfAnAnswer()
    {
        const string script = """
            @MAIN
            CHAT "https://api.example.com/chat"
            INPUT
            TAKE
            INPUT
            TAKE
            INPUT
            TAKE
            TAKE
            INPUT
            PRINTL end

            """;
        const string body = """
            @CHAT(URL)
            #DIMS URL
            MINE = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND MINE, 1
            @TAKE
            HPR_TASK_NEXT MINE
            PRINTFORML {RESULT} %RESULTS% {HPR_TASK_STATE(MINE)}

            """;
        const string header = "#HPR_INSTR CHAT(STR url)\n#HPR_INSTR TAKE()\n";
        PluginPackage plugin = _kit.Plugin("net.chat", body, ["CHAT(STR url)=CHAT", "TAKE()=TAKE"], "#DIM MINE\n", fields: Reaches);
        var states = new List<string>();
        string State(EmueraEngine engine) => engine.ComputeDeterministicStateDigestHex() + "\n" + Lines(engine);
        ReplayTape tape;
        using (HyperaGameHost host = Play(script, header, new() { Network = Service() }, [plugin]))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions { KeyframeIntervalInputs = 1 });
            for (int i = 1; StepOverWaits(host.Engine) == EngineStepStatus.WaitingInput; i++)
            {
                states.Add(State(host.Engine));
                Answer(host.Engine, i);
            }

            Assert.Null(host.Engine.FaultException);
            states.Add(State(host.Engine));
            tape = ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
        }

        Assert.True(tape.Keyframes.Count >= 3);
        foreach (int target in new[] { 4, 1, 3, 2, 0, 4 })
        {
            using HyperaGameHost host = Play(script, header, null, [plugin]);
            using var player = new ReplayPlayer(host.Engine, tape);
            player.Initialize();
            ReplaySeekResult sought = player.SeekToInputIndex(target);
            Assert.True(sought.Succeeded, sought.Divergence?.ToString());
            Assert.Equal(states[target], State(host.Engine));
            ReplayRunResult rest = player.RunToEnd();
            Assert.True(rest.Succeeded, rest.Divergence?.ToString());
            Assert.Equal(states[^1], State(host.Engine));
        }
    }

    [Fact]
    public void AReplay_NoticesAnotherRequest()
    {
        (ReplayTape tape, _, _) = Record(Chat());
        PluginPackage changed = Chat(Body.Replace("/poll", "/pool", StringComparison.Ordinal));
        using HyperaGameHost host = Play(Script, Header, null, [changed]);
        using var player = new ReplayPlayer(host.Engine, tape, new ReplayPlaybackOptions { AllowFingerprintMismatch = true, AllowPluginMismatch = true });
        player.Initialize();
        ReplayRunResult result = player.RunToEnd();
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Divergence);
    }

    [Fact]
    public void GoingOnLive_InterruptsWhatTheTapeHadLeftOpen()
    {
        const string script = "@MAIN\nCHAT \"https://api.example.com/chat\"\nINPUT\nPOLL\n";
        const string body = """
            @CHAT(URL)
            #DIMS URL
            MINE = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND MINE
            @POLL
            HPR_TASK_WAIT MINE
            PRINTFORML {RESULT}

            """;
        const string header = "#HPR_INSTR CHAT(STR url)\n#HPR_INSTR POLL()\n";
        PluginPackage plugin = _kit.Plugin("net.chat", body, ["CHAT(STR url)=CHAT", "POLL()=POLL"], "#DIM MINE\n", fields: Reaches);
        ReplayTape tape;
        using (HyperaGameHost host = Play(script, header, new() { Network = new TestNetwork() }, [plugin]))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            Assert.Equal(EngineStepStatus.WaitingInput, StepToStop(host.Engine));
            tape = recorder.BuildTape();
        }

        using HyperaGameHost again = Play(script, header, null, [plugin]);
        using (var player = new ReplayPlayer(again.Engine, tape))
        {
            player.Initialize();
            Assert.True(player.RunToEnd().Succeeded);
            player.DetachAndResumeLive();
        }

        Answer(again.Engine, 1);
        Assert.Equal("-5", Finish(again));
    }

    [Fact]
    public void GoingOnLive_UsesTheSettingsOfThePlayer_AlsoInTheMiddleOfATurn()
    {
        const string script = "@MAIN\nCHAT\n";
        const string header = "#HPR_INSTR CHAT()\n";
        const string body = """
            @CHAT
            #DIM T
            HPR_STORE_LOAD "talk"
            T = HPR_HTTP("GET", HPR_CFG_GETS("endpoint") + "/chat")
            HPR_HTTP_SECRET T, "Authorization", "Bearer ", "apiKey"
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T
            PRINTFORML {RESULT}

            """;
        const string fields = """
            "capabilities":{"network":["config:endpoint"],"storage":true},
            "config":[{"key":"endpoint","type":"string","default":"https://api.example.com"},{"key":"apiKey","type":"secret"}]
            """;
        PluginPackage plugin = _kit.Plugin("net.chat", body, ["CHAT()=CHAT"], fields: fields);
        PluginConfigValues At(string address) => PluginConfigValues.Empty.With(plugin.Manifest, "endpoint", address);
        ReplayTape tape;
        var never = new TestStorage { Gate = new TaskCompletionSource().Task };
        using (HyperaGameHost host = Play(script, header, new() { Network = new TestNetwork(), Storage = never }, [plugin], At("https://tape.example.net")))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
            tape = recorder.BuildTape();
        }

        var asked = new List<string>();
        var network = new TestNetwork
        {
            Answer = call =>
            {
                asked.Add(call.Exchange.Address + " " + call.Headers.Single().Value);
                call.Start();
            },
        };
        network.Secrets["net.chat/apiKey"] = "canary-7f3a9";
        using HyperaGameHost again = Play(
            script, header, new() { Network = network, Storage = new TestStorage() }, [plugin], At("https://mine.example.org"));
        using (var player = new ReplayPlayer(again.Engine, tape))
        {
            player.Initialize();
            Assert.True(player.RunToEnd().Succeeded);
            player.DetachAndResumeLive();
        }

        Assert.Equal("3", Finish(again));
        Assert.Equal(["https://mine.example.org/chat Bearer canary-7f3a9"], asked);
    }

    [Fact]
    public void ATapeThatEndsInsideAWait_Ends()
    {
        PluginPackage plugin = Chat();
        ReplayTape tape;
        var network = new TestNetwork();
        using (HyperaGameHost host = Play(Script, Header, new() { Network = network }, [plugin]))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
            network.Next().Start().Text("half");
            WaitUntilReady(host.Engine);
            host.Engine.Step();
            Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
            tape = recorder.BuildTape();
        }

        using HyperaGameHost again = Play(Script, Header, null, [plugin]);
        using var player = new ReplayPlayer(again.Engine, tape);
        player.Initialize();
        ReplayRunResult result = player.RunToEnd();
        Assert.True(result.Succeeded, result.Divergence?.ToString());
        Assert.Equal("half", Lines(again.Engine));
    }
}
