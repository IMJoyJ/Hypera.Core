using System.Globalization;
using System.Text;

namespace Hypera.Rendering;

public sealed partial class VirtualConsoleBuffer
{
    private void CommitHtmlLine(string html, bool noWrapOverride, bool isTemporary = false, bool applyTextEffects = false, IReadOnlyList<HtmlEffectSpan>? effects = null)
    {
        // Match EmueraConsole.addDisplayLine: a preceding REUSELASTLINE temporary line is replaced automatically.
        if (LastLineIsTemporary)
        {
            DeleteCommittedLogicalLinesCore(1, markInPlaceReplacement: true);
        }

        long logicalId = _nextLogicalLineId++;
        bool inPlace = _pendingInPlaceReplacement;
        _pendingInPlaceReplacement = false;
        LastOutputWasInPlaceReplacement = inPlace;

        HtmlParseStyle style = BuildCurrentParseStyle(applyTextEffects);
        IReadOnlyList<ConsoleLine> parsed = HtmlPrintEngine.ParseToLines(
            effects ?? [],
            html,
            logicalId,
            Viewport.LogicalWidth,
            _buttonGeneration,
            style,
            _measurer,
            _sprites,
            noWrapOverride,
            structuralDepth: 0);

        for (int i = 0; i < parsed.Count; i++)
        {
            ConsoleLine line = parsed[i];
            if ((inPlace && i == 0) || isTemporary)
            {
                line = line with
                {
                    ReplacedInPlace = inPlace && i == 0,
                    IsTemporary = isTemporary,
                };
            }

            AddLastPhysicalLine(line);
        }

        _logicalLineCount++;
        _totalPhysicalLineNo += parsed.Count;
        _visualMutationVersion++;
        TrimLogIfNeeded();
    }

    private void AppendPendingRun(string text, bool useDefaultColor)
    {
        uint color = useDefaultColor ? DefaultForeColorRgba : CurrentForeColorRgba;
        string font = CurrentFontFamily;
        uint focus = FocusColorRgba;
        FontStyleFlags style = FontStyle;

        if (_pendingStyledRuns.Count > 0)
        {
            PendingStyledRun last = _pendingStyledRuns[^1];
            if (last.ForeColorRgba == color &&
                last.FocusColorRgba == focus &&
                last.FontStyle == style &&
                last.OutlineRgba == TextOutlineRgba &&
                last.OutlineWidth == TextOutlineWidth &&
                last.BackgroundRgba == TextBackgroundRgba &&
                string.Equals(last.FontFamily, font, StringComparison.Ordinal))
            {
                _pendingStyledRuns[^1] = last with { Text = last.Text + text };
                InvalidatePendingCache();
                return;
            }
        }

        _pendingStyledRuns.Add(new PendingStyledRun(
            text, font, color, focus, style, TextOutlineRgba, TextOutlineWidth, TextBackgroundRgba));
        InvalidatePendingCache();
    }

    private void FlushPendingRunsToHtml()
    {
        if (_pendingStyledRuns.Count == 0)
        {
            return;
        }

        RenderRunsToHtmlBuffer(_pendingStyledRuns, _pendingHtmlBuffer, AutoButtonDetected);
        _pendingStyledRuns.Clear();
        InvalidatePendingCache();
    }

    private static void RenderRunsToHtmlBuffer(
        List<PendingStyledRun> runs,
        StringBuilder target,
        Action<string, long>? onAutoButton)
    {
        if (runs.Count == 0)
        {
            return;
        }

        string combined;
        if (runs.Count == 1)
        {
            combined = runs[0].Text;
        }
        else
        {
            int totalLen = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                totalLen += runs[i].Text.Length;
            }

            var sb = new StringBuilder(totalLen);
            for (int i = 0; i < runs.Count; i++)
            {
                sb.Append(runs[i].Text);
            }

            combined = sb.ToString();
        }

        List<ButtonPrimitive> primitives = ButtonStringCreator.SplitButton(combined);
        if (primitives.Count == 1)
        {
            ButtonPrimitive only = primitives[0];
            if (only.CanSelect)
            {
                target.Append("<button value='").Append(only.Input).Append("'>");
                for (int i = 0; i < runs.Count; i++)
                {
                    AppendStyledRunHtml(target, runs[i], runs[i].Text);
                }

                target.Append("</button>");
                onAutoButton?.Invoke(only.Text, only.Input);
            }
            else
            {
                for (int i = 0; i < runs.Count; i++)
                {
                    AppendStyledRunHtml(target, runs[i], runs[i].Text);
                }
            }

            return;
        }

        // Multiple segments (exact replica of Emuera PrintStringBuffer.createButtons slicing across styled runs)
        int runIdx = 0;
        int runCharOffset = 0;
        for (int p = 0; p < primitives.Count; p++)
        {
            ButtonPrimitive prim = primitives[p];
            int remaining = prim.Text.Length;
            if (remaining <= 0)
            {
                continue;
            }

            if (prim.CanSelect)
            {
                target.Append("<button value='").Append(prim.Input).Append("'>");
            }

            while (remaining > 0 && runIdx < runs.Count)
            {
                PendingStyledRun run = runs[runIdx];
                int avail = run.Text.Length - runCharOffset;
                if (avail <= 0)
                {
                    runIdx++;
                    runCharOffset = 0;
                    continue;
                }

                int take = Math.Min(remaining, avail);
                string slice = (runCharOffset == 0 && take == run.Text.Length)
                    ? run.Text
                    : run.Text.Substring(runCharOffset, take);
                AppendStyledRunHtml(target, run, slice);

                remaining -= take;
                runCharOffset += take;
                if (runCharOffset >= run.Text.Length)
                {
                    runIdx++;
                    runCharOffset = 0;
                }
            }

            if (prim.CanSelect)
            {
                target.Append("</button>");
                onAutoButton?.Invoke(prim.Text, prim.Input);
            }
        }
    }

    private static void AppendStyledRunHtml(StringBuilder target, PendingStyledRun run, string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return;
        }

        string colorHex = RenderingColor.ToHtmlHex(run.ForeColorRgba);
        string focusHex = RenderingColor.ToHtmlHex(run.FocusColorRgba);
        string escaped = HtmlPrintEngine.Escape(rawText);

        bool bold = (run.FontStyle & FontStyleFlags.Bold) != 0;
        bool italic = (run.FontStyle & FontStyleFlags.Italic) != 0;
        bool underline = (run.FontStyle & FontStyleFlags.Underline) != 0;
        bool strikeout = (run.FontStyle & FontStyleFlags.Strikeout) != 0;

        if (strikeout) target.Append("<s>");
        if (underline) target.Append("<u>");
        if (italic) target.Append("<i>");
        if (bold) target.Append("<b>");

        target.Append("<font");
        if (!string.IsNullOrEmpty(run.FontFamily))
        {
            target.Append(" face='").Append(HtmlPrintEngine.Escape(run.FontFamily)).Append('\'');
        }

        target.Append(" color='").Append(colorHex).Append("' bcolor='").Append(focusHex).Append('\'');
        target.Append(TextEffectAttributes(run.OutlineRgba, run.OutlineWidth, run.BackgroundRgba)).Append('>');
        target.Append(escaped);
        target.Append("</font>");

        if (bold) target.Append("</b>");
        if (italic) target.Append("</i>");
        if (underline) target.Append("</u>");
        if (strikeout) target.Append("</s>");
    }

    private void AppendStyledPendingFragment(string innerHtml, uint colorRgba)
    {
        string colorHex = RenderingColor.ToHtmlHex(colorRgba);
        string focusHex = RenderingColor.ToHtmlHex(FocusColorRgba);
        string faceAttr = !string.IsNullOrEmpty(CurrentFontFamily)
            ? $" face='{HtmlPrintEngine.Escape(CurrentFontFamily)}'"
            : string.Empty;

        string effects = TextEffectAttributes(TextOutlineRgba, TextOutlineWidth, TextBackgroundRgba);
        string wrapped = $"<font{faceAttr} color='{colorHex}' bcolor='{focusHex}'{effects}>{innerHtml}</font>";
        if ((FontStyle & FontStyleFlags.Bold) != 0) wrapped = $"<b>{wrapped}</b>";
        if ((FontStyle & FontStyleFlags.Italic) != 0) wrapped = $"<i>{wrapped}</i>";
        if ((FontStyle & FontStyleFlags.Underline) != 0) wrapped = $"<u>{wrapped}</u>";
        if ((FontStyle & FontStyleFlags.Strikeout) != 0) wrapped = $"<s>{wrapped}</s>";

        _pendingHtmlBuffer.Append(wrapped);
        InvalidatePendingCache();
    }

    // The attribute names are Hypera's own so that no existing game HTML changes its meaning.
    private static string TextEffectAttributes(uint outlineRgba, int outlineWidth, uint backgroundRgba)
    {
        string outline = outlineWidth > 0
            ? $" hproutline='{RenderingColor.ToHtmlHex(outlineRgba)}' hproutlinewidth='{outlineWidth.ToString(CultureInfo.InvariantCulture)}'"
            : string.Empty;
        return (backgroundRgba & 0xFFu) != 0
            ? $"{outline} hprbg='{RenderingColor.ToHtmlHex(backgroundRgba)}'"
            : outline;
    }

    internal ConsoleLine? GetOrBuildPendingLine()
    {
        if (!HasPendingLine)
        {
            return null;
        }

        HtmlParseStyle style = BuildCurrentParseStyle();
        if (_cachedPendingLine is not null &&
            _cachedPendingVersion == _pendingVersion &&
            _cachedPendingGeneration == _buttonGeneration &&
            _cachedPendingViewport == Viewport &&
            style.Equals(_cachedPendingStyle))
        {
            return _cachedPendingLine;
        }

        string pendingHtml;
        if (_pendingStyledRuns.Count == 0)
        {
            pendingHtml = _pendingHtmlBuffer.ToString();
        }
        else
        {
            var preview = new StringBuilder(_pendingHtmlBuffer.Length + 64);
            preview.Append(_pendingHtmlBuffer);
            RenderRunsToHtmlBuffer(_pendingStyledRuns, preview, onAutoButton: null);
            pendingHtml = preview.ToString();
        }

        IReadOnlyList<ConsoleLine> parsedPending = HtmlPrintEngine.ParseToLines(
            _pendingEffects,
            pendingHtml,
            logicalLineId: _nextLogicalLineId,
            maxWidth: Viewport.LogicalWidth,
            buttonGeneration: _buttonGeneration,
            style,
            _measurer,
            _sprites,
            noWrapOverride: false,
            structuralDepth: 0);

        _cachedPendingLine = parsedPending.Count > 0 ? parsedPending[^1] : null;
        _cachedPendingVersion = _pendingVersion;
        _cachedPendingGeneration = _buttonGeneration;
        _cachedPendingViewport = Viewport;
        _cachedPendingStyle = style;
        return _cachedPendingLine;
    }

    private void InvalidatePendingCache()
    {
        _pendingVersion++;
        _visualMutationVersion++;
        _cachedPendingLine = null;
    }

    private ConsoleLine CreateBlankPaddingLine()
    {
        int effLineH = _measurer.GetEffectiveLineHeight(
            CurrentFontFamily,
            Viewport.FontSize,
            Viewport.LineHeight,
            SamplingMode);
        return new ConsoleLine(
            LogicalLineId: 0,
            IsLogicalLine: false,
            Alignment: TextAlignment.Left,
            NoWrap: false,
            RawHtml: string.Empty,
            PlainText: string.Empty,
            ContentWidth: 0f,
            LineHeight: effLineH,
            Parts: []);
    }

    /// <summary>
    /// <paramref name="applyTextEffects"/> is for script HTML; buffered PRINT output carries the effects
    /// it was printed with in its own tags.
    /// </summary>
    private HtmlParseStyle BuildCurrentParseStyle(bool applyTextEffects = false) =>
        new(
            FontFamily: CurrentFontFamily,
            FontSize: Viewport.FontSize,
            LineHeight: Viewport.LineHeight,
            ForeColorRgba: CurrentForeColorRgba,
            FocusColorRgba: FocusColorRgba,
            Alignment: Alignment,
            FontStyle: FontStyle,
            SamplingMode: SamplingMode,
            ReplaceBackslashWithYen: ReplaceBackslashWithYen,
            ButtonWrap: ButtonWrap,
            ExpandTabs: ExpandTabs,
            OutlineColorRgba: applyTextEffects ? TextOutlineRgba : 0u,
            OutlineWidth: applyTextEffects ? TextOutlineWidth : 0,
            BackgroundRgba: applyTextEffects ? TextBackgroundRgba : 0u);

    internal sealed record ConsoleBufferUndoSnapshot(
        ConsoleLine[] PhysicalLines,
        BackgroundImageLayer[] BackgroundImages,
        CbgLayer[] CbgLayers,
        HtmlIslandLayer[] IslandLayers,
        string PendingHtml,
        PendingStyledRun[] PendingStyledRuns,
        long NextLogicalLineId,
        long ButtonGeneration,
        int LogicalLineCount,
        long TotalPhysicalLineNo,
        int ScrollOffsetLines,
        bool PendingInPlaceReplacement,
        int? CbgButtonMapGraphicsId,
        TooltipState Tooltip,
        LogicalViewport Viewport,
        string CurrentFontFamily,
        uint CurrentForeColorRgba,
        uint CurrentBackColorRgba,
        uint FocusColorRgba,
        TextAlignment Alignment,
        FontStyleFlags FontStyle,
        PixelSamplingMode SamplingMode,
        bool ReplaceBackslashWithYen,
        bool ButtonWrap,
        bool ExpandTabs,
        bool LastOutputWasInPlaceReplacement,
        ColorTransition? Overlay = null,
        uint TextOutlineRgba = 0u,
        int TextOutlineWidth = 0,
        uint TextBackgroundRgba = 0u,
        HtmlEffectSpan[]? PendingEffects = null,
        long StreamLineId = 0,
        HtmlEffectSpan[]? StreamEffects = null,
        ConsoleLineUndoDelta? LineDelta = null);

    internal ConsoleBufferUndoSnapshot CaptureUndoSnapshot()
    {
        var delta = new ConsoleLineUndoDelta(_physicalLines.Count);
        _activeUndoDelta = delta;
        return CaptureStateSnapshotCore(physicalLines: [], lineDelta: delta);
    }

    internal ConsoleBufferUndoSnapshot CaptureStateSnapshotCore(
        ConsoleLine[] physicalLines,
        ConsoleLineUndoDelta? lineDelta) =>
        new(
            PhysicalLines: physicalLines,
            BackgroundImages: _backgroundImages.ToArray(),
            CbgLayers: _cbgLayers.ToArray(),
            IslandLayers: _islandLayers.ToArray(),
            PendingHtml: _pendingHtmlBuffer.ToString(),
            PendingStyledRuns: _pendingStyledRuns.ToArray(),
            NextLogicalLineId: _nextLogicalLineId,
            ButtonGeneration: _buttonGeneration,
            LogicalLineCount: _logicalLineCount,
            TotalPhysicalLineNo: _totalPhysicalLineNo,
            ScrollOffsetLines: _scrollOffsetLines,
            PendingInPlaceReplacement: _pendingInPlaceReplacement,
            CbgButtonMapGraphicsId: _cbgButtonMapGraphicsId,
            Tooltip: _tooltip,
            Viewport: Viewport,
            CurrentFontFamily: CurrentFontFamily,
            CurrentForeColorRgba: CurrentForeColorRgba,
            CurrentBackColorRgba: CurrentBackColorRgba,
            FocusColorRgba: FocusColorRgba,
            Alignment: Alignment,
            FontStyle: FontStyle,
            SamplingMode: SamplingMode,
            ReplaceBackslashWithYen: ReplaceBackslashWithYen,
            ButtonWrap: ButtonWrap,
            ExpandTabs: ExpandTabs,
            LastOutputWasInPlaceReplacement: LastOutputWasInPlaceReplacement,
            Overlay: _overlay?.Completed(),
            TextOutlineRgba: TextOutlineRgba,
            TextOutlineWidth: TextOutlineWidth,
            TextBackgroundRgba: TextBackgroundRgba,
            PendingEffects: [.. _pendingEffects],
            StreamLineId: HasStreamLine ? _streamLineId : 0,
            StreamEffects: HasStreamLine ? _streamEffects : [],
            LineDelta: lineDelta);

    internal void DetachUndoDelta() => _activeUndoDelta = null;

    internal void DiscardUndoDelta(ConsoleLineUndoDelta? discarded, ConsoleLineUndoDelta? nextActiveDelta)
    {
        if (discarded is not null && nextActiveDelta is not null)
        {
            discarded.MergeInto(nextActiveDelta);
        }

        _activeUndoDelta = nextActiveDelta;
    }

    internal void RestoreUndoSnapshot(ConsoleBufferUndoSnapshot snapshot, ConsoleLineUndoDelta? nextActiveDelta = null)
    {
        // Detach before mutating lines so undo replay never records into any delta.
        _activeUndoDelta = null;

        if (snapshot.LineDelta is { } delta)
        {
            delta.ApplyUndo(_physicalLines);
        }
        else
        {
            _physicalLines.ReplaceAll(snapshot.PhysicalLines);
        }

        RestoreStateMetadata(snapshot);
        _activeUndoDelta = nextActiveDelta;
    }

    private void RestoreStateMetadata(ConsoleBufferUndoSnapshot snapshot)
    {
        _backgroundImages.Clear();
        _backgroundImages.AddRange(snapshot.BackgroundImages);
        _cbgLayers.Clear();
        _cbgLayers.AddRange(snapshot.CbgLayers);
        _islandLayers.Clear();
        _islandLayers.AddRange(snapshot.IslandLayers);

        ClearPendingHtml();
        _pendingEffects.AddRange(snapshot.PendingEffects ?? []);
        if (snapshot.PendingHtml.Length > 0)
        {
            _pendingHtmlBuffer.Append(snapshot.PendingHtml);
        }

        _pendingStyledRuns.Clear();
        _pendingStyledRuns.AddRange(snapshot.PendingStyledRuns);

        _nextLogicalLineId = snapshot.NextLogicalLineId;
        _buttonGeneration = snapshot.ButtonGeneration;
        _logicalLineCount = snapshot.LogicalLineCount;
        _totalPhysicalLineNo = snapshot.TotalPhysicalLineNo;
        _scrollOffsetLines = snapshot.ScrollOffsetLines;
        _pendingInPlaceReplacement = snapshot.PendingInPlaceReplacement;
        _cbgButtonMapGraphicsId = snapshot.CbgButtonMapGraphicsId;
        _tooltip = snapshot.Tooltip;
        Viewport = snapshot.Viewport;
        CurrentFontFamily = snapshot.CurrentFontFamily;
        CurrentForeColorRgba = snapshot.CurrentForeColorRgba;
        CurrentBackColorRgba = snapshot.CurrentBackColorRgba;
        FocusColorRgba = snapshot.FocusColorRgba;
        Alignment = snapshot.Alignment;
        FontStyle = snapshot.FontStyle;
        SamplingMode = snapshot.SamplingMode;
        ReplaceBackslashWithYen = snapshot.ReplaceBackslashWithYen;
        ButtonWrap = snapshot.ButtonWrap;
        ExpandTabs = snapshot.ExpandTabs;
        LastOutputWasInPlaceReplacement = snapshot.LastOutputWasInPlaceReplacement;
        _overlay = snapshot.Overlay;
        TextOutlineRgba = snapshot.TextOutlineRgba;
        TextOutlineWidth = snapshot.TextOutlineWidth;
        TextBackgroundRgba = snapshot.TextBackgroundRgba;
        _streamLineId = snapshot.StreamLineId;
        _streamEffects = snapshot.StreamEffects ?? [];

        InvalidatePendingCache();
    }

    private void AddLastPhysicalLine(ConsoleLine line)
    {
        _physicalLines.AddLast(line);
        _activeUndoDelta?.RecordAddLast();
    }

    private void AddFirstPhysicalLine(ConsoleLine line)
    {
        _physicalLines.AddFirst(line);
        _activeUndoDelta?.RecordAddFirst();
    }

    private void RemoveLastPhysicalLine()
    {
        ConsoleLine removed = _physicalLines.RemoveLast();
        _activeUndoDelta?.RecordRemoveLast(removed);
    }

    private void RemoveFirstPhysicalLine()
    {
        ConsoleLine removed = _physicalLines.RemoveFirst();
        _activeUndoDelta?.RecordRemoveFirst(removed);
    }

    private void TrimLogIfNeeded()
    {
        while (_physicalLines.Count > _maxLogLines)
        {
            RemoveFirstPhysicalLine();
        }
    }
}
