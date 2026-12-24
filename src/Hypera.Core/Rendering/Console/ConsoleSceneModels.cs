using System.Text.Json.Serialization;

namespace Hypera.Rendering;

/// <summary>
/// Background image layer registered via SETBGIMAGE, stretched over the whole viewport.
/// <c>HPR_LAYER_TRANSFORM</c> then moves it: scaled and rotated clockwise about the viewport centre,
/// then shifted by (<paramref name="OffsetX"/>, <paramref name="OffsetY"/>) logical pixels, right and down.
/// <paramref name="TransformOpacity"/> (0-255) multiplies <paramref name="Opacity"/>.
/// </summary>
[method: JsonConstructor]
public sealed record BackgroundImageLayer(
    string SpriteName,
    int Depth,
    float Opacity = 1f,
    int OffsetX = 0,
    int OffsetY = 0,
    int ScalePercent = 100,
    int RotationDegrees = 0,
    byte TransformOpacity = 255)
{
    public BackgroundImageLayer(
        string SpriteName,
        int Depth,
        float Opacity)
        : this(
            SpriteName,
            Depth,
            Opacity,
            OffsetX: 0,
            OffsetY: 0,
            ScalePercent: 100,
            RotationDegrees: 0,
            TransformOpacity: 255)
    {
    }

    public void Deconstruct(
        out string SpriteName,
        out int Depth,
        out float Opacity)
    {
        SpriteName = this.SpriteName;
        Depth = this.Depth;
        Opacity = this.Opacity;
    }
}

/// <summary>
/// Client BackGround (CBG) layer registered via CBGSETG / CBGSETSPRITE / CBGSETBUTTONSPRITE.
/// Coordinates use Emuera's bottom-left origin: drawY = Y + LogicalHeight - imageHeight.
/// </summary>
public sealed record CbgLayer(
    int Depth,
    int X,
    int Y,
    int? GraphicsId = null,
    string? SpriteName = null,
    string? HoverSpriteName = null,
    bool IsButton = false,
    int ButtonValue = -1,
    string? Tooltip = null);

/// <summary>
/// Overlay island layer registered via HTML_PRINT_ISLAND.
/// </summary>
public sealed record HtmlIslandLayer(
    int Depth,
    IReadOnlyList<ConsoleLine> Lines);

/// <summary>
/// Tooltip configuration controlled by TOOLTIP_* instructions.
/// </summary>
public sealed record TooltipState(
    string? ActiveText = null,
    float AnchorX = 0f,
    float AnchorY = 0f,
    uint ForeColorRgba = 0x000000FFu,
    uint BackColorRgba = 0xFFFFE1FFu,
    string? FontFamily = null,
    int FontSize = 14,
    int DelayMs = 500,
    int DurationMs = 5000,
    bool CustomEnabled = false,
    int Format = 0,
    bool ImageEnabled = false);

/// <summary>
/// Complete immutable scene snapshot produced by <see cref="VirtualConsoleBuffer"/>
/// for <see cref="SkiaFrameCompositor"/> rendering and <see cref="ConsoleHitTester"/> queries.
/// </summary>
[method: JsonConstructor]
public sealed record ConsoleScene(
    LogicalViewport Viewport,
    uint BackgroundColorRgba,
    IReadOnlyList<BackgroundImageLayer> BackgroundImages,
    IReadOnlyList<CbgLayer> CbgLayers,
    int? CbgButtonMapGraphicsId,
    IReadOnlyList<ConsoleLine> VisibleLines,
    IReadOnlyList<HtmlIslandLayer> IslandLayers,
    TooltipState Tooltip,
    long ActiveButtonGeneration,
    int? HoveredCbgButtonValue = null,
    HtmlButtonContext? HoveredButton = null,
    long ElapsedAnimationMs = 0,
    string? DefaultFontFamily = null,
    IReadOnlyDictionary<string, long>? DynamicAssetVersions = null,
    uint DefaultForeColorRgba = 0xC0C0C0FFu,
    ColorTransition? Overlay = null)
{
    /// <summary>
    /// Returns <see langword="true"/> while a transition is still running at <paramref name="nowMs"/>,
    /// which means the host has to keep drawing frames although the scene itself does not change.
    /// </summary>
    public bool HasActiveTransition(long nowMs) => Overlay?.IsActive(nowMs) == true;

    /// <summary>
    /// Computes (or refreshes) the deduplicated <see cref="DynamicAssetVersions"/> side table
    /// against the supplied <paramref name="graphics"/> and <paramref name="sprites"/> registries.
    /// </summary>
    public ConsoleScene WithDynamicAssetVersions(GraphicsManager? graphics, SpriteRegistry? sprites) =>
        this with
        {
            DynamicAssetVersions = DynamicAssetVersionCollector.Collect(this, graphics, sprites),
        };

    /// <summary>
    /// Returns <see langword="true"/> when at least one visible layer or line in this scene
    /// references an animated sprite in <paramref name="sprites"/>.
    /// </summary>
    public bool ContainsAnimatedSprites(SpriteRegistry? sprites) =>
        DynamicAssetVersionCollector.ContainsAnimatedSprites(this, sprites);

    public ConsoleScene(
        LogicalViewport Viewport,
        uint BackgroundColorRgba,
        IReadOnlyList<BackgroundImageLayer> BackgroundImages,
        IReadOnlyList<CbgLayer> CbgLayers,
        int? CbgButtonMapGraphicsId,
        IReadOnlyList<ConsoleLine> VisibleLines,
        IReadOnlyList<HtmlIslandLayer> IslandLayers,
        TooltipState Tooltip,
        long ActiveButtonGeneration,
        int? HoveredCbgButtonValue,
        HtmlButtonContext? HoveredButton,
        long ElapsedAnimationMs,
        string? DefaultFontFamily,
        IReadOnlyDictionary<string, long>? DynamicAssetVersions,
        uint DefaultForeColorRgba)
        : this(
            Viewport,
            BackgroundColorRgba,
            BackgroundImages,
            CbgLayers,
            CbgButtonMapGraphicsId,
            VisibleLines,
            IslandLayers,
            Tooltip,
            ActiveButtonGeneration,
            HoveredCbgButtonValue,
            HoveredButton,
            ElapsedAnimationMs,
            DefaultFontFamily,
            DynamicAssetVersions,
            DefaultForeColorRgba,
            Overlay: null)
    {
    }

    public void Deconstruct(
        out LogicalViewport Viewport,
        out uint BackgroundColorRgba,
        out IReadOnlyList<BackgroundImageLayer> BackgroundImages,
        out IReadOnlyList<CbgLayer> CbgLayers,
        out int? CbgButtonMapGraphicsId,
        out IReadOnlyList<ConsoleLine> VisibleLines,
        out IReadOnlyList<HtmlIslandLayer> IslandLayers,
        out TooltipState Tooltip,
        out long ActiveButtonGeneration,
        out int? HoveredCbgButtonValue,
        out HtmlButtonContext? HoveredButton,
        out long ElapsedAnimationMs,
        out string? DefaultFontFamily,
        out IReadOnlyDictionary<string, long>? DynamicAssetVersions,
        out uint DefaultForeColorRgba)
    {
        Viewport = this.Viewport;
        BackgroundColorRgba = this.BackgroundColorRgba;
        BackgroundImages = this.BackgroundImages;
        CbgLayers = this.CbgLayers;
        CbgButtonMapGraphicsId = this.CbgButtonMapGraphicsId;
        VisibleLines = this.VisibleLines;
        IslandLayers = this.IslandLayers;
        Tooltip = this.Tooltip;
        ActiveButtonGeneration = this.ActiveButtonGeneration;
        HoveredCbgButtonValue = this.HoveredCbgButtonValue;
        HoveredButton = this.HoveredButton;
        ElapsedAnimationMs = this.ElapsedAnimationMs;
        DefaultFontFamily = this.DefaultFontFamily;
        DynamicAssetVersions = this.DynamicAssetVersions;
        DefaultForeColorRgba = this.DefaultForeColorRgba;
    }
}
