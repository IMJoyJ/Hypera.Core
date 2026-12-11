using Hypera.Configuration;
using Hypera.Rendering;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Rendering;

public sealed class ScreenFilterPipelineTests
{
    private static DisplaySnapshot CreateWhiteBandSnapshot(int width = 160, int height = 120)
    {
        var viewport = new LogicalViewport(width, height, 16, 18);
        var ops = new List<DisplayOperation>
        {
            new(
                Kind: DisplayOperationKind.DrawShape,
                Bounds: new LogicalRect(16, 16, width - 32, height - 32),
                Text: null,
                ColorRgba: 0xD0D0D0FFu,
                FontFamily: null,
                FontSize: 16,
                SamplingMode: PixelSamplingMode.SmoothAntialiased),
        };

        return new DisplaySnapshot(
            FrameSequence: 1,
            Viewport: viewport,
            BackgroundColorRgba: 0x101010FFu,
            Operations: ops);
    }

    private static SKBitmap RenderSnapshotToBitmap(ScreenFilterOptions filter, int width = 320, int height = 240, DisplaySnapshot? snapshot = null)
    {
        snapshot ??= CreateWhiteBandSnapshot(160, 120);
        var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        using var compositor = new SkiaFrameCompositor
        {
            ScreenFilter = filter,
        };
        compositor.RenderSnapshot(canvas, width, height, snapshot);
        return bmp;
    }

    [Theory]
    [InlineData(ScreenFilterPreset.LcdGrid)]
    [InlineData(ScreenFilterPreset.CrtScanlines)]
    [InlineData(ScreenFilterPreset.WarmPaper)]
    [InlineData(ScreenFilterPreset.GreenPhosphor)]
    [InlineData(ScreenFilterPreset.AmberPhosphor)]
    public void BuiltInPresets_CompileCleanlyAndTransformRenderedPixels(ScreenFilterPreset preset)
    {
        using var compositor = new SkiaFrameCompositor
        {
            ScreenFilter = new ScreenFilterOptions(preset, Intensity: 1.0f, PixelScale: 2.0f),
        };

        Assert.Null(compositor.ScreenFilterCompileError);
        Assert.True(compositor.IsScreenFilterActive);

        using SKBitmap baseline = RenderSnapshotToBitmap(ScreenFilterOptions.Default);
        using SKBitmap filtered = RenderSnapshotToBitmap(new ScreenFilterOptions(preset, Intensity: 1.0f, PixelScale: 2.0f));

        int diffPixels = 0;
        for (int y = 40; y < 200; y += 2)
        {
            for (int x = 40; x < 280; x += 2)
            {
                if (baseline.GetPixel(x, y) != filtered.GetPixel(x, y))
                {
                    diffPixels++;
                }
            }
        }

        Assert.True(diffPixels > 500, $"Preset {preset} should visibly alter rendered viewport pixels (diff={diffPixels}).");
    }

    [Fact]
    public void NonePreset_MatchesUnfilteredPixelForPixel()
    {
        using SKBitmap a = RenderSnapshotToBitmap(ScreenFilterOptions.Default);
        using SKBitmap b = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.None, Intensity: 1.0f, PixelScale: 3.0f));
        using SKBitmap zeroIntensity = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.LcdGrid, Intensity: 0.0f, PixelScale: 3.0f));

        Assert.Equal(a.Bytes, b.Bytes);
        Assert.Equal(a.Bytes, zeroIntensity.Bytes);
    }

    [Fact]
    public void LcdGrid_ProducesDarkGridSeamsInsideUniformRegion()
    {
        // 320x240 surface over 160x120 logical viewport => scaleRatio=2, PixelScale=2 => cell=4px.
        using SKBitmap bmp = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.LcdGrid, Intensity: 1.0f, PixelScale: 2.0f));

        // Inside white band (logical [16..144, 16..104] => physical [32..288, 32..208]):
        // cell interior (x % 4 == 1, y % 4 == 1) should be noticeably brighter than cell seam (x % 4 == 3 or y % 4 == 3).
        SKColor center = bmp.GetPixel(81, 81);
        SKColor seam = bmp.GetPixel(83, 83);
        int centerLuma = center.Red + center.Green + center.Blue;
        int seamLuma = seam.Red + seam.Green + seam.Blue;

        Assert.True(centerLuma > seamLuma + 40, $"Expected LCD grid seam to be darker than cell interior (center={centerLuma}, seam={seamLuma}).");
    }

    [Fact]
    public void PhosphorAndWarmPaperPresets_ProduceExpectedChromaticSignature()
    {
        using SKBitmap green = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.GreenPhosphor, Intensity: 1.0f));
        SKColor gPx = green.GetPixel(160, 120);
        Assert.True(gPx.Green > gPx.Red + 40 && gPx.Green > gPx.Blue + 30, $"GreenPhosphor expected green dominance, got {gPx}.");

        using SKBitmap amber = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.AmberPhosphor, Intensity: 1.0f));
        SKColor aPx = amber.GetPixel(160, 120);
        Assert.True(aPx.Red > aPx.Green && aPx.Green > aPx.Blue + 30, $"AmberPhosphor expected R>G>B, got {aPx}.");

        using SKBitmap warm = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.WarmPaper, Intensity: 1.0f));
        SKColor wPx = warm.GetPixel(160, 120);
        Assert.True(wPx.Red > wPx.Blue + 15, $"WarmPaper expected warmer R>B shift, got {wPx}.");
    }

    [Fact]
    public void CustomSksl_MinimalValidShaderExecutes_AndInvalidShaderFallsBackSafely()
    {
        const string invertSksl = """
            uniform shader iImage;
            half4 main(float2 p) {
                half4 c = iImage.eval(p);
                return half4(half3(1.0) - c.rgb, 1.0);
            }
            """;

        Assert.True(ScreenFilterPipeline.TryValidateSksl(invertSksl, out string? okErr));
        Assert.Null(okErr);

        using SKBitmap baseline = RenderSnapshotToBitmap(ScreenFilterOptions.Default);
        using SKBitmap inverted = RenderSnapshotToBitmap(new ScreenFilterOptions(ScreenFilterPreset.CustomSksl, CustomSkslSource: invertSksl));

        SKColor basePx = baseline.GetPixel(160, 120);
        SKColor invPx = inverted.GetPixel(160, 120);
        Assert.InRange(invPx.Red, 255 - basePx.Red - 2, 255 - basePx.Red + 2);
        Assert.InRange(invPx.Green, 255 - basePx.Green - 2, 255 - basePx.Green + 2);
        Assert.InRange(invPx.Blue, 255 - basePx.Blue - 2, 255 - basePx.Blue + 2);

        const string brokenSksl = "this is not valid sksl {{{";
        Assert.False(ScreenFilterPipeline.TryValidateSksl(brokenSksl, out string? badErr));
        Assert.False(string.IsNullOrWhiteSpace(badErr));

        using var compositor = new SkiaFrameCompositor
        {
            ScreenFilter = new ScreenFilterOptions(ScreenFilterPreset.CustomSksl, CustomSkslSource: brokenSksl),
        };
        Assert.False(compositor.IsScreenFilterActive);
        Assert.False(string.IsNullOrWhiteSpace(compositor.ScreenFilterCompileError));

        using var fallbackBmp = new SKBitmap(new SKImageInfo(320, 240, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(fallbackBmp);
        compositor.RenderSnapshot(canvas, 320, 240, CreateWhiteBandSnapshot());
        Assert.Equal(baseline.Bytes, fallbackBmp.Bytes);
    }

    [Fact]
    public void DisplayFilterPreference_RoundTripsConfigJsonWithoutClobberingSiblingSections()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "hypera-filter-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string cfgPath = Path.Combine(tempDir, "config.json");
            File.WriteAllText(cfgPath, """
                {
                  "window": { "isMaximized": false, "normalWidth": 1024, "normalHeight": 768 },
                  "undo": { "maxSteps": 5, "autoRollbackOnError": true },
                  "customSibling": { "keepMe": 42 }
                }
                """);

            var pref = new DisplayFilterPreference("LcdGrid", Intensity: 0.85f, PixelScale: 3.0f, CustomSkslPath: null);
            Assert.True(WindowStatePreferenceStore.TrySaveDisplayFilter(cfgPath, pref));

            HyperaHostConfig loaded = WindowStatePreferenceStore.LoadConfig(cfgPath);
            Assert.NotNull(loaded.Window);
            Assert.False(loaded.Window!.IsMaximized);
            Assert.Equal(1024, loaded.Window.NormalWidth);
            Assert.NotNull(loaded.Undo);
            Assert.Equal(5, loaded.Undo!.MaxSteps);
            Assert.NotNull(loaded.DisplayFilter);
            Assert.Equal("LcdGrid", loaded.DisplayFilter!.Preset);
            Assert.InRange(loaded.DisplayFilter.Intensity, 0.84f, 0.86f);
            Assert.InRange(loaded.DisplayFilter.PixelScale, 2.99f, 3.01f);
            Assert.NotNull(loaded.ExtensionData);
            Assert.True(loaded.ExtensionData!.ContainsKey("customSibling"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
