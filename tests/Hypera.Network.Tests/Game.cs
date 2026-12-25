using System.Net;
using System.Text;
using Hypera.Configuration;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Network.Tests;

internal static class Nets
{
    public static readonly NetworkGuard Loopback = new() { Zones = NetworkZones.Public | NetworkZones.Loopback };

    public static PluginNetworkOptions Local => new()
    {
        Guard = Loopback,
        Resolve = static (_, _) => Task.FromResult(new[] { IPAddress.Loopback }),
    };
}

internal sealed class Game : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hpn-" + Guid.NewGuid().ToString("N"));
    private readonly HyperaGameHost _host;

    public Game(
        IPluginNetwork network,
        string script,
        string url,
        string[] hosts,
        string[]? secretHosts = null,
        PluginCallLimits? limits = null)
    {
        string plugin = Path.Combine(_root, "plugin");
        string game = Path.Combine(_root, "game");
        string secrets = secretHosts is null ? "" : $",\"hosts\":[{Quoted(secretHosts)}]";
        Write(plugin, "plugin.json", $$"""
            {"schema":1,"id":"net.one","version":"1.0.0","engine":"6.1","priority":0,
             "instructions":[{"name":"ASK","params":["STR url"],"handler":"ASK"}],
             "capabilities":{"network":[{{Quoted(hosts)}}]},
             "config":[{"key":"apiKey","type":"secret"{{secrets}}}]}
            """, mark: false);
        Write(plugin, "ERB/main.ERB", script);
        Write(game, "ERH/HEADER.ERH", "#HPR_INSTR ASK(STR url)\n");
        Write(game, "ERB/MAIN.ERB", $"@MAIN\nASK \"{url}\"\n");
        PluginLoadResult loaded = PluginPackage.Open(plugin);
        Assert.True(loaded.Package is not null, string.Join('\n', loaded.Problems));
        _host = HyperaGameHost.LoadFromVfs(new PhysicalDirectoryVfs(game), options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
            Plugins = [loaded.Package],
            Capabilities = new() { Network = network, Limits = limits ?? PluginCallLimits.Default },
            RandomSeed = 7,
            Language = "en",
        });
        Engine.PushEntryFrame(Engine.Module.Functions.First(static f => f.Name == "MAIN"));
    }

    public EmueraEngine Engine => _host.Engine;

    public string Output => string.Join('\n', Engine.ConsoleBuffer.GetAllPlainTextLines());

    public static string Ask(string setUp = "", string method = "GET", int mode = 0) => Script(
        $"T = HPR_HTTP(\"{method}\", URL)\n{setUp}\nHPR_HTTP_SEND T, {mode}\nHPR_TASK_WAIT T\n"
        + "PRINTFORML {RESULT} {HPR_HTTP_STATUS(T)} [%HPR_TASK_TEXT(T)%] %HPR_TASK_ERROR(T)%");

    public static string Script(string body) => $"@ASK(URL)\n#DIMS URL\n#DIM T\n{body}\n";

    public static async Task<string> Run(
        PluginNetworkOptions options,
        string script,
        string url,
        string[] hosts,
        Func<string, string, string?>? secretOf = null,
        string[]? secretHosts = null,
        PluginCallLimits? limits = null)
    {
        using var network = new PluginNetwork(options);
        using var game = new Game(network.For(secretOf), script, url, hosts, secretHosts, limits);
        return await game.Finish();
    }

    public async Task Until(Func<bool> done)
    {
        for (int turn = 0; turn < 100_000; turn++)
        {
            EngineStepStatus status = Engine.Step(1_000_000);
            if (Engine.FaultException is { } fault)
            {
                throw fault;
            }

            if (done())
            {
                return;
            }

            if (status == EngineStepStatus.WaitingAsync)
            {
                await Engine.WhenAsyncReady().WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                Assert.True(status is EngineStepStatus.Running or EngineStepStatus.Yielded, status + "\n" + Output);
            }
        }

        Assert.Fail(Output);
    }

    public async Task<string> Finish()
    {
        await Until(() => Engine.Status == EngineStepStatus.Completed);
        return Output;
    }

    public Task UntilAsked() => Until(() => Engine.Status == EngineStepStatus.WaitingInput);

    public void Answer() =>
        Engine.SubmitInput(new InputResponse(Engine.PendingInputRequest!.GenerationId, IntValue: 1));

    public void Dispose()
    {
        _host.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static string Quoted(string[] texts) => string.Join(',', texts.Select(static t => $"\"{t}\""));

    private static void Write(string root, string name, string text, bool mark = true)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(mark));
    }
}
