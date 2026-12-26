using System.Text;

namespace Hypera.Rendering;

public sealed partial class VirtualConsoleBuffer
{
    private const int LongestStreamLine = 8 * 1024;

    private long _streamLineId;
    private HtmlEffectSpan[] _streamEffects = [];

    private bool HasStreamLine
    {
        get
        {
            if (_streamLineId == 0)
            {
                return false;
            }

            for (int i = _physicalLines.Count - 1; i >= 0; i--)
            {
                ConsoleLine line = _physicalLines[i];
                if (line.LogicalLineId == _streamLineId && line.IsLogicalLine)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal bool AppendToStream(string text)
    {
        int first = FindStreamLine();
        bool isContinued = !HasPendingLine && first >= 0 && _physicalLines[first].RawHtml.Length <= LongestStreamLine;
        if (!isContinued)
        {
            _streamEffects = [.. _pendingEffects];
            NewLine();
            _streamLineId = _nextLogicalLineId - 1;
            first = FindStreamLine();
        }

        if (text.Length > 0 && first >= 0)
        {
            GrowLine(first, text);
        }

        return isContinued;
    }

    internal void EndStream() => _streamLineId = 0;

    private int FindStreamLine()
    {
        int at = _physicalLines.Count - 1;
        while (at >= 0 && _physicalLines[at].LogicalLineId == _streamLineId && !_physicalLines[at].IsLogicalLine)
        {
            at--;
        }

        return _streamLineId != 0 && at >= 0 && _physicalLines[at].LogicalLineId == _streamLineId ? at : -1;
    }

    private void GrowLine(int first, string text)
    {
        ConsoleLine line = _physicalLines[first];
        int oldRowCount = _physicalLines.Count - first;
        HtmlButtonContext? button = null;
        for (int i = first; i < _physicalLines.Count && button is null; i++)
        {
            IReadOnlyList<ConsoleRenderPart> parts = _physicalLines[i].Parts;
            for (int p = 0; p < parts.Count; p++)
            {
                if (parts[p].Button is { } found)
                {
                    button = found;
                    break;
                }
            }
        }

        IReadOnlyList<ConsoleLine> parsed = HtmlPrintEngine.ParseToLines(
            _streamEffects,
            WithText(line.RawHtml, text),
            line.LogicalLineId,
            Viewport.LogicalWidth,
            button?.GenerationId ?? _buttonGeneration,
            BuildCurrentParseStyle() with { Alignment = line.Alignment },
            _measurer,
            _sprites,
            line.NoWrap,
            structuralDepth: 0);

        for (int i = 0; i < oldRowCount; i++)
        {
            RemoveLastPhysicalLine();
        }

        if (parsed.Count > 0)
        {
            AddLastPhysicalLine(parsed[0] with { ReplacedInPlace = line.ReplacedInPlace });
            for (int i = 1; i < parsed.Count; i++)
            {
                AddLastPhysicalLine(parsed[i]);
            }
        }

        _totalPhysicalLineNo += parsed.Count - oldRowCount;
        _visualMutationVersion++;
        TrimLogIfNeeded();
    }

    private string WithText(string html, string text)
    {
        var fragment = new StringBuilder();
        AppendStyledRunHtml(
            fragment,
            new PendingStyledRun(
                text, CurrentFontFamily, CurrentForeColorRgba, FocusColorRgba, FontStyle, TextOutlineRgba, TextOutlineWidth, TextBackgroundRgba),
            text);
        string added = fragment.ToString();
        string escaped = HtmlPrintEngine.Escape(text);
        int textAt = added.LastIndexOf(escaped + "</font>", StringComparison.Ordinal);
        string open = added[..textAt];
        string close = added[(textAt + escaped.Length)..];
        int last = html.EndsWith(close, StringComparison.Ordinal) ? html.LastIndexOf(open, StringComparison.Ordinal) : -1;
        return last >= 0 && html.IndexOf('<', last + open.Length) == html.Length - close.Length
            ? string.Concat(html.AsSpan(0, html.Length - close.Length), escaped, close)
            : html + added;
    }
}
