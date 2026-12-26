using Hypera.Runtime;
using SkiaSharp;

namespace Hypera.Rendering;

/// <summary>
/// Result of hit-testing a logical viewport point against CBGSETBMAPG, HTML &lt;img srcm&gt;, and active buttons.
/// </summary>
public sealed record ConsoleHitTestResult(
    bool IsInsideViewport,
    float LogicalX,
    float LogicalY,
    int CbgButtonMapColor = -1,
    int SrcMapColor = -1,
    HtmlButtonContext? ActiveButton = null,
    CbgLayer? ActiveCbgButton = null,
    string? TooltipText = null)
{
    public bool HasCbgButtonMapHit => CbgButtonMapColor >= 0;
    public bool HasSrcMapHit => SrcMapColor >= 0;
    public bool HasActiveButton => ActiveButton is { IsButton: true };

    /// <summary>
    /// Packs hit-test results into <see cref="InputHitTestSlots"/> for VM RESULT:3 / RESULT:4 / RESULT:6 writeback.
    /// </summary>
    public InputHitTestSlots ToInputHitTestSlots(int mouseButton = 0)
    {
        bool hasColor = SrcMapColor >= 0 || CbgButtonMapColor >= 0;
        long result3 = SrcMapColor >= 0 ? SrcMapColor : -1L;
        long result4 = CbgButtonMapColor >= 0 ? CbgButtonMapColor : -1L;
        long result6 = SrcMapColor >= 0
            ? SrcMapColor
            : (ActiveButton is { IsButton: true, IsInteger: true } btn ? btn.IntValue : -1L);

        return new InputHitTestSlots(
            HasHitColor: hasColor,
            Result3PrimaryColor: result3,
            Result4SecondaryColor: result4,
            Result6HoverOrAuxColor: result6,
            LogicalX: (int)MathF.Floor(LogicalX),
            LogicalY: (int)MathF.Floor(LogicalY),
            MouseButton: mouseButton);
    }
}

/// <summary>
/// Precomputed, reusable hit-test index for a <see cref="ConsoleScene"/> snapshot.
/// Built once per navigation scan via <see cref="ConsoleHitTester.CreateIndex"/> to avoid
/// repeated layer sorting, line-top allocation, and full visible-line scans across probes.
/// </summary>
public sealed class ConsoleHitTestIndex
{
    internal readonly record struct LayeredHitPart(ConsoleRenderPart Part, float LineTopY, int Sequence);

    internal readonly record struct EscapedDepthZeroLine(int LineIndex, float MinY, float MaxY);

    internal ConsoleHitTestIndex(
        ConsoleScene scene,
        float[] visibleLineTops,
        HtmlIslandLayer[] sortedIslands,
        float[][] islandLineTops,
        LayeredHitPart[] foregroundLayered,
        LayeredHitPart[] backgroundLayered,
        EscapedDepthZeroLine[] escapedDepthZeroLines)
    {
        Scene = scene;
        VisibleLineTops = visibleLineTops;
        SortedIslandsArray = sortedIslands;
        IslandLineTops = islandLineTops;
        ForegroundLayered = foregroundLayered;
        BackgroundLayered = backgroundLayered;
        EscapedDepthZeroLines = escapedDepthZeroLines;
    }

    /// <summary>
    /// The immutable <see cref="ConsoleScene"/> snapshot indexed by this instance.
    /// </summary>
    public ConsoleScene Scene { get; }

    /// <summary>
    /// Precomputed logical top Y coordinates for each visible line in <see cref="Scene"/>.
    /// </summary>
    public float[] VisibleLineTops { get; }

    /// <summary>
    /// <see cref="ConsoleScene.IslandLayers"/> stably sorted by <see cref="HtmlIslandLayer.Depth"/> ascending.
    /// </summary>
    public IReadOnlyList<HtmlIslandLayer> SortedIslands => SortedIslandsArray;

    internal HtmlIslandLayer[] SortedIslandsArray { get; }

    internal float[][] IslandLineTops { get; }

    internal LayeredHitPart[] ForegroundLayered { get; }

    internal LayeredHitPart[] BackgroundLayered { get; }

    internal EscapedDepthZeroLine[] EscapedDepthZeroLines { get; }
}

/// <summary>
/// Shared logical-coordinate layout math and pixel-accurate hit-tester for
/// <c>CBGSETBMAPG</c> (A == 255 -> 0xRRGGBB for RESULT:4), HTML <c>&lt;img srcm&gt;</c>
/// (mapped pixel color for RESULT:3 / RESULT:6), and active button hover/click regions.
/// </summary>
public static class ConsoleHitTester
{
    /// <summary>
    /// Precomputes a reusable <see cref="ConsoleHitTestIndex"/> for <paramref name="scene"/> so
    /// repeated hit-test probes within a single navigation pass avoid re-sorting layers and linearly
    /// scanning every visible line.
    /// </summary>
    public static ConsoleHitTestIndex CreateIndex(ConsoleScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        float[] visibleLineTops = ComputeVisibleLineTops(scene);

        // 1. Stably sort IslandLayers by Depth ascending and precompute each island's line tops.
        int islandCount = scene.IslandLayers.Count;
        HtmlIslandLayer[] sortedIslands;
        float[][] islandLineTops;
        if (islandCount == 0)
        {
            sortedIslands = [];
            islandLineTops = [];
        }
        else
        {
            sortedIslands = new HtmlIslandLayer[islandCount];
            for (int i = 0; i < islandCount; i++)
            {
                sortedIslands[i] = scene.IslandLayers[i];
            }

            if (islandCount > 1)
            {
                // Stable insertion sort preserves original relative order on equal Depth, matching Enumerable.OrderBy.
                for (int i = 1; i < islandCount; i++)
                {
                    HtmlIslandLayer current = sortedIslands[i];
                    int depth = current.Depth;
                    int j = i - 1;
                    while (j >= 0 && sortedIslands[j].Depth > depth)
                    {
                        sortedIslands[j + 1] = sortedIslands[j];
                        j--;
                    }

                    sortedIslands[j + 1] = current;
                }
            }

            islandLineTops = new float[islandCount][];
            for (int i = 0; i < islandCount; i++)
            {
                islandLineTops[i] = ComputeLineTops(sortedIslands[i].Lines, startTopY: 0f);
            }
        }

        // 2. Single reverse pass over VisibleLines to collect non-zero Depth parts and escaped Depth == 0 lines.
        int lineCount = scene.VisibleLines.Count;
        List<ConsoleHitTestIndex.LayeredHitPart>? foregroundList = null;
        List<ConsoleHitTestIndex.LayeredHitPart>? backgroundList = null;
        List<ConsoleHitTestIndex.EscapedDepthZeroLine>? escapedList = null;
        int fgSeq = 0;
        int bgSeq = 0;

        for (int i = lineCount - 1; i >= 0; i--)
        {
            ConsoleLine line = scene.VisibleLines[i];
            float lineTop = visibleLineTops[i];
            float bandBottom = (i + 1 < lineCount) ? visibleLineTops[i + 1] : float.PositiveInfinity;
            bool hasEscaped = false;
            float escapedMinY = float.PositiveInfinity;
            float escapedMaxY = float.NegativeInfinity;

            IReadOnlyList<ConsoleRenderPart> parts = line.Parts;
            for (int p = parts.Count - 1; p >= 0; p--)
            {
                ConsoleRenderPart part = parts[p];
                if (part.Depth < 0)
                {
                    (foregroundList ??= []).Add(new ConsoleHitTestIndex.LayeredHitPart(part, lineTop, fgSeq++));
                }
                else if (part.Depth > 0)
                {
                    (backgroundList ??= []).Add(new ConsoleHitTestIndex.LayeredHitPart(part, lineTop, bgSeq++));
                }
                else
                {
                    float partTop;
                    float partBottom;
                    if (part.Kind == ConsolePartKind.Div && part.Div is not null)
                    {
                        LogicalRect outer = ComputeDivOuterRect(part.X, part.Div, lineTop, scene.Viewport);
                        partTop = outer.Y;
                        partBottom = outer.Y + outer.Height;
                    }
                    else
                    {
                        partTop = lineTop + part.YOffset;
                        partBottom = partTop + part.Height;
                    }

                    if (partBottom > partTop && (partTop < lineTop || partBottom > bandBottom))
                    {
                        hasEscaped = true;
                        if (partTop < escapedMinY) escapedMinY = partTop;
                        if (partBottom > escapedMaxY) escapedMaxY = partBottom;
                    }
                }
            }

            if (hasEscaped)
            {
                (escapedList ??= []).Add(new ConsoleHitTestIndex.EscapedDepthZeroLine(i, escapedMinY, escapedMaxY));
            }
        }

        ConsoleHitTestIndex.LayeredHitPart[] foregroundLayered = SortLayeredParts(foregroundList);
        ConsoleHitTestIndex.LayeredHitPart[] backgroundLayered = SortLayeredParts(backgroundList);
        ConsoleHitTestIndex.EscapedDepthZeroLine[] escapedDepthZeroLines = escapedList is not null
            ? escapedList.ToArray()
            : [];

        return new ConsoleHitTestIndex(
            scene,
            visibleLineTops,
            sortedIslands,
            islandLineTops,
            foregroundLayered,
            backgroundLayered,
            escapedDepthZeroLines);
    }

    /// <summary>
    /// Computes the top Y logical coordinate for each visible line in <paramref name="scene"/>.
    /// Lines are bottom-anchored to <see cref="LogicalViewport.LogicalHeight"/> matching Emuera's console layout.
    /// </summary>
    public static float[] ComputeVisibleLineTops(ConsoleScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        int count = scene.VisibleLines.Count;
        float[] tops = new float[count];
        if (count == 0)
        {
            return tops;
        }

        float totalHeight = 0f;
        for (int i = 0; i < count; i++)
        {
            totalHeight += Math.Max(1, scene.VisibleLines[i].LineHeight);
        }

        float y = scene.Viewport.LogicalHeight - totalHeight;
        for (int i = 0; i < count; i++)
        {
            tops[i] = y;
            y += Math.Max(1, scene.VisibleLines[i].LineHeight);
        }

        return tops;
    }

    /// <summary>
    /// Computes the top-left logical rectangle for a <c>&lt;div&gt;</c> element (after applying outer margin).
    /// Relative divs offset from (<paramref name="part"/>.X, <paramref name="lineTopY"/> + <paramref name="part"/>.YOffset);
    /// Absolute divs use Emuera's bottom-left viewport origin: (XPos, LogicalHeight - YPos - Height).
    /// </summary>
    public static LogicalRect ComputeDivOuterRect(
        ConsoleRenderPart part,
        DivBoxStyle div,
        float lineTopY,
        LogicalViewport viewport) =>
        ComputeDivOuterRect(part.X, div, lineTopY, viewport);

    private static LogicalRect ComputeDivOuterRect(
        float partX,
        DivBoxStyle div,
        float lineTopY,
        LogicalViewport viewport)
    {
        float x = div.DisplayMode == DivDisplayMode.Absolute ? div.XPos : partX;
        float y = div.DisplayMode == DivDisplayMode.Absolute
            ? viewport.LogicalHeight - div.YPos - div.Height
            : lineTopY + div.YPos;

        float mx = x + div.Margin.Left;
        float my = y + div.Margin.Top;
        float mw = MathF.Max(0f, div.Width - div.Margin.Left - div.Margin.Right);
        float mh = MathF.Max(0f, div.Height - div.Margin.Top - div.Margin.Bottom);
        return new LogicalRect(mx, my, mw, mh);
    }

    /// <summary>
    /// Computes the inner content-box rectangle inside a <c>&lt;div&gt;</c> (inset by margin + border + padding).
    /// </summary>
    public static LogicalRect ComputeDivContentRect(LogicalRect outerBoxRect, DivBoxStyle div)
    {
        float cx = outerBoxRect.X + div.Border.Left + div.Padding.Left;
        float cy = outerBoxRect.Y + div.Border.Top + div.Padding.Top;
        float cw = MathF.Max(0f, outerBoxRect.Width - div.Border.Left - div.Border.Right - div.Padding.Left - div.Padding.Right);
        float ch = MathF.Max(0f, outerBoxRect.Height - div.Border.Top - div.Border.Bottom - div.Padding.Top - div.Padding.Bottom);
        return new LogicalRect(cx, cy, cw, ch);
    }

    /// <summary>
    /// Evaluates a point in logical viewport coordinates using a precomputed <see cref="ConsoleHitTestIndex"/>
    /// against <c>CBGSETBMAPG</c>, <c>&lt;img srcm&gt;</c> hit-test maps, and active HTML/CBG buttons.
    /// Produces identical results to <see cref="HitTestLogicalPoint(ConsoleScene, float, float, GraphicsManager?, SpriteRegistry?)"/>.
    /// </summary>
    public static ConsoleHitTestResult HitTestLogicalPoint(
        ConsoleHitTestIndex index,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ConsoleScene scene = index.Scene;

        bool inside = logicalX >= 0f && logicalX < scene.Viewport.LogicalWidth &&
                      logicalY >= 0f && logicalY < scene.Viewport.LogicalHeight;
        if (!inside)
        {
            return new ConsoleHitTestResult(false, logicalX, logicalY);
        }

        // 1. Evaluate CBGSETBMAPG (bottom-left anchored) -> RESULT:4 when pixel Alpha == 255
        EvaluateCbgButtonMap(scene, logicalX, logicalY, graphics, out int cbgColor, out CbgLayer? activeCbgButton);

        // 2. Evaluate HTML_PRINT_ISLAND layers first (rendered on top of console lines)
        HtmlButtonContext? matchedButton = null;
        int matchedSrcMapColor = -1;
        string? tooltip = null;

        HtmlIslandLayer[] sortedIslands = index.SortedIslandsArray;
        float[][] islandLineTops = index.IslandLineTops;
        for (int i = 0; i < sortedIslands.Length; i++)
        {
            if (HitTestPrecomputedLineList(
                    sortedIslands[i].Lines,
                    islandLineTops[i],
                    originOffsetX: 0f,
                    scene,
                    logicalX,
                    logicalY,
                    graphics,
                    sprites,
                    ref matchedButton,
                    ref matchedSrcMapColor,
                    ref tooltip))
            {
                break;
            }
        }

        // 3. Evaluate visible console lines in exact reverse painter's order:
        //    (a) explicit foreground parts (Depth < 0), (b) all Depth == 0 flow parts bottom-to-top,
        //    (c) explicit background parts (Depth > 0).
        if (matchedButton is null && matchedSrcMapColor < 0)
        {
            // 3a. Explicit foreground parts (Depth < 0), most negative depth first
            ConsoleHitTestIndex.LayeredHitPart[] foregroundLayered = index.ForegroundLayered;
            for (int i = 0; i < foregroundLayered.Length; i++)
            {
                ConsoleHitTestIndex.LayeredHitPart entry = foregroundLayered[i];
                if (HitTestSinglePart(
                        entry.Part,
                        entry.LineTopY,
                        originOffsetX: 0f,
                        scene,
                        logicalX,
                        logicalY,
                        graphics,
                        sprites,
                        ref matchedButton,
                        ref matchedSrcMapColor,
                        ref tooltip))
                {
                    goto DoneLineScan;
                }
            }

            // 3b. Depth == 0 flow parts via binary search on VisibleLineTops merged with overlapping escaped lines
            //     in exact descending line-index order.
            float[] lineTops = index.VisibleLineTops;
            if (lineTops.Length > 0)
            {
                IReadOnlyList<ConsoleLine> visibleLines = scene.VisibleLines;
                int targetLineIndex = FindVisibleLineIndex(lineTops, logicalY);
                ConsoleHitTestIndex.EscapedDepthZeroLine[] escapedLines = index.EscapedDepthZeroLines;

                if (escapedLines.Length == 0)
                {
                    if (targetLineIndex >= 0 &&
                        HitTestDepthZeroLine(
                            visibleLines[targetLineIndex],
                            lineTops[targetLineIndex],
                            scene,
                            logicalX,
                            logicalY,
                            graphics,
                            sprites,
                            ref matchedButton,
                            ref matchedSrcMapColor,
                            ref tooltip))
                    {
                        goto DoneLineScan;
                    }
                }
                else
                {
                    bool targetTested = targetLineIndex < 0;
                    for (int e = 0; e < escapedLines.Length; e++)
                    {
                        ConsoleHitTestIndex.EscapedDepthZeroLine escaped = escapedLines[e];
                        int lineIdx = escaped.LineIndex;

                        if (!targetTested && targetLineIndex > lineIdx)
                        {
                            targetTested = true;
                            if (HitTestDepthZeroLine(
                                    visibleLines[targetLineIndex],
                                    lineTops[targetLineIndex],
                                    scene,
                                    logicalX,
                                    logicalY,
                                    graphics,
                                    sprites,
                                    ref matchedButton,
                                    ref matchedSrcMapColor,
                                    ref tooltip))
                            {
                                goto DoneLineScan;
                            }
                        }

                        if (lineIdx == targetLineIndex)
                        {
                            targetTested = true;
                            if (HitTestDepthZeroLine(
                                    visibleLines[lineIdx],
                                    lineTops[lineIdx],
                                    scene,
                                    logicalX,
                                    logicalY,
                                    graphics,
                                    sprites,
                                    ref matchedButton,
                                    ref matchedSrcMapColor,
                                    ref tooltip))
                            {
                                goto DoneLineScan;
                            }

                            continue;
                        }

                        if (logicalY >= escaped.MinY && logicalY < escaped.MaxY)
                        {
                            if (HitTestDepthZeroLine(
                                    visibleLines[lineIdx],
                                    lineTops[lineIdx],
                                    scene,
                                    logicalX,
                                    logicalY,
                                    graphics,
                                    sprites,
                                    ref matchedButton,
                                    ref matchedSrcMapColor,
                                    ref tooltip))
                            {
                                goto DoneLineScan;
                            }
                        }
                    }

                    if (!targetTested &&
                        HitTestDepthZeroLine(
                            visibleLines[targetLineIndex],
                            lineTops[targetLineIndex],
                            scene,
                            logicalX,
                            logicalY,
                            graphics,
                            sprites,
                            ref matchedButton,
                            ref matchedSrcMapColor,
                            ref tooltip))
                    {
                        goto DoneLineScan;
                    }
                }
            }

            // 3c. Explicit background parts (Depth > 0), smallest positive depth first
            ConsoleHitTestIndex.LayeredHitPart[] backgroundLayered = index.BackgroundLayered;
            for (int i = 0; i < backgroundLayered.Length; i++)
            {
                ConsoleHitTestIndex.LayeredHitPart entry = backgroundLayered[i];
                if (HitTestSinglePart(
                        entry.Part,
                        entry.LineTopY,
                        originOffsetX: 0f,
                        scene,
                        logicalX,
                        logicalY,
                        graphics,
                        sprites,
                        ref matchedButton,
                        ref matchedSrcMapColor,
                        ref tooltip))
                {
                    break;
                }
            }
        }

    DoneLineScan:
        tooltip ??= activeCbgButton?.Tooltip;

        return new ConsoleHitTestResult(
            IsInsideViewport: true,
            LogicalX: logicalX,
            LogicalY: logicalY,
            CbgButtonMapColor: cbgColor,
            SrcMapColor: matchedSrcMapColor,
            ActiveButton: matchedButton,
            ActiveCbgButton: activeCbgButton,
            TooltipText: tooltip);
    }

    /// <summary>
    /// Evaluates a point in logical viewport coordinates against <c>CBGSETBMAPG</c>,
    /// <c>&lt;img srcm&gt;</c> hit-test maps, and active HTML/CBG buttons.
    /// </summary>
    public static ConsoleHitTestResult HitTestLogicalPoint(
        ConsoleScene scene,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null)
    {
        ArgumentNullException.ThrowIfNull(scene);

        bool inside = logicalX >= 0f && logicalX < scene.Viewport.LogicalWidth &&
                      logicalY >= 0f && logicalY < scene.Viewport.LogicalHeight;
        if (!inside)
        {
            return new ConsoleHitTestResult(false, logicalX, logicalY);
        }

        // 1. Evaluate CBGSETBMAPG (bottom-left anchored) -> RESULT:4 when pixel Alpha == 255
        int cbgColor = -1;
        CbgLayer? activeCbgButton = null;
        if (scene.CbgButtonMapGraphicsId.HasValue &&
            graphics is not null &&
            graphics.TryGetSurface(scene.CbgButtonMapGraphicsId.Value, out GraphicsSurface bmap))
        {
            int mapX = (int)MathF.Floor(logicalX);
            int mapY = (int)MathF.Floor(logicalY) - scene.Viewport.LogicalHeight + bmap.Height;
            if ((uint)mapX < (uint)bmap.Width && (uint)mapY < (uint)bmap.Height)
            {
                SKColor pixel = bmap.GetPixelSKColor(mapX, mapY);
                if (pixel.Alpha == 255)
                {
                    cbgColor = (pixel.Red << 16) | (pixel.Green << 8) | pixel.Blue;
                    for (int i = scene.CbgLayers.Count - 1; i >= 0; i--)
                    {
                        CbgLayer layer = scene.CbgLayers[i];
                        if (layer.IsButton && layer.ButtonValue == cbgColor)
                        {
                            activeCbgButton = layer;
                            break;
                        }
                    }
                }
            }
        }

        // 2. Evaluate HTML_PRINT_ISLAND layers first (rendered on top of console lines)
        HtmlButtonContext? matchedButton = null;
        int matchedSrcMapColor = -1;
        string? tooltip = null;

        if (scene.IslandLayers.Count > 0)
        {
            // Higher foreground priority = smaller depth (painted last)
            var sortedIslands = scene.IslandLayers
                .OrderBy(l => l.Depth)
                .ToList();

            foreach (HtmlIslandLayer island in sortedIslands)
            {
                if (HitTestLineList(
                        island.Lines,
                        startTopY: 0f,
                        originOffsetX: 0f,
                        scene,
                        logicalX,
                        logicalY,
                        graphics,
                        sprites,
                        ref matchedButton,
                        ref matchedSrcMapColor,
                        ref tooltip))
                {
                    break;
                }
            }
        }

        // 3. Evaluate visible console lines in exact reverse painter's order:
        //    (a) explicit foreground parts (Depth < 0), (b) all Depth == 0 flow parts bottom-to-top,
        //    (c) explicit background parts (Depth > 0).
        if (matchedButton is null && matchedSrcMapColor < 0)
        {
            float[] lineTops = ComputeVisibleLineTops(scene);

            // Collect non-zero depth parts in reverse draw order so ties within the same Depth hit the topmost (latest) part first.
            List<(ConsoleRenderPart Part, float LineTopY)>? foregroundLayered = null;
            List<(ConsoleRenderPart Part, float LineTopY)>? backgroundLayered = null;
            for (int i = scene.VisibleLines.Count - 1; i >= 0; i--)
            {
                ConsoleLine line = scene.VisibleLines[i];
                for (int p = line.Parts.Count - 1; p >= 0; p--)
                {
                    ConsoleRenderPart part = line.Parts[p];
                    if (part.Depth < 0)
                    {
                        (foregroundLayered ??= []).Add((part, lineTops[i]));
                    }
                    else if (part.Depth > 0)
                    {
                        (backgroundLayered ??= []).Add((part, lineTops[i]));
                    }
                }
            }

            // 3a. Explicit foreground parts (Depth < 0), most negative depth first
            if (foregroundLayered is not null)
            {
                foreach (var entry in foregroundLayered.OrderBy(e => e.Part.Depth))
                {
                    if (HitTestSinglePart(
                            entry.Part,
                            entry.LineTopY,
                            originOffsetX: 0f,
                            scene,
                            logicalX,
                            logicalY,
                            graphics,
                            sprites,
                            ref matchedButton,
                            ref matchedSrcMapColor,
                            ref tooltip))
                    {
                        goto DoneLineScan;
                    }
                }
            }

            // 3b. All Depth == 0 flow parts (text, <img>, <shape>, <div>) in reverse painter's order (bottom-to-top, right-to-left)
            if (matchedButton is null && matchedSrcMapColor < 0)
            {
                for (int i = scene.VisibleLines.Count - 1; i >= 0; i--)
                {
                    ConsoleLine line = scene.VisibleLines[i];
                    float lineY = lineTops[i];
                    for (int p = line.Parts.Count - 1; p >= 0; p--)
                    {
                        ConsoleRenderPart part = line.Parts[p];
                        if (part.Depth != 0)
                        {
                            continue;
                        }

                        if (HitTestSinglePart(
                                part,
                                lineY,
                                originOffsetX: 0f,
                                scene,
                                logicalX,
                                logicalY,
                                graphics,
                                sprites,
                                ref matchedButton,
                                ref matchedSrcMapColor,
                                ref tooltip))
                        {
                            goto DoneLineScan;
                        }
                    }
                }
            }

            // 3c. Explicit background parts (Depth > 0), smallest positive depth first
            if (matchedButton is null && matchedSrcMapColor < 0 && backgroundLayered is not null)
            {
                foreach (var entry in backgroundLayered.OrderBy(e => e.Part.Depth))
                {
                    if (HitTestSinglePart(
                            entry.Part,
                            entry.LineTopY,
                            originOffsetX: 0f,
                            scene,
                            logicalX,
                            logicalY,
                            graphics,
                            sprites,
                            ref matchedButton,
                            ref matchedSrcMapColor,
                            ref tooltip))
                    {
                        break;
                    }
                }
            }
        }

    DoneLineScan:
        tooltip ??= activeCbgButton?.Tooltip;

        return new ConsoleHitTestResult(
            IsInsideViewport: true,
            LogicalX: logicalX,
            LogicalY: logicalY,
            CbgButtonMapColor: cbgColor,
            SrcMapColor: matchedSrcMapColor,
            ActiveButton: matchedButton,
            ActiveCbgButton: activeCbgButton,
            TooltipText: tooltip);
    }

    /// <summary>
    /// Computes the logical bounding rectangle of a visible part for callers/tests inspecting layout geometry.
    /// </summary>
    public static LogicalRect GetPartBounds(
        ConsoleRenderPart part,
        float lineTopY,
        LogicalViewport viewport,
        float originOffsetX = 0f)
    {
        if (part.Kind == ConsolePartKind.Div && part.Div is not null)
        {
            return ComputeDivOuterRect(part with { X = part.X + originOffsetX }, part.Div, lineTopY, viewport);
        }

        return new LogicalRect(
            X: originOffsetX + part.X,
            Y: lineTopY + part.YOffset,
            Width: part.Width,
            Height: part.Height);
    }

    private static void EvaluateCbgButtonMap(
        ConsoleScene scene,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics,
        out int cbgColor,
        out CbgLayer? activeCbgButton)
    {
        cbgColor = -1;
        activeCbgButton = null;
        if (scene.CbgButtonMapGraphicsId.HasValue &&
            graphics is not null &&
            graphics.TryGetSurface(scene.CbgButtonMapGraphicsId.Value, out GraphicsSurface bmap))
        {
            int mapX = (int)MathF.Floor(logicalX);
            int mapY = (int)MathF.Floor(logicalY) - scene.Viewport.LogicalHeight + bmap.Height;
            if ((uint)mapX < (uint)bmap.Width && (uint)mapY < (uint)bmap.Height)
            {
                SKColor pixel = bmap.GetPixelSKColor(mapX, mapY);
                if (pixel.Alpha == 255)
                {
                    cbgColor = (pixel.Red << 16) | (pixel.Green << 8) | pixel.Blue;
                    for (int i = scene.CbgLayers.Count - 1; i >= 0; i--)
                    {
                        CbgLayer layer = scene.CbgLayers[i];
                        if (layer.IsButton && layer.ButtonValue == cbgColor)
                        {
                            activeCbgButton = layer;
                            break;
                        }
                    }
                }
            }
        }
    }

    private static float[] ComputeLineTops(IReadOnlyList<ConsoleLine> lines, float startTopY)
    {
        int count = lines.Count;
        if (count == 0)
        {
            return [];
        }

        float[] tops = new float[count];
        float y = startTopY;
        for (int i = 0; i < count; i++)
        {
            tops[i] = y;
            y += Math.Max(1, lines[i].LineHeight);
        }

        return tops;
    }

    private static ConsoleHitTestIndex.LayeredHitPart[] SortLayeredParts(
        List<ConsoleHitTestIndex.LayeredHitPart>? parts)
    {
        if (parts is null || parts.Count == 0)
        {
            return [];
        }

        ConsoleHitTestIndex.LayeredHitPart[] arr = parts.ToArray();
        if (arr.Length > 1)
        {
            Array.Sort(arr, static (a, b) =>
            {
                int depthCmp = a.Part.Depth.CompareTo(b.Part.Depth);
                return depthCmp != 0 ? depthCmp : a.Sequence.CompareTo(b.Sequence);
            });
        }

        return arr;
    }

    private static int FindVisibleLineIndex(float[] lineTops, float logicalY)
    {
        int count = lineTops.Length;
        if (count == 0 || logicalY < lineTops[0])
        {
            return -1;
        }

        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo + 1) >> 1);
            if (lineTops[mid] <= logicalY)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    private static bool HitTestDepthZeroLine(
        ConsoleLine line,
        float lineY,
        ConsoleScene scene,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        ref HtmlButtonContext? matchedButton,
        ref int matchedSrcMapColor,
        ref string? tooltip)
    {
        IReadOnlyList<ConsoleRenderPart> parts = line.Parts;
        for (int p = parts.Count - 1; p >= 0; p--)
        {
            ConsoleRenderPart part = parts[p];
            if (part.Depth != 0)
            {
                continue;
            }

            if (HitTestSinglePart(
                    part,
                    lineY,
                    originOffsetX: 0f,
                    scene,
                    logicalX,
                    logicalY,
                    graphics,
                    sprites,
                    ref matchedButton,
                    ref matchedSrcMapColor,
                    ref tooltip))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HitTestLineList(
        IReadOnlyList<ConsoleLine> lines,
        float startTopY,
        float originOffsetX,
        ConsoleScene scene,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        ref HtmlButtonContext? matchedButton,
        ref int matchedSrcMapColor,
        ref string? tooltip)
    {
        int count = lines.Count;
        if (count == 0)
        {
            return false;
        }

        Span<float> tops = count <= 128 ? stackalloc float[count] : new float[count];
        float y = startTopY;
        for (int i = 0; i < count; i++)
        {
            tops[i] = y;
            y += Math.Max(1, lines[i].LineHeight);
        }

        return HitTestPrecomputedLineList(
            lines,
            tops,
            originOffsetX,
            scene,
            logicalX,
            logicalY,
            graphics,
            sprites,
            ref matchedButton,
            ref matchedSrcMapColor,
            ref tooltip);
    }

    private static bool HitTestPrecomputedLineList(
        IReadOnlyList<ConsoleLine> lines,
        ReadOnlySpan<float> tops,
        float originOffsetX,
        ConsoleScene scene,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        ref HtmlButtonContext? matchedButton,
        ref int matchedSrcMapColor,
        ref string? tooltip)
    {
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            ConsoleLine line = lines[i];
            for (int p = line.Parts.Count - 1; p >= 0; p--)
            {
                if (HitTestSinglePart(
                        line.Parts[p],
                        tops[i],
                        originOffsetX,
                        scene,
                        logicalX,
                        logicalY,
                        graphics,
                        sprites,
                        ref matchedButton,
                        ref matchedSrcMapColor,
                        ref tooltip))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HitTestSinglePart(
        ConsoleRenderPart part,
        float lineTopY,
        float originOffsetX,
        ConsoleScene scene,
        float logicalX,
        float logicalY,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        ref HtmlButtonContext? matchedButton,
        ref int matchedSrcMapColor,
        ref string? tooltip)
    {
        if (part.Kind == ConsolePartKind.Div && part.Div is not null)
        {
            LogicalRect outer = ComputeDivOuterRect(part.X + originOffsetX, part.Div, lineTopY, scene.Viewport);
            if (!outer.Contains(logicalX, logicalY))
            {
                return false;
            }

            LogicalRect content = ComputeDivContentRect(outer, part.Div);
            if (!content.Contains(logicalX, logicalY))
            {
                return false;
            }

            return HitTestLineList(
                part.Div.Children,
                startTopY: content.Y,
                originOffsetX: content.X,
                scene,
                logicalX,
                logicalY,
                graphics,
                sprites,
                ref matchedButton,
                ref matchedSrcMapColor,
                ref tooltip);
        }

        var bounds = new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height);
        if (!bounds.Contains(logicalX, logicalY))
        {
            return false;
        }

        // Check <img srcm='...'> mapped pixel color
        if (part.Kind == ConsolePartKind.Image &&
            !string.IsNullOrEmpty(part.ImageSrcMap) &&
            sprites is not null &&
            sprites.TryResolveFrame(part.ImageSrcMap, graphics, scene.ElapsedAnimationMs, out SpriteResolvedFrame mapFrame) &&
            bounds.Width > 0f && bounds.Height > 0f)
        {
            float u = (logicalX - bounds.X) / bounds.Width;
            float v = (logicalY - bounds.Y) / bounds.Height;
            if (part.FlipX) u = 1f - u;
            if (part.FlipY) v = 1f - v;

            int localX = Math.Clamp((int)MathF.Floor(u * mapFrame.SourceRect.Width), 0, Math.Max(0, mapFrame.SourceRect.Width - 1));
            int localY = Math.Clamp((int)MathF.Floor(v * mapFrame.SourceRect.Height), 0, Math.Max(0, mapFrame.SourceRect.Height - 1));
            int bx = mapFrame.SourceRect.Left + localX;
            int by = mapFrame.SourceRect.Top + localY;

            if ((uint)bx < (uint)mapFrame.Bitmap.Width && (uint)by < (uint)mapFrame.Bitmap.Height)
            {
                SKColor c = mapFrame.Bitmap.GetPixel(bx, by);
                if (c.Alpha == 255)
                {
                    matchedSrcMapColor = (c.Red << 16) | (c.Green << 8) | c.Blue;
                }
            }
        }

        if (part.Button is not null)
        {
            tooltip ??= part.Button.Title;
            if (part.Button.IsButton && part.Button.GenerationId == scene.ActiveButtonGeneration)
            {
                matchedButton = part.Button;
                return true;
            }
        }

        return matchedSrcMapColor >= 0;
    }
}
