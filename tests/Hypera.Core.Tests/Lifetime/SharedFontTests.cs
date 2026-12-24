using System.Text;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Lifetime;

/// <summary>Engines of one process share the data of their fonts.</summary>
[Collection(nameof(ProcessMemory))]
public sealed class SharedFontTests
{
    private static EmueraEngine Start(MemoryTestVfs vfs)
    {
        EmueraEngine engine = EmueraEngine.LoadFromVfs(vfs, new HyperaGameLoadOptions { AutoStartSystemFlow = true });
        engine.Step();
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        return engine;
    }

    /// <summary>A real font file that no other test holds, because of the bytes at its end.</summary>
    internal static (MemoryTestVfs Vfs, byte[] Font) GameWithItsOwnFont(int padding = 0)
    {
        using SKStreamAsset stream = SKTypeface.Default.OpenStream(out _);
        byte[] original = new byte[stream.Length];
        Assert.Equal(original.Length, stream.Read(original, original.Length));
        byte[] font = [.. original, .. new byte[padding], .. Guid.NewGuid().ToByteArray()];

        var vfs = new MemoryTestVfs();
        vfs.AddFile(original.AsSpan().StartsWith("ttcf"u8) ? "font/shipped.ttc" : "font/shipped.ttf", font);
        vfs.AddFile("ERB/SYSTEM.ERB", "@SYSTEM_TITLE\nSETFONT \"shipped\"\nPRINTL Hello\nINPUT\n");
        return (vfs, font);
    }

    [Fact]
    public void EnginesWithTheSameFontFile_HoldOneCopyUntilTheLastEnds()
    {
        (MemoryTestVfs vfs, byte[] font) = GameWithItsOwnFont();
        EmueraEngine first = Start(vfs);
        EmueraEngine second = Start(vfs);

        // Each engine holds it twice: the registry for Skia, the measurer for HarfBuzz.
        Assert.Equal(4, SharedFontData.UsersOf(font));
        first.Dispose();
        Assert.Equal(2, SharedFontData.UsersOf(font));
        second.Dispose();
        Assert.Equal(0, SharedFontData.UsersOf(font));
    }

    [Fact]
    public void LoadThatIsCancelledAfterTheEngineWasBuilt_GivesItsFontsBack()
    {
        (MemoryTestVfs vfs, byte[] font) = GameWithItsOwnFont();
        using var cancel = new CancellationTokenSource();

        Assert.ThrowsAny<OperationCanceledException>(() => EmueraEngine.LoadFromVfs(vfs, new HyperaGameLoadOptions
        {
            CancellationToken = cancel.Token,
            Progress = new At(96, cancel.Cancel),
        }));

        Assert.Equal(0, SharedFontData.UsersOf(font));
    }

    private sealed class At(int percent, Action reached) : IProgress<GameLoadProgress>
    {
        public void Report(GameLoadProgress value)
        {
            if (value.Percent == percent)
            {
                reached();
            }
        }
    }

    // With its own font, each engine that ends here also purges Skia's glyph cache under the others.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManyEnginesAtOnce_LayOutAndDrawMissingGlyphsEmojiAndPrivateCharactersAlike(bool ownFont)
    {
        string[] parts = ["a", "bc ", "é", "漢字", "𠮷", "\uFFFD", "\U0001F600", "\uE000", "☃♥", "─", " "];
        var random = new Random(1);
        var script = new StringBuilder("@SYSTEM_TITLE\n");
        if (ownFont)
        {
            script.Append("SETFONT \"shipped\"\n");
        }

        for (int line = 0; line < 6; line++)
        {
            script.Append("PRINTL ");
            for (int i = 0; i < 200; i++)
            {
                script.Append(parts[random.Next(parts.Length)]);
            }

            script.Append('\n');
        }

        MemoryTestVfs vfs = ownFont ? GameWithItsOwnFont().Vfs : new MemoryTestVfs();
        vfs.AddFile("ERB/SYSTEM.ERB", script.Append("INPUT\n").ToString());

        (string Layout, byte[] Picture) Show()
        {
            using EmueraEngine engine = Start(vfs);
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
            using var bitmap = new SKBitmap(640, 200);
            using var canvas = new SKCanvas(bitmap);
            compositor.RenderScene(canvas, bitmap.Width, bitmap.Height, scene, engine.Graphics, engine.Sprites);
            string layout = string.Join('\n', scene.VisibleLines.Select(line =>
                string.Join(' ', line.Parts.Select(part => $"{part.Text}|{part.Width:R}"))));
            return (layout, bitmap.GetPixelSpan().ToArray());
        }

        (string layout, byte[] picture) = Show();
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            (string Layout, byte[] Picture) shown = Show();
            Assert.Equal(layout, shown.Layout);
            Assert.Equal(picture, shown.Picture);
        });
    }

}
