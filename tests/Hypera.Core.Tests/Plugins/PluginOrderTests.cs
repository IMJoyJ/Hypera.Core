using System.Text;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.PluginTestDirectory;

namespace Hypera.Tests.Plugins;

public sealed class PluginOrderTests : IDisposable
{
    private readonly PluginTestDirectory _dir = new();
    private int _folders;

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("a, x, b needs a", "b a x")]
    [InlineData("b needs a, x, a", "b x a")]
    [InlineData("a, b needs a, c needs a, x", "b c a x")]
    [InlineData("a, b needs a, c needs b", "c b a")]
    [InlineData("a, x, b after a", "b a x")]
    [InlineData("x, b after gone", "x b")]
    [InlineData("a needs b any, x, b needs a any", "a x b")]
    [InlineData("a, x, r replaces gone, b needs gone", "a x b r")]
    [InlineData("a needs c, x, b after c, c", "a x b c")]
    public void AnAddition_MovesToTheTopOfItsBase_AndTheRestKeepsItsPlace(string plugins, string expected)
    {
        PluginResolution result = Resolve(plugins);

        Assert.Equal(expected, Order(result));
        Assert.Equal(expected.Split(' ').Reverse(), result.LoadOrder.Select(c => c.Package.Id));
        Assert.Empty(result.LeftOut);
        Assert.Empty(result.Notes);
        Assert.Equal(plugins.Split(", ").Select(p => p.Split(' ')[0]), result.Settings.Entries.Select(e => e.Id));
    }

    [Theory]
    [InlineData("x, b needs a", "x", "b HPX1203 a 1.0.0")]
    [InlineData("a off, b needs a", "", "b HPX1204 a")]
    [InlineData("a 0.9.0, b needs a", "a", "b HPX1205 a 1.0.0 1 0.9.0")]
    [InlineData("a 2.0.0, b needs a", "a", "b HPX1205 a 1.0.0 1 2.0.0")]
    [InlineData("a 1.7.3, b needs a", "b a", "")]
    [InlineData("a off, r replaces a 1.4.0, b needs a", "b r", "")]
    [InlineData("a off, r replaces a 0.9.0, b needs a", "r", "b HPX1205 a 1.0.0 1 0.9.0 r")]
    [InlineData("c needs b, b needs a", "", "c HPX1206 b|b HPX1203 a 1.0.0")]
    [InlineData("a future, b needs a", "", "a HPX1201 7.0 6.1|b HPX1206 a")]
    [InlineData("a, r replaces a", "a", "r HPX1207 a")]
    [InlineData("a, r replaces a, b needs r", "a", "r HPX1207 a|b HPX1206 r")]
    [InlineData("r replaces a, s replaces a", "r", "s HPX1207 a r")]
    [InlineData("a needs b, b needs a, c needs a, x", "x", "a HPX1208 a > b > a|b HPX1208 b > a > b|c HPX1206 a")]
    public void APluginWhoseRelationsFail_IsLeftOutWithItsOwnReason(string plugins, string kept, string reasons)
    {
        PluginResolution result = Resolve(plugins);

        Assert.Equal(kept, Order(result));
        Assert.Equal(reasons, string.Join("|", result.LeftOut.Select(l => string.Join(" ", [l.Reason.Arguments[0], l.Reason.Code, .. l.Reason.Arguments[1..]]))));
        Assert.All(result.LeftOut, l =>
        {
            Assert.Equal(l.Candidate.Package.Id, l.Reason.Arguments[0]);
            Assert.Equal(l.Candidate.Package.Location, l.Reason.FilePath);
            Assert.Equal(l.Reason.Message, l.Reason.FormatMessage(HyperaLocalizer.Default, "en"));
        });
    }

    [Fact]
    public void AWishThatCannotBeMet_IsNoted_AndChangesNothing()
    {
        PluginResolution result = Resolve("a after b, b needs a, c after d, d after c");

        Assert.Equal("b a c d", Order(result));
        Assert.Equal(["HPX1209 a b", "HPX1209 d c"], result.Notes.Select(n => $"{n.Code} {string.Join(" ", n.Arguments)}"));
        Assert.All(result.Notes, n => Assert.Equal(DiagnosticSeverity.Info, n.Severity));
    }

    [Fact]
    public void AShippedAddition_ComesAfterTheInstalledPluginItNeeds()
    {
        string game = _dir.Sub("game");
        Add(Path.Combine(game, "plugins"), "patch needs lib");
        Add(Path.Combine(game, "plugins"), "own");
        string installed = _dir.Sub("installed");
        Add(installed, "lib");
        Add(installed, "z");
        using var vfs = new PhysicalDirectoryVfs(game);

        PluginResolution result = PluginSelection.Resolve(
            PluginCatalog.Scan([PluginSource.FromDirectory(installed), PluginSource.FromPackage(vfs)]).Plugins, PluginSettings.Empty);

        Assert.Equal("patch lib z own", Order(result));
    }

    [Fact]
    public void NewPlugins_StayOffWhenTheHostAsksForThat_AndAreListedOnce()
    {
        var policy = new PluginPolicy { AutoEnableNewPlugins = false };
        string dir = _dir.Sub("p");
        Add(dir, "a");
        Add(dir, "b");
        var settings = new PluginSettings([new("a", true)]);

        PluginResolution first = PluginSelection.Resolve(Scan(dir), settings, policy);
        PluginResolution second = PluginSelection.Resolve(Scan(dir), first.Settings, policy);

        Assert.Equal("a", Order(first));
        Assert.Equal(["b"], first.NewPlugins.Select(c => c.Package.Id));
        Assert.Equal(new PluginSettings([new("a", true), new("b", false)]), first.Settings);
        Assert.Empty(second.NewPlugins);
        Assert.Equal(first.Settings, second.Settings);
        Assert.Equal(["b"], PluginSelection.Resolve(Scan(dir), settings).NewPlugins.Select(c => c.Package.Id));
    }

    [Fact]
    public void AnyMixOfRelations_IsArrangedOnceAndForAll()
    {
        var random = new Random(20270101);
        for (int round = 0; round < 60; round++)
        {
            string dir = _dir.Sub("mix" + round);
            int count = random.Next(2, 9);
            var relations = new List<(string Upper, string Lower, bool Needs)>();
            for (int i = 0; i < count; i++)
            {
                string id = ((char)('a' + i)).ToString();
                string relation = "";
                if (random.Next(3) > 0)
                {
                    string other = ((char)('a' + random.Next(count))).ToString();
                    bool needs = random.Next(2) == 0;
                    if (other != id)
                    {
                        relation = needs ? " needs " + other : " after " + other;
                        relations.Add((id, other, needs));
                    }
                }

                Add(dir, id + relation);
            }

            PluginResolution first = PluginSelection.Resolve(Scan(dir), PluginSettings.Empty);
            string[] order = [.. first.Plugins.Select(c => c.Package.Id)];
            string[] ignored = [.. first.Notes.Select(n => string.Join(" ", n.Arguments))];

            Assert.Equal(count, order.Length + first.LeftOut.Length);
            Assert.All(relations.Where(r => order.Contains(r.Upper)), r =>
            {
                Assert.True(!r.Needs || order.Contains(r.Lower));
                Assert.True(!order.Contains(r.Lower) || ignored.Contains($"{r.Upper} {r.Lower}")
                    || Array.IndexOf(order, r.Upper) < Array.IndexOf(order, r.Lower));
            });
            string[] free = [.. order.Where(id => !relations.Any(r => r.Upper == id && order.Contains(r.Lower)))];
            Assert.Equal(free.Order(StringComparer.Ordinal), free);

            var arranged = new PluginSettings([.. first.Plugins.Select(c => new PluginSettingsEntry(c.Package.Id, true))]);
            PluginResolution again = PluginSelection.Resolve(first.Plugins, arranged);
            Assert.Equal(order, again.Plugins.Select(c => c.Package.Id));
            Assert.Empty(again.LeftOut);
        }
    }

    [Theory]
    [InlineData("6.0", "\"requires\":{\"b\":\"1.0\"}", "HPX1019", "requires")]
    [InlineData("6.0", "\"after\":[\"b\"]", "HPX1019", "after")]
    [InlineData("6.0", "\"replaces\":{\"b\":\"1.0\"}", "HPX1019", "replaces")]
    [InlineData("6.0", "\"state\":\"b\"", "HPX1019", "state")]
    [InlineData("6.1", "\"requires\":[\"b\"]", "HPX1003", "requires")]
    [InlineData("6.1", "\"requires\":{\"b\":1}", "HPX1003", "requires.b")]
    [InlineData("6.1", "\"requires\":{\"b\":\"one\"}", "HPX1021", "requires.b")]
    [InlineData("6.1", "\"requires\":{\"B b\":\"1.0\"}", "HPX1005", "requires.B b")]
    [InlineData("6.1", "\"requires\":{\"a\":\"1.0\"}", "HPX1020", "requires.a")]
    [InlineData("6.1", "\"requires\":{\"x.y\":{\"order\":\"any\"}}", "HPX1002", "requires.x.y.version")]
    [InlineData("6.1", "\"requires\":{\"x.y\":{\"version\":\"1.0\",\"order\":\"before\"}}", "HPX1022", "requires.x.y.order")]
    [InlineData("6.1", "\"requires\":{\"b\":\"1.0\",\"b\":\"1.1\"}", "HPX1010", "requires.b")]
    [InlineData("6.1", "\"after\":{}", "HPX1003", "after")]
    [InlineData("6.1", "\"after\":[1]", "HPX1003", "after[0]")]
    [InlineData("6.1", "\"after\":[\"b\",\"a\"]", "HPX1020", "after[1]")]
    [InlineData("6.1", "\"replaces\":{\"b\":\"\"}", "HPX1021", "replaces.b")]
    [InlineData("6.1", "\"requires\":{\"b\":\"1.0\"},\"replaces\":{\"b\":\"1.0\"}", "HPX1023", "replaces.b")]
    [InlineData("6.1", "\"state\":\"No\"", "HPX1005", "state")]
    public void Manifest_Errors_NameTheField(string engine, string fields, string code, string field)
    {
        string json = $$"""{"schema":1,"id":"a","version":"1.0.0","engine":"{{engine}}",{{fields}}}""";

        Assert.False(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), null, out _, out var problems));
        Diagnostic problem = Assert.Single(problems);
        Assert.Equal((code, field), (problem.Code, problem.Arguments[0]));
        Assert.Equal(problem.Message, problem.FormatMessage(HyperaLocalizer.Default, "en"));
    }

    [Fact]
    public void Manifest_ReadsEveryRelation()
    {
        const string json = """
            {"schema":1,"id":"a","version":"1.0.0","engine":"6.1",
             "requires":{"b":"1.2","c.d":{"version":"0.3.4","order":"any"}},"after":["e"],"replaces":{"f":"2.0"}}
            """;

        Assert.True(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), null, out PluginManifest? manifest, out var problems));

        Assert.Empty(problems);
        Assert.Equal(new PluginRequirement[] { new("b", new(1, 2, 0)), new("c.d", new(0, 3, 4)) { IsAnyOrder = true } }, manifest.Requires);
        Assert.Equal("e", Assert.Single(manifest.After));
        Assert.Equal(new PluginReplacement("f", new(2, 0, 0)), Assert.Single(manifest.Replaces));
        Assert.Equal("f", manifest.State);
    }

    private PluginResolution Resolve(string plugins)
    {
        string dir = _dir.Sub("p");
        foreach (string plugin in plugins.Split(", "))
        {
            Add(dir, plugin);
        }

        return PluginSelection.Resolve(
            Scan(dir),
            new PluginSettings([.. plugins.Split(", ").Select(p => new PluginSettingsEntry(p.Split(' ')[0], !p.EndsWith(" off", StringComparison.Ordinal)))]));
    }

    private void Add(string directory, string plugin)
    {
        string[] words = plugin.Split(' ');
        string version = words.Length == 2 && char.IsDigit(words[1][0]) ? words[1] : "1.0.0";
        string fields = words.Length < 3 ? "" : words[1] switch
        {
            "needs" when words.Length > 3 => $"\"requires\":{{\"{words[2]}\":{{\"version\":\"1.0\",\"order\":\"any\"}}}},",
            "needs" => $"\"requires\":{{\"{words[2]}\":\"1.0\"}},",
            "after" => $"\"after\":[\"{words[2]}\"],",
            _ => $"\"replaces\":{{\"{words[2]}\":\"{(words.Length > 3 ? words[3] : "1.0")}\"}},",
        };
        string manifest = Manifest(words[0], version, engine: plugin.EndsWith(" future", StringComparison.Ordinal) ? "7.0" : "6.1");
        Plugin(directory, (++_folders).ToString(), manifest.Replace("\"schema\":1,", "\"schema\":1," + fields, StringComparison.Ordinal));
    }

    private static IEnumerable<PluginCandidate> Scan(string directory) =>
        PluginCatalog.Scan([PluginSource.FromDirectory(directory)]).Plugins;

    private static string Order(PluginResolution resolution) => string.Join(" ", resolution.Plugins.Select(c => c.Package.Id));
}
