using System.Globalization;
using System.Text;
using Hypera.Localization;

namespace Hypera.Plugins;

/// <summary>A <see cref="BindingReport"/> as plain text, for hosts and the command line.</summary>
public static class BindingReportText
{
    /// <summary>A table of instructions with their provider, then the plugins with their state, then the notes.</summary>
    public static string ToText(this BindingReport report, HyperaLocalizer localizer, string? cultureCode = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(localizer);
        string T(string key) => localizer.Get("diag.report." + key, cultureCode);

        var text = new StringBuilder();
        Table(text, T("instructions"), T("none"), [.. report.Instructions.Select(i => (
            i.ImporterId is null
                ? i.Import.Signature.Name
                : HyperaLocalizer.FormatTemplateSafe(T("usedBy"), [i.Import.Signature.Name, i.ImporterId]),
            i.ProviderId ?? T("nobody")))]);
        text.Append('\n');
        if (!report.Wraps.IsEmpty)
        {
            Table(text, T("wraps"), T("none"), [.. report.Wraps.Select(static w => (w.Target, string.Join(", ", w.Plugins)))]);
            text.Append('\n');
        }

        if (!report.CrossStateAccess.IsEmpty)
        {
            Table(text, T("states"), T("none"), [.. report.CrossStateAccess.Select(static a => (
                a.PluginId, a.Variables.IsEmpty ? a.State : $"{a.State}: {string.Join(", ", a.Variables)}"))]);
            text.Append('\n');
        }

        Table(text, T("plugins"), T("none"), [.. report.Plugins.Select(p => (
            p.Id,
            T(p.State switch
            {
                PluginBindingState.Linked => "linked",
                PluginBindingState.NotNeeded => "notNeeded",
                _ => "leftOut",
            })))]);

        // An instruction and its plugin often give the same reason; a player needs to read it once.
        List<string> notes =
        [
            .. report.Instructions
                .SelectMany(static i => i.Notes)
                .Select(n => n.FormatMessage(localizer, cultureCode))
                .Concat(report.Plugins.SelectMany(p => p.Notes.Select(n => p.State == PluginBindingState.LeftOut
                    ? $"{p.Id}: {n.FormatMessage(localizer, cultureCode)}"
                    : n.FormatMessage(localizer, cultureCode))))
                .Distinct(StringComparer.Ordinal),
        ];
        if (notes.Count > 0)
        {
            text.Append('\n').Append(T("notes")).Append('\n');
            foreach (string note in notes)
            {
                text.Append("- ").Append(note).Append('\n');
            }
        }

        return text.ToString();
    }

    private static void Table(StringBuilder text, string title, string empty, List<(string Left, string Right)> rows)
    {
        text.Append(title).Append('\n');
        if (rows.Count == 0)
        {
            text.Append("  ").Append(empty).Append('\n');
            return;
        }

        int column = rows.Max(static r => Width(r.Left));
        foreach ((string left, string right) in rows)
        {
            text.Append("  ").Append(left).Append(' ', column - Width(left) + 2).Append(right).Append('\n');
        }
    }

    // East Asian characters take two columns in a console.
    private static int Width(string value) => value.Sum(static c =>
        c >= '\u2E80' && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Control ? 2 : 1);
}
