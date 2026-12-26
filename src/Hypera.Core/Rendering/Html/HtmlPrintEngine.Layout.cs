using System.Globalization;
using System.Text;

namespace Hypera.Rendering;

public static partial class HtmlPrintEngine
{
    /// <summary>
    /// Parses Emuera HTML markup into one or more laid-out physical <see cref="ConsoleLine"/>s.
    /// </summary>
    public static IReadOnlyList<ConsoleLine> ParseToLines(
        string html,
        long logicalLineId,
        int maxWidth,
        long buttonGeneration,
        HtmlParseStyle baseStyle,
        GlyphMeasurer measurer,
        SpriteRegistry? sprites = null,
        bool noWrapOverride = false,
        int structuralDepth = 0) =>
        ParseToLines([], html, logicalLineId, maxWidth, buttonGeneration, baseStyle, measurer, sprites, noWrapOverride, structuralDepth);

    /// <summary>
    /// As the public overload, with the text effects that apply to stretches of <paramref name="html"/> where no
    /// <c>&lt;font&gt;</c> says otherwise. They are kept beside the markup, so no text of a game can look like one.
    /// </summary>
    internal static IReadOnlyList<ConsoleLine> ParseToLines(
        IReadOnlyList<HtmlEffectSpan> effects,
        string html,
        long logicalLineId,
        int maxWidth,
        long buttonGeneration,
        HtmlParseStyle baseStyle,
        GlyphMeasurer measurer,
        SpriteRegistry? sprites,
        bool noWrapOverride,
        int structuralDepth)
    {
        ArgumentNullException.ThrowIfNull(measurer);
        html ??= string.Empty;

        var fontStack = new Stack<(string Family, uint Color, uint FocusColor, EffectOverride Effect)>();
        fontStack.Push((baseStyle.FontFamily, baseStyle.ForeColorRgba, baseStyle.FocusColorRgba, default));

        // What the text gets where no <font> says otherwise; the spans change it.
        var baseEffect = new TextEffect(baseStyle.OutlineColorRgba, baseStyle.OutlineWidth, baseStyle.BackgroundRgba);
        TextEffect ambient = baseEffect;

        (string Family, uint Color, uint FocusColor, TextEffect Effect) ActiveFont()
        {
            var top = fontStack.Peek();
            return (top.Family, top.Color, top.FocusColor, top.Effect.Over(ambient));
        }

        int boldDepth = (baseStyle.FontStyle & FontStyleFlags.Bold) != 0 ? 1 : 0;
        int italicDepth = (baseStyle.FontStyle & FontStyleFlags.Italic) != 0 ? 1 : 0;
        int underlineDepth = (baseStyle.FontStyle & FontStyleFlags.Underline) != 0 ? 1 : 0;
        int strikeDepth = (baseStyle.FontStyle & FontStyleFlags.Strikeout) != 0 ? 1 : 0;

        HtmlButtonContext? currentButton = null;
        var clearButtonStack = new Stack<bool>();
        if (baseStyle.ClearButtonActive)
        {
            clearButtonStack.Push(baseStyle.ClearButtonNoTooltip);
        }

        int baseClearButtonDepth = clearButtonStack.Count;
        TextAlignment alignment = baseStyle.Alignment;
        TextAlignment lineAlignment = baseStyle.Alignment;
        bool noWrap = noWrapOverride;
        bool lineHadNoWrap = noWrapOverride;

        int effectiveLineHeight = measurer.GetEffectiveLineHeight(
            baseStyle.FontFamily,
            baseStyle.FontSize,
            baseStyle.LineHeight,
            baseStyle.SamplingMode);

        var lines = new List<ConsoleLine>();
        var currentParts = new List<ConsoleRenderPart>();
        var currentPlain = new StringBuilder();
        float cursorX = 0f;
        float lineMaxRight = 0f;
        bool firstPhysicalLine = true;

        void FlushCurrentLine(bool forceEmpty = false)
        {
            if (!forceEmpty && currentParts.Count == 0 && !firstPhysicalLine)
            {
                return;
            }

            float contentW = MathF.Max(lineMaxRight, cursorX);
            List<ConsoleRenderPart> finalParts = ApplyAlignment(currentParts, lineAlignment, maxWidth, contentW);

            lines.Add(new ConsoleLine(
                LogicalLineId: logicalLineId,
                IsLogicalLine: firstPhysicalLine,
                Alignment: lineAlignment,
                NoWrap: noWrap || lineHadNoWrap,
                RawHtml: firstPhysicalLine ? html : string.Empty,
                PlainText: currentPlain.ToString(),
                ContentWidth: contentW,
                LineHeight: effectiveLineHeight,
                Parts: finalParts));

            firstPhysicalLine = false;
            currentParts = [];
            currentPlain.Clear();
            cursorX = 0f;
            lineMaxRight = 0f;
            lineAlignment = alignment;
            lineHadNoWrap = noWrap;
        }

        FontStyleFlags CurrentFontStyle()
        {
            FontStyleFlags flags = FontStyleFlags.Regular;
            if (boldDepth > 0) flags |= FontStyleFlags.Bold;
            if (italicDepth > 0) flags |= FontStyleFlags.Italic;
            if (underlineDepth > 0) flags |= FontStyleFlags.Underline;
            if (strikeDepth > 0) flags |= FontStyleFlags.Strikeout;
            return flags;
        }

        string[] tokens = TagSplit(html);
        if (effects.Count > 0)
        {
            tokens = SplitAtSpans(tokens, effects);
        }

        int offset = 0;
        for (int t = 0; t < tokens.Length; t++)
        {
            string token = tokens[t];
            if (token.Length == 0)
            {
                continue;
            }

            if (effects.Count > 0)
            {
                // A tag takes what is in force where it is completed, text what is in force where it starts.
                ambient = EffectAt(effects, IsTag(token) ? offset + token.Length - 1 : offset, baseEffect);
                offset += token.Length;
            }

            if (token[0] == '<' && token[^1] == '>')
            {
                if (token.StartsWith("<!--", StringComparison.Ordinal))
                {
                    continue;
                }

                ParseTagHeader(token, out string tagName, out bool isClosing, out bool isSelfClosing, out Dictionary<string, string> attrs);
                string lower = tagName.ToLowerInvariant();

                switch (lower)
                {
                    case "p":
                        if (isClosing)
                        {
                            alignment = baseStyle.Alignment;
                        }
                        else if (isSelfClosing)
                        {
                            if (currentParts.Count > 0)
                            {
                                FlushCurrentLine();
                            }

                            alignment = baseStyle.Alignment;
                            lineAlignment = alignment;
                        }
                        else
                        {
                            if (currentParts.Count > 0)
                            {
                                FlushCurrentLine();
                            }

                            alignment = attrs.TryGetValue("align", out string? alignVal)
                                ? alignVal.ToLowerInvariant() switch
                                {
                                    "center" => TextAlignment.Center,
                                    "right" => TextAlignment.Right,
                                    _ => TextAlignment.Left,
                                }
                                : baseStyle.Alignment;
                            lineAlignment = alignment;
                        }

                        break;

                    case "nobr":
                        if (isClosing)
                        {
                            noWrap = noWrapOverride;
                        }
                        else if (!isSelfClosing)
                        {
                            noWrap = true;
                            lineHadNoWrap = true;
                        }

                        break;

                    case "br":
                        FlushCurrentLine(forceEmpty: true);
                        break;

                    case "b":
                        boldDepth = isClosing ? Math.Max(0, boldDepth - 1) : boldDepth + 1;
                        break;

                    case "i":
                        italicDepth = isClosing ? Math.Max(0, italicDepth - 1) : italicDepth + 1;
                        break;

                    case "u":
                        underlineDepth = isClosing ? Math.Max(0, underlineDepth - 1) : underlineDepth + 1;
                        break;

                    case "s":
                        strikeDepth = isClosing ? Math.Max(0, strikeDepth - 1) : strikeDepth + 1;
                        break;

                    case "font":
                        if (isClosing)
                        {
                            if (fontStack.Count > 1)
                            {
                                fontStack.Pop();
                            }
                        }
                        else if (!isSelfClosing)
                        {
                            var top = fontStack.Peek();
                            string face = attrs.TryGetValue("face", out string? f)
                                ? (string.IsNullOrWhiteSpace(f) ? baseStyle.FontFamily : Unescape(f).Trim())
                                : top.Family;
                            uint color = attrs.TryGetValue("color", out string? c) && RenderingColor.TryParseHtmlColor(c, out uint parsedC)
                                ? parsedC
                                : top.Color;
                            uint bcolor = attrs.TryGetValue("bcolor", out string? bc) && RenderingColor.TryParseHtmlColor(bc, out uint parsedBc)
                                ? parsedBc
                                : top.FocusColor;
                            fontStack.Push((face, color, bcolor, ReadTextEffect(attrs, top.Effect)));
                        }

                        break;

                    case "clearbutton":
                        if (isClosing)
                        {
                            if (clearButtonStack.Count > baseClearButtonDepth)
                            {
                                clearButtonStack.Pop();
                            }
                        }
                        else if (!isSelfClosing)
                        {
                            bool inheritedNoTooltip = clearButtonStack.Count > 0 && clearButtonStack.Peek();
                            bool noTooltip = inheritedNoTooltip ||
                                (attrs.TryGetValue("notooltip", out string? nt) &&
                                 nt.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
                            clearButtonStack.Push(noTooltip);
                        }

                        break;

                    case "button":
                    case "nonbutton":
                        if (isClosing)
                        {
                            currentButton = null;
                        }
                        else if (!isSelfClosing)
                        {
                            // Emuera pos='...' sets cursorX directly WITHOUT clamping upward via max(cursorX, pos)!
                            if (attrs.TryGetValue("pos", out string? posStr) && MixedNum.TryParse(posStr, out MixedNum posMn))
                            {
                                cursorX = posMn.Resolve(baseStyle.FontSize);
                            }

                            bool clearActive = clearButtonStack.Count > 0;
                            bool clearTooltip = clearActive && clearButtonStack.Peek();
                            string? title = clearTooltip
                                ? null
                                : (attrs.TryGetValue("title", out string? ttl) ? Unescape(ttl) : null);

                            // Emuera: <button> without a value attribute acts as <nonbutton>; inside <clearbutton>, IsButton is forced false.
                            string? v = null;
                            bool hasValue = lower == "button" && attrs.TryGetValue("value", out v);
                            string rawVal = hasValue ? Unescape(v!) : string.Empty;
                            bool isBtn = !clearActive && hasValue;
                            long intVal = 0L;
                            bool isInt = isBtn && long.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out intVal);

                            currentButton = new HtmlButtonContext(
                                GenerationId: buttonGeneration,
                                IsButton: isBtn,
                                IsClearButton: clearActive,
                                IsInteger: isInt,
                                IntValue: isInt ? intVal : 0L,
                                StringValue: isBtn ? rawVal : string.Empty,
                                Title: title,
                                FocusColorRgba: fontStack.Peek().FocusColor);
                        }

                        break;

                    case "img":
                        if (!isClosing)
                        {
                            ConsoleRenderPart imgPart = BuildImagePart(attrs, cursorX, baseStyle, sprites, currentButton);
                            if (!noWrap && maxWidth > 0 && cursorX > 0f && cursorX + imgPart.Width > maxWidth + 0.01f)
                            {
                                FlushCurrentLine();
                                imgPart = imgPart with { X = 0f };
                            }

                            currentParts.Add(imgPart);
                            cursorX = imgPart.X + imgPart.Width;
                            lineMaxRight = MathF.Max(lineMaxRight, cursorX);
                        }

                        break;

                    case "shape":
                        if (!isClosing)
                        {
                            ConsoleRenderPart? shapePart = BuildShapePart(attrs, cursorX, baseStyle, ActiveFont(), currentButton);
                            if (shapePart is not null)
                            {
                                if (shapePart.Width > 0f && !noWrap && maxWidth > 0 && cursorX > 0f && shapePart.X + shapePart.Width > maxWidth + 0.01f)
                                {
                                    float relOffset = shapePart.X - cursorX;
                                    FlushCurrentLine();
                                    shapePart = shapePart with { X = relOffset };
                                }

                                currentParts.Add(shapePart);
                                cursorX = shapePart.X + shapePart.Width;
                                lineMaxRight = MathF.Max(lineMaxRight, cursorX);
                            }
                        }

                        break;

                    case "div":
                        if (!isClosing)
                        {
                            string innerHtml = CollectDivInnerHtml(tokens, ref t);
                            IReadOnlyList<HtmlEffectSpan> innerEffects = effects.Count > 0 ? Shift(effects, offset) : effects;
                            if (structuralDepth < MaxStructuralNestingDepth)
                            {
                                ConsoleRenderPart divPart = BuildDivPart(
                                    attrs,
                                    innerHtml,
                                    innerEffects,
                                    cursorX,
                                    logicalLineId,
                                    buttonGeneration,
                                    baseStyle,
                                    // Inside the div the spans say what is in force, not the ambient effect out here.
                                    ActiveFont() with { Effect = fontStack.Peek().Effect.Over(baseEffect) },
                                    measurer,
                                    sprites,
                                    structuralDepth + 1,
                                    clearButtonActive: clearButtonStack.Count > 0,
                                    clearButtonNoTooltip: clearButtonStack.Count > 0 && clearButtonStack.Peek());
                                currentParts.Add(divPart);
                            }

                            // Step over the content and the closing tag.
                            offset += innerHtml.Length + (t < tokens.Length ? tokens[t].Length : 0);
                        }

                        break;
                }

                continue;
            }

            // Plain text segment
            string unescaped = Unescape(token);
            string display = DisplayTextProjector.ProjectForDisplay(unescaped, baseStyle.ReplaceBackslashWithYen, baseStyle.ExpandTabs);
            if (display.Length == 0)
            {
                continue;
            }

            var activeFont = ActiveFont();
            FontStyleFlags activeStyle = CurrentFontStyle();
            int partFontSize = baseStyle.FontSize;

            if (noWrap || maxWidth <= 0)
            {
                float w = measurer.MeasureTextWidth(display, partFontSize, activeFont.Family, activeStyle, baseStyle.SamplingMode);
                currentParts.Add(new ConsoleRenderPart(
                    Kind: ConsolePartKind.Text,
                    X: cursorX,
                    YOffset: 0f,
                    Width: w,
                    Height: partFontSize,
                    Depth: 0,
                    Text: display,
                    ColorRgba: activeFont.Color,
                    FocusColorRgba: activeFont.FocusColor,
                    FontFamily: activeFont.Family,
                    FontSize: partFontSize,
                    FontStyle: activeStyle,
                    SamplingMode: baseStyle.SamplingMode,
                    Button: currentButton,
                    OutlineColorRgba: activeFont.Effect.OutlineRgba,
                    OutlineWidth: activeFont.Effect.OutlineWidth,
                    BackgroundRgba: activeFont.Effect.BackgroundRgba));
                currentPlain.Append(display);
                cursorX += w;
                lineMaxRight = MathF.Max(lineMaxRight, cursorX);
            }
            else
            {
                ReadOnlySpan<char> remaining = display.AsSpan();
                while (!remaining.IsEmpty)
                {
                    float available = maxWidth - cursorX;
                    float fullWidth = measurer.MeasureTextWidth(remaining, partFontSize, activeFont.Family, activeStyle, baseStyle.SamplingMode);

                    if (fullWidth <= available + 0.001f)
                    {
                        string piece = remaining.ToString();
                        currentParts.Add(new ConsoleRenderPart(
                            Kind: ConsolePartKind.Text,
                            X: cursorX,
                            YOffset: 0f,
                            Width: fullWidth,
                            Height: partFontSize,
                            Depth: 0,
                            Text: piece,
                            ColorRgba: activeFont.Color,
                            FocusColorRgba: activeFont.FocusColor,
                            FontFamily: activeFont.Family,
                            FontSize: partFontSize,
                            FontStyle: activeStyle,
                            SamplingMode: baseStyle.SamplingMode,
                            Button: currentButton,
                            OutlineColorRgba: activeFont.Effect.OutlineRgba,
                            OutlineWidth: activeFont.Effect.OutlineWidth,
                            BackgroundRgba: activeFont.Effect.BackgroundRgba));
                        currentPlain.Append(piece);
                        cursorX += fullWidth;
                        lineMaxRight = MathF.Max(lineMaxRight, cursorX);
                        break;
                    }

                    // If ButtonWrap is enabled and we're mid-line inside a button that fits on a fresh line, wrap before the button!
                    if (baseStyle.ButtonWrap && currentButton is not null && cursorX > 0f && fullWidth <= maxWidth + 0.001f)
                    {
                        FlushCurrentLine();
                        continue;
                    }

                    int breakIdx = measurer.FindWrapBreakIndex(
                        remaining,
                        available,
                        partFontSize,
                        activeFont.Family,
                        activeStyle,
                        baseStyle.SamplingMode,
                        forceAtLeastOneChar: cursorX <= 0f);

                    if (breakIdx <= 0)
                    {
                        FlushCurrentLine();
                        continue;
                    }

                    string slice = remaining[..breakIdx].ToString();
                    float sliceW = measurer.MeasureTextWidth(slice, partFontSize, activeFont.Family, activeStyle, baseStyle.SamplingMode);
                    currentParts.Add(new ConsoleRenderPart(
                        Kind: ConsolePartKind.Text,
                        X: cursorX,
                        YOffset: 0f,
                        Width: sliceW,
                        Height: partFontSize,
                        Depth: 0,
                        Text: slice,
                        ColorRgba: activeFont.Color,
                        FocusColorRgba: activeFont.FocusColor,
                        FontFamily: activeFont.Family,
                        FontSize: partFontSize,
                        FontStyle: activeStyle,
                        SamplingMode: baseStyle.SamplingMode,
                        Button: currentButton,
                        OutlineColorRgba: activeFont.Effect.OutlineRgba,
                        OutlineWidth: activeFont.Effect.OutlineWidth,
                        BackgroundRgba: activeFont.Effect.BackgroundRgba));
                    currentPlain.Append(slice);
                    cursorX += sliceW;
                    lineMaxRight = MathF.Max(lineMaxRight, cursorX);

                    remaining = remaining[breakIdx..];
                    if (!remaining.IsEmpty)
                    {
                        FlushCurrentLine();
                    }
                }
            }
        }

        FlushCurrentLine(forceEmpty: lines.Count == 0);
        return lines;
    }

    private static bool IsTag(string token) => token.Length > 1 && token[0] == '<' && token[^1] == '>';

    private static TextEffect EffectAt(IReadOnlyList<HtmlEffectSpan> spans, int position, TextEffect elsewhere)
    {
        foreach (HtmlEffectSpan span in spans)
        {
            if (position >= span.Start && position < span.End)
            {
                return new TextEffect(span.OutlineRgba, span.OutlineWidth, span.BackgroundRgba);
            }
        }

        return elsewhere;
    }

    private static HtmlEffectSpan[] Shift(IReadOnlyList<HtmlEffectSpan> spans, int by) =>
        [.. spans.Where(s => s.End > by).Select(s => s with { Start = s.Start - by, End = s.End - by })];

    // Text is cut where a span starts or ends, so that each token has one effect. An entity and a surrogate
    // pair stay whole.
    private static string[] SplitAtSpans(string[] tokens, IReadOnlyList<HtmlEffectSpan> spans)
    {
        var result = new List<string>(tokens.Length + (spans.Count * 2));
        int offset = 0;
        foreach (string token in tokens)
        {
            int start = 0;
            if (!IsTag(token))
            {
                for (int i = 0; i < spans.Count * 2; i++)
                {
                    HtmlEffectSpan span = spans[i / 2];
                    int cut = (i % 2 == 0 ? span.Start : span.End) - offset;
                    if (cut <= start || cut >= token.Length)
                    {
                        continue;
                    }

                    int amp = token.LastIndexOf('&', cut - 1);
                    int semi = amp < 0 ? -1 : token.IndexOf(';', amp + 1);
                    if (semi >= cut && semi - amp <= 12 && TryDecodeEntity(token.AsSpan(amp + 1, semi - amp - 1), out _))
                    {
                        cut = amp;
                    }
                    else if (char.IsLowSurrogate(token[cut]))
                    {
                        cut--;
                    }

                    if (cut > start)
                    {
                        result.Add(token[start..cut]);
                        start = cut;
                    }
                }
            }

            result.Add(token[start..]);
            offset += token.Length;
        }

        return [.. result];
    }

    private readonly record struct TextEffect(uint OutlineRgba, int OutlineWidth, uint BackgroundRgba);

    /// <summary>The effects a tag sets itself; what it leaves null follows the surrounding text.</summary>
    private readonly record struct EffectOverride((uint Rgba, int Width)? Outline, uint? BackgroundRgba)
    {
        public TextEffect Over(TextEffect ambient) => new(
            Outline?.Rgba ?? ambient.OutlineRgba,
            Outline?.Width ?? ambient.OutlineWidth,
            BackgroundRgba ?? ambient.BackgroundRgba);
    }

    private static EffectOverride ReadTextEffect(Dictionary<string, string> attrs, EffectOverride inherited)
    {
        if (attrs.TryGetValue("hproutline", out string? o) && RenderingColor.TryParseHtmlColor(o, out uint outline) &&
            attrs.TryGetValue("hproutlinewidth", out string? w) &&
            int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width))
        {
            inherited = inherited with { Outline = (outline, Math.Clamp(width, 0, VirtualConsoleBuffer.MaxTextOutlineWidth)) };
        }

        return attrs.TryGetValue("hprbg", out string? b) && RenderingColor.TryParseHtmlColor(b, out uint background)
            ? inherited with { BackgroundRgba = background }
            : inherited;
    }

    private static List<ConsoleRenderPart> ApplyAlignment(
        List<ConsoleRenderPart> parts,
        TextAlignment alignment,
        int maxWidth,
        float contentWidth)
    {
        if (alignment == TextAlignment.Left || maxWidth <= 0 || maxWidth == int.MaxValue || parts.Count == 0)
        {
            return parts;
        }

        float deltaX = alignment switch
        {
            TextAlignment.Center => MathF.Max(0f, (maxWidth - contentWidth) * 0.5f),
            TextAlignment.Right => MathF.Max(0f, maxWidth - contentWidth),
            _ => 0f,
        };

        if (deltaX <= 0f)
        {
            return parts;
        }

        var shifted = new List<ConsoleRenderPart>(parts.Count);
        foreach (ConsoleRenderPart p in parts)
        {
            if (p.Kind == ConsolePartKind.Div && p.Div?.DisplayMode == DivDisplayMode.Absolute)
            {
                shifted.Add(p);
            }
            else
            {
                shifted.Add(p with { X = p.X + deltaX });
            }
        }

        return shifted;
    }
}
