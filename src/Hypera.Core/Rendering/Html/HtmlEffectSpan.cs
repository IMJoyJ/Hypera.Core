namespace Hypera.Rendering;

/// <summary>
/// The text effects in force for the characters from <paramref name="Start"/> up to <paramref name="End"/> of a
/// pending line's HTML, as <c>HTML_PRINT str, 1</c> appended them.
/// </summary>
internal readonly record struct HtmlEffectSpan(int Start, int End, uint OutlineRgba, int OutlineWidth, uint BackgroundRgba);
