using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using SkiaSharp;
using System.Globalization;
using Xunit;

namespace Hypera.Tests.Rendering;

/// <summary>
/// Characters that no font has, drawn by a host. The tests use code points without a glyph on any system:
/// plane 16 is for private use (half width), U+3FFF0 is unassigned among the wide ideographs.
/// </summary>
public sealed class GlyphRasterizerTests
{
    private const string Half = "\U0010FF00";
    private const string Wide = "\U0003FFF0";
    private const float Size = 20f;

    /// <summary>Answers with a solid block over the room of the run, or with nothing.</summary>
    private sealed class BlockRasterizer(bool answers = true) : IGlyphRasterizer
    {
        public List<GlyphRun> Runs { get; } = [];

        public GlyphMask? Rasterize(GlyphRun run)
        {
            Runs.Add(run);
            if (!answers)
            {
                return null;
            }

            int width = (int)MathF.Ceiling(run.Offsets[^1]);
            int height = (int)run.FontSize;
            return new GlyphMask(width, height, 0, height, [.. Enumerable.Repeat((byte)255, width * height)]);
        }
    }

    private static float Width(GlyphMeasurer glyphs, string text) => glyphs.MeasureTextWidth(text, Size, "MS Gothic");

    private static SKBitmap Draw(GlyphMeasurer glyphs, string text, SKColor color, float outline = 0f)
    {
        var bitmap = new SKBitmap(new SKImageInfo(100, 40, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);
        glyphs.DrawText(canvas, text, 0, 0, Size, "MS Gothic", FontStyleFlags.Regular, color,
            outlineColor: SKColors.Blue, outlineWidth: outline);
        return bitmap;
    }

    [Fact]
    public void NewFontsAskedForFromTwoThreads_AreBothAnswered()
    {
        using var fonts = new FontRegistry();
        Exception? failure = null;
        void Ask(string prefix)
        {
            try
            {
                for (int i = 0; i < 400 && Volatile.Read(ref failure) is null; i++)
                {
                    fonts.ResolveTypeface(prefix + i);
                    fonts.ResolveCharacterFallback(0x4E00 + (prefix[0] * 1000) + i);
                }
            }
            catch (Exception ex)
            {
                Volatile.Write(ref failure, ex);
            }
        }

        var threads = "abcd".Select(c => new Thread(() => Ask(c.ToString()))).ToArray();
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Null(failure);
    }

    [Theory]
    [InlineData("LastResort", true)]
    [InlineData(".LastResort", true)]
    [InlineData("Last Resort Sans", false)]
    [InlineData("Menlo", false)]
    [InlineData(null, false)]
    public void ThePlaceholderFontOfMacIsKnownByItsName(string? family, bool placeholder) =>
        Assert.Equal(placeholder, GlyphMeasurer.IsPlaceholderFamily(family));

    [Fact]
    public void RoomComesFromTheCharacterNotFromTheHost()
    {
        foreach (bool answers in new[] { true, false })
        {
            using var fonts = new FontRegistry();
            using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = new BlockRasterizer(answers) };

            Assert.Equal(Size, Width(glyphs, Wide));
            Assert.Equal(Size / 2, Width(glyphs, Half));
            // What a joiner ties to the character before, and a variation selector, take no room of their own.
            Assert.Equal(Size + Width(glyphs, "\u200D"), Width(glyphs, Wide + "\u200D" + Wide + "\U000E0100"));
            Assert.Equal((Size * 2) + Width(glyphs, "ab"), Width(glyphs, "a" + Wide + Wide + "b"), 3);
        }
    }

    [Fact]
    public void ARunIsAskedForOnceAndTakesTheColourOfTheText()
    {
        var host = new BlockRasterizer();
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };

        using SKBitmap red = Draw(glyphs, Wide + Wide + "\U000E0100", SKColors.Red);
        using SKBitmap green = Draw(glyphs, Wide + Wide + "\U000E0100", SKColors.Lime);

        GlyphRun run = Assert.Single(host.Runs);
        Assert.Equal([Wide, Wide + "\U000E0100"], run.Cells);
        Assert.Equal([0f, Size, Size * 2], run.Offsets);
        Assert.Equal(0f, run.OutlineWidth);
        Assert.Contains(red.Pixels, p => p == SKColors.Red);
        Assert.Contains(green.Pixels, p => p == SKColors.Lime);

        using SKBitmap outlined = Draw(glyphs, Wide, SKColors.Red, outline: 2f);
        Assert.Contains(host.Runs, r => r.OutlineWidth == 2f);
    }

    [Fact]
    public void WithoutAPictureTheBoxStaysAndTheHostIsNotAskedAgain()
    {
        var host = new BlockRasterizer(answers: false);
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };

        using SKBitmap first = Draw(glyphs, Wide, SKColors.Red);
        using SKBitmap second = Draw(glyphs, Wide, SKColors.Red);

        Assert.Single(host.Runs);
        Assert.Contains(second.Pixels, p => p != SKColors.Black);
    }

    [Fact]
    public void PicturesStayBelowTheMemoryLimitAndTheOldestAreDropped()
    {
        var host = new BlockRasterizer();
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host, TreatAsMissing = static _ => true };
        string Character(int i) => char.ConvertFromUtf32(0x100000 + i);
        using var bitmap = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(bitmap);
        canvas.Scale(4);

        for (int i = 0; i < 20_000; i++)
        {
            // Sixteen times the size, so that 20,000 of them are far more than the limit.
            glyphs.DrawText(canvas, Character(i), 0, 0, Size, "MS Gothic", FontStyleFlags.Regular, SKColors.White);
            Assert.True(glyphs.GlyphMaskBytes <= GlyphMeasurer.MaxGlyphMaskBytes);
        }

        Assert.Equal(20_000, host.Runs.Count);
        // The most recent mask is still cached; the oldest was evicted to stay within MaxGlyphMaskBytes.
        glyphs.DrawText(canvas, Character(19_999), 0, 0, Size, "MS Gothic", FontStyleFlags.Regular, SKColors.White);
        Assert.Equal(20_000, host.Runs.Count);
        glyphs.DrawText(canvas, Character(0), 0, 0, Size, "MS Gothic", FontStyleFlags.Regular, SKColors.White);
        Assert.Equal(20_001, host.Runs.Count);
    }

    private static GlyphMeasurer WithEverythingMissing(FontRegistry fonts) =>
        new(fonts) { Rasterizer = new BlockRasterizer(), TreatAsMissing = static _ => true };

    [Theory]
    [InlineData("\u2661", "\u2661", false)]
    [InlineData("\u2665\uFE0F", "\u2665", false)]
    [InlineData("\u266B", "\u266B", false)]
    [InlineData("\u2022", "\u2022", false)]
    [InlineData("\u2014", "\u2014", false)]
    [InlineData("\u231A", "\u231A", false)]
    [InlineData("\u2605", "\u2605", true)]
    [InlineData("\u2606", "\u2606", true)]
    [InlineData("\u266A", "\u266A", true)]
    [InlineData("\u4E00", "\u4E00", true)]
    [InlineData("\U0001F600", "\U0001F600", true)]
    public void HostWidthAgreesWithStrlens(string text, string counted, bool wide)
    {
        using var fonts = new FontRegistry();
        using GlyphMeasurer glyphs = WithEverythingMissing(fonts);
        float full = glyphs.MeasureFullWidthAdvance(Size, "MS Gothic");

        Assert.Equal(wide ? 2 : 1, EastAsianStringOps.GetStrlenS(counted));
        Assert.Equal(wide ? full : full / 2, Width(glyphs, text));
    }

    [Fact]
    public void EveryBmpCharacterOfTheHostTakesTheRoomThatStrlensCounts()
    {
        using var fonts = new FontRegistry();
        using GlyphMeasurer glyphs = WithEverythingMissing(fonts);
        float full = glyphs.MeasureFullWidthAdvance(Size, "MS Gothic");
        var mismatches = new List<string>();
        Span<char> one = stackalloc char[1];

        for (int codePoint = 0x20; codePoint <= 0xFFFF; codePoint++)
        {
            one[0] = (char)codePoint;
            bool noRoom = codePoint is >= 0x1160 and <= 0x11FF ||
                char.GetUnicodeCategory(one[0]) is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.EnclosingMark or UnicodeCategory.Format;
            float expected = noRoom ? 0f
                : GlyphMeasurer.IsBoxDrawingOrGeometricSymbol(codePoint) ? full
                : EastAsianStringOps.GetStrlenS(one) * full / 2;
            float actual = glyphs.MeasureTextWidth(one, Size, "MS Gothic");
            if (actual != expected)
            {
                mismatches.Add($"U+{codePoint:X4}: {actual} instead of {expected}");
            }
        }

        Assert.Empty(mismatches);
    }

    [Theory]
    [InlineData("\u2500")]
    [InlineData("\u2550")]
    [InlineData("\u2550\u2550\u2550")]
    public void BoxDrawingKeepsTheFullAdvanceWithAHost(string text)
    {
        using var fonts = new FontRegistry();
        using var plain = new GlyphMeasurer(fonts);
        using GlyphMeasurer hosted = WithEverythingMissing(fonts);
        using var bitmap = new SKBitmap(100, 40);
        using var canvas = new SKCanvas(bitmap);
        float expected = text.Length * plain.MeasureFullWidthAdvance(Size, "MS Gothic");

        Assert.Equal(1, EastAsianStringOps.GetStrlenS("\u2550"));
        foreach (GlyphMeasurer glyphs in new[] { plain, hosted })
        {
            Assert.Equal(expected, glyphs.DrawText(canvas, text, 0, 0, Size, "MS Gothic", FontStyleFlags.Regular, SKColors.White));
            Assert.Equal(expected, glyphs.MeasureTextWidth(text.AsSpan(), Size, "MS Gothic"));
        }
    }

    private sealed class FixedRasterizer(GlyphMask mask) : IGlyphRasterizer
    {
        public int Calls { get; private set; }

        public GlyphMask? Rasterize(GlyphRun run)
        {
            Calls++;
            return mask;
        }
    }

    [Theory]
    [InlineData(0, 4, 16)]
    [InlineData(4, -4, 16)]
    [InlineData(4, 4, null)]
    [InlineData(4, 4, 15)]
    [InlineData(int.MaxValue, int.MaxValue, 1)]
    public void AMalformedMaskCountsAsNoPicture(int width, int height, int? length)
    {
        byte[] alpha = length is int count ? new byte[count] : null!;
        var host = new FixedRasterizer(new GlyphMask(width, height, 0, 0, alpha));
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };

        using SKBitmap first = Draw(glyphs, Wide, SKColors.Red);
        using SKBitmap second = Draw(glyphs, Wide, SKColors.Red);
        using var unanswered = new GlyphMeasurer(fonts) { Rasterizer = new BlockRasterizer(answers: false) };
        using SKBitmap box = Draw(unanswered, Wide, SKColors.Red);

        Assert.Equal(1, host.Calls);
        Assert.Contains(box.Pixels, p => p != SKColors.Black);
        Assert.Equal(box.Pixels, first.Pixels);
        Assert.Equal(box.Pixels, second.Pixels);
    }

    [Fact]
    public void ChangingTheHostDropsWhatTheOneBeforeMeasuredAndDrew()
    {
        const string text = Wide + Half;
        var first = new BlockRasterizer();
        var second = new BlockRasterizer();
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts);
        float plainWidth = Width(glyphs, text);
        using SKBitmap plain = Draw(glyphs, text, SKColors.Red);
        Assert.NotEqual(Size * 1.5f, plainWidth);

        foreach (BlockRasterizer host in new[] { first, second })
        {
            glyphs.Rasterizer = host;
            Assert.Equal(0, glyphs.GlyphMaskBytes);
            Assert.Equal(Size * 1.5f, Width(glyphs, text));
            using SKBitmap drawn = Draw(glyphs, text, SKColors.Red);
            glyphs.Rasterizer = host;
            using SKBitmap again = Draw(glyphs, text, SKColors.Red);

            Assert.Single(host.Runs);
            Assert.True(glyphs.GlyphMaskBytes > 0);
            Assert.NotEqual(plain.Pixels, drawn.Pixels);
            Assert.Equal(drawn.Pixels, again.Pixels);
        }

        glyphs.Rasterizer = null;
        Assert.Equal(0, glyphs.GlyphMaskBytes);
        Assert.Equal(plainWidth, Width(glyphs, text));
        using SKBitmap restored = Draw(glyphs, text, SKColors.Red);
        Assert.Equal(plain.Pixels, restored.Pixels);

        glyphs.Dispose();
        glyphs.Rasterizer = first;
    }

    [Fact]
    public void TheGameAsksTheHostForWhatItPrintsAndDrawsIntoPictures()
    {
        var host = new BlockRasterizer();
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", $"""
            @SYSTEM_TITLE
            PRINTL abc {Wide}
            GCREATE 1, 100, 40
            GSETBRUSH 1, 0xFFFF0000
            GSETPEN 1, 0xFF0000FF, 4
            GDRAWTEXT 1, "{Half}x", 0, 0
            INPUT
            """);
        using HyperaGameHost game = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, new HyperaGameLoadOptions
        {
            GlyphRasterizer = host,
            UsePrebuiltBytecode = false,
            AutoStartSystemFlow = true,
        });
        game.Engine.Step(500_000);

        Assert.Null(game.Engine.FaultException);
        // The picture was filled and then stroked with a pen of 4, two pixels to each side.
        Assert.Equal([0f, 2f], host.Runs.Where(r => r.Cells[0] == Half).Select(r => r.OutlineWidth));

        using var bitmap = new SKBitmap(400, 300);
        using var canvas = new SKCanvas(bitmap);
        using var compositor = new SkiaFrameCompositor(game.Engine.Fonts, game.Engine.Glyphs);
        compositor.RenderScene(canvas, 400, 300, game.Engine.ConsoleBuffer.CaptureScene(), game.Engine.Graphics);
        Assert.Contains(host.Runs, r => r.Cells[0] == Wide);
        Assert.DoesNotContain(host.Runs, r => r.Cells.Any(c => c.StartsWith('a')));
    }

    private sealed class FailingRasterizer : IGlyphRasterizer
    {
        public int Calls { get; private set; }

        public GlyphMask? Rasterize(GlyphRun run)
        {
            Calls++;
            throw new InvalidOperationException("font not ready");
        }
    }

    [Fact]
    public void AHostThatThrowsLeavesTheBoxAndTheCanvasAsTheyWere()
    {
        var host = new FailingRasterizer();
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };

        using SKBitmap first = Draw(glyphs, Wide, SKColors.Red);
        using SKBitmap second = Draw(glyphs, Wide, SKColors.Red);

        Assert.Equal(1, host.Calls);
        Assert.Contains(second.Pixels, p => p != SKColors.Black);
    }

    [Theory]
    [InlineData(ScreenFilterPreset.None)]
    [InlineData(ScreenFilterPreset.WarmPaper)]
    public void AFrameThatFailsHalfWayLeavesTheCanvasAsItWas(ScreenFilterPreset preset)
    {
        using var pipeline = new ScreenFilterPipeline { Options = new ScreenFilterOptions(preset) };
        using var bitmap = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(bitmap);
        var box = new LetterboxRect(0f, 0f, 64f, 64f, 2f);
        int saves = canvas.SaveCount;
        SKCanvas? drawn = null;
        int drawnSaves = 0;
        SKMatrix drawnMatrix = default;

        Assert.Throws<InvalidOperationException>(() => pipeline.RenderWithFilter(canvas, box, 32, 32, 0, scene =>
        {
            drawn = scene;
            throw new InvalidOperationException();
        }));
        pipeline.RenderWithFilter(canvas, box, 32, 32, 0, scene =>
        {
            Assert.Same(drawn, scene);
            drawnSaves = scene.SaveCount;
            drawnMatrix = scene.TotalMatrix;
        });

        Assert.Equal(saves, canvas.SaveCount);
        Assert.Equal(2, drawnSaves - saves + 1);
        Assert.Equal(SKMatrix.CreateScale(2f, 2f), drawnMatrix);
    }

    [Theory]
    [InlineData(100_000f, 0f)]
    [InlineData(2e9f, 0f)]
    [InlineData(20f, 1e6f)]
    public void APictureTooLargeToKeepIsNotAskedFor(float size, float outline)
    {
        var host = new BlockRasterizer(answers: false);
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };
        using var bitmap = new SKBitmap(100, 40);
        using var canvas = new SKCanvas(bitmap);

        glyphs.DrawText(canvas, Wide, 0, 0, size, "MS Gothic", FontStyleFlags.Regular, SKColors.White,
            outlineColor: SKColors.Blue, outlineWidth: outline);

        Assert.All(host.Runs, r => Assert.True(r.OutlineWidth == 0f && r.FontSize == 20f));
    }

    [Fact]
    public void RotatedCanvasDoesNotSnapHostGlyphAgainstOrthogonalTranslation()
    {
        var host = new BlockRasterizer();
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };
        using var bitmap = new SKBitmap(new SKImageInfo(80, 60, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        // 90-degree rotation maps local X to device Y; fractional TransX must not shift local X.
        canvas.Translate(50.5f, 10f);
        canvas.RotateDegrees(90f);
        glyphs.DrawText(canvas, Wide, 10f, 0f, Size, "MS Gothic", FontStyleFlags.Regular, SKColors.Red);

        Assert.Single(host.Runs);
        Assert.Equal(SKColors.Black, bitmap.GetPixel(45, 19));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(45, 20));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(45, 39));
        Assert.Equal(SKColors.Black, bitmap.GetPixel(45, 40));
    }
}
