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

    public static Diagnostic DecidedEarlier(DiagnosticSeverity severity, string name, string plugin, string owner) =>
        PluginProblems.Create(
            "HPX2007",
            severity,
            "'{1}' also offers '{0}', but '{2}' got it together with another of its instructions. To use '{1}', switch '{2}' off.",
            [name, plugin, owner]);

    public static Diagnostic CannotRunHere(DiagnosticSeverity severity, string name, string plugin) =>
        PluginProblems.Create("HPX2008", severity, "'{1}' offers '{0}', but it cannot be used with this game.", [name, plugin]);

    public static Diagnostic Self(DiagnosticSeverity severity, string name, string plugin) =>
        PluginProblems.Create("HPX2009", severity, "'{1}' cannot run '{0}' for itself.", [name, plugin]);
}
