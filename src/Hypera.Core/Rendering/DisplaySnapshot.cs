using System.Text.Json.Serialization;
using Hypera.Runtime;

namespace Hypera.Rendering;

public enum DisplayOperationKind : byte
{
    ClearAll = 0,
    PrintTextSpan = 1,
    PrintButtonSpan = 2,
    NewLine = 3,
    DrawLineRule = 4,
    DrawSprite = 5,
    DrawGraphicsSurface = 6,
    DrawShape = 7,
    SetCbgLayer = 8,
}

/// <summary>
/// Controls whether a font or sprite uses crisp nearest-neighbor pixel-grid rendering (e.g., FC/NES tile fonts in font/*.ttf)
/// or smooth anti-aliased vector rendering.
/// </summary>
public enum PixelSamplingMode : byte
{
    Auto = 0,
    CrispNearestNeighbor = 1,
    SmoothAntialiased = 2,
}

[method: JsonConstructor]
public sealed record DisplayOperation(
    DisplayOperationKind Kind,
    LogicalRect Bounds,
    string? Text = null,
    uint ColorRgba = 0xC0C0C0FFu,
    string? FontFamily = null,
    int FontSize = 18,
    PixelSamplingMode SamplingMode = PixelSamplingMode.Auto,
    long? ButtonGeneration = null,
    long? ButtonIntValue = null,
    string? ButtonStrValue = null,
    string? ResourceKey = null,
    uint OutlineColorRgba = 0u,
    int OutlineWidth = 0,
    uint BackgroundRgba = 0u)
{
    public DisplayOperation(
        DisplayOperationKind Kind,
        LogicalRect Bounds,
        string? Text,
        uint ColorRgba,
        string? FontFamily,
        int FontSize,
        PixelSamplingMode SamplingMode,
        long? ButtonGeneration,
        long? ButtonIntValue,
        string? ButtonStrValue,
        string? ResourceKey)
        : this(
            Kind,
            Bounds,
            Text,
            ColorRgba,
            FontFamily,
            FontSize,
            SamplingMode,
            ButtonGeneration,
            ButtonIntValue,
            ButtonStrValue,
            ResourceKey,
            OutlineColorRgba: 0u,
            OutlineWidth: 0,
            BackgroundRgba: 0u)
    {
    }

    public void Deconstruct(
        out DisplayOperationKind Kind,
        out LogicalRect Bounds,
        out string? Text,
        out uint ColorRgba,
        out string? FontFamily,
        out int FontSize,
        out PixelSamplingMode SamplingMode,
        out long? ButtonGeneration,
        out long? ButtonIntValue,
        out string? ButtonStrValue,
        out string? ResourceKey)
    {
        Kind = this.Kind;
        Bounds = this.Bounds;
        Text = this.Text;
        ColorRgba = this.ColorRgba;
        FontFamily = this.FontFamily;
        FontSize = this.FontSize;
        SamplingMode = this.SamplingMode;
        ButtonGeneration = this.ButtonGeneration;
        ButtonIntValue = this.ButtonIntValue;
        ButtonStrValue = this.ButtonStrValue;
        ResourceKey = this.ResourceKey;
    }
}

public sealed record DisplaySnapshot(
    long FrameSequence,
    LogicalViewport Viewport,
    uint BackgroundColorRgba,
    IReadOnlyList<DisplayOperation> Operations,
    InputRequest? PendingInput = null);

public enum DisplayFrameReason : byte
{
    WaitingInput = 0,
    Await = 1,
    Yield = 2,
    RedrawFlush = 3,
    Completed = 4,
    Faulted = 5,
    Undo = 6,
    Manual = 7,
    WaitingAsync = 8,
}

public readonly record struct DisplayFrameNotification(
    long FrameSequence,
    long FlushSequence,
    DisplayFrameReason Reason,
    EngineStepStatus EngineStatus,
    int RedrawMode,
    long AwaitMilliseconds,
    InputRequest? PendingInput = null);

/// <summary>
/// Structured display output &amp; frame-ready sink enabling headless CLI testing, desktop Skia views,
/// and Web/MAUI streaming without coupling the core engine to UI frameworks.
/// </summary>
public interface IDisplaySnapshotSink
{
    /// <summary>
    /// When <see langword="true"/> (default for legacy snapshot-push sinks), the engine materializes a
    /// full <see cref="DisplaySnapshot"/> copy and invokes <see cref="OnDisplaySnapshot"/>.
    /// Lightweight frame-driven hosts that pull the latest <see cref="ConsoleScene"/> under backpressure
    /// can return <see langword="false"/> to eliminate snapshot allocations on intermediate frames.
    /// </summary>
    bool RequiresSnapshotMaterialization => true;

    void OnDisplaySnapshot(DisplaySnapshot snapshot) { }

    void OnFrameReady(DisplayFrameNotification notification) { }
}
