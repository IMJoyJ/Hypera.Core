using System.Text;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.Tests.Compiler;
using Xunit;
using ZstdSharp;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginConfigTests : IDisposable
{
    private const string Settings = """
        "config":[
          {"key":"endpoint","type":"string","default":"https://api.example.com/v1"},
          {"key":"apiKey","type":"secret","hosts":["api.example.com"]},
          {"key":"warmth","type":"int","default":70,"min":0,"max":200,"step":5},
          {"key":"voice","type":"bool","default":true},
          {"key":"tint","type":"color","default":"#FFD080"},
          {"key":"style","type":"enum","default":"short","values":[{"value":"short"},{"value":"long"}]}]
        """;

    private const string Show = """
        @H
        PRINTFORML {HPR_CFG_GET("warmth")} {HPR_CFG_GET("voice")} {HPR_CFG_GET("tint")} {HPR_CFG_GET("style")} %HPR_CFG_GETS("style")% {HPR_CFG_GET("apiKey")} %HPR_CFG_GETS("endpoint")%

        """;

    private const string Defaults = "70 1 16765056 0 short 0 https://api.example.com/v1";
    private const string Go = "#HPR_INSTR GO()\n";
    private const string Canary = "canary-7f3a9";
    private const string Marker = "marker-5b2";

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private sealed class SecretStore(string? secret) : IPluginNetwork
    {
        public int Sent { get; private set; }

        public bool HasSecret(string pluginId, string key) => secret is not null && pluginId == "alice.cfg" && key == "apiKey";

        public Task SendAsync(PluginExchange exchange, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.CompletedTask;
        }
    }

    private PluginPackage Cfg(string script = Show) => _kit.Plugin("alice.cfg", script, ["GO()=H"], fields: Settings);

    private static PluginConfigValues Parse(string json)
    {
        Assert.True(PluginConfigValues.TryParse(Encoding.UTF8.GetBytes(json), null, out PluginConfigValues values, out Diagnostic? problem), problem?.Message);
        return values;
    }

    private static PluginConfigValues Warmth(int value) => Parse($$$"""{"alice.cfg":{"warmth":{{{value}}}}}""");

    private static HyperaGameHost Load(string script, PluginPackage plugin, PluginConfigValues? values = null, IPluginNetwork? network = null)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERH/HEADER.ERH", Go);
        vfs.AddFile("ERB/MAIN.ERB", script);
        return HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
            Plugins = [plugin],
            PluginConfig = values,
            Capabilities = network is null ? null : new PluginCapabilities { Network = network },
        });
    }

    private static string LastLine(EmueraEngine engine) => Output(engine).TrimEnd('\n').Split('\n')[^1];

    private static void Advance(EmueraEngine engine)
    {
        engine.Step(100_000);
        Assert.Null(engine.FaultException);
    }

    private static void Answer(EmueraEngine engine)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 0));
        Advance(engine);
    }

    [Theory]
    [InlineData("""{}""", Defaults)]
    [InlineData(
        """{"alice.cfg":{"warmth":"80","voice":"0","tint":"#0a0B0c","style":"long","endpoint":"http://127.0.0.1:11434"}}""",
        "80 0 658188 1 long 0 http://127.0.0.1:11434")]
    [InlineData("""{"alice.cfg":{"warmth":80,"voice":false,"endpoint":""}}""", "80 0 16765056 0 short 0 ")]
    [InlineData("""{"alice.cfg":{"warmth":201,"voice":"yes","tint":"red","style":"Long","endpoint":"a\u0000b"}}""", Defaults)]
    [InlineData("""{"alice.cfg":{"warmth":-1,"voice":2,"tint":"#12345","style":1}}""", Defaults)]
    [InlineData("""{"alice.cfg":{"warmth":80.5,"voice":null,"tint":null,"style":null,"endpoint":null}}""", Defaults)]
    [InlineData("""{"alice.cfg":{"warmth":[80],"voice":{},"endpoint":{"a":1}}}""", Defaults)]
    [InlineData("""{"alice.cfg":{"endpoint":["x"]}}""", Defaults)]
    [InlineData("""{"alice.cfg":{"Warmth":80,"other":1},"ALICE.CFG":{"warmth":90}}""", Defaults)]
    [InlineData("""{"alice.cfg":{"apiKey":"1"}}""", Defaults)]
    public void AScript_ReadsTheValueThatFits_OrTheDefault(string file, string expected)
    {
        using HyperaGameHost host = Load("@MAIN\nGO\n", Cfg(), Parse(file));

        Assert.Equal(expected + "\n", Run(host));
    }

    [Theory]
    [InlineData("{HPR_CFG_GET(LOCALS)}", "endpoint", "HPR_CFG_GETS")]
    [InlineData("%HPR_CFG_GETS(LOCALS)%", "warmth", "HPR_CFG_GET")]
    [InlineData("%HPR_CFG_GETS(LOCALS)%", "voice", "HPR_CFG_GET")]
    [InlineData("%HPR_CFG_GETS(LOCALS)%", "tint", "HPR_CFG_GET")]
    [InlineData("%HPR_CFG_GETS(LOCALS)%", "apiKey", "HPR_CFG_GET")]
    [InlineData("{HPR_CFG_GET(LOCALS)}", "nothing", "'config'")]
    [InlineData("{HPR_CFG_GET(LOCALS)}", "Warmth", "'config'")]
    [InlineData("%HPR_CFG_GETS(LOCALS)%", "Style", "'config'")]
    public void TheWrongCall_OrAnUnknownKey_FaultsAndSaysWhichKey(string call, string key, string other)
    {
        using HyperaGameHost host = Load("@MAIN\nGO\n", Cfg($"@H\nLOCALS = {key}\nPRINTFORML {call}\n"));

        Start(host);

        string message = Assert.IsAssignableFrom<Exception>(host.Engine.FaultException).Message;
        Assert.Contains($"'{key}'", message, StringComparison.Ordinal);
        Assert.Contains(other, message, StringComparison.Ordinal);
        Assert.Equal(other == "HPR_CFG_GETS", message.Contains("HPR_CFG_GETS", StringComparison.Ordinal));
    }

    [Fact]
    public void APlugin_SeesOnlyItsOwnSettings()
    {
        const string one = "\"config\":[{\"key\":\"n\",\"type\":\"int\",\"default\":1},{\"key\":\"mine\",\"type\":\"int\"}]";
        const string other = "\"config\":[{\"key\":\"n\",\"type\":\"int\",\"default\":2}]";
        PluginPackage alice = _kit.Plugin("alice.cfg", "@H\nPRINTFORML {HPR_CFG_GET(\"n\")}\n", ["ONE()=H"], fields: one);
        PluginPackage bob = _kit.Plugin("bob.cfg", "@H\nPRINTFORML {HPR_CFG_GET(\"n\")}\n@T\nLOCALS = mine\nPRINTFORML {HPR_CFG_GET(LOCALS)}\n", ["TWO()=H", "PEEK()=T"], fields: other);
        const string header = "#HPR_INSTR ONE()\n#HPR_INSTR TWO()\n#HPR_INSTR PEEK()\n";
        using HyperaGameHost host = Game("@MAIN\nONE\nTWO\nPEEK\n", header, [alice, bob]);
        host.Engine.PluginConfig = Parse("""{"alice.cfg":{"n":10},"bob.cfg":{"n":20}}""");

        Start(host);

        Assert.Equal("10\n20\n", Output(host.Engine));
        Assert.Contains("'mine'", host.Engine.FaultException!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@MAIN\nPRINTFORML {HPR_CFG_GET(\"warmth\")}\n")]
    [InlineData("@MAIN\nPRINTFORML %HPR_CFG_GETS(\"style\")%\n")]
    public void GameCode_CannotReadPluginSettings(string script)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", script);

        CompilationResult game = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: false);

        Assert.Contains(game.Diagnostics, static d => d.Code == "ERA1939" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void AChange_BeforeTheGameRuns_IsInForceAtOnce()
    {
        using HyperaGameHost host = Load("@MAIN\nGO\n", Cfg(), Warmth(10));
        host.Engine.PluginConfig = Warmth(20);

        Assert.StartsWith("20 ", Run(host), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChange_BeforeTheFirstStepOfAGameThatStartsByItself_IsInForceAtOnce(bool isRecorded)
    {
        PluginPackage plugin = Cfg();
        HyperaGameHost Started()
        {
            var vfs = new CompilerMemoryVfs();
            vfs.AddFile("ERH/HEADER.ERH", Go);
            vfs.AddFile("ERB/MAIN.ERB", "@SYSTEM_TITLE\nGO\nQUIT\n");
            return HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions { AutoStartSystemFlow = true, Plugins = [plugin] });
        }

        using HyperaGameHost host = Started();
        using ReplayRecorder? recorder = isRecorded ? new(host.Engine) : null;
        host.Engine.PluginConfig = Warmth(20);
        Advance(host.Engine);
        Assert.StartsWith("20 ", LastLine(host.Engine), StringComparison.Ordinal);
        if (recorder is null)
        {
            return;
        }

        using HyperaGameHost again = Started();
        using var player = new ReplayPlayer(again.Engine, recorder.BuildTape());
        player.Initialize();
        ReplayRunResult result = player.RunToEnd();
        Assert.True(result.Succeeded, result.Divergence?.ToString());
        Assert.Equal(Output(host.Engine), Output(again.Engine));
    }

    [Fact]
    public void AChange_WhileTheGameRuns_WaitsForTheNextAcceptedInput()
    {
        using HyperaGameHost host = Load("@MAIN\nGO\nREPEAT 1000\nREND\nGO\nINPUT\nGO\n", Cfg(), Warmth(10));
        EmueraEngine engine = host.Engine;
        engine.PushEntryFrame(engine.Module.Functions.First(f => f.Name == "MAIN"));
        while (!Output(engine).Contains('\n', StringComparison.Ordinal))
        {
            Assert.Equal(EngineStepStatus.Yielded, engine.Step(10));
        }

        engine.PluginConfig = Warmth(20);
        Advance(engine);
        engine.PluginConfig = Warmth(30);
        Assert.Equal(["10", "10"], Output(engine).TrimEnd('\n').Split('\n').Select(l => l.Split(' ')[0]));

        Answer(engine);

        Assert.StartsWith("30 ", LastLine(engine), StringComparison.Ordinal);
    }

    [Fact]
    public void ASecretThatIsSetLater_CountsAfterTheHostGivesTheSettingsAgain()
    {
        using HyperaGameHost host = Load("@MAIN\nGO\nINPUT\nGO\n", Cfg());
        Start(host);
        Assert.Equal(Defaults, LastLine(host.Engine));

        host.Engine.Capabilities = new PluginCapabilities { Network = new SecretStore(Canary) };
        Answer(host.Engine);

        Assert.Equal("70 1 16765056 0 short 1 https://api.example.com/v1", LastLine(host.Engine));
    }

    [Fact]
    public void ATextSetting_HasTheLengthThatItsPluginAllows()
    {
        PluginPackage plugin = _kit.Plugin(
            "alice.cfg", "@H\nPRINTFORML %HPR_CFG_GETS(\"name\")%\n", ["GO()=H"],
            fields: """ "config":[{"key":"name","type":"string","maxLength":5,"default":"Alice"},{"key":"any","type":"string"}] """);
        Assert.Equal([5, PluginConfigField.LongestString], plugin.Manifest.Config.Select(static f => f.MaxLength));
        PluginConfigValues values = PluginConfigValues.Empty.With(plugin.Manifest, "name", "Carol");
        Assert.ThrowsAny<ArgumentException>(() => values.With(plugin.Manifest, "name", "Carola"));

        using HyperaGameHost fits = Load("@MAIN\nGO\n", plugin, values);
        Assert.Equal("Carol\n", Run(fits));
        using HyperaGameHost tooLong = Load("@MAIN\nGO\n", plugin, Parse("""{"alice.cfg":{"name":"Carola"}}"""));
        Assert.Equal("Alice\n", Run(tooLong));
    }

    [Theory]
    [InlineData("apiKey", "k")]
    [InlineData("apiKey", null)]
    [InlineData("nothing", "1")]
    [InlineData("Warmth", "1")]
    [InlineData("warmth", "201")]
    [InlineData("warmth", "five")]
    [InlineData("voice", "yes")]
    [InlineData("tint", "#FFF")]
    [InlineData("style", "Short")]
    [InlineData("endpoint", "a\0b")]
    public void With_RefusesASecretAnUnknownKeyAndAValueThatDoesNotFit(string key, string? value)
    {
        PluginManifest manifest = Cfg().Manifest;

        Assert.ThrowsAny<ArgumentException>(() => PluginConfigValues.Empty.With(manifest, key, value));
    }

    [Fact]
    public void AFile_GivesBackWhatAHostPutIn_AndKeepsTheValuesOfOtherPlugins()
    {
        PluginManifest manifest = Cfg().Manifest;
        PluginConfigValues file = Parse("""{"gone.plugin":{"name":"\u30a2\u30ea\u30b9","n":"3"},"alice.cfg":{"retired":"x","voice":"0"}}""");

        PluginConfigValues changed = file.With(manifest, "warmth", "150").With(manifest, "voice", "TRUE").With(manifest, "tint", "#abcdef")
            .With(manifest, "style", "long").With(manifest, "endpoint", "a \"b\"\r\n\u30b5 \ud83d\ude00");
        PluginConfigValues read = Parse(Encoding.UTF8.GetString(changed.ToUtf8Json()));

        string All(PluginConfigValues values) => string.Join("|", manifest.Config.Select(f => values.Read(manifest, f)));
        Assert.Equal("a \"b\"\n\u30b5 \ud83d\ude00||150|1|#ABCDEF|long", All(read));
        Assert.Equal(All(changed), All(read));
        Assert.Equal("\u30a2\u30ea\u30b9", read.Find("gone.plugin", "name"));
        Assert.Equal("3", read.Find("gone.plugin", "n"));
        Assert.Equal("x", read.Find("alice.cfg", "retired"));
        Assert.Null(read.With(manifest, "warmth", null).Find("alice.cfg", "warmth"));
        Assert.Equal("70", read.With(manifest, "warmth", null).Read(manifest, manifest.Config[2]));
    }

    [Fact]
    public void AFile_WithAByteOrderMark_IsRead()
    {
        byte[] file = [0xEF, 0xBB, 0xBF, .. """{"alice.cfg":{"warmth":5}}"""u8];

        Assert.True(PluginConfigValues.TryParse(file, "c.json", out PluginConfigValues values, out Diagnostic? problem), problem?.Message);
        Assert.Equal("5", values.Find("alice.cfg", "warmth"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"alice.cfg":{"warmth":5}} x""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("""{"alice.cfg":{"warmth":5},"b":7}""")]
    [InlineData("""{"alice.cfg":[]}""")]
    [InlineData("""{"alice.cfg":{"warmth":[[[[1]]]]}}""")]
    [InlineData("""{"alice.cfg":{"endpoint":"\ud800"}}""")]
    public void ADamagedFile_GivesOneProblemAndNoValues(string file)
    {
        AssertUnreadable(Encoding.UTF8.GetBytes(file));
    }

    [Fact]
    public void AFile_MayHaveSixteenMegabytesAndNotOneByteMore()
    {
        byte[] file = new byte[(16 * 1024 * 1024) + 1];
        file.AsSpan().Fill((byte)' ');
        "{\"a\":{\"k\":\"v\"}}"u8.CopyTo(file);

        Assert.True(PluginConfigValues.TryParse(file.AsMemory(0, file.Length - 1), null, out PluginConfigValues values, out _));
        Assert.Equal("v", values.Find("a", "k"));
        AssertUnreadable(file);
    }

    [Theory]
    [InlineData(Canary, "1")]
    [InlineData(null, "0")]
    public void ASecret_NeverComesIntoTheEngine(string? stored, string told)
    {
        var store = new SecretStore(stored);
        string file = stored is null ? $$$"""{"alice.cfg":{"apiKey":"{{{Canary}}}"}}""" : "{}";
        PluginPackage plugin = Cfg($"@H\nPRINTFORML {Marker} {{HPR_CFG_GET(\"apiKey\")}}\nDEBUGPRINTFORML {Marker} {{HPR_CFG_GET(\"apiKey\")}}\n");
        using HyperaGameHost host = Load($"@MAIN\nSTR:0 = {Marker}\nGO\nINPUT\nGO\nINPUT\n", plugin, Parse(file), store);
        EmueraEngine engine = host.Engine;
        engine.AlwaysCaptureDebugPrint = true;
        using var recorder = new ReplayRecorder(engine);

        Start(host);
        Answer(engine);
        byte[] save = engine.ExportSaveState();
        byte[] tape = ReplayCodec.Serialize(recorder.BuildTape());

        Assert.Equal($"{Marker} {told}", LastLine(engine));
        string log = string.Join("\n", engine.DebugLog.Concat(engine.TraceLog.Select(e => $"{e.Category} {e.Message} {e.SourceLocation}")));
        Assert.Contains($"{Marker} {told}", log, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, Output(engine), StringComparison.Ordinal);
        Assert.True(Holds(save, Marker));
        Assert.False(Holds(save, Canary));
        Assert.True(Holds(tape, "apiKey"));
        Assert.False(Holds(tape, Canary));
        if (stored is not null)
        {
            Assert.False(Holds(engine.PluginConfig.ToUtf8Json(), Canary));
        }

        Assert.Equal(0, store.Sent);
    }

    [Fact]
    public void ALoadedSaveState_KeepsTheSettingsOfNow()
    {
        const string script = "@MAIN\nGO\nINPUT\nGO\nINPUT\n";
        PluginPackage plugin = Cfg();
        using HyperaGameHost first = Load(script, plugin, Warmth(10));
        Start(first);
        byte[] saved = first.Engine.ExportSaveState();
        using HyperaGameHost second = Load(script, plugin, Warmth(20));

        Assert.True(second.Engine.ImportSaveState(saved).Succeeded);
        Answer(second.Engine);
        first.Engine.PluginConfig = Warmth(30);
        Answer(first.Engine);
        Assert.True(first.Engine.ImportSaveState(saved).Succeeded);
        Answer(first.Engine);

        Assert.StartsWith("20 ", LastLine(second.Engine), StringComparison.Ordinal);
        Assert.StartsWith("30 ", LastLine(first.Engine), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUndoStep_KeepsTheSettingsOfNow()
    {
        using HyperaGameHost host = Load("@MAIN\nGO\nINPUT\nGO\nINPUT\nGO\nINPUT\n", Cfg(), Warmth(10));
        EmueraEngine engine = host.Engine;
        engine.MaxUndoSteps = 10;
        Start(host);
        Answer(engine);
        engine.PluginConfig = Warmth(30);
        Answer(engine);

        Assert.True(engine.TryUndo());
        Answer(engine);

        Assert.StartsWith("30 ", LastLine(engine), StringComparison.Ordinal);
    }

    private static void AssertUnreadable(byte[] file)
    {
        Assert.False(PluginConfigValues.TryParse(file, "c.json", out PluginConfigValues values, out Diagnostic? problem));
        Assert.Equal(("HPX1211", "c.json"), (problem!.Value.Code, problem.Value.FilePath));
        Assert.Equal("{}", Encoding.UTF8.GetString(values.ToUtf8Json()));
    }

    private static byte[] Unpacked(byte[] frame)
    {
        using var zstd = new DecompressionStream(new MemoryStream(frame));
        using var raw = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            for (int read = zstd.Read(buffer); read > 0; read = zstd.Read(buffer))
            {
                raw.Write(buffer, 0, read);
            }
        }
        catch (ZstdException)
        {
        }

        return raw.ToArray();
    }

    private static bool Holds(byte[] file, string text)
    {
        List<byte[]> parts = [file];
        for (int at = 0; at <= file.Length - 4; at++)
        {
            if (file.AsSpan(at, 4).SequenceEqual((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD]))
            {
                parts.Add(Unpacked(file.AsSpan(at).ToArray()));
            }
        }

        return parts.Any(part => part.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0
            || part.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0);
    }
}
