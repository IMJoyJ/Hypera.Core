using Hypera.Localization;
using Hypera.Configuration;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;

namespace Hypera.Persistence.Replay;

/// <summary>
/// Wire-format feature flags stored in the 12-byte <c>.hrep</c> header prefix.
/// Unknown flag bits are strictly rejected on read.
/// </summary>
[Flags]
public enum ReplayFormatFlags : ushort
{
    None = 0,
    ZstdCompressedEvents = 1 << 0,
    HasKeyframes = 1 << 1,
    HasInitialSnapshot = 1 << 2,
    IsMinimalRepro = 1 << 3,
    IncludesNewRandomDraws = 1 << 4,
    KnownMask = ZstdCompressedEvents | HasKeyframes | HasInitialSnapshot | IsMinimalRepro | IncludesNewRandomDraws,
}

/// <summary>
/// Discriminator for each ordered event recorded in a deterministic <c>.hrep</c> tape.
/// Range <c>0x80..0x9F</c> is for the tasks of plugins.
/// </summary>
public enum ReplayEventKind : byte
{
    InputResponse = 1,
    LocalTime = 2,
    UnixTimeMs = 3,
    UnixTimeSec = 4,
    UnseededRandomizeSeed = 5,
    NewRandomDraw = 6,
    DataTableRowId = 7,
    MemoryUsageBytes = 8,
    WindowActive = 9,
    SkipFlag = 10,
    KeyState = 11,
    MouseCoord = 12,
    ElapsedAnimationMs = 13,
    StateCheckpointDigest = 14,
    AudioPlaying = 15,
    PluginConfig = 16,

    // Tasks of plugins
    AsyncTaskCompleted = 0x80,
    HttpResponseChunk = 0x81,
    WebSocketFrame = 0x82,
    AsyncWaitTimedOut = 0x83,
    RequestSent = 0x84,
}

/// <summary>
/// Compact immutable event record captured on the deterministic replay tape.
/// </summary>
public readonly record struct ReplayEvent(
    ReplayEventKind Kind,
    long Int64Value = 0L,
    int Int32Aux0 = 0,
    int Int32Aux1 = 0,
    byte Flags = 0,
    long GenerationId = 0L,
    string? StringValue = null,
    InputHitTestSlots HitTest = default,
    byte[]? BinaryPayload = null)
{
    public const byte InputFlagIsTimeout = 1 << 0;
    public const byte InputFlagHasIntValue = 1 << 1;
    public const byte InputFlagHasStringValue = 1 << 2;

    public static ReplayEvent FromInput(InputRequestKind expectedKind, InputResponse response)
    {
        byte flags = 0;
        if (response.IsTimeout)
        {
            flags |= InputFlagIsTimeout;
        }

        if (response.IntValue.HasValue)
        {
            flags |= InputFlagHasIntValue;
        }

        if (response.StringValue is not null)
        {
            flags |= InputFlagHasStringValue;
        }

        return new ReplayEvent(
            ReplayEventKind.InputResponse,
            Int64Value: response.IntValue ?? 0L,
            Int32Aux0: (int)expectedKind,
            Int32Aux1: 0,
            Flags: flags,
            GenerationId: response.GenerationId,
            StringValue: response.StringValue,
            HitTest: response.HitTest);
    }

    public InputRequestKind ExpectedInputKind => (InputRequestKind)Int32Aux0;

    public InputResponse ToInputResponse(long liveGenerationId)
    {
        bool isTimeout = (Flags & InputFlagIsTimeout) != 0;
        long? intValue = (Flags & InputFlagHasIntValue) != 0 ? Int64Value : null;
        string? strValue = (Flags & InputFlagHasStringValue) != 0 ? StringValue : null;
        return new InputResponse(
            liveGenerationId,
            IsTimeout: isTimeout,
            IntValue: intValue,
            StringValue: strValue,
            HitTest: HitTest);
    }

    public static ReplayEvent LocalTime(DateTime localNow) =>
        new(ReplayEventKind.LocalTime, Int64Value: localNow.Ticks);

    public static ReplayEvent UnixTimeMs(long unixMs) =>
        new(ReplayEventKind.UnixTimeMs, Int64Value: unixMs);

    public static ReplayEvent UnixTimeSec(long unixSec) =>
        new(ReplayEventKind.UnixTimeSec, Int64Value: unixSec);

    public static ReplayEvent UnseededRandomizeSeed(long seed) =>
        new(ReplayEventKind.UnseededRandomizeSeed, Int64Value: seed);

    public static ReplayEvent NewRandomDraw(long value) =>
        new(ReplayEventKind.NewRandomDraw, Int64Value: value);

    public static ReplayEvent DataTableRowId(long rowId) =>
        new(ReplayEventKind.DataTableRowId, Int64Value: rowId);

    public static ReplayEvent MemoryUsageBytes(long bytes) =>
        new(ReplayEventKind.MemoryUsageBytes, Int64Value: bytes);

    public static ReplayEvent WindowActive(bool isActive) =>
        new(ReplayEventKind.WindowActive, Flags: isActive ? (byte)1 : (byte)0);

    public static ReplayEvent SkipFlag(BoundarySkipKind kind, bool isSkipping) =>
        new(ReplayEventKind.SkipFlag, Int32Aux0: (int)kind, Flags: isSkipping ? (byte)1 : (byte)0);

    public static ReplayEvent KeyState(int virtualKeyCode, bool isTriggeredQuery, bool isPressed) =>
        new(
            ReplayEventKind.KeyState,
            Int32Aux0: virtualKeyCode,
            Int32Aux1: isTriggeredQuery ? 1 : 0,
            Flags: isPressed ? (byte)1 : (byte)0);

    public static ReplayEvent MouseCoord(bool isY, int value) =>
        new(ReplayEventKind.MouseCoord, Int32Aux0: value, Flags: isY ? (byte)1 : (byte)0);

    public static ReplayEvent AudioPlaying(int channel, bool isPlaying) =>
        new(ReplayEventKind.AudioPlaying, Int32Aux0: channel, Flags: isPlaying ? (byte)1 : (byte)0);

    public static ReplayEvent ElapsedAnimationMs(long elapsedMs) =>
        new(ReplayEventKind.ElapsedAnimationMs, Int64Value: elapsedMs);

    public static ReplayEvent PluginConfig(PluginConfigValues inUse)
    {
        ArgumentNullException.ThrowIfNull(inUse);
        return new(ReplayEventKind.PluginConfig, BinaryPayload: inUse.ToUtf8Json());
    }

    public static ReplayEvent TaskWaitEnded(PluginWaitEnd end) =>
        new(ReplayEventKind.AsyncWaitTimedOut, Flags: (byte)end);

    public static ReplayEvent RequestSent(long taskId, string digest) =>
        new(ReplayEventKind.RequestSent, Int64Value: taskId, StringValue: digest);

    public static ReplayEvent StateCheckpointDigest(int inputIndex, ulong digest, int consoleLines, long inputGeneration) =>
        new(
            ReplayEventKind.StateCheckpointDigest,
            Int64Value: unchecked((long)digest),
            Int32Aux0: inputIndex,
            Int32Aux1: consoleLines,
            GenerationId: inputGeneration);
}

/// <summary>
/// Semantic compiler options snapshot stored in the <c>.hrep</c> header for reproducibility auditing.
/// </summary>
public sealed record ReplayCompilerSnapshot
{
    public bool IgnoreCase { get; init; } = true;
    public bool UseNewRandom { get; init; }
    public bool CompatiRAND { get; init; }
    public bool SkiaRealNumericProfile { get; init; }
    public bool UseScopedVariableInstruction { get; init; }
    public string OptimizationProfile { get; init; } = nameof(BytecodeOptimizationProfile.DebugOptimized);
    public int LanguageCodePage { get; init; } = 932;

    public static ReplayCompilerSnapshot FromOptions(CompilerOptions compiler, RuntimeOptions runtime)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(runtime);
        return new ReplayCompilerSnapshot
        {
            IgnoreCase = compiler.IgnoreCase,
            UseNewRandom = compiler.UseNewRandom,
            CompatiRAND = compiler.CompatiRAND,
            SkiaRealNumericProfile = compiler.SkiaRealNumericProfile,
            UseScopedVariableInstruction = compiler.UseScopedVariableInstruction,
            OptimizationProfile = compiler.OptimizationProfile.ToString(),
            LanguageCodePage = runtime.LanguageCodePage,
        };
    }
}

/// <summary>
/// Sanitized diagnostic summary embedded into crash-reproduction <c>.hrep</c> packages.
/// Never records local absolute filesystem paths or user secrets.
/// </summary>
public sealed record ReplayFaultSummary
{
    public string ExceptionType { get; init; } = string.Empty;
    public string ExceptionMessage { get; init; } = string.Empty;
    public IReadOnlyList<string> ErbStackTrace { get; init; } = [];
    public IReadOnlyList<string> RecentConsoleLines { get; init; } = [];
    public string EngineVersion { get; init; } = string.Empty;
    public string RuntimeDescription { get; init; } = string.Empty;
    public string OsDescription { get; init; } = string.Empty;
    public DateTimeOffset CapturedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Plain UTF-8 JSON header embedded at the start of every <c>.hrep</c> file so tools and hosts
/// can inspect replay metadata in microseconds without decompressing the event tape or keyframes.
/// </summary>
public sealed record ReplayHeader
{
    public const ushort CurrentFormatVersion = 2;
    public const string CurrentEngineProtocolVersion = "6.0.0";

    public ushort FormatVersion { get; init; } = CurrentFormatVersion;
    public string EngineProtocolVersion { get; init; } = CurrentEngineProtocolVersion;
    public string GameKey { get; init; } = string.Empty;
    public string GameTitle { get; init; } = string.Empty;
    public long GameCode { get; init; }
    public string ModuleFingerprint { get; init; } = string.Empty;
    public string? PackageFingerprint { get; init; }
    /// <summary>The plugins that were linked, in order; null in a replay of an older Hypera.</summary>
    public IReadOnlyList<PluginStamp>? Plugins { get; init; }

    /// <summary>What <c>HPR_ENV_*</c> read while recording; null in a replay of an older Hypera.</summary>
    public HyperaEnvironment? Environment { get; init; }

    public PluginCallLimits? PluginLimits { get; init; }

    public long InitialRandomSeed { get; init; }
    public bool UseNewRandom { get; init; }
    public bool StartsFromSnapshot { get; init; }
    public bool IncludesNewRandomDraws { get; init; }
    public bool IsMinimalRepro { get; init; }
    public ReplayCompilerSnapshot CompilerOptions { get; init; } = new();
    public DateTimeOffset RecordedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public int EventCount { get; init; }
    public int InputEventCount { get; init; }
    public int KeyframeCount { get; init; }
    public string? FinalStateDigest { get; init; }
    public string Summary { get; init; } = string.Empty;
    public ReplayFaultSummary? FaultSummary { get; init; }
}

/// <summary>
/// Embedded <c>.hss</c> save-state keyframe anchored at an exact <see cref="InputIndex"/> and
/// <see cref="EventCursor"/> for fast timeline scrubbing and minimal repro trimming.
/// </summary>
public sealed record ReplayKeyframe(
    int InputIndex,
    int EventCursor,
    long InputGeneration,
    ulong StateDigest,
    string Label,
    byte[] HssBytes);

/// <summary>
/// Complete in-memory representation of a deterministic <c>.hrep</c> replay tape.
/// </summary>
public sealed class ReplayTape
{
    public ReplayTape(
        ReplayHeader header,
        byte[]? initialSnapshotBytes,
        IReadOnlyList<ReplayEvent> events,
        IReadOnlyList<ReplayKeyframe> keyframes)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(keyframes);

        Header = header;
        InitialSnapshotBytes = initialSnapshotBytes ?? [];
        Events = events;
        Keyframes = keyframes;
    }

    public ReplayHeader Header { get; }
    public byte[] InitialSnapshotBytes { get; }
    public IReadOnlyList<ReplayEvent> Events { get; }
    public IReadOnlyList<ReplayKeyframe> Keyframes { get; }

    /// <summary>
    /// Offline-trims this tape to start from the nearest embedded keyframe keeping at most
    /// <paramref name="maxTrailingInputs"/> input turns (or returns a minimal-repro tagged copy if no suitable keyframe exists).
    /// </summary>
    public ReplayTape TrimForMinimalRepro(
        int maxTrailingInputs = 50,
        ReplayFaultSummary? overrideFault = null,
        string? overrideSummary = null)
    {
        int clampedMax = Math.Max(1, maxTrailingInputs);
        int totalInputs = Header.InputEventCount;
        int minStartInput = Math.Max(0, totalInputs - clampedMax);

        ReplayKeyframe? anchor = null;
        for (int i = Keyframes.Count - 1; i >= 0; i--)
        {
            ReplayKeyframe candidate = Keyframes[i];
            if (candidate.EventCursor >= 0 &&
                candidate.EventCursor <= Events.Count &&
                candidate.HssBytes.Length > 0 &&
                candidate.InputIndex <= minStartInput)
            {
                anchor = candidate;
                break;
            }
        }

        if (anchor is null && Keyframes.Count > 0)
        {
            // Fall back to the latest valid keyframe that still precedes at least one event.
            for (int i = Keyframes.Count - 1; i >= 0; i--)
            {
                ReplayKeyframe candidate = Keyframes[i];
                if (candidate.EventCursor >= 0 &&
                    candidate.EventCursor < Events.Count &&
                    candidate.HssBytes.Length > 0)
                {
                    anchor = candidate;
                    break;
                }
            }
        }

        if (anchor is null)
        {
            ReplayHeader taggedHeader = Header with
            {
                IsMinimalRepro = true,
                Summary = string.IsNullOrWhiteSpace(overrideSummary) ? Header.Summary : overrideSummary.Trim(),
                FaultSummary = overrideFault ?? Header.FaultSummary,
            };
            return new ReplayTape(taggedHeader, InitialSnapshotBytes, Events, Keyframes);
        }

        int sliceStart = anchor.EventCursor;
        var slicedEvents = new List<ReplayEvent>(Events.Count - sliceStart + 1);
        PluginConfigValues config = ConfigBefore(sliceStart);
        if (!config.IsEmpty)
        {
            slicedEvents.Add(ReplayEvent.PluginConfig(config));
        }

        int cursorShift = sliceStart - slicedEvents.Count;
        int inputCount = 0;
        for (int i = sliceStart; i < Events.Count; i++)
        {
            ReplayEvent ev = Events[i];
            if (ev.Kind == ReplayEventKind.InputResponse)
            {
                inputCount++;
            }
            else if (ev.Kind == ReplayEventKind.StateCheckpointDigest)
            {
                ev = ev with { Int32Aux0 = Math.Max(0, ev.Int32Aux0 - anchor.InputIndex) };
            }

            slicedEvents.Add(ev);
        }

        var shiftedKeyframes = new List<ReplayKeyframe>();
        for (int i = 0; i < Keyframes.Count; i++)
        {
            ReplayKeyframe kf = Keyframes[i];
            if (kf.EventCursor > sliceStart && kf.HssBytes.Length > 0)
            {
                shiftedKeyframes.Add(new ReplayKeyframe(
                    InputIndex: Math.Max(0, kf.InputIndex - anchor.InputIndex),
                    EventCursor: kf.EventCursor - cursorShift,
                    InputGeneration: kf.InputGeneration,
                    StateDigest: kf.StateDigest,
                    Label: kf.Label,
                    HssBytes: kf.HssBytes));
            }
        }

        ReplayHeader trimmedHeader = Header with
        {
            StartsFromSnapshot = true,
            IsMinimalRepro = true,
            EventCount = slicedEvents.Count,
            InputEventCount = inputCount,
            KeyframeCount = shiftedKeyframes.Count,
            Summary = string.IsNullOrWhiteSpace(overrideSummary)
                ? (string.IsNullOrWhiteSpace(Header.Summary) ? $"Minimal repro ({inputCount} inputs)" : Header.Summary)
                : overrideSummary.Trim(),
            FaultSummary = overrideFault ?? Header.FaultSummary,
        };

        return new ReplayTape(trimmedHeader, anchor.HssBytes, slicedEvents, shiftedKeyframes);
    }

    internal PluginConfigValues ConfigBefore(int eventCursor)
    {
        for (int i = eventCursor - 1; i >= 0; i--)
        {
            if (Events[i] is { Kind: ReplayEventKind.PluginConfig, BinaryPayload: { } json })
            {
                return PluginConfigValues.TryParse(json, null, out PluginConfigValues values, out _) ? values : PluginConfigValues.Empty;
            }
        }

        return PluginConfigValues.Empty;
    }
}

/// <summary>
/// Hard safety bounds enforced by <see cref="ReplayCodec"/> against malformed files and decompression bombs.
/// </summary>
public sealed record ReplayReadOptions
{
    public static ReplayReadOptions Default { get; } = new();

    public int MaxHeaderJsonBytes { get; init; } = 1 * 1024 * 1024;
    public long MaxUncompressedEventsBytes { get; init; } = 64L * 1024 * 1024;
    public long MaxCompressedEventsBytes { get; init; } = 64L * 1024 * 1024;
    public int MaxEventCount { get; init; } = 5_000_000;
    public int MaxKeyframeCount { get; init; } = 2_048;
    public int MaxSingleSnapshotBytes { get; init; } = 64 * 1024 * 1024;
    public long MaxTotalSnapshotBytes { get; init; } = 256L * 1024 * 1024;
}

public enum ReplayFailureReason : byte
{
    None = 0,
    InvalidMagic = 1,
    UnsupportedVersion = 2,
    UnsupportedFlags = 3,
    CorruptHeader = 4,
    ChecksumMismatch = 5,
    LimitExceeded = 6,
    CorruptPayload = 7,
    UnknownEventKind = 8,
}

public sealed class ReplayFormatException : IOException
{
    public ReplayFormatException(ReplayFailureReason failureReason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        FailureReason = failureReason;
    }

    public ReplayFailureReason FailureReason { get; }

    /// <summary>
    /// What to tell the user. A recording is read before there is an engine and its language, so a host names the
    /// language here; without this the recording of a newer version is described in the default language.
    /// </summary>
    public string Describe(string? language) => Describe(FailureReason, Message, language)!;

    /// <inheritdoc cref="Describe(string?)"/>
    public static string? Describe(ReplayFailureReason reason, string? message, string? language) =>
        reason is ReplayFailureReason.UnsupportedVersion or ReplayFailureReason.UnknownEventKind
            ? HyperaLocalizer.Default.Format(
                "diag.replay_newer_version",
                language,
                "This replay was made by a newer Hypera and cannot be played.")
            : message;
}
