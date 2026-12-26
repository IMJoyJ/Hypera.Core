namespace Hypera.Rendering;

public sealed partial class VirtualConsoleBuffer
{
    // --- SETBGIMAGE / REMOVEBGIMAGE / CLEARBGIMAGE ---

    public void SetBackgroundImage(string spriteName, int depth = 0, float opacity = 1f)
    {
        if (string.IsNullOrWhiteSpace(spriteName))
        {
            return;
        }

        _backgroundImages.Add(new BackgroundImageLayer(spriteName.Trim(), depth, Math.Clamp(opacity, 0f, 1f)));
        _visualMutationVersion++;
    }

    public void RemoveBackgroundImage(string spriteName) => TryRemoveBackgroundImage(spriteName);

    internal bool TryRemoveBackgroundImage(string spriteName)
    {
        if (string.IsNullOrWhiteSpace(spriteName) ||
            _backgroundImages.RemoveAll(bg => bg.SpriteName.Equals(spriteName.Trim(), StringComparison.OrdinalIgnoreCase)) == 0)
        {
            return false;
        }

        _visualMutationVersion++;
        return true;
    }

    public void ClearBackgroundImages()
    {
        if (_backgroundImages.Count > 0)
        {
            _backgroundImages.Clear();
            _visualMutationVersion++;
        }
    }

    // --- CBG Layers & Button Map ---

    public bool CbgSetGraphics(int graphicsId, int x, int y, int zDepth)
    {
        if (zDepth == 0 || (_graphics is not null && !_graphics.IsCreated(graphicsId)))
        {
            return false;
        }

        _cbgLayers.Add(new CbgLayer(zDepth, x, y, GraphicsId: graphicsId));
        _visualMutationVersion++;
        return true;
    }

    public bool CbgSetSprite(string spriteName, int x, int y, int zDepth)
    {
        if (zDepth == 0 || string.IsNullOrEmpty(spriteName) || (_sprites is not null && !_sprites.Exists(spriteName)))
        {
            return false;
        }

        _cbgLayers.Add(new CbgLayer(zDepth, x, y, SpriteName: spriteName));
        _visualMutationVersion++;
        return true;
    }

    public bool CbgSetButtonSprite(
        int buttonValue,
        string normalSprite,
        string hoverSprite,
        int x,
        int y,
        int zDepth,
        string? tooltip = null)
    {
        if (zDepth == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(normalSprite) && _sprites is not null && !_sprites.Exists(normalSprite))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(hoverSprite) && _sprites is not null && !_sprites.Exists(hoverSprite))
        {
            return false;
        }

        _cbgLayers.Add(new CbgLayer(
            Depth: zDepth,
            X: x,
            Y: y,
            SpriteName: normalSprite,
            HoverSpriteName: hoverSprite,
            IsButton: true,
            ButtonValue: buttonValue,
            Tooltip: tooltip));
        _visualMutationVersion++;
        return true;
    }

    public bool CbgSetButtonMap(int graphicsId)
    {
        if (_graphics is not null && !_graphics.IsCreated(graphicsId))
        {
            return false;
        }

        _cbgButtonMapGraphicsId = graphicsId;
        _visualMutationVersion++;
        return true;
    }

    public void CbgRemoveButtonMap()
    {
        _cbgButtonMapGraphicsId = null;
        _visualMutationVersion++;
    }

    public void CbgRemoveRange(int zMin, int zMax)
    {
        int lo = Math.Min(zMin, zMax);
        int hi = Math.Max(zMin, zMax);
        if (_cbgLayers.RemoveAll(c => c.Depth >= lo && c.Depth <= hi) > 0)
        {
            _visualMutationVersion++;
        }
    }

    public void CbgClearButtons()
    {
        _cbgLayers.RemoveAll(c => c.IsButton);
        _cbgButtonMapGraphicsId = null;
        _visualMutationVersion++;
    }

    public void CbgClear()
    {
        _cbgLayers.Clear();
        _cbgButtonMapGraphicsId = null;
        _visualMutationVersion++;
    }

    // --- HTML_PRINT_ISLAND / HTML_PRINT_ISLAND_CLEAR ---

    public void HtmlPrintIsland(string html, int depth = 0)
    {
        HtmlParseStyle style = BuildCurrentParseStyle(applyTextEffects: true);
        IReadOnlyList<ConsoleLine> lines = HtmlPrintEngine.ParseToLines(
            html ?? string.Empty,
            logicalLineId: -1,
            maxWidth: Viewport.LogicalWidth,
            buttonGeneration: _buttonGeneration,
            style,
            _measurer,
            _sprites,
            noWrapOverride: false);
        _islandLayers.Add(new HtmlIslandLayer(depth, lines));
        _visualMutationVersion++;
    }

    public void HtmlPrintIslandClear()
    {
        if (_islandLayers.Count > 0)
        {
            _islandLayers.Clear();
            _visualMutationVersion++;
        }
    }

    internal const int MaxTopOverscanLines = 64;

    internal int GetBaseMaxVisibleLines()
    {
        int effLineH = _measurer.GetEffectiveLineHeight(
            CurrentFontFamily,
            Viewport.FontSize,
            Viewport.LineHeight,
            SamplingMode);
        return Math.Max(1, (Viewport.LogicalHeight / effLineH) + 2);
    }

    /// <summary>
    /// Captures the current visible console scene for rendering and pixel hit-testing.
    /// </summary>
    public ConsoleScene CaptureScene(
        int? hoveredCbgButtonValue = null,
        HtmlButtonContext? hoveredButton = null,
        long elapsedAnimationMs = 0,
        bool includeDynamicAssetVersions = false)
    {
        int maxVisible = GetBaseMaxVisibleLines();

        ConsoleLineRingBuffer allLines = _physicalLines;
        IReadOnlyList<ConsoleLine> pendingLines = GetOrBuildPendingLines();

        int physicalCount = allLines.Count;
        int totalCount = physicalCount + pendingLines.Count;
        int endExclusive = Math.Clamp(totalCount - _scrollOffsetLines, 0, totalCount);
        int start = Math.Max(0, endExclusive - maxVisible);

        // Include scrolled-off lines above the viewport ONLY when they contain tall/positive-ypos
        // images, shapes, or relative divs whose rendered pixels still extend downward into [0, LogicalHeight).
        if (start > 0 && endExclusive > start)
        {
            float baseVisibleHeight = 0f;
            for (int i = start; i < endExclusive; i++)
            {
                ConsoleLine ln = i < physicalCount ? allLines[i] : pendingLines[i - physicalCount];
                baseVisibleHeight += Math.Max(1, ln.LineHeight);
            }

            int minProbe = Math.Max(0, start - MaxTopOverscanLines);
            float probeTopY = Viewport.LogicalHeight - baseVisibleHeight;
            int extendedStart = start;

            for (int probe = start - 1; probe >= minProbe; probe--)
            {
                ConsoleLine ln = probe < physicalCount ? allLines[probe] : pendingLines[probe - physicalCount];
                probeTopY -= Math.Max(1, ln.LineHeight);

                bool reachesIntoViewport = false;
                for (int p = 0; p < ln.Parts.Count; p++)
                {
                    ConsoleRenderPart part = ln.Parts[p];
                    if (!part.IsEscapedFromLine(ln.LineHeight))
                    {
                        continue;
                    }

                    if (part.Kind == ConsolePartKind.Div && part.Div is not null)
                    {
                        if (part.Div.DisplayMode == DivDisplayMode.Relative &&
                            probeTopY + part.Div.YPos + part.Div.Height > 0f)
                        {
                            reachesIntoViewport = true;
                            break;
                        }
                    }
                    else if (probeTopY + part.YOffset + part.Height > 0f)
                    {
                        reachesIntoViewport = true;
                        break;
                    }
                }

                if (reachesIntoViewport)
                {
                    extendedStart = probe;
                }
            }

            start = extendedStart;
        }

        var visible = new List<ConsoleLine>(endExclusive - start);
        for (int i = start; i < endExclusive; i++)
        {
            visible.Add(i < physicalCount ? allLines[i] : pendingLines[i - physicalCount]);
        }

        IReadOnlyDictionary<string, long>? dynamicAssetVersions = includeDynamicAssetVersions
            ? DynamicAssetVersionCollector.Collect(
                _backgroundImages,
                _cbgLayers,
                visible,
                _islandLayers,
                _graphics,
                _sprites)
            : null;

        return new ConsoleScene(
            Viewport: Viewport,
            BackgroundColorRgba: CurrentBackColorRgba,
            BackgroundImages: [.. _backgroundImages],
            CbgLayers: [.. _cbgLayers],
            CbgButtonMapGraphicsId: _cbgButtonMapGraphicsId,
            VisibleLines: visible,
            IslandLayers: [.. _islandLayers],
            Tooltip: _tooltip,
            ActiveButtonGeneration: _buttonGeneration,
            HoveredCbgButtonValue: hoveredCbgButtonValue,
            HoveredButton: hoveredButton,
            ElapsedAnimationMs: elapsedAnimationMs,
            DefaultFontFamily: DefaultFontFamily,
            DynamicAssetVersions: dynamicAssetVersions,
            DefaultForeColorRgba: DefaultForeColorRgba,
            Overlay: _overlay);
    }
}
