using System.Text;

namespace Hypera.Rendering;

/// <summary>
/// Full Emuera HTML_PRINT / HTML_PRINT_ISLAND parser, layout engine, and HTML_* utility library.
/// </summary>
public static partial class HtmlPrintEngine
{
    public const int MaxStructuralNestingDepth = 32;

    /// <summary>
    /// Starts a marker in the pending line buffer that sets the text effects of what follows it, outside the
    /// font stack. Markers are not part of any HTML a script reads back.
    /// </summary>
    internal const string EffectMarkerPrefix = "<\u0001";

    internal static string StripEffectMarkers(string html)
    {
        int start = html.IndexOf(EffectMarkerPrefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return html;
        }

        var sb = new StringBuilder(html.Length);
        int copied = 0;
        while (start >= 0)
        {
            sb.Append(html, copied, start - copied);
            copied = html.IndexOf('>', start) + 1;
            start = html.IndexOf(EffectMarkerPrefix, copied, StringComparison.Ordinal);
        }

        return sb.Append(html, copied, html.Length - copied).ToString();
    }

    /// <summary>Where the last tag starts if it is not closed yet, otherwise the length of <paramref name="html"/>.</summary>
    internal static int IncompleteTagStart(StringBuilder html)
    {
        for (int i = html.Length - 1; i >= 0; i--)
        {
            if (html[i] == '<')
            {
                return FindTagClose(html.ToString(i, html.Length - i), 1) < 0 ? i : html.Length;
            }
        }

        return html.Length;
    }

    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length + 16);
        foreach (char c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    public static string Unescape(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('&'))
        {
            return text ?? string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '&')
            {
                int semi = text.IndexOf(';', i + 1);
                if (semi > i + 1 && semi - i <= 12)
                {
                    ReadOnlySpan<char> entity = text.AsSpan(i + 1, semi - i - 1);
                    if (TryDecodeEntity(entity, out string decoded))
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
            }

            sb.Append(text[i++]);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Implements HTML_TOPLAINTEXT: strips all HTML tags and comments and decodes HTML entities.
    /// </summary>
    public static string ToPlainText(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return string.Empty;
        }

        string[] tokens = TagSplit(html);
        var sb = new StringBuilder(html.Length);
        foreach (string token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (token[0] == '<' && token[^1] == '>')
            {
                if (token.Equals("<br>", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("<br/>", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("<br />", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append('\n');
                }

                continue;
            }

            sb.Append(Unescape(token));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Implements HTML_TAGSPLIT: splits an HTML string into alternating text and tag tokens.
    /// </summary>
    public static string[] TagSplit(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return [];
        }

        var result = new List<string>();
        int i = 0;
        int n = html.Length;

        while (i < n)
        {
            if (html[i] == '<')
            {
                if (i + 3 < n && html.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
                {
                    int endComment = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (endComment >= 0)
                    {
                        result.Add(html[i..(endComment + 3)]);
                        i = endComment + 3;
                        continue;
                    }
                }

                int endTag = FindTagClose(html, i + 1);
                if (endTag >= 0)
                {
                    result.Add(html[i..(endTag + 1)]);
                    i = endTag + 1;
                    continue;
                }
            }

            int nextTag = html.IndexOf('<', i + 1);
            if (nextTag < 0)
            {
                result.Add(html[i..]);
                break;
            }

            result.Add(html[i..nextTag]);
            i = nextTag;
        }

        return [.. result];
    }

    /// <summary>
    /// Implements HTML_STRINGLEN: returns display width in half-width char units (when <paramref name="returnPixels"/> is false)
    /// or logical pixel width (when <paramref name="returnPixels"/> is true).
    /// </summary>
    public static int GetStringLen(
        string? html,
        bool returnPixels = false,
        GlyphMeasurer? measurer = null,
        int fontSize = 18,
        string? fontFamily = null,
        SpriteRegistry? sprites = null,
        bool expandTabs = false)
    {
        if (string.IsNullOrEmpty(html))
        {
            return 0;
        }

        if (measurer is not null)
        {
            var style = new HtmlParseStyle(fontFamily ?? "MS Gothic", fontSize, fontSize, 0xC0C0C0FFu, 0xFFFF00FFu, ExpandTabs: expandTabs);
            IReadOnlyList<ConsoleLine> lines = ParseToLines(
                html,
                logicalLineId: 0,
                maxWidth: int.MaxValue,
                buttonGeneration: 0,
                style,
                measurer,
                sprites,
                noWrapOverride: true);
            float widthPx = ComputeMeasuredHtmlWidthPx(lines);
            if (returnPixels)
            {
                return widthPx >= 0f
                    ? (int)MathF.Ceiling(widthPx - 0.0001f)
                    : (int)MathF.Floor(widthPx + 0.0001f);
            }

            return PixelsToHalfWidthUnits(widthPx, fontSize);
        }

        // Character-unit measurement when no GlyphMeasurer is provided:
        // ASCII = 1, East-Asian/full-width = 2; <img>/<shape> converted to FontSize/2 half-width units.
        string[] tokens = TagSplit(html);
        int units = 0;
        foreach (string token in tokens)
        {
            if (token.Length == 0)
            {
                continue;
            }

            if (token.Length >= 2 && token[0] == '<' && token[^1] == '>')
            {
                if (token.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }

                ParseTagHeader(token, out string tagName, out bool isClosing, out _, out Dictionary<string, string> attrs);
                if (!isClosing &&
                    (tagName.Equals("img", StringComparison.OrdinalIgnoreCase) ||
                     tagName.Equals("shape", StringComparison.OrdinalIgnoreCase)))
                {
                    float inlinePx = MeasureInlineTagPixelWidth(tagName, attrs, fontSize, sprites);
                    units += PixelsToHalfWidthUnits(inlinePx, fontSize);
                }

                continue;
            }

            string plain = Unescape(token);
            foreach (char c in plain)
            {
                if (c == '\r' || c == '\n')
                {
                    continue;
                }

                units += c < 0x80 ? 1 : 2;
            }
        }

        return returnPixels ? (int)MathF.Ceiling(units * (Math.Max(1, fontSize) * 0.5f)) : units;
    }

    private static float ComputeMeasuredHtmlWidthPx(IReadOnlyList<ConsoleLine> lines)
    {
        if (lines.Count == 0)
        {
            return 0f;
        }

        float maxW = float.NegativeInfinity;
        for (int i = 0; i < lines.Count; i++)
        {
            ConsoleLine line = lines[i];
            bool hasNegativeSpace = false;
            float lastInlineEnd = 0f;
            bool sawInline = false;

            for (int p = 0; p < line.Parts.Count; p++)
            {
                ConsoleRenderPart part = line.Parts[p];
                if (part.Kind == ConsolePartKind.Div)
                {
                    continue;
                }

                sawInline = true;
                lastInlineEnd = part.X + part.Width;
                if (part.Kind == ConsolePartKind.SpaceShape && part.Width < 0f)
                {
                    hasNegativeSpace = true;
                }
            }

            float lineW = hasNegativeSpace && sawInline ? lastInlineEnd : line.ContentWidth;
            if (lineW > maxW)
            {
                maxW = lineW;
            }
        }

        return float.IsNegativeInfinity(maxW) ? 0f : maxW;
    }

    /// <summary>
    /// Implements HTML_STRINGLINES: computes how many physical wrapped lines <paramref name="html"/> produces within <paramref name="maxWidthPx"/>.
    /// </summary>
    public static int GetStringLines(
        string? html,
        int maxWidthPx,
        GlyphMeasurer measurer,
        int fontSize = 18,
        string? fontFamily = null,
        SpriteRegistry? sprites = null,
        bool expandTabs = false,
        bool buttonWrap = false)
    {
        ArgumentNullException.ThrowIfNull(measurer);
        if (string.IsNullOrEmpty(html))
        {
            return 0;
        }

        var style = new HtmlParseStyle(fontFamily ?? "MS Gothic", fontSize, fontSize, 0xC0C0C0FFu, 0xFFFF00FFu, ButtonWrap: buttonWrap, ExpandTabs: expandTabs);
        IReadOnlyList<ConsoleLine> lines = ParseToLines(
            html,
            logicalLineId: 0,
            maxWidth: Math.Max(1, maxWidthPx),
            buttonGeneration: 0,
            style,
            measurer,
            sprites);
        return lines.Count;
    }

    /// <summary>
    /// Implements HTML_SUBSTRING: truncates HTML to at most <paramref name="maxWidthUnits"/> half-width character units
    /// while preserving and properly closing all open formatting/button tags.
    /// </summary>
    public static string Substring(string? html, int maxWidthUnits) =>
        SubstringSplit(html, maxWidthUnits).Head;

    /// <summary>
    /// Implements full Emuera HTML_SUBSTRING semantics, returning both the truncated head (<c>RESULTS:0</c>)
    /// with open tags closed and the remainder tail (<c>RESULTS:1</c>) with open tags reopened.
    /// Accounts for inline <c>&lt;img&gt;</c> / <c>&lt;shape&gt;</c> widths and splits immediately at <c>&lt;br&gt;</c>.
    /// </summary>
    public static (string Head, string Tail) SubstringSplit(
        string? html,
        int maxWidthUnits,
        int fontSize = 18,
        SpriteRegistry? sprites = null)
    {
        if (string.IsNullOrEmpty(html))
        {
            return (string.Empty, string.Empty);
        }

        if (maxWidthUnits <= 0)
        {
            return (string.Empty, html);
        }

        string[] tokens = TagSplit(html);
        var openTags = new List<(string Name, string OpenToken)>();
        var head = new StringBuilder(html.Length);
        int used = 0;
        bool hasVisible = false;
        int splitTokenIndex = -1;
        string? splitTextRemainder = null;

        for (int t = 0; t < tokens.Length; t++)
        {
            string token = tokens[t];
            if (token.Length == 0)
            {
                continue;
            }

            if (token.Length >= 2 && token[0] == '<' && token[^1] == '>')
            {
                if (token.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }

                ParseTagHeader(token, out string tagName, out bool isClosing, out bool isSelfClosing, out Dictionary<string, string> attrs);
                if (isClosing)
                {
                    for (int s = openTags.Count - 1; s >= 0; s--)
                    {
                        if (openTags[s].Name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                        {
                            openTags.RemoveAt(s);
                            break;
                        }
                    }

                    head.Append(token);
                    continue;
                }

                if (tagName.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    splitTokenIndex = t + 1;
                    break;
                }

                if (tagName.Equals("img", StringComparison.OrdinalIgnoreCase) ||
                    tagName.Equals("shape", StringComparison.OrdinalIgnoreCase))
                {
                    float inlinePx = MeasureInlineTagPixelWidth(tagName, attrs, fontSize, sprites);
                    int elemUnits = PixelsToHalfWidthUnits(inlinePx, fontSize);
                    if (hasVisible && elemUnits > 0 && used + elemUnits > maxWidthUnits)
                    {
                        splitTokenIndex = t;
                        break;
                    }

                    head.Append(token);
                    used += elemUnits;
                    if (elemUnits > 0 || tagName.Equals("img", StringComparison.OrdinalIgnoreCase))
                    {
                        hasVisible = true;
                    }

                    continue;
                }

                if (used >= maxWidthUnits && HasRemainingVisibleContent(tokens, t))
                {
                    splitTokenIndex = t;
                    break;
                }

                head.Append(token);
                if (!isSelfClosing && !IsVoidTag(tagName))
                {
                    openTags.Add((tagName, token));
                }

                continue;
            }

            string unescaped = Unescape(token);
            if (used >= maxWidthUnits && unescaped.Length > 0)
            {
                splitTokenIndex = t;
                break;
            }

            int takeChars = 0;
            while (takeChars < unescaped.Length)
            {
                char c = unescaped[takeChars];
                int w = c is '\r' or '\n' ? 0 : (c < 0x80 ? 1 : 2);
                if (w > 0 && used + w > maxWidthUnits && hasVisible)
                {
                    break;
                }

                used += w;
                if (w > 0)
                {
                    hasVisible = true;
                }

                takeChars++;
                if (used >= maxWidthUnits && takeChars < unescaped.Length)
                {
                    break;
                }
            }

            if (takeChars > 0)
            {
                head.Append(Escape(unescaped[..takeChars]));
            }

            if (takeChars < unescaped.Length)
            {
                splitTextRemainder = unescaped[takeChars..];
                splitTokenIndex = t + 1;
                break;
            }
        }

        // Capture open tags before closing so Tail can reopen them in forward order.
        for (int s = openTags.Count - 1; s >= 0; s--)
        {
            head.Append("</").Append(openTags[s].Name).Append('>');
        }

        if (splitTokenIndex < 0)
        {
            return (head.ToString(), string.Empty);
        }

        bool hasTailContent = !string.IsNullOrEmpty(splitTextRemainder) || HasRemainingVisibleContent(tokens, splitTokenIndex);
        if (!hasTailContent)
        {
            return (head.ToString(), string.Empty);
        }

        var tail = new StringBuilder(html.Length);
        for (int s = 0; s < openTags.Count; s++)
        {
            tail.Append(openTags[s].OpenToken);
        }

        if (!string.IsNullOrEmpty(splitTextRemainder))
        {
            tail.Append(Escape(splitTextRemainder));
        }

        for (int r = splitTokenIndex; r < tokens.Length; r++)
        {
            tail.Append(tokens[r]);
        }

        return (head.ToString(), tail.ToString());
    }

    private static bool HasRemainingVisibleContent(string[] tokens, int startIndex)
    {
        for (int i = startIndex; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (tok.Length == 0)
            {
                continue;
            }

            if (tok.Length >= 2 && tok[0] == '<' && tok[^1] == '>')
            {
                if (tok.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }

                ParseTagHeader(tok, out string name, out bool isClosing, out _, out _);
                if (!isClosing &&
                    (name.Equals("img", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("shape", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("br", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                continue;
            }

            if (Unescape(tok).Length > 0)
            {
                return true;
            }
        }

        return false;
    }
}
