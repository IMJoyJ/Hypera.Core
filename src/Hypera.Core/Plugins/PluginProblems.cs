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

    public const int MaxListed = 100;

    public static string Shorten(string text) => text.Length <= 64 ? text : text[..64];

    public static string OneLine(string text) => string.Create(text.Length, text, static (line, from) =>
    {
        for (int i = 0; i < line.Length; i++)
        {
            line[i] = char.IsControl(from[i]) || from[i] is '\u2028' or '\u2029' ? ' ' : from[i];
        }
    });

    /// <summary>At most <see cref="MaxListed"/> problems, errors first, and one more that says how many are left out.</summary>
    public static ImmutableArray<Diagnostic> Limit(ImmutableArray<Diagnostic> problems, string location)
    {
        if (problems.Length <= MaxListed + 1)
        {
            return problems;
        }

        Diagnostic[] ordered = [.. problems.OrderByDescending(static p => p.Severity == DiagnosticSeverity.Error)];
        string left = (ordered.Length - MaxListed).ToString(CultureInfo.InvariantCulture);
        return [.. ordered[..MaxListed], Create("HPX1106", ordered[MaxListed].Severity, location, "{0} more problems are not listed.", [left])];
    }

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
