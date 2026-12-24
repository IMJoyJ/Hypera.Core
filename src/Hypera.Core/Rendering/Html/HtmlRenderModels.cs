using System.Globalization;
using System.Text.Json.Serialization;

namespace Hypera.Rendering;

public enum TextAlignment : byte
{
    Left = 0,
    Center = 1,
    Right = 2,
}

public enum DivDisplayMode : byte
{
    Relative = 0,
    Absolute = 1,
}

public enum ConsolePartKind : byte
{
    Text = 0,
    Image = 1,
    RectShape = 2,
    SpaceShape = 3,
    Div = 4,
}

/// <summary>
/// Represents an Emuera HTML numeric measurement: either explicit logical pixels (<c>px</c>)
/// or a percentage of <c>FontSize</c> (100 == 1.0 * FontSize).
/// </summary>
public readonly record struct MixedNum(float Value, bool IsPixel)
{
    public static MixedNum Zero => new(0f, true);

    public float Resolve(int fontSize, bool clampPositiveSubPixelToOne = false)
    {
        float resolved = IsPixel ? Value : (Value * fontSize) / 100f;
        if (clampPositiveSubPixelToOne && Value > 0f && resolved > 0f && resolved < 1f)
        {
            return 1f;
        }

        return resolved;
    }

    public static bool TryParse(string? raw, out MixedNum result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        bool isPx = false;
        if (span.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            isPx = true;
            span = span[..^2].Trim();
        }
        else if (span.EndsWith("%", StringComparison.Ordinal))
        {
            span = span[..^1].Trim();
        }

        if (float.TryParse(span, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out float num))
        {
            result = new MixedNum(num, isPx);
            return true;
        }

        return false;
    }
}

/// <summary>
/// 4-side box spacing (Top, Right, Bottom, Left) resolved in logical pixels.
/// </summary>
public readonly record struct BoxEdges(float Top, float Right, float Bottom, float Left)
{
    public static BoxEdges Zero => new(0f, 0f, 0f, 0f);
    public bool IsZero => Top == 0f && Right == 0f && Bottom == 0f && Left == 0f;
}

/// <summary>
/// 4-side RGBA colors (Top, Right, Bottom, Left) for div borders.
/// </summary>
public readonly record struct BoxBorderColors(uint TopRgba, uint RightRgba, uint BottomRgba, uint LeftRgba);

public sealed record HtmlButtonContext(
    long GenerationId,
    bool IsButton,
    bool IsClearButton,
    bool IsInteger,
    long IntValue,
    string StringValue,
    string? Title,
    uint FocusColorRgba);

public sealed record DivBoxStyle(
    DivDisplayMode DisplayMode,
    int Depth,
    float XPos,
    float YPos,
    float Width,
    float Height,
    uint? BackgroundColorRgba,
    BoxEdges Margin,
    BoxEdges Border,
    BoxEdges Padding,
    BoxEdges Radius,
    BoxBorderColors? BorderColors,
    IReadOnlyList<ConsoleLine> Children)
{
    /// <summary>
    /// Resolves effective 4-side border colors. When <c>bcolor</c> / <c>bdcolor</c> is omitted
    /// (<see cref="BorderColors"/> is <see langword="null"/>), matches Emuera.EM+EE <c>BoxBorder</c>
    /// by falling back to the engine's configured default foreground color (<c>Config.ForeColor</c>).
    /// An explicit <c>bcolor='transparent'</c> retains zero-alpha entries and remains invisible.
    /// </summary>
    public BoxBorderColors ResolveBorderColors(uint defaultForeColorRgba) =>
        BorderColors ?? new BoxBorderColors(
            defaultForeColorRgba,
            defaultForeColorRgba,
            defaultForeColorRgba,
            defaultForeColorRgba);
}

[method: JsonConstructor]
public sealed record ConsoleRenderPart(
    ConsolePartKind Kind,
    float X,
    float YOffset,
    float Width,
    float Height,
    int Depth = 0,
    string? Text = null,
    uint ColorRgba = 0xC0C0C0FFu,
    uint FocusColorRgba = 0xFFFF00FFu,
    string? FontFamily = null,
    int FontSize = 18,
    FontStyleFlags FontStyle = FontStyleFlags.Regular,
    PixelSamplingMode SamplingMode = PixelSamplingMode.Auto,
    HtmlButtonContext? Button = null,
    string? ImageSrc = null,
    string? ImageSrcHover = null,
    string? ImageSrcMap = null,
    bool FlipX = false,
    bool FlipY = false,
    DivBoxStyle? Div = null,
    uint OutlineColorRgba = 0u,
    int OutlineWidth = 0,
    uint BackgroundRgba = 0u)
{
    public bool IsEscapedFromLine(int lineHeight) =>
        Depth != 0 ||
        Kind == ConsolePartKind.Div ||
        YOffset < 0f ||
        (YOffset + Height) > lineHeight + 0.01f;

    public ConsoleRenderPart(
        ConsolePartKind Kind,
        float X,
        float YOffset,
        float Width,
        float Height,
        int Depth,
        string? Text,
        uint ColorRgba,
        uint FocusColorRgba,
        string? FontFamily,
        int FontSize,
        FontStyleFlags FontStyle,
        PixelSamplingMode SamplingMode,
        HtmlButtonContext? Button,
        string? ImageSrc,
        string? ImageSrcHover,
        string? ImageSrcMap,
        bool FlipX,
        bool FlipY,
        DivBoxStyle? Div)
        : this(
            Kind,
            X,
            YOffset,
            Width,
            Height,
            Depth,
            Text,
            ColorRgba,
            FocusColorRgba,
            FontFamily,
            FontSize,
            FontStyle,
            SamplingMode,
            Button,
            ImageSrc,
            ImageSrcHover,
            ImageSrcMap,
            FlipX,
            FlipY,
            Div,
            OutlineColorRgba: 0u,
            OutlineWidth: 0,
            BackgroundRgba: 0u)
    {
    }

    public void Deconstruct(
        out ConsolePartKind Kind,
        out float X,
        out float YOffset,
        out float Width,
        out float Height,
        out int Depth,
        out string? Text,
        out uint ColorRgba,
        out uint FocusColorRgba,
        out string? FontFamily,
        out int FontSize,
        out FontStyleFlags FontStyle,
        out PixelSamplingMode SamplingMode,
        out HtmlButtonContext? Button,
        out string? ImageSrc,
        out string? ImageSrcHover,
        out string? ImageSrcMap,
        out bool FlipX,
        out bool FlipY,
        out DivBoxStyle? Div)
    {
        Kind = this.Kind;
        X = this.X;
        YOffset = this.YOffset;
        Width = this.Width;
        Height = this.Height;
        Depth = this.Depth;
        Text = this.Text;
        ColorRgba = this.ColorRgba;
        FocusColorRgba = this.FocusColorRgba;
        FontFamily = this.FontFamily;
        FontSize = this.FontSize;
        FontStyle = this.FontStyle;
        SamplingMode = this.SamplingMode;
        Button = this.Button;
        ImageSrc = this.ImageSrc;
        ImageSrcHover = this.ImageSrcHover;
        ImageSrcMap = this.ImageSrcMap;
        FlipX = this.FlipX;
        FlipY = this.FlipY;
        Div = this.Div;
    }
}

public sealed record ConsoleLine(
    long LogicalLineId,
    bool IsLogicalLine,
    TextAlignment Alignment,
    bool NoWrap,
    string RawHtml,
    string PlainText,
    float ContentWidth,
    int LineHeight,
    IReadOnlyList<ConsoleRenderPart> Parts,
    bool ReplacedInPlace = false,
    bool IsTemporary = false);

[method: JsonConstructor]
public sealed record HtmlParseStyle(
    string FontFamily,
    int FontSize,
    int LineHeight,
    uint ForeColorRgba,
    uint FocusColorRgba,
    TextAlignment Alignment = TextAlignment.Left,
    FontStyleFlags FontStyle = FontStyleFlags.Regular,
    PixelSamplingMode SamplingMode = PixelSamplingMode.Auto,
    bool ReplaceBackslashWithYen = false,
    bool ButtonWrap = false,
    bool ExpandTabs = false,
    bool ClearButtonActive = false,
    bool ClearButtonNoTooltip = false,
    uint OutlineColorRgba = 0u,
    int OutlineWidth = 0,
    uint BackgroundRgba = 0u)
{
    public HtmlParseStyle(
        string FontFamily,
        int FontSize,
        int LineHeight,
        uint ForeColorRgba,
        uint FocusColorRgba,
        TextAlignment Alignment,
        FontStyleFlags FontStyle,
        PixelSamplingMode SamplingMode,
        bool ReplaceBackslashWithYen,
        bool ButtonWrap,
        bool ExpandTabs,
        bool ClearButtonActive,
        bool ClearButtonNoTooltip)
        : this(
            FontFamily,
            FontSize,
            LineHeight,
            ForeColorRgba,
            FocusColorRgba,
            Alignment,
            FontStyle,
            SamplingMode,
            ReplaceBackslashWithYen,
            ButtonWrap,
            ExpandTabs,
            ClearButtonActive,
            ClearButtonNoTooltip,
            OutlineColorRgba: 0u,
            OutlineWidth: 0,
            BackgroundRgba: 0u)
    {
    }

    public void Deconstruct(
        out string FontFamily,
        out int FontSize,
        out int LineHeight,
        out uint ForeColorRgba,
        out uint FocusColorRgba,
        out TextAlignment Alignment,
        out FontStyleFlags FontStyle,
        out PixelSamplingMode SamplingMode,
        out bool ReplaceBackslashWithYen,
        out bool ButtonWrap,
        out bool ExpandTabs,
        out bool ClearButtonActive,
        out bool ClearButtonNoTooltip)
    {
        FontFamily = this.FontFamily;
        FontSize = this.FontSize;
        LineHeight = this.LineHeight;
        ForeColorRgba = this.ForeColorRgba;
        FocusColorRgba = this.FocusColorRgba;
        Alignment = this.Alignment;
        FontStyle = this.FontStyle;
        SamplingMode = this.SamplingMode;
        ReplaceBackslashWithYen = this.ReplaceBackslashWithYen;
        ButtonWrap = this.ButtonWrap;
        ExpandTabs = this.ExpandTabs;
        ClearButtonActive = this.ClearButtonActive;
        ClearButtonNoTooltip = this.ClearButtonNoTooltip;
    }
}
