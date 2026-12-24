using System.IO.Compression;
using System.Text;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Core.Tests.Plugins;

public sealed class PluginHostFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hypera_hostfiles_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("plugins.json")]
    [InlineData("me.thing.hpx")]
    [InlineData("me.thing.tmp")]
    [InlineData("me.thing.old")]
    [InlineData("con")]
    [InlineData("nul.lamp")]
    [InlineData("com0.lamp")]
    [InlineData("lpt9")]
    [InlineData("me..lamp")]
    [InlineData("me.-lamp")]
    [InlineData("me-.lamp")]
    [InlineData(".lamp")]
    [InlineData("lamp.")]
    public void An_Id_That_A_Host_Cannot_Use_As_A_File_Name_Is_Refused(string id)
    {
        PluginLoadResult result = Open(id);

        Assert.Null(result.Package);
        Assert.Contains(result.Problems, static p => p.Code == "HPX1005");
    }

    [Theory]
    [InlineData("me.con")]
    [InlineData("json.lamp")]
    [InlineData("console")]
    [InlineData("com10")]
    [InlineData("me.lamp-2")]
    public void Names_That_Only_Look_Like_A_Reserved_One_Are_Kept(string id) => Assert.NotNull(Open(id).Package);

    [Fact]
    public void Fields_A_Newer_Version_Wrote_Survive_A_Change()
    {
        const string newer = """
            {"schema":2,"plugins":[{"id":"a.b","enabled":true,"grants":["net"],"note":null}],"profile":{"name":"x"}}
            """;
        Assert.True(PluginSettings.TryParse(Encoding.UTF8.GetBytes(newer), null, out PluginSettings read, out _));

        PluginSettings changed = PluginSelection
            .Resolve([new PluginCandidate(Open("c.d").Package!, IsShipped: false)], read)
            .Settings;
        changed = changed with { Entries = [.. changed.Entries.Select(static e => e with { Enabled = false })] };

        string written = Encoding.UTF8.GetString(changed.ToUtf8Json());
        Assert.True(PluginSettings.TryParse(Encoding.UTF8.GetBytes(written), null, out PluginSettings again, out _));
        Assert.Equal(changed, again);
        Assert.Contains("\"grants\"", written, StringComparison.Ordinal);
        Assert.Contains("\"note\": null", written, StringComparison.Ordinal);
        Assert.Contains("\"schema\": 2", written, StringComparison.Ordinal);
        Assert.Contains("\"profile\"", written, StringComparison.Ordinal);
        Assert.NotEqual(read, read with { UnknownFields = null });
    }

    [Fact]
    public void The_Hosts_Folder_Beside_The_Saves_Is_Never_Part_Of_The_Game()
    {
        string game = Path.Combine(_root, "game");
        Write(Path.Combine(game, "ERB", "G.ERB"), "@SYSTEM_TITLE\n");
        Write(Path.Combine(game, ".extra", "kept.txt"), "kept");
        Write(Path.Combine(game, ".hypera", "game", "plugins", "a.b", "ERB", "P.ERB"), "@H\n");

        using (var vfs = new PhysicalDirectoryVfs(game, includeDotDirectories: true))
        {
            Assert.Equal([".extra/kept.txt", "ERB/G.ERB"], vfs.EnumerateFiles().Order(StringComparer.OrdinalIgnoreCase));
            Assert.DoesNotContain(vfs.Directories, static d => d.Contains(".hypera", StringComparison.OrdinalIgnoreCase));
        }

        string hep = Path.Combine(_root, "game.hep");
        HepPackageWriter.PackDirectory(game, hep, includeDotDirectories: true);
        using (var packed = new HepArchiveVfs(hep))
        {
            Assert.DoesNotContain(packed.EnumerateFiles(), static f => f.Contains(".hypera", StringComparison.OrdinalIgnoreCase));
        }

        string zip = Path.Combine(_root, "game.zip");
        ZipFile.CreateFromDirectory(game, zip);
        using var zipped = new ZipArchiveVfs(zip);
        Assert.DoesNotContain(zipped.EnumerateFiles(), static f => f.Contains(".hypera", StringComparison.OrdinalIgnoreCase));
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private PluginLoadResult Open(string id)
    {
        string folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Write(Path.Combine(folder, "plugin.json"), $$"""{"schema":1,"id":"{{id}}","version":"1.0.0","engine":"6.0"}""");
        return PluginPackage.Open(folder);
    }
}
