using System.Globalization;
using System.Text;
using Hypera.Runtime;
using SkiaSharp;

namespace Hypera.Rendering;

public sealed partial class GlyphMeasurer
{
    /// <summary>Memory for the pictures of host characters; what was not drawn for longest is dropped.</summary>
    public const long MaxGlyphMaskBytes = 16L * 1024 * 1024;

    private const int MaxHostRunCells = 64;

    private readonly Dictionary<MaskKey, LinkedListNode<CachedMask>> _masks = [];
    private readonly LinkedList<CachedMask> _maskOrder = new();
    private readonly SKPaint _maskPaint = new();
    private IGlyphRasterizer? _rasterizer;

    /// <summary>Draws characters that no font has. Changing it drops what was measured and drawn before.</summary>
    public IGlyphRasterizer? Rasterizer
    {
        get => _rasterizer;
        set
        {
            lock (_sync)
            {
                if (ReferenceEquals(_rasterizer, value))
                {
                    return;
                }

                _rasterizer = value;
                _widthCache.Clear();
                _widthCacheOrder.Clear();
                ClearRunWidthsLocked();
                foreach (CachedDrawPlan plan in _drawPlanCache.Values)
                {
                    plan.Dispose();
                }

                _drawPlanCache.Clear();
                _drawPlanOrder.Clear();
                ClearMasksLocked();
            }
        }
    }

    internal Func<int, bool>? TreatAsMissing { get; init; }

    /// <summary>Memory the kept pictures take now.</summary>
    public long GlyphMaskBytes { get; private set; }

    private bool IsHostGlyphLocked(int codePoint, CachedFontEntry entry, FontStyleFlags style) =>
        Rasterizer is not null &&
        codePoint >= 0x20 &&
        (TreatAsMissing?.Invoke(codePoint) == true ||
         (entry.Glyphs.GetGlyph(entry.Font, codePoint) == 0 &&
          HasNoFont(codePoint, style)));

    private bool HasNoFont(int codePoint, FontStyleFlags style)
    {
        SKTypeface? fallback = _fontRegistry.ResolveCharacterFallback(codePoint, style);
        return fallback is null || IsPlaceholderFamily(fallback.FamilyName);
    }

    internal static bool IsPlaceholderFamily(string? family) => family is "LastResort" or ".LastResort";

    private float GetHostAdvanceLocked(int codePoint, int previous, CachedFontEntry entry)
    {
        // Marks, joiners and variation selectors, skin tones, and what a joiner ties to the character before.
        if (previous == 0x200D ||
            codePoint is (>= 0x1160 and <= 0x11FF) or (>= 0x1F3FB and <= 0x1F3FF) ||
            (Rune.TryCreate(codePoint, out Rune rune) &&
             Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                 or UnicodeCategory.EnclosingMark or UnicodeCategory.Format))
        {
            return 0f;
        }

        float full = GetFullWidthAdvanceLocked(entry);
        return IsBoxDrawingOrGeometricSymbol(codePoint) || IsFullWidth(codePoint) ? full : full / 2f;
    }

    private static bool IsFullWidth(int codePoint) =>
        codePoint <= 0xFFFF
            ? EastAsianStringOps.GetCharByteWidth((char)codePoint) > 1
            : codePoint is (>= 0x1F000 and <= 0x1FAFF) or (>= 0x20000 and <= 0x3FFFD);

    /// <summary>Collects neighbouring host characters into one segment of a draw plan.</summary>
    private sealed class HostRunBuilder(List<DrawPlanSegment> segments, CachedFontEntry entry, FontStyleFlags style, string family)
    {
        private readonly List<string> _cells = [];
        private readonly List<float> _offsets = [];
        private float _start;
        private float _end;

        public void Add(ReadOnlySpan<char> text, float x, float advance)
        {
            if (advance <= 0f && _cells.Count > 0)
            {
                _cells[^1] = string.Concat(_cells[^1], text);
                return;
            }

            if (_cells.Count == MaxHostRunCells)
            {
                Flush();
            }

            if (_cells.Count == 0)
            {
                _start = x;
            }

            _cells.Add(text.ToString());
            _offsets.Add(x - _start);
            _end = x + advance - _start;
        }

        public void Flush()
        {
            if (_cells.Count == 0)
            {
                return;
            }

            var run = new GlyphRun([.. _cells], [.. _offsets, _end], family, entry.Font.Size, style, 0f);
            segments.Add(new DrawPlanSegment(null, null, _start, entry.Font, run));
            _cells.Clear();
            _offsets.Clear();
        }
    }

    private void DrawHostRunLocked(SKCanvas canvas, GlyphRun run, float x, float baselineY, SKFont boxFont, SKPaint paint)
    {
        SKMatrix matrix = canvas.TotalMatrix;
        float scale = MathF.Sqrt((matrix.ScaleX * matrix.ScaleX) + (matrix.SkewY * matrix.SkewY));
        scale = scale > 0f ? scale : 1f;
        float outline = paint.Style == SKPaintStyle.Stroke ? paint.StrokeWidth / 2f : 0f;

        CachedMask mask = GetMaskLocked(run, scale, outline);
        if (mask.Image is null)
        {
            for (int i = 0; i < run.Cells.Length; i++)
            {
                canvas.DrawText(run.Cells[i], x + run.Offsets[i], baselineY, SKTextAlign.Left, boxFont, paint);
            }

            return;
        }

        // On whole device pixels when axis-aligned with uniform positive scale, where the picture was drawn for them.
        bool pixelAligned = matrix.SkewX == 0f && matrix.SkewY == 0f &&
                            matrix.ScaleX > 0f && matrix.ScaleX == matrix.ScaleY;
        float left = pixelAligned
            ? (MathF.Round(matrix.TransX + (x * scale) - mask.OriginX) - matrix.TransX) / scale
            : x - (mask.OriginX / scale);
        float top = pixelAligned
            ? (MathF.Round(matrix.TransY + (baselineY * scale) - mask.OriginY) - matrix.TransY) / scale
            : baselineY - (mask.OriginY / scale);
        _maskPaint.Color = paint.Color;
        canvas.DrawImage(
            mask.Image,
            SKRect.Create(left, top, mask.Image.Width / scale, mask.Image.Height / scale),
            // Pixel for pixel where the picture fits the device, which is also much faster.
            new SKSamplingOptions(pixelAligned ? SKFilterMode.Nearest : SKFilterMode.Linear),
            _maskPaint);
    }

    private CachedMask GetMaskLocked(GlyphRun run, float scale, float outline)
    {
        var key = new MaskKey(
            string.Join('\0', run.Cells), run.FontFamily, run.FontSize * scale, run.Offsets[^1] * scale, run.Style, outline * scale);
        if (_masks.TryGetValue(key, out LinkedListNode<CachedMask>? node))
        {
            _maskOrder.Remove(node);
            _maskOrder.AddLast(node);
            return node.Value;
        }

        GlyphMask? drawn = null;
        float margin = 2f * key.Outline;
        if ((double)(Math.Max(key.RunWidth, key.FontSize) + margin) * (key.FontSize + margin) <= MaxGlyphMaskBytes)
        {
            try
            {
                drawn = Rasterizer?.Rasterize(run with
                {
                    Offsets = Array.ConvertAll(run.Offsets, offset => offset * scale),
                    FontSize = key.FontSize,
                    OutlineWidth = key.Outline,
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        if (drawn is not null &&
            (drawn.Width <= 0 || drawn.Height <= 0 || drawn.Alpha is null ||
             drawn.Alpha.Length < (long)drawn.Width * drawn.Height))
        {
            drawn = null;
        }

        SKImage? image = drawn is null
            ? null
            : SKImage.FromPixelCopy(new SKImageInfo(drawn.Width, drawn.Height, SKColorType.Alpha8), drawn.Alpha);
        // A missing picture is kept too, so that a box does not ask the host again on every frame.
        long bytes = 128 + (2L * key.Text.Length) + (image is null ? 0 : (long)image.Width * image.Height);
        var created = new CachedMask(key, image, drawn?.OriginX ?? 0, drawn?.OriginY ?? 0, bytes);
        _masks[key] = _maskOrder.AddLast(created);
        GlyphMaskBytes += bytes;

        while (GlyphMaskBytes > MaxGlyphMaskBytes && _maskOrder.First is { } oldest && oldest.Value != created)
        {
            _maskOrder.RemoveFirst();
            _masks.Remove(oldest.Value.Key);
            GlyphMaskBytes -= oldest.Value.Bytes;
            oldest.Value.Image?.Dispose();
        }

        return created;
    }

    /// <summary>
    /// Draws text that has host characters with the given paints (GDRAWTEXT). False when it has none.
    /// </summary>
    internal bool TryDrawHostText(
        SKCanvas canvas,
        string text,
        float x,
        float topY,
        float fontSize,
        string? fontFamily,
        FontStyleFlags style,
        PixelSamplingMode samplingMode,
        SKPaint? fill,
        SKPaint? stroke)
    {
        if (Rasterizer is null)
        {
            return false;
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FontCacheKey fontKey = BuildFontCacheKey(fontFamily, fontSize, style, samplingMode);
            CachedFontEntry entry = GetOrCreateFontEntryLocked(fontKey, fontFamily, fontSize, style, samplingMode);
            using CachedDrawPlan plan = BuildDrawPlanLocked(text, entry, style, fontFamily);
            if (!Array.Exists(plan.Segments, segment => segment.Host is not null))
            {
                return false;
            }

            float startX = entry.IsCrispTileMode ? MathF.Round(x) : x;
            float baselineY = (entry.IsCrispTileMode ? MathF.Round(topY) : topY) + entry.BaselineOffset;
            if (fill is not null)
            {
                DrawSegments(canvas, plan.Segments, startX, baselineY, fill);
            }

            if (stroke is not null)
            {
                DrawSegments(canvas, plan.Segments, startX, baselineY, stroke);
            }

            return true;
        }
    }

    private void DisposeMasksLocked()
    {
        ClearMasksLocked();
        _maskPaint.Dispose();
    }

    private void ClearMasksLocked()
    {
        foreach (CachedMask mask in _maskOrder)
        {
            mask.Image?.Dispose();
        }

        _maskOrder.Clear();
        _masks.Clear();
        GlyphMaskBytes = 0;
    }

    private readonly record struct MaskKey(
        string Text,
        string Family,
        float FontSize,
        float RunWidth,
        FontStyleFlags Style,
        float Outline);

    private sealed record CachedMask(MaskKey Key, SKImage? Image, int OriginX, int OriginY, long Bytes);
}
