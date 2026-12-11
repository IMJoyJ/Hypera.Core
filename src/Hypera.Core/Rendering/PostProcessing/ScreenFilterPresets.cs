namespace Hypera.Rendering;

/// <summary>
/// Built-in Skia Shading Language (SkSL) source code for Hypera's screen post-processing presets.
/// All presets expose the standard Hypera uniform contract:
/// <c>iImage</c>, <c>iResolution</c>, <c>iLogicalSize</c>, <c>iTime</c>, <c>iIntensity</c>, <c>iPixelScale</c>.
/// </summary>
public static class ScreenFilterPresets
{
    public const string LcdGridSksl = """
        uniform shader iImage;
        uniform float2 iResolution;
        uniform float2 iLogicalSize;
        uniform float iTime;
        uniform float iIntensity;
        uniform float iPixelScale;

        half4 main(float2 fragCoord) {
            half4 raw = iImage.eval(fragCoord);
            float scaleRatio = max(1.0, min(iResolution.x / max(iLogicalSize.x, 1.0), iResolution.y / max(iLogicalSize.y, 1.0)));
            float cell = max(2.0, floor(scaleRatio * iPixelScale + 0.5));

            float2 cellOrigin = floor(fragCoord / cell) * cell;
            float2 samplePos = clamp(cellOrigin + float2(cell * 0.5), float2(0.5), max(float2(0.5), iResolution - float2(0.5)));
            half4 sampled = iImage.eval(samplePos);

            float2 inCell = fragCoord - cellOrigin;
            float seamX = step(cell - 1.0, inCell.x);
            float seamY = step(cell - 1.0, inCell.y);
            float seam = max(seamX, seamY);
            float gridMask = 1.0 - seam * 0.36;

            float sub = inCell.x / cell;
            half3 subTint = half3(1.0);
            if (cell >= 3.0) {
                if (sub < 0.333) {
                    subTint = half3(1.04, 0.98, 0.96);
                } else if (sub < 0.666) {
                    subTint = half3(0.97, 1.04, 0.98);
                } else {
                    subTint = half3(0.96, 0.98, 1.04);
                }
            }

            float2 uv = fragCoord / max(iResolution, float2(1.0));
            float2 d = uv - float2(0.5);
            float backlight = clamp(1.03 - dot(d, d) * 0.24, 0.84, 1.04);

            half3 lcdFloor = half3(0.025, 0.038, 0.030);
            half3 lcdColor = (sampled.rgb * subTint * half(0.96) + lcdFloor) * half(gridMask * backlight);
            lcdColor = clamp(lcdColor, half3(0.0), half3(1.0));
            return half4(mix(raw.rgb, lcdColor, half(iIntensity)), 1.0);
        }
        """;

    public const string CrtScanlinesSksl = """
        uniform shader iImage;
        uniform float2 iResolution;
        uniform float2 iLogicalSize;
        uniform float iTime;
        uniform float iIntensity;
        uniform float iPixelScale;

        half4 main(float2 fragCoord) {
            half4 src = iImage.eval(fragCoord);
            float pitch = max(2.0, floor(iPixelScale + 0.5));
            float scanPhase = sin(fragCoord.y * 3.14159265 / pitch);
            float scanline = 0.82 + 0.22 * (scanPhase * scanPhase);

            float grillePhase = sin(fragCoord.x * 3.14159265 / max(1.5, pitch * 0.75));
            float grille = 0.94 + 0.06 * (grillePhase * grillePhase);

            float2 uv = fragCoord / max(iResolution, float2(1.0));
            float2 centered = (uv - float2(0.5)) * 2.0;
            float vignette = clamp(1.0 - dot(centered, centered) * 0.18, 0.72, 1.0);

            half3 crtColor = clamp(src.rgb * half(scanline * grille * vignette * 1.06), half3(0.0), half3(1.0));
            return half4(mix(src.rgb, crtColor, half(iIntensity)), 1.0);
        }
        """;

    public const string WarmPaperSksl = """
        uniform shader iImage;
        uniform float2 iResolution;
        uniform float2 iLogicalSize;
        uniform float iTime;
        uniform float iIntensity;
        uniform float iPixelScale;

        half4 main(float2 fragCoord) {
            half4 src = iImage.eval(fragCoord);
            float2 uv = fragCoord / max(iResolution, float2(1.0));

            float grainSeed = sin(dot(floor(fragCoord), float2(12.9898, 78.233))) * 43758.5453;
            float grain = (fract(grainSeed) - 0.5) * 0.025;

            float2 centered = (uv - float2(0.5)) * 2.0;
            float vignette = clamp(1.0 - dot(centered, centered) * 0.09, 0.88, 1.0);

            half3 warm = half3(
                src.r * half(1.03) + half(0.032),
                src.g * half(0.98) + half(0.024),
                src.b * half(0.84) + half(0.008));
            warm = clamp((warm + half3(half(grain))) * half(vignette), half3(0.0), half3(1.0));
            return half4(mix(src.rgb, warm, half(iIntensity)), 1.0);
        }
        """;

    public const string GreenPhosphorSksl = """
        uniform shader iImage;
        uniform float2 iResolution;
        uniform float2 iLogicalSize;
        uniform float iTime;
        uniform float iIntensity;
        uniform float iPixelScale;

        half4 main(float2 fragCoord) {
            half4 src = iImage.eval(fragCoord);
            half luma = dot(src.rgb, half3(0.2126, 0.7152, 0.0722));
            float pitch = max(2.0, floor(iPixelScale + 0.5));
            float scan = 0.86 + 0.16 * sin(fragCoord.y * 3.14159265 / pitch) * sin(fragCoord.y * 3.14159265 / pitch);

            float2 uv = fragCoord / max(iResolution, float2(1.0));
            float2 centered = (uv - float2(0.5)) * 2.0;
            float vignette = clamp(1.0 - dot(centered, centered) * 0.16, 0.76, 1.0);

            half boosted = clamp(luma * half(1.12) + half(0.025), half(0.0), half(1.0));
            half3 phosphor = half3(boosted * half(0.20), boosted * half(1.00), boosted * half(0.38)) * half(scan * vignette);
            return half4(mix(src.rgb, clamp(phosphor, half3(0.0), half3(1.0)), half(iIntensity)), 1.0);
        }
        """;

    public const string AmberPhosphorSksl = """
        uniform shader iImage;
        uniform float2 iResolution;
        uniform float2 iLogicalSize;
        uniform float iTime;
        uniform float iIntensity;
        uniform float iPixelScale;

        half4 main(float2 fragCoord) {
            half4 src = iImage.eval(fragCoord);
            half luma = dot(src.rgb, half3(0.2126, 0.7152, 0.0722));
            float pitch = max(2.0, floor(iPixelScale + 0.5));
            float scan = 0.86 + 0.16 * sin(fragCoord.y * 3.14159265 / pitch) * sin(fragCoord.y * 3.14159265 / pitch);

            float2 uv = fragCoord / max(iResolution, float2(1.0));
            float2 centered = (uv - float2(0.5)) * 2.0;
            float vignette = clamp(1.0 - dot(centered, centered) * 0.16, 0.76, 1.0);

            half boosted = clamp(luma * half(1.12) + half(0.025), half(0.0), half(1.0));
            half3 phosphor = half3(boosted * half(1.00), boosted * half(0.68), boosted * half(0.15)) * half(scan * vignette);
            return half4(mix(src.rgb, clamp(phosphor, half3(0.0), half3(1.0)), half(iIntensity)), 1.0);
        }
        """;

    /// <summary>Returns the built-in SkSL source for <paramref name="preset"/>, or null for <c>None</c>/<c>CustomSksl</c>.</summary>
    public static string? GetBuiltInSource(ScreenFilterPreset preset) => preset switch
    {
        ScreenFilterPreset.LcdGrid => LcdGridSksl,
        ScreenFilterPreset.CrtScanlines => CrtScanlinesSksl,
        ScreenFilterPreset.WarmPaper => WarmPaperSksl,
        ScreenFilterPreset.GreenPhosphor => GreenPhosphorSksl,
        ScreenFilterPreset.AmberPhosphor => AmberPhosphorSksl,
        _ => null,
    };
}
