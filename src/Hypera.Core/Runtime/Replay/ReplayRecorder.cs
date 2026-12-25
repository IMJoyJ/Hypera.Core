using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime.Determinism;

namespace Hypera.Runtime.Replay;

/// <summary>
/// Non-invasive deterministic recorder that wraps an <see cref="EmueraEngine"/>'s
/// <see cref="INondeterministicBoundary"/> and accepted-input stream to capture a bit-exact
/// <see cref="ReplayTape"/> (<c>.hrep</c>) with optional periodic <c>.hss</c> keyframes.
/// </summary>
public sealed class ReplayRecorder : IDisposable
{
    private readonly EmueraEngine _engine;
    private readonly ReplayRecordingOptions _options;
    private readonly INondeterministicBoundary _innerBoundary;
    private readonly RecordingBoundary _recordingBoundary;
    private readonly List<ReplayEvent> _events = [];
    private readonly List<ReplayKeyframe> _keyframes = [];
    private readonly byte[] _initialSnapshotBytes;
    private readonly DateTimeOffset _startedAtUtc;
    private readonly bool _captureNewRandomDraws;

    private readonly HyperaEnvironment _environment;
    private readonly PluginCallLimits? _limits;
    private int _inputCount;
    private int _lastKeyframeInputIndex = -1;
    private bool _stopped;
    private bool _disposed;
    private bool _eventLimitReached;
    private long _recordedBytes;
    private int _emptyLooks;

    public ReplayRecorder(EmueraEngine engine, ReplayRecordingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _options = options ?? ReplayRecordingOptions.Default;
        _startedAtUtc = DateTimeOffset.UtcNow;

        bool useNewRandom = engine.Module.CompilerOptions.UseNewRandom;
        _captureNewRandomDraws = _options.CaptureNewRandomDraws ?? useNewRandom;

        _environment = engine.HostEnvironment;
        _limits = engine.LimitsOfPlugins;

        bool mustStartFromSnapshot = _options.CaptureFromCurrentState || !engine.IsAtCleanInitialState;
        _initialSnapshotBytes = mustStartFromSnapshot
            ? engine.ExportSaveState(new SaveStateCaptureOptions { Summary = "Replay start" })
            : [];

        _innerBoundary = engine.Boundary;
        _recordingBoundary = new RecordingBoundary(this, _innerBoundary, _captureNewRandomDraws);
        engine.Boundary = _recordingBoundary;
        engine.InputAccepted += OnInputAccepted;
        engine.InputRequested += OnInputRequested;
        engine.ConfigChanged += OnConfigChanged;
        if (!engine.ConfigInUse.IsEmpty)
        {
            OnConfigChanged(engine.ConfigInUse);
        }
    }

    public bool IsRecording => !_stopped && !_disposed;
    public bool StartsFromSnapshot => _initialSnapshotBytes.Length > 0;
    public bool EventLimitReached => _eventLimitReached;
    public int EventCount => _events.Count;
    public int InputEventCount => _inputCount;
    public int KeyframeCount => _keyframes.Count;

    public ReplayLiveSnapshot GetLiveSnapshot() =>
        new(
            Mode: IsRecording ? ReplayMode.Recording : ReplayMode.Idle,
            CurrentInputIndex: _inputCount,
            TotalInputCount: _inputCount,
            EventCount: _events.Count,
            KeyframeCount: _keyframes.Count,
            StartsFromSnapshot: StartsFromSnapshot,
            UseNewRandom: _engine.Module.CompilerOptions.UseNewRandom,
            GameTitle: _engine.FastVariables?.GameBase.Title,
            Summary: _options.Summary,
            LastError: _eventLimitReached ? $"Recorded event limit ({_options.MaxEvents:N0}) reached." : null);

    /// <summary>Detaches from the engine and restores its previous <see cref="INondeterministicBoundary"/>.</summary>
    public void Stop()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _engine.InputAccepted -= OnInputAccepted;
        _engine.InputRequested -= OnInputRequested;
        _engine.ConfigChanged -= OnConfigChanged;
        if (ReferenceEquals(_engine.Boundary, _recordingBoundary))
        {
            _engine.Boundary = _innerBoundary;
        }
    }

    /// <summary>Builds an immutable <see cref="ReplayTape"/> snapshot of all recorded events and keyframes so far.</summary>
    public ReplayTape BuildTape(ReplayFaultSummary? faultSummary = null, string? overrideSummary = null, bool isMinimalRepro = false)
    {
        ReplayFaultSummary? effectiveFault = faultSummary
            ?? (_engine.Status == EngineStepStatus.Faulted || _engine.FaultException is not null
                ? MinimalReproExporter.CaptureFaultSummary(_engine)
                : null);

        string finalDigest = _engine.ComputeDeterministicStateDigestHex();
        var header = new ReplayHeader
        {
            FormatVersion = ReplayHeader.CurrentFormatVersion,
            EngineProtocolVersion = ResolveEngineVersion(),
            GameKey = _engine.ComputeGameKey(),
            GameTitle = _engine.FastVariables?.GameBase.Title ?? string.Empty,
            GameCode = _engine.FastVariables?.GameBase.Code ?? 0L,
            ModuleFingerprint = _engine.ComputeModuleFingerprint(),
            PackageFingerprint = _options.PackageFingerprint,
            Plugins = PluginStamp.Of(_engine.Module),
            Environment = _environment,
            PluginLimits = _limits,
            InitialRandomSeed = _engine.InitialRandomSeed,
            UseNewRandom = _engine.Module.CompilerOptions.UseNewRandom,
            StartsFromSnapshot = StartsFromSnapshot,
            IncludesNewRandomDraws = _captureNewRandomDraws,
            IsMinimalRepro = isMinimalRepro,
            CompilerOptions = ReplayCompilerSnapshot.FromOptions(_engine.Module.CompilerOptions, _engine.Options),
            RecordedAtUtc = _startedAtUtc,
            EventCount = _events.Count,
            InputEventCount = _inputCount,
            KeyframeCount = _keyframes.Count,
            FinalStateDigest = finalDigest,
            Summary = !string.IsNullOrWhiteSpace(overrideSummary)
                ? overrideSummary.Trim()
                : (_options.Summary ?? string.Empty),
            FaultSummary = effectiveFault,
        };

        return new ReplayTape(
            header,
            _initialSnapshotBytes.Length > 0 ? (byte[])_initialSnapshotBytes.Clone() : [],
            [.. _events],
            [.. _keyframes]);
    }

    /// <summary>
    /// Builds a compact minimal-reproduction <see cref="ReplayTape"/> trimmed to the nearest safe keyframe
    /// within <paramref name="maxTrailingInputs"/> turns of the current position.
    /// </summary>
    public ReplayTape BuildMinimalReproTape(
        int maxTrailingInputs = 50,
        ReplayFaultSummary? faultSummary = null,
        string? overrideSummary = null)
    {
        ReplayTape full = BuildTape(faultSummary, overrideSummary, isMinimalRepro: true);
        return full.TrimForMinimalRepro(maxTrailingInputs, full.Header.FaultSummary, overrideSummary);
    }

    /// <summary>Serializes the recorded tape directly to a <c>.hrep</c> file atomically.</summary>
    public void SaveToFile(string filePath, int compressionLevel = 3, ReplayFaultSummary? faultSummary = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ReplayTape tape = BuildTape(faultSummary);
        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                ReplayCodec.Serialize(tape, fs, compressionLevel);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }

            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void RecordEvent(ReplayEvent ev)
    {
        if (_stopped || _disposed)
        {
            return;
        }

        _recordedBytes += 64 + Encoding.UTF8.GetByteCount(ev.StringValue ?? string.Empty) + (ev.BinaryPayload?.Length ?? 0);
        if (_eventLimitReached || _events.Count >= _options.MaxEvents || _recordedBytes > ReplayReadOptions.Default.MaxUncompressedEventsBytes)
        {
            _eventLimitReached = true;
            return;
        }

        _emptyLooks = 0;
        _events.Add(ev);
    }

    private void OnInputAccepted(InputRequest request, InputResponse response)
    {
        if (_stopped || _disposed)
        {
            return;
        }

        RecordEvent(ReplayEvent.FromInput(request.Kind, response));
        _inputCount++;
    }

    private void OnConfigChanged(PluginConfigValues inUse) => RecordEvent(ReplayEvent.PluginConfig(inUse));

    private void OnInputRequested(InputRequest request)
    {
        if (_stopped || _disposed)
        {
            return;
        }

        ulong digest = _engine.ComputeDeterministicStateDigest();
        if (_options.CaptureStateDigests)
        {
            RecordEvent(ReplayEvent.StateCheckpointDigest(
                inputIndex: _inputCount,
                digest: digest,
                consoleLines: _engine.ConsoleBuffer.LineCount,
                inputGeneration: request.GenerationId));
        }

        int interval = _options.KeyframeIntervalInputs;
        if (interval <= 0 || _keyframes.Count >= _options.MaxKeyframes)
        {
            return;
        }

        bool shouldCaptureKeyframe =
            (_inputCount == 0 && !StartsFromSnapshot && _lastKeyframeInputIndex < 0) ||
            (_inputCount > 0 && _inputCount != _lastKeyframeInputIndex && (_inputCount % interval == 0));

        if (!shouldCaptureKeyframe)
        {
            return;
        }

        try
        {
            string label = $"Turn {_inputCount}";
            byte[] hssBytes = _engine.ExportSaveState(new SaveStateCaptureOptions { Summary = label });
            _keyframes.Add(new ReplayKeyframe(
                InputIndex: _inputCount,
                EventCursor: _events.Count,
                InputGeneration: request.GenerationId,
                StateDigest: digest,
                Label: label,
                HssBytes: hssBytes));
            _lastKeyframeInputIndex = _inputCount;
        }
        catch
        {
            // Never abort live gameplay recording if an optional keyframe snapshot fails.
        }
    }

    internal static string ResolveEngineVersion()
    {
        AssemblyInformationalVersionAttribute? info =
            typeof(ReplayRecorder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(info?.InformationalVersion))
        {
            int plus = info.InformationalVersion.IndexOf('+');
            return plus > 0 ? info.InformationalVersion[..plus] : info.InformationalVersion;
        }

        return typeof(ReplayRecorder).Assembly.GetName().Version?.ToString(3) ?? ReplayHeader.CurrentEngineProtocolVersion;
    }

    private sealed class RecordingBoundary : INondeterministicBoundary
    {
        private readonly ReplayRecorder _owner;
        private readonly INondeterministicBoundary _inner;
        private readonly bool _captureNewRandomDraws;

        public RecordingBoundary(ReplayRecorder owner, INondeterministicBoundary inner, bool captureNewRandomDraws)
        {
            _owner = owner;
            _inner = inner;
            _captureNewRandomDraws = captureNewRandomDraws;
        }

        public ITimeProvider TimeProvider => _inner.TimeProvider;
        public bool InterceptsNewRandomDraws => _captureNewRandomDraws;

        public DateTime ReadLocalNow()
        {
            DateTime now = _inner.ReadLocalNow();
            _owner.RecordEvent(ReplayEvent.LocalTime(now));
            return now;
        }

        public long ReadUnixTimeMilliseconds()
        {
            long ms = _inner.ReadUnixTimeMilliseconds();
            _owner.RecordEvent(ReplayEvent.UnixTimeMs(ms));
            return ms;
        }

        public long ReadUnixTimeSeconds()
        {
            long sec = _inner.ReadUnixTimeSeconds();
            _owner.RecordEvent(ReplayEvent.UnixTimeSec(sec));
            return sec;
        }

        public long ReadDataTableRowId(long lastRowId)
        {
            long id = _inner.ReadDataTableRowId(lastRowId);
            _owner.RecordEvent(ReplayEvent.DataTableRowId(id));
            return id;
        }

        public long ReadInitialRandomSeed() => _inner.ReadInitialRandomSeed();

        public long ReadUnseededRandomizeSeed()
        {
            long seed = _inner.ReadUnseededRandomizeSeed();
            _owner.RecordEvent(ReplayEvent.UnseededRandomizeSeed(seed));
            return seed;
        }

        public bool TryReplayNewRandomDraw(out long value)
        {
            value = 0L;
            return false;
        }

        public void RecordNewRandomDraw(long value) =>
            _owner.RecordEvent(ReplayEvent.NewRandomDraw(value));

        public long ReadMemoryUsageBytes()
        {
            long bytes = _inner.ReadMemoryUsageBytes();
            _owner.RecordEvent(ReplayEvent.MemoryUsageBytes(bytes));
            return bytes;
        }

        public bool ReadWindowActive(bool liveValue)
        {
            bool active = _inner.ReadWindowActive(liveValue);
            _owner.RecordEvent(ReplayEvent.WindowActive(active));
            return active;
        }

        public bool ReadAudioPlaying(int channel, bool liveValue)
        {
            bool playing = _inner.ReadAudioPlaying(channel, liveValue);
            _owner.RecordEvent(ReplayEvent.AudioPlaying(channel, playing));
            return playing;
        }

        public bool ReadSkipFlag(BoundarySkipKind kind, bool liveValue)
        {
            bool skipping = _inner.ReadSkipFlag(kind, liveValue);
            _owner.RecordEvent(ReplayEvent.SkipFlag(kind, skipping));
            return skipping;
        }

        public bool ReadKeyState(int virtualKeyCode, bool isTriggeredQuery, bool liveValue)
        {
            bool pressed = _inner.ReadKeyState(virtualKeyCode, isTriggeredQuery, liveValue);
            _owner.RecordEvent(ReplayEvent.KeyState(virtualKeyCode, isTriggeredQuery, pressed));
            return pressed;
        }

        public int ReadMouseCoordinate(bool isY, int liveValue)
        {
            int coord = _inner.ReadMouseCoordinate(isY, liveValue);
            _owner.RecordEvent(ReplayEvent.MouseCoord(isY, coord));
            return coord;
        }

        public long ReadElapsedAnimationMs(long liveValue)
        {
            long elapsed = _inner.ReadElapsedAnimationMs(liveValue);
            _owner.RecordEvent(ReplayEvent.ElapsedAnimationMs(elapsed));
            return elapsed;
        }

        public ImmutableArray<PluginTaskNews> ReadTaskNews(ImmutableArray<PluginTaskNews> arrived, bool isWaiting)
        {
            arrived = _inner.ReadTaskNews(arrived, isWaiting);
            _owner._emptyLooks += arrived.IsEmpty && !isWaiting ? 1 : 0;
            foreach (ReplayEvent recorded in TaskEvents.Of(arrived, _owner._emptyLooks))
            {
                _owner.RecordEvent(recorded);
            }

            return arrived;
        }

        public PluginWaitEnd ReadTaskWait(PluginWaitEnd liveValue)
        {
            PluginWaitEnd end = _inner.ReadTaskWait(liveValue);
            if (end != PluginWaitEnd.None)
            {
                _owner.RecordEvent(ReplayEvent.TaskWaitEnded(end));
            }

            return end;
        }

        public bool ReadTaskRequest(long taskId, string digest)
        {
            _owner.RecordEvent(ReplayEvent.RequestSent(taskId, digest));
            return _inner.ReadTaskRequest(taskId, digest);
        }
    }
}
