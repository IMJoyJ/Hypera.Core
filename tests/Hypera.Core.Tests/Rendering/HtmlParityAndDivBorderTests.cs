using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Rendering;

/// <summary>
/// Regression tests verifying full Emuera.EM+EE HTML parity:
/// - &lt;div border='...'&gt; default ForeColor fallback (with synthetic portrait/avatar placeholders)
/// - explicit transparent border &amp; bdcolor alias
/// - rounded &amp; per-side mitered borders + rounded content clipping
/// - SaveState (.hss) round-trip compatibility with null BorderColors
/// - div content-box hit-testing clip
/// - &lt;clearbutton&gt; (with/without notooltip), valueless &lt;button&gt;, active button extraction
/// - &lt;shape&gt; 1-arg rect &amp; negative space, &lt;img width='0'&gt;, &lt;font face=''&gt;, &lt;/nobr&gt;
/// - HTML_STRINGLEN (pixel vs half-width with inline elements), HTML_SUBSTRING (RESULTS:0/1), HTML_PRINT_ISLAND depth
/// </summary>
public sealed class HtmlParityAndDivBorderTests
{
    private static SKBitmap RenderSceneToBitmap(
        SkiaFrameCompositor compositor,
        ConsoleScene scene,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null)
    {
        var bmp = new SKBitmap(scene.Viewport.LogicalWidth, scene.Viewport.LogicalHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        compositor.RenderScene(canvas, bmp.Width, bmp.Height, scene, graphics, sprites);
        return bmp;
    }

    private static void AssertColorClose(SKColor expected, SKColor actual, int tolerance = 2, string? label = null)
    {
        bool ok = Math.Abs(expected.Red - actual.Red) <= tolerance &&
                  Math.Abs(expected.Green - actual.Green) <= tolerance &&
                  Math.Abs(expected.Blue - actual.Blue) <= tolerance &&
                  Math.Abs(expected.Alpha - actual.Alpha) <= tolerance;
        Assert.True(ok, $"{label ?? "pixel"}: expected ({expected.Red},{expected.Green},{expected.Blue},{expected.Alpha}) ±{tolerance}, got ({actual.Red},{actual.Green},{actual.Blue},{actual.Alpha})");
    }

    private static void RegisterSolidPlaceholder(GraphicsManager gm, SpriteRegistry sprites, int gid, string spriteName, int width, int height, uint argb)
    {
        gm.Create(gid, width, height);
        gm.Clear(gid, argb);
        sprites.CreateSprite(spriteName, gid, gm);
    }

    [Fact]
    public void DivBorder_OmittedBcolor_WithSyntheticPortraitAndRoommatePlaceholders_UsesDefaultForeColorIgnoringSetColor()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        // Matches ERAOCG2 emuera.config: FontSize=16, LineHeight=16, ForeColor=(192,192,192), BackColor=(0,0,0)
        const uint defaultForeRgba = 0xC0C0C0FFu;
        const uint setColorPinkRgba = 0xFF3399FFu;
        var vp = new LogicalViewport(LogicalWidth: 800, LogicalHeight: 420, FontSize: 16, LineHeight: 16);
        var console = new VirtualConsoleBuffer(
            vp,
            measurer,
            sprites,
            defaultFontFamily: "Arial",
            foreColorRgba: defaultForeRgba,
            backColorRgba: 0x000000FFu);

        // Synthetic non-copyright placeholder sprites mirroring TARGET portrait and 2 roommate avatars.
        RegisterSolidPlaceholder(gm, sprites, 1000, "1000_TARGET", 200, 300, 0xFF2060E0u);
        RegisterSolidPlaceholder(gm, sprites, 1100, "1100_WINDOW", 160, 96, 0xFF20C0B0u);
        RegisterSolidPlaceholder(gm, sprites, 1101, "1101_WINDOW", 160, 96, 0xFF9040D0u);

        // Simulate active SETCOLOR prior to HTML_PRINT — Emuera BoxBorder uses Config.ForeColor, NOT SETCOLOR.
        console.CurrentForeColorRgba = setColorPinkRgba;

        // Exact ERAOCG2 TARGET_UI.ERB:60 markup (no bcolor attribute)
        console.HtmlPrint(
            "<div height='2200' width='1568' border='15' margin='35' padding='2px,2px,2px,0'>" +
            "<shape type='space' param='50'><button value='803'>" +
            "<img src='1000_TARGET' srcb='' height='2000' width='1368' ypos='7px'></button></div>",
            noNewLine: true);
        console.NewLine();

        for (int i = 0; i < 12; i++)
        {
            console.NewLine();
        }

        // Exact ERAOCG2 INFO.ERB:736 markup for 2 roommate avatars side by side to the right of the portrait (no bcolor).
        // Use font-independent <shape type='space' param='1600'/> (256px) matching 31 half-width monospace columns in MS Gothic.
        console.HtmlPrint("<shape type='space' param='1600'/>", noNewLine: true);
        console.HtmlPrint(
            "<div height='800' width='1200' border='15' margin='35' padding='2px,2px,2px,0' xpos='0'>" +
            "<button value='10001'><shape type='space' param='50'>" +
            "<img src='1100_WINDOW' srcb='' height='600' width='1000' ypos='7px'></button></div>",
            noNewLine: true);
        console.HtmlPrint("<shape type='space' param='50'/>", noNewLine: true);
        console.HtmlPrint(
            "<div height='800' width='1200' border='15' margin='35' padding='2px,2px,2px,0' xpos='1200'>" +
            "<button value='10002'><shape type='space' param='50'>" +
            "<img src='1101_WINDOW' srcb='' height='600' width='1000' ypos='7px'></button></div>",
            noNewLine: true);
        console.NewLine();

        for (int i = 0; i < 10; i++)
        {
            console.NewLine();
        }

        ConsoleScene scene = console.CaptureScene();
        Assert.Equal(defaultForeRgba, scene.DefaultForeColorRgba);

        float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        var divEntries = new List<(ConsoleRenderPart Part, float LineTopY)>();
        for (int i = 0; i < scene.VisibleLines.Count; i++)
        {
            foreach (ConsoleRenderPart part in scene.VisibleLines[i].Parts)
            {
                if (part.Kind == ConsolePartKind.Div && part.Div is not null)
                {
                    Assert.Null(part.Div.BorderColors); // Preserve null semantics for omitted bcolor
                    divEntries.Add((part, lineTops[i]));
                }
            }
        }

        Assert.Equal(3, divEntries.Count);

        using SKBitmap bmp = RenderSceneToBitmap(compositor, scene, gm, sprites);
        var expectedBorder = new SKColor(0xC0, 0xC0, 0xC0, 0xFF);
        var expectedBg = new SKColor(0x00, 0x00, 0x00, 0xFF);
        SKColor[] expectedFills =
        [
            new SKColor(0x20, 0x60, 0xE0, 0xFF),
            new SKColor(0x20, 0xC0, 0xB0, 0xFF),
            new SKColor(0x90, 0x40, 0xD0, 0xFF),
        ];

        for (int d = 0; d < divEntries.Count; d++)
        {
            var (part, topY) = divEntries[d];
            LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(part, part.Div!, topY, vp);
            int midX = (int)MathF.Floor(outer.X + outer.Width * 0.5f);
            int midY = (int)MathF.Floor(outer.Y + outer.Height * 0.5f);
            int topBorderY = (int)MathF.Floor(outer.Y + 1f);
            int bottomBorderY = (int)MathF.Floor(outer.Bottom - 1.2f);
            int leftBorderX = (int)MathF.Floor(outer.X + 1f);
            int rightBorderX = (int)MathF.Floor(outer.Right - 1.2f);

            AssertColorClose(expectedBorder, bmp.GetPixel(midX, topBorderY), label: $"div[{d}] top border");
            AssertColorClose(expectedBorder, bmp.GetPixel(midX, bottomBorderY), label: $"div[{d}] bottom border");
            AssertColorClose(expectedBorder, bmp.GetPixel(leftBorderX, midY), label: $"div[{d}] left border");
            AssertColorClose(expectedBorder, bmp.GetPixel(rightBorderX, midY), label: $"div[{d}] right border");

            // Outer margin pixel outside border remains background black.
            AssertColorClose(expectedBg, bmp.GetPixel(midX, Math.Max(0, (int)MathF.Floor(outer.Y - 2f))), label: $"div[{d}] top margin");

            // Placeholder sprite renders inside the bordered frame.
            AssertColorClose(expectedFills[d], bmp.GetPixel(midX, midY), label: $"div[{d}] portrait placeholder center");
        }
    }

    [Fact]
    public void DivBorder_ExplicitTransparent_RemainsInvisible_AndBdcolorAliasWorks()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        var vp = new LogicalViewport(200, 100, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial", foreColorRgba: 0xC0C0C0FFu, backColorRgba: 0x000000FFu);

        console.HtmlPrint(
            "<div display='absolute' xpos='10px' ypos='20px' width='60px' height='40px' border='4px' bcolor='transparent' color='#102030'></div>" +
            "<div display='absolute' xpos='90px' ypos='20px' width='60px' height='40px' border='4px' bdcolor='#00AAFF'></div>");

        ConsoleScene scene = console.CaptureScene();
        ConsoleRenderPart transparentDiv = scene.VisibleLines[^1].Parts[0];
        ConsoleRenderPart aliasDiv = scene.VisibleLines[^1].Parts[1];

        Assert.Equal(new BoxBorderColors(0u, 0u, 0u, 0u), transparentDiv.Div!.BorderColors);
        Assert.Equal(new BoxBorderColors(0x00AAFFFFu, 0x00AAFFFFu, 0x00AAFFFFu, 0x00AAFFFFu), aliasDiv.Div!.BorderColors);

        using SKBitmap bmp = RenderSceneToBitmap(compositor, scene);
        // Transparent border shows only the div's background color #102030, NOT default #C0C0C0.
        // Absolute ypos=20, height=40 on 100px viewport -> y in [40, 80).
        AssertColorClose(new SKColor(0x10, 0x20, 0x30, 0xFF), bmp.GetPixel(40, 41), label: "transparent bcolor top edge");
        // bdcolor alias draws #00AAFF border.
        AssertColorClose(new SKColor(0x00, 0xAA, 0xFF, 0xFF), bmp.GetPixel(120, 41), label: "bdcolor top edge");
    }

    [Fact]
    public void DivBorder_RoundedCorners_PerSideMiteredColors_AndOverThickClamp_RenderCleanly()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        RegisterSolidPlaceholder(gm, sprites, 1, "OVERSIZE_GREEN", 200, 200, 0xFF00CC44u);

        var vp = new LogicalViewport(320, 140, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, sprites, defaultFontFamily: "Arial", foreColorRgba: 0xEEEEEEFFu, backColorRgba: 0x000000FFu);

        // 1. Uniform rounded border with omitted bcolor + oversized placeholder sprite clipped inside rounded content box
        // 2. Per-side 4-color rounded mitered border (Red top, Green right, Blue bottom, Yellow left)
        // 3. Degenerate over-thick border + giant capsule radius (must not throw or invert)
        console.HtmlPrint(
            "<div display='absolute' xpos='10px' ypos='20px' width='80px' height='80px' border='4px' radius='20px'>" +
            "<img src='OVERSIZE_GREEN' width='120px' height='120px'/></div>" +
            "<div display='absolute' xpos='110px' ypos='20px' width='80px' height='80px' border='8px' radius='20px' bcolor='#FF0000,#00FF00,#0000FF,#FFFF00'></div>" +
            "<div display='absolute' xpos='210px' ypos='40px' width='40px' height='40px' border='200px' radius='999px' bcolor='#FF8800'></div>");

        ConsoleScene scene = console.CaptureScene();
        using SKBitmap bmp = RenderSceneToBitmap(compositor, scene, gm, sprites);

        // Box 1: x=[10..90), y=[40..120)
        // Extreme outer corner (10,40) MUST be clipped away by radius=20px (black background, not sharp border or green fill).
        AssertColorClose(new SKColor(0, 0, 0, 255), bmp.GetPixel(10, 40), label: "rounded outer corner clipped");
        // Mid-top border (50, 41) uses default ForeColor #EEEEEE.
        AssertColorClose(new SKColor(0xEE, 0xEE, 0xEE, 255), bmp.GetPixel(50, 41), label: "rounded top border");
        // Center (50, 80) shows clipped green placeholder.
        AssertColorClose(new SKColor(0x00, 0xCC, 0x44, 255), bmp.GetPixel(50, 80), label: "rounded inner placeholder");
        // Right border (88, 80) is NOT overwritten by the 120px oversized sprite.
        AssertColorClose(new SKColor(0xEE, 0xEE, 0xEE, 255), bmp.GetPixel(88, 80), label: "oversized image clipped before right border");

        // Box 2: x=[110..190), y=[40..120), mitered 4-color rounded border
        AssertColorClose(new SKColor(0, 0, 0, 255), bmp.GetPixel(110, 40), label: "4-color rounded outer corner");
        AssertColorClose(new SKColor(255, 0, 0, 255), bmp.GetPixel(150, 43), label: "4-color top red");
        AssertColorClose(new SKColor(0, 255, 0, 255), bmp.GetPixel(186, 80), label: "4-color right green");
        AssertColorClose(new SKColor(0, 0, 255, 255), bmp.GetPixel(150, 116), label: "4-color bottom blue");
        AssertColorClose(new SKColor(255, 255, 0, 255), bmp.GetPixel(113, 80), label: "4-color left yellow");
        // Top-left rounded arc split along 45-degree miter: slightly right of diagonal is red, slightly below is yellow (no missing corner wedge!).
        AssertColorClose(new SKColor(255, 0, 0, 255), bmp.GetPixel(124, 44), tolerance: 8, label: "4-color TL arc top half");
        AssertColorClose(new SKColor(255, 255, 0, 255), bmp.GetPixel(114, 54), tolerance: 8, label: "4-color TL arc left half");

        // Box 3: x=[210..250), y=[60..100), over-thick circular border fills center cleanly without crashing.
        AssertColorClose(new SKColor(0xFF, 0x88, 0x00, 255), bmp.GetPixel(230, 80), label: "over-thick capsule center");
        AssertColorClose(new SKColor(0, 0, 0, 255), bmp.GetPixel(210, 60), label: "over-thick capsule corner clipped");
    }

    [Fact]
    public void DivHitTest_RespectsInnerContentClipBox()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(200, 100, 16, 16);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        // outer: x=[10..70), y=[20..80); border=10px -> content: x=[20..60), y=[30..70).
        // Oversized child button shape starts at content origin and extends 100px right (clipped at x=60).
        console.HtmlPrint(
            "<div display='absolute' xpos='10px' ypos='20px' width='60px' height='60px' border='10px'>" +
            "<button value='77'><shape type='rect' param='0px,0px,100px,100px' color='#00FF00'/></button></div>");

        ConsoleScene scene = console.CaptureScene();

        // Inside content box (30, 40) -> hits button 77.
        ConsoleHitTestResult inside = ConsoleHitTester.HitTestLogicalPoint(scene, 30f, 40f);
        Assert.True(inside.HasActiveButton);
        Assert.Equal(77L, inside.ActiveButton!.IntValue);

        // Inside right border strip (65, 40) -> visually clipped, must NOT hit button 77.
        ConsoleHitTestResult onBorder = ConsoleHitTester.HitTestLogicalPoint(scene, 65f, 40f);
        Assert.False(onBorder.HasActiveButton);
    }

    [Fact]
    public void DivBorder_SaveStateRoundTrip_PreservesNullBorderColorsAndDrawsDefaultBorder()
    {
        const string erb = """
            @MAIN
            HTML_PRINT "<div display='absolute' xpos='10px' ypos='10px' width='60px' height='40px' border='4px'>Hi</div>"
            INPUT
            RETURN
            """;

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erb);
        var runtimeOpts = RuntimeOptions.Default with
        {
            WindowX = 120,
            WindowY = 80,
            FontSize = 16,
            LineHeight = 16,
            ForeColorRgba = 0xD0D0D0FFu,
            BackColorRgba = 0x000000FFu,
        };

        ExecutedRun run = CompilerTestHarness.CompileAndRunVfs(vfs, runtimeOptions: runtimeOpts);
        using EmueraEngine src = run.Engine;
        byte[] hss = src.ExportSaveState();

        using var dst = new EmueraEngine(run.Compilation.Module, vfs, runtimeOpts);
        SaveStateRestoreResult restored = dst.ImportSaveState(hss, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
        Assert.True(restored.Succeeded, restored.ErrorMessage);

        ConsoleScene scene = dst.ConsoleBuffer.CaptureScene();
        ConsoleRenderPart divPart = scene.VisibleLines.SelectMany(l => l.Parts).First(p => p.Kind == ConsolePartKind.Div);
        Assert.Null(divPart.Div!.BorderColors);
        Assert.Equal(0xD0D0D0FFu, scene.DefaultForeColorRgba);

        using var compositor = new SkiaFrameCompositor(dst.Fonts, dst.Glyphs);
        using SKBitmap bmp = RenderSceneToBitmap(compositor, scene, dst.Graphics, dst.Sprites);
        // Absolute ypos=10, height=40 on 80px viewport -> y in [30..70)
        AssertColorClose(new SKColor(0xD0, 0xD0, 0xD0, 0xFF), bmp.GetPixel(40, 31), label: "restored .hss div top border");
    }

    [Fact]
    public void ClearButton_And_ValuelessButton_SuppressClickabilityAndRespectNoTooltip()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var style = new HtmlParseStyle("Arial", 16, 16, 0xC0C0C0FFu, 0xFFFF00FFu);

        string html =
            "<clearbutton><button value='1' title='KeepTip' pos='100'>Cleared</button></clearbutton>" +
            "<clearbutton notooltip='true'><button value='2' title='DropTip'>Silent</button>" +
            "<div width='80px' height='20px'><button value='3' title='NestedDrop'>InDiv</button></div></clearbutton>" +
            "<button title='NoValTip'>NoVal</button>" +
            "<button value=''>EmptyVal</button>" +
            "<!-- <button value='999'>Commented</button> -->" +
            "<button value='a&amp;b'>Active</button>";

        IReadOnlyList<ConsoleLine> lines = HtmlPrintEngine.ParseToLines(html, 1, 800, 1, style, measurer);
        Assert.Single(lines);

        ConsoleRenderPart cleared = lines[0].Parts.First(p => p.Text == "Cleared");
        Assert.Equal(16f, cleared.X, precision: 2); // pos='100' preserved inside <clearbutton>
        Assert.NotNull(cleared.Button);
        Assert.False(cleared.Button!.IsButton);
        Assert.True(cleared.Button.IsClearButton);
        Assert.Equal("KeepTip", cleared.Button.Title);

        ConsoleRenderPart silent = lines[0].Parts.First(p => p.Text == "Silent");
        Assert.False(silent.Button!.IsButton);
        Assert.Null(silent.Button.Title);

        ConsoleRenderPart divPart = lines[0].Parts.First(p => p.Kind == ConsolePartKind.Div);
        ConsoleRenderPart inDiv = divPart.Div!.Children[0].Parts.First(p => p.Text == "InDiv");
        Assert.False(inDiv.Button!.IsButton);
        Assert.Null(inDiv.Button.Title);

        ConsoleRenderPart noVal = lines[0].Parts.First(p => p.Text == "NoVal");
        Assert.False(noVal.Button!.IsButton);
        Assert.Equal("NoValTip", noVal.Button.Title);

        ConsoleRenderPart emptyVal = lines[0].Parts.First(p => p.Text == "EmptyVal");
        Assert.True(emptyVal.Button!.IsButton);
        Assert.Equal(string.Empty, emptyVal.Button.StringValue);

        ConsoleRenderPart active = lines[0].Parts.First(p => p.Text == "Active");
        Assert.True(active.Button!.IsButton);
        Assert.Equal("a&b", active.Button.StringValue);

        // Active button extraction used by EmueraEngine skips comments, valueless buttons, and <clearbutton> scopes.
        var extracted = HtmlPrintEngine.EnumerateActiveButtons(html).ToList();
        Assert.Equal(2, extracted.Count);
        Assert.Equal((false, 0L, string.Empty), extracted[0]);
        Assert.Equal((false, 0L, "a&b"), extracted[1]);
    }

    [Fact]
    public void Shape_SingleArgRect_NegativeSpace_ZeroWidthImg_EmptyFontFace_AndClosingNobr()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();

        RegisterSolidPlaceholder(gm, sprites, 5, "WIDE_2X1", 80, 40, 0xFFFF0000u);

        var style = new HtmlParseStyle("BaseFont", FontSize: 20, LineHeight: 20, ForeColorRgba: 0xFFFFFFFFu, FocusColorRgba: 0xFFFF00FFu);

        // 1-arg rect: param='200' -> width=40px, height=20px; negative space: param='-100' -> -20px cursor shift
        string shapeHtml =
            "<shape type='rect' param='200' color='#00FF00'/>" +
            "<shape type='space' param='-100'/>" +
            "<img src='WIDE_2X1' width='0' height='20px'/>" +
            "<font face='CustomFont'>A<font face=''>B</font></font>";

        IReadOnlyList<ConsoleLine> lines = HtmlPrintEngine.ParseToLines(shapeHtml, 1, 800, 1, style, measurer, sprites);
        Assert.Single(lines);

        ConsoleRenderPart rect = lines[0].Parts[0];
        Assert.Equal(ConsolePartKind.RectShape, rect.Kind);
        Assert.Equal(40f, rect.Width, precision: 2);
        Assert.Equal(20f, rect.Height, precision: 2);

        ConsoleRenderPart negSpace = lines[0].Parts[1];
        Assert.Equal(ConsolePartKind.SpaceShape, negSpace.Kind);
        Assert.Equal(-20f, negSpace.Width, precision: 2);

        ConsoleRenderPart img = lines[0].Parts[2];
        Assert.Equal(20f, img.X, precision: 2); // 40 + (-20) = 20
        Assert.Equal(40f, img.Width, precision: 2); // width='0' resolves aspect ratio 80:40 * 20px = 40px
        Assert.Equal(20f, img.Height, precision: 2);

        ConsoleRenderPart txtA = lines[0].Parts.First(p => p.Text == "A");
        ConsoleRenderPart txtB = lines[0].Parts.First(p => p.Text == "B");
        Assert.Equal("CustomFont", txtA.FontFamily);
        Assert.Equal("BaseFont", txtB.FontFamily); // face='' resets to configured default family

        // </nobr> allows subsequent content to wrap while preserving line.NoWrap=true on the line where <nobr> appeared.
        IReadOnlyList<ConsoleLine> wrapAfterNobr = HtmlPrintEngine.ParseToLines(
            "<nobr>WW</nobr>WWWWWWWWWWWWWWWWWWWW",
            logicalLineId: 2,
            maxWidth: 80,
            buttonGeneration: 1,
            style,
            measurer);
        Assert.True(wrapAfterNobr.Count >= 2);
        Assert.True(wrapAfterNobr[0].NoWrap);
        Assert.False(wrapAfterNobr[^1].NoWrap);
    }

    [Fact]
    public void HtmlStringLen_SubstringSplit_And_IslandDepth_WorkEndToEnd()
    {
        // Without measurer, GetStringLen still accounts for <img> and <shape> inline widths.
        Assert.Equal(6, HtmlPrintEngine.GetStringLen("Ab<img src='X' width='200'/>", returnPixels: false, fontSize: 16));
        Assert.Equal(5, HtmlPrintEngine.GetStringLen("Ab<shape type='rect' param='150'/>", returnPixels: false, fontSize: 16));
        Assert.Equal(2, HtmlPrintEngine.GetStringLen("Abcd<shape type='space' param='-100'/>", returnPixels: false, fontSize: 16));

        // SubstringSplit: <br>, HTML entity preservation, and oversized leading <img> anti-infinite-loop guard.
        var (brHead, brTail) = HtmlPrintEngine.SubstringSplit("<font color='#FF0000'>A<br>B</font>", 20);
        Assert.Equal("<font color='#FF0000'>A</font>", brHead);
        Assert.Equal("<font color='#FF0000'>B</font>", brTail);

        var (entHead, entTail) = HtmlPrintEngine.SubstringSplit("<b>A&amp;B</b>", 2);
        Assert.Equal("<b>A&amp;</b>", entHead);
        Assert.Equal("<b>B</b>", entTail);

        var (exactHead, exactTail) = HtmlPrintEngine.SubstringSplit("<b>Ab</b>", 2);
        Assert.Equal("<b>Ab</b>", exactHead);
        Assert.Equal(string.Empty, exactTail);

        var (imgHead, imgTail) = HtmlPrintEngine.SubstringSplit("<img src='WIDE' width='400'/>Hi", 2, fontSize: 16);
        Assert.Equal("<img src='WIDE' width='400'/>", imgHead);
        Assert.Equal("Hi", imgTail);

        var (splitBeforeImgHead, splitBeforeImgTail) = HtmlPrintEngine.SubstringSplit("A<img src='WIDE' width='400'/>B", 2, fontSize: 16);
        Assert.Equal("A", splitBeforeImgHead);
        Assert.Equal("<img src='WIDE' width='400'/>B", splitBeforeImgTail);

        // End-to-end ERB VM verification: HTML_STRINGLEN (units vs px), HTML_SUBSTRING (RESULTS:0/1), HTML_PRINT_ISLAND depth
        const string erb = """
            @MAIN
            #DIM DYNAMIC D = -3
            A:0 = HTML_STRINGLEN("<shape type='space' param='32px'/>", 1)
            A:1 = HTML_STRINGLEN("<shape type='space' param='32px'/>", 0)
            A:2 = HTML_STRINGLEN("Hello", 1)
            STR:0 '= HTML_SUBSTRING("<font color='#FF0000'><b>HelloWorld</b></font>", 5)
            STR:1 '= RESULTS:0
            STR:2 '= RESULTS:1
            HTML_PRINT_ISLAND "<p>BackIsland</p>", 7
            HTML_PRINT_ISLAND "<p>FrontIsland</p>", D
            RETURN
            """;

        var runtimeOpts = RuntimeOptions.Default with { FontSize = 16, LineHeight = 16 };
        ExecutedRun run = CompilerTestHarness.CompileAndRun(erb, runtimeOptions: runtimeOpts);
        using EmueraEngine engine = run.Engine;

        Assert.Equal(32L, run.GetInt("A", 0)); // Pixel mode returns 32px (previously returned plain-text .Length == 0!)
        Assert.Equal(4L, run.GetInt("A", 1));  // 32px / (16/2) = 4 half-width units
        Assert.True(run.GetInt("A", 2) > 5L, $"Expected pixel width > 5 chars, got {run.GetInt("A", 2)}");

        Assert.Equal("<font color='#FF0000'><b>Hello</b></font>", run.GetStr("STR", 0));
        Assert.Equal("<font color='#FF0000'><b>Hello</b></font>", run.GetStr("STR", 1));
        Assert.Equal("<font color='#FF0000'><b>World</b></font>", run.GetStr("STR", 2));

        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        Assert.Equal(2, scene.IslandLayers.Count);
        Assert.Equal(7, scene.IslandLayers[0].Depth);
        Assert.Equal(-3, scene.IslandLayers[1].Depth);
    }
}
