using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginTaskTests : IDisposable
{
    private const string Header = "#HPR_INSTR ASK(STR url)\n";

    private const string Ask = """
        @ASK(URL)
        #DIMS URL
        #DIM T
        T = HPR_HTTP("GET", URL)
        HPR_HTTP_SEND T
        HPR_TASK_WAIT T
        PRINTFORML {RESULT}:{RESULT:1} {HPR_HTTP_STATUS(T)} %HPR_TASK_TEXT(T)%%HPR_TASK_ERROR(T)%

        """;

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private HyperaGameHost Asking(string script, string body, PluginCapabilities? capabilities, string fields = Reaches) => Play(
        script, Header, capabilities, [_kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: fields)]);

    [Fact]
    public void AWait_SuspendsTheEngine_AndGoesOnWithTheAnswer()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nPRINTL before\nASK \"https://api.example.com/a?q=1\"\nPRINTL after\n", Ask, new() { Network = network });

        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.Equal(new PluginWaitInfo("net.one", CanSkip: false, Remaining: null), host.Engine.AsyncWait);
        Assert.Equal("before", Lines(host.Engine));
        TestCall call = network.Next();
        Assert.Equal(("GET", "https://api.example.com/a?q=1", "net.one"), (call.Exchange.Method, call.Exchange.Address.AbsoluteUri, call.Exchange.PluginId));
        Assert.Equal(EngineStepStatus.WaitingAsync, host.Engine.Step());
        Assert.False(host.Engine.WhenAsyncReady().IsCompleted);

        call.Start(201, ("X-Kind", "test")).Text("hel").Text("lo").End();
        Assert.Equal("before\n3:0 201 hello\nafter", Finish(host));
        Assert.Null(host.Engine.AsyncWait);
        Assert.True(host.Engine.WhenAsyncReady().IsCompleted);
        Assert.Equal(1, network.Sent);
    }

    [Fact]
    public void AWait_LeavesTheOpenLineOpen_AndShowsIt()
    {
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nPRINT Alice: \nASK \"https://api.example.com/\"\n", Ask, new() { Network = network });
        var frames = new List<string>();
        host.Engine.FrameReady += frame => frames.Add(frame.Reason + "|" + Lines(host.Engine));

        StepToStop(host.Engine);
        Assert.Equal(["WaitingAsync|Alice: "], frames);
        host.Engine.Step();
        Assert.Single(frames);
        network.Next().Start().Text("hi").End();
        Assert.Equal("Alice: 3:0 200 hi", Finish(host));
    }

    [Fact]
    public void AScriptThatPolls_KeepsRunningWhileTheAnswerIsOnItsWay()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            #DIM TURNS
            T = HPR_HTTP("GET", URL)
            PRINTFORML {HPR_TASK_STATE(T)}
            HPR_HTTP_SEND T
            WHILE HPR_TASK_STATE(T) == 2
                TURNS += 1
                INPUT
            WEND
            PRINTFORML {TURNS} {HPR_TASK_STATE(T)} %HPR_TASK_TEXT(T)%

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(EngineStepStatus.WaitingInput, StepToStop(host.Engine));
            Answer(host.Engine, i);
        }

        Assert.Equal(EngineStepStatus.WaitingInput, StepToStop(host.Engine));
        TestCall call = network.Next().Start().Text("late");
        call.End();
        WaitForTheEnd(host.Engine);
        Answer(host.Engine, 9);
        Assert.Equal("1\n4 3 late", string.Join('\n', Finish(host).Split('\n').Where(static l => l.Length > 1 || l == "1")));
    }

    [Fact]
    public void Pieces_ArriveOneByOne_WhileTheAnswerGrows()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("POST", URL)
            HPR_HTTP_BODY T, "{}"
            HPR_HTTP_SEND T, 1
            HPR_TASK_NEXT T
            WHILE RESULT
                PRINTFORML [%RESULTS%]
                HPR_TASK_NEXT T
            WEND
            PRINTFORML {HPR_TASK_STATE(T)} <%HPR_TASK_TEXT(T)%>

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        TestCall call = network.Next().Start();
        Assert.Equal("{}", call.Exchange.Body);
        Assert.Equal("application/json; charset=utf-8", call.Exchange.ContentType);
        foreach (string piece in new[] { "one", "two", "three" })
        {
            call.Text(piece);
            StepUntilShown(host.Engine, piece);
            Assert.Equal(EngineStepStatus.WaitingAsync, host.Engine.Status);
            Assert.EndsWith($"[{piece}]", Lines(host.Engine), StringComparison.Ordinal);
        }

        call.End();
        Assert.Equal("[one]\n[two]\n[three]\n3 <>", Finish(host));
    }

    [Fact]
    public void ServerSentEvents_ComeWithTheirNamesAndIds()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T, 2
            HPR_TASK_NEXT T
            WHILE RESULT
                PRINTFORML %RESULTS:1%/%RESULTS:2%=%HPR_JSON_GETS(RESULTS, "/t")%
                HPR_TASK_NEXT T
            WEND

            """;
        var network = new TestNetwork
        {
            Answer = static call => call.Start(200, ("Content-Type", "text/event-stream"))
                .Text(": hello\n\nid: 7\nevent: del").Text("ta\ndata: {\"t\":\r").Text("\ndata: \"x\"}\n\ndata: {\"t\":\"y\"}\n\ndata: cut off"),
        };
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        Assert.Equal("delta/7=x\nmessage/7=y", Finish(host));
    }

    [Fact]
    public void SeveralTasksRunAtOnce_AndWaitAnyTakesTheFirstThatHasSomething()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T, 3
            #DIM I
            FOR I, 0, 3
                T:I = HPR_HTTP("GET", @"%URL%{I}")
                HPR_HTTP_SEND T:I
            NEXT
            FOR I, 0, 3
                HPR_TASK_WAITANY -1, T:0, T:1, T:2
                PRINTFORML %HPR_TASK_TEXT(RESULT)%
                IF RESULT == T:0
                    T:0 = 0
                ELSEIF RESULT == T:1
                    T:1 = 0
                ELSE
                    T:2 = 0
                ENDIF
            NEXT
            HPR_TASK_WAITANY -1, T:0, T:1, T:2
            PRINTFORML {RESULT}

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        TestCall[] calls = [.. Enumerable.Range(0, 3).Select(_ => network.Next()).OrderBy(static c => c.Exchange.Address.AbsolutePath)];
        foreach (int i in new[] { 2, 0, 1 })
        {
            calls[i].Start().Text("answer " + i).End();
            StepUntilShown(host.Engine, "answer " + i);
        }

        Assert.Equal("answer 2\nanswer 0\nanswer 1\n0", Finish(host));
    }

    [Fact]
    public void AWaitWithATime_GoesOnWithoutTheAnswer_AndTheTaskGoesOnToo()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T, 500
            PRINTFORML {RESULT}:{RESULT:1}
            HPR_TASK_WAIT T, 0
            PRINTFORML {RESULT}:{RESULT:1}
            HPR_TASK_WAIT T
            PRINTFORML {RESULT}:{RESULT:1} %HPR_TASK_TEXT(T)%

            """;
        var time = new ManualTime();
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network, Time = time });
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.Equal(TimeSpan.FromMilliseconds(500), host.Engine.AsyncWait!.Remaining);
        TestCall call = network.Next();
        Func<bool> isReady = Ready(host.Engine);
        time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Equal(TimeSpan.FromMilliseconds(1), host.Engine.AsyncWait!.Remaining);
        host.Engine.Step();
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.False(isReady());
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(SpinWait.SpinUntil(isReady, 5000));
        host.Engine.Step();
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.Equal("2:1\n2:1", Lines(host.Engine));
        Assert.False(call.Canceled.IsCancellationRequested);
        call.Start().Text("done").End();
        Assert.Equal("2:1\n2:1\n3:0 done", Finish(host));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void ThePlayerSkipsAWait_OnlyWhereTheScriptAllowsIt(int skip, bool allowed)
    {
        string body = $$"""
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T, -1, {{skip}}
            PRINTFORML {RESULT}:{RESULT:1}

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        Assert.False(host.Engine.SkipAsyncWait());
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        Assert.Equal(allowed, host.Engine.AsyncWait!.CanSkip);
        Assert.Equal(allowed, host.Engine.SkipAsyncWait());
        if (!allowed)
        {
            network.Next().End();
        }

        Assert.Equal(allowed ? "2:2" : "3:0", Finish(host));
    }

    [Fact]
    public void ACanceledTask_StopsTheHost_AndKeepsWhatHasArrived()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T, 1
            HPR_TASK_NEXT T
            PRINTFORML %RESULTS%
            HPR_TASK_CANCEL T
            HPR_TASK_WAIT T
            PRINTFORML {RESULT} {HPR_TASK_STATE(T)} %HPR_TASK_TEXT(T)% %HPR_TASK_ERROR(T)%
            T = HPR_HTTP("GET", URL)
            HPR_TASK_CANCEL T
            HPR_HTTP_SEND T
            PRINTFORML {HPR_TASK_STATE(T)}

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        StepToStop(host.Engine);
        TestCall call = network.Next().Start().Text("first");
        WaitUntilReady(host.Engine);
        Assert.Equal("first\n-4 -4  The call was canceled.\n-4", Finish(host));
        Assert.True(call.Canceled.WaitHandle.WaitOne(5000));
        Assert.Equal(1, network.Sent);
    }

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "none", "https://api.example.com/", "-2:0 0 " },
        { "not allowed", "https://api.example.com/", "-2:0 0 " },
        { "", "https://other.example.com/", "-2:0 0 " },
        { "", "http://api.example.com/", "-2:0 0 " },
        { "", "https://api.example.com:444/", "-2:0 0 " },
        { "", "https://api.example.com@evil.example/", "-1:0 0 " },
        { "", "file:///etc/passwd", "-1:0 0 " },
        { "", "/etc/passwd", "-1:0 0 " },
        { "", "", "-1:0 0 " },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void ARequestThatIsRefused_EndsAtOnce_AndNeverReachesTheHost(string why, string address, string expected)
    {
        var network = new TestNetwork();
        PluginCapabilities? capabilities = why switch
        {
            "none" => null,
            "not allowed" => new() { Network = network, MayUseNetwork = static p => p.Id != "net.one" },
            _ => new() { Network = network },
        };
        using HyperaGameHost host = Asking(
            $"@MAIN\nASK \"{address}\"\n", Ask, capabilities);
        Assert.Equal(EngineStepStatus.Completed, StepToStop(host.Engine));
        string output = Lines(host.Engine);
        Assert.StartsWith(expected, output, StringComparison.Ordinal);
        Assert.True(output.Length > expected.Length + 5, output);
        Assert.Equal(0, network.Sent);
    }

    [Theory]
    [InlineData(true, "1")]
    [InlineData(false, "0")]
    public void TheGameKnowsWhetherPluginsHaveANetwork(bool has, string expected)
    {
        using HyperaGameHost host = Asking(
            "@MAIN\nPRINTFORML {HPR_ENV_NETWORK}\n", Ask, new() { Network = has ? new TestNetwork() : null });
        Assert.Equal(expected, Finish(host));
    }

    [Theory]
    [InlineData("\\{HPR_HTTP(\"GET\", URL)\\}")]
    [InlineData("\\%HPR_CFG_GETS(\"model\")\\%")]
    [InlineData("\\{HPR_CFG_GET(\"apiKey\")\\}")]
    public void TextThatIsRunAsCode_CannotUseWhatOnlyThePluginMay(string text)
    {
        string body = $"@ASK(URL)\n#DIMS URL\nLOCALS = {text}\nPRINTFORML %STRFORM(LOCALS)%\n";
        var network = new TestNetwork();
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network });
        Assert.Equal(EngineStepStatus.Faulted, StepToStop(host.Engine));
        Assert.Contains("ERA1939", host.Engine.FaultException!.Message, StringComparison.Ordinal);
        Assert.Equal(0, network.Sent);
    }

    [Fact]
    public void AnotherPluginAndTheGame_CannotTouchATask()
    {
        const string header = "#HPR_INSTR ASK(STR url)\n#HPR_FUNC LAST()\n#HPR_INSTR PEEK(INT t)\n";
        PluginPackage owner = _kit.Plugin(
            "net.one",
            "@ASK(URL)\n#DIMS URL\nMINE = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SEND MINE\nHPR_TASK_WAIT MINE\n@LAST\n#FUNCTION\nRETURNF MINE\n",
            ["ASK(STR url)=ASK", "INT LAST()=LAST"], "#DIM MINE\n", fields: Reaches);
        PluginPackage other = _kit.Plugin(
            "net.two",
            "@PEEK(T)\n#DIM T\nHPR_TASK_CANCEL T\nHPR_TASK_NEXT T\nPRINTFORML {RESULT} {HPR_TASK_STATE(T)} <%HPR_TASK_TEXT(T)%> {HPR_HTTP_STATUS(T)}\n",
            ["PEEK(INT t)=PEEK"], fields: Reaches);
        using HyperaGameHost host = Play(
            "@MAIN\nASK \"https://api.example.com/\"\nPEEK LAST()\n", header,
            new() { Network = new TestNetwork { Answer = static c => c.Start().Text("private") } }, [owner, other]);
        Assert.Equal("0 0 <> 0", Finish(host));
    }

    [Fact]
    public void TooManyTasksAtOnce_FailInsteadOfPilingUp()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            #DIM I
            #DIM RUNNING
            #DIM FAILED
            FOR I, 0, 6
                T = HPR_HTTP("GET", URL)
                HPR_HTTP_SEND T
                RUNNING += HPR_TASK_STATE(T) == 2
                FAILED += HPR_TASK_STATE(T) == -1
            NEXT
            PRINTFORML {RUNNING} {FAILED} %HPR_TASK_ERROR(T)%

            """;
        var network = new TestNetwork();
        using HyperaGameHost host = Asking(
            "@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network, Limits = new() { RunningTasks = 4 } });
        Assert.StartsWith("4 2 ", Finish(host), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AnAnswerWithoutEnd_IsStopped(int mode)
    {
        string body = $"@ASK(URL)\n#DIMS URL\n#DIM T\nT = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SEND T, {mode}\nHPR_TASK_WAIT T\nPRINTFORML {{RESULT}}\n";
        var network = new TestNetwork
        {
            Answer = static call =>
            {
                call.Start();
                while (true)
                {
                    call.Text("data: xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\n\n");
                }
            },
        };
        using HyperaGameHost host = Asking(
            "@MAIN\nASK \"https://api.example.com/\"\n", body, new() { Network = network, Limits = new() { AnswerBytes = 10_000 } });
        Assert.Equal("-6", Finish(host));
    }

    [Fact]
    public void ACallThatHangs_EndsWhenItsTimeIsOver_EvenIfTheHostDoesNotListen()
    {
        var time = new ManualTime();
        var network = new TestNetwork();
        using HyperaGameHost host = Asking(
            "@MAIN\nASK \"https://api.example.com/\"\n", Ask,
            new() { Network = network, Time = time, Limits = new() { CallTime = TimeSpan.FromSeconds(30) } });
        Assert.Equal(EngineStepStatus.WaitingAsync, StepToStop(host.Engine));
        TestCall call = network.Next();
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.StartsWith("-3:0 0 ", Finish(host), StringComparison.Ordinal);
        Assert.True(call.Canceled.IsCancellationRequested);
    }

    [Fact]
    public void WhatTheHostThrows_ReachesTheScriptOnlyByItsKind()
    {
        var network = new TestNetwork { Answer = static _ => throw new InvalidOperationException("token canary-1 in C:\\Users\\somebody") };
        using HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", Ask, new() { Network = network });
        string output = Finish(host);
        Assert.StartsWith("-1:0 0 ", output, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", output, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("T = HPR_HTTP(\"GET\", \"https://api.example.com/\")")]
    [InlineData("T = HPR_TASK_STATE(1)")]
    [InlineData("T = HPR_CFG_GET(\"a\")")]
    [InlineData("PRINTFORML %HPR_TASK_TEXT(1)%")]
    [InlineData("HPR_TASK_WAIT 1")]
    [InlineData("HPR_WS_SEND 1, \"a\"")]
    [InlineData("HPR_STORE_LOAD \"a\"")]
    public void GameCode_CannotUseTasks(string line)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", $"@MAIN\n#DIM T\n{line}\n");
        CompilationResult game = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: false);
        Assert.Contains(game.Diagnostics, static d => d.Code == "ERA1939" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void AnEngineThatIsDisposed_StopsItsCalls()
    {
        var network = new TestNetwork();
        HyperaGameHost host = Asking("@MAIN\nASK \"https://api.example.com/\"\n", Ask, new() { Network = network });
        StepToStop(host.Engine);
        TestCall call = network.Next();
        host.Dispose();
        Assert.True(call.Canceled.WaitHandle.WaitOne(5000));
    }
}
