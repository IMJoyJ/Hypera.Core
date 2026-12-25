using System.Collections.Immutable;
using System.Diagnostics;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Xunit;
using static Hypera.Tests.Plugins.BindingTestData;

namespace Hypera.Tests.Plugins;

public sealed class PluginBinderModelTests
{
    private const int Cases = 4000;

    /// <summary>The rules, written the slow and plain way. A unit is -1 for the game, else a plugin's position.</summary>
    private sealed class Model
    {
        public readonly Dictionary<string, (int Plugin, PluginInstruction Instruction)> Owners = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<int> Joined = [];

        public Model(ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins, int passes = int.MaxValue)
        {
            var done = new HashSet<(int Kind, int Position)>();
            while (true)
            {
                List<int> units = [-1, .. Joined];
                var waiting = (from kind in new[] { 0, 1 }
                               from position in Enumerable.Range(0, units.Count)
                               where !done.Contains((kind, position))
                               select (kind, position)).ToList();
                if (waiting.Count == 0 || done.Count == passes)
                {
                    return;
                }

                (int k, int p) = waiting.Min();
                done.Add((k, p));
                int unit = units[p];
                ImmutableArray<ExtensionImport> imports = unit < 0 ? game : plugins[unit].Imports;
                for (int i = 0; i < plugins.Length; i++)
                {
                    if (i == unit || plugins[i].Obstacle is not null)
                    {
                        continue;
                    }

                    foreach (PluginInstruction[] group in Groups(plugins[i]))
                    {
                        bool needed = group.Any(m => !Owners.ContainsKey(m.Signature.Name)
                            && imports.Any(x => x.IsUsed == (k == 0) && Same(x.Signature.Name, m.Signature.Name)));
                        bool owned = group.Any(m => Owners.TryGetValue(m.Signature.Name, out var o) && plugins[o.Plugin].State != plugins[i].State);
                        PluginInstruction[] open = [.. group.Where(m => !Owners.ContainsKey(m.Signature.Name))];
                        bool misfit = open.Any(m => imports.Any(x => Same(x.Signature.Name, m.Signature.Name)
                            && !x.Signature.CanBeServedBy(m.Signature)));
                        if (!needed || owned || misfit)
                        {
                            continue;
                        }

                        foreach (PluginInstruction member in open)
                        {
                            bool isPatched = plugins.Take(i).Any(p => p.Obstacle is null && p.State == plugins[i].State
                                && p.Instructions.Any(m => Same(m.Signature.Name, member.Signature.Name)));
                            if (!isPatched || imports.Any(x => x.IsUsed == (k == 0) && Same(x.Signature.Name, member.Signature.Name)))
                            {
                                Owners[member.Signature.Name] = (i, member);
                            }
                        }

                        if (!Joined.Contains(i))
                        {
                            Joined.Add(i);
                        }
                    }
                }
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<PluginInstruction[]> Groups(BindingCandidate plugin) => plugin.Instructions
        .Select((instruction, index) => (instruction, key: instruction.Group ?? "\0" + index))
        .GroupBy(x => x.key, x => x.instruction, StringComparer.Ordinal)
        .Select(g => g.ToArray());

    private static (ImmutableArray<ExtensionImport> Game, BindingCandidate[] Plugins) Generate(int seed)
    {
        var random = new Random(seed);
        string[] names = [.. Enumerable.Range(0, random.Next(2, 9)).Select(i => "N" + i)];
        string[] shapes = ["INT a", "INT a, INT b?", "STR s"];
        string[] usual = [.. names.Select(_ => shapes[random.Next(shapes.Length)])];

        // Mostly the usual shape of a name, so that both fitting and unfitting pairs are common.
        string Shape(int name) => random.Next(5) == 0 ? shapes[random.Next(shapes.Length)] : usual[name];
        string Spelled(int name) => random.Next(4) == 0 ? names[name].ToLowerInvariant() : names[name];
        int[] Some(int chance) => [.. Enumerable.Range(0, names.Length).Where(_ => random.Next(100) < chance).OrderBy(_ => random.Next())];
        ImmutableArray<ExtensionImport> Imports(int chance) =>
            [.. Some(chance).Select(n => new ExtensionImport(Signature(Spelled(n), Shape(n)), random.Next(2) == 0))];

        var plugins = new BindingCandidate[random.Next(0, 8)];
        for (int i = 0; i < plugins.Length; i++)
        {
            string?[] groups = [null, null, "g", "h"];
            plugins[i] = new(
                "p" + i,
                [.. Some(35).Select(n => Offers(Spelled(n), Shape(n), groups[random.Next(groups.Length)]))],
                Imports(25),
                random.Next(10) == 0 ? new Diagnostic("HPX1133", DiagnosticSeverity.Warning, "x", default) : null);
        }

        return (Imports(70), plugins);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RandomCases_AgreeWithTheModel_AndEveryReasonIsTrue(bool isStateShared)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        for (int seed = 0; seed < Cases; seed++)
        {
            (ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins) = Generate(seed);
            if (isStateShared)
            {
                plugins = [.. plugins.Select((p, i) => p with { State = "s" + ((seed + (i * 7)) % 3) })];
            }

            var model = new Model(game, plugins);

            BindingReport report = PluginBinder.Bind(game, plugins);

            string at = "seed " + seed;
            for (int i = 0; i < plugins.Length; i++)
            {
                PluginBinding binding = report.Plugins[i];
                Assert.Equal(plugins[i].Id, binding.Id);
                Assert.Equal(
                    plugins[i].Obstacle is not null ? PluginBindingState.LeftOut
                        : model.Joined.Contains(i) ? PluginBindingState.Linked : PluginBindingState.NotNeeded,
                    binding.State);
                Assert.Equal(
                    plugins[i].Instructions.Select(x => x.Signature.Name)
                        .Where(n => model.Owners.TryGetValue(n, out var o) && o.Plugin == i),
                    binding.Serves);
                Assert.All(Groups(plugins[i]), group => Assert.True(
                    isStateShared
                        || group.All(m => binding.Serves.Contains(m.Signature.Name))
                        || !group.Any(m => binding.Serves.Contains(m.Signature.Name)),
                    at));
            }

            var expected = new List<(string?, int, string?, string?)>();
            foreach (int unit in Enumerable.Range(-1, plugins.Length + 1).Where(u => u < 0 || model.Joined.Contains(u)))
            {
                ImmutableArray<ExtensionImport> imports = unit < 0 ? game : plugins[unit].Imports;
                for (int i = 0; i < imports.Length; i++)
                {
                    bool fits = model.Owners.TryGetValue(imports[i].Signature.Name, out var owner)
                        && owner.Plugin != unit
                        && imports[i].Signature.CanBeServedBy(owner.Instruction.Signature);
                    expected.Add((
                        unit < 0 ? null : plugins[unit].Id,
                        i,
                        fits ? plugins[owner.Plugin].Id : null,
                        fits ? owner.Instruction.Handler : null));
                }
            }

            Assert.Equal(expected, report.Instructions.Select(x => (x.ImporterId, x.ImportIndex, x.ProviderId, x.Handler)));
            foreach (InstructionBinding instruction in report.Instructions)
            {
                CheckReasons(instruction, game, plugins, model, at);
                codes.UnionWith(instruction.Notes.Select(n => n.Code));
            }
        }

        Assert.Equal(Enumerable.Range(2001, 9).Select(n => "HPX" + n), codes.Order(StringComparer.Ordinal));
    }

    private static void CheckReasons(
        InstructionBinding binding, ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins, Model model, string at)
    {
        string name = binding.Import.Signature.Name;
        int unit = Array.FindIndex(plugins, p => p.Id == binding.ImporterId);
        bool owned = model.Owners.TryGetValue(name, out var owner);
        int[] offering = [.. Enumerable.Range(0, plugins.Length)
            .Where(i => i != unit && plugins[i].Instructions.Any(x => Same(x.Signature.Name, name)))];

        // Every plugin that could have been expected to run it gets exactly one reason.
        int count = owned && (owner.Plugin == unit || binding.ProviderId is null) ? 1
            : owned ? offering.Count(i => i < owner.Plugin)
            : Math.Max(1, offering.Length);
        Assert.True(count == binding.Notes.Length, $"{at}: {name} has {binding.Notes.Length} reasons, expected {count}");

        foreach (Diagnostic note in binding.Notes)
        {
            int Index(int argument) => Array.FindIndex(plugins, p => p.Id == note.Arguments[argument]);
            PluginInstruction[] GroupWith(int plugin) =>
                Groups(plugins[plugin]).Single(g => g.Any(m => Same(m.Signature.Name, name)));
            PluginInstruction Offered(int plugin) => GroupWith(plugin).Single(m => Same(m.Signature.Name, name));
            bool truth = note.Code switch
            {
                "HPX2001" => !owned && offering.Length == 0,
                "HPX2002" => !binding.Import.Signature.CanBeServedBy(Offered(Index(1)).Signature),
                "HPX2003" or "HPX2004" =>
                    GroupWith(Index(1)).Any(m => Same(m.Signature.Name, note.Arguments[2]))
                    && model.Owners[note.Arguments[2]].Plugin == Index(3)
                    && (Index(3) < Index(1)) == (note.Code == "HPX2003"),
                // The game or the named plugin really writes that instruction in a way this plugin cannot run.
                "HPX2005" => GroupWith(Index(1)).Single(m => Same(m.Signature.Name, note.Arguments[2])) is var member
                    && (note.Arguments.Length == 5 ? game : plugins[Index(5)].Imports).Any(x =>
                        Same(x.Signature.Name, member.Signature.Name) && !x.Signature.CanBeServedBy(member.Signature)),
                "HPX2006" => owner.Plugin == Index(1) && !binding.Import.Signature.CanBeServedBy(owner.Instruction.Signature),
                "HPX2007" => owner.Plugin == Index(2) && Index(1) < owner.Plugin
                    && binding.Import.Signature.CanBeServedBy(Offered(Index(1)).Signature)
                    && AdviceHolds(note, game, plugins, name, Index(1), Index(2)),
                "HPX2008" => plugins[Index(1)].Obstacle is not null,
                "HPX2009" => unit == Index(1) && (!owned || owner.Plugin == unit),
                _ => false,
            };
            Assert.True(truth, $"{at}: {note.Message}");
        }
    }

    /// <summary>Does what an HPX2007 says, binds again and looks who has the instruction.</summary>
    private static bool AdviceHolds(
        Diagnostic note, ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins, string name, int wanted, int owner)
    {
        bool Gets(IEnumerable<BindingCandidate> set) => PluginBinder.Bind(game, [.. set]).Plugins
            .Single(p => p.Id == plugins[wanted].Id).Serves.Any(n => Same(n, name));
        IEnumerable<BindingCandidate> Without(params string[] ids) => plugins.Where(p => !ids.Contains(p.Id));

        switch (note.MessageKey)
        {
            case null:
                return Gets(Without(plugins[owner].Id));
            case "diag.HPX2007.Next":
                string[] off = note.Arguments[4].Replace("'", "", StringComparison.Ordinal).Split(", ");
                // With the owner alone switched off, the second one named gets it, and not the wanted one.
                return off[0] == plugins[owner].Id && off[1] == note.Arguments[3] && !Gets(Without(off[0]))
                    && PluginBinder.Bind(game, [.. Without(off[0])]).Plugins.Single(p => p.Id == off[1]).Serves.Any(n => Same(n, name))
                    && Gets(Without(off));
            default:
                var moved = plugins.Where((_, i) => i != wanted).ToList();
                moved.Insert(moved.IndexOf(plugins[owner]), plugins[wanted]);
                return !Gets(Without(plugins[owner].Id)) && Gets(moved) == (note.MessageKey == "diag.HPX2007.Move");
        }
    }

    [Fact]
    public void APluginAddedAtTheEndNeverTakesWhatTheGamesFirstRoundDecided()
    {
        for (int seed = 0; seed < 1000; seed++)
        {
            (ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins) = Generate(seed);
            if (plugins.Length < 2)
            {
                continue;
            }

            // The first round is what the game uses itself, the first pass of the rules.
            var first = new Model(game, plugins[..^1], passes: 1);

            BindingReport after = PluginBinder.Bind(game, plugins);

            foreach ((string name, (int plugin, _)) in first.Owners)
            {
                Assert.Contains(name, after.Plugins[plugin].Serves, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void TheOrderOfImportsAndTheSpellingOfNamesDoNotChangeTheResult()
    {
        for (int seed = 0; seed < 1000; seed++)
        {
            (ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins) = Generate(seed);
            ImmutableArray<ExtensionImport> Changed(ImmutableArray<ExtensionImport> imports) => [.. imports.Reverse()
                .Select(i => i with { Signature = i.Signature with { Name = "Z_" + i.Signature.Name.ToUpperInvariant() } })];
            BindingCandidate[] changed = [.. plugins.Select(p => p with
            {
                Imports = Changed(p.Imports),
                Instructions = [.. p.Instructions.Select(x => x with
                {
                    Signature = x.Signature with { Name = "Z_" + x.Signature.Name.ToLowerInvariant() },
                })],
            })];

            static IEnumerable<string> Shape(BindingReport report) => report.Instructions
                .Select(i => $"{i.ImporterId} {i.Import.Signature.Name.Replace("Z_", "")} {i.ProviderId}".ToUpperInvariant())
                .Order(StringComparer.Ordinal)
                .Concat(report.Plugins.Select(p => $"{p.State} {string.Join(',', p.Serves).Replace("Z_", "", StringComparison.OrdinalIgnoreCase)}".ToUpperInvariant()));

            Assert.Equal(Shape(PluginBinder.Bind(game, plugins)), Shape(PluginBinder.Bind(Changed(game), changed)));
        }
    }

    [Fact]
    public void SwitchingOffAPluginThatIsNotNeededChangesNothing()
    {
        int tried = 0;
        for (int seed = 0; seed < 1000; seed++)
        {
            (ImmutableArray<ExtensionImport> game, BindingCandidate[] plugins) = Generate(seed);
            BindingReport report = PluginBinder.Bind(game, plugins);
            foreach (PluginBinding idle in report.Plugins.Where(p => p.State == PluginBindingState.NotNeeded))
            {
                BindingReport without = PluginBinder.Bind(game, [.. plugins.Where(p => p.Id != idle.Id)]);

                Assert.Equal(
                    report.Instructions.Select(i => (i.ImporterId, i.ImportIndex, i.ProviderId, i.Handler)),
                    without.Instructions.Select(i => (i.ImporterId, i.ImportIndex, i.ProviderId, i.Handler)));
                Assert.Equal(
                    report.Plugins.Where(p => p.Id != idle.Id).Select(p => $"{p.Id} {p.State} {string.Join(',', p.Serves)}"),
                    without.Plugins.Select(p => $"{p.Id} {p.State} {string.Join(',', p.Serves)}"));
                tried++;
            }
        }

        Assert.True(tried > 500);
    }

    [Fact]
    public void FiveThousandImportsAgainstTwoHundredPluginsBindQuickly()
    {
        // A limit in milliseconds says more about the machine than about the binder, so it is compared with a
        // problem an eighth of the size, bound eight times. Work that grows in proportion takes both about as long;
        // work that grew with the square would take the large one eight times as long.
        Func<BindingReport> eighth = Problem(625);
        Func<BindingReport> whole = Problem(5000);
        Assert.True(eighth().Instructions.Length > 625);
        Assert.True(whole().Instructions.Length > 5000);

        TimeSpan bestEighths = TimeSpan.MaxValue;
        TimeSpan bestWhole = TimeSpan.MaxValue;
        for (int run = 0; run < 5; run++)
        {
            bestEighths = Faster(bestEighths, eighth, 8);
            bestWhole = Faster(bestWhole, whole, 1);
        }

        Assert.True(bestWhole < bestEighths * 4, $"{bestEighths.TotalMilliseconds} ms for 8 x 625, {bestWhole.TotalMilliseconds} ms for 5000");

        static TimeSpan Faster(TimeSpan best, Func<BindingReport> bind, int times)
        {
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < times; i++)
            {
                bind();
            }

            watch.Stop();
            return watch.Elapsed < best ? watch.Elapsed : best;
        }
    }

    /// <summary>A game with <paramref name="size"/> imports and 200 plugins, everything growing with the size.</summary>
    private static Func<BindingReport> Problem(int size)
    {
        var random = new Random(1);
        ImmutableArray<ExtensionImport> game = [.. Enumerable.Range(0, size).Select(i => new ExtensionImport(Signature("N" + i), i % 2 == 0))];
        BindingCandidate[] plugins = [.. Enumerable.Range(0, 200).Select(p => new BindingCandidate(
            "p" + p,
            [.. Enumerable.Range(0, size).OrderBy(_ => random.Next()).Take(size * 75 / 5000).Select((n, i) => Offers("N" + n, group: i < size * 15 / 5000 ? "g" + (i / 3) : null))],
            [.. Enumerable.Range(0, size * 20 / 5000).Select(_ => random.Next(size)).Distinct().Select(n => Used("N" + n))]))];
        return () => PluginBinder.Bind(game, plugins);
    }
}
