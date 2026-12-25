using System.Collections.Immutable;
using System.Globalization;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

public sealed record PluginRequirement(string Id, PluginVersion Version)
{
    public bool IsAnyOrder { get; init; }

    public bool IsMetBy(PluginVersion version) => version.Major == Version.Major && version.CompareTo(Version) >= 0;
}

public sealed record PluginReplacement(string Id, PluginVersion Version);

internal sealed class PluginRelations
{
    private sealed record Holder(PluginPackage Plugin, PluginVersion Version);

    private readonly Dictionary<string, Holder> _holders = new(StringComparer.Ordinal);
    private readonly Func<string, PluginPackage?>? _installed;

    public PluginRelations(
        ImmutableArray<PluginPackage> enabled, Dictionary<string, Diagnostic> leftOut, Func<string, PluginPackage?>? installed = null)
    {
        _installed = installed;
        ImmutableArray<PluginPackage> usable = Kept(enabled, leftOut);
        foreach (PluginPackage plugin in usable)
        {
            _holders.Add(plugin.Id, new(plugin, plugin.Version));
        }

        foreach (PluginPackage plugin in usable)
        {
            StandIn(plugin, leftOut);
        }

        LeaveOutUnmet(enabled, leftOut);
        LeaveOutCircles(enabled, leftOut);
        LeaveOutUnmet(enabled, leftOut);
        Plugins = Arrange(Kept(enabled, leftOut), leftOut);
    }

    public ImmutableArray<PluginPackage> Plugins { get; }

    public ImmutableArray<Diagnostic> Notes { get; private set; } = [];

    public bool BuildsOn(PluginPackage upper, PluginPackage lower) =>
        upper != lower && upper.Manifest.Requires.Select(static r => r.Id).Concat(Wishes(upper.Manifest))
            .Any(id => _holders.TryGetValue(id, out Holder? holder) && holder.Plugin == lower);

    public void LeaveOutUnmet(ImmutableArray<PluginPackage> plugins, Dictionary<string, Diagnostic> leftOut)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (PluginPackage plugin in Kept(plugins, leftOut))
            {
                if (Unmet(plugin, leftOut) is { } reason)
                {
                    leftOut.Add(plugin.Id, reason);
                    changed = true;
                }
            }
        }
        while (changed);
    }

    private static ImmutableArray<PluginPackage> Kept(ImmutableArray<PluginPackage> plugins, Dictionary<string, Diagnostic> leftOut) =>
        [.. plugins.Where(p => !leftOut.ContainsKey(p.Id))];

    private void StandIn(PluginPackage plugin, Dictionary<string, Diagnostic> leftOut)
    {
        foreach (PluginReplacement replaced in plugin.Manifest.Replaces)
        {
            if (_holders.TryGetValue(replaced.Id, out Holder? holder))
            {
                leftOut.Add(plugin.Id, holder.Plugin.Id == replaced.Id
                    ? Problem(plugin, "HPX1207", "'{0}' replaces '{1}', which is switched on. To use '{0}', switch '{1}' off.", replaced.Id)
                    : Problem(
                        plugin, "HPX1207", "'{0}' replaces '{1}', and '{2}' already does. To use '{0}', switch '{2}' off.",
                        replaced.Id, holder.Plugin.Id) with { MessageKey = "diag.HPX1207.Taken" });
                _holders.Remove(plugin.Id);
                return;
            }
        }

        foreach (PluginReplacement replaced in plugin.Manifest.Replaces)
        {
            _holders.Add(replaced.Id, new(plugin, replaced.Version));
        }
    }

    private Diagnostic? Unmet(PluginPackage plugin, Dictionary<string, Diagnostic> leftOut)
    {
        foreach (PluginRequirement needed in plugin.Manifest.Requires)
        {
            if (!_holders.TryGetValue(needed.Id, out Holder? holder))
            {
                return leftOut.ContainsKey(needed.Id) ? NeedsLeftOut(plugin, needed.Id)
                    : _installed is null || _installed(needed.Id) is not null ? Problem(plugin, "HPX1204", "'{0}' needs '{1}', which is not switched on.", needed.Id)
                    : Problem(plugin, "HPX1203", "'{0}' needs '{1}' {2}, which is not installed.", needed.Id, needed.Version.ToString());
            }

            if (!needed.IsMetBy(holder.Version))
            {
                string major = needed.Version.Major.ToString(CultureInfo.InvariantCulture);
                return holder.Plugin.Id == needed.Id
                    ? Problem(
                        plugin, "HPX1205", "'{0}' needs '{1}' {2} or a later {3}.x version, but the one in use is {4}.",
                        needed.Id, needed.Version.ToString(), major, holder.Version.ToString())
                    : Problem(
                        plugin, "HPX1205", "'{0}' needs '{1}' {2} or a later {3}.x version, but '{5}' only replaces {4}.",
                        needed.Id, needed.Version.ToString(), major, holder.Version.ToString(), holder.Plugin.Id)
                        with { MessageKey = "diag.HPX1205.StandIn" };
            }

            if (leftOut.ContainsKey(holder.Plugin.Id))
            {
                return NeedsLeftOut(plugin, holder.Plugin.Id);
            }
        }

        return null;
    }

    private void LeaveOutCircles(ImmutableArray<PluginPackage> enabled, Dictionary<string, Diagnostic> leftOut)
    {
        ImmutableArray<PluginPackage> kept = Kept(enabled, leftOut);
        Dictionary<string, List<string>> below = RequiredBelow(kept);
        foreach (PluginPackage plugin in kept)
        {
            if (Circle(below, plugin.Id) is { } circle)
            {
                leftOut.Add(plugin.Id, Problem(
                    plugin, "HPX1208", "'{0}' was left out, because these plugins need each other in a circle: {1}.", string.Join(" > ", circle)));
            }
        }
    }

    private Dictionary<string, List<string>> RequiredBelow(ImmutableArray<PluginPackage> kept) => kept.ToDictionary(
        static p => p.Id,
        p => p.Manifest.Requires.Where(static r => !r.IsAnyOrder).Select(r => _holders[r.Id].Plugin.Id).ToList(),
        StringComparer.Ordinal);

    private static List<string>? Circle(Dictionary<string, List<string>> below, string id)
    {
        var cameFrom = new Dictionary<string, string>(StringComparer.Ordinal);
        var next = new Queue<string>([id]);
        while (next.TryDequeue(out string? at))
        {
            foreach (string lower in below[at])
            {
                if (lower == id)
                {
                    List<string> circle = [id];
                    for (string step = at; step != id; step = cameFrom[step])
                    {
                        circle.Insert(0, step);
                    }

                    circle.Insert(0, id);
                    return circle;
                }

                if (cameFrom.TryAdd(lower, at))
                {
                    next.Enqueue(lower);
                }
            }
        }

        return null;
    }

    private static ImmutableArray<string> Wishes(PluginManifest manifest) =>
        manifest.Requires.Any(r => r.Id == manifest.State) || manifest.After.Contains(manifest.State)
            ? manifest.After
            : manifest.After.Add(manifest.State);

    private ImmutableArray<PluginPackage> Arrange(ImmutableArray<PluginPackage> kept, Dictionary<string, Diagnostic> leftOut)
    {
        Dictionary<string, List<string>> below = RequiredBelow(kept);
        var notes = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (PluginPackage plugin in kept)
        {
            PluginManifest manifest = plugin.Manifest;
            if (manifest.Replaces.Any(r => r.Id == manifest.State) && _installed?.Invoke(manifest.State)?.Manifest.State is { } state && state != manifest.State)
            {
                notes.Add(Problem(
                    plugin, "HPX1210", "'{0}' replaces '{1}', which keeps its data under '{2}'. To go on with that data, '{0}' needs \"state\": \"{2}\" in plugin.json.",
                    manifest.State, state));
            }

            List<string> own = below[plugin.Id];
            foreach (string wish in Wishes(plugin.Manifest))
            {
                if (!_holders.TryGetValue(wish, out Holder? holder) || holder.Plugin == plugin || leftOut.ContainsKey(holder.Plugin.Id))
                {
                    continue;
                }

                own.Add(holder.Plugin.Id);
                if (Circle(below, plugin.Id) is not null)
                {
                    own.RemoveAt(own.Count - 1);
                    notes.Add(PluginProblems.Create(
                        "HPX1209",
                        DiagnosticSeverity.Info,
                        "'{0}' asks to come after '{1}', but '{1}' already has to come after '{0}'. The wish was ignored.",
                        [plugin.Id, wish]));
                }
            }
        }

        Notes = notes.ToImmutable();
        List<PluginPackage> waiting = [.. kept];
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var fromBottom = new List<PluginPackage>(waiting.Count);
        while (waiting.Count > 0)
        {
            int next = waiting.FindLastIndex(p => below[p.Id].TrueForAll(placed.Contains));
            placed.Add(waiting[next].Id);
            fromBottom.Add(waiting[next]);
            waiting.RemoveAt(next);
        }

        fromBottom.Reverse();
        return [.. fromBottom];
    }

    private static Diagnostic NeedsLeftOut(PluginPackage plugin, string needed) =>
        Problem(plugin, "HPX1206", "'{0}' needs '{1}', which was left out itself.", needed);

    private static Diagnostic Problem(PluginPackage plugin, string code, string format, params ReadOnlySpan<string> args) =>
        PluginProblems.Warning(code, plugin.Location, format, [plugin.Id, .. args]);
}
