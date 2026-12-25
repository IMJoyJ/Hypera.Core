namespace Hypera.Rendering;

/// <summary>
/// A colour moving linearly from one value to another on the <see cref="ConsoleScene.ElapsedAnimationMs"/> clock,
/// so a host can draw any moment of it without running script.
/// </summary>
/// <param name="FromRgba">Colour at <paramref name="StartMs"/>, as 0xRRGGBBAA.</param>
/// <param name="ToRgba">Target colour, as 0xRRGGBBAA.</param>
/// <param name="StartMs">Start time in milliseconds of elapsed animation time.</param>
/// <param name="DurationMs">Length in milliseconds; 0 means the target applies immediately.</param>
public sealed record ColorTransition(uint FromRgba, uint ToRgba, long StartMs, int DurationMs)
{
    public bool IsActive(long nowMs) => DurationMs > 0 && FromRgba != ToRgba && nowMs - StartMs < DurationMs;

    /// <summary>Colour at <paramref name="nowMs"/>; each channel is interpolated separately and rounded half up.</summary>
    public uint Evaluate(long nowMs)
    {
        if (DurationMs <= 0)
        {
            return ToRgba;
        }

        long elapsed = Math.Clamp(nowMs - StartMs, 0L, DurationMs);
        uint result = 0;
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            long from = (FromRgba >> shift) & 0xFF;
            long to = (ToRgba >> shift) & 0xFF;
            long value = ((from * (DurationMs - elapsed)) + (to * elapsed) + (DurationMs / 2)) / DurationMs;
            result |= (uint)value << shift;
        }

        return result;
    }

    /// <summary>The same target with nothing left to animate.</summary>
    public ColorTransition Completed() => new(ToRgba, ToRgba, 0L, 0);
}

public sealed partial class VirtualConsoleBuffer
{
    /// <summary>Largest outline <c>HPR_TEXT_OUTLINE</c> accepts, in logical pixels.</summary>
    public const int MaxTextOutlineWidth = 16;

    private ColorTransition? _overlay;

    /// <summary>Full-viewport mask set by <c>HPR_OVERLAY</c>, or <see langword="null"/> when none was ever set.</summary>
    public ColorTransition? Overlay => _overlay;

    /// <summary>Outline colour (0xRRGGBBAA) of text printed from now on.</summary>
    public uint TextOutlineRgba { get; private set; }

    /// <summary>Outline width in logical pixels of text printed from now on; 0 means no outline.</summary>
    public int TextOutlineWidth { get; private set; }

    /// <summary>Background colour (0xRRGGBBAA) of text printed from now on; 0 means none.</summary>
    public uint TextBackgroundRgba { get; private set; }

    /// <summary>
    /// Starts moving the overlay from what is visible at <paramref name="nowMs"/> to the target colour and opacity.
    /// A fully transparent end of the move takes the colour of the other end, so a fade never passes through a third colour.
    /// </summary>
    public void SetOverlay(uint rgb24, byte opacity, int durationMs, long nowMs)
    {
        uint current = _overlay?.Evaluate(nowMs) ?? 0u;
        uint target = (rgb24 << 8) | opacity;
        if (opacity == 0)
        {
            target = current & 0xFFFFFF00u;
        }
        else if ((current & 0xFFu) == 0)
        {
            current = target & 0xFFFFFF00u;
        }

        _overlay = durationMs > 0
            ? new ColorTransition(current, target, nowMs, durationMs)
            : new ColorTransition(target, target, 0L, 0);
        _visualMutationVersion++;
    }

    internal void EndOverlayMove(long nowMs)
    {
        if (_overlay is { DurationMs: > 0 } overlay)
        {
            _overlay = overlay with { StartMs = nowMs - overlay.DurationMs };
        }
    }

    /// <summary>
    /// Outlines the text printed from now on (<c>HPR_TEXT_OUTLINE</c>). Color emoji and the underline and
    /// strikeout lines get no outline, and the window edge and a <c>&lt;div&gt;</c> box clip it.
    /// </summary>
    public void SetTextOutline(uint rgb24, int width)
    {
        TextOutlineWidth = Math.Max(0, width);
        TextOutlineRgba = TextOutlineWidth > 0 ? (rgb24 << 8) | 0xFFu : 0u;
        InvalidatePendingCache();
    }

    public void SetTextBackground(uint rgb24, byte opacity)
    {
        TextBackgroundRgba = opacity > 0 ? (rgb24 << 8) | opacity : 0u;
        InvalidatePendingCache();
    }

    /// <summary>
    /// Replaces the transform of every background image currently at <paramref name="depth"/>
    /// (<c>HPR_LAYER_TRANSFORM</c>). The transform belongs to the image: a call before <c>SETBGIMAGE</c>
    /// does nothing, and an image set afterwards starts untransformed.
    /// </summary>
    public void SetBackgroundImageTransform(int depth, int offsetX, int offsetY, int scalePercent, int rotationDegrees, byte opacity)
    {
        for (int i = 0; i < _backgroundImages.Count; i++)
        {
            if (_backgroundImages[i].Depth == depth)
            {
                _backgroundImages[i] = _backgroundImages[i] with
                {
                    OffsetX = offsetX,
                    OffsetY = offsetY,
                    ScalePercent = scalePercent,
                    RotationDegrees = rotationDegrees,
                    TransformOpacity = opacity,
                };
                _visualMutationVersion++;
            }
        }
    }
}
