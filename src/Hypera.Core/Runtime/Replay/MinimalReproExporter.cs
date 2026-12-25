using System.Runtime.InteropServices;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Persistence.Replay;

namespace Hypera.Runtime.Replay;

/// <summary>
/// Builds compact, privacy-safe minimal crash-reproduction <c>.hrep</c> packages from either an active
/// <see cref="ReplayRecorder"/> or an unrecorded <see cref="EmueraEngine"/> fault/rollback point.
/// </summary>
public static class MinimalReproExporter
{
    private const int DefaultRecentConsoleLines = 40;

    /// <summary>
    /// Captures a sanitized <see cref="ReplayFaultSummary"/> containing exception details, ERB stack frames,
    /// recent console output, and neutral runtime metadata (never local absolute filesystem paths).
    /// </summary>
    public static ReplayFaultSummary CaptureFaultSummary(
        EmueraEngine engine,
        Exception? overrideException = null,
        int maxConsoleLines = DefaultRecentConsoleLines)
    {
        ArgumentNullException.ThrowIfNull(engine);
        Exception? ex = overrideException ?? engine.FaultException;

        IReadOnlyList<SourceLocation> stack = engine.GetSourceStackTrace();
        var erbFrames = new List<string>(stack.Count);
        for (int i = 0; i < stack.Count; i++)
        {
            SourceLocation loc = stack[i];
            erbFrames.Add(loc.LineNo > 0 ? $"{loc.DisplayName}:{loc.LineNo}" : loc.DisplayName);
        }

        IReadOnlyList<string> allLines = engine.ConsoleBuffer.GetAllPlainTextLines();
        int take = Math.Clamp(maxConsoleLines, 0, allLines.Count);
        var recentLines = new List<string>(take);
        for (int i = allLines.Count - take; i < allLines.Count; i++)
        {
            recentLines.Add(allLines[i]);
        }

        return new ReplayFaultSummary
        {
            ExceptionType = ex?.GetType().Name ?? string.Empty,
            ExceptionMessage = ex?.Message ?? string.Empty,
            ErbStackTrace = erbFrames,
            RecentConsoleLines = recentLines,
            EngineVersion = ReplayRecorder.ResolveEngineVersion(),
            RuntimeDescription = RuntimeInformation.FrameworkDescription,
            OsDescription = RuntimeInformation.OSDescription,
            CapturedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Exports a minimal reproduction <c>.hrep</c> tape from an active <see cref="ReplayRecorder"/> by slicing
    /// from the closest keyframe within <paramref name="maxTrailingInputs"/> turns.
    /// </summary>
    public static ReplayTape ExportFromRecorder(
        ReplayRecorder recorder,
        int maxTrailingInputs = 50,
        ReplayFaultSummary? overrideFault = null,
        string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        return recorder.BuildMinimalReproTape(maxTrailingInputs, overrideFault, summary);
    }

    /// <summary>
    /// Exports a minimal reproduction <c>.hrep</c> tape from an unrecorded <see cref="EmueraEngine"/>.
    /// When the engine is paused right before the triggering input (for instance, immediately after
    /// automatic fault rollback with <see cref="EmueraEngine.LastAcceptedInput"/> populated), captures the
    /// pre-fault <c>.hss</c> snapshot plus the single triggering input event so the crash reproduces on playback.
    /// Otherwise packages the current <c>.hss</c> snapshot alongside the captured <see cref="ReplayFaultSummary"/>.
    /// </summary>
    public static ReplayTape ExportFromEngineState(
        EmueraEngine engine,
        ReplayFaultSummary? faultSummary = null,
        bool includeLastAcceptedInput = false,
        string? packageFingerprint = null,
        string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(engine);

        byte[] snapshotBytes = engine.ExportSaveState(new SaveStateCaptureOptions
        {
            Summary = "Minimal repro start",
        });

        var events = new List<ReplayEvent>(2);
        if (!engine.ConfigInUse.IsEmpty)
        {
            events.Add(ReplayEvent.PluginConfig(engine.ConfigInUse));
        }

        int inputCount = 0;
        if (includeLastAcceptedInput &&
            engine.Status == EngineStepStatus.WaitingInput &&
            engine.LastAcceptedInputRequest is { } lastReq &&
            engine.LastAcceptedInput is { } lastResp)
        {
            events.Add(ReplayEvent.FromInput(lastReq.Kind, lastResp));
            inputCount++;
        }

        ReplayFaultSummary? effectiveFault = faultSummary
            ?? (engine.FaultException is not null || engine.Status == EngineStepStatus.Faulted
                ? CaptureFaultSummary(engine)
                : null);

        var header = new ReplayHeader
        {
            FormatVersion = ReplayHeader.CurrentFormatVersion,
            EngineProtocolVersion = ReplayRecorder.ResolveEngineVersion(),
            GameKey = engine.ComputeGameKey(),
            GameTitle = engine.FastVariables?.GameBase.Title ?? string.Empty,
            GameCode = engine.FastVariables?.GameBase.Code ?? 0L,
            ModuleFingerprint = engine.ComputeModuleFingerprint(),
            PackageFingerprint = packageFingerprint,
            Plugins = PluginStamp.Of(engine.Module),
            Environment = engine.HostEnvironment,
            PluginLimits = engine.LimitsOfPlugins,
            InitialRandomSeed = engine.InitialRandomSeed,
            UseNewRandom = engine.Module.CompilerOptions.UseNewRandom,
            StartsFromSnapshot = true,
            IncludesNewRandomDraws = false,
            IsMinimalRepro = true,
            CompilerOptions = ReplayCompilerSnapshot.FromOptions(engine.Module.CompilerOptions, engine.Options),
            RecordedAtUtc = DateTimeOffset.UtcNow,
            EventCount = events.Count,
            InputEventCount = inputCount,
            KeyframeCount = 0,
            FinalStateDigest = null,
            Summary = !string.IsNullOrWhiteSpace(summary)
                ? summary.Trim()
                : (effectiveFault is not null && !string.IsNullOrWhiteSpace(effectiveFault.ExceptionType)
                    ? $"Minimal repro: {effectiveFault.ExceptionType}"
                    : "Minimal repro snapshot"),
            FaultSummary = effectiveFault,
        };

        return new ReplayTape(header, snapshotBytes, events, []);
    }
}
