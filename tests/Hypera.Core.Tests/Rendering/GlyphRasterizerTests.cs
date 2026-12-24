using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using SkiaSharp;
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
        using var glyphs = new GlyphMeasurer(fonts) { Rasterizer = host };
        string Character(int i) => char.ConvertFromUtf32(0x100000 + i);

        for (int i = 0; i < 20_000; i++)
        {
            // Sixteen times the size, so that 20,000 of them are far more than the limit.
            using var bitmap = new SKBitmap(64, 64);
            using var canvas = new SKCanvas(bitmap);
            canvas.Scale(4);
            glyphs.DrawText(canvas, Character(i), 0, 0, Size, "MS Gothic", FontStyleFlags.Regular, SKColors.White);
            Assert.True(glyphs.GlyphMaskBytes <= GlyphMeasurer.MaxGlyphMaskBytes);
        }

        Assert.Equal(20_000, host.Runs.Count);
        using SKBitmap recent = Draw(glyphs, Character(19_999), SKColors.White);
        using SKBitmap old = Draw(glyphs, Character(0), SKColors.White);
        Assert.Equal(20_002, host.Runs.Count);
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
}
