using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.Tests.Plugins;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Rendering;

public sealed class PrintImgRectSpaceTests
{
    private static EmueraEngine Run(string body)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "@MAIN\n" + body + "\n");
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        for (int i = 0; i < 20 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }

        Assert.True(engine.Status != EngineStepStatus.Faulted, engine.FaultException?.ToString());
        return engine;
    }

    private static SKBitmap Render(EmueraEngine engine)
    {
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        int width = scene.Viewport.LogicalWidth;
        int height = scene.Viewport.LogicalHeight;
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
        using var canvas = new SKCanvas(bitmap);
        compositor.RenderScene(canvas, width, height, scene, engine.Graphics, engine.Sprites);
        return bitmap;
    }

    [Fact]
    public void InlineMixedPrint_EmitsVisibleImageRectSpacePartsAndAdvancesCursor()
    {
        const string body = """
            GCREATE 1, 20, 20
            GCLEAR 1, 0xFF0000FF
            SPRITECREATE "sprite", 1
            SETCOLOR 0x00FF00
            PRINT A
            PRINT_RECT 100
            PRINT_SPACE 200
            PRINT_IMG "sprite"
            PRINTL B
            """;

        using EmueraEngine engine = Run(body);
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        ConsoleLine line = Assert.Single(scene.VisibleLines);

        ConsoleRenderPart textA = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.Text && p.Text == "A");
        ConsoleRenderPart rect = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.RectShape);
        ConsoleRenderPart space = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.SpaceShape);
        ConsoleRenderPart img = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.Image);
        ConsoleRenderPart textB = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.Text && p.Text == "B");

        int fontSize = engine.Options.FontSize;
        Assert.Equal(fontSize, rect.Width, precision: 2);
        Assert.Equal(fontSize, rect.Height, precision: 2);
        Assert.Equal(0x00FF00FFu, rect.ColorRgba);
        Assert.Equal(fontSize * 2f, space.Width, precision: 2);
        Assert.Equal("sprite", img.ImageSrc);

        Assert.True(rect.X >= textA.X + textA.Width - 0.01f);
        Assert.True(space.X >= rect.X + rect.Width - 0.01f);
        Assert.True(img.X >= space.X + space.Width - 0.01f);
        Assert.True(textB.X >= img.X + img.Width - 0.01f);

        using SKBitmap bitmap = Render(engine);
        Assert.Contains(SKColors.Lime, bitmap.Pixels);
        Assert.Contains(SKColors.Blue, bitmap.Pixels);
    }

    [Fact]
    public void PrintImg_PreservesSrcbSrcmPxUnitsAndAspectRatioDefaults()
    {
        const string body = """
            GCREATE 1, 40, 20
            GCLEAR 1, 0xFFFF0000
            SPRITECREATE "wide", 1
            GCREATE 2, 40, 20
            GCLEAR 2, 0xFF00FF00
            SPRITECREATE "wide_hover", 2
            GCREATE 3, 40, 20
            GCLEAR 3, 0xFF0000FF
            SPRITECREATE "wide_map", 3
            PRINT_IMG "wide", "wide_hover", "wide_map", 200, , 5px
            PRINTL
            PRINT_IMG "wide", , , 30px, 50px, -4px
            PRINTL
            """;

        using EmueraEngine engine = Run(body);
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        int fontSize = engine.Options.FontSize;

        ConsoleRenderPart first = Assert.Single(scene.VisibleLines[0].Parts, static p => p.Kind == ConsolePartKind.Image);
        Assert.Equal("wide", first.ImageSrc);
        Assert.Equal("wide_hover", first.ImageSrcHover);
        Assert.Equal("wide_map", first.ImageSrcMap);
        Assert.Equal(fontSize * 2f, first.Height, precision: 2);
        Assert.Equal(fontSize * 4f, first.Width, precision: 2);
        Assert.Equal(5f, first.YOffset, precision: 2);

        ConsoleRenderPart second = Assert.Single(scene.VisibleLines[1].Parts, static p => p.Kind == ConsolePartKind.Image);
        Assert.Equal("wide", second.ImageSrc);
        Assert.Null(second.ImageSrcHover);
        Assert.Null(second.ImageSrcMap);
        Assert.Equal(30f, second.Height, precision: 2);
        Assert.Equal(50f, second.Width, precision: 2);
        Assert.Equal(-4f, second.YOffset, precision: 2);
    }

    [Fact]
    public void PrintRectAndPrintSpace_SupportSingleArgHeightPxUnitsAndNegativeSpace()
    {
        const string body = """
            PRINT_RECT 200
            PRINTL
            PRINT_RECT 50px
            PRINTL
            PRINT_RECT 10px, 4px, 30px, 12px
            PRINTL
            PRINT A
            PRINT_SPACE 200
            PRINT_SPACE -100
            PRINTL B
            """;

        using EmueraEngine engine = Run(body);
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        int fontSize = engine.Options.FontSize;

        ConsoleRenderPart rectPercent = Assert.Single(scene.VisibleLines[0].Parts, static p => p.Kind == ConsolePartKind.RectShape);
        Assert.Equal(fontSize * 2f, rectPercent.Width, precision: 2);
        Assert.Equal(fontSize, rectPercent.Height, precision: 2);

        ConsoleRenderPart rectPx = Assert.Single(scene.VisibleLines[1].Parts, static p => p.Kind == ConsolePartKind.RectShape);
        Assert.Equal(50f, rectPx.Width, precision: 2);
        Assert.Equal(fontSize, rectPx.Height, precision: 2);

        ConsoleRenderPart rect4 = Assert.Single(scene.VisibleLines[2].Parts, static p => p.Kind == ConsolePartKind.RectShape);
        Assert.Equal(10f, rect4.X, precision: 2);
        Assert.Equal(4f, rect4.YOffset, precision: 2);
        Assert.Equal(30f, rect4.Width, precision: 2);
        Assert.Equal(12f, rect4.Height, precision: 2);

        ConsoleRenderPart textA = Assert.Single(scene.VisibleLines[3].Parts, static p => p.Kind == ConsolePartKind.Text && p.Text == "A");
        ConsoleRenderPart textB = Assert.Single(scene.VisibleLines[3].Parts, static p => p.Kind == ConsolePartKind.Text && p.Text == "B");
        Assert.Equal(textA.X + textA.Width + fontSize, textB.X, precision: 2);
    }

    [Fact]
    public void HtmlPopPrintingStrAndHtmlGetPrintedStr_IncludeImgRectAndSpaceMarkup()
    {
        const string body = """
            PRINT_IMG "hero", "hero_b", "hero_m", 100, 120px, 2px
            PRINT_RECT 100
            PRINT_SPACE -50
            RESULTS:1 = %HTML_POPPRINTINGSTR()%
            PRINT_IMG "hero"
            PRINT_RECT 10px, 0, 20px, 15px
            PRINT_SPACE 30px
            PRINTL
            RESULTS:2 = %HTML_GETPRINTEDSTR(0)%
            """;

        using EmueraEngine engine = Run(body);
        VariableStore vars = engine.RequireVariableStore();
        Span<string> results = vars.GetStrSpan(vars.ResultsSlotId);

        string popped = results[1];
        Assert.Contains("<img src='hero' srcb='hero_b' srcm='hero_m' height='100' width='120px' ypos='2px'>", popped, StringComparison.Ordinal);
        Assert.Contains("<shape type='rect' param='0,0,100,100'", popped, StringComparison.Ordinal);
        Assert.Contains("<shape type='space' param='-50'>", popped, StringComparison.Ordinal);

        string printed = results[2];
        Assert.Contains("<img src='hero'>", printed, StringComparison.Ordinal);
        Assert.Contains("<shape type='rect' param='10px,0,20px,15px'", printed, StringComparison.Ordinal);
        Assert.Contains("<shape type='space' param='30px'>", printed, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveStateRoundTrip_PreservesPrintImgPrintRectAndPrintSpace()
    {
        const string body = """
            GCREATE 1, 16, 16
            GCLEAR 1, 0xFF112233
            SPRITECREATE "gem", 1
            SETCOLOR 0xFF00FF
            PRINT A
            PRINT_RECT 100
            PRINT_SPACE 50
            PRINT_IMG "gem"
            PRINTL B
            INPUT
            """;

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", "@MAIN\n" + body + "\n");
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);

        using var first = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        first.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        first.Step(500_000);
        byte[] saved = first.ExportSaveState();

        using var restored = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        SaveStateRestoreResult result = restored.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);

        ConsoleScene scene = restored.ConsoleBuffer.CaptureScene();
        ConsoleLine line = Assert.Single(scene.VisibleLines);
        Assert.Contains(line.Parts, static p => p.Kind == ConsolePartKind.RectShape);
        Assert.Contains(line.Parts, static p => p.Kind == ConsolePartKind.SpaceShape);
        Assert.Contains(line.Parts, static p => p.Kind == ConsolePartKind.Image && p.ImageSrc == "gem");
    }

    [Fact]
    public void SkipDisp_SkipsPrintImgPrintRectAndPrintSpace()
    {
        const string body = """
            SKIPDISP 1
            PRINT_IMG "hero"
            PRINT_RECT 100
            PRINT_SPACE 100
            SKIPDISP 0
            PRINTL ok
            """;

        using EmueraEngine engine = Run(body);
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        ConsoleLine line = Assert.Single(scene.VisibleLines);
        Assert.DoesNotContain(line.Parts, static p => p.Kind is ConsolePartKind.Image or ConsolePartKind.RectShape or ConsolePartKind.SpaceShape);
        Assert.Equal("ok", line.PlainText);
    }

    [Fact]
    public void PluginWrap_CanInterceptAndModifyPrintImgAndPrintSpaceViaBuiltinInstructionWindow()
    {
        using var kit = new LinkerTestKit();
        PluginPackage plugin = kit.Plugin(
            "alice.wrap",
            """
            @ON_IMG(SRC, SRCB, SRCM, H, W, Y)
            #DIMS SRC
            #DIMS SRCB
            #DIMS SRCM
            #DIM H
            #DIM W
            #DIM Y
            HPR_CALL_BASE SRC + "_alt", SRCB, SRCM, H, W * 2, Y

            @ON_SPACE(W)
            #DIM W
            HPR_CALL_BASE W + 50
            """,
            wraps: ["PRINT_IMG=ON_IMG", "PRINT_SPACE=ON_SPACE"]);

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", """
            @MAIN
            PRINT_IMG "hero", "hero_b", "hero_m", 100, 150, 10
            PRINT_SPACE 100
            PRINTL
            """);
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = false,
            Plugins = [plugin],
        });
        host.Engine.PushEntryFrame(host.Engine.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        host.Engine.Step(500_000);
        Assert.Null(host.Engine.FaultException);

        ConsoleScene scene = host.Engine.ConsoleBuffer.CaptureScene();
        ConsoleLine line = Assert.Single(scene.VisibleLines);
        int fontSize = host.Engine.Options.FontSize;

        ConsoleRenderPart img = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.Image);
        Assert.Equal("hero_alt", img.ImageSrc);
        Assert.Equal("hero_b", img.ImageSrcHover);
        Assert.Equal("hero_m", img.ImageSrcMap);
        Assert.Equal(fontSize * 3f, img.Width, precision: 2);

        ConsoleRenderPart space = Assert.Single(line.Parts, static p => p.Kind == ConsolePartKind.SpaceShape);
        Assert.Equal(fontSize * 1.5f, space.Width, precision: 2);
    }

    [Fact]
    public void LegacyOpcodes_PrintImgAndPrintShape_RouteIntoVirtualConsoleBufferAndHonorSpaceAux()
    {
        using EmueraEngine engine = Run("PRINTL start");
        CallFrame frame = new(0, "MAIN", 0, intRegisterCount: 4, strRegisterCount: 1);
        frame.StrRegisters[0] = "legacy_sprite";
        frame.IntRegisters[0] = 24;
        frame.IntRegisters[1] = 12;
        frame.IntRegisters[2] = 3;
        frame.IntRegisters[3] = 50;

        VmBuiltinExecutor.ExecuteConsoleOp(engine, frame, Instruction.Reg4(OpCode.PrintImg, 0, 0, 1, 2));
        VmBuiltinExecutor.ExecuteConsoleOp(engine, frame, Instruction.Reg4(OpCode.PrintShape, 0, 0, 3, 3, aux: 0));
        VmBuiltinExecutor.ExecuteConsoleOp(engine, frame, Instruction.Reg4(OpCode.PrintShape, 0, 0, 3, 0, aux: 1));
        engine.PrintNewLine();

        string html = engine.ConsoleBuffer.HtmlGetPrintedStr(0);
        Assert.Contains("<img src='legacy_sprite' height='12px' width='24px' ypos='3px'>", html, StringComparison.Ordinal);
        Assert.Contains("<shape type='rect' param='24,24,50,50'", html, StringComparison.Ordinal);
        Assert.Contains("<shape type='space' param='50'>", html, StringComparison.Ordinal);
    }
}
