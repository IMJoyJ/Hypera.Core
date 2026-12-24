using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class PluginAuthorToolTests : IDisposable
{
    private readonly PluginTestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Check_AlsoNamesWhatIsLookedUpInTheGame()
    {
        string folder = PluginTestDirectory.Plugin(
            _dir.Root, "a", PluginTestDirectory.Manifest("a"), PluginTestDirectory.Script + "CALL GAME_FUNCTION\n");

        Assert.DoesNotContain(PluginPackage.Open(folder).Problems, static d => d.Severity == DiagnosticSeverity.Info);
        PluginLoadResult checkedResult = PluginPackage.Check(folder);
        Assert.NotNull(checkedResult.Package);
        Diagnostic info = Assert.Single(checkedResult.Problems, static d => d.Code == "ERA1935");
        Assert.Equal(("ERB/main.ERB", 3), (info.FilePath, info.Span.StartLine));
    }

    [Fact]
    public void ShippedFolders_GoIntoTheGamePackageAsOneFileEach_WithoutTheirSources()
    {
        string game = _dir.Sub("game");
        PluginTestDirectory.Plugin(Path.Combine(game, "plugins"), "a", PluginTestDirectory.Manifest("a"));
        Directory.CreateDirectory(Path.Combine(game, "ERB"));
        File.WriteAllText(Path.Combine(game, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nQUIT\n");

        ShippedPlugins shipped = PluginPackageWriter.PackShipped(game);
        string hep = Path.Combine(_dir.Root, "game.hep");
        HepPackageWriter.PackDirectoryV2(
            game, hep, includeFileFilter: path => !shipped.IsSource(path), extraEntries: shipped.Entries);

        Assert.False(shipped.Failed);
        using var vfs = new HepArchiveVfs(hep);
        Assert.Equal(["plugins/a.hpx"], vfs.EnumerateFiles("plugins", "*", recursive: true));
        PluginCandidate candidate = Assert.Single(PluginCatalog.Scan([PluginSource.FromPackage(vfs)]).Plugins);
        Assert.Equal(("a", true), (candidate.Package.Id, candidate.IsShipped));
    }

    [Fact]
    public void AShippedFolderThatCannotBeUsed_IsReported()
    {
        string game = _dir.Sub("game");
        PluginTestDirectory.Plugin(Path.Combine(game, "plugins"), "a", PluginTestDirectory.Manifest("a"), "@OTHER\nRETURN\n");

        ShippedPlugins shipped = PluginPackageWriter.PackShipped(game);

        Assert.True(shipped.Failed);
        Assert.Empty(shipped.Entries);
        Assert.Contains(Assert.Single(shipped.Results).Problems, static d => d.Code == "HPX1120");
    }
}
