namespace Hypera.Rendering;

/// <summary>
/// A host's renderer for characters that neither the font of the text nor a font of the system has, given to an
/// engine through <c>HyperaGameLoadOptions.GlyphRasterizer</c>. Such characters take the room that an East Asian
/// font gives them, whatever the host draws, so that a script reads the same widths on every system.
/// An engine without one keeps the boxes and widths of its built-in font.
/// </summary>
public interface IGlyphRasterizer
{
    /// <summary>
    /// Draws a run of characters as alpha values; null or an exception when it cannot, which leaves the boxes.
    /// It runs under the lock of the text measurer on the drawing thread, so it must not wait for another thread.
    /// </summary>
    GlyphMask? Rasterize(GlyphRun run);
}

/// <summary>Characters to draw in one picture.</summary>
/// <param name="Cells">Pieces of text that each stay together, such as a character with its marks.</param>
/// <param name="Offsets">Where each cell starts, from the pen, and as one more entry where the run ends.</param>
/// <param name="FontFamily">The family the game asks for, possibly empty.</param>
/// <param name="FontSize">The size of the characters in pixels of the picture.</param>
/// <param name="Style">Bold and italic are the host's to draw.</param>
/// <param name="OutlineWidth">0 for filled characters, else how far an outline reaches around their edges.</param>
public sealed record GlyphRun(
    string[] Cells,
    float[] Offsets,
    string FontFamily,
    float FontSize,
    FontStyleFlags Style,
    float OutlineWidth);

/// <summary>A picture of a <see cref="GlyphRun"/>.</summary>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="OriginX">Where the pen is in the picture.</param>
/// <param name="OriginY">Where the baseline is in the picture.</param>
/// <param name="Alpha"><paramref name="Width"/> times <paramref name="Height"/> values, row by row.</param>
public sealed record GlyphMask(int Width, int Height, int OriginX, int OriginY, byte[] Alpha);
