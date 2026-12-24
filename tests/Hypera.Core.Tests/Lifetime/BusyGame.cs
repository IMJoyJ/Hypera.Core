using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.Tests.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Lifetime;

/// <summary>A game and a host that use everything an engine holds for itself: canvases, sprites with animation,
/// sound commands, undo, save states, a recorded and replayed run and a screen filter.</summary>
internal static class BusyGame
{
    private const string Script = """
        @SYSTEM_TITLE
        GCREATE 1, 1024, 1024
        GCLEAR 1, 0xFF112233
        GCREATEFROMFILE 2, "pic.png"
        GSETFONT 1, "MS Gothic", 20
        GDRAWTEXT 1, "文字abc", 1, 1
        GDRAWG 2, 1, 0, 0, 64, 64, 0, 0, 64, 64
        GDRAWSPRITE 1, "PIC", 0, 0
        SPRITECREATE "DYN", 1
        SPRITEANIMECREATE "ANI", 64, 64
        SPRITEANIMEADDFRAME "ANI", 1, 0, 0, 64, 64, 0, 0, 100
        SPRITEANIMEADDFRAME "ANI", 2, 0, 0, 64, 64, 0, 0, 100
        CBGSETG 1, 0, 0, 1
        CBGSETSPRITE "ANI", 0, 0, 2
        SETANIMETIMER 10
        PRINT_IMG "PIC"
        PRINT_IMG "DYN"
        PRINT_IMG "MOVING"
        PRINTL こんにちは、世界。The quick brown fox.
        PLAYSOUND "s.wav"
        PLAYBGM "s.wav"
        INPUT
        GCLEAR 1, 0xFF445566
        GDISPOSE 2
        GCREATE 3, 128, 128
        SPRITEDISPOSE "DYN"
        SPRITECREATE "DYN", 3
        PRINTL again
        INPUT
        GCLEAR 3, 0xFF000000
        INPUT
        """;

    private static readonly Lazy<byte[]> Picture = new(static () =>
    {
        using var bitmap = new SKBitmap(1024, 1024);
        bitmap.Erase(SKColors.Teal);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    });

    private static EmueraEngine Load()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("ERB/SYSTEM.ERB", Script);
        vfs.AddFile("resources/pic.png", Picture.Value);
        vfs.AddFile("resources/sprites.csv", "PIC,pic.png\nMOVING,ANIME,64,64\nMOVING,pic.png,0,0,64,64,0,0,100\nMOVING,pic.png,64,0,64,64,0,0,100\n");
        EmueraEngine engine = EmueraEngine.LoadFromVfs(
            vfs, new HyperaGameLoadOptions { AutoStartSystemFlow = true, RandomSeed = 1 });
        engine.MaxUndoSteps = 3;
        return engine;
    }

    private static void Answer(EmueraEngine engine) =>
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));

    private static void WaitForInput(EmueraEngine engine)
    {
        engine.Step();
        Assert.True(engine.Status == EngineStepStatus.WaitingInput, $"{engine.Status}: {engine.FaultException}");
    }

    private static void Draw(SkiaFrameCompositor compositor, EmueraEngine engine, SKBitmap bitmap)
    {
        using var canvas = new SKCanvas(bitmap);
        compositor.RenderScene(
            canvas, bitmap.Width, bitmap.Height, engine.ConsoleBuffer.CaptureScene(), engine.Graphics, engine.Sprites);
    }

    /// <summary>Plays two engines to their end, disposes all and returns them, so that a caller can hold them.</summary>
    public static (EmueraEngine Live, EmueraEngine Replayed) Play()
    {
        EmueraEngine live = Load();
        EmueraEngine replayed = Load();
        using var bitmap = new SKBitmap(640, 480);
        var filter = new ScreenFilterOptions(ScreenFilterPreset.LcdGrid);

        ReplayTape tape;
        using (var recorder = new ReplayRecorder(live, new ReplayRecordingOptions { KeyframeIntervalInputs = 1 }))
        using (var shared = new SkiaFrameCompositor(live.Fonts, live.Glyphs) { ScreenFilter = filter })
        {
            WaitForInput(live);
            Draw(shared, live, bitmap);
            Answer(live);
            WaitForInput(live);
            Draw(shared, live, bitmap);
            tape = ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
        }

        using (var player = new ReplayPlayer(replayed, tape))
        {
            ReplayRunResult result = player.RunToEnd();
            Assert.True(result.Succeeded, result.Divergence?.Message);
            Assert.True(player.SeekToInputIndex(0).Succeeded, player.LastDivergence?.Message);
        }

        byte[] saved = live.ExportSaveState();
        Answer(live);
        WaitForInput(live);
        Assert.True(live.TryUndo());
        Assert.True(live.ImportSaveState(saved).Succeeded);
        using (var own = new SkiaFrameCompositor { ScreenFilter = filter })
        {
            Draw(own, live, bitmap);
        }

        live.Dispose();
        replayed.Dispose();
        return (live, replayed);
    }
}
