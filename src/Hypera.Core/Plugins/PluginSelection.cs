using System.Collections.Immutable;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>What the host permits, whatever the user's settings say.</summary>
public sealed record PluginPolicy
{
    public static PluginPolicy Default { get; } = new();

    public bool AllowPlugins { get; init; } = true;

    /// <summary>Plugins shipped inside game packages. A server turns this off.</summary>
    public bool AllowShipped { get; init; } = true;
}

/// <summary>An enabled plugin that cannot take part, and why.</summary>
public sealed record LeftOutPlugin(PluginCandidate Candidate, Diagnostic Reason);

/// <param name="Plugins">The enabled plugins in the order in which they may claim instructions.</param>
/// <param name="LeftOut">Enabled plugins that were not taken.</param>
/// <param name="Settings">
/// The given settings plus a place for every plugin seen for the first time. The host saves them when they differ,
/// which keeps those places fixed.
/// </param>
public sealed record PluginResolution(
    ImmutableArray<PluginCandidate> Plugins,
    ImmutableArray<LeftOutPlugin> LeftOut,
    PluginSettings Settings);

public static class PluginSelection
{
    /// <summary>
    /// Orders the enabled plugins. A plugin without a place in <paramref name="settings"/> is switched on and
    /// inserted before the first one with a lower priority, or with the same priority and a later id. Places never
    /// change otherwise. Shipped plugins come after all installed ones.
    /// </summary>
    public static PluginResolution Resolve(
        IEnumerable<PluginCandidate> candidates,
        PluginSettings settings,
        PluginPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(settings);
        policy ??= PluginPolicy.Default;
        if (!policy.AllowPlugins)
        {
            return new([], [], settings);
        }

        Dictionary<string, PluginCandidate> byId = candidates
            .Where(c => policy.AllowShipped || !c.IsShipped)
            .DistinctBy(static c => c.Package.Id, StringComparer.Ordinal)
            .ToDictionary(static c => c.Package.Id, StringComparer.Ordinal);
        List<PluginSettingsEntry> entries = [.. settings.Entries.DistinctBy(static e => e.Id, StringComparer.Ordinal)];
        var known = entries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);

        IEnumerable<PluginCandidate> unseen = byId.Values
            .Where(c => !known.Contains(c.Package.Id))
            .OrderByDescending(static c => c.Package.Manifest.Priority)
            .ThenBy(static c => c.Package.Id, StringComparer.Ordinal);
        foreach (PluginCandidate candidate in unseen)
        {
            int index = entries.FindIndex(e =>
                byId.TryGetValue(e.Id, out PluginCandidate? other)
                && other.IsShipped == candidate.IsShipped
                && ComesBefore(candidate.Package, other.Package));
            entries.Insert(index < 0 ? entries.Count : index, new(candidate.Package.Id, Enabled: true));
        }

        var plugins = ImmutableArray.CreateBuilder<PluginCandidate>();
        var leftOut = ImmutableArray.CreateBuilder<LeftOutPlugin>();
        foreach (PluginSettingsEntry entry in entries)
        {
            if (!entry.Enabled || !byId.TryGetValue(entry.Id, out PluginCandidate? candidate))
            {
                continue;
            }

            if (CheckEngine(candidate.Package) is { } tooNew)
            {
                leftOut.Add(new(candidate, tooNew));
                continue;
            }

            plugins.Add(candidate);
        }

        return new(
            [.. plugins.OrderBy(static c => c.IsShipped)],
            leftOut.ToImmutable(),
            settings with { Entries = [.. entries] });
    }

    /// <summary>Why this engine cannot run a plugin at all, or null when it can.</summary>
    public static Diagnostic? CheckEngine(PluginPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return package.Manifest.Engine > Version.Parse(PluginInterface.Version)
            ? PluginProblems.Warning(
                "HPX1201",
                package.Location,
                "Plugin '{0}' needs plugin interface {1}; this engine offers {2}.",
                package.Id,
                package.Manifest.Engine.ToString(),
                PluginInterface.Version)
            : null;
    }

    private static bool ComesBefore(PluginPackage first, PluginPackage second) =>
        first.Manifest.Priority != second.Manifest.Priority
            ? first.Manifest.Priority > second.Manifest.Priority
            : string.CompareOrdinal(first.Id, second.Id) < 0;
}
