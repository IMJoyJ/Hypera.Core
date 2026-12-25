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

    public bool AutoEnableNewPlugins { get; init; } = true;

    public PluginConflictPolicy Conflicts { get; init; }

    public IPluginTrustProvider? Trust { get; init; }

    public bool RequireVerified { get; init; }

    internal bool ChecksTrust => Trust is not null || RequireVerified;
}

public enum PluginConflictPolicy : byte
{
    Override = 0,
    Refuse = 1,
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
    PluginSettings Settings)
{
    public ImmutableArray<PluginPackage> Packages => [.. Plugins.Select(static p => p.Package)];

    public ImmutableArray<PluginCandidate> NewPlugins { get; init; } = [];

    public ImmutableArray<Diagnostic> Notes { get; init; } = [];

    public ImmutableDictionary<string, PluginTrust> Trust { get; init; } = ImmutableDictionary<string, PluginTrust>.Empty;
}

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

        var byId = new Dictionary<string, PluginCandidate>(StringComparer.Ordinal);
        var trust = ImmutableDictionary.CreateBuilder<string, PluginTrust>(StringComparer.Ordinal);
        var notes = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (IGrouping<string, PluginCandidate> copies in candidates
            .SelectMany(static c => c.Others.Prepend(c))
            .Where(c => policy.AllowShipped || !c.IsShipped)
            .GroupBy(static c => c.Package.Id, StringComparer.Ordinal))
        {
            PluginCandidate first = copies.First();
            (PluginCandidate chosen, trust[copies.Key]) = copies
                .Take(policy.ChecksTrust ? int.MaxValue : 1)
                .Select(c => (Copy: c, Trust: PluginTrust.Of(c.Package, policy)))
                .MinBy(c => c.Trust.IsRefusedBy(policy) ? 2 : c.Trust.State == PluginTrustState.Verified ? 0 : 1);
            byId.Add(copies.Key, chosen);
            if (chosen != first)
            {
                notes.Add(PluginProblems.Warning(
                    "HPX1306", first.Package.Location, "Version {1} of '{0}' is used, because the copy with version {2} is not trusted.",
                    copies.Key, chosen.Package.Version.ToString(), first.Package.Version.ToString()));
            }
        }

        List<PluginSettingsEntry> entries = [.. settings.Entries.DistinctBy(static e => e.Id, StringComparer.Ordinal)];
        var known = entries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);

        ImmutableArray<PluginCandidate> unseen =
        [
            .. byId.Values
                .Where(c => !known.Contains(c.Package.Id))
                .OrderByDescending(static c => c.Package.Manifest.Priority)
                .ThenBy(static c => c.Package.Id, StringComparer.Ordinal),
        ];
        foreach (PluginCandidate candidate in unseen)
        {
            int index = entries.FindIndex(e =>
                byId.TryGetValue(e.Id, out PluginCandidate? other)
                && other.IsShipped == candidate.IsShipped
                && ComesBefore(candidate.Package, other.Package));
            entries.Insert(index < 0 ? entries.Count : index, new(candidate.Package.Id, policy.AutoEnableNewPlugins));
        }

        ImmutableArray<PluginCandidate> enabled =
            [.. entries.Where(e => e.Enabled && byId.ContainsKey(e.Id)).Select(e => byId[e.Id])];
        var leftOut = new Dictionary<string, Diagnostic>(StringComparer.Ordinal);
        foreach (PluginCandidate candidate in enabled)
        {
            if (trust[candidate.Package.Id].Refusal(policy) is { } refusal)
            {
                leftOut.Add(candidate.Package.Id, refusal);
            }
            else if (CheckEngine(candidate.Package) is { } tooNew)
            {
                leftOut.Add(candidate.Package.Id, tooNew);
            }
        }

        var relations = new PluginRelations(
            [.. enabled.OrderBy(static c => c.IsShipped).Select(static c => c.Package)], leftOut, id => byId.GetValueOrDefault(id)?.Package);
        return new(
            [.. relations.Plugins.Select(p => byId[p.Id])],
            [.. enabled.Where(c => leftOut.ContainsKey(c.Package.Id)).Select(c => new LeftOutPlugin(c, leftOut[c.Package.Id]))],
            settings with { Entries = [.. entries] })
        {
            NewPlugins = unseen,
            Notes = [.. notes, .. relations.Notes],
            Trust = trust.ToImmutable(),
        };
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
