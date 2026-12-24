using Hypera.VirtualFs;
using SkiaSharp;

namespace Hypera.Rendering;

public readonly record struct DecodedImageFrame(SKBitmap Bitmap, int DurationMs);

/// <summary>
/// Cross-platform SkiaSharp + HarfBuzz frame compositor operating in the authoritative <see cref="LogicalViewport"/>.
/// Supports both crisp nearest-neighbor pixel-grid rendering (for FC/NES tile-fonts in font/*.ttf and pixel art)
/// and anti-aliased vector typography, static/animated WebP/PNG/BMP decoding via <see cref="SKCodec"/>,
/// and full Emuera Z-order scene compositing (bgColor -> SETBGIMAGE -> interleaved CBG/flow/escaped parts ->
/// HTML_PRINT_ISLAND -> Tooltip).
/// </summary>
public sealed class SkiaFrameCompositor : IDisposable
{
    private readonly FontRegistry _fontRegistry;
    private readonly GlyphMeasurer _glyphMeasurer;
    private readonly ScreenFilterPipeline _filterPipeline = new();
    private readonly bool _ownsTypography;
    private bool _disposed;

    public SkiaFrameCompositor()
    {
        _fontRegistry = new FontRegistry();
        _glyphMeasurer = new GlyphMeasurer(_fontRegistry);
        _ownsTypography = true;
    }

    public SkiaFrameCompositor(FontRegistry fontRegistry, GlyphMeasurer glyphMeasurer)
    {
        ArgumentNullException.ThrowIfNull(fontRegistry);
        ArgumentNullException.ThrowIfNull(glyphMeasurer);
        _fontRegistry = fontRegistry;
        _glyphMeasurer = glyphMeasurer;
        _ownsTypography = false;
    }

    public static SKSamplingOptions CrispSampling { get; } = new(SKFilterMode.Nearest, SKMipmapMode.None);
    public static SKSamplingOptions SmoothSampling { get; } = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKSamplingOptions SmoothNoMipmapSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    public FontRegistry Fonts => _fontRegistry;
    public GlyphMeasurer Measurer => _glyphMeasurer;

    /// <summary>
    /// Active SkSL screen post-processing filter configuration (defaults to <see cref="ScreenFilterPreset.None"/>).
    /// </summary>
    public ScreenFilterOptions ScreenFilter
    {
        get => _filterPipeline.Options;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _filterPipeline.Options = value;
        }
    }

    /// <summary>Last SkSL compilation error (if any) when configuring <see cref="ScreenFilter"/>.</summary>
    public string? ScreenFilterCompileError => _filterPipeline.LastCompileError;

    /// <summary>True when a valid SkSL post-processing filter is active.</summary>
    public bool IsScreenFilterActive => _filterPipeline.IsEffectReady;

    public void RegisterCustomFontsFromVfs(IVirtualFileSystem vfs, string fontDirectory = "font")
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _fontRegistry.RegisterFromVfs(vfs, fontDirectory);
    }

    public SKTypeface ResolveTypeface(string? familyName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _fontRegistry.ResolveTypeface(familyName);
    }

    /// <summary>
    /// Decodes static or multi-frame animated images (including WebP, PNG, BMP, GIF) using <see cref="SKCodec"/>
    /// with full frame blending/disposal reconstruction.
    /// </summary>
    public static IReadOnlyList<DecodedImageFrame> DecodeFrames(Stream imageStream) =>
        ImageCodecDecoder.DecodeFrames(imageStream);

    /// <summary>
    /// Renders a lightweight <see cref="DisplaySnapshot"/> (used by thin desktop hosts and CLI headless dumps).
    /// Draws a black frame when the measurer is disposed, as that of an ended engine is.
    /// </summary>
    public void RenderSnapshot(SKCanvas canvas, int screenWidth, int screenHeight, DisplaySnapshot snapshot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(snapshot);

        canvas.Clear(SKColors.Black);
        LetterboxRect box = ViewportTransform.ComputeLetterbox(
            snapshot.Viewport.LogicalWidth,
            snapshot.Viewport.LogicalHeight,
            screenWidth,
            screenHeight);

        if (box.Scale <= 0f)
        {
            return;
        }

        if (!_glyphMeasurer.TryBeginFrame())
        {
            return;
        }

        try
        {
            _filterPipeline.RenderWithFilter(
                canvas,
                box,
                snapshot.Viewport.LogicalWidth,
                snapshot.Viewport.LogicalHeight,
                elapsedAnimationMs: 0L,
                drawLogicalScene: target => RenderSnapshotLogicalContent(target, snapshot));
        }
        finally
        {
            _glyphMeasurer.EndFrame();
        }
    }

    private void RenderSnapshotLogicalContent(SKCanvas canvas, DisplaySnapshot snapshot)
    {
        using var bgPaint = new SKPaint { Color = RenderingColor.FromRgba(snapshot.BackgroundColorRgba), Style = SKPaintStyle.Fill };
        canvas.DrawRect(0, 0, snapshot.Viewport.LogicalWidth, snapshot.Viewport.LogicalHeight, bgPaint);

        foreach (DisplayOperation op in snapshot.Operations)
        {
            if (op.Kind is DisplayOperationKind.PrintTextSpan or DisplayOperationKind.PrintButtonSpan &&
                !string.IsNullOrEmpty(op.Text))
            {
                _glyphMeasurer.DrawText(
                    canvas,
                    op.Text,
                    op.Bounds.X,
                    op.Bounds.Y,
                    op.FontSize,
                    op.FontFamily,
                    FontStyleFlags.Regular,
                    RenderingColor.FromRgba(op.ColorRgba),
                    op.SamplingMode,
                    RenderingColor.FromRgba(op.OutlineColorRgba),
                    op.OutlineWidth);
            }
            else if (op.Kind == DisplayOperationKind.DrawShape)
            {
                using var shapePaint = new SKPaint
                {
                    Color = RenderingColor.FromRgba(op.ColorRgba),
                    Style = SKPaintStyle.Fill,
                };
                canvas.DrawRect(op.Bounds.X, op.Bounds.Y, op.Bounds.Width, op.Bounds.Height, shapePaint);
            }
        }
    }

    /// <summary>
    /// Renders a complete <see cref="ConsoleScene"/> in exact Emuera Z-order:
    /// 1) bgColor -> 2) SETBGIMAGE (depth desc) -> 3) Z-depth desc interleaved CBG layers (bottom-left origin)
    ///    + depth==0 flow lines + escaped cross-line img/shape/div -> 4) HTML_PRINT_ISLAND -> 5) Tooltip.
    /// </summary>
    public void RenderScene(
        SKCanvas canvas,
        int screenWidth,
        int screenHeight,
        ConsoleScene scene,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(scene);

        canvas.Clear(SKColors.Black);
        LetterboxRect box = ViewportTransform.ComputeLetterbox(
            scene.Viewport.LogicalWidth,
            scene.Viewport.LogicalHeight,
            screenWidth,
            screenHeight);

        if (box.Scale <= 0f)
        {
            return;
        }

        // The engine disposes its measurer before its surfaces and sprites, which this frame reads.
        if (!_glyphMeasurer.TryBeginFrame())
        {
            return;
        }

        try
        {
            _filterPipeline.RenderWithFilter(
                canvas,
                box,
                scene.Viewport.LogicalWidth,
                scene.Viewport.LogicalHeight,
                scene.ElapsedAnimationMs,
                drawLogicalScene: target => RenderSceneLogicalContent(target, scene, graphics, sprites));
        }
        finally
        {
            _glyphMeasurer.EndFrame();
        }
    }

    private void RenderSceneLogicalContent(
        SKCanvas canvas,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        // 1. Background solid color (skip redundant full-viewport fill when already cleared to opaque black)
        if (scene.BackgroundColorRgba != 0x000000FFu)
        {
            using var bgPaint = new SKPaint { Color = RenderingColor.FromRgba(scene.BackgroundColorRgba), Style = SKPaintStyle.Fill };
            canvas.DrawRect(0, 0, scene.Viewport.LogicalWidth, scene.Viewport.LogicalHeight, bgPaint);
        }

        // 2. SETBGIMAGE (depth descending: larger depth painted first / behind)
        if (scene.BackgroundImages.Count > 0 && sprites is not null)
        {
            foreach (BackgroundImageLayer bg in scene.BackgroundImages.OrderByDescending(b => b.Depth))
            {
                if (sprites.TryResolveFrame(bg.SpriteName, graphics, scene.ElapsedAnimationMs, out SpriteResolvedFrame frame))
                {
                    float opacity = bg.Opacity * (bg.TransformOpacity / 255f);
                    using var paint = new SKPaint
                    {
                        Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255)),
                    };
                    var src = new SKRect(frame.SourceRect.Left, frame.SourceRect.Top, frame.SourceRect.Right, frame.SourceRect.Bottom);
                    var dst = new SKRect(0, 0, scene.Viewport.LogicalWidth, scene.Viewport.LogicalHeight);
                    bool moved = bg.OffsetX != 0 || bg.OffsetY != 0 || bg.ScalePercent != 100 || bg.RotationDegrees != 0;
                    if (moved)
                    {
                        float centerX = scene.Viewport.LogicalWidth * 0.5f;
                        float centerY = scene.Viewport.LogicalHeight * 0.5f;
                        canvas.Save();
                        canvas.Translate(centerX + bg.OffsetX, centerY + bg.OffsetY);
                        canvas.RotateDegrees(bg.RotationDegrees % 360);
                        canvas.Scale(bg.ScalePercent / 100f);
                        canvas.Translate(-centerX, -centerY);
                    }

                    DrawBitmapZeroCopy(canvas, frame.Bitmap, src, dst, SmoothNoMipmapSampling, paint);
                    if (moved)
                    {
                        canvas.Restore();
                    }
                }
            }
        }

        // 3. Interleaved Z-depth descending: CBG + depth==0 flow lines + escaped parts (img/shape/div)
        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);

        var cbgByDepth = new Dictionary<int, List<CbgLayer>>();
        var layeredPartsByDepth = new Dictionary<int, List<(ConsoleRenderPart Part, float LineTopY)>>();
        var depths = new HashSet<int> { 0 };

        foreach (CbgLayer cbg in scene.CbgLayers)
        {
            depths.Add(cbg.Depth);
            if (!cbgByDepth.TryGetValue(cbg.Depth, out List<CbgLayer>? list))
            {
                list = [];
                cbgByDepth[cbg.Depth] = list;
            }

            list.Add(cbg);
        }

        for (int i = 0; i < scene.VisibleLines.Count; i++)
        {
            ConsoleLine line = scene.VisibleLines[i];
            for (int p = 0; p < line.Parts.Count; p++)
            {
                ConsoleRenderPart part = line.Parts[p];
                if (part.Depth != 0)
                {
                    depths.Add(part.Depth);
                    if (!layeredPartsByDepth.TryGetValue(part.Depth, out List<(ConsoleRenderPart, float)>? list))
                    {
                        list = [];
                        layeredPartsByDepth[part.Depth] = list;
                    }

                    list.Add((part, lineTops[i]));
                }
            }
        }

        var batch = new PaintBatch(this, canvas, scene, graphics, sprites);
        List<int> sortedDepths = [.. depths];
        sortedDepths.Sort((a, b) => b.CompareTo(a)); // Descending: high depth = back, negative depth = front

        foreach (int depth in sortedDepths)
        {
            // 3a. CBG layers at this depth (bottom-left origin)
            if (cbgByDepth.TryGetValue(depth, out List<CbgLayer>? cbgList))
            {
                foreach (CbgLayer cbg in cbgList)
                {
                    DrawCbgLayer(canvas, cbg, scene, graphics, sprites);
                }
            }

            // 3b. depth == 0 flow lines in Emuera top-to-bottom painter's order.
            // Every depth == 0 part (including cross-line <img>/<shape>/<div>) draws with its own line
            // so earlier lines with positive ypos (e.g. room backgrounds) paint BEHIND later lines' text/bars,
            // while later lines with negative ypos paint ON TOP OF earlier lines.
            if (depth == 0)
            {
                float viewportHeight = scene.Viewport.LogicalHeight;
                for (int i = 0; i < scene.VisibleLines.Count; i++)
                {
                    ConsoleLine line = scene.VisibleLines[i];
                    float lineY = lineTops[i];
                    bool lineOutsideViewport = lineY + line.LineHeight <= 0f || lineY >= viewportHeight;
                    for (int p = 0; p < line.Parts.Count; p++)
                    {
                        ConsoleRenderPart part = line.Parts[p];
                        if (part.Depth != 0)
                        {
                            continue;
                        }

                        if (lineOutsideViewport && !part.IsEscapedFromLine(line.LineHeight))
                        {
                            continue;
                        }

                        batch.Add(part, lineY, originOffsetX: 0f);
                    }
                }

                batch.Flush();
            }

            // 3c. Explicit non-zero depth parts (depth > 0 behind flow lines, depth < 0 in front of flow lines)
            if (depth != 0 &&
                layeredPartsByDepth.TryGetValue(depth, out List<(ConsoleRenderPart Part, float LineTopY)>? layeredList))
            {
                foreach (var (part, lineY) in layeredList)
                {
                    batch.Add(part, lineY, originOffsetX: 0f);
                }

                batch.Flush();
            }
        }

        // 4. HTML_PRINT_ISLAND layers (rendered above flow lines & CBG, sorted by depth descending)
        if (scene.IslandLayers.Count > 0)
        {
            foreach (HtmlIslandLayer island in scene.IslandLayers.OrderByDescending(l => l.Depth))
            {
                float y = 0f;
                foreach (ConsoleLine line in island.Lines)
                {
                    foreach (ConsoleRenderPart part in line.Parts)
                    {
                        batch.Add(part, y, originOffsetX: 0f);
                    }

                    y += Math.Max(1, line.LineHeight);
                }

                batch.Flush();
            }
        }

        // 5. HPR_OVERLAY mask: covers the game's picture, not the tooltip
        if (scene.Overlay is { } overlay)
        {
            uint rgba = overlay.Evaluate(scene.ElapsedAnimationMs);
            if ((rgba & 0xFFu) != 0)
            {
                using var overlayPaint = new SKPaint { Color = RenderingColor.FromRgba(rgba), Style = SKPaintStyle.Fill };
                canvas.DrawRect(0, 0, scene.Viewport.LogicalWidth, scene.Viewport.LogicalHeight, overlayPaint);
            }
        }

        // 6. Tooltip (always on top)
        if (!string.IsNullOrEmpty(scene.Tooltip.ActiveText))
        {
            DrawTooltip(canvas, scene.Tooltip, scene.Viewport, scene.DefaultFontFamily);
        }
    }

    private void DrawCbgLayer(
        SKCanvas canvas,
        CbgLayer cbg,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        if (cbg.GraphicsId.HasValue &&
            graphics is not null &&
            graphics.TryGetSurface(cbg.GraphicsId.Value, out GraphicsSurface surface))
        {
            float drawX = cbg.X;
            float drawY = cbg.Y + scene.Viewport.LogicalHeight - surface.Height;
            var srcRect = new SKRect(0, 0, surface.Width, surface.Height);
            var dstRect = new SKRect(drawX, drawY, drawX + surface.Width, drawY + surface.Height);
            DrawBitmapZeroCopy(canvas, surface.Bitmap, srcRect, dstRect, CrispSampling);
            return;
        }

        if (sprites is null)
        {
            return;
        }

        bool isHovered = cbg.IsButton &&
                         scene.HoveredCbgButtonValue.HasValue &&
                         cbg.ButtonValue == scene.HoveredCbgButtonValue.Value &&
                         !string.IsNullOrEmpty(cbg.HoverSpriteName);

        string? spriteName = isHovered ? cbg.HoverSpriteName : cbg.SpriteName;
        if (string.IsNullOrEmpty(spriteName) ||
            !sprites.TryResolveFrame(spriteName, graphics, scene.ElapsedAnimationMs, out SpriteResolvedFrame frame))
        {
            return;
        }

        float x = cbg.X + frame.PosX;
        float y = cbg.Y + frame.PosY + scene.Viewport.LogicalHeight - frame.LogicalHeight;
        var src = new SKRect(frame.SourceRect.Left, frame.SourceRect.Top, frame.SourceRect.Right, frame.SourceRect.Bottom);
        var dst = new SKRect(x, y, x + frame.LogicalWidth, y + frame.LogicalHeight);
        DrawBitmapZeroCopy(canvas, frame.Bitmap, src, dst, CrispSampling);
    }

    private void DrawPart(
        SKCanvas canvas,
        ConsoleRenderPart part,
        float lineTopY,
        float originOffsetX,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        bool isHoveredButton = part.Button is not null &&
                               scene.HoveredButton is not null &&
                               ReferenceEquals(part.Button, scene.HoveredButton);

        switch (part.Kind)
        {
            case ConsolePartKind.Text:
                if (!string.IsNullOrEmpty(part.Text))
                {
                    DrawTextBackground(canvas, part, lineTopY, originOffsetX, isHoveredButton);
                    DrawTextGlyphs(canvas, part, lineTopY, originOffsetX, isHoveredButton, part.OutlineWidth);
                }

                break;

            case ConsolePartKind.RectShape:
                if (part.Width > 0f && part.Height > 0f)
                {
                    uint rgba = isHoveredButton ? part.FocusColorRgba : part.ColorRgba;
                    using var paint = new SKPaint
                    {
                        Color = RenderingColor.FromRgba(rgba),
                        Style = SKPaintStyle.Fill,
                        IsAntialias = false,
                    };
                    canvas.DrawRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height, paint);
                }

                break;

            case ConsolePartKind.Image:
                DrawImagePart(canvas, part, lineTopY, originOffsetX, isHoveredButton, scene, graphics, sprites);
                break;

            case ConsolePartKind.Div:
                if (part.Div is not null)
                {
                    DrawDivPart(canvas, part, part.Div, lineTopY, originOffsetX, scene, graphics, sprites);
                }

                break;
        }
    }

    private static void DrawTextBackground(
        SKCanvas canvas,
        ConsoleRenderPart part,
        float lineTopY,
        float originOffsetX,
        bool isHoveredButton)
    {
        if ((part.BackgroundRgba & 0xFFu) != 0 && part.Width > 0f && part.Height > 0f)
        {
            using var textBgPaint = new SKPaint
            {
                Color = RenderingColor.FromRgba(part.BackgroundRgba),
                Style = SKPaintStyle.Fill,
                IsAntialias = false,
            };
            canvas.DrawRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height, textBgPaint);
        }

        if (isHoveredButton &&
            part.ColorRgba == part.FocusColorRgba &&
            part.Width > 0f &&
            part.Height > 0f &&
            !string.IsNullOrWhiteSpace(part.Text))
        {
            using var focusBgPaint = new SKPaint
            {
                Color = new SKColor(128, 128, 128, 104),
                Style = SKPaintStyle.Fill,
                IsAntialias = false,
            };
            canvas.DrawRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height, focusBgPaint);
        }
    }

    private void DrawTextGlyphs(
        SKCanvas canvas,
        ConsoleRenderPart part,
        float lineTopY,
        float originOffsetX,
        bool isHoveredButton,
        float outlineWidth,
        bool fill = true)
    {
        _glyphMeasurer.DrawText(
            canvas,
            part.Text!,
            originOffsetX + part.X,
            lineTopY + part.YOffset,
            part.FontSize,
            part.FontFamily,
            part.FontStyle,
            RenderingColor.FromRgba(isHoveredButton ? part.FocusColorRgba : part.ColorRgba),
            part.SamplingMode,
            RenderingColor.FromRgba(part.OutlineColorRgba),
            outlineWidth,
            fill);
    }

    /// <summary>
    /// Paints the parts of one layer in the order they are added. An outline or a text background reaches
    /// over neighbouring text, so while one is pending the letters are held back until the backgrounds and
    /// outlines of the later text are painted. A picture, shape or box keeps its place in the order: the
    /// backgrounds and outlines collected before it are painted first, and if it touches collected text the
    /// letters are painted before it too.
    /// </summary>
    private sealed class PaintBatch(
        SkiaFrameCompositor owner,
        SKCanvas canvas,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        private readonly List<(ConsoleRenderPart Part, float LineTopY, float OriginX)> _text = [];
        private bool _decorated;
        private int _underlaid;

        public void Add(ConsoleRenderPart part, float lineTopY, float originOffsetX)
        {
            if (part.Kind == ConsolePartKind.Text)
            {
                if (!string.IsNullOrEmpty(part.Text))
                {
                    _text.Add((part, lineTopY, originOffsetX));
                    _decorated |= part.OutlineWidth > 0 || (part.BackgroundRgba & 0xFFu) != 0;
                }

                return;
            }

            if (_text.Count > 0 && part.Kind != ConsolePartKind.SpaceShape)
            {
                if (!_decorated || Touches(part, lineTopY, originOffsetX))
                {
                    Flush();
                }
                else
                {
                    PaintUnderlay();
                }
            }

            owner.DrawPart(canvas, part, lineTopY, originOffsetX, scene, graphics, sprites);
        }

        public void Flush()
        {
            if (!_decorated)
            {
                foreach (var (part, lineTopY, originX) in _text)
                {
                    owner.DrawPart(canvas, part, lineTopY, originX, scene, graphics, sprites);
                }
            }
            else
            {
                PaintUnderlay();
                foreach (var (part, lineTopY, originX) in _text)
                {
                    owner.DrawTextGlyphs(canvas, part, lineTopY, originX, IsHovered(part), outlineWidth: 0f);
                }
            }

            _text.Clear();
            _decorated = false;
            _underlaid = 0;
        }

        // Backgrounds, then outlines, of the text that does not have them yet.
        private void PaintUnderlay()
        {
            for (int i = _underlaid; i < _text.Count; i++)
            {
                var (part, lineTopY, originX) = _text[i];
                DrawTextBackground(canvas, part, lineTopY, originX, IsHovered(part));
            }

            for (int i = _underlaid; i < _text.Count; i++)
            {
                var (part, lineTopY, originX) = _text[i];
                if (part.OutlineWidth > 0)
                {
                    owner.DrawTextGlyphs(canvas, part, lineTopY, originX, IsHovered(part), part.OutlineWidth, fill: false);
                }
            }

            _underlaid = _text.Count;
        }

        private bool IsHovered(ConsoleRenderPart part) =>
            part.Button is not null && ReferenceEquals(part.Button, scene.HoveredButton);

        private bool Touches(ConsoleRenderPart part, float lineTopY, float originOffsetX)
        {
            LogicalRect area = part.Kind == ConsolePartKind.Div && part.Div is not null
                ? ConsoleHitTester.ComputeDivOuterRect(part with { X = part.X + originOffsetX }, part.Div, lineTopY, scene.Viewport)
                : new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height);

            foreach (var (text, textTopY, textOriginX) in _text)
            {
                float x = textOriginX + text.X;
                float y = textTopY + text.YOffset;
                if (area.X < x + text.Width && x < area.Right && area.Y < y + text.Height && y < area.Bottom)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void DrawImagePart(
        SKCanvas canvas,
        ConsoleRenderPart part,
        float lineTopY,
        float originOffsetX,
        bool isHoveredButton,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        if (sprites is null || part.Width <= 0f || part.Height <= 0f)
        {
            return;
        }

        string? key = isHoveredButton && !string.IsNullOrEmpty(part.ImageSrcHover)
            ? part.ImageSrcHover
            : part.ImageSrc;
        if (string.IsNullOrEmpty(key) ||
            !sprites.TryResolveFrame(key, graphics, scene.ElapsedAnimationMs, out SpriteResolvedFrame frame))
        {
            return;
        }

        float x = originOffsetX + part.X;
        float y = lineTopY + part.YOffset;
        var src = new SKRect(frame.SourceRect.Left, frame.SourceRect.Top, frame.SourceRect.Right, frame.SourceRect.Bottom);
        var dst = new SKRect(x, y, x + part.Width, y + part.Height);
        SKSamplingOptions sampling = part.SamplingMode == PixelSamplingMode.CrispNearestNeighbor
            ? CrispSampling
            : SmoothNoMipmapSampling;

        if (part.FlipX || part.FlipY)
        {
            canvas.Save();
            canvas.Translate(x + (part.Width * 0.5f), y + (part.Height * 0.5f));
            canvas.Scale(part.FlipX ? -1f : 1f, part.FlipY ? -1f : 1f);
            canvas.Translate(-(x + (part.Width * 0.5f)), -(y + (part.Height * 0.5f)));
            DrawBitmapZeroCopy(canvas, frame.Bitmap, src, dst, sampling);
            canvas.Restore();
        }
        else
        {
            DrawBitmapZeroCopy(canvas, frame.Bitmap, src, dst, sampling);
        }
    }

    private static void DrawBitmapZeroCopy(
        SKCanvas canvas,
        SKBitmap bitmap,
        SKRect src,
        SKRect dst,
        SKSamplingOptions sampling,
        SKPaint? paint = null)
    {
        // Wrap the live SKBitmap raster memory directly without copying pixels or rebuilding ephemeral CPU mipmaps.
        SKPixmap? pixmap = bitmap.PeekPixels();
        if (pixmap is not null && pixmap.GetPixels() != IntPtr.Zero)
        {
            using SKImage wrapped = SKImage.FromPixels(pixmap.Info, pixmap.GetPixels(), pixmap.RowBytes);
            if (wrapped is not null)
            {
                canvas.DrawImage(wrapped, src, dst, sampling, paint);
                return;
            }
        }

        using SKImage fallback = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(fallback, src, dst, sampling, paint);
    }

    private void DrawDivPart(
        SKCanvas canvas,
        ConsoleRenderPart part,
        DivBoxStyle div,
        float lineTopY,
        float originOffsetX,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(
            part with { X = part.X + originOffsetX },
            div,
            lineTopY,
            scene.Viewport);

        if (outer.Width <= 0f || outer.Height <= 0f)
        {
            return;
        }

        var skRect = new SKRect(outer.X, outer.Y, outer.Right, outer.Bottom);
        bool hasRadius = !div.Radius.IsZero;
        using var rrect = BuildDivRoundRect(skRect, div.Radius);

        canvas.Save();
        if (hasRadius)
        {
            canvas.ClipRoundRect(rrect, SKClipOperation.Intersect, antialias: true);
        }
        else
        {
            canvas.ClipRect(skRect);
        }

        // Background fill
        if (div.BackgroundColorRgba.HasValue && (div.BackgroundColorRgba.Value & 0xFFu) > 0)
        {
            using var bgPaint = new SKPaint
            {
                Color = RenderingColor.FromRgba(div.BackgroundColorRgba.Value),
                Style = SKPaintStyle.Fill,
                IsAntialias = hasRadius,
            };
            if (hasRadius)
            {
                canvas.DrawRoundRect(rrect, bgPaint);
            }
            else
            {
                canvas.DrawRect(skRect, bgPaint);
            }
        }

        // 4-side borders (when bcolor/bdcolor is omitted, fall back to scene.DefaultForeColorRgba matching Emuera BoxBorder)
        if (!div.Border.IsZero)
        {
            BoxBorderColors effectiveColors = div.ResolveBorderColors(scene.DefaultForeColorRgba);
            DrawDivBorders(canvas, rrect, div.Border, effectiveColors, antialias: hasRadius);
        }

        // Children clipped to inner content box (preserving inner corner radii when present)
        LogicalRect content = ConsoleHitTester.ComputeDivContentRect(outer, div);
        if (content.Width > 0f && content.Height > 0f && div.Children.Count > 0)
        {
            canvas.Save();
            var contentSkRect = new SKRect(content.X, content.Y, content.Right, content.Bottom);
            if (hasRadius)
            {
                var totalInset = new BoxEdges(
                    Top: MathF.Max(0f, div.Border.Top) + MathF.Max(0f, div.Padding.Top),
                    Right: MathF.Max(0f, div.Border.Right) + MathF.Max(0f, div.Padding.Right),
                    Bottom: MathF.Max(0f, div.Border.Bottom) + MathF.Max(0f, div.Padding.Bottom),
                    Left: MathF.Max(0f, div.Border.Left) + MathF.Max(0f, div.Padding.Left));
                using SKRoundRect contentRRect = BuildInsetRoundRect(rrect, contentSkRect, totalInset);
                if (HasNonZeroRadii(contentRRect))
                {
                    canvas.ClipRoundRect(contentRRect, SKClipOperation.Intersect, antialias: true);
                }
                else
                {
                    canvas.ClipRect(contentSkRect);
                }
            }
            else
            {
                canvas.ClipRect(contentSkRect);
            }

            float childY = content.Y;
            var batch = new PaintBatch(this, canvas, scene, graphics, sprites);
            foreach (ConsoleLine childLine in div.Children)
            {
                foreach (ConsoleRenderPart childPart in childLine.Parts)
                {
                    batch.Add(childPart, childY, content.X);
                }

                childY += Math.Max(1, childLine.LineHeight);
            }

            batch.Flush();

            canvas.Restore();
        }

        canvas.Restore();
    }

    private static SKRoundRect BuildDivRoundRect(SKRect rect, BoxEdges radius)
    {
        var rrect = new SKRoundRect();
        float tl = MathF.Max(0f, radius.Top);
        float tr = MathF.Max(0f, radius.Right);
        float br = MathF.Max(0f, radius.Bottom);
        float bl = MathF.Max(0f, radius.Left);
        SKPoint[] radii =
        [
            new(tl, tl),
            new(tr, tr),
            new(br, br),
            new(bl, bl),
        ];
        rrect.SetRectRadii(rect, radii);
        return rrect;
    }

    private static SKRoundRect BuildInsetRoundRect(SKRoundRect outer, SKRect innerRect, BoxEdges inset)
    {
        SKPoint oTL = outer.GetRadii(SKRoundRectCorner.UpperLeft);
        SKPoint oTR = outer.GetRadii(SKRoundRectCorner.UpperRight);
        SKPoint oBR = outer.GetRadii(SKRoundRectCorner.LowerRight);
        SKPoint oBL = outer.GetRadii(SKRoundRectCorner.LowerLeft);

        var inner = new SKRoundRect();
        SKPoint[] radii =
        [
            new(MathF.Max(0f, oTL.X - inset.Left), MathF.Max(0f, oTL.Y - inset.Top)),
            new(MathF.Max(0f, oTR.X - inset.Right), MathF.Max(0f, oTR.Y - inset.Top)),
            new(MathF.Max(0f, oBR.X - inset.Right), MathF.Max(0f, oBR.Y - inset.Bottom)),
            new(MathF.Max(0f, oBL.X - inset.Left), MathF.Max(0f, oBL.Y - inset.Bottom)),
        ];
        inner.SetRectRadii(innerRect, radii);
        return inner;
    }

    private static bool HasNonZeroRadii(SKRoundRect rrect)
    {
        SKPoint tl = rrect.GetRadii(SKRoundRectCorner.UpperLeft);
        SKPoint tr = rrect.GetRadii(SKRoundRectCorner.UpperRight);
        SKPoint br = rrect.GetRadii(SKRoundRectCorner.LowerRight);
        SKPoint bl = rrect.GetRadii(SKRoundRectCorner.LowerLeft);
        return tl.X > 0f || tl.Y > 0f ||
               tr.X > 0f || tr.Y > 0f ||
               br.X > 0f || br.Y > 0f ||
               bl.X > 0f || bl.Y > 0f;
    }

    private static void DrawDivBorders(
        SKCanvas canvas,
        SKRoundRect outerRRect,
        BoxEdges border,
        BoxBorderColors colors,
        bool antialias)
    {
        SKRect rect = outerRRect.Rect;
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        float bt = MathF.Max(0f, border.Top);
        float br = MathF.Max(0f, border.Right);
        float bb = MathF.Max(0f, border.Bottom);
        float bl = MathF.Max(0f, border.Left);

        // Proportionally clamp over-thick opposing borders so the inner ring never inverts.
        float horiz = bl + br;
        if (horiz > rect.Width && horiz > 0f)
        {
            float scale = rect.Width / horiz;
            bl *= scale;
            br *= scale;
        }

        float vert = bt + bb;
        if (vert > rect.Height && vert > 0f)
        {
            float scale = rect.Height / vert;
            bt *= scale;
            bb *= scale;
        }

        var clampedBorder = new BoxEdges(bt, br, bb, bl);
        var innerRect = new SKRect(rect.Left + bl, rect.Top + bt, rect.Right - br, rect.Bottom - bb);
        bool hasInnerHole = innerRect.Width > 0.001f && innerRect.Height > 0.001f;
        using SKRoundRect? innerRRect = hasInnerHole ? BuildInsetRoundRect(outerRRect, innerRect, clampedBorder) : null;

        using var paint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = antialias };

        // Fast path: uniform border color — single DrawDRRect gives exact rounded/sharp corners with zero overlap seams.
        if (colors.TopRgba == colors.RightRgba &&
            colors.TopRgba == colors.BottomRgba &&
            colors.TopRgba == colors.LeftRgba)
        {
            if ((colors.TopRgba & 0xFFu) == 0)
            {
                return;
            }

            paint.Color = RenderingColor.FromRgba(colors.TopRgba);
            DrawBorderRing(canvas, outerRRect, innerRRect, paint, antialias);

            return;
        }

        // Per-side mitered trapezoid clipping across the rounded/sharp border ring (matches Emuera BoxBorder geometry).
        SKPoint oTL = outerRRect.GetRadii(SKRoundRectCorner.UpperLeft);
        SKPoint oTR = outerRRect.GetRadii(SKRoundRectCorner.UpperRight);
        SKPoint oBR = outerRRect.GetRadii(SKRoundRectCorner.LowerRight);
        SKPoint oBL = outerRRect.GetRadii(SKRoundRectCorner.LowerLeft);

        float tlX = rect.Left + (bl > 0f ? MathF.Max(bl, oTL.X) : 0f);
        float tlY = rect.Top + (bt > 0f ? MathF.Max(bt, oTL.Y) : 0f);
        float trX = rect.Right - (br > 0f ? MathF.Max(br, oTR.X) : 0f);
        float trY = rect.Top + (bt > 0f ? MathF.Max(bt, oTR.Y) : 0f);
        float brX = rect.Right - (br > 0f ? MathF.Max(br, oBR.X) : 0f);
        float brY = rect.Bottom - (bb > 0f ? MathF.Max(bb, oBR.Y) : 0f);
        float blX = rect.Left + (bl > 0f ? MathF.Max(bl, oBL.X) : 0f);
        float blY = rect.Bottom - (bb > 0f ? MathF.Max(bb, oBL.Y) : 0f);

        if (tlX > trX)
        {
            float mid = (tlX + trX) * 0.5f;
            tlX = trX = mid;
        }

        if (blX > brX)
        {
            float mid = (blX + brX) * 0.5f;
            blX = brX = mid;
        }

        if (tlY > blY)
        {
            float mid = (tlY + blY) * 0.5f;
            tlY = blY = mid;
        }

        if (trY > brY)
        {
            float mid = (trY + brY) * 0.5f;
            trY = brY = mid;
        }

        if (bt > 0f && (colors.TopRgba & 0xFFu) > 0)
        {
            DrawClippedBorderSide(
                canvas, outerRRect, innerRRect, paint, colors.TopRgba,
                new SKPoint(rect.Left, rect.Top),
                new SKPoint(rect.Right, rect.Top),
                new SKPoint(trX, trY),
                new SKPoint(tlX, tlY),
                antialias);
        }

        if (br > 0f && (colors.RightRgba & 0xFFu) > 0)
        {
            DrawClippedBorderSide(
                canvas, outerRRect, innerRRect, paint, colors.RightRgba,
                new SKPoint(rect.Right, rect.Top),
                new SKPoint(rect.Right, rect.Bottom),
                new SKPoint(brX, brY),
                new SKPoint(trX, trY),
                antialias);
        }

        if (bb > 0f && (colors.BottomRgba & 0xFFu) > 0)
        {
            DrawClippedBorderSide(
                canvas, outerRRect, innerRRect, paint, colors.BottomRgba,
                new SKPoint(rect.Right, rect.Bottom),
                new SKPoint(rect.Left, rect.Bottom),
                new SKPoint(blX, blY),
                new SKPoint(brX, brY),
                antialias);
        }

        if (bl > 0f && (colors.LeftRgba & 0xFFu) > 0)
        {
            DrawClippedBorderSide(
                canvas, outerRRect, innerRRect, paint, colors.LeftRgba,
                new SKPoint(rect.Left, rect.Bottom),
                new SKPoint(rect.Left, rect.Top),
                new SKPoint(tlX, tlY),
                new SKPoint(blX, blY),
                antialias);
        }
    }

    private static void DrawClippedBorderSide(
        SKCanvas canvas,
        SKRoundRect outerRRect,
        SKRoundRect? innerRRect,
        SKPaint paint,
        uint rgba,
        SKPoint p0,
        SKPoint p1,
        SKPoint p2,
        SKPoint p3,
        bool antialias)
    {
        using var pathBuilder = new SKPathBuilder();
        pathBuilder.MoveTo(p0);
        pathBuilder.LineTo(p1);
        pathBuilder.LineTo(p2);
        pathBuilder.LineTo(p3);
        pathBuilder.Close();
        using SKPath clipPath = pathBuilder.Detach();

        canvas.Save();
        canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: antialias);
        paint.Color = RenderingColor.FromRgba(rgba);
        DrawBorderRing(canvas, outerRRect, innerRRect, paint, antialias);
        canvas.Restore();
    }

    private static void DrawBorderRing(
        SKCanvas canvas,
        SKRoundRect outerRRect,
        SKRoundRect? innerRRect,
        SKPaint paint,
        bool antialias)
    {
        if (innerRRect is null)
        {
            canvas.DrawRoundRect(outerRRect, paint);
            return;
        }

        canvas.Save();
        canvas.ClipRoundRect(innerRRect, SKClipOperation.Difference, antialias: antialias);
        canvas.DrawRoundRect(outerRRect, paint);
        canvas.Restore();
    }

    private void DrawTooltip(SKCanvas canvas, TooltipState tooltip, LogicalViewport viewport, string? defaultFontFamily)
    {
        string text = tooltip.ActiveText!;
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        int fontSize = Math.Max(8, tooltip.FontSize);
        string? fontFamily = !string.IsNullOrWhiteSpace(tooltip.FontFamily)
            ? tooltip.FontFamily
            : !string.IsNullOrWhiteSpace(defaultFontFamily)
                ? defaultFontFamily
                : null;
        float pad = 4f;
        float lineH = fontSize + 2f;

        float maxW = 0f;
        foreach (string line in lines)
        {
            maxW = MathF.Max(maxW, _glyphMeasurer.MeasureTextWidth(line, fontSize, fontFamily));
        }

        float boxW = maxW + (pad * 2f);
        float boxH = (lines.Length * lineH) + (pad * 2f);
        float x = Math.Clamp(tooltip.AnchorX + 12f, 0f, MathF.Max(0f, viewport.LogicalWidth - boxW));
        float y = Math.Clamp(tooltip.AnchorY + 18f, 0f, MathF.Max(0f, viewport.LogicalHeight - boxH));

        using var bgPaint = new SKPaint
        {
            Color = RenderingColor.FromRgba(tooltip.BackColorRgba),
            Style = SKPaintStyle.Fill,
        };
        using var borderPaint = new SKPaint
        {
            Color = RenderingColor.FromRgba(tooltip.ForeColorRgba),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
        };

        canvas.DrawRect(x, y, boxW, boxH, bgPaint);
        canvas.DrawRect(x, y, boxW, boxH, borderPaint);

        SKColor textColor = RenderingColor.FromRgba(tooltip.ForeColorRgba);
        float ty = y + pad;
        foreach (string line in lines)
        {
            _glyphMeasurer.DrawText(canvas, line, x + pad, ty, fontSize, fontFamily, FontStyleFlags.Regular, textColor);
            ty += lineH;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _filterPipeline.Dispose();
        if (_ownsTypography)
        {
            _glyphMeasurer.Dispose();
            _fontRegistry.Dispose();
        }
    }
}
