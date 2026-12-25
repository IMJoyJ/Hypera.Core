using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class ReadmePluginExampleTests
{
    private static string Source([CallerFilePath] string path = "") => File.ReadAllText(path);

    private static string Readme([CallerFilePath] string path = "") => File.ReadAllText(
        Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "..", "README.md"));

    private static string[] Blocks(string language) =>
    [
        .. Regex.Matches(Section(), $"```{language}\r?\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value),
    ];

    private static string Section()
    {
        string readme = Readme();
        int start = readme.IndexOf("## Plugins (`.hpx`)", StringComparison.Ordinal);
        return readme[start..readme.IndexOf("\n## ", start + 1, StringComparison.Ordinal)];
    }

    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    private static void Write(string root, string path, string text)
    {
        string file = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static (string Printed, ColorTransition? Overlay, EngineStepStatus Status) Play(string gameDirectory, string installedPlugins)
    {
        using var vfs = new PhysicalDirectoryVfs(gameDirectory);
        PluginSettings settings = PluginSettings.Empty;
        PluginCatalog catalog = PluginCatalog.Scan(
        [
            PluginSource.FromDirectory(installedPlugins),
            PluginSource.FromPackage(vfs),
        ]);
        PluginResolution resolution = PluginSelection.Resolve(catalog.Plugins, settings, PluginPolicy.Default);
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = true,
            Plugins = [.. resolution.Plugins.Select(p => p.Package)],
            HostEnvironment = new HyperaEnvironment("desktop", PluginsAllowed: true),
        });

        Assert.Empty(catalog.Broken);
        Assert.Empty(resolution.LeftOut);
        for (int i = 0; i < 100 && host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            host.Engine.Step(500_000);
        }

        Assert.Null(host.Engine.FaultException);
        return (string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines()), host.Engine.ConsoleBuffer.Overlay, host.Engine.Status);
    }

    [Fact]
    public void TheExampleOfTheReadme_RunsWithAndWithoutItsPlugin()
    {
        string[] scripts = Blocks("erb");
        Assert.Equal(2, scripts.Length);
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string game = Path.Combine(root.FullName, "game");
            string installed = Path.Combine(root.FullName, "installed");
            Write(game, "ERB/EXTENSIONS.ERH", Assert.Single(Blocks("erh")));
            Write(game, "ERB/MAIN.ERB", scripts[0]);

            (string printed, ColorTransition? overlay, EngineStepStatus status) = Play(game, installed);
            Assert.DoesNotContain("The guest feels", printed, StringComparison.Ordinal);
            Assert.Null(overlay);
            Assert.Equal(EngineStepStatus.Completed, status);

            Write(installed, "alice.lantern/plugin.json", Assert.Single(Blocks("json")));
            Write(installed, "alice.lantern/ERB/LANTERN.ERB", scripts[1]);

            (printed, overlay, status) = Play(game, installed);
            Assert.Contains("The guest feels at ease.", printed, StringComparison.Ordinal);
            Assert.Equal(300, overlay!.DurationMs);
            Assert.Equal(EngineStepStatus.Completed, status);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheHostCodeOfTheReadme_IsTheCodeThatRunsHere() =>
        Assert.Contains(Flat(Assert.Single(Blocks("csharp"))), Flat(Source()), StringComparison.Ordinal);
}
