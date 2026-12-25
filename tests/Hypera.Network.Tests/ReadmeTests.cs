using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class ReadmeTests : IDisposable
{
    private const string Key = "sk-readme";

    private readonly string _root = Directory.CreateTempSubdirectory("hypera-readme-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Source([CallerFilePath] string path = "") => File.ReadAllText(path);

    private static string Block(string language) => Assert.Single(Blocks(language));

    private static string[] Blocks(string language, [CallerFilePath] string path = "")
    {
        string readme = File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "README.md"));
        int start = readme.IndexOf("## Plugins That Reach Outside (interface 6.1)", StringComparison.Ordinal);
        string section = readme[start..readme.IndexOf("\n## ", start + 1, StringComparison.Ordinal)];
        return [.. Regex.Matches(section, $"```{language}\r?\n(.*?)```", RegexOptions.Singleline).Select(static m => m.Groups[1].Value)];
    }

    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private void Write(string path, string text)
    {
        string file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private async Task<string> Play(int port, IWritableUserStorage saves, string key)
    {
        using var vfs = new PhysicalDirectoryVfs(Path.Combine(_root, "game"));
        PluginCatalog catalog = PluginCatalog.Scan([PluginSource.FromDirectory(Path.Combine(_root, "installed"))]);
        Assert.Empty(catalog.Broken.SelectMany(static b => b.Problems));
        PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, PluginSettings.Empty, PluginPolicy.Default);
        PluginConfigValues values = PluginConfigValues.Empty.With(
            Assert.Single(resolution.Packages).Manifest, "endpoint", $"http://127.0.0.1:{port}/v1");
        var secrets = new Dictionary<(string, string), string> { [("carol.companion", "apiKey")] = key };
        using var tooLate = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken cancellationToken = tooLate.Token;

        using var network = new PluginNetwork(new PluginNetworkOptions { Guard = NetworkGuard.Desktop });
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = true,
            Plugins = resolution.Packages,
            PluginConfig = values,
            WritableStorage = saves,
            Capabilities = new PluginCapabilities
            {
                Network = network.For((plugin, key) => secrets.GetValueOrDefault((plugin, key))),
                Storage = new PluginFileStorage(saves),
            },
        });
        while (host.Engine.Status is not (EngineStepStatus.WaitingInput or EngineStepStatus.Completed or EngineStepStatus.Faulted))
        {
            if (host.Engine.Step() == EngineStepStatus.WaitingAsync)
            {
                await host.Engine.WhenAsyncReady(cancellationToken);
            }
        }

        Assert.Null(host.Engine.FaultException);
        return string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines()).Trim();
    }

    [Fact]
    public async Task TheCompanionOfTheReadme_Speaks_AndRemembersInTheNextGame()
    {
        await using var server = new LoopbackServer(async (request, c) =>
        {
            if (request.Header("Authorization") != "Bearer " + Key)
            {
                await c.Reply("""{"error":"wrong key"}""", 401);
                return;
            }

            await c.StartChunked("Content-Type: text/event-stream");
            foreach (string piece in (string[])["Good ", "evening", ", traveler."])
            {
                await c.Chunk($$$"""data: {"choices":[{"delta":{"content":"{{{piece}}}"}}]}""" + "\n\n");
            }

            await c.Chunk("data: [DONE]\n\n");
            await c.EndChunks();
        });
        Write("game/ERB/EXTENSIONS.ERH", "#HPR_INSTR COMPANION_SAY(STR line)\n");
        Write("game/ERB/MAIN.ERB", "@SYSTEM_TITLE\nCOMPANION_SAY \"Hello.\"\nQUIT\n");
        Write("installed/carol.companion/plugin.json", Block("json"));
        Write("installed/carol.companion/ERB/COMPANION.ERB", Block("erb"));
        var saves = new InMemoryWritableStorage();

        Assert.Equal("(No answer. 401 )", await Play(server.Port, saves, "wrong"));
        Assert.Equal("Good evening, traveler.", await Play(server.Port, saves, Key));
        Assert.Equal("Good evening, traveler.", await Play(server.Port, saves, Key));

        ServerRequest last = server.Requests.Last();
        Assert.Equal(("POST", "/v1/chat/completions"), (last.Method, last.Target));
        JsonNode body = JsonNode.Parse(last.Body)!;
        Assert.Equal(("small", true), ((string?)body["model"], (bool?)body["stream"]));
        Assert.Equal(
            ["user Hello.", "assistant Good evening, traveler.", "user Hello."],
            body["messages"]!.AsArray().Select(static m => $"{m!["role"]} {m["content"]}"));
    }

    [Fact]
    public void TheSettingsPageOfTheReadme_ReadsShowsAndChanges()
    {
        Write("installed/carol.companion/plugin.json", Block("json"));
        Write("installed/carol.companion/ERB/COMPANION.ERB", Block("erb"));
        PluginManifest manifest = Assert.Single(PluginCatalog.Scan([PluginSource.FromDirectory(Path.Combine(_root, "installed"))]).Plugins).Package.Manifest;
        var shown = new List<string>();
        void show(string label, PluginConfigKind kind, string value) => shown.Add($"{label} {kind} {value}");
        void report(Diagnostic? problem) => Assert.Fail(problem?.ToString());
        const string entered = "http://127.0.0.1:11434/v1";
        byte[] file = """{"carol.companion":{"model":"large"}}"""u8.ToArray();

        if (!PluginConfigValues.TryParse(file, "plugin-settings.json", out PluginConfigValues values, out Diagnostic? problem))
        {
            report(problem);
        }

        foreach (PluginConfigField field in manifest.Config)
        {
            show(field.Label?.For("en") ?? field.Key, field.Kind, values.Read(manifest, field));
        }

        values = values.With(manifest, "endpoint", entered);
        file = values.ToUtf8Json();

        Assert.Equal(["Service String https://api.example.com/v1", "API key Secret ", "model String large"], shown);
        JsonNode written = JsonNode.Parse(file)!["carol.companion"]!;
        Assert.Equal((entered, "large"), ((string?)written["endpoint"], (string?)written["model"]));
        Assert.ThrowsAny<ArgumentException>(() => values.With(manifest, "model", new string('x', PluginConfigField.LongestString + 1)));
        Assert.Equal("https://api.example.com/v1", values.With(manifest, "endpoint", null).Read(manifest, manifest.Config[0]));
    }

    [Fact]
    public void TheHostCodeOfTheReadme_IsTheCodeThatRunsHere()
    {
        string[] blocks = Blocks("csharp");
        Assert.Equal(2, blocks.Length);
        Assert.All(blocks, static b => Assert.Contains(Flat(b), Flat(Source()), StringComparison.Ordinal));
    }
}
