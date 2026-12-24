using System.Text;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.PluginTestDirectory;

namespace Hypera.Tests.Plugins;

public sealed class PluginSelectionTests : IDisposable
{
    private readonly PluginTestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Scan_TakesTheFirstSource_AndTheHighestVersionWithinIt()
    {
        string own = _dir.Sub("own");
        string shared = _dir.Sub("shared");
        Plugin(own, "old", Manifest("a", "1.9.0"));
        Plugin(own, "new", Manifest("a", "1.10.0"));
        Plugin(shared, "newest", Manifest("a", "2.0.0"));
        Plugin(shared, "b", Manifest("b"));

        PluginCatalog catalog = Scan(own, shared, Path.Combine(_dir.Root, "absent"));

        Assert.Empty(catalog.Broken);
        Assert.Equal(["a 1.10.0", "b 1.0.0"], catalog.Plugins.Select(c => $"{c.Package.Id} {c.Package.Version}"));
    }

    [Fact]
    public void Scan_ListsBrokenPlugins_AndKeepsGoing()
    {
        string own = _dir.Sub("own");
        string shared = _dir.Sub("shared");
        File.WriteAllBytes(Path.Combine(own, "0-corrupt.hpx"), Encoding.ASCII.GetBytes("HEPK not really"));
        Plugin(own, "1-handler", Manifest("a", "2.0.0"), "@OTHER\n");
        Plugin(shared, "a", Manifest("a"));
        PluginPackageWriter.Pack(Plugin(_dir.Sub("src"), "b", Manifest("b")), Path.Combine(own, "b.hpx"));

        PluginCatalog catalog = Scan(own, shared);

        Assert.Equal(["a 1.0.0", "b 1.0.0"], catalog.Plugins.Select(c => $"{c.Package.Id} {c.Package.Version}"));
        Assert.Equal([null, "a"], catalog.Broken.Select(b => b.Id));
        Assert.Contains(catalog.Broken[1].Problems, p => p.Code == "HPX1120");
    }

    [Fact]
    public void Scan_ReadsShippedPluginsFromAGamePackage_AndInstalledOnesWin()
    {
        string game = _dir.Sub("game");
        string plugins = Path.Combine(game, "plugins");
        PluginPackageWriter.Pack(Plugin(_dir.Sub("src"), "b", Manifest("b")), Path.Combine(Directory.CreateDirectory(plugins).FullName, "b.hpx"));
        Plugin(plugins, "c", Manifest("c"));
        Plugin(plugins, "a", Manifest("a", "9.0.0"));
        File.WriteAllBytes(Path.Combine(plugins, "legacy.dll"), [1]);
        string installed = _dir.Sub("installed");
        Plugin(installed, "a", Manifest("a"));
        using var vfs = new PhysicalDirectoryVfs(game);

        PluginCatalog catalog = PluginCatalog.Scan([PluginSource.FromDirectory(installed), PluginSource.FromPackage(vfs)]);

        Assert.Empty(catalog.Broken);
        Assert.Equal(["a 1.0.0 False", "b 1.0.0 True", "c 1.0.0 True"], catalog.Plugins.Select(c => $"{c.Package.Id} {c.Package.Version} {c.IsShipped}"));
    }

    [Fact]
    public void Resolve_OrdersByPriorityThenId_AndPlacesStayFixed()
    {
        string dir = _dir.Sub("p");
        Plugin(dir, "c", Manifest("c", priority: 5));
        Plugin(dir, "b", Manifest("b"));
        Plugin(dir, "a", Manifest("a"));

        PluginResolution first = PluginSelection.Resolve(Scan(dir).Plugins, PluginSettings.Empty);

        Assert.Equal(["c", "a", "b"], Ids(first));
        Assert.All(first.Settings.Entries, e => Assert.True(e.Enabled));

        // An update raises b above everything; a new plugin slots in by priority.
        Plugin(dir, "b2", Manifest("b", "2.0.0", priority: 100));
        Plugin(dir, "d", Manifest("d", priority: 1));
        PluginResolution second = PluginSelection.Resolve(Scan(dir).Plugins, first.Settings);

        Assert.Equal(["c", "d", "a", "b"], Ids(second));
        Assert.Equal(new PluginVersion(2, 0, 0), second.Plugins[3].Package.Version);
        Assert.Equal(second.Settings, PluginSelection.Resolve(Scan(dir).Plugins, second.Settings).Settings);
    }

    [Fact]
    public void Resolve_KeepsUserOrder_AbsentAndDisabledEntries_AndLeavesOutNewerInterfaces()
    {
        string dir = _dir.Sub("p");
        Plugin(dir, "a", Manifest("a"));
        Plugin(dir, "b", Manifest("b"));
        Plugin(dir, "c", Manifest("c", engine: "6.10"));
        var settings = new PluginSettings([new("b", true), new("gone", true), new("a", false), new("b", false)]);

        PluginResolution result = PluginSelection.Resolve(Scan(dir).Plugins, settings);

        Assert.Equal(["b"], Ids(result));
        Assert.Equal(["b", "gone", "a", "c"], result.Settings.Entries.Select(e => e.Id));
        LeftOutPlugin left = Assert.Single(result.LeftOut);
        Assert.Equal("c", left.Candidate.Package.Id);
        Assert.Equal("HPX1201", left.Reason.Code);
    }

    [Fact]
    public void Resolve_PutsShippedPluginsLast_AndFollowsThePolicy()
    {
        string game = _dir.Sub("game");
        Plugin(Path.Combine(game, "plugins"), "s", Manifest("s", priority: 100));
        string installed = _dir.Sub("installed");
        Plugin(installed, "u", Manifest("u", priority: -100));
        using var vfs = new PhysicalDirectoryVfs(game);
        var candidates = PluginCatalog.Scan([PluginSource.FromDirectory(installed), PluginSource.FromPackage(vfs)]).Plugins;

        PluginResolution all = PluginSelection.Resolve(candidates, new PluginSettings([new("s", true)]));
        PluginResolution server = PluginSelection.Resolve(candidates, PluginSettings.Empty, new PluginPolicy { AllowShipped = false });
        PluginResolution none = PluginSelection.Resolve(candidates, PluginSettings.Empty, new PluginPolicy { AllowPlugins = false });

        Assert.Equal(["u", "s"], Ids(all));
        Assert.Equal(["u"], Ids(server));
        Assert.Empty(none.Plugins);
    }

    [Fact]
    public void Settings_RoundTrip_AndRejectWhatTheyCannotRead()
    {
        var settings = new PluginSettings([new("b", false), new("a", true)]);

        Assert.True(PluginSettings.TryParse(settings.ToUtf8Json(), null, out PluginSettings read, out _));
        Assert.Equal(settings, read);

        foreach (string bad in new[] { "{", "[]", """{"plugins":[{"id":"a"}]}""", """{"plugins":[{"id":"\ud800","enabled":true}]}""" })
        {
            Assert.False(PluginSettings.TryParse(Encoding.UTF8.GetBytes(bad), "settings.json", out _, out var problem));
            Assert.Equal("HPX1202", problem!.Value.Code);
        }
    }

    private static PluginCatalog Scan(params string[] directories) =>
        PluginCatalog.Scan(directories.Select(PluginSource.FromDirectory));

    private static IEnumerable<string> Ids(PluginResolution resolution) => resolution.Plugins.Select(c => c.Package.Id);
}
