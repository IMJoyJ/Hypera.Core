using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

internal static class SharedStates
{
    public static ImmutableArray<CrossStateAccess> Accesses(ImmutableArray<PluginPackage> linked) =>
    [
        .. linked.Where(static p => p.Manifest.State != p.Id).Select(static p => new CrossStateAccess(p.Id, p.Manifest.State)
        {
            Variables = [.. Variables(p).Where(static v => !v.IsConst).Select(static v => v.Name)],
        }),
    ];

    public static HashSet<string> StoredNames(ImmutableArray<PluginPackage> linked, StringComparer names) => linked
        .SelectMany(static p => Variables(p).Where(static v => !v.IsConst).Select(v => PluginUnit.StoredIn(p.Manifest.State, v.Name)))
        .ToHashSet(names);

    public static (string Id, Diagnostic Reason)? Obstacle(ImmutableArray<PluginPackage> usable, StringComparer names)
    {
        foreach (PluginPackage plugin in usable)
        {
            if (usable.FirstOrDefault(p => p.Id == plugin.Manifest.State) is { } named && named.Manifest.State != named.Id)
            {
                return (plugin.Id, PluginProblems.Error(
                    "HPX2116",
                    plugin.Location,
                    "'{0}' cannot be used, because it keeps its data as '{1}', but '{1}' keeps its own data as '{2}'.",
                    plugin.Id,
                    named.Id,
                    named.Manifest.State));
            }
        }

        foreach (List<PluginPackage> plugins in FromLowest(usable))
        {
            var declared = new Dictionary<string, (PluginPackage Plugin, VariableSlotDescriptor Variable)>(names);
            foreach (PluginPackage plugin in plugins)
            {
                foreach (VariableSlotDescriptor variable in Variables(plugin).Where(v => !v.IsConst || plugin == plugins[0]))
                {
                    ref var first = ref CollectionsMarshal.GetValueRefOrAddDefault(declared, variable.Name, out bool isKnown);
                    if (!isKnown)
                    {
                        first = (plugin, variable);
                    }
                    else if (first.Plugin != plugin && !IsSame(first.Variable, variable))
                    {
                        return (plugin.Id, PluginProblems.Error(
                            "HPX2115",
                            plugin.Location,
                            "'{0}' cannot be used, because it declares '{1}' and '{2}' declares '{3}'. Both keep their data as '{4}'.",
                            plugin.Id,
                            Written(variable),
                            first.Plugin.Id,
                            Written(first.Variable),
                            plugin.Manifest.State));
                    }
                }
            }
        }

        return null;
    }

    public static IEnumerable<(string Id, Diagnostic Note)> Coincidences(
        ImmutableArray<PluginPackage> linked, StringComparer names, Func<PluginPackage, PluginPackage, bool> buildsOn)
    {
        foreach (List<PluginPackage> plugins in FromLowest(linked))
        {
            HashSet<string> known = Variables(plugins[0]).Select(static v => v.Name).ToHashSet(names);
            var added = new Dictionary<string, PluginPackage>(names);
            foreach (PluginPackage plugin in plugins.Skip(1))
            {
                foreach (VariableSlotDescriptor variable in Variables(plugin).Where(v => !v.IsConst && !known.Contains(v.Name)))
                {
                    if (!added.TryAdd(variable.Name, plugin)
                        && added[variable.Name] is { } other
                        && other != plugin
                        && !buildsOn(plugin, other))
                    {
                        yield return (plugin.Id, PluginProblems.Create(
                            "HPX2117",
                            DiagnosticSeverity.Warning,
                            "'{0}' and '{1}' share the variable '{2}', which '{3}' does not declare. If they do not mean the same, one of them has to rename it.",
                            [plugin.Id, other.Id, variable.Name, plugins[0].Id]));
                    }
                }
            }
        }
    }

    private static IEnumerable<List<PluginPackage>> FromLowest(ImmutableArray<PluginPackage> plugins) => plugins
        .AsEnumerable()
        .Reverse()
        .GroupBy(static p => p.Manifest.State, static (_, state) => state.ToList())
        .Where(static state => state.Count > 1);

    private static IEnumerable<VariableSlotDescriptor> Variables(PluginPackage plugin) => plugin.Module.StaticVariables.Where(
        static v => !PluginLinker.IsBuiltin(v) && !v.Name.Contains('@', StringComparison.Ordinal));

    private static bool IsSame(VariableSlotDescriptor one, VariableSlotDescriptor other) =>
        one.ValueKind == other.ValueKind
        && one.IsConst == other.IsConst
        && one.IsSavedata == other.IsSavedata
        && one.IsGlobal == other.IsGlobal
        && one.Dimensions.AsSpan().SequenceEqual(other.Dimensions.AsSpan());

    private static string Written(VariableSlotDescriptor variable)
    {
        string keyword = variable.ValueKind switch
        {
            VariableValueKind.Str => "#DIMS",
            VariableValueKind.Real => "#DIMF",
            _ => "#DIM",
        };
        return string.Join(' ', [
            keyword,
            .. variable.IsConst ? ["CONST"] : Array.Empty<string>(),
            .. variable.IsGlobal ? ["GLOBAL"] : Array.Empty<string>(),
            .. variable.IsSavedata ? ["SAVEDATA"] : Array.Empty<string>(),
            string.Join(", ", [variable.Name, .. variable.Dimensions.Select(static d => d.ToString(CultureInfo.InvariantCulture))]),
        ]);
    }
}
