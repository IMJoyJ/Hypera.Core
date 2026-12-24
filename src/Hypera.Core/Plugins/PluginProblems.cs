using System.Collections.Immutable;
using System.Globalization;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>
/// Builds the <c>HPX</c> diagnostics. <c>FilePath</c> is the folder, <c>.hpx</c> file or settings file concerned.
/// Localized text comes from the <c>diag.HPX*</c> locale entries.
/// </summary>
internal static class PluginProblems
{
    public static Diagnostic Error(string code, string? path, string format, params string[] args) =>
        Create(code, DiagnosticSeverity.Error, path, format, args);

    public static Diagnostic Warning(string code, string? path, string format, params string[] args) =>
        Create(code, DiagnosticSeverity.Warning, path, format, args);

    public static bool HasErrors(this IEnumerable<Diagnostic> problems) =>
        problems.Any(static p => p.Severity == DiagnosticSeverity.Error);

    public static Diagnostic Create(
        string code, DiagnosticSeverity severity, string format, string[] args, string? messageKey = null) =>
        Create(code, severity, null, format, args) with { MessageKey = messageKey };

    private static Diagnostic Create(string code, DiagnosticSeverity severity, string? path, string format, string[] args) =>
        new(
            code,
            severity,
            string.Format(CultureInfo.InvariantCulture, format, [.. args]),
            default,
            path,
            null,
            ImmutableArray.Create(args));
}
