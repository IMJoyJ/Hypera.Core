using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Persistence;

/// <summary>
/// Uncompressed header metadata embedded in every <c>.hss</c> save state file and attached to
/// in-memory <see cref="EngineSaveState"/> instances so slot browsers can list metadata in microseconds
/// without decompressing the full state payload.
/// </summary>
public sealed record SaveStateMetadata
{
    public const ushort CurrentFormatVersion = 2;

    public required string GameKey { get; init; }
    public required string GameTitle { get; init; }
    public long GameCode { get; init; }
    public required string ModuleFingerprint { get; init; }
    public ushort FormatVersion { get; init; } = CurrentFormatVersion;
    public DateTimeOffset SavedAtUtc { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string FunctionName { get; init; } = string.Empty;
    public int LineNumber { get; init; }
    public long DayValue { get; init; }
    public long UncompressedPayloadBytes { get; init; }

    /// <summary>The plugins that were linked, in order. A frame or variable of a plugin refers to its place here.</summary>
    public IReadOnlyList<PluginStamp> Plugins { get; init; } = [];
}

/// <summary>
/// Options controlling save state capture and export.
/// </summary>
public sealed record SaveStateCaptureOptions
{
    public static SaveStateCaptureOptions Default { get; } = new();

    /// <summary>Optional human-readable summary label. When null or blank, auto-generated from current execution context.</summary>
    public string? Summary { get; init; }

    /// <summary>Optional explicit UTC timestamp (defaults to <see cref="DateTimeOffset.UtcNow"/>).</summary>
    public DateTimeOffset? SavedAtUtc { get; init; }

    /// <summary>Zstd compression level used when serializing to <c>.hss</c> (default 3).</summary>
    public int CompressionLevel { get; init; } = 3;
}

/// <summary>
/// Options controlling save state restore into a live <see cref="EmueraEngine"/>.
/// </summary>
public sealed record SaveStateRestoreOptions
{
    public static SaveStateRestoreOptions Default { get; } = new();

    /// <summary>
    /// When <see langword="true"/> (default), pushes an Undo checkpoint immediately before overwriting engine state
    /// so an accidental F4 Load State can be undone via <see cref="EmueraEngine.TryUndo"/>.
    /// </summary>
    public bool PushUndoCheckpoint { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), restores or stops BGM playback on <see cref="IAudioBackend"/>.
    /// </summary>
    public bool RestoreAudio { get; init; } = true;

    internal bool KeepsTasksRunning { get; init; }
}

/// <summary>
/// Security bounds enforced by <see cref="SaveStateCodec"/> when parsing untrusted <c>.hss</c> bytes.
/// </summary>
public sealed record SaveStateReadOptions
{
    public static SaveStateReadOptions Default { get; } = new();

    public int MaxMetadataBytes { get; init; } = 1 * 1024 * 1024;
    public long MaxUncompressedPayloadBytes { get; init; } = 512L * 1024 * 1024;
    public int MaxCollectionCount { get; init; } = 4_000_000;
    public int MaxDivNestingDepth { get; init; } = 64;
}

public enum SaveStateRestoreFailureReason : byte
{
    None = 0,
    ModuleFingerprintMismatch = 1,
    InvalidFormat = 2,
    UnsupportedFormatVersion = 3,
    CorruptPayload = 4,
    StateDisposed = 5,
    InvalidState = 6,

    /// <summary>The state was taken inside plugin code and other plugins are linked now.</summary>
    PluginMismatch = 7,
}

public sealed record SaveStateRestoreResult(
    bool Succeeded,
    SaveStateRestoreFailureReason FailureReason = SaveStateRestoreFailureReason.None,
    string? ErrorMessage = null,
    SaveStateMetadata? Metadata = null,
    string? ExpectedModuleFingerprint = null,
    string? ActualModuleFingerprint = null)
{
    public static SaveStateRestoreResult Success(SaveStateMetadata metadata) =>
        new(true, SaveStateRestoreFailureReason.None, null, metadata);

    public static SaveStateRestoreResult Failure(
        SaveStateRestoreFailureReason reason,
        string errorMessage,
        SaveStateMetadata? metadata = null,
        string? expectedFingerprint = null,
        string? actualFingerprint = null) =>
        new(false, reason, errorMessage, metadata, expectedFingerprint, actualFingerprint);
}

public sealed record SaveStateSlotInfo(
    int SlotIndex,
    bool Exists,
    SaveStateMetadata? Metadata = null,
    long StoredBytes = 0,
    bool IsCorrupt = false,
    string? ErrorMessage = null);

/// <summary>
/// Immutable, self-contained in-memory snapshot of an entire <see cref="EmueraEngine"/> instance.
/// Safe to restore multiple times without consuming or mutating the snapshot, and serializable to unified <c>.hss</c> bytes via <see cref="SaveStateCodec"/>.
/// Dispose when no longer needed to release owned offscreen graphics surface buffers.
/// </summary>
public sealed class EngineSaveState : IDisposable
{
    private EngineSaveStatePayload? _payload;
    private bool _disposed;

    internal EngineSaveState(SaveStateMetadata metadata, EngineSaveStatePayload payload)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(payload);
        Metadata = metadata;
        _payload = payload;
    }

    public SaveStateMetadata Metadata { get; }

    public bool IsDisposed => _disposed;

    internal EngineSaveStatePayload RequirePayload()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _payload!;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _payload?.Dispose();
        _payload = null;
    }
}

// -----------------------------------------------------------------------------
// Internal Self-Contained Snapshot Payload Models
// -----------------------------------------------------------------------------

internal sealed class EngineSaveStatePayload : IDisposable
{
    private bool _disposed;

    public required VariableStoreSaveStateSnapshot Variables { get; init; }
    public required CharacterStoreSaveStateSnapshot Characters { get; init; }
    public required CallFrameSaveState[] CallStack { get; init; }
    public required EventDispatchCursorSaveState[] EventStack { get; init; }
    public required SystemFlowSaveStateSnapshot SystemFlow { get; init; }
    public required VirtualConsoleBuffer.ConsoleBufferUndoSnapshot Console { get; init; }
    public required GraphicsSaveStateSnapshot Graphics { get; init; }
    public required SpriteSaveStateSnapshot Sprites { get; init; }
    public required EngineRuntimeSaveStateSnapshot Engine { get; init; }
    public ObjectOwnerSaveState[] ObjectOwners { get; init; } = [];
    public Plugins.PluginTaskSaveState[] Tasks { get; init; } = [];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Graphics.Dispose();
    }
}

internal enum VariableSlotStorageEncoding : byte
{
    Unallocated = 0,
    DenseInt = 1,
    PagedInt = 2,
    DenseStr = 3,
    PagedStr = 4,
}

internal readonly record struct PagedIntEntry(int PageIndex, long[] Values);
internal readonly record struct PagedStrEntry(int PageIndex, string?[] Values);

internal sealed record VariableSlotSaveStateEntry(
    int SlotId,
    string Name,
    VariableValueKind ValueKind,
    VariableScopeKind Scope,
    int Rank,
    int Dim0,
    int Dim1,
    int Dim2,
    int TotalLength,
    bool IsSavedata,
    bool IsGlobal,
    bool IsDynamicSlot,
    bool BackingInitialized,
    VariableSlotStorageEncoding Encoding,
    long[]? DenseInt,
    int IntPageCount,
    PagedIntEntry[]? IntPages,
    string?[]? DenseStr,
    int StrPageCount,
    PagedStrEntry[]? StrPages,
    int Owner = -1);

internal sealed record DataTableSaveStateEntry(
    string Name,
    string SchemaXml,
    string DataXml,
    bool CaseSensitive,
    bool IsSavedata,
    bool IsGlobal,
    bool IsStatic);

internal sealed record XmlSaveStateEntry(
    string Key,
    string OuterXml,
    bool IsSavedata,
    bool IsGlobal,
    bool IsStatic);

internal sealed record MapSaveStateEntry(
    string Name,
    KeyValuePair<string, string>[] Entries,
    bool IsSavedata,
    bool IsGlobal,
    bool IsStatic);

internal sealed record VariableStoreSaveStateSnapshot(
    VariableSlotSaveStateEntry[] AllocatedSlots,
    uint[] SfmtState,
    int SfmtIndex,
    DataTableSaveStateEntry[] DataTables,
    XmlSaveStateEntry[] Xmls,
    MapSaveStateEntry[] Maps,
    long ContextLineCount,
    bool LastInputWasTimeout,
    string WindowTitle,
    long LastLoadNo,
    long LastLoadVersion,
    string LastLoadText);

internal readonly record struct CharacterIntSlotSaveState(int DenseIndex, long[] Values);
internal readonly record struct CharacterStrSlotSaveState(int DenseIndex, string?[] Values);

internal sealed record CharacterRecordSaveState(
    bool IsSp,
    CharacterIntSlotSaveState[] IntSlots,
    CharacterStrSlotSaveState[] StrSlots);

internal sealed record CharacterStoreSaveStateSnapshot(
    CharacterSlotSchema[] IntSchemas,
    CharacterSlotSchema[] StrSchemas,
    CharacterRecordSaveState[] Characters);

internal enum BoundRefTargetKind : byte
{
    Unbound = 0,
    GlobalSlot = 1,
    FrameLocalSlot = 2,
    CharacterSlot = 3,
    DetachedInline = 4,
}

internal sealed record BoundRefTargetSaveState(
    BoundRefTargetKind Kind,
    int SlotId = -1,
    string? SlotName = null,
    int FrameIndex = -1,
    int LocalSlotIndex = -1,
    int CharacterIndex = -1,
    long[]? DetachedIntArray = null,
    string[]? DetachedStrArray = null);

internal sealed record FrameLocalSaveState(
    int LocalSlotIndex,
    string Name,
    VariableValueKind ValueKind,
    VariableScopeKind Scope,
    int Rank,
    int Dim0,
    int Dim1,
    int Dim2,
    int Offset,
    int TotalLength,
    bool IsBoundRef,
    long[]? IntArray,
    string[]? StrArray,
    BoundRefTargetSaveState? BoundRefTarget);

internal sealed record CallFrameSaveState(
    int FunctionId,
    string FunctionName,
    int EntryPc,
    int ProgramCounter,
    long[] IntRegisters,
    string[] StrRegisters,
    ushort CallerReturnRegister,
    bool ExpectsStringReturn,
    int? ActiveCatchTargetPc,
    int PassiveDebugGuardEndPc,
    bool IsMethodFunction,
    bool DiscardCallerRegisterWrite,
    long RepeatEnd,
    string? ActiveStrForm,
    string[] NestedStrForms,
    FrameLocalSaveState[] LocalSlots,
    int ArgumentCount = 0,
    int Owner = -1,
    bool IsWrapLayer = false);

internal sealed record EventDispatchCursorSaveState(
    string EventName,
    int CallerStackDepth,
    bool HasOnly,
    int CurrentTier,
    int IndexInTier,
    EventHandlerEntry? ActiveHandler,
    EventHandlerEntry[][] PriorityTiers);

internal sealed record SuspendedModalSaveState(
    SystemFlowState FlowState,
    SystemPhaseKind CurrentPhase,
    CallFrameSaveState[] SavedCallStack,
    EventDispatchCursorSaveState[] SavedEventStack);

internal sealed record SystemFlowSaveStateSnapshot(
    SystemFlowState State,
    SystemPhaseKind CurrentPhase,
    bool IsAwaitingSystemInput,
    int[] ComAbleMap,
    int LastCheckedComCode,
    int LastAddedDisplayCom,
    int PrintedComColumns,
    long DoTrainCom,
    bool NeedWaitAfterEventComEnd,
    long[] CallTrainCommands,
    bool IsCallTrainActive,
    SuspendedModalSaveState? SuspendedModalState,
    int SaveDialogPage,
    int PendingSaveTargetSlot,
    bool[] SlotAvailableFlags);

internal sealed class GraphicsSurfaceSaveStateEntry : IDisposable
{
    private GraphicsSurface? _ownedSurface;
    private bool _disposed;

    private int _id;

    public required int Id
    {
        get => _id;
        init => _id = value;
    }

    public required int Width { get; init; }
    public required int Height { get; init; }
    public required long InstanceToken { get; init; }
    public required long MutationVersion { get; init; }
    public required uint BrushColorArgb { get; init; }
    public required uint PenColorArgb { get; init; }
    public required float PenWidth { get; init; }
    public required GraphicsDashStyle DashStyle { get; init; }
    public required GraphicsDashCap DashCap { get; init; }
    public required string FontFamily { get; init; }
    public required float FontSize { get; init; }
    public required FontStyleFlags FontStyle { get; init; }
    public byte[]? EncodedPng { get; init; }

    public GraphicsSurface? OwnedSurface
    {
        get => _disposed ? null : _ownedSurface;
        init => _ownedSurface = value;
    }

    /// <summary>The same canvas under another id. It is a view: this entry keeps owning the surface.</summary>
    public GraphicsSurfaceSaveStateEntry WithId(int id)
    {
        var copy = (GraphicsSurfaceSaveStateEntry)MemberwiseClone();
        copy._id = id;
        return copy;
    }

    public byte[] GetOrEncodePng()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (EncodedPng is { Length: > 0 })
        {
            return EncodedPng;
        }

        return _ownedSurface is not null
            ? _ownedSurface.EncodeToPng()
            : throw new InvalidOperationException($"Graphics surface {Id} snapshot contains neither live surface nor PNG bytes.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ownedSurface?.Dispose();
        _ownedSurface = null;
    }
}

internal sealed class GraphicsSaveStateSnapshot : IDisposable
{
    private bool _disposed;

    public required GraphicsSurfaceSaveStateEntry[] Surfaces { get; init; }
    public required KeyValuePair<int, byte[]>[] MemorySavedImages { get; init; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = 0; i < Surfaces.Length; i++)
        {
            Surfaces[i].Dispose();
        }
    }
}

internal enum SavedObjectKind : byte
{
    Canvas = 1,
    Sprite = 2,
    Map = 3,
    Xml = 4,
    DataTable = 5,
}

/// <summary>
/// The plugin that an object of the state belongs to, by its place in the plugin table. A canvas has its saved id
/// and the number the plugin gave it, and as its name the plugin's state when that is not the plugin's id.
/// Everything else has the key it is stored under.
/// </summary>
internal sealed record ObjectOwnerSaveState(
    SavedObjectKind Kind,
    string Name,
    int CanvasId,
    int Owner,
    int CanvasNumber);

internal sealed record SpriteFrameSaveStateEntry(
    int? GraphicsId,
    int SrcLeft,
    int SrcTop,
    int SrcRight,
    int SrcBottom,
    int PosX,
    int PosY,
    int DelayMs,
    string? ImageFilePath,
    int ImageFrameIndex,
    byte[]? StaticBitmapPng);

internal sealed record DynamicSpriteSaveStateEntry(
    string Name,
    int Width,
    int Height,
    int PosX,
    int PosY,
    bool IsAnimated,
    SpriteFrameSaveStateEntry[] Frames);

internal sealed record SpriteSaveStateSnapshot(
    DynamicSpriteSaveStateEntry[] DynamicSprites);

internal sealed record EngineRuntimeSaveStateSnapshot(
    EngineStepStatus Status,
    InputRequest? PendingInputRequest,
    PendingScriptInputMeta? PendingScriptInputMeta,
    ButtonDescriptor[] CurrentCycleButtons,
    long InputGeneration,
    long ButtonGeneration,
    long LastAwaitMilliseconds,
    bool IsSkipDisplay,
    int CurrentRedrawMode,
    uint CurrentForeColorRgba,
    uint CurrentBackColorRgba,
    int CurrentFontStyle,
    string CurrentFontName,
    string CurrentAlignmentName,
    string TextBoxText,
    (int X, int Y, int Width)? TextBoxBounds,
    int AnimeTimerIntervalMs,
    long ElapsedAnimationMs,
    bool BitmapCacheEnabledForNextLine,
    int ForceKanaMode,
    bool SkipLogEnabled,
    bool FlowInputEnabled,
    long FlowInputDefaultInt,
    bool FlowInputCanSkip,
    bool FlowInputForceSkip,
    bool FlowInputStringEnabled,
    string FlowInputDefaultStr,
    string LastOutputLog,
    AudioChannelSnapshot BgmChannel,
    LogicalViewport Viewport);
