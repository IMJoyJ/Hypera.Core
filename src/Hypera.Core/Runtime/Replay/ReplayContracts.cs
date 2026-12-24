using Hypera.Persistence.Replay;

namespace Hypera.Runtime.Replay;

/// <summary>
/// Options controlling deterministic <c>.hrep</c> recording behavior.
/// </summary>
public sealed record ReplayRecordingOptions
{
    public static ReplayRecordingOptions Default { get; } = new();

    /// <summary>
    /// When <see langword="true"/>, captures an initial <c>.hss</c> snapshot immediately so recording can
    /// start mid-game. When <see langword="false"/>, starts from the clean initial engine state (if the engine
    /// has already executed past initial state, an initial snapshot is captured automatically).
    /// </summary>
    public bool CaptureFromCurrentState { get; init; }

    /// <summary>
    /// Automatically embeds a lightweight <c>.hss</c> keyframe every N accepted inputs for fast timeline seeking
    /// and minimal-repro trimming. Set to <c>0</c> to disable automatic keyframes.
    /// </summary>
    public int KeyframeIntervalInputs { get; init; } = 10;

    /// <summary>
    /// Controls whether <c>UseNewRandom</c> (<see cref="System.Random"/>) draws are captured into the tape.
    /// <see langword="null"/> (default) automatically enables capture when <c>CompilerOptions.UseNewRandom == true</c>
    /// so playback remains bit-exact across .NET versions and keyframe seeks, while staying zero-overhead for SFMT.
    /// </summary>
    public bool? CaptureNewRandomDraws { get; init; }

    /// <summary>
    /// When <see langword="true"/> (default), emits compact 64-bit state digests at each input boundary
    /// so playback can pinpoint exact divergence points.
    /// </summary>
    public bool CaptureStateDigests { get; init; } = true;

    /// <summary>Maximum number of recorded events retained in memory to guard against runaway infinite loops.</summary>
    public int MaxEvents { get; init; } = 2_000_000;

    /// <summary>Maximum number of embedded keyframes retained in memory.</summary>
    public int MaxKeyframes { get; init; } = 256;

    /// <summary>Optional SHA-256 fingerprint of the outer <c>.hep</c> package archive.</summary>
    public string? PackageFingerprint { get; init; }

    /// <summary>Optional human-readable label recorded into the tape header.</summary>
    public string? Summary { get; init; }
}

/// <summary>
/// Options controlling deterministic <c>.hrep</c> playback and verification.
/// </summary>
public sealed record ReplayPlaybackOptions
{
    public static ReplayPlaybackOptions Default { get; } = new();

    /// <summary>When <see langword="false"/> (default), rejects tapes whose module SHA-256 fingerprint differs.</summary>
    public bool AllowFingerprintMismatch { get; init; }

    /// <summary>Plays a replay although other plugins are linked than while it was recorded.</summary>
    public bool AllowPluginMismatch { get; init; }

    /// <summary>When <see langword="true"/> (default), verifies recorded <c>StateCheckpointDigest</c> events at each input stop.</summary>
    public bool VerifyStateDigests { get; init; } = true;

    /// <summary>When <see langword="true"/> (default), verifies <see cref="ReplayHeader.FinalStateDigest"/> at tape completion.</summary>
    public bool VerifyFinalStateDigest { get; init; } = true;

    /// <summary>Maximum VM instructions executed per <see cref="EmueraEngine.Step"/> slice during playback.</summary>
    public int MaxInstructionsPerSlice { get; init; } = 500_000;

    /// <summary>Maximum consecutive <see cref="EngineStepStatus.Yielded"/> slices allowed before aborting a single turn.</summary>
    public int MaxSlicesPerTurn { get; init; } = 2_048;

    /// <summary>
    /// When <see langword="true"/> (default) and the tape header carries a recorded <see cref="ReplayFaultSummary"/>,
    /// hitting a runtime fault during playback is treated as expected crash reproduction rather than unexpected divergence.
    /// </summary>
    public bool ExpectRecordedFault { get; init; } = true;
}

public enum ReplayDivergenceKind : byte
{
    None = 0,
    FingerprintMismatch = 1,
    UnexpectedBoundaryEvent = 2,
    BoundaryEventExhausted = 3,
    InputKindMismatch = 4,
    StateDigestMismatch = 5,
    FinalDigestMismatch = 6,
    EngineFaulted = 7,
    SnapshotRestoreFailed = 8,
    ExecutionBudgetExceeded = 9,
    PluginMismatch = 10,
}

public sealed record ReplayDivergence(
    ReplayDivergenceKind Kind,
    int EventIndex,
    int InputIndex,
    string Message,
    string? Expected = null,
    string? Actual = null);

public sealed record ReplayStepResult(
    bool Succeeded,
    bool IsCompleted,
    int CurrentInputIndex,
    int TotalInputCount,
    int EventCursor,
    EngineStepStatus EngineStatus,
    ReplayDivergence? Divergence = null,
    bool FaultReproduced = false);

public sealed record ReplayRunResult(
    bool Succeeded,
    int InputsReplayed,
    int TotalInputCount,
    int EventsConsumed,
    int TotalEventCount,
    EngineStepStatus FinalStatus,
    string FinalStateDigest,
    bool FinalDigestMatched,
    bool FaultReproduced,
    ReplayDivergence? Divergence = null);

public sealed record ReplaySeekResult(
    bool Succeeded,
    int TargetInputIndex,
    int LandedInputIndex,
    bool UsedKeyframe,
    int? KeyframeInputIndex,
    EngineStepStatus EngineStatus,
    ReplayDivergence? Divergence = null);

public enum ReplayMode : byte
{
    Idle = 0,
    Recording = 1,
    Playing = 2,
    Paused = 3,
}

/// <summary>
/// Read-only live status snapshot suitable for host toolbars, status strips, and Web/MAUI polling.
/// </summary>
public sealed record ReplayLiveSnapshot(
    ReplayMode Mode,
    int CurrentInputIndex,
    int TotalInputCount,
    int EventCount,
    int KeyframeCount,
    bool StartsFromSnapshot,
    bool UseNewRandom,
    string? GameTitle = null,
    string? Summary = null,
    string? LastError = null);
