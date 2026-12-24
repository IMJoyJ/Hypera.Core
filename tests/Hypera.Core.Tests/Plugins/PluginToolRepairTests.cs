using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

/// <summary>What the packing and replay tools may trust: nothing is lost or swapped without a word.</summary>
public sealed class PluginToolRepairTests : IDisposable
{
    private readonly PluginTestDirectory _dir = new();
    private readonly LinkerTestKit _kit = new();

    public void Dispose()
    {
        _dir.Dispose();
        _kit.Dispose();
    }

    private string Project => _dir.Sub("game");

    private string Plugins => Path.Combine(Project, "plugins");

    private static string Folder(string parent, string name, string? id = null) =>
        PluginTestDirectory.Plugin(parent, name, PluginTestDirectory.Manifest(id ?? name));

    private void Hpx(string name, string id)
    {
        Directory.CreateDirectory(Plugins);
        PluginPackageWriter.Pack(Folder(_dir.Sub("sources"), id), Path.Combine(Plugins, name));
    }

    private void Refused(params string[] named)
    {
        ShippedPlugins shipped = PluginPackageWriter.PackShipped(Project);
        Assert.True(shipped.Failed);
        string said = string.Join('\n', shipped.Results.SelectMany(static r => r.Problems.Select(p => $"{r.PathOf(p)}: {p.Message}")))
            .Replace('\\', '/');
        Assert.All(named, name => Assert.Contains(name, said, StringComparison.Ordinal));
    }

    [Fact]
    public void AShippedFileThatIsCutShort_StopsPacking()
    {
        Hpx("x.hpx", "x");
        string path = Path.Combine(Plugins, "x.hpx");
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..100]);

        Refused("plugins/x.hpx");
    }

    [Fact]
    public void AFolderAndAFile_ThatBecomeTheSameFile_StopPacking()
    {
        Hpx("x.hpx", "other");
        Folder(Plugins, "X", "mine");

        Refused("plugins/X", "x.hpx");
    }

    [Fact]
    public void TwoEntriesWithOneId_StopPacking()
    {
        Hpx("b.hpx", "same");
        Folder(Plugins, "a", "same");

        Refused("plugins/a", "plugins/b.hpx", "same");
    }

    [Theory]
    [InlineData("x/plugins.json,x/ERB/a.ERB", "plugins.json")]
    [InlineData("x/inner/plugin.json", "x/inner/plugin.json")]
    [InlineData("x/ERB/deeper/a.ERB", "plugins/x")]
    [InlineData("x/a.erh", "plugins/x")]
    public void AFolderWithoutAUsableManifest_StopsPacking(string files, string named)
    {
        Files(files);

        Refused("plugins/x", named);
    }

    [Theory]
    [InlineData("OldData/words.txt")]
    [InlineData("x/notes.txt,x/plugins.json")]
    [InlineData("x/a/b/c/deep.ERB")]
    public void AFolderThatIsNoAttemptAtAPlugin_IsDataOfTheGame(string files)
    {
        Files(files);

        ShippedPlugins shipped = PluginPackageWriter.PackShipped(Project);

        Assert.Empty(shipped.Results);
        Assert.All(files.Split(','), file => Assert.False(shipped.IsSource("plugins/" + file)));
    }

    [Fact]
    public void AFolderOfDataWithTheNameOfAPluginFile_StopsPacking()
    {
        Folder(Plugins, "x");
        Files("x.hpx/words.txt");

        Refused("plugins/x.hpx", "plugins/x");
    }

    [Theory]
    [InlineData("en", "plugin.json is not valid JSON (line 2, column 2).")]
    [InlineData("zh-CN", "plugin.json 不是有效的 JSON（第 2 行第 2 列）。")]
    public void DamagedJson_IsSaidInTheUsersLanguage_WithItsPlace(string language, string said)
    {
        string folder = Folder(Plugins, "x");
        File.WriteAllText(Path.Combine(folder, "plugin.json"), "{\n}}");

        Diagnostic problem = Assert.Single(PluginPackage.Open(folder).Problems);

        Assert.Equal(said, problem.FormatMessage(HyperaLocalizer.Default, language));
    }

    [Theory]
    [InlineData("en", "This save state was made by a newer Hypera and cannot be loaded.")]
    [InlineData("zh-CN", "此即时存档由更新版本的 Hypera 制作，无法读取。")]
    public void ASaveStateOfANewerVersion_IsSaidInTheUsersLanguage(string language, string said)
    {
        using HyperaGameHost host = Game(Script, Header, [Saying("alice.save")]);
        host.Engine.Language = language;
        byte[] state = host.Engine.ExportSaveState();
        state[4] = 99;

        Assert.Equal(said, host.Engine.ImportSaveState(state).ErrorMessage);
    }

    private void Files(string files)
    {
        foreach (string file in files.Split(','))
        {
            string path = Path.Combine(Plugins, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
        }
    }

    [Fact]
    public void APluginForANewerEngine_StopsPacking_AndNamesBothVersions()
    {
        PluginTestDirectory.Plugin(Plugins, "n", PluginTestDirectory.Manifest("n", engine: "7.0"));

        Refused("plugins/n", "7.0", PluginInterface.Version);
    }

    [Fact]
    public void TheSameProject_GivesTheSameFile()
    {
        File.WriteAllText(Path.Combine(Project, "a.txt"), "a");
        string first = Path.Combine(_dir.Root, "1.hep");
        string second = Path.Combine(_dir.Root, "2.hep");

        HepPackageWriter.PackDirectoryV2(Project, first);
        Thread.Sleep(20);
        HepPackageWriter.PackDirectoryV2(Project, second);

        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
    }

    private const string Script = "@SYSTEM_TITLE\nGO\nINPUT\nGO\nINPUT\n";
    private const string Header = "#HPR_INSTR GO()\n";

    private ReplayTape Record(PluginPackage plugin)
    {
        using HyperaGameHost host = Game(Script, Header, [plugin]);
        using var recorder = new ReplayRecorder(host.Engine);
        host.Engine.StartSystemFlow();
        host.Engine.Step(100_000);
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 1));
        host.Engine.Step(100_000);
        return ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
    }

    private PluginPackage Saying(string id) => _kit.Plugin(id, $"@H\nPRINTL {id}\n", ["GO()=H"]);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void SeekingARecording_ChecksThePluginsFirst(int target)
    {
        ReplayTape tape = Record(Saying("alice.tape"));
        using HyperaGameHost other = Game(Script, Header, [Saying("bob.tape")], seed: tape.Header.InitialRandomSeed);
        using var player = new ReplayPlayer(other.Engine, tape);

        ReplaySeekResult seek = player.SeekToInputIndex(target);

        Assert.False(seek.Succeeded);
        Assert.Equal(ReplayDivergenceKind.PluginMismatch, seek.Divergence?.Kind);
    }

    [Fact]
    public void APlayerThatMakesItsOwnEngine_ChecksThatEnginesPlugins()
    {
        ReplayTape tape = Record(Saying("alice.tape"));
        using HyperaGameHost same = Game(Script, Header, [Saying("alice.tape")], seed: tape.Header.InitialRandomSeed);
        using HyperaGameHost other = Game(Script, Header, [Saying("bob.tape")], seed: tape.Header.InitialRandomSeed);
        using var player = new ReplayPlayer(same.Engine, tape);

        ReplayStepResult started = player.Initialize((_, boundary) =>
        {
            other.Engine.Boundary = boundary;
            return other.Engine;
        });

        Assert.Equal(ReplayDivergenceKind.PluginMismatch, started.Divergence?.Kind);
    }
}
