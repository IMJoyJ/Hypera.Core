namespace Hypera.Rendering;

/// <summary>
/// Built-in SkSL screen post-processing filter presets supported by <see cref="SkiaFrameCompositor"/>.
/// All built-in presets are geometry-preserving (no spatial warp) so logical hit-testing stays pixel-accurate.
/// </summary>
public enum ScreenFilterPreset : byte
{
    /// <summary>No post-processing filter (zero-copy direct composition fast path).</summary>
    None = 0,

    /// <summary>Chunky retro handheld LCD pixel grid with crisp dark sub-cell seams and subtle backlight lift.</summary>
    LcdGrid = 1,

    /// <summary>Classic CRT horizontal scanlines with subtle phosphor grille and soft edge vignette.</summary>
    CrtScanlines = 2,

    /// <summary>Eye-comfort warm paper tint with gentle blue-light attenuation and fine static grain.</summary>
    WarmPaper = 3,

    /// <summary>Classic P1 green phosphor monochrome terminal with fine scanlines.</summary>
    GreenPhosphor = 4,

    /// <summary>Classic P3 amber phosphor monochrome terminal with fine scanlines.</summary>
    AmberPhosphor = 5,

    /// <summary>User-supplied Skia Shading Language (<c>.sksl</c>) fragment shader.</summary>
    CustomSksl = 6,
}

/// <summary>
/// Immutable configuration for <see cref="ScreenFilterPipeline"/> attached to a <see cref="SkiaFrameCompositor"/>.
/// </summary>
public sealed record ScreenFilterOptions(
    ScreenFilterPreset Preset = ScreenFilterPreset.None,
    float Intensity = 1.0f,
    float PixelScale = 2.0f,
    string? CustomSkslSource = null,
    string? CustomSkslPath = null)
{
    public static ScreenFilterOptions Default { get; } = new();

    /// <summary>Clamped blend strength in <c>[0, 1]</c>.</summary>
    public float NormalizedIntensity => float.IsFinite(Intensity) ? Math.Clamp(Intensity, 0f, 1f) : 1.0f;

    /// <summary>Clamped cell/pixel granularity multiplier in <c>[1, 8]</c>.</summary>
    public float NormalizedPixelScale => float.IsFinite(PixelScale) ? Math.Clamp(PixelScale, 1f, 8f) : 2.0f;

    /// <summary>True when a post-processing pass should execute for this configuration.</summary>
    public bool IsActive =>
        Preset != ScreenFilterPreset.None &&
        NormalizedIntensity > 0.001f &&
        (Preset != ScreenFilterPreset.CustomSksl || !string.IsNullOrWhiteSpace(CustomSkslSource));

    /// <summary>Parses a preset name (case-insensitive) with safe fallback to <see cref="ScreenFilterPreset.None"/>.</summary>
    public static ScreenFilterPreset ParsePreset(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ScreenFilterPreset.None;
        }

        return Enum.TryParse(name.Trim(), ignoreCase: true, out ScreenFilterPreset parsed)
            ? parsed
            : ScreenFilterPreset.None;
    }

    /// <summary>
    /// Creates a <see cref="ScreenFilterOptions"/> loading custom SkSL source from <paramref name="customSkslPath"/> when applicable.
    /// </summary>
    public static ScreenFilterOptions FromPreference(
        string? presetName,
        float intensity,
        float pixelScale,
        string? customSkslPath)
    {
        ScreenFilterPreset preset = ParsePreset(presetName);
        string? customSource = null;
        if (preset == ScreenFilterPreset.CustomSksl && !string.IsNullOrWhiteSpace(customSkslPath))
        {
            try
            {
                if (File.Exists(customSkslPath))
                {
                    customSource = File.ReadAllText(customSkslPath);
                }
            }
            catch
            {
                customSource = null;
            }
        }

        return new ScreenFilterOptions(
            Preset: preset,
            Intensity: float.IsFinite(intensity) ? Math.Clamp(intensity, 0f, 1f) : 1.0f,
            PixelScale: float.IsFinite(pixelScale) ? Math.Clamp(pixelScale, 1f, 8f) : 2.0f,
            CustomSkslSource: customSource,
            CustomSkslPath: customSkslPath);
    }
}
