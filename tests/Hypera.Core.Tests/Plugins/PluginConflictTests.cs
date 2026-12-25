using Hypera.Localization;
using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginConflictTests : IDisposable
{
    private const string Header = "#HPR_INSTR FADE()\n#HPR_INSTR GLOW()\n";

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private PluginPackage Prints(string id, string text, string? fields = null, params string[] instructions) => _kit.Plugin(
        id, $"@RUN\nPRINTL {text}\n", instructions.Length == 0 ? ["FADE()=RUN"] : instructions, fields: fields);

    private static string Shown(BindingReport report) =>
        string.Join("|", report.Conflicts.Select(c => $"{c.Target} {c.Winner} {c.Loser} {c.IsDeclared}"));

    [Fact]
    public void TwoPluginsForOneInstruction_AreAConflict_OnlyWhereSomethingUsesIt()
    {
        PluginPackage[] plugins =
        [
            Prints("a", "a", null, "FADE()=RUN", "GLOW()=RUN"),
            Prints("b", "b", null, "FADE()=RUN", "GLOW()=RUN"),
        ];

        using HyperaGameHost host = Game("@MAIN\nFADE\n", "#HPR_INSTR FADE()\n", plugins);

        Assert.Equal("a\n", Run(host));
        Assert.Equal("FADE a b False", Shown(host.Binding));
    }

    [Theory]
    [InlineData(null, "FADE b a False", "b\n")]
    [InlineData("\"requires\":{\"a\":\"1.0\"}", "FADE b a True", "b\n")]
    [InlineData("\"after\":[\"a\"]", "FADE b a True", "b\n")]
    public void AConflict_SaysWhetherTheWinnerDeclaredIt(string? fields, string conflicts, string output)
    {
        PluginPackage[] plugins = [Prints("b", "b", fields), Prints("a", "a")];

        using HyperaGameHost host = Game("@MAIN\nFADE\n", Header, plugins);

        Assert.Equal(output, Run(host));
        Assert.Equal(conflicts, Shown(host.Binding));
    }

    [Theory]
    [InlineData(null, "a\n", "")]
    [InlineData("\"requires\":{\"a\":\"1.0\"}", "b\n", "FADE b a True")]
    public void AHostThatRefusesConflicts_KeepsThePluginThatWouldHaveLost(string? fields, string output, string conflicts)
    {
        PluginPackage[] plugins = [Prints("b", "b", fields), Prints("a", "a")];

        using HyperaGameHost host = Game(
            "@MAIN\nFADE\n", Header, plugins, policy: new PluginPolicy { Conflicts = PluginConflictPolicy.Refuse });

        Assert.Equal(output, Run(host));
        Assert.Equal(conflicts, Shown(host.Binding));
        if (fields is null)
        {
            PluginBinding refused = host.Binding.Plugins.Single(p => p.Id == "b");
            Assert.Equal(PluginBindingState.LeftOut, refused.State);
            Assert.Equal("b FADE a", string.Join(" ", Assert.Single(refused.Notes, n => n.Code == "HPX2113").Arguments));
        }
    }

    [Theory]
    [InlineData("HPR_CALL_BASE\nLOCAL = 1", "one two\nunder\n", "")]
    [InlineData("PRINTL instead", "instead\nunder\n", "")]
    [InlineData("IF LOCAL\nHPR_CALL_BASE\nENDIF", "", "")]
    [InlineData("LOCAL = 1", "", "PRINTL over under False")]
    [InlineData("PRINTW instead", "instead\n", "PRINTL over under False")]
    public void AWrapperThatNeverReachesTheNext_IsAConflictWithThoseBelow(string body, string output, string conflicts)
    {
        PluginPackage[] plugins =
        [
            _kit.Plugin("over", $"@ON_PRINT\n{body}\n", wraps: ["PRINTL=ON_PRINT"]),
            _kit.Plugin("under", "@ON_PRINT\nHPR_CALL_BASE\nPRINTL under\n", wraps: ["PRINTL=ON_PRINT"]),
        ];

        using HyperaGameHost host = Game("@MAIN\nPRINTL one two\n", plugins: plugins);

        Start(host);
        Assert.Equal(output, Output(host.Engine));
        Assert.Equal(conflicts, Shown(host.Binding));
        Assert.Equal(
            conflicts.Length == 0 ? [] : ["HPX2114"],
            host.Binding.Plugins.Single(p => p.Id == "under").Notes.Select(n => n.Code));
        Assert.Contains("PRINTL  over, under", host.Binding.ToText(HyperaLocalizer.Default, "en"), StringComparison.Ordinal);
    }

    [Fact]
    public void AWrapperThatNeverCallsItsBase_IsAConflictWithTheProviderOfTheInstruction()
    {
        PluginPackage[] plugins =
        [
            Prints("a", "a"),
            _kit.Plugin("over", "@INSTEAD\nPRINTL over\n", wraps: ["FADE=INSTEAD"]),
        ];

        using HyperaGameHost open = Game("@MAIN\nFADE\n", Header, plugins);
        using HyperaGameHost strict = Game(
            "@MAIN\nFADE\n", Header, plugins, policy: new PluginPolicy { Conflicts = PluginConflictPolicy.Refuse });

        Assert.Equal("over\n", Run(open));
        Assert.Equal("FADE over a False", Shown(open.Binding));
        Assert.Equal("a\n", Run(strict));
        Assert.Equal("", Shown(strict.Binding));
    }

    [Fact]
    public void TheLinker_KeepsRelationsByItself()
    {
        PluginPackage baseOne = Prints("a", "a");
        PluginPackage patch = Prints("b", "b", "\"requires\":{\"a\":\"1.0\"}");

        using HyperaGameHost both = Game("@MAIN\nFADE\n", Header, [baseOne, patch]);
        using HyperaGameHost alone = Game("@MAIN\nTRYCALL X\nPRINTL {HPR_HASINSTR(\"FADE\")}\n", Header, [patch]);

        Assert.Equal("b\n", Run(both));
        Assert.Equal(PluginBindingState.LeftOut, Assert.Single(alone.Binding.Plugins).State);
        Assert.Equal(["HPX1204"], alone.Binding.Plugins[0].Notes.Select(n => n.Code));
    }

    [Fact]
    public void APluginThatCannotRunHere_TakesThoseThatNeedItAlong()
    {
        PluginPackage[] plugins =
        [
            Prints("c", "c", "\"requires\":{\"b\":\"1.0\"}"),
            Prints("b", "b", "\"requires\":{\"a\":\"1.0\"}"),
            _kit.Plugin("a", "@ON_GONE\nHPR_CALL_BASE\n", wraps: ["@NOT_IN_THIS_GAME=ON_GONE"]),
            Prints("free", "free"),
        ];

        using HyperaGameHost host = Game("@MAIN\nFADE\n", Header, plugins);

        Assert.Equal("free\n", Run(host));
        Assert.Equal(
            ["a HPX2110", "b HPX1206", "c HPX1206", "free "],
            host.Binding.Plugins.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => $"{p.Id} {string.Join(",", p.Notes.Select(n => n.Code))}"));
    }

    [Fact]
    public void ASharedPackage_IsLinkedAgainWhenThePolicyChanges()
    {
        PluginPackage[] plugins = [Prints("b", "b"), Prints("a", "a")];
        using HyperaGameHost first = Game("@MAIN\nFADE\n", Header, plugins);
        SharedGamePackage shared = first.CreateSharedPackage();

        using HyperaGameHost same = HyperaGameHost.LoadFromVfs(first.FileSystem, options: new HyperaGameLoadOptions { SharedPackage = shared });
        using HyperaGameHost strict = HyperaGameHost.LoadFromVfs(first.FileSystem, options: new HyperaGameLoadOptions
        {
            SharedPackage = shared,
            PluginPolicy = new PluginPolicy { Conflicts = PluginConflictPolicy.Refuse },
        });
        using HyperaGameHost none = HyperaGameHost.LoadFromVfs(first.FileSystem, options: new HyperaGameLoadOptions
        {
            SharedPackage = shared,
            PluginPolicy = new PluginPolicy { AllowPlugins = false },
        });

        Assert.Same(shared.Module, same.Module);
        Assert.Equal("a\n", Run(strict));
        Assert.Empty(none.Binding.Plugins);
    }

    [Fact]
    public void WrapsArePartOfThePluginsFingerprint()
    {
        const string script = "@ONE\nHPR_CALL_BASE\n\n@TWO\nHPR_CALL_BASE\n";

        string[] prints =
        [
            _kit.Plugin("a", script, wraps: ["PRINTL=ONE", "@FOO=TWO?"]).Fingerprint,
            _kit.Plugin("a", script, wraps: ["PRINTL=TWO", "@FOO=ONE?"]).Fingerprint,
            _kit.Plugin("a", script, wraps: ["PRINTL=ONE", "@FOO=TWO"]).Fingerprint,
        ];

        Assert.Equal(3, prints.Distinct().Count());
        Assert.Equal(prints[0], _kit.Plugin("a", script, wraps: ["@FOO=TWO?", "PRINTL=ONE"]).Fingerprint);
    }
}
