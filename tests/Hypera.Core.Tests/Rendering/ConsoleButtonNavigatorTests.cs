using Hypera.Rendering;
using Xunit;

namespace Hypera.Tests.Rendering;

public sealed class ConsoleButtonNavigatorTests
{
    private static ConsoleScene CreateEmptyScene(
        int width = 800,
        int height = 600,
        long activeGeneration = 1,
        IReadOnlyList<ConsoleLine>? visibleLines = null,
        IReadOnlyList<HtmlIslandLayer>? islandLayers = null,
        IReadOnlyList<CbgLayer>? cbgLayers = null,
        int? cbgButtonMapGraphicsId = null,
        HtmlButtonContext? hoveredButton = null,
        int? hoveredCbgButtonValue = null) =>
        new(
            Viewport: new LogicalViewport(width, height, FontSize: 16, LineHeight: 20),
            BackgroundColorRgba: 0x000000FFu,
            BackgroundImages: [],
            CbgLayers: cbgLayers ?? [],
            CbgButtonMapGraphicsId: cbgButtonMapGraphicsId,
            VisibleLines: visibleLines ?? [],
            IslandLayers: islandLayers ?? [],
            Tooltip: new TooltipState(),
            ActiveButtonGeneration: activeGeneration,
            HoveredCbgButtonValue: hoveredCbgButtonValue,
            HoveredButton: hoveredButton);

    private static HtmlButtonContext MakeButton(string value, long generationId = 1, bool isButton = true, string? title = null)
    {
        bool isInt = long.TryParse(value, out long intVal);
        return new HtmlButtonContext(
            GenerationId: generationId,
            IsButton: isButton,
            IsClearButton: false,
            IsInteger: isInt,
            IntValue: isInt ? intVal : 0,
            StringValue: value,
            Title: title,
            FocusColorRgba: 0xFFFF00FFu);
    }

    private static ConsoleRenderPart MakeRectPart(float x, float yOffset, float w, float h, HtmlButtonContext? button = null, int depth = 0) =>
        new(
            Kind: ConsolePartKind.RectShape,
            X: x,
            YOffset: yOffset,
            Width: w,
            Height: h,
            Depth: depth,
            ColorRgba: 0xFFFFFFFFu,
            Button: button);

    private static ConsoleLine MakeLine(long id, int lineHeight, params ConsoleRenderPart[] parts) =>
        new(
            LogicalLineId: id,
            IsLogicalLine: true,
            Alignment: TextAlignment.Left,
            NoWrap: false,
            RawHtml: string.Empty,
            PlainText: string.Empty,
            ContentWidth: 0f,
            LineHeight: lineHeight,
            Parts: parts);

    [Fact]
    public void CollectTargets_MergesMultiPartButtonPreservingReference_AndFiltersStaleAndNonButtons()
    {
        HtmlButtonContext activeShared = MakeButton("10", generationId: 5, isButton: true, title: "SharedTip");
        HtmlButtonContext staleButton = MakeButton("20", generationId: 4, isButton: true);
        HtmlButtonContext nonButton = MakeButton("30", generationId: 5, isButton: false);

        var line0 = MakeLine(
            1,
            20,
            MakeRectPart(10f, 0f, 30f, 16f, activeShared),
            MakeRectPart(50f, 2f, 40f, 16f, activeShared),
            MakeRectPart(120f, 0f, 40f, 16f, staleButton),
            MakeRectPart(180f, 0f, 40f, 16f, nonButton));

        ConsoleScene scene = CreateEmptyScene(
            width: 400,
            height: 200,
            activeGeneration: 5,
            visibleLines: [line0]);

        // Line 0 top Y = 200 - 20 = 180
        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(scene);
        ConsoleFocusableTarget target = Assert.Single(targets);

        Assert.Equal(FocusableTargetKind.HtmlButton, target.Kind);
        Assert.Same(activeShared, target.HtmlButton);
        Assert.Equal("10", target.DisplayValue);
        Assert.Equal("SharedTip", target.TooltipText);
        Assert.Null(target.CbgButtonValue);

        // Union bounds: X=10..90 (width 80), Y=180..198 (height 18)
        Assert.Equal(new LogicalRect(10f, 180f, 80f, 18f), target.Bounds);
        // Activation point picks center of largest part (50..90, 182..198 -> 70, 190)
        Assert.Equal(new LogicalPoint(70f, 190f), target.ActivationPoint);
        Assert.True(target.MatchesHover(activeShared, null));
        Assert.False(target.MatchesHover(MakeButton("10", generationId: 5), null));
    }

    [Fact]
    public void MoveFocus_GridNavigation_JaggedRowsWrapAndNoWrap()
    {
        // Row 0 (top):    [0] [1] [2]
        // Row 1 (middle): [3] [4]
        // Row 2 (bottom): [999]
        HtmlButtonContext b0 = MakeButton("0");
        HtmlButtonContext b1 = MakeButton("1");
        HtmlButtonContext b2 = MakeButton("2");
        HtmlButtonContext b3 = MakeButton("3");
        HtmlButtonContext b4 = MakeButton("4");
        HtmlButtonContext b999 = MakeButton("999");

        ConsoleLine row0 = MakeLine(1, 20,
            MakeRectPart(10f, 0f, 40f, 16f, b0),
            MakeRectPart(70f, 0f, 40f, 16f, b1),
            MakeRectPart(130f, 0f, 40f, 16f, b2));
        ConsoleLine row1 = MakeLine(2, 20,
            MakeRectPart(10f, 0f, 40f, 16f, b3),
            MakeRectPart(70f, 0f, 40f, 16f, b4));
        ConsoleLine row2 = MakeLine(3, 20,
            MakeRectPart(65f, 0f, 50f, 16f, b999)); // centered at X=90, closest to [1] (center X=90)

        ConsoleScene scene = CreateEmptyScene(width: 300, height: 100, visibleLines: [row0, row1, row2]);
        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(scene);
        Assert.Equal(6, targets.Count);

        ConsoleFocusableTarget t0 = targets[0];
        ConsoleFocusableTarget t1 = targets[1];
        ConsoleFocusableTarget t2 = targets[2];
        ConsoleFocusableTarget t3 = targets[3];
        ConsoleFocusableTarget t4 = targets[4];
        ConsoleFocusableTarget t999 = targets[5];

        Assert.Equal("0", t0.DisplayValue);
        Assert.Equal("2", t2.DisplayValue);
        Assert.Equal("4", t4.DisplayValue);
        Assert.Equal("999", t999.DisplayValue);

        // Jagged row Down from [2] -> [4]
        Assert.Same(t4, ConsoleButtonNavigator.MoveFocus(targets, t2, NavigationDirection.Down));

        // Same-row horizontal wrap: [2] Right -> [0], [4] Right -> [3], [3] Left -> [4]
        Assert.Same(t0, ConsoleButtonNavigator.MoveFocus(targets, t2, NavigationDirection.Right, wrapAround: true));
        Assert.Same(t3, ConsoleButtonNavigator.MoveFocus(targets, t4, NavigationDirection.Right, wrapAround: true));
        Assert.Same(t4, ConsoleButtonNavigator.MoveFocus(targets, t3, NavigationDirection.Left, wrapAround: true));

        // Vertical wrap: [999] Down -> top row closest X ([1]), [0] Up -> [999]
        Assert.Same(t1, ConsoleButtonNavigator.MoveFocus(targets, t999, NavigationDirection.Down, wrapAround: true));
        Assert.Same(t999, ConsoleButtonNavigator.MoveFocus(targets, t0, NavigationDirection.Up, wrapAround: true));

        // wrapAround: false stays on edge
        Assert.Same(t2, ConsoleButtonNavigator.MoveFocus(targets, t2, NavigationDirection.Right, wrapAround: false));
        Assert.Same(t0, ConsoleButtonNavigator.MoveFocus(targets, t0, NavigationDirection.Left, wrapAround: false));
        Assert.Same(t0, ConsoleButtonNavigator.MoveFocus(targets, t0, NavigationDirection.Up, wrapAround: false));
        Assert.Same(t999, ConsoleButtonNavigator.MoveFocus(targets, t999, NavigationDirection.Down, wrapAround: false));
    }

    [Fact]
    public void MoveFocus_SingleColumnVerticalList_LeftAndRightStayOnCurrent()
    {
        HtmlButtonContext b0 = MakeButton("0");
        HtmlButtonContext b1 = MakeButton("1");
        HtmlButtonContext b2 = MakeButton("2");

        ConsoleScene scene = CreateEmptyScene(
            width: 300,
            height: 120,
            visibleLines:
            [
                MakeLine(1, 20, MakeRectPart(20f, 0f, 80f, 16f, b0)),
                MakeLine(2, 20, MakeRectPart(20f, 0f, 80f, 16f, b1)),
                MakeLine(3, 20, MakeRectPart(20f, 0f, 80f, 16f, b2)),
            ]);

        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(scene);
        Assert.Equal(3, targets.Count);

        foreach (ConsoleFocusableTarget t in targets)
        {
            Assert.Same(t, ConsoleButtonNavigator.MoveFocus(targets, t, NavigationDirection.Left, wrapAround: true));
            Assert.Same(t, ConsoleButtonNavigator.MoveFocus(targets, t, NavigationDirection.Right, wrapAround: true));
        }
    }

    [Fact]
    public void CollectTargets_IslandOccludingUnderlyingButton_RespectsFilterOccluded()
    {
        HtmlButtonContext underlyingBtn = MakeButton("100");
        HtmlButtonContext islandBtn = MakeButton("200");

        // Underlying line at Y = 80..100, button rect (10, 80, 60, 20)
        ConsoleLine visibleLine = MakeLine(1, 20, MakeRectPart(10f, 0f, 60f, 20f, underlyingBtn));

        // Island at top (Y = 0..100) completely covers (0..100, 0..100) including underlyingBtn!
        ConsoleLine islandLine = MakeLine(2, 100, MakeRectPart(0f, 0f, 100f, 100f, islandBtn));
        var island = new HtmlIslandLayer(Depth: 0, Lines: [islandLine]);

        ConsoleScene scene = CreateEmptyScene(
            width: 200,
            height: 100,
            visibleLines: [visibleLine],
            islandLayers: [island]);

        IReadOnlyList<ConsoleFocusableTarget> filtered = ConsoleButtonNavigator.CollectTargets(scene, filterOccluded: true);
        ConsoleFocusableTarget kept = Assert.Single(filtered);
        Assert.Same(islandBtn, kept.HtmlButton);

        IReadOnlyList<ConsoleFocusableTarget> unfiltered = ConsoleButtonNavigator.CollectTargets(scene, filterOccluded: false);
        Assert.Equal(2, unfiltered.Count);
        Assert.Contains(unfiltered, t => ReferenceEquals(t.HtmlButton, underlyingBtn));
        Assert.Contains(unfiltered, t => ReferenceEquals(t.HtmlButton, islandBtn));
    }

    [Fact]
    public void CollectTargets_NestedDivClippingAndOffsets_AndOffViewportExclusion()
    {
        HtmlButtonContext clippedRelBtn = MakeButton("1");
        HtmlButtonContext absInsideDivBtn = MakeButton("2");
        HtmlButtonContext clippedOutByParentBtn = MakeButton("3");
        HtmlButtonContext offViewportBtn = MakeButton("4");

        // Outer relative div at lineTopY = 200 - 100 = 100:
        // x=20, ypos=10 -> outer (20, 110, 120, 80)
        // border=5, padding=5 -> content = (30, 120, 100, 60) -> X=[30..130), Y=[120..180)
        var innerRelLine = MakeLine(10, 20,
            // Relative child inside outer div: X=0 -> 30, Y=120; width=140 extends to 170 -> clipped to 130 (width 100)
            MakeRectPart(0f, 0f, 140f, 20f, clippedRelBtn),
            // Completely outside outer div's content right edge (X=110 -> world 140 >= 130)
            MakeRectPart(110f, 0f, 30f, 20f, clippedOutByParentBtn));

        // Nested absolute div inside outer div:
        // display=absolute, xpos=40, ypos=30, width=60, height=30 on 200x200 viewport:
        // raw top = 200 - 30 - 30 = 140 -> outer (40, 140, 60, 30), content = (40, 140, 60, 30)
        var absInnerDiv = new DivBoxStyle(
            DisplayMode: DivDisplayMode.Absolute,
            Depth: 0,
            XPos: 40f,
            YPos: 30f,
            Width: 60f,
            Height: 30f,
            BackgroundColorRgba: null,
            Margin: BoxEdges.Zero,
            Border: BoxEdges.Zero,
            Padding: BoxEdges.Zero,
            Radius: BoxEdges.Zero,
            BorderColors: null,
            Children: [MakeLine(11, 20, MakeRectPart(5f, 0f, 20f, 15f, absInsideDivBtn))]);

        var outerDiv = new DivBoxStyle(
            DisplayMode: DivDisplayMode.Relative,
            Depth: 0,
            XPos: 0f,
            YPos: 10f,
            Width: 120f,
            Height: 80f,
            BackgroundColorRgba: null,
            Margin: BoxEdges.Zero,
            Border: new BoxEdges(5f, 5f, 5f, 5f),
            Padding: new BoxEdges(5f, 5f, 5f, 5f),
            Radius: BoxEdges.Zero,
            BorderColors: null,
            Children:
            [
                innerRelLine,
                MakeLine(12, 20, new ConsoleRenderPart(ConsolePartKind.Div, 0f, 0f, 60f, 30f, Div: absInnerDiv)),
            ]);

        var line0 = MakeLine(1, 100,
            new ConsoleRenderPart(ConsolePartKind.Div, X: 20f, YOffset: 0f, Width: 120f, Height: 80f, Div: outerDiv),
            // Off-viewport button (x=210..250 on width=200 viewport)
            MakeRectPart(210f, 0f, 40f, 20f, offViewportBtn));

        ConsoleScene scene = CreateEmptyScene(width: 200, height: 200, visibleLines: [line0]);
        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(scene);

        Assert.Equal(2, targets.Count);

        ConsoleFocusableTarget t1 = targets.Single(t => ReferenceEquals(t.HtmlButton, clippedRelBtn));
        Assert.Equal(new LogicalRect(30f, 120f, 100f, 20f), t1.Bounds);
        Assert.Equal(new LogicalPoint(80f, 130f), t1.ActivationPoint);

        ConsoleFocusableTarget t2 = targets.Single(t => ReferenceEquals(t.HtmlButton, absInsideDivBtn));
        Assert.Equal(new LogicalRect(45f, 140f, 20f, 15f), t2.Bounds);
        Assert.Equal(new LogicalPoint(55f, 147.5f), t2.ActivationPoint);
    }

    [Fact]
    public void CollectTargets_WrappedPartiallyOccludedButton_PicksUnoccludedPartCenterAsActivationPoint()
    {
        HtmlButtonContext wrappedBtn = MakeButton("77");
        HtmlButtonContext blockerBtn = MakeButton("88");

        // Line 0 (top Y = 60): large part (x=0..100, y=60..80) -> center (50, 70)
        // Line 1 (top Y = 80): small part (x=0..40, y=80..100)  -> center (20, 90)
        ConsoleLine line0 = MakeLine(1, 20, MakeRectPart(0f, 0f, 100f, 20f, wrappedBtn));
        ConsoleLine line1 = MakeLine(2, 20, MakeRectPart(0f, 0f, 40f, 20f, wrappedBtn));

        // Island covers Line 0 completely (y=0..80) so large part is completely occluded,
        // leaving Line 1's smaller part (0..40, 80..100) unoccluded!
        var island = new HtmlIslandLayer(
            Depth: 0,
            Lines: [MakeLine(3, 80, MakeRectPart(0f, 0f, 120f, 80f, blockerBtn))]);

        ConsoleScene scene = CreateEmptyScene(
            width: 200,
            height: 100,
            visibleLines: [line0, line1],
            islandLayers: [island]);

        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(scene, filterOccluded: true);
        ConsoleFocusableTarget foundWrapped = Assert.Single(targets, t => ReferenceEquals(t.HtmlButton, wrappedBtn));

        // Union bounds include both parts, while ActivationPoint falls back to the unoccluded part's center (20, 90)
        Assert.Equal(new LogicalRect(0f, 60f, 100f, 40f), foundWrapped.Bounds);
        Assert.Equal(new LogicalPoint(20f, 90f), foundWrapped.ActivationPoint);
    }

    [Fact]
    public void CollectTargets_CbgButtonWithLShapedMapAndHtmlOcclusion_ProbesGridAndFiltersOccluded()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        using var sprites = new SpriteRegistry();

        const int lShapeVal = 0x112233;
        const int occludedVal = 0x445566;

        // CBG sprites (50x50 each)
        gm.Create(1, 50, 50);
        gm.Clear(1, 0xFF888888u);
        sprites.CreateSprite("CBG_L", 1, gm);

        gm.Create(2, 50, 50);
        gm.Clear(2, 0xFF444444u);
        sprites.CreateSprite("CBG_OCC", 2, gm);

        // BMapG on 200x100 viewport:
        // CBG_L at x=0, y=0 -> bottom-left origin drawY = 0 + 100 - 50 = 50 -> rect [0..50, 50..100)
        // Paint L-shape in top-left strip only: x=[0..15, 50..100) and [0..50, 50..65) -> center (25, 75) is transparent!
        gm.Create(3, 200, 100);
        gm.Clear(3, 0x00000000u);
        gm.ClearRect(3, 0xFF000000u | (uint)lShapeVal, 0, 50, 15, 50);
        gm.ClearRect(3, 0xFF000000u | (uint)lShapeVal, 0, 50, 50, 15);
        // CBG_OCC at x=100, y=0 -> rect [100..150, 50..100)
        gm.ClearRect(3, 0xFF000000u | (uint)occludedVal, 100, 50, 50, 50);

        // HTML button covering CBG_OCC completely at (100..150, 50..100)
        HtmlButtonContext htmlBlocker = MakeButton("htmlTop");
        ConsoleLine line0 = MakeLine(1, 50, MakeRectPart(100f, 0f, 50f, 50f, htmlBlocker));

        var cbgL = new CbgLayer(
            Depth: -5,
            X: 0,
            Y: 0,
            SpriteName: "CBG_L",
            HoverSpriteName: "CBG_L",
            IsButton: true,
            ButtonValue: lShapeVal,
            Tooltip: "LTip");

        var cbgOcc = new CbgLayer(
            Depth: -5,
            X: 100,
            Y: 0,
            SpriteName: "CBG_OCC",
            HoverSpriteName: "CBG_OCC",
            IsButton: true,
            ButtonValue: occludedVal,
            Tooltip: "OccTip");

        ConsoleScene scene = CreateEmptyScene(
            width: 200,
            height: 100,
            visibleLines: [line0],
            cbgLayers: [cbgL, cbgOcc],
            cbgButtonMapGraphicsId: 3);

        IReadOnlyList<ConsoleFocusableTarget> filtered = ConsoleButtonNavigator.CollectTargets(scene, gm, sprites, filterOccluded: true);

        Assert.Equal(2, filtered.Count);
        Assert.DoesNotContain(filtered, t => t.Kind == FocusableTargetKind.CbgButton && t.CbgButtonValue == occludedVal);

        ConsoleFocusableTarget lTarget = Assert.Single(filtered, t => t.Kind == FocusableTargetKind.CbgButton);
        Assert.Equal(lShapeVal, lTarget.CbgButtonValue);
        Assert.Equal("1122867", lTarget.DisplayValue);
        Assert.Equal("LTip", lTarget.TooltipText);
        Assert.Equal(new LogicalRect(0f, 50f, 50f, 50f), lTarget.Bounds);

        // ActivationPoint discovered via 5x5 grid must hit the L-shape on CBGSETBMAPG (center 25,75 was transparent!)
        Assert.NotEqual(new LogicalPoint(25f, 75f), lTarget.ActivationPoint);
        ConsoleHitTestResult verifyHit = ConsoleHitTester.HitTestLogicalPoint(scene, lTarget.ActivationPoint.X, lTarget.ActivationPoint.Y, gm, sprites);
        Assert.Equal(lShapeVal, verifyHit.ActiveCbgButton?.ButtonValue);
        Assert.Null(verifyHit.ActiveButton);
    }

    [Fact]
    public void FindNearestToPoint_And_FindDefaultTarget_BehaveAsSpecified()
    {
        var outerLarge = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(0f, 0f, 100f, 40f),
            new LogicalPoint(50f, 20f),
            HtmlButton: MakeButton("large"));

        var innerSmall = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(10f, 4f, 20f, 12f),
            new LogicalPoint(20f, 10f),
            HtmlButton: MakeButton("small"));

        var topRight = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(140f, 0f, 40f, 20f),
            new LogicalPoint(160f, 10f),
            HtmlButton: MakeButton("topRight"));

        var bottomLeft = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(20f, 60f, 40f, 20f),
            new LogicalPoint(40f, 70f),
            HtmlButton: MakeButton("bottomLeft"));

        var bottomRight = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(120f, 60f, 40f, 20f),
            new LogicalPoint(140f, 70f),
            HtmlButton: MakeButton("bottomRight"));

        IReadOnlyList<ConsoleFocusableTarget> targets = [outerLarge, innerSmall, topRight, bottomLeft, bottomRight];

        // Containing point picks smallest area
        Assert.Same(innerSmall, ConsoleButtonNavigator.FindNearestToPoint(targets, 15f, 10f));
        Assert.Same(outerLarge, ConsoleButtonNavigator.FindNearestToPoint(targets, 80f, 30f));

        // Outside point picks minimum squared edge distance
        Assert.Same(topRight, ConsoleButtonNavigator.FindNearestToPoint(targets, 175f, 25f));
        Assert.Same(bottomLeft, ConsoleButtonNavigator.FindNearestToPoint(targets, 30f, 95f));

        // Empty list returns null
        Assert.Null(ConsoleButtonNavigator.FindNearestToPoint([], 10f, 10f));
        Assert.Null(ConsoleButtonNavigator.FindDefaultTarget([], NavigationDirection.Down));

        // FindDefaultTarget directions
        Assert.Same(outerLarge, ConsoleButtonNavigator.FindDefaultTarget(targets, null));
        Assert.Same(outerLarge, ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Down));
        Assert.Same(outerLarge, ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Right));
        Assert.Same(bottomLeft, ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Up));
        Assert.Same(topRight, ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Left));
    }

    [Fact]
    public void MoveFocus_SceneOverload_UsesHoveredHtmlAndCbgState()
    {
        HtmlButtonContext b0 = MakeButton("0");
        HtmlButtonContext b1 = MakeButton("1");

        ConsoleScene sceneAt0 = CreateEmptyScene(
            width: 300,
            height: 100,
            visibleLines: [MakeLine(1, 20, MakeRectPart(10f, 0f, 40f, 16f, b0), MakeRectPart(70f, 0f, 40f, 16f, b1))]);

        // No hover -> default target [0]
        ConsoleFocusableTarget? initial = ConsoleButtonNavigator.MoveFocus(
            sceneAt0,
            currentHoveredButton: null,
            currentHoveredCbgButtonValue: null,
            NavigationDirection.Down);
        Assert.NotNull(initial);
        Assert.Same(b0, initial!.HtmlButton);

        // Hovered at b0 -> Move Right -> b1
        ConsoleFocusableTarget? movedRight = ConsoleButtonNavigator.MoveFocus(
            sceneAt0,
            currentHoveredButton: b0,
            currentHoveredCbgButtonValue: null,
            NavigationDirection.Right);
        Assert.NotNull(movedRight);
        Assert.Same(b1, movedRight!.HtmlButton);

        // CBG hover state test without BMapG (falls back to ActiveButton is null)
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        gm.Create(10, 30, 20);
        gm.Clear(10, 0xFF00FF00u);

        var cbgLeft = new CbgLayer(Depth: 0, X: 10, Y: 0, GraphicsId: 10, IsButton: true, ButtonValue: 500);
        var cbgRight = new CbgLayer(Depth: 0, X: 80, Y: 0, GraphicsId: 10, IsButton: true, ButtonValue: 501);
        ConsoleScene cbgScene = CreateEmptyScene(
            width: 200,
            height: 100,
            cbgLayers: [cbgLeft, cbgRight]);

        ConsoleFocusableTarget? movedCbg = ConsoleButtonNavigator.MoveFocus(
            cbgScene,
            currentHoveredButton: null,
            currentHoveredCbgButtonValue: 500,
            NavigationDirection.Right,
            graphics: gm);
        Assert.NotNull(movedCbg);
        Assert.Equal(FocusableTargetKind.CbgButton, movedCbg!.Kind);
        Assert.Equal(501, movedCbg.CbgButtonValue);
    }

    [Fact]
    public void MoveFocus_Staggered45DegCone_AndCbgDeduplicationByDepth()
    {
        // Staggered single-item rows: [A] at (10, 0, 30, 16), [B] at (80, 30, 30, 16)
        // primaryEdgeGap = 40, perpEdgeGap = 14 <= 40 -> 45-deg forward cone selects [B]
        HtmlButtonContext btnA = MakeButton("A");
        HtmlButtonContext btnB = MakeButton("B");
        var tA = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(10f, 0f, 30f, 16f),
            new LogicalPoint(25f, 8f),
            HtmlButton: btnA);
        var tB = new ConsoleFocusableTarget(
            FocusableTargetKind.HtmlButton,
            new LogicalRect(80f, 30f, 30f, 16f),
            new LogicalPoint(95f, 38f),
            HtmlButton: btnB);

        Assert.Same(tB, ConsoleButtonNavigator.MoveFocus([tA, tB], tA, NavigationDirection.Right, wrapAround: true));

        // CBG deduplication: smallest Depth wins over larger Depth even when added earlier
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var gm = new GraphicsManager(fonts, measurer);
        gm.Create(1, 20, 20);
        gm.Clear(1, 0xFFFFFFFFu);

        var topCbg = new CbgLayer(Depth: -10, X: 5, Y: 0, GraphicsId: 1, IsButton: true, ButtonValue: 77, Tooltip: "Top");
        var backCbg = new CbgLayer(Depth: 5, X: 60, Y: 0, GraphicsId: 1, IsButton: true, ButtonValue: 77, Tooltip: "Back");

        ConsoleScene scene = CreateEmptyScene(width: 200, height: 100, cbgLayers: [topCbg, backCbg]);
        IReadOnlyList<ConsoleFocusableTarget> targets = ConsoleButtonNavigator.CollectTargets(scene, graphics: gm);
        ConsoleFocusableTarget deduped = Assert.Single(targets);
        Assert.Equal(77, deduped.CbgButtonValue);
        Assert.Equal("Top", deduped.TooltipText);
        Assert.Equal(5f, deduped.Bounds.X);
    }
}
