using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Rendering;

public sealed class HtmlCompositorAndHitTestTests
{
    [Fact]
    public void HtmlPrint_DivHighDepthAndFontSizeMixedNumGeometry_AreAccurate()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);

        // FontSize = 20, LineHeight = 26 -> all non-px MixedNums in <div> MUST scale by FontSize (20), NOT LineHeight (26)!
        var style = new HtmlParseStyle("Arial", FontSize: 20, LineHeight: 26, ForeColorRgba: 0xFFFFFFFFu, FocusColorRgba: 0xFFFF00FFu);

        string html =
            "<div xpos='150' ypos='200' width='500' height='300' depth='999' display='absolute' " +
            "margin='50,25px' border='10' padding='50' radius='25' color='#112233' bcolor='#FF0000,#00FF00'>" +
            "<b>Hello</b></div>";

        IReadOnlyList<ConsoleLine> lines = HtmlPrintEngine.ParseToLines(
            html,
            logicalLineId: 1,
            maxWidth: 800,
            buttonGeneration: 1,
            style,
            measurer);

        Assert.Single(lines);
        ConsoleRenderPart divPart = Assert.Single(lines[0].Parts);
        Assert.Equal(ConsolePartKind.Div, divPart.Kind);
        Assert.NotNull(divPart.Div);

        DivBoxStyle div = divPart.Div!;
        // Depth ZIndex=999 decoupled from MaxStructuralNestingDepth (32)!
        Assert.Equal(999, div.Depth);
        Assert.Equal(999, divPart.Depth);
        Assert.Equal(DivDisplayMode.Absolute, div.DisplayMode);

        // 150% of 20 = 30, 200% of 20 = 40, 500% of 20 = 100, 300% of 20 = 60
        Assert.Equal(30f, div.XPos, precision: 3);
        Assert.Equal(40f, div.YPos, precision: 3);
        Assert.Equal(100f, div.Width, precision: 3);
        Assert.Equal(60f, div.Height, precision: 3);

        // 4-side margin='50,25px' -> top=10, right=25, bottom=10, left=25
        Assert.Equal(new BoxEdges(10f, 25f, 10f, 25f), div.Margin);
        Assert.Equal(new BoxEdges(2f, 2f, 2f, 2f), div.Border);   // 10% of 20 = 2
        Assert.Equal(new BoxEdges(10f, 10f, 10f, 10f), div.Padding); // 50% of 20 = 10
        Assert.Equal(new BoxEdges(5f, 5f, 5f, 5f), div.Radius);   // 25% of 20 = 5
        Assert.Equal(0x112233FFu, div.BackgroundColorRgba);
        Assert.Equal(new BoxBorderColors(0xFF0000FFu, 0x00FF00FFu, 0xFF0000FFu, 0x00FF00FFu), div.BorderColors);

        // Bottom-left origin for absolute div on 800x600 viewport:
        // raw top = 600 - ypos(40) - height(60) = 500; after margin(top=10, left=25, right=25, bottom=10):
        // x = 30 + 25 = 55, y = 500 + 10 = 510, w = 100 - 50 = 50, h = 60 - 20 = 40
        LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(divPart, div, lineTopY: 0f, new LogicalViewport(800, 600, 20, 26));
        Assert.Equal(new LogicalRect(55f, 510f, 50f, 40f), outer);
    }

    [Fact]
    public void HtmlPrint_ButtonBackwardPos_ImgFlipAndSubPixelClamp_AndUtilities()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var style = new HtmlParseStyle("Arial", FontSize: 20, LineHeight: 20, ForeColorRgba: 0xFFFFFFFFu, FocusColorRgba: 0xFFFF00FFu);

        // Backward pos='100' (20px) after pos='500' (100px) MUST NOT clamp upward via max(cursorX, pos)!
        string html =
            "<button value='1' pos='500'>A</button>" +
            "<button value='2' pos='100'>B</button>" +
            "<img src='bar' width='1' height='-100' ypos='50'/>";

        IReadOnlyList<ConsoleLine> lines = HtmlPrintEngine.ParseToLines(html, 1, 800, 1, style, measurer);
        Assert.Single(lines);
        Assert.Equal(3, lines[0].Parts.Count);

        ConsoleRenderPart btn1 = lines[0].Parts[0];
        ConsoleRenderPart btn2 = lines[0].Parts[1];
        ConsoleRenderPart img = lines[0].Parts[2];

        Assert.Equal(100f, btn1.X, precision: 2);
        Assert.Equal(20f, btn2.X, precision: 2); // Moved backward cleanly!

        // width='1' (1% of 20 = 0.2px) clamped to min 1px; height='-100' flipped vertically with height 20px!
        Assert.Equal(1f, img.Width, precision: 3);
        Assert.Equal(20f, img.Height, precision: 3);
        Assert.False(img.FlipX);
        Assert.True(img.FlipY);
        Assert.Equal(10f, img.YOffset, precision: 3);

        // HTML utility functions
        Assert.Equal("&lt;b&gt;A &amp; B&lt;/b&gt;", HtmlPrintEngine.Escape("<b>A & B</b>"));
        Assert.Equal("A & B", HtmlPrintEngine.ToPlainText("<!-- ignore --><font color='red'>A &amp; B</font>"));
        Assert.Equal(["<font color='red'>", "Hi", "</font>"], HtmlPrintEngine.TagSplit("<font color='red'>Hi</font>"));
        Assert.Equal("<b>Ab</b>", HtmlPrintEngine.Substring("<b>Abcdef</b>", 2));
        Assert.Equal(4, HtmlPrintEngine.GetStringLen("<font color='white'>Abあ</font>", returnPixels: false));
    }

    [Fact]
    public void VirtualConsoleBuffer_WrappedLinesLogicalCount_ClearLineGroupDelete_AndInPlaceMerge()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(LogicalWidth: 100, LogicalHeight: 200, FontSize: 16, LineHeight: 18);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        console.PrintLine("Short");
        // Long text wraps across multiple physical lines inside 100px width, yet counts as 1 logical line!
        console.PrintLine("WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW");

        Assert.Equal(2, console.LineCount);
        Assert.True(console.PhysicalLineCount >= 4);
        Assert.Equal("Short", console.HtmlGetPrintedStr(1) != string.Empty ? HtmlPrintEngine.ToPlainText(console.HtmlGetPrintedStr(1)) : "");

        // HTML_POPPRINTINGSTR pops unflushed pending line
        console.Print("Buffered");
        Assert.True(console.HasPendingLine);
        string popped = console.HtmlPopPrintingStr();
        Assert.Contains("Buffered", popped);
        Assert.False(console.HasPendingLine);

        // CLEARLINE 1 deletes ALL physical lines belonging to the last logical line (the wrapped one)
        int removed = console.ClearLine(1);
        Assert.True(removed >= 3);
        Assert.Equal(1, console.LineCount);
        Assert.Equal(1, console.PhysicalLineCount);

        // Next output merges as in-place replacement of that cleared line!
        console.PrintLine("Replaced");
        Assert.Equal(2, console.LineCount);
        Assert.True(console.LastOutputWasInPlaceReplacement);
        Assert.True(console.PhysicalLines[^1].ReplacedInPlace);
    }

    [Fact]
    public void CompositorAndHitTester_ZOrderInterleaving_CbgButtonMapAndImgSrcmHitTest()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        var vp = new LogicalViewport(LogicalWidth: 100, LogicalHeight: 100, FontSize: 20, LineHeight: 20);
        var console = new VirtualConsoleBuffer(vp, measurer, sprites, defaultFontFamily: "Arial", backColorRgba: 0x101010FFu);

        // 1. Background image (SETBGIMAGE depth=100, dark gray)
        gm.Create(1, 100, 100);
        gm.Clear(1, 0xFF202020u);
        sprites.CreateSprite("BG_IMG", 1, gm);
        console.SetBackgroundImage("BG_IMG", depth: 100);

        // 2. CBG layers: depth=10 (behind flow lines, red 40x40 at bottom-left x=0,y=0) & depth=-10 (in front of flow lines, blue 20x20 at bottom-left x=0,y=0)
        gm.Create(2, 40, 40);
        gm.Clear(2, 0xFFFF0000u); // red
        console.CbgSetGraphics(2, x: 0, y: 0, zDepth: 10);

        gm.Create(3, 20, 20);
        gm.Clear(3, 0xFF0000FFu); // blue
        console.CbgSetGraphics(3, x: 0, y: 0, zDepth: -10);

        // 3. Flow line at depth=0 with green <shape rect> covering [0..40) at bottom line (y=80..100) AND <button> with <img srcm> at x=50..90
        gm.Create(4, 40, 20);
        gm.Clear(4, 0xFF00FF00u);
        sprites.CreateSprite("BTN_VIS", 4, gm);

        // srcm map: left half = 0x123456 (opaque), right half = 0xABCDEF (opaque)
        gm.Create(5, 40, 20);
        gm.ClearRect(5, 0xFF123456u, 0, 0, 20, 20);
        gm.ClearRect(5, 0xFFABCDEFu, 20, 0, 20, 20);
        sprites.CreateSprite("BTN_MAP", 5, gm);

        console.HtmlPrint(
            "<shape type='rect' param='0px,0px,40px,20px' color='#00FF00'/>" +
            "<button value='42' title='Pick Color' pos='50px'><img src='BTN_VIS' srcm='BTN_MAP' width='40px' height='20px'/></button>");

        // 4. HTML_PRINT_ISLAND yellow square at (5, 5) covering top-left (always above flow/CBG)
        console.HtmlPrintIsland("<shape type='rect' param='5px,5px,10px,10px' color='#FFFF00'/>");

        // 5. CBGSETBMAPG (bottom-left anchored 100x50 map covering logical y=[50..100))
        gm.Create(6, 100, 50);
        gm.Clear(6, 0x00000000u); // transparent -> no hit
        gm.ClearRect(6, 0xFF654321u, 10, 10, 20, 20); // A=255 -> logical x=[10..30), y=[60..80)
        gm.ClearRect(6, 0x80999999u, 40, 10, 20, 20); // A=128 != 255 -> MUST NOT trigger hit!
        console.CbgSetButtonMap(6);

        ConsoleScene scene = console.CaptureScene();

        // Render and verify exact Z-order pixel composition!
        using var target = new SKBitmap(new SKImageInfo(100, 100, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(target))
        {
            compositor.RenderScene(canvas, 100, 100, scene, gm, sprites);
        }

        // (95, 5) -> SETBGIMAGE (0x202020)
        Assert.Equal(new SKColor(0x20, 0x20, 0x20, 0xFF), target.GetPixel(95, 5));
        // (10, 10) -> HTML_PRINT_ISLAND yellow
        Assert.Equal(new SKColor(0xFF, 0xFF, 0x00, 0xFF), target.GetPixel(10, 10));
        // (25, 65) -> CBG depth=10 red (covers y=[60..100), x=[0..40), above flow line y=80)
        Assert.Equal(new SKColor(0xFF, 0x00, 0x00, 0xFF), target.GetPixel(25, 65));
        // (25, 90) -> flow line depth=0 green overwrites CBG depth=10 red!
        Assert.Equal(new SKColor(0x00, 0xFF, 0x00, 0xFF), target.GetPixel(25, 90));
        // (10, 90) -> CBG depth=-10 blue overwrites flow line depth=0 green!
        Assert.Equal(new SKColor(0x00, 0x00, 0xFF, 0xFF), target.GetPixel(10, 90));

        // Hit-test CBGSETBMAPG opaque pixel -> RESULT:4 == 0x654321
        ConsoleHitTestResult cbgHit = ConsoleHitTester.HitTestLogicalPoint(scene, 15f, 65f, gm, sprites);
        Assert.True(cbgHit.HasCbgButtonMapHit);
        Assert.Equal(0x654321, cbgHit.CbgButtonMapColor);
        InputHitTestSlots cbgSlots = cbgHit.ToInputHitTestSlots();
        Assert.True(cbgSlots.HasHitColor);
        Assert.Equal(0x654321L, cbgSlots.Result4SecondaryColor);

        // Hit-test CBGSETBMAPG semi-transparent pixel (A=128 != 255) -> NO hit!
        ConsoleHitTestResult cbgMiss = ConsoleHitTester.HitTestLogicalPoint(scene, 45f, 65f, gm, sprites);
        Assert.False(cbgMiss.HasCbgButtonMapHit);
        Assert.Equal(-1, cbgMiss.CbgButtonMapColor);

        // Hit-test <button><img srcm='BTN_MAP'/></button> left half (x=55, y=90) -> RESULT:3 == 0x123456, button value 42, tooltip
        ConsoleHitTestResult imgLeftHit = ConsoleHitTester.HitTestLogicalPoint(scene, 55f, 90f, gm, sprites);
        Assert.True(imgLeftHit.HasSrcMapHit);
        Assert.Equal(0x123456, imgLeftHit.SrcMapColor);
        Assert.True(imgLeftHit.HasActiveButton);
        Assert.Equal(42L, imgLeftHit.ActiveButton!.IntValue);
        Assert.Equal("Pick Color", imgLeftHit.TooltipText);
        InputHitTestSlots leftSlots = imgLeftHit.ToInputHitTestSlots();
        Assert.Equal(0x123456L, leftSlots.Result3PrimaryColor);
        Assert.Equal(0x123456L, leftSlots.Result6HoverOrAuxColor);

        // Hit-test right half of <img srcm> (x=75, y=90) -> RESULT:3 == 0xABCDEF
        ConsoleHitTestResult imgRightHit = ConsoleHitTester.HitTestLogicalPoint(scene, 75f, 90f, gm, sprites);
        Assert.Equal(0xABCDEF, imgRightHit.SrcMapColor);
    }

    [Fact]
    public void HitTesterAndCompositor_FlippedImgSrcm_CbgButtonHoverSwap_DivZOrder_AndTooltipOnTop()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        var vp = new LogicalViewport(LogicalWidth: 100, LogicalHeight: 100, FontSize: 20, LineHeight: 20);
        var console = new VirtualConsoleBuffer(vp, measurer, sprites, defaultFontFamily: "Arial", backColorRgba: 0x000000FFu);

        // Create normal (gray) and hover (orange) CBG button sprites + BMapG
        gm.Create(1, 20, 20);
        gm.Clear(1, 0xFF808080u);
        sprites.CreateSprite("CBG_N", 1, gm);

        gm.Create(2, 20, 20);
        gm.Clear(2, 0xFFFF8800u);
        sprites.CreateSprite("CBG_H", 2, gm);

        console.CbgSetButtonSprite(buttonValue: 0x112233, normalSprite: "CBG_N", hoverSprite: "CBG_H", x: 0, y: 0, zDepth: -5, tooltip: "CBG Tip");

        gm.Create(3, 100, 100);
        gm.Clear(3, 0x00000000u);
        gm.ClearRect(3, 0xFF112233u, 0, 80, 20, 20);
        console.CbgSetButtonMap(3);

        // Flipped <img width='-40px' srcm='MAP2'> inside an absolute div at (30, 0) size (40, 20) -> y=[80..100)
        gm.Create(4, 40, 20);
        gm.ClearRect(4, 0xFFAA0000u, 0, 0, 20, 20);  // left half in source = 0xAA0000
        gm.ClearRect(4, 0xFF00BB00u, 20, 0, 20, 20); // right half in source = 0x00BB00
        sprites.CreateSprite("MAP2", 4, gm);

        console.HtmlPrint(
            "<div rect='30px,0px,40px,20px' depth='-1' display='absolute' color='#222222'>" +
            "<button value='flipBtn'><img src='MAP2' srcm='MAP2' width='-40px' height='20px'/></button>" +
            "</div>");

        // Tooltip positioned at (5, 5) -> drawn at (17, 23) on top of everything
        console.Tooltip = new TooltipState(
            ActiveText: "Top",
            AnchorX: 5f,
            AnchorY: 5f,
            ForeColorRgba: 0x000000FFu,
            BackColorRgba: 0xFF00FFFFu,
            FontSize: 12);

        ConsoleScene hoveredScene = console.CaptureScene(hoveredCbgButtonValue: 0x112233);
        using var bmp = new SKBitmap(new SKImageInfo(100, 100, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            compositor.RenderScene(canvas, 100, 100, hoveredScene, gm, sprites);
        }

        // CBG button hovered swaps to orange (0xFF8800) at (10, 90)
        Assert.Equal(new SKColor(0xFF, 0x88, 0x00, 0xFF), bmp.GetPixel(10, 90));
        // Tooltip background (magenta 0xFF00FF) appears at top-left anchor+offset (20, 26)
        Assert.Equal(new SKColor(0xFF, 0x00, 0xFF, 0xFF), bmp.GetPixel(20, 26));

        // Hit-test CBG button resolves ActiveCbgButton and tooltip
        ConsoleHitTestResult cbgRes = ConsoleHitTester.HitTestLogicalPoint(hoveredScene, 10f, 90f, gm, sprites);
        Assert.Equal(0x112233, cbgRes.CbgButtonMapColor);
        Assert.NotNull(cbgRes.ActiveCbgButton);
        Assert.Equal("CBG Tip", cbgRes.TooltipText);

        // Hit-test horizontally flipped <img width='-40px' srcm='MAP2'> inside absolute div:
        // Left half of rendered rect (x=35, y=90) maps to RIGHT half of source sprite (0x00BB00)!
        ConsoleHitTestResult flippedLeft = ConsoleHitTester.HitTestLogicalPoint(hoveredScene, 35f, 90f, gm, sprites);
        Assert.True(flippedLeft.HasSrcMapHit);
        Assert.Equal(0x00BB00, flippedLeft.SrcMapColor);
        Assert.True(flippedLeft.HasActiveButton);
        Assert.Equal("flipBtn", flippedLeft.ActiveButton!.StringValue);

        // Right half of rendered rect (x=65, y=90) maps to LEFT half of source sprite (0xAA0000)!
        ConsoleHitTestResult flippedRight = ConsoleHitTester.HitTestLogicalPoint(hoveredScene, 65f, 90f, gm, sprites);
        Assert.Equal(0xAA0000, flippedRight.SrcMapColor);
    }

    [Fact]
    public void HtmlPrint_AlignmentNoWrapStringLinesAndPixelLen_WorkAccurately()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var style = new HtmlParseStyle("Arial", FontSize: 16, LineHeight: 18, ForeColorRgba: 0xFFFFFFFFu, FocusColorRgba: 0xFFFF00FFu);

        IReadOnlyList<ConsoleLine> centered = HtmlPrintEngine.ParseToLines(
            "<p align='center'><nobr>Centered</nobr></p>",
            logicalLineId: 1,
            maxWidth: 400,
            buttonGeneration: 1,
            style,
            measurer);
        Assert.Single(centered);
        Assert.Equal(TextAlignment.Center, centered[0].Alignment);
        Assert.True(centered[0].NoWrap);
        Assert.True(centered[0].Parts[0].X > 100f);

        int pxWidth = HtmlPrintEngine.GetStringLen("<b>Hello</b>", returnPixels: true, measurer, fontSize: 16, fontFamily: "Arial");
        Assert.True(pxWidth > 10);

        int wrappedLines = HtmlPrintEngine.GetStringLines("WWWWWWWWWWWWWWWWWWWW", maxWidthPx: 60, measurer, fontSize: 16, fontFamily: "Arial");
        Assert.True(wrappedLines >= 3);
    }

    [Fact]
    public void HtmlPrint_ParagraphAlignment_ResetsOnClosingBareAndSelfClosingPTags()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var style = new HtmlParseStyle("Arial", FontSize: 16, LineHeight: 18, ForeColorRgba: 0xFFFFFFFFu, FocusColorRgba: 0xFFFF00FFu);

        // 1. Closing </p> followed by <br> resets alignment without emitting an extra blank line
        IReadOnlyList<ConsoleLine> closedThenBr = HtmlPrintEngine.ParseToLines(
            "<p align='center'>Header</p><br>Body",
            logicalLineId: 1,
            maxWidth: 400,
            buttonGeneration: 1,
            style,
            measurer);
        Assert.Equal(2, closedThenBr.Count);
        Assert.Equal("Header", closedThenBr[0].PlainText);
        Assert.Equal(TextAlignment.Center, closedThenBr[0].Alignment);
        Assert.True(closedThenBr[0].Parts[0].X > 100f);
        Assert.Equal("Body", closedThenBr[1].PlainText);
        Assert.Equal(TextAlignment.Left, closedThenBr[1].Alignment);
        Assert.Equal(0f, closedThenBr[1].Parts[0].X, precision: 3);

        // 2. Closing </p> followed by bare <p> starts a new line and restores base alignment
        IReadOnlyList<ConsoleLine> closedThenBareP = HtmlPrintEngine.ParseToLines(
            "<p align='center'>Header</p><p>Body</p>",
            logicalLineId: 2,
            maxWidth: 400,
            buttonGeneration: 1,
            style,
            measurer);
        Assert.Equal(2, closedThenBareP.Count);
        Assert.Equal("Header", closedThenBareP[0].PlainText);
        Assert.Equal(TextAlignment.Center, closedThenBareP[0].Alignment);
        Assert.True(closedThenBareP[0].Parts[0].X > 100f);
        Assert.Equal("Body", closedThenBareP[1].PlainText);
        Assert.Equal(TextAlignment.Left, closedThenBareP[1].Alignment);
        Assert.Equal(0f, closedThenBareP[1].Parts[0].X, precision: 3);

        // 3. Multi-line <p> block keeps alignment across internal <br> and resets after </p>
        IReadOnlyList<ConsoleLine> multiLineP = HtmlPrintEngine.ParseToLines(
            "<p align='right'>Line1<br>Line2</p><br>Body",
            logicalLineId: 3,
            maxWidth: 400,
            buttonGeneration: 1,
            style,
            measurer);
        Assert.Equal(3, multiLineP.Count);
        Assert.Equal("Line1", multiLineP[0].PlainText);
        Assert.Equal(TextAlignment.Right, multiLineP[0].Alignment);
        Assert.True(multiLineP[0].Parts[0].X > 200f);
        Assert.Equal("Line2", multiLineP[1].PlainText);
        Assert.Equal(TextAlignment.Right, multiLineP[1].Alignment);
        Assert.True(multiLineP[1].Parts[0].X > 200f);
        Assert.Equal("Body", multiLineP[2].PlainText);
        Assert.Equal(TextAlignment.Left, multiLineP[2].Alignment);
        Assert.Equal(0f, multiLineP[2].Parts[0].X, precision: 3);

        // 4. Non-left baseStyle.Alignment is restored by </p> and bare <p>
        var rightBaseStyle = style with { Alignment = TextAlignment.Right };
        IReadOnlyList<ConsoleLine> rightBase = HtmlPrintEngine.ParseToLines(
            "<p align='center'>Header</p><p>Body</p><br><p align='left'>Left</p><br>DefaultRight",
            logicalLineId: 4,
            maxWidth: 400,
            buttonGeneration: 1,
            rightBaseStyle,
            measurer);
        Assert.Equal(4, rightBase.Count);
        Assert.Equal("Header", rightBase[0].PlainText);
        Assert.Equal(TextAlignment.Center, rightBase[0].Alignment);
        Assert.Equal("Body", rightBase[1].PlainText);
        Assert.Equal(TextAlignment.Right, rightBase[1].Alignment);
        Assert.True(rightBase[1].Parts[0].X > 200f);
        Assert.Equal("Left", rightBase[2].PlainText);
        Assert.Equal(TextAlignment.Left, rightBase[2].Alignment);
        Assert.Equal(0f, rightBase[2].Parts[0].X, precision: 3);
        Assert.Equal("DefaultRight", rightBase[3].PlainText);
        Assert.Equal(TextAlignment.Right, rightBase[3].Alignment);
        Assert.True(rightBase[3].Parts[0].X > 200f);

        // 5. Self-closing <p/> and <p align='center'/> do not leak alignment
        IReadOnlyList<ConsoleLine> selfClosing = HtmlPrintEngine.ParseToLines(
            "<p align='center'/>First<br><p align='center'>Centered</p><p/>Reset",
            logicalLineId: 5,
            maxWidth: 400,
            buttonGeneration: 1,
            style,
            measurer);
        Assert.Equal(3, selfClosing.Count);
        Assert.Equal("First", selfClosing[0].PlainText);
        Assert.Equal(TextAlignment.Left, selfClosing[0].Alignment);
        Assert.Equal(0f, selfClosing[0].Parts[0].X, precision: 3);
        Assert.Equal("Centered", selfClosing[1].PlainText);
        Assert.Equal(TextAlignment.Center, selfClosing[1].Alignment);
        Assert.True(selfClosing[1].Parts[0].X > 100f);
        Assert.Equal("Reset", selfClosing[2].PlainText);
        Assert.Equal(TextAlignment.Left, selfClosing[2].Alignment);
        Assert.Equal(0f, selfClosing[2].Parts[0].X, precision: 3);
    }

    [Fact]
    public void CompositorAndHitTester_DepthZeroPaintersOrder_RoomBackgroundBehindLaterBars_AndNegativeYposOverlayOnTop()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        // 200x160 viewport, FontSize=16, LineHeight=16
        var vp = new LogicalViewport(LogicalWidth: 200, LogicalHeight: 160, FontSize: 16, LineHeight: 16);
        var console = new VirtualConsoleBuffer(vp, measurer, sprites, defaultFontFamily: "Arial", backColorRgba: 0x000000FFu);

        // Bright red room background sprite (RGB 200, 40, 40)
        gm.Create(1, 100, 80);
        gm.Clear(1, 0xFFC82828u);
        sprites.CreateSprite("ROOM_BG", 1, gm);

        // 50% translucent black dimming sprite (ARGB 0x80000000)
        gm.Create(2, 100, 80);
        gm.Clear(2, 0x80000000u);
        sprites.CreateSprite("DIM_BLACK", 2, gm);

        // Bright cyan overlay sprite (RGB 0, 255, 255) for negative-ypos overlay test
        gm.Create(3, 30, 32);
        gm.Clear(3, 0xFF00FFFFu);
        sprites.CreateSprite("TOP_BADGE", 3, gm);

        // Replicate eraOCG2 MASTER_UI.ERB pattern:
        // Two HTML_PRINT ..., 1 calls whose combined width wraps the 2nd image onto physical line 1,
        // aligning ROOM_BG (line 0, ypos=+48px) and DIM_BLACK (line 1, ypos=+32px) over lines 3..7!
        console.HtmlPrint("<shape type='space' param='20px'><button value='999'><img src='ROOM_BG' width='160px' height='80px' ypos='48px'/></button>", noNewLine: true);
        console.HtmlPrint("<shape type='space' param='20px'><img src='DIM_BLACK' width='160px' height='80px' ypos='32px'/>", noNewLine: true);
        console.NewLine(); // commits 2 wrapped physical lines: Line 0 (ROOM_BG) and Line 1 (DIM_BLACK)

        console.PrintLine("Header"); // Line 2
        // Line 3: Green status bar shape + button value=804 at x=20..100 (overlaps ROOM_BG + DIM_BLACK!)
        console.HtmlPrint("<shape type='space' param='20px'><button value='804'><shape type='rect' param='0px,0px,80px,16px' color='#00FF00'/></button>");
        // Line 4: Empty background area showing dimmed room image at x=20..180
        console.PrintLine("");
        // Line 5: Earlier button at x=120..150, then Line 6 places a negative-ypos overlay image ON TOP of Line 5!
        console.HtmlPrint("<shape type='space' param='120px'><button value='100'><shape type='rect' param='0px,0px,30px,16px' color='#FF00FF'/></button>");
        console.HtmlPrint("<shape type='space' param='120px'><button value='200'><img src='TOP_BADGE' width='30px' height='32px' ypos='-16px'/></button>");
        console.PrintLine(""); // Line 7

        ConsoleScene scene = console.CaptureScene();
        float[] tops = ConsoleHitTester.ComputeVisibleLineTops(scene);
        Assert.Equal(8, scene.VisibleLines.Count);

        using var bmp = new SKBitmap(new SKImageInfo(200, 160, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            compositor.RenderScene(canvas, 200, 160, scene, gm, sprites);
        }

        // 1. Line 3 status bar (x=50, y=tops[3]+8) MUST be bright green (drawn ON TOP of ROOM_BG + DIM_BLACK)!
        int barY = (int)(tops[3] + 8f);
        Assert.Equal(new SKColor(0x00, 0xFF, 0x00, 0xFF), bmp.GetPixel(50, barY));

        // 2. Line 4 uncovered room area (x=50, y=tops[4]+8) MUST be dimmed red (~100, 20, 20) proving DIM_BLACK painted ON TOP of ROOM_BG!
        int roomY = (int)(tops[4] + 8f);
        SKColor dimmedRoom = bmp.GetPixel(50, roomY);
        Assert.InRange(dimmedRoom.Red, 85, 115);
        Assert.InRange(dimmedRoom.Green, 12, 28);
        Assert.InRange(dimmedRoom.Blue, 12, 28);

        // 3. Line 5 covered by Line 6's negative-ypos TOP_BADGE (x=135, y=tops[5]+8) MUST be cyan (later line paints ON TOP)!
        int negOverlayY = (int)(tops[5] + 8f);
        Assert.Equal(new SKColor(0x00, 0xFF, 0xFF, 0xFF), bmp.GetPixel(135, negOverlayY));

        // 4. Hit-testing matches visual Z-order:
        //    - Line 3 button 804 beats Line 0 background button 999
        ConsoleHitTestResult barHit = ConsoleHitTester.HitTestLogicalPoint(scene, 50f, tops[3] + 8f, gm, sprites);
        Assert.True(barHit.HasActiveButton);
        Assert.Equal(804L, barHit.ActiveButton!.IntValue);

        //    - Line 4 empty area falls through to Line 0 background button 999
        ConsoleHitTestResult bgHit = ConsoleHitTester.HitTestLogicalPoint(scene, 50f, tops[4] + 8f, gm, sprites);
        Assert.True(bgHit.HasActiveButton);
        Assert.Equal(999L, bgHit.ActiveButton!.IntValue);

        //    - Line 6 negative-ypos button 200 beats Line 5 button 100
        ConsoleHitTestResult negHit = ConsoleHitTester.HitTestLogicalPoint(scene, 135f, tops[5] + 8f, gm, sprites);
        Assert.True(negHit.HasActiveButton);
        Assert.Equal(200L, negHit.ActiveButton!.IntValue);
    }

    [Fact]
    public void CompositorAndHitTester_ExplicitNonZeroDepthDivs_AndSpacesPassThroughToPortraitDiv()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        var vp = new LogicalViewport(LogicalWidth: 200, LogicalHeight: 120, FontSize: 16, LineHeight: 16);
        var console = new VirtualConsoleBuffer(vp, measurer, sprites, defaultFontFamily: "Arial", backColorRgba: 0x000000FFu);

        gm.Create(1, 40, 48);
        gm.Clear(1, 0xFF3366CCu);
        sprites.CreateSprite("PORTRAIT", 1, gm);

        // Line 0: TARGET_UI-style depth=0 relative div portrait button on left (x=0..40, height=48px spanning lines 0..2)
        console.HtmlPrint("<div width='40px' height='48px'><button value='803'><img src='PORTRAIT' width='40px' height='48px'/></button></div>");
        // Line 1: Plain spaces overlapping left portrait (x=0..35) + depth=0 yellow rect button at exact x=60..100
        console.HtmlPrint("        <button value='777' pos='60px'><shape type='rect' param='0px,0px,40px,16px' color='#FFFF00'/></button>");
        // Line 2: Explicit depth=10 background div (MUST draw BEHIND Line 1 yellow rect!)
        //       + Explicit depth=-5 foreground div (MUST draw IN FRONT OF Line 1 yellow rect!)
        console.HtmlPrint(
            "<div xpos='60px' ypos='-16px' width='40px' height='16px' depth='10' color='#FF0000'><button value='10'><shape type='rect' param='0px,0px,40px,16px' color='#FF0000'/></button></div>" +
            "<div xpos='60px' ypos='-16px' width='20px' height='16px' depth='-5' color='#0000FF'><button value='50'><shape type='rect' param='0px,0px,20px,16px' color='#0000FF'/></button></div>");

        ConsoleScene scene = console.CaptureScene();
        float[] tops = ConsoleHitTester.ComputeVisibleLineTops(scene);

        using var bmp = new SKBitmap(new SKImageInfo(200, 120, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            compositor.RenderScene(canvas, 200, 120, scene, gm, sprites);
        }

        int line1Y = (int)(tops[1] + 8f);
        // x=20 on Line 1: spaces are transparent, portrait shows cleanly
        Assert.Equal(new SKColor(0x33, 0x66, 0xCC, 0xFF), bmp.GetPixel(20, line1Y));
        // x=70 on Line 1: depth=-5 blue div overwrites depth=0 yellow rect
        Assert.Equal(new SKColor(0x00, 0x00, 0xFF, 0xFF), bmp.GetPixel(70, line1Y));
        // x=90 on Line 1: depth=0 yellow rect overwrites depth=10 red div even though depth=10 div is on a later line!
        Assert.Equal(new SKColor(0xFF, 0xFF, 0x00, 0xFF), bmp.GetPixel(90, line1Y));

        // Clicking portrait at Line 1 (x=20) passes through non-button spaces and hits button 803!
        ConsoleHitTestResult portraitHit = ConsoleHitTester.HitTestLogicalPoint(scene, 20f, tops[1] + 8f, gm, sprites);
        Assert.True(portraitHit.HasActiveButton);
        Assert.Equal(803L, portraitHit.ActiveButton!.IntValue);

        // Clicking x=70 hits depth=-5 foreground button 50; clicking x=90 hits depth=0 button 777 (beating depth=10 button 10)!
        ConsoleHitTestResult fgDivHit = ConsoleHitTester.HitTestLogicalPoint(scene, 70f, tops[1] + 8f, gm, sprites);
        Assert.True(fgDivHit.HasActiveButton);
        Assert.Equal(50L, fgDivHit.ActiveButton!.IntValue);

        ConsoleHitTestResult flowOverBgDivHit = ConsoleHitTester.HitTestLogicalPoint(scene, 90f, tops[1] + 8f, gm, sprites);
        Assert.True(flowOverBgDivHit.HasActiveButton);
        Assert.Equal(777L, flowOverBgDivHit.ActiveButton!.IntValue);
    }

    [Fact]
    public void CaptureScene_TopOverscanPreservesTallImageScrolledAboveViewportWithoutShiftingLines()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        // 100x80 viewport -> 5 visible lines (+2 baseline = 7 lines)
        var vp = new LogicalViewport(LogicalWidth: 100, LogicalHeight: 80, FontSize: 16, LineHeight: 16);
        var console = new VirtualConsoleBuffer(vp, measurer, sprites, defaultFontFamily: "Arial", backColorRgba: 0x000000FFu);

        gm.Create(1, 60, 120);
        gm.Clear(1, 0xFF22AA44u);
        sprites.CreateSprite("TALL_BG", 1, gm);

        // Line 0: tall image with ypos=+48px, height=120px -> reaches +168px (10.5 lines) below Line 0!
        console.HtmlPrint("<img src='TALL_BG' width='60px' height='120px' ypos='48px'/>");
        // Print 9 more lines (total 10 lines -> Line 0 is 5 lines above the 5-line viewport top, beyond baseline +2!)
        for (int i = 1; i <= 9; i++)
        {
            console.PrintLine($"L{i}");
        }

        ConsoleScene scene = console.CaptureScene();
        float[] tops = ConsoleHitTester.ComputeVisibleLineTops(scene);

        // Bottom line (L9) MUST still be anchored cleanly at LogicalHeight - 16 = 64px!
        Assert.Equal(64f, tops[^1], precision: 2);
        // Line 0 MUST be included via top overscan because its bottom (tops[0] + 168 = -80 + 168 = +88px) reaches into viewport!
        Assert.Equal(10, scene.VisibleLines.Count);

        using var bmp = new SKBitmap(new SKImageInfo(100, 80, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            compositor.RenderScene(canvas, 100, 80, scene, gm, sprites);
        }

        // At (40, 20) — right of short text "L5", inside viewport — TALL_BG green pixel MUST still be rendered!
        Assert.Equal(new SKColor(0x22, 0xAA, 0x44, 0xFF), bmp.GetPixel(40, 20));
    }

    [Fact]
    public void HitTestIndex_ProducesIdenticalResultsToStateless_AcrossNormalLayeredIslandEscapedAndMapScenes()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();

        const int vpW = 240;
        const int vpH = 200;
        const long activeGen = 7;

        // CBGSETBMAPG surface (bottom-left anchored) with two colored regions
        gm.Create(10, vpW, vpH);
        gm.Clear(10, 0x00000000u);
        gm.ClearRect(10, 0xFF112233u, 10, 10, 100, 80);
        gm.ClearRect(10, 0xFF445566u, 120, 100, 100, 80);

        // <img srcm> sprite map with opaque region on left half, transparent on right half
        gm.Create(11, 40, 20);
        gm.Clear(11, 0x00000000u);
        gm.ClearRect(11, 0xFFABCDEFu, 0, 0, 20, 20);
        sprites.CreateSprite("SRCM_TEST", 11, gm);

        static HtmlButtonContext MakeBtn(string val, long gen = activeGen, bool isButton = true, string? title = null)
        {
            bool isInt = long.TryParse(val, out long intVal);
            return new HtmlButtonContext(gen, isButton, false, isInt, isInt ? intVal : 0, val, title, 0xFFFF00FFu);
        }

        static ConsoleRenderPart MakeRect(float x, float yOff, float w, float h, HtmlButtonContext? btn = null, int depth = 0) =>
            new(ConsolePartKind.RectShape, x, yOff, w, h, Depth: depth, ColorRgba: 0xFFFFFFFFu, Button: btn);

        static ConsoleLine MakeLine(long id, int lineHeight, params ConsoleRenderPart[] parts) =>
            new(id, true, TextAlignment.Left, false, string.Empty, string.Empty, 0f, lineHeight, parts);

        // 7 visible lines x 20px = 140px total -> VisibleLineTops = [60, 80, 100, 120, 140, 160, 180]
        // Note: Y in [0, 60) is strictly above VisibleLineTops[0]!
        HtmlButtonContext btnL0Normal = MakeBtn("100", title: "L0Normal");
        HtmlButtonContext btnL0Tall = MakeBtn("101", title: "L0Tall");
        HtmlButtonContext btnL1BgA = MakeBtn("201", title: "BgDepth5A");
        HtmlButtonContext btnL2BgB = MakeBtn("202", title: "BgDepth5B");
        HtmlButtonContext btnL2BgDeep = MakeBtn("203", title: "BgDepth10");
        HtmlButtonContext btnL2Flow = MakeBtn("102", title: "L2Flow");
        HtmlButtonContext btnL3StaleTip = MakeBtn("999", gen: activeGen - 1, isButton: true, title: "StaleTooltip");
        HtmlButtonContext btnL3AbsDiv = MakeBtn("103", title: "AbsDivBtn");
        HtmlButtonContext btnL4RelDiv = MakeBtn("104", title: "RelDivBtn");
        HtmlButtonContext btnL4FgA = MakeBtn("301", title: "FgDepthMinus5A");
        HtmlButtonContext btnL5FgB = MakeBtn("302", title: "FgDepthMinus5B");
        HtmlButtonContext btnL5FgTop = MakeBtn("303", title: "FgDepthMinus10");
        HtmlButtonContext btnL5NegY = MakeBtn("105", title: "NegYEscaped");
        HtmlButtonContext btnL6Normal = MakeBtn("106", title: "L6Normal");
        HtmlButtonContext btnIslandTieA = MakeBtn("401", title: "IslandTieA");
        HtmlButtonContext btnIslandTieB = MakeBtn("402", title: "IslandTieB");
        HtmlButtonContext btnIslandFront = MakeBtn("403", title: "IslandFront");

        var absDivStyle = new DivBoxStyle(
            DisplayMode: DivDisplayMode.Absolute,
            Depth: 0,
            XPos: 20f,
            YPos: 150f, // top = 200 - 150 - 30 = 20 (above VisibleLineTops[0]!)
            Width: 70f,
            Height: 30f,
            BackgroundColorRgba: 0x333333FFu,
            Margin: new BoxEdges(2f, 2f, 2f, 2f),
            Border: new BoxEdges(1f, 1f, 1f, 1f),
            Padding: new BoxEdges(2f, 2f, 2f, 2f),
            Radius: default,
            BorderColors: null,
            Children: [MakeLine(1001, 20, MakeRect(0f, 0f, 60f, 18f, btnL3AbsDiv))]);

        var relDivStyle = new DivBoxStyle(
            DisplayMode: DivDisplayMode.Relative,
            Depth: 0,
            XPos: 0f,
            YPos: -10f, // escapes upward into Line 3 and downward into Line 5
            Width: 60f,
            Height: 50f,
            BackgroundColorRgba: 0x444444FFu,
            Margin: default,
            Border: default,
            Padding: default,
            Radius: default,
            BorderColors: null,
            Children: [MakeLine(1002, 20, MakeRect(0f, 0f, 55f, 45f, btnL4RelDiv))]);

        ConsoleRenderPart srcmImgPart = new(
            Kind: ConsolePartKind.Image,
            X: 170f,
            YOffset: 0f,
            Width: 40f,
            Height: 20f,
            Depth: 0,
            ImageSrc: "SRCM_TEST",
            ImageSrcMap: "SRCM_TEST");

        ConsoleLine[] visibleLines =
        [
            MakeLine(1, 20,
                MakeRect(10f, 0f, 50f, 18f, btnL0Normal),
                MakeRect(70f, 0f, 40f, 55f, btnL0Tall)), // tall part escaping into lines 1 & 2
            MakeLine(2, 20,
                MakeRect(75f, 0f, 45f, 20f, btnL1BgA, depth: 5)),
            MakeLine(3, 20,
                MakeRect(80f, -5f, 45f, 25f, btnL2BgB, depth: 5),   // depth tie with btnL1BgA (later line wins)
                MakeRect(85f, 0f, 50f, 20f, btnL2BgDeep, depth: 10), // deeper background
                MakeRect(10f, 2f, 40f, 16f, btnL2Flow)),
            MakeLine(4, 20,
                MakeRect(70f, 0f, 40f, 20f, btnL3StaleTip), // stale button contributing tooltip only
                new ConsoleRenderPart(ConsolePartKind.Div, 0f, 0f, 70f, 30f, Depth: 0, Div: absDivStyle)),
            MakeLine(5, 20,
                new ConsoleRenderPart(ConsolePartKind.Div, 110f, 0f, 60f, 50f, Depth: 0, Div: relDivStyle),
                MakeRect(130f, 0f, 40f, 20f, btnL4FgA, depth: -5),
                srcmImgPart),
            MakeLine(6, 20,
                MakeRect(135f, -15f, 40f, 25f, btnL5FgB, depth: -5),  // depth tie with btnL4FgA (later line wins)
                MakeRect(145f, -10f, 30f, 20f, btnL5FgTop, depth: -10), // most negative depth wins
                MakeRect(15f, -45f, 45f, 30f, btnL5NegY)), // negative YOffset escaping upward into lines 3 & 4
            MakeLine(7, 20,
                MakeRect(10f, 0f, 80f, 18f, btnL6Normal)),
        ];

        // Unsorted IslandLayers including a Depth tie (Depth = 0 appears twice, Depth = -2 should win)
        HtmlIslandLayer[] islands =
        [
            new HtmlIslandLayer(Depth: 0, Lines: [MakeLine(2001, 20, MakeRect(180f, 5f, 40f, 20f, btnIslandTieA))]),
            new HtmlIslandLayer(Depth: -2, Lines: [MakeLine(2002, 20, MakeRect(195f, 10f, 30f, 20f, btnIslandFront))]),
            new HtmlIslandLayer(Depth: 0, Lines: [MakeLine(2003, 20, MakeRect(180f, 5f, 40f, 20f, btnIslandTieB))]),
        ];

        CbgLayer[] cbgLayers =
        [
            new CbgLayer(Depth: 10, X: 10, Y: 110, GraphicsId: 10, IsButton: true, ButtonValue: 0x112233, Tooltip: "CbgTip1"),
            new CbgLayer(Depth: 5, X: 120, Y: 20, GraphicsId: 10, IsButton: true, ButtonValue: 0x445566, Tooltip: "CbgTip2"),
        ];

        var scene = new ConsoleScene(
            Viewport: new LogicalViewport(vpW, vpH, FontSize: 16, LineHeight: 20),
            BackgroundColorRgba: 0x000000FFu,
            BackgroundImages: [],
            CbgLayers: cbgLayers,
            CbgButtonMapGraphicsId: 10,
            VisibleLines: visibleLines,
            IslandLayers: islands,
            Tooltip: new TooltipState(),
            ActiveButtonGeneration: activeGen);

        ConsoleHitTestIndex index = ConsoleHitTester.CreateIndex(scene);

        // Verify out-of-viewport points match
        Assert.Equal(
            ConsoleHitTester.HitTestLogicalPoint(scene, -1f, 50f, gm, sprites),
            ConsoleHitTester.HitTestLogicalPoint(index, -1f, 50f, gm, sprites));
        Assert.Equal(
            ConsoleHitTester.HitTestLogicalPoint(scene, vpW, 50f, gm, sprites),
            ConsoleHitTester.HitTestLogicalPoint(index, vpW, 50f, gm, sprites));

        // Exhaustive grid check across the entire viewport (including Y < VisibleLineTops[0], exact line boundaries,
        // overlapping escaped parts, depth ties, islands, CBGSETBMAPG, and <img srcm>).
        int activeButtonHits = 0;
        int srcMapHits = 0;
        int cbgHits = 0;
        for (int y = 0; y < vpH; y += 3)
        {
            for (int x = 0; x < vpW; x += 3)
            {
                ConsoleHitTestResult expected = ConsoleHitTester.HitTestLogicalPoint(scene, x, y, gm, sprites);
                ConsoleHitTestResult actual = ConsoleHitTester.HitTestLogicalPoint(index, x, y, gm, sprites);
                Assert.Equal(expected, actual);

                if (actual.HasActiveButton) activeButtonHits++;
                if (actual.HasSrcMapHit) srcMapHits++;
                if (actual.HasCbgButtonMapHit) cbgHits++;
            }
        }

        // Sanity-check that the grid actually exercised all hit categories
        Assert.True(activeButtonHits > 50);
        Assert.True(srcMapHits > 0);
        Assert.True(cbgHits > 50);
    }

    [Fact]
    public void PendingMultiLineHtmlPrint_PreservesAllLinesForSceneHitTestAndButtonNavigator()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(LogicalWidth: 300, LogicalHeight: 200, FontSize: 16, LineHeight: 20);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        console.PrintLine("Committed header");
        console.HtmlPrint(
            "<button value='101'><shape type='rect' param='10px,0px,80px,16px' color='#4488FF'/></button><br>" +
            "<button value='102'><shape type='rect' param='10px,0px,80px,16px' color='#44CC44'/></button><br>" +
            "<button value='103'><shape type='rect' param='10px,0px,80px,16px' color='#FF8844'/></button>",
            noNewLine: true);

        Assert.True(console.HasPendingLine);
        Assert.Equal(1, console.PhysicalLineCount);

        ConsoleScene scene = console.CaptureScene();
        Assert.Equal(4, scene.VisibleLines.Count);
        Assert.Equal("Committed header", scene.VisibleLines[0].PlainText);

        // Compute top Y for each visible line (bottom-aligned inside viewport)
        float totalHeight = 0f;
        for (int i = 0; i < scene.VisibleLines.Count; i++)
        {
            totalHeight += Math.Max(1, scene.VisibleLines[i].LineHeight);
        }

        float cursorY = vp.LogicalHeight - totalHeight + Math.Max(1, scene.VisibleLines[0].LineHeight);
        long[] expectedValues = [101L, 102L, 103L];
        for (int i = 0; i < expectedValues.Length; i++)
        {
            ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(scene, 50f, cursorY + 8f);
            Assert.True(hit.HasActiveButton);
            Assert.Equal(expectedValues[i], hit.ActiveButton!.IntValue);
            cursorY += Math.Max(1, scene.VisibleLines[i + 1].LineHeight);
        }

        IReadOnlyList<ConsoleFocusableTarget> activeTargets = ConsoleButtonNavigator.CollectActiveTargets(console, scene);
        IReadOnlyList<ConsoleFocusableTarget> sceneTargets = ConsoleButtonNavigator.CollectTargets(scene);

        Assert.Equal(3, activeTargets.Count);
        Assert.Equal(3, sceneTargets.Count);
        for (int i = 0; i < expectedValues.Length; i++)
        {
            Assert.True(activeTargets[i].IsVisible);
            Assert.Equal(expectedValues[i], activeTargets[i].HtmlButton!.IntValue);
            Assert.Equal(sceneTargets[i].Bounds, activeTargets[i].Bounds);
        }
    }

    [Fact]
    public void PendingWrappedPrint_PreservesAllWrappedLinesBeforeNewLine()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(LogicalWidth: 100, LogicalHeight: 200, FontSize: 16, LineHeight: 18);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        const string longText = "WWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWWW";
        console.PrintLine("Header");
        console.Print(longText);

        Assert.True(console.HasPendingLine);
        Assert.Equal(1, console.PhysicalLineCount);

        ConsoleScene pendingScene = console.CaptureScene();
        Assert.True(pendingScene.VisibleLines.Count >= 4);
        Assert.Equal("Header", pendingScene.VisibleLines[0].PlainText);
        Assert.Equal(longText, string.Concat(pendingScene.VisibleLines.Skip(1).Select(l => l.PlainText)));

        console.NewLine();
        Assert.False(console.HasPendingLine);

        ConsoleScene committedScene = console.CaptureScene();
        Assert.Equal(pendingScene.VisibleLines.Count, committedScene.VisibleLines.Count);
        Assert.Equal(longText, string.Concat(committedScene.VisibleLines.Skip(1).Select(l => l.PlainText)));
    }

    [Fact]
    public void PendingLines_OverscanIntoPendingLinesAndEmptyHtml_HandleSafely()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(LogicalWidth: 200, LogicalHeight: 60, FontSize: 16, LineHeight: 20);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        // 1 committed line + 8 pending lines exceeds maxVisible (5), so top-overscan probing indexes into pendingLines
        console.PrintLine("Committed");
        console.HtmlPrint(
            "P0<br>P1<br>" +
            "<button value='201'><shape type='rect' param='10px,0px,60px,120px' color='#33AAFF'/></button><br>" +
            "P3<br>P4<br>P5<br>P6<br>" +
            "<button value='202'><shape type='rect' param='10px,0px,60px,16px' color='#FFAA33'/></button>",
            noNewLine: true);

        Assert.True(console.HasPendingLine);
        Assert.Equal(1, console.PhysicalLineCount);

        ConsoleScene scene = console.CaptureScene();
        Assert.True(scene.VisibleLines.Count >= 5);
        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectActiveTargets(console, scene);
        Assert.Contains(targets, t => t.HtmlButton?.IntValue == 201L);
        Assert.Contains(targets, t => t.HtmlButton?.IntValue == 202L);

        // Empty/comment-only pending HTML should never throw or index out of range
        console.ClearAll();
        console.PrintLine("Committed only");
        console.HtmlPrint("<!-- empty -->", noNewLine: true);
        Assert.True(console.HasPendingLine);

        ConsoleScene emptyPendingScene = console.CaptureScene();
        Assert.True(emptyPendingScene.VisibleLines.Count >= 1);
        Assert.Equal("Committed only", emptyPendingScene.VisibleLines[0].PlainText);
        Assert.Empty(ConsoleButtonNavigator.CollectActiveTargets(console, emptyPendingScene));
    }

    [Fact]
    public void PendingMultiLineHtmlPrint_ExceedingViewport_UpdatesMaxScrollOffsetAndNavigatorReveal()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        var vp = new LogicalViewport(LogicalWidth: 240, LogicalHeight: 72, FontSize: 16, LineHeight: 24);
        var console = new VirtualConsoleBuffer(vp, measurer, defaultFontFamily: "Arial");

        // 1 committed line + 6 pending <br>-split lines = 7 total lines; visibleCapacity = 72 / 24 = 3 => MaxScrollOffsetLines = 4
        console.PrintLine("Committed header");
        console.HtmlPrint(
            "<button value='301'>TopPending</button><br>" +
            "Pending1<br>" +
            "Pending2<br>" +
            "Pending3<br>" +
            "Pending4<br>" +
            "<button value='302'>BottomPending</button>",
            noNewLine: true);

        Assert.True(console.HasPendingLine);
        Assert.Equal(1, console.PhysicalLineCount);
        Assert.Equal(4, console.MaxScrollOffsetLines);

        // At scroll offset 0, the top pending button is scrolled off-screen and must get an achievable PreferredScrollOffsetLines <= MaxScrollOffsetLines
        ConsoleScene bottomScene = console.CaptureScene();
        IReadOnlyList<ConsoleFocusableTarget> bottomTargets = ConsoleButtonNavigator.CollectActiveTargets(console, bottomScene);
        ConsoleFocusableTarget topTarget = Assert.Single(bottomTargets, t => t.HtmlButton?.IntValue == 301L);
        ConsoleFocusableTarget bottomTarget = Assert.Single(bottomTargets, t => t.HtmlButton?.IntValue == 302L);
        Assert.True(bottomTarget.IsVisible);
        Assert.False(topTarget.IsVisible);
        Assert.NotNull(topTarget.PreferredScrollOffsetLines);
        Assert.InRange(topTarget.PreferredScrollOffsetLines!.Value, 1, console.MaxScrollOffsetLines);

        // Scrolling to PreferredScrollOffsetLines reveals the top pending button
        console.ScrollOffsetLines = topTarget.PreferredScrollOffsetLines.Value;
        Assert.Equal(topTarget.PreferredScrollOffsetLines.Value, console.ScrollOffsetLines);
        ConsoleScene revealedScene = console.CaptureScene();
        IReadOnlyList<ConsoleFocusableTarget> revealedTargets = ConsoleButtonNavigator.CollectActiveTargets(console, revealedScene);
        ConsoleFocusableTarget revealedTop = Assert.Single(revealedTargets, t => t.HtmlButton?.IntValue == 301L);
        Assert.True(revealedTop.IsVisible);

        // Scrolling all the way to MaxScrollOffsetLines brings the earliest committed line into view
        console.ScrollOffsetLines = console.MaxScrollOffsetLines;
        Assert.Equal(4, console.ScrollOffsetLines);
        ConsoleScene topScene = console.CaptureScene();
        Assert.Equal("Committed header", topScene.VisibleLines[0].PlainText);
        Assert.Contains(topScene.VisibleLines, l => l.PlainText == "TopPending");

        // GetAllPlainTextLines matches before and after NewLine()
        IReadOnlyList<string> plainBeforeNewLine = console.GetAllPlainTextLines();
        Assert.Equal(
            ["Committed header", "TopPending", "Pending1", "Pending2", "Pending3", "Pending4", "BottomPending"],
            plainBeforeNewLine);

        console.NewLine();
        Assert.False(console.HasPendingLine);
        Assert.Equal(plainBeforeNewLine, console.GetAllPlainTextLines());
        Assert.Equal(4, console.MaxScrollOffsetLines);
    }
}
