using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>
/// The reasons of a <see cref="BindingReport"/>. A player reads them. A missing writer means the game wrote the
/// declaration.
/// </summary>
internal static class BindingProblems
{
    public static Diagnostic NobodyOffers(DiagnosticSeverity severity, string name) =>
        PluginProblems.Create("HPX2001", severity, "No enabled plugin offers '{0}'.", [name]);

    public static Diagnostic DoesNotFit(
        DiagnosticSeverity severity, string name, string plugin, string? writer, string written, string offered) =>
        writer is null
            ? PluginProblems.Create(
                "HPX2002",
                severity,
                "'{1}' offers '{0}', but not the way the game writes it. Game: {2}. Plugin: {3}.",
                [name, plugin, written, offered])
            : PluginProblems.Create(
                "HPX2002",
                severity,
                "'{1}' offers '{0}', but not the way '{4}' writes it. '{4}': {2}. '{1}': {3}.",
                [name, plugin, written, offered, writer],
                "diag.HPX2002.Plugin");

    public static Diagnostic Blocked(
        DiagnosticSeverity severity, string name, string plugin, string member, string owner, bool ownerGoesFirst) =>
        ownerGoesFirst
            ? PluginProblems.Create(
                "HPX2003",
                severity,
                "'{1}' can only run '{0}' together with '{2}', but '{3}' already runs '{2}'. Move '{1}' before '{3}'. If that does not help, switch '{3}' off.",
                [name, plugin, member, owner])
            : PluginProblems.Create(
                "HPX2004",
                severity,
                "'{1}' can only run '{0}' together with '{2}', but '{3}' already runs '{2}'. To use '{1}', switch '{3}' off.",
                [name, plugin, member, owner]);

    public static Diagnostic MemberDoesNotFit(
        DiagnosticSeverity severity, string name, string plugin, string member, string? writer, string written, string offered) =>
        writer is null
            ? PluginProblems.Create(
                "HPX2005",
                severity,
                "'{1}' was not chosen for '{0}', because it cannot run '{2}' the way the game writes it. Game: {3}. Plugin: {4}.",
                [name, plugin, member, written, offered])
            : PluginProblems.Create(
                "HPX2005",
                severity,
                "'{1}' was not chosen for '{0}', because it cannot run '{2}' the way '{5}' writes it. '{5}': {3}. '{1}': {4}.",
                [name, plugin, member, written, offered, writer],
                "diag.HPX2005.Plugin");

    public static Diagnostic OwnerDoesNotFit(
        DiagnosticSeverity severity, string name, string owner, string? writer, string written, string offered) =>
        writer is null
            ? PluginProblems.Create(
                "HPX2006",
                severity,
                "'{1}' runs '{0}', but not the way the game writes it, so the game cannot use it. Game: {2}. Plugin: {3}.",
                [name, owner, written, offered])
            : PluginProblems.Create(
                "HPX2006",
                severity,
                "'{1}' runs '{0}', but not the way '{4}' writes it, so '{4}' cannot use it. '{4}': {2}. '{1}': {3}.",
                [name, owner, written, offered, writer],
                "diag.HPX2006.Plugin");

    /// <param name="severity">How serious the finding is.</param>
    /// <param name="name">The instruction that was offered.</param>
    /// <param name="plugin">The plugin that offers it and did not get it.</param>
    /// <param name="off">What has to be switched off: the owner, then those that would get the instruction next.</param>
    public static Diagnostic DecidedEarlier(DiagnosticSeverity severity, string name, string plugin, string[] off) =>
        off.Length == 1
            ? PluginProblems.Create(
                "HPX2007",
                severity,
                "'{1}' also offers '{0}', but '{2}' got it together with another of its instructions. To use '{1}', switch '{2}' off.",
                [name, plugin, off[0]])
            : PluginProblems.Create(
                "HPX2007",
                severity,
                "'{1}' also offers '{0}', but '{2}' got it together with another of its instructions. With '{2}' switched off, '{3}' would get it. To use '{1}', switch off {4}.",
                [name, plugin, off[0], off[1], string.Join(", ", off.Select(static id => "'" + id + "'"))],
                "diag.HPX2007.Next");

    public static Diagnostic DecidedForGood(
        DiagnosticSeverity severity, string name, string plugin, string owner, bool movingHelps) =>
        movingHelps
            ? PluginProblems.Create(
                "HPX2007",
                severity,
                "'{1}' also offers '{0}', but '{2}' got it together with another of its instructions. To use '{1}', move it before '{2}'.",
                [name, plugin, owner],
                "diag.HPX2007.Move")
            : PluginProblems.Create(
                "HPX2007",
                severity,
                "'{1}' also offers '{0}', but '{2}' got it together with another of its instructions. Switching '{2}' off does not give it to '{1}'.",
                [name, plugin, owner],
                "diag.HPX2007.Stays");

    /// <summary>For a report with so many of these that the advice was not worked out.</summary>
    public static Diagnostic DecidedUnexplored(DiagnosticSeverity severity, string name, string plugin, string owner) =>
        PluginProblems.Create(
            "HPX2007",
            severity,
            "'{1}' also offers '{0}', but '{2}' got it together with another of its instructions.",
            [name, plugin, owner],
            "diag.HPX2007.Short");

    public static Diagnostic CannotRunHere(DiagnosticSeverity severity, string name, string plugin) =>
        PluginProblems.Create("HPX2008", severity, "'{1}' offers '{0}', but it cannot be used with this game.", [name, plugin]);

    public static Diagnostic AlreadyServed(DiagnosticSeverity severity, string name, string plugin, string owner) =>
        PluginProblems.Create(
            "HPX2010",
            severity,
            "'{1}' is not used for '{0}', because '{2}' comes earlier and already serves it. Move '{1}' before '{2}' or switch '{2}' off to change that.",
            [name, plugin, owner]);

    public static Diagnostic NeverReached(PluginConflict conflict) =>
        PluginProblems.Create(
            "HPX2114",
            DiagnosticSeverity.Info,
            "'{1}' never reaches '{0}', because '{2}' handles it alone.",
            [conflict.Loser, conflict.Target, conflict.Winner]);

    public static Diagnostic Self(DiagnosticSeverity severity, string name, string plugin) =>
        PluginProblems.Create("HPX2009", severity, "'{1}' cannot run '{0}' for itself.", [name, plugin]);
}
