using System.Buffers.Binary;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.Tests.Compiler;
using Hypera.Tests.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Rendering;

public sealed class ScreenEffectTests
{
    private const string RedBackground = """
        GCREATE 5, 4, 4
        GCLEAR 5, 0xFFFF0000
        SPRITECREATE "BG", 5
        SETBGIMAGE BG, 3
        """;

    private static EmueraEngine Run(string body)
    {
        EmueraEngine engine = Create(body);
        Step(engine);
        Assert.True(engine.Status != EngineStepStatus.Faulted, engine.FaultException?.ToString());
        return engine;
    }

    private static EmueraEngine Create(string body)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "@MAIN\n" + body + "\n");
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        return engine;
    }

    private static void Step(EmueraEngine engine)
    {
        for (int i = 0; i < 20 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    private static void Continue(EmueraEngine engine, long input = 0)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: input));
        Step(engine);
    }

    private static SKBitmap Render(EmueraEngine engine, long nowMs = 0)
    {
        return Render(engine, engine.ConsoleBuffer.CaptureScene(elapsedAnimationMs: nowMs));
    }

    private static SKBitmap Render(EmueraEngine engine, ConsoleScene scene)
    {
        int width = scene.Viewport.LogicalWidth;
        int height = scene.Viewport.LogicalHeight;
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
        using var canvas = new SKCanvas(bitmap);
        compositor.RenderScene(canvas, width, height, scene, engine.Graphics, engine.Sprites);
        return bitmap;
    }

    private static int CountPixels(SKBitmap bitmap, SKColor color) => bitmap.Pixels.Count(p => p == color);

    private static List<ConsoleRenderPart> TextParts(EmueraEngine engine) =>
        engine.ConsoleBuffer.CaptureScene().VisibleLines
            .SelectMany(l => l.Parts)
            .Where(p => p.Kind == ConsolePartKind.Text)
            .ToList();

    [Fact]
    public void Overlay_MovesFromCurrentStateToTargetAndCoversThePicture()
    {
        using EmueraEngine engine = Create("""
            HPR_OVERLAY 0xFF0000, 200, 1000
            INPUT
            HPR_OVERLAY 0x000000, 0, 400
            INPUT
            HPR_OVERLAY 0x0000FF, 255, 0
            INPUT
            """);
        engine.ElapsedAnimationMs = 5000;
        Step(engine);

        Assert.Equal(new SKColor(0, 0, 0), Render(engine, 5000).GetPixel(400, 300));
        Assert.Equal(new SKColor(100, 0, 0), Render(engine, 5500).GetPixel(400, 300));
        Assert.Equal(new SKColor(200, 0, 0), Render(engine, 9000).GetPixel(400, 300));
        Assert.True(engine.ConsoleBuffer.CaptureScene().HasActiveTransition(5999));
        Assert.False(engine.ConsoleBuffer.CaptureScene().HasActiveTransition(6000));

        // Interrupted half way: the fade out starts from what is on screen and keeps its colour.
        engine.ElapsedAnimationMs = 5500;
        Continue(engine);
        ColorTransition fadeOut = engine.ConsoleBuffer.Overlay!;
        Assert.Equal(new ColorTransition(0xFF000064u, 0xFF000000u, 5500, 400), fadeOut);
        Assert.Equal(0xFF000032u, fadeOut.Evaluate(5700));

        Continue(engine);
        Assert.Equal(new SKColor(0, 0, 255), Render(engine).GetPixel(400, 300));
    }

    [Fact]
    public void TextBackground_CoversOnlyTextPrintedWhileItIsOn()
    {
        using EmueraEngine engine = Run("""
            PRINT "    "
            HPR_TEXT_BGCOLOR 0x00FF00, 255
            PRINT "    "
            HPR_TEXT_BGCOLOR 0x00FF00, 0
            PRINTL "    "
            INPUT
            """);

        List<ConsoleRenderPart> parts = TextParts(engine);
        Assert.Equal([0u, 0x00FF00FFu, 0u], parts.Select(p => p.BackgroundRgba));

        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        int top = (int)ConsoleHitTester.ComputeVisibleLineTops(scene)[0];
        using SKBitmap bitmap = Render(engine);
        SKColor BetweenTheQuotes(int part) => bitmap.GetPixel((int)(parts[part].X + (parts[part].Width / 2)), top + 2);
        Assert.Equal(new SKColor(0, 0, 0), BetweenTheQuotes(0));
        Assert.Equal(new SKColor(0, 255, 0), BetweenTheQuotes(1));
        Assert.Equal(new SKColor(0, 0, 0), BetweenTheQuotes(2));
    }

    [Fact]
    public void TextOutline_AddsColourAroundGlyphsWithoutMovingThem()
    {
        using EmueraEngine plain = Run("PRINTL HHHH\nINPUT");
        using EmueraEngine outlined = Run("HPR_TEXT_OUTLINE 0xFF0000, 2\nPRINTL HHHH\nINPUT");
        using EmueraEngine off = Run("HPR_TEXT_OUTLINE 0xFF0000, 2\nHPR_TEXT_OUTLINE 0, 0\nPRINTL HHHH\nINPUT");

        using SKBitmap before = Render(plain);
        using SKBitmap after = Render(outlined);
        using SKBitmap disabled = Render(off);
        var red = new SKColor(255, 0, 0);

        Assert.Equal(0, CountPixels(before, red));
        Assert.True(CountPixels(after, red) > 50);
        Assert.Equal(before.Pixels, disabled.Pixels);
        Assert.Equal(TextParts(plain)[0].Width, TextParts(outlined)[0].Width);
        Assert.DoesNotContain("hpr", off.ConsoleBuffer.CaptureScene().VisibleLines[0].RawHtml);
    }

    [Theory]
    [InlineData("HTML_PRINT \"<b>AB</b>\"")]
    [InlineData("HTML_PRINT \"<b>AB</b>\", 1\nPRINTL")]
    [InlineData("HTML_PRINT \"<div width='500' height='200'>AB</div>\"")]
    [InlineData("PRINTBUTTON \"AB\", 1\nPRINTL")]
    [InlineData("PRINTPLAINFORM AB\nPRINTL")]
    public void TextEffects_ApplyToEveryWayOfPrintingText(string print)
    {
        using EmueraEngine engine = Run("HPR_TEXT_OUTLINE 0x0000FF, 3\nHPR_TEXT_BGCOLOR 0x102030, 128\n" + print + "\nINPUT");

        List<ConsoleRenderPart> parts = engine.ConsoleBuffer.CaptureScene().VisibleLines
            .SelectMany(l => l.Parts)
            .SelectMany(p => p.Div is null ? [p] : p.Div.Children.SelectMany(c => c.Parts))
            .ToList();
        ConsoleRenderPart text = Assert.Single(parts);
        Assert.Equal(0x0000FFFFu, text.OutlineColorRgba);
        Assert.Equal(3, text.OutlineWidth);
        Assert.Equal(0x10203080u, text.BackgroundRgba);
    }

    [Fact]
    public void LayerTransform_MovesScalesAndFadesTheBackgroundAtThatDepth()
    {
        using EmueraEngine engine = Run($"""
            {RedBackground}
            INPUT
            HPR_LAYER_TRANSFORM 3, 100, 50, 100, 0, 255
            INPUT
            HPR_LAYER_TRANSFORM 3, 0, 0, 50, 0, 128
            INPUT
            HPR_LAYER_TRANSFORM 3, 0, 0, 100, 90, 255
            INPUT
            HPR_LAYER_TRANSFORM 4, 0, 0, 0, 0, 0
            INPUT
            """);
        var red = new SKColor(255, 0, 0);
        var black = new SKColor(0, 0, 0);
        Assert.Equal(red, Render(engine).GetPixel(5, 5));

        Continue(engine);
        SKBitmap moved = Render(engine);
        Assert.Equal(black, moved.GetPixel(50, 300));
        Assert.Equal(black, moved.GetPixel(400, 25));
        Assert.Equal(red, moved.GetPixel(150, 75));

        Continue(engine);
        SKBitmap scaled = Render(engine);
        Assert.Equal(black, scaled.GetPixel(100, 300));
        Assert.Equal(new SKColor(128, 0, 0), scaled.GetPixel(400, 300));

        // 800x600 turned a quarter is 600x800.
        Continue(engine);
        SKBitmap turned = Render(engine);
        Assert.Equal(black, turned.GetPixel(50, 300));
        Assert.Equal(red, turned.GetPixel(400, 5));

        // Another depth is left alone.
        Continue(engine);
        Assert.Equal(turned.Pixels, Render(engine).Pixels);
    }

    [Fact]
    public void Overlay_ReachesItsTargetAtOnceWhenTheHostNeverDrivesTheClock()
    {
        using EmueraEngine engine = Run($"""
            {RedBackground}
            HPR_OVERLAY 0, 255, 500
            INPUT
            HPR_OVERLAY 0, 0, 500
            INPUT
            """);
        Assert.Equal(new SKColor(0, 0, 0), Render(engine).GetPixel(400, 300));

        Continue(engine);

        Assert.Equal(new SKColor(255, 0, 0), Render(engine).GetPixel(400, 300));
        Assert.False(engine.ConsoleBuffer.CaptureScene().HasActiveTransition(0));
    }

    [Fact]
    public void Overlay_FadesOnAClockThatStartsAtZero()
    {
        using EmueraEngine engine = Create("HPR_OVERLAY 0xFF0000, 200, 1000\nINPUT");
        engine.ElapsedAnimationMs = 0;
        Step(engine);

        Assert.Equal(new SKColor(100, 0, 0), Render(engine, 500).GetPixel(400, 300));
    }

    [Fact]
    public void Undo_RestoresTheTargetStateOfEveryEffect()
    {
        using EmueraEngine engine = Create($"""
            {RedBackground}
            HPR_LAYER_TRANSFORM 3, 10, 0, 100, 0, 255
            HPR_OVERLAY 0x00FF00, 100, 60000
            HPR_TEXT_BGCOLOR 0x0000FF, 255
            INPUT
            HPR_LAYER_TRANSFORM 3, 90, 0, 100, 0, 255
            HPR_OVERLAY 0xFFFFFF, 255, 0
            HPR_TEXT_BGCOLOR 0, 0
            HPR_TEXT_OUTLINE 0xFF0000, 2
            INPUT
            """);
        Step(engine);
        Continue(engine);

        Assert.True(engine.TryUndo());

        VirtualConsoleBuffer console = engine.ConsoleBuffer;
        Assert.Equal(new ColorTransition(0x00FF0064u, 0x00FF0064u, 0, 0), console.Overlay);
        Assert.Equal(0x0000FFFFu, console.TextBackgroundRgba);
        Assert.Equal(0, console.TextOutlineWidth);
        Assert.Equal(10, console.CaptureScene().BackgroundImages[0].OffsetX);
    }

    [Fact]
    public void SaveState_RoundTripKeepsTargetsAndTextEffects()
    {
        string body = $"""
            {RedBackground}
            HPR_LAYER_TRANSFORM 3, 10, -20, 150, 45, 200
            HPR_OVERLAY 0x00FF00, 100, 60000
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HPR_TEXT_BGCOLOR 0x0000FF, 128
            PRINTL committed
            PRINT pending
            INPUT
            PRINTL after
            INPUT
            """;
        using EmueraEngine source = Run(body);
        using EngineSaveState state = source.CaptureSaveState();
        byte[] hss = SaveStateCodec.Serialize(state);

        using EmueraEngine target = Run(body);
        target.ConsoleBuffer.SetOverlay(0, 0, 0, 0);
        target.ConsoleBuffer.SetTextOutline(0, 0);
        SaveStateRestoreResult result = target.ImportSaveState(hss);

        Assert.True(result.Succeeded, result.ErrorMessage);
        ConsoleScene scene = target.ConsoleBuffer.CaptureScene();
        Assert.Equal(new ColorTransition(0x00FF0064u, 0x00FF0064u, 0, 0), scene.Overlay);
        Assert.Equal(new BackgroundImageLayer("BG", 3, 1f, 10, -20, 150, 45, 200), Assert.Single(scene.BackgroundImages));
        Assert.All(TextParts(target), p => Assert.Equal((0xFF0000FFu, 2, 0x0000FF80u), (p.OutlineColorRgba, p.OutlineWidth, p.BackgroundRgba)));

        Continue(target);
        ConsoleRenderPart after = TextParts(target).Single(p => p.Text == "after");
        Assert.Equal((2, 0x0000FF80u), (after.OutlineWidth, after.BackgroundRgba));
    }

    [Fact]
    public void SaveState_RoundTripKeepsTheEffectsOfAnUnfinishedHtmlLine()
    {
        const string body = "HPR_TEXT_OUTLINE 0xFF0000, 2\nHTML_PRINT \"AB\", 1\nHPR_TEXT_OUTLINE 0, 0\nINPUT\nPRINTL\nINPUT";
        using EmueraEngine source = Run(body);
        using EngineSaveState state = source.CaptureSaveState();

        using EmueraEngine target = Run(body);
        Assert.True(target.ImportSaveState(SaveStateCodec.Serialize(state)).Succeeded);
        Continue(target);

        Assert.Equal(2, TextParts(target).Single(p => p.Text == "AB").OutlineWidth);
    }

    [Fact]
    public void SaveState_FromFormatVersionOne_IsRefusedAsOlderHypera()
    {
        using EmueraEngine engine = Run("INPUT");
        using EngineSaveState state = engine.CaptureSaveState();
        byte[] hss = SaveStateCodec.Serialize(state);
        BinaryPrimitives.WriteUInt16LittleEndian(hss.AsSpan(4, 2), 1);

        SaveStateRestoreResult result = engine.ImportSaveState(hss);

        Assert.False(result.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.UnsupportedFormatVersion, result.FailureReason);
        Assert.Contains("Hypera", result.ErrorMessage);
        foreach (string locale in new[] { "en", "ja", "zh-CN" })
        {
            Assert.Contains("Hypera", HyperaLocalizer.Default.Get("diag.savestate_older_version", locale));
            Assert.Contains("{4}", HyperaLocalizer.Default.Get("diag.runtime_argument_out_of_range", locale));
        }
    }

    [Theory]
    [InlineData("HPR_OVERLAY 0x1000000, 0, 0")]
    [InlineData("HPR_OVERLAY 0, 256, 0")]
    [InlineData("HPR_OVERLAY 0, 0, -1")]
    [InlineData("HPR_TEXT_OUTLINE 0, 17")]
    [InlineData("HPR_TEXT_OUTLINE -1, 1")]
    [InlineData("HPR_TEXT_BGCOLOR 0, 256")]
    [InlineData("HPR_LAYER_TRANSFORM 0, 0, 0, -1, 0, 0")]
    [InlineData("HPR_LAYER_TRANSFORM 0, 0, 0, 100, 0, 256")]
    [InlineData("HPR_AUDIO_FADE 11, 0, 0")]
    [InlineData("HPR_AUDIO_FADE 0, 101, 0")]
    [InlineData("HPR_AUDIO_FADE 0, 0, -1")]
    [InlineData("A = HPR_AUDIO_STATE(11)")]
    [InlineData("A = HPR_AUDIO_STATE(-1)")]
    public void OutOfRangeArgument_FaultsNamingTheInstruction(string statement)
    {
        using EmueraEngine engine = Create(statement);
        Step(engine);

        Assert.Equal(EngineStepStatus.Faulted, engine.Status);
        ArgumentOutOfRangeException fault = Assert.IsType<ArgumentOutOfRangeException>(engine.FaultException);
        Assert.Contains("HPR_", fault.Message);
    }

    [Theory]
    [InlineData("HPR_OVERLAY 0, 0")]
    [InlineData("HPR_OVERLAY")]
    [InlineData("HPR_TEXT_OUTLINE 0, 1, 2")]
    [InlineData("HPR_LAYER_TRANSFORM 0, 0, , 100, 0, 0")]
    [InlineData("HPR_AUDIO_FADE \"a\", 0, 0")]
    [InlineData("A = HPR_AUDIO_STATE()")]
    public void WrongArguments_AreReportedByTheCompiler(string statement)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "@MAIN\n" + statement + "\n");

        CompilationResult result = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: false);
        Assert.Contains(result.Diagnostics, d => d.Code.StartsWith("ERA", StringComparison.Ordinal));

        // Emuera compatibility turns the bad line into a fault that happens when it is reached.
        using EmueraEngine engine = Create(statement);
        Step(engine);
        Assert.Equal(EngineStepStatus.Faulted, engine.Status);
    }

    [Fact]
    public void AudioFade_SetsTheTargetVolumeAndStateReportsPlayingChannels()
    {
        using EmueraEngine engine = Run("""
            PLAYBGM "title.ogg"
            PLAYSOUND "hit.wav", 0, 2
            HPR_AUDIO_FADE 0, 30, 500
            HPR_AUDIO_FADE 3, 40, 500
            PRINTFORML {HPR_AUDIO_STATE(0)}{HPR_AUDIO_STATE(1)}{HPR_AUDIO_STATE(3)}
            INPUT
            """);

        Assert.Equal(30, engine.Audio.GetBgmChannel().Volume);
        Assert.Equal(40, engine.Audio.GetSoundEffectChannel(2).Volume);
        Assert.Equal("101", engine.ConsoleBuffer.GetAllPlainTextLines()[^1]);
    }

    [Fact]
    public void Replay_ReproducesTheAudioStateSeenWhileRecording()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,AudioReplay\nコード,1\nバージョン,1\n");
        vfs.AddFile("erb/Main.erb", "@SYSTEM_TITLE\nPLAYSOUND \"hit.wav\", 0\nINPUT\nPRINTFORML STATE={HPR_AUDIO_STATE(1)}\nQUIT\n");
        var options = new HyperaGameLoadOptions { AutoStartSystemFlow = false };

        byte[] tape;
        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: options))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions());
            host.Engine.StartSystemFlow();
            Step(host.Engine);
            host.Engine.Audio.StopSoundEffect(0); // the sound ran out before the player answered
            Continue(host.Engine);
            recorder.Stop();
            tape = ReplayCodec.Serialize(recorder.BuildTape());
        }

        ReplayTape loaded = ReplayCodec.Deserialize(tape);
        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = loaded.Header.InitialRandomSeed,
            AutoStartSystemFlow = false,
        });
        using var player = new ReplayPlayer(replayHost.Engine, loaded);
        ReplayRunResult run = player.RunToEnd();

        Assert.True(run.Succeeded, run.Divergence?.Message);
        Assert.Contains("STATE=0", replayHost.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Theory]
    [InlineData("HPR_TEXT_BGCOLOR 0x0000FF, 255", "FONTBOLD\nPRINT bold\nPRINTL  next")]
    [InlineData("HPR_TEXT_OUTLINE 0xFF0000, 16", "PRINTL Ayg dqb\nPRINTL Ayg dqb\nPRINTL Ayg dqb")]
    [InlineData("HPR_TEXT_OUTLINE 0xFF0000, 8", "PRINTL 漢字の表示\nPRINTL 漢字の表示")]
    [InlineData("HPR_TEXT_OUTLINE 0xFF0000, 8", "PRINTL [1] gggg  [2] jjjj\nPRINTL [3] dddd  [4] bbbb")]
    [InlineData("HPR_TEXT_OUTLINE 0xFF0000, 8", "PRINT gggg\nSETCOLOR 0x00FF00\nPRINT_RECT 100\nSETCOLOR 0xFFFF00\nPRINTL dddd\nPRINTL bbbb")]
    [InlineData("HPR_TEXT_OUTLINE 0xFF0000, 8", "HTML_PRINT \"<div rect='0,0,300,100'>gggg<br>dddd<br>bbbb</div>\"")]
    [InlineData("HPR_TEXT_OUTLINE 0xFF0000, 8", "HTML_PRINT_ISLAND \"gggg<br>dddd<br>bbbb\"")]
    public void TextEffects_NeverCoverTheLettersOfOtherText(string effect, string print)
    {
        string body = "SETCOLOR 0xFFFF00\n" + print + "\nINPUT";
        using EmueraEngine plainEngine = Run(body);
        using SKBitmap plain = Render(plainEngine);
        using EmueraEngine engine = Run(effect + "\n" + body);
        using SKBitmap decorated = Render(engine);

        AssertKept(plain, decorated, SKColors.Yellow);
        if (print.Contains("PRINT_RECT", StringComparison.Ordinal))
        {
            Assert.Contains(SKColors.Lime, plain.Pixels);
        }

        Assert.NotEqual(plain.Pixels, decorated.Pixels);
    }

    [Fact]
    public void TextBackground_NeverCoversTheLettersPrintedBeforeIt()
    {
        const string body = "FONTSTYLE 3\nPRINT bold\nSETCOLOR 0xFFFF00\nFONTSTYLE 0\nPRINTL  next\nINPUT";
        using EmueraEngine plainEngine = Run(body);
        using SKBitmap plain = Render(plainEngine);
        using EmueraEngine engine = Run("HPR_TEXT_BGCOLOR 0x0000FF, 255\n" + body);
        using SKBitmap decorated = Render(engine);

        AssertKept(plain, decorated, new SKColor(0xC0, 0xC0, 0xC0));
    }

    [Theory]
    [InlineData("HTML_PRINT \"<div rect='0,0,300,100'>gggg</div>\"", 0xFFFFFF00u)]
    [InlineData("HTML_PRINT \"<img src='G' height='200' width='400'>\"", 0xFF00FF00u)]
    public void TextOutline_DoesNotPaintOverAPictureOrBoxOfALaterLine(string later, uint color)
    {
        string body = "GCREATE 5, 4, 4\nGCLEAR 5, 0xFF00FF00\nSPRITECREATE \"G\", 5\nSETCOLOR 0xFFFF00\n" +
                      "PRINTL Ayg dqb\n" + later + "\nINPUT";
        using EmueraEngine plainEngine = Run(body);
        using SKBitmap plain = Render(plainEngine);
        using EmueraEngine engine = Run("HPR_TEXT_OUTLINE 0xFF0000, 16\n" + body);
        using SKBitmap decorated = Render(engine);

        AssertKept(plain, decorated, new SKColor(color));
    }

    [Fact]
    public void TextEffects_KeepTheHoveredButtonAndTheTooltipReadable()
    {
        const string body = "SETCOLOR 0x00FFFF\nPRINTL [1] gggg\nPRINTL [2] jjjj\nPRINTL [3] dddd\nINPUT";

        SKBitmap Hovered(string effect)
        {
            using EmueraEngine engine = Run(effect + body);
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            var buttons = scene.VisibleLines.SelectMany(l => l.Parts).Where(p => p.Button is not null).ToList();
            scene = scene with
            {
                HoveredButton = buttons[1].Button,
                Tooltip = scene.Tooltip with { ActiveText = "tooltip", AnchorX = 0, AnchorY = 0, ForeColorRgba = 0x00FF00FFu },
            };
            return Render(engine, scene);
        }

        using SKBitmap plain = Hovered("");
        using SKBitmap decorated = Hovered("HPR_TEXT_OUTLINE 0xFF0000, 8\nHPR_TEXT_BGCOLOR 0x0000FF, 255\n");

        AssertKept(plain, decorated, SKColors.Aqua);
        AssertKept(plain, decorated, SKColors.Yellow);
        AssertKept(plain, decorated, SKColors.Lime);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(0, 2)]
    public void HtmlPrintWithoutNewLine_TextAfterADivFollowsTheEffectAtThatTime(int atOpen, int atClose)
    {
        using EmueraEngine engine = Run("INPUT");
        VirtualConsoleBuffer console = engine.ConsoleBuffer;
        console.SetTextOutline(0xFF0000, atOpen);
        console.HtmlPrint("<div rect='0,0,200,50'>XY", noNewLine: true);
        console.SetTextOutline(0xFF0000, atClose);
        console.HtmlPrint("AB</div>CD", noNewLine: true);
        console.Print("EF");
        console.NewLine();

        Assert.Equal(atClose, TextParts(engine).Single(p => p.Text == "CD").OutlineWidth);
        Assert.Equal(atClose, TextParts(engine).Single(p => p.Text == "EF").OutlineWidth);
    }

    [Fact]
    public void TextOutline_StaysUnderAPictureDrawnLaterAndOverAPictureDrawnEarlier()
    {
        const string image = "GCREATE 5, 4, 4\nGCLEAR 5, 0xFF00FF00\nSPRITECREATE \"G\", 5\n";

        // The second line's picture reaches up over the first line's text.
        string covered = image + "PRINTL gggg\nHTML_PRINT \"<img src='G' ypos='-200' height='400' width='400'>\"\nINPUT";
        using EmueraEngine coveredPlainEngine = Run(covered);
        using SKBitmap coveredPlain = Render(coveredPlainEngine);
        using EmueraEngine coveredEngine = Run("HPR_TEXT_OUTLINE 0xFF0000, 8\n" + covered);
        using SKBitmap top = Render(coveredEngine);
        AssertKept(coveredPlain, top, SKColors.Lime);

        // The first line's picture reaches down behind the second line's text.
        string behind = image + "HTML_PRINT \"<img src='G' height='200' width='400'>\"\nPRINTL gggg\nINPUT";
        using EmueraEngine behindPlainEngine = Run(behind);
        using SKBitmap behindPlain = Render(behindPlainEngine);
        using EmueraEngine behindEngine = Run("HPR_TEXT_OUTLINE 0xFF0000, 8\n" + behind);
        using SKBitmap under = Render(behindEngine);
        Assert.True(CountPixels(under, SKColors.Lime) < CountPixels(behindPlain, SKColors.Lime));
    }

    [Fact]
    public void HtmlPrintWithoutNewLine_LeavesTheScriptsTagsOpen()
    {
        using EmueraEngine engine = Run("""
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HTML_PRINT "<font color='yellow'>", 1
            HTML_PRINT "AB", 1
            HPR_TEXT_OUTLINE 0, 0
            HTML_PRINT "CD", 1
            PRINT EF
            HTML_PRINT "</font>", 1
            HTML_PRINT "GH", 1
            PRINTL
            INPUT
            """);

        Assert.Equal((0xFFFF00FFu, 2), Look(engine, "AB"));
        Assert.Equal((0xFFFF00FFu, 0), Look(engine, "CD"));
        Assert.Equal(0, Look(engine, "EF").Width);
        Assert.Equal((0xC0C0C0FFu, 0), Look(engine, "GH"));
    }

    [Theory]
    [InlineData("HTML_PRINT \"<font color='yellow'>A\", 1\nHTML_PRINT \"B</font>\", 1", "AB")]
    [InlineData("HTML_PRINT \"<font color=\", 1\nHTML_PRINT \"'yellow'>AB</font>\", 1", "AB")]
    public void HtmlPrintWithoutNewLine_KeepsTagsSplitAcrossCalls(string prints, string text)
    {
        using EmueraEngine engine = Run("HPR_TEXT_OUTLINE 0xFF0000, 2\n" + prints + "\nPRINTL\nINPUT");

        Assert.Equal((0xFFFF00FFu, 2), Look(engine, text));
    }

    [Fact]
    public void HtmlPrintWithoutNewLine_EffectTurnedOffInsideADivDoesNotReachLaterText()
    {
        using EmueraEngine engine = Run("""
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HTML_PRINT "<div rect='0,0,200,50'>XY", 1
            HPR_TEXT_OUTLINE 0, 0
            HTML_PRINT "AB", 1
            HTML_PRINT "</div>", 1
            PRINTL
            INPUT
            """);
        ConsoleRenderPart div = engine.ConsoleBuffer.CaptureScene().VisibleLines
            .SelectMany(l => l.Parts).Single(p => p.Div is not null);
        var parts = div.Div!.Children.SelectMany(l => l.Parts).ToList();

        Assert.Equal(2, parts.Single(p => p.Text == "XY").OutlineWidth);
        Assert.Equal(0, parts.Single(p => p.Text == "AB").OutlineWidth);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HtmlPrintWithoutNewLine_ScriptsReadBackWhatTheyWrote(bool effects)
    {
        const string written = "<font color='yellow'>AB</font>";
        using EmueraEngine engine = Run("INPUT");
        VirtualConsoleBuffer console = engine.ConsoleBuffer;
        console.SetTextOutline(0xFF0000, effects ? 2 : 0);
        console.SetTextBackground(0x0000FF, effects ? (byte)255 : (byte)0);

        void Print()
        {
            foreach (string fragment in new[] { "<font color='yellow'>", "AB", "</font>" })
            {
                console.HtmlPrint(fragment, noNewLine: true);
            }
        }

        static IEnumerable<object> Looks(ConsoleLine line) =>
            line.Parts.Select(p => (object)(p.Text, p.X, p.ColorRgba, p.OutlineWidth, p.BackgroundRgba));

        Print();
        ConsoleLine pending = console.CaptureScene().VisibleLines[^1];
        Assert.Equal(written, console.HtmlPopPrintingStr());

        Print();
        console.NewLine();
        Assert.Equal(written, console.HtmlGetPrintedStr());
        Assert.Equal(Looks(pending), Looks(console.CaptureScene().VisibleLines[^1]));
    }

    [Fact]
    public void SaveState_KeepsTheEffectsOfAPendingHtmlFragment()
    {
        using EmueraEngine source = Run("INPUT");
        source.ConsoleBuffer.SetTextOutline(0xFF0000, 2);
        source.ConsoleBuffer.HtmlPrint("AB", noNewLine: true);
        source.ConsoleBuffer.SetTextOutline(0, 0);
        using EngineSaveState state = source.CaptureSaveState();
        using EmueraEngine target = Run("INPUT");

        Assert.True(target.ImportSaveState(SaveStateCodec.Serialize(state)).Succeeded);

        Assert.Equal(2, TextParts(target).Single(p => p.Text == "AB").OutlineWidth);
        Assert.Equal("AB", target.ConsoleBuffer.HtmlPopPrintingStr());

        source.ConsoleBuffer.NewLine();
        using EngineSaveState committed = source.CaptureSaveState();
        Assert.True(target.ImportSaveState(SaveStateCodec.Serialize(committed)).Succeeded);
        Assert.Equal(2, TextParts(target).Single(p => p.Text == "AB").OutlineWidth);
        Assert.Equal("AB", target.ConsoleBuffer.HtmlGetPrintedStr());
    }

    [Fact]
    public void SaveState_WithInvalidTextInItsMetadataIsRefused()
    {
        using EmueraEngine engine = Run("INPUT");
        using EngineSaveState state = engine.CaptureSaveState();
        byte[] hss = SaveStateCodec.Serialize(state);
        int name = hss.AsSpan().IndexOf("\"gameTitle\":\""u8);
        Assert.True(name >= 0);
        int fingerprint = hss.AsSpan().IndexOf("\"moduleFingerprint\":\""u8) + "\"moduleFingerprint\":\""u8.Length;
        hss[fingerprint] = 0xFF;

        foreach (Stream stream in new Stream[] { new MemoryStream(hss), new ForwardOnlyStream(hss) })
        {
            SaveStateRestoreResult result = engine.ImportSaveState(stream);

            Assert.False(result.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.InvalidFormat, result.FailureReason);
        }
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private static (uint Color, int Width) Look(EmueraEngine engine, string text)
    {
        ConsoleRenderPart part = TextParts(engine).Single(p => p.Text == text);
        return (part.ColorRgba, part.OutlineWidth);
    }

    private static void AssertKept(SKBitmap plain, SKBitmap decorated, SKColor color)
    {
        SKColor[] before = plain.Pixels;
        SKColor[] after = decorated.Pixels;
        Assert.Contains(color, before);
        Assert.Empty(before.Where((p, i) => p == color && after[i] != color));
    }
}
