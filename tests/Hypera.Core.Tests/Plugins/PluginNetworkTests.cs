using System.Text;
using Hypera.Audio;
using Hypera.Configuration;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.Tests.Compiler;
using ZstdSharp;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginNetworkTests : IDisposable
{
    private const string Canary = "canary-7f3a9";
    private const string Header = "#HPR_INSTR ASK(STR url)\n";
    private const string Script = "@MAIN\nASK \"https://api.example.com/start\"\n";

    private const string Fields = """
        "capabilities":{"network":["api.example.com","*.cdn.example.com","http://127.0.0.1:8080","config:endpoint"]},
        "config":[
        {"key":"endpoint","type":"string","default":""},
        {"key":"apiKey","type":"secret","hosts":["api.example.com","one.cdn.example.com"]},
        {"key":"narrow","type":"secret","hosts":["one.cdn.example.com"]}]
        """;

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private (HyperaGameHost Host, PluginPackage Plugin) Asking(string setUp, TestNetwork network, string script = Script, int mode = 0, string? endpoint = null)
    {
        PluginPackage plugin = _kit.Plugin(
            "net.one",
            $"@ASK(URL)\n#DIMS URL\n#DIM T\nT = HPR_HTTP(\"POST\", URL)\nHPR_HTTP_BODY T, \"body\"\n{setUp}\nHPR_HTTP_SEND T, {mode}\nHPR_TASK_WAIT T\n"
            + "PRINTFORML {RESULT} {HPR_HTTP_STATUS(T)} [%HPR_TASK_TEXT(T)%] %HPR_TASK_ERROR(T)%\n",
            ["ASK(STR url)=ASK"], fields: Fields);
        PluginConfigValues config = endpoint is null ? PluginConfigValues.Empty : PluginConfigValues.Empty.With(plugin.Manifest, "endpoint", endpoint);
        return (Play(script, Header, new() { Network = network }, [plugin], config), plugin);
    }

    private static TestNetwork With(Action<TestCall> answer)
    {
        var network = new TestNetwork { Answer = answer };
        network.Secrets["net.one/apiKey"] = Canary;
        network.Secrets["net.one/narrow"] = Canary;
        return network;
    }

    [Theory]
    [InlineData("https://one.cdn.example.com/a", true)]
    [InlineData("https://one.two.cdn.example.com/a", true)]
    [InlineData("http://127.0.0.1:8080/a", true)]
    [InlineData("http://127.0.0.1/a", false)]
    [InlineData("https://cdn.example.com/a", false)]
    [InlineData("https://mine.example.org/v1/chat", true)]
    [InlineData("https://mine.example.org:8443/v1/chat", false)]
    public void OnlyListedPlaces_AndTheOneThePlayerTypedIn_AreReached(string address, bool reached)
    {
        TestNetwork network = With(static c => c.Start());
        (HyperaGameHost host, _) = Asking("", network, $"@MAIN\nASK \"{address}\"\n", endpoint: "https://mine.example.org/v1");
        using (host)
        {
            Assert.StartsWith(reached ? "3 200" : "-2 0", Finish(host), StringComparison.Ordinal);
            Assert.Equal(reached ? 1 : 0, network.Sent);
        }
    }

    [Fact]
    public void ASecret_GoesIntoTheHeader_AndNowhereElse()
    {
        string? sent = null;
        TestNetwork network = With(c =>
        {
            sent = string.Join('|', c.Headers.Select(static h => h.Key + "=" + h.Value));
            c.Start(401, ("X-You-Sent", "Bearer " + Canary), ("Set-Cookie", "a=" + Canary)).Text("wrong key canary").Text("-7f3a9!");
        });
        foreach (int mode in new[] { 0, 1, 2, 3 })
        {
            (HyperaGameHost host, _) = Asking(
                "HPR_HTTP_HEADER T, \"X-Plain\", \"1\"\nHPR_HTTP_SECRET T, \"Authorization\", \"Bearer \", \"apiKey\"", network, mode: mode);
            using (host)
            {
                string output = Finish(host);
                Assert.Equal("X-Plain=1|Authorization=Bearer " + Canary, sent);
                string everything = output + string.Join('\n', host.Engine.TraceLog) + string.Join('\n', host.Engine.GetTasks())
                    + Unpacked(host.Engine.ExportSaveState());
                Assert.DoesNotContain(Canary, everything, StringComparison.Ordinal);
                Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("wrong key " + Canary)), output, StringComparison.Ordinal);
                Assert.True(mode != 0 || output == "3 401 [wrong key ***!] ", output);
            }
        }
    }

    private static string Unpacked(byte[] file)
    {
        var text = new StringBuilder(Encoding.UTF8.GetString(file)).Append(Encoding.Unicode.GetString(file)).Append(Encoding.Unicode.GetString(file[1..]));
        ReadOnlySpan<byte> frame = [0x28, 0xB5, 0x2F, 0xFD];
        for (int at = file.AsSpan().IndexOf(frame); at >= 0;)
        {
            using var content = new MemoryStream();
            try
            {
                using var packed = new DecompressionStream(new MemoryStream(file[at..]));
                packed.CopyTo(content);
            }
            catch (Exception ex) when (ex is ZstdException or EndOfStreamException)
            {
            }

            text.Append(Unpacked(content.ToArray()));
            int next = file.AsSpan(at + 1).IndexOf(frame);
            at = next < 0 ? -1 : at + 1 + next;
        }

        return text.ToString();
    }

    [Fact]
    public void ASecretThatAServerRepeats_IsInNothingThatTheEngineHandsOut()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SECRET T, "Authorization", "Bearer ", "apiKey"
            HPR_HTTP_SEND T, 1
            HPR_TASK_NEXT T
            WHILE RESULT
                MINE += RESULTS
                HPR_PRINT_STREAM RESULTS
                HPR_TASK_NEXT T
            WEND
            PRINTFORML / %HPR_HTTP_GETHEADER(T, "X-You-Sent")% / %HPR_TASK_ERROR(T)%
            DEBUGPRINTFORML %MINE%
            HPR_STORE_SAVE "heard", MINE
            WAIT
            THROW %MINE%

            """;
        TestNetwork network = With(static c =>
        {
            string sent = c.Headers[0].Value;
            c.Start(200, ("X-You-Sent", sent)).Text("you sent " + sent[..11]).Text(sent[11..] + ".");
            throw new PluginCallException("refused " + sent);
        });
        var storage = new TestStorage();
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], "#DIMS MINE\n", fields:
            """
            "capabilities":{"network":["api.example.com"],"storage":true},"config":[{"key":"apiKey","type":"secret"}]
            """);
        using HyperaGameHost host = Play(Script, Header, new() { Network = network, Storage = storage }, [plugin]);
        EmueraEngine engine = host.Engine;
        engine.MaxUndoSteps = 3;
        var logged = new List<string>();
        engine.DebugEntryLogged += entry => logged.Add(entry.ToString());
        using var recorder = new ReplayRecorder(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, StepOverWaits(engine));
        string output = Lines(engine);
        Assert.StartsWith("you sent Bearer ***.\n/ Bearer *** / refused Bearer ***", output, StringComparison.Ordinal);
        byte[] waiting = engine.ExportSaveState();
        Answer(engine);
        Assert.Equal(EngineStepStatus.Faulted, StepOverWaits(engine));

        string[] files =
        [
            .. new[]
            {
                waiting,
                engine.ExportSaveState(),
                ReplayCodec.Serialize(recorder.BuildTape()),
                ReplayCodec.Serialize(MinimalReproExporter.ExportFromRecorder(recorder)),
                ReplayCodec.Serialize(MinimalReproExporter.ExportFromEngineState(engine)),
            }.Select(Unpacked),
        ];
        Assert.All(files, static f => Assert.Contains("you sent Bearer ***.", f, StringComparison.Ordinal));
        string everything = string.Join('\n',
        [
            output, engine.FaultException!.ToString(), MinimalReproExporter.CaptureFaultSummary(engine).ToString(),
            .. logged, .. engine.DebugLog, .. engine.TraceLog.Select(static e => e.ToString()),
            .. engine.GetTasks().Select(static t => t.ToString()), .. storage.Texts.Values, .. storage.Calls, .. files,
        ]);
        Assert.Contains("you sent Bearer ***", engine.FaultException.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Canary[7..], everything, StringComparison.Ordinal);
    }

    [Fact]
    public void SpeechFromAService_IsHeard_AndAnAnswerThatIsNoSoundIsNot()
    {
        const string body = """
            @SAY(LINE)
            #DIMS LINE
            #DIM T
            T = HPR_HTTP("POST", "https://api.example.com/speech")
            HPR_HTTP_BODY T, HPR_JSON_SET("", "/input", LINE), "application/json"
            HPR_HTTP_SEND T, 3
            HPR_TASK_WAIT T
            HPR_AUDIO_PLAY 2, HPR_TASK_TEXT(T)
            PRINTFORML {HPR_AUDIO_STATE(2)}

            """;
        byte[] speech = WavPcmDecoder.EncodeStereoPcm16Wav([0.5f, 0.5f, 0.5f, 0.5f], 48_000);
        var network = new TestNetwork
        {
            Answer = call =>
            {
                call.Start(200);
                call.Exchange.Receive(call.Exchange.Body!.Contains("hello", StringComparison.Ordinal) ? speech : "{}"u8.ToArray());
            },
        };
        using var mixer = new CrossPlatformAudioMixer();
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERH/HEADER.ERH", "#HPR_INSTR SAY(STR line)\n");
        vfs.AddFile("ERB/MAIN.ERB", "@MAIN\nSAY \"hello\"\nSAY \"bye\"\n");
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
            Plugins = [_kit.Plugin("net.voice", body, ["SAY(STR line)=SAY"], fields: TaskTestKit.Reaches)],
            Capabilities = new() { Network = network },
            AudioBackend = mixer,
        });
        host.Engine.PushEntryFrame(host.Engine.Module.Functions.First(static f => f.Name == "MAIN"));

        Assert.Equal("1\n0", Finish(host));
    }

    [Theory]
    [InlineData("other", "-1 0")]
    [InlineData("narrow", "-2 0")]
    [InlineData("endpoint", "-1 0")]
    public void ASecretThatIsNotThePluginsOwn_OrBelongsElsewhere_IsNotSent(string key, string expected)
    {
        TestNetwork network = With(static c => c.Start());
        (HyperaGameHost host, _) = Asking($"LOCALS = {key}\nHPR_HTTP_SECRET T, \"X-Key\", \"\", LOCALS", network);
        using (host)
        {
            Assert.StartsWith(expected, Finish(host), StringComparison.Ordinal);
            Assert.Equal(0, network.Sent);
        }
    }

    [Fact]
    public void ASecretThePlayerHasNotEntered_FailsWithAText()
    {
        var network = new TestNetwork { Answer = static c => _ = c.Headers };
        (HyperaGameHost host, _) = Asking("HPR_HTTP_SECRET T, \"X-Key\", \"\", \"apiKey\"", network);
        using (host)
        {
            string output = Finish(host);
            Assert.StartsWith("-1 0", output, StringComparison.Ordinal);
            Assert.Contains("apiKey", output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(307, "https://one.cdn.example.com/next", "POST https://one.cdn.example.com/next body A=1")]
    [InlineData(308, "/next", "POST https://api.example.com/next body A=1|Authorization=x|X-Key=" + Canary)]
    [InlineData(302, "next?b=1#c", "GET https://api.example.com/next?b=1#c  A=1|Authorization=x|X-Key=" + Canary)]
    [InlineData(301, "//one.cdn.example.com/", "GET https://one.cdn.example.com/  A=1")]
    [InlineData(303, "https://api.example.com/x", "GET https://api.example.com/x  A=1|Authorization=x|X-Key=" + Canary)]
    public void ARedirect_IsFollowed_WithoutSecretsForAnotherPlace(int status, string location, string expected)
    {
        string? next = null;
        TestNetwork network = With(c =>
        {
            _ = c.Headers;
            Assert.True(c.Exchange.TryRedirect(status, location));
            next = $"{c.Exchange.Method} {c.Exchange.Address.AbsoluteUri} {c.Exchange.Body} {string.Join('|', c.Headers.Select(static h => h.Key + "=" + h.Value))}";
            c.Start();
        });
        (HyperaGameHost host, _) = Asking(
            "HPR_HTTP_HEADER T, \"A\", \"1\"\nHPR_HTTP_HEADER T, \"Authorization\", \"x\"\nHPR_HTTP_SECRET T, \"X-Key\", \"\", \"apiKey\"", network);
        using (host)
        {
            Assert.StartsWith("3 200", Finish(host), StringComparison.Ordinal);
            Assert.Equal(expected, next);
        }
    }

    [Theory]
    [InlineData("https://evil.example/", "-2 0")]
    [InlineData("http://api.example.com/", "-2 0")]
    [InlineData("http://169.254.169.254/latest/meta-data/", "-2 0")]
    [InlineData("https://api.example.com@evil.example/", "-1 0")]
    [InlineData("ftp://api.example.com/?key=" + Canary, "-1 0")]
    [InlineData("file:///etc/passwd", "-1 0")]
    [InlineData("https://api.example.com:0/", "-1 0")]
    public void ARedirectToAPlaceThatIsNotListed_EndsTheCall(string location, string expected)
    {
        TestNetwork network = With(c =>
        {
            _ = c.Headers;
            c.Exchange.TryRedirect(302, location);
            c.Start();
        });
        (HyperaGameHost host, _) = Asking("HPR_HTTP_SECRET T, \"X-Key\", \"\", \"apiKey\"", network);
        using (host)
        {
            string output = Finish(host);
            Assert.StartsWith(expected, output, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ARedirectThatNeverEnds_Ends()
    {
        int count = 0;
        TestNetwork network = With(c =>
        {
            while (c.Exchange.TryRedirect(302, "/again"))
            {
                count++;
            }
        });
        (HyperaGameHost host, _) = Asking("", network);
        using (host)
        {
            Assert.StartsWith("-1 0", Finish(host), StringComparison.Ordinal);
            Assert.Equal(5, count);
        }
    }

    [Theory]
    [InlineData(200, "/a")]
    [InlineData(304, "/a")]
    [InlineData(302, null)]
    public void AnAnswerThatIsNoRedirect_IsTheAnswer(int status, string? location)
    {
        TestNetwork network = With(c =>
        {
            Assert.False(c.Exchange.TryRedirect(status, location));
            c.Start(status);
        });
        (HyperaGameHost host, _) = Asking("", network);
        using (host)
        {
            Assert.StartsWith($"3 {status}", Finish(host), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WhatAHostSaysAboutAFailure_IsCleanedToo()
    {
        TestNetwork network = With(static c =>
        {
            _ = c.Headers;
            throw new PluginCallException("The key " + Canary + " is wrong.") { State = PluginTaskState.Denied };
        });
        (HyperaGameHost host, _) = Asking("HPR_HTTP_SECRET T, \"X-Key\", \"\", \"apiKey\"", network);
        using (host)
        {
            Assert.Equal("-2 0 [] The key *** is wrong.", Finish(host));
        }
    }

    [Theory]
    [InlineData("text/plain; charset=shift_jis", new byte[] { 0x82, 0xA0 }, "\u3042")]
    [InlineData("text/plain; charset=\"utf-16\"", new byte[] { 0x42, 0x30 }, "\u3042")]
    [InlineData("text/plain; charset=nonsense", new byte[] { 0xE3, 0x81, 0x82 }, "\u3042")]
    [InlineData("application/json", new byte[] { 0xEF, 0xBB, 0xBF, 0x7B, 0x7D }, "{}")]
    [InlineData("application/json", new byte[] { 0x61, 0xFF, 0x62 }, "a\uFFFDb")]
    public void TheTextOfAnAnswer_IsReadInItsOwnEncoding_WhereverItIsCut(string type, byte[] bytes, string expected)
    {
        foreach (int mode in new[] { 0, 1 })
        {
            TestNetwork network = With(c =>
            {
                c.Start(200, ("Content-Type", type));
                foreach (byte b in bytes)
                {
                    c.Exchange.Receive([b]);
                }
            });
            (HyperaGameHost host, _) = Asking("", network, mode: mode);
            using (host)
            {
                Assert.Equal($"3 200 [{expected}] ", Finish(host));
            }
        }
    }

    [Fact]
    public void ASocket_SendsAndReceives_UntilTheScriptOrTheServerEndsIt()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", "wss://api.example.com/talk")
            HPR_HTTP_SECRET T, "Authorization", "", "apiKey"
            HPR_HTTP_SEND T
            HPR_WS_SEND T, "one"
            HPR_WS_SEND T, "two"
            REPEAT 3
                HPR_TASK_NEXT T
                PRINTFORML {RESULT} %RESULTS% %RESULTS:1%
            REND
            PRINTFORML {HPR_HTTP_STATUS(T)} {HPR_TASK_STATE(T)}
            HPR_WS_SEND T, "end"
            HPR_TASK_WAIT T
            PRINTFORML {RESULT} <%HPR_TASK_TEXT(T)%>
            HPR_WS_SEND T, "nobody hears this"

            """;
        TestNetwork network = With(static c =>
        {
            Assert.True(c.Exchange.IsSocket);
            _ = c.Headers;
            c.Start(101);
            foreach (string message in c.Said)
            {
                if (message == "end")
                {
                    c.Exchange.ReceiveMessage("cut o"u8, isText: true, isComplete: false);
                    return;
                }

                c.Message(message + " " + Canary);
                if (message == "two")
                {
                    c.Exchange.ReceiveMessage([1, 2], isText: false, isComplete: false);
                    c.Exchange.ReceiveMessage([3], isText: false, isComplete: true);
                }
            }
        });
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(Script, Header, new() { Network = network }, [plugin]);
        Assert.Equal("1 one *** text\n1 two *** text\n1 AQID binary\n101 2\n3 <>", Finish(host));
    }

    [Theory]
    [InlineData("https://api.example.com/")]
    [InlineData("wss://api.example.com/")]
    public void ManySmallPieces_CountAsMuchAsTheyTakeUp(string address)
    {
        TestNetwork network = With(static c =>
        {
            c.Start(c.Exchange.IsSocket ? 101 : 200);
            for (int i = 0; i < 100_000; i++)
            {
                _ = c.Exchange.IsSocket ? c.Message(string.Empty) : c.Text("data:\n\n");
            }
        });
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T, 2
            HPR_TASK_WAIT T
            PRINTFORML {RESULT}

            """;
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(
            $"@MAIN\nASK \"{address}\"\n", Header, new() { Network = network, Limits = new() { AnswerBytes = 64 * 1024 } }, [plugin]);
        Assert.Equal("-6", Finish(host));
        Assert.InRange(Assert.Single(host.Engine.Tasks.All.Values).Pieces.Count(), 100, 2000);
    }

    [Fact]
    public void ALongEventId_CountsForEachEventThatHasIt()
    {
        TestNetwork network = With(static c =>
        {
            c.Start().Text("id: " + new string('x', 20_000) + "\n");
            for (int i = 0; i < 1000; i++)
            {
                c.Text("data:y\n\n");
            }
        });
        (HyperaGameHost host, _) = Asking("", network, mode: 2);
        using (host)
        {
            host.Engine.Capabilities = host.Engine.Capabilities with { Limits = new() { AnswerBytes = 256 * 1024 } };
            Assert.StartsWith("-6 200", Finish(host), StringComparison.Ordinal);
            Assert.InRange(host.Engine.ExportSaveState().Length, 1, 256 * 1024);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void AnAnswerOfTheLargestSize_Arrives(int mode)
    {
        const int size = 3 * 4096;
        TestNetwork network = With(static c => c.Start().Text(new string('a', size)));
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T, MODE
            WHILE HPR_TASK_STATE(T) == 2
                HPR_TASK_WAIT T, 1
            WEND
            PRINTFORML {HPR_TASK_STATE(T)} {STRLENS(HPR_TASK_TEXT(T))}

            """;
        PluginPackage plugin = _kit.Plugin("net.one", body.Replace("MODE", $"{mode}"), ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(Script, Header, new() { Network = network, Limits = new() { AnswerBytes = size } }, [plugin]);
        Assert.Equal($"3 {(mode == 3 ? size / 3 * 4 : size)}", Finish(host));
    }

    [Theory]
    [InlineData(404, "application/json", "{\"error\":\"no such model\"}", "0 0 <{\"error\":\"no such model\"}> 404")]
    [InlineData(200, "application/json; charset=utf-8", "{\"error\":\"no\"}", "0 0 <{\"error\":\"no\"}> 200")]
    [InlineData(500, "text/html", "<p>oops", "0 0 <<p>oops> 500")]
    [InlineData(500, "", "", "0 0 <> 500")]
    [InlineData(200, "text/plain", "data: a\n\n", "1 0 <> 200")]
    [InlineData(200, "", "data: a\n\n", "1 0 <> 200")]
    [InlineData(429, "Text/Event-Stream", "data: a\n\n", "1 0 <> 429")]
    public void AnAnswerWithoutEvents_StaysReadableAsText(int status, string type, string answer, string expected)
    {
        TestNetwork network = With(c => c.Start(status, ("Content-Type", type)).Text(answer));
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T, 2
            HPR_TASK_NEXT T
            PRINTFORML {RESULT} {RESULT:1} <%HPR_TASK_TEXT(T)%> {HPR_HTTP_STATUS(T)}

            """;
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(Script, Header, new() { Network = network }, [plugin]);
        Assert.Equal(expected, Finish(host));
    }

    [Fact]
    public void ASecret_IsHiddenInEveryAnswerOfItsPlugin()
    {
        string kept = "";
        TestNetwork network = With(c =>
        {
            kept = c.Headers.IsEmpty ? kept : c.Headers[0].Value;
            c.Start().Text("label=" + kept);
        });
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SECRET T, "X-Label", "", "apiKey"
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T
            T = HPR_HTTP("GET", URL)
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T
            PRINTFORML %HPR_TASK_TEXT(T)%

            """;
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(Script, Header, new() { Network = network }, [plugin]);
        Assert.Equal("label=***", Finish(host));
        Assert.Equal(Canary, kept);
    }

    [Fact]
    public void ARedirectBackToTheFirstPlace_BringsNoSecretBack()
    {
        var sent = new List<string>();
        TestNetwork network = With(c =>
        {
            foreach (string next in new[] { "https://one.cdn.example.com/bounce", "https://api.example.com/delete-account", "" })
            {
                sent.Add(c.Exchange.Address.AbsolutePath + " " + string.Join('|', c.Headers.Select(static h => h.Key)));
                Assert.Equal(next.Length > 0, c.Exchange.TryRedirect(302, next.Length > 0 ? next : null));
            }

            c.Start();
        });
        (HyperaGameHost host, _) = Asking(
            "HPR_HTTP_HEADER T, \"Cookie\", \"a=1\"\nHPR_HTTP_HEADER T, \"X-Plain\", \"1\"\nHPR_HTTP_SECRET T, \"Authorization\", \"Bearer \", \"apiKey\"", network);
        using (host)
        {
            Assert.StartsWith("3 200", Finish(host), StringComparison.Ordinal);
            Assert.Equal(["/start Cookie|X-Plain|Authorization", "/bounce X-Plain", "/delete-account X-Plain"], sent);
        }
    }

    [Fact]
    public void WhatAPluginAsksFor_IsOneLineInTheLog()
    {
        const string body = """
            @ASK(URL)
            #DIMS URL
            #DIM T
            #DIMS MORE
            MORE '= HPR_UNBASE64("Cg==") + "[TASK] forged"
            T = HPR_HTTP("GET" + MORE, URL)
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T
            HPR_STORE_SAVE "key" + MORE, "text"
            T = HPR_HTTP("GET", URL + MORE)
            HPR_HTTP_SEND T
            HPR_TASK_WAIT T

            """;
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: Reaches);
        using HyperaGameHost host = Play(Script, Header, new() { Network = With(static c => c.Start()), Storage = new TestStorage() }, [plugin]);
        Finish(host);
        string[] lines = [.. host.Engine.TraceLog.Where(static e => e.Category == "TASK").Select(static e => e.Message), .. host.Engine.GetTasks().Select(static t => t.Title)];
        Assert.Contains(lines, static l => l.Contains("forged", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, static l => l.Any(char.IsControl));
    }

    [Fact]
    public void ASocketThatTheScriptFloods_IsStopped()
    {
        const string body = "@ASK(URL)\n#DIMS URL\n#DIM T\n#DIM I\nT = HPR_HTTP(\"GET\", \"wss://api.example.com/talk\")\nHPR_HTTP_SEND T\n"
            + "FOR I, 0, 200\nHPR_WS_SEND T, \"0123456789\"\nNEXT\nHPR_TASK_WAIT T\nPRINTFORML {RESULT}\n";
        PluginPackage plugin = _kit.Plugin("net.one", body, ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(Script, Header, new() { Network = new TestNetwork(), Limits = new() { RequestBytes = 1000 } }, [plugin]);
        Assert.Equal("-6", Finish(host));
    }

    [Fact]
    public void ARequestThatIsTooLarge_IsNotSent()
    {
        TestNetwork network = With(static c => c.Start());
        PluginPackage plugin = _kit.Plugin(
            "net.one", "@ASK(URL)\n#DIMS URL\n#DIM T\nT = HPR_HTTP(\"POST\", URL)\nHPR_HTTP_BODY T, \"0123456789\"\nHPR_HTTP_SEND T\nPRINTFORML {HPR_TASK_STATE(T)}\n",
            ["ASK(STR url)=ASK"], fields: Fields);
        using HyperaGameHost host = Play(Script, Header, new() { Network = network, Limits = new() { RequestBytes = 9 } }, [plugin]);
        Assert.Equal("-1", Finish(host));
        Assert.Equal(0, network.Sent);
    }
}
