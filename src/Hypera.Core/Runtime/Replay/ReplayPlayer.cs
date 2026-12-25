using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime.Determinism;

namespace Hypera.Runtime.Replay;

/// <summary>
/// Deterministic replay engine driving an <see cref="EmueraEngine"/> instance from a recorded
/// <see cref="ReplayTape"/> (<c>.hrep</c>), supporting single-step advancement, full-speed verification,
/// keyframe-accelerated timeline seeking, divergence detection, and live player takeover.
/// </summary>
public sealed class ReplayPlayer : IDisposable
{
    private readonly ReplayTape _tape;
    private readonly ReplayPlaybackOptions _options;
    private readonly Dictionary<object, Func<Action>> _saveFiles = [];
    private readonly List<(int Interval, Action Restore)> _saveFilesBefore = [];
    private readonly HashSet<(int Interval, object File)> _saveFilesCopied = [];
    private readonly List<Action> _saveFilesAtEnd = [];
    private int _saveFileTurn = -1;
    private int _saveFileFurthestTurn = -1;
    private readonly ReplayingBoundary _replayingBoundary;
    private readonly int _totalInputCount;
    private readonly bool _canSeekWithKeyframes;

    private EmueraEngine _engine;
    private INondeterministicBoundary _originalBoundary;
    private int _originalMaxUndoSteps;
    private HyperaEnvironment _originalEnvironment;
    private PluginCallLimits _originalLimits;
    private int _eventCursor;
    private int _currentInputIndex;
    private bool _initialized;
    private bool _otherPlugins;
    private bool _detached;
    private bool _disposed;
    private ReplayDivergence? _pendingBoundaryDivergence;
    private (int Cursor, int Count) _emptyLooks;

    public ReplayPlayer(EmueraEngine engine, ReplayTape tape, ReplayPlaybackOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(tape);

        _engine = engine;
        _tape = tape;
        _options = options ?? ReplayPlaybackOptions.Default;

        int inputs = 0;
        for (int i = 0; i < tape.Events.Count; i++)
        {
            if (tape.Events[i].Kind == ReplayEventKind.InputResponse)
            {
                inputs++;
            }
        }

        _totalInputCount = inputs;
        // Keyframe .hss snapshots persist full SFMT-19937 state; when UseNewRandom==true,
        // mid-stream keyframes are bit-exact only if NewRandomDraw events were captured.
        _canSeekWithKeyframes = !tape.Header.UseNewRandom || tape.Header.IncludesNewRandomDraws;

        _originalBoundary = engine.Boundary;
        _originalEnvironment = engine.HostEnvironment;
        _originalLimits = engine.Capabilities.Limits;
        _originalMaxUndoSteps = engine.MaxUndoSteps;
        _replayingBoundary = new ReplayingBoundary(this, tape.Header.InitialRandomSeed, tape.Header.IncludesNewRandomDraws);
    }

    private static SaveStateRestoreOptions RestoreOptions { get; } = new() { PushUndoCheckpoint = false, KeepsTasksRunning = true };

    public ReplayTape Tape => _tape;
    public EmueraEngine Engine => _engine;
    public int EventCursor => _eventCursor;
    public int CurrentInputIndex => _currentInputIndex;
    public int TotalInputCount => _totalInputCount;
    public bool IsInitialized => _initialized;

    /// <summary>
    /// False once it is known that other plugins than the recorded ones play the tape: they leave another state
    /// behind, so no digest is compared then.
    /// </summary>
    public bool ComparesDigests => !_otherPlugins;
    public bool IsDetached => _detached;
    public bool IsAtEnd => _currentInputIndex >= _totalInputCount && _eventCursor >= _tape.Events.Count;
    public ReplayDivergence? LastDivergence { get; private set; }

    public ReplayLiveSnapshot GetLiveSnapshot(bool isPaused = false) =>
        new(
            Mode: _detached ? ReplayMode.Idle : (isPaused ? ReplayMode.Paused : ReplayMode.Playing),
            CurrentInputIndex: _currentInputIndex,
            TotalInputCount: _totalInputCount,
            EventCount: _tape.Events.Count,
            KeyframeCount: _tape.Keyframes.Count,
            StartsFromSnapshot: _tape.Header.StartsFromSnapshot,
            UseNewRandom: _tape.Header.UseNewRandom,
            GameTitle: _tape.Header.GameTitle,
            Summary: _tape.Header.Summary,
            LastError: LastDivergence?.Message);

    /// <summary>
    /// Verifies module fingerprint compatibility, attaches the replay boundary, restores the tape start state
    /// (via embedded <c>InitialSnapshot</c> or clean start), and advances to the first waiting input point.
    /// </summary>
    public ReplayStepResult Initialize(Func<long, INondeterministicBoundary, EmueraEngine>? cleanEngineFactory = null)
    {
        using var language = EngineText.Use(_engine.Language, _engine.Module);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_detached)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.replay_init_detached"));
        }

        ReplayDivergence? refused = SelectEngine(cleanEngineFactory);
        return refused is null
            ? Start()
            : new ReplayStepResult(false, false, 0, _totalInputCount, 0, _engine.Status, refused);
    }

    /// <summary>
    /// Settles which engine plays the tape and whether it may, without running or restoring anything.
    /// </summary>
    private ReplayDivergence? SelectEngine(Func<long, INondeterministicBoundary, EmueraEngine>? cleanEngineFactory)
    {
        // The engine given is checked before the factory is asked, so that a refused replay leaves the host as it was.
        ReplayDivergence? refused = CheckEngine();
        if (refused is null && _tape.InitialSnapshotBytes.Length == 0 && cleanEngineFactory is not null)
        {
            RestoreOriginalEngineSettings();
            _engine = cleanEngineFactory(_tape.Header.InitialRandomSeed, _replayingBoundary);
            _originalBoundary = SystemNondeterministicBoundary.Default;
            _originalEnvironment = _engine.HostEnvironment;
            _originalLimits = _engine.Capabilities.Limits;
            _originalMaxUndoSteps = _engine.MaxUndoSteps;
            refused = CheckEngine();
        }

        if (refused is not null)
        {
            LastDivergence = refused;
        }

        return refused;
    }

    /// <summary>Puts the engine that <see cref="SelectEngine"/> settled on at the start of the tape.</summary>
    private ReplayStepResult Start()
    {
        _eventCursor = 0;
        _currentInputIndex = 0;
        _emptyLooks = default;
        _pendingBoundaryDivergence = null;
        LastDivergence = null;

        SeekSaveFiles(int.MinValue);
        BeginSaveFileTurn(-1);
        AttachBoundaryToEngine(_engine);

        if (_tape.InitialSnapshotBytes.Length > 0)
        {
            SaveStateRestoreResult restore = _engine.ImportSaveState(
                _tape.InitialSnapshotBytes,
                RestoreOptions);
            if (!restore.Succeeded)
            {
                var div = new ReplayDivergence(
                    ReplayDivergenceKind.SnapshotRestoreFailed,
                    0,
                    0,
                    DescribeInitialSnapshotFailure(restore));
                LastDivergence = div;
                return new ReplayStepResult(false, false, 0, _totalInputCount, 0, _engine.Status, div);
            }

            UseRecordedConfig();
        }
        else if (_engine.IsAtCleanInitialState)
        {
            UseRecordedConfig();
            _engine.StartSystemFlow();
        }
        else if (_canSeekWithKeyframes && TryFindKeyframeAtInputIndex(0, out ReplayKeyframe? kf0) && kf0 is not null)
        {
            SaveStateRestoreResult restore = _engine.ImportSaveState(
                kf0.HssBytes,
                RestoreOptions);
            if (!restore.Succeeded)
            {
                var div = new ReplayDivergence(
                    ReplayDivergenceKind.SnapshotRestoreFailed,
                    0,
                    0,
                    $"Failed to restore replay keyframe #0: {restore.ErrorMessage}");
                LastDivergence = div;
                return new ReplayStepResult(false, false, 0, _totalInputCount, 0, _engine.Status, div);
            }

            _eventCursor = kf0.EventCursor;
            _emptyLooks = default;
            UseRecordedConfig();
            _currentInputIndex = 0;
            _initialized = true;
            return new ReplayStepResult(true, IsAtEnd, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status);
        }

        _initialized = true;
        return AdvanceUntilInputOrStop();
    }

    /// <summary>Why the current engine cannot play the tape: it runs another game or other plugins.</summary>
    private ReplayDivergence? CheckEngine()
    {
        string actualFingerprint = _engine.ComputeModuleFingerprint();
        // A tape of the format before has the fingerprint of an older bytecode format: its digests tell instead.
        if (!_options.AllowFingerprintMismatch &&
            _tape.Header.FormatVersion >= ReplayHeader.CurrentFormatVersion &&
            !string.IsNullOrWhiteSpace(_tape.Header.ModuleFingerprint) &&
            !string.Equals(actualFingerprint, _tape.Header.ModuleFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new ReplayDivergence(
                ReplayDivergenceKind.FingerprintMismatch,
                EventIndex: 0,
                InputIndex: 0,
                Message: EngineText.Of("diag.replay_other_game"),
                Expected: _tape.Header.ModuleFingerprint,
                Actual: actualFingerprint);
        }

        string? difference = _tape.Header.Plugins is { } recorded
            ? PluginStamp.DescribeDifference(recorded, PluginStamp.Of(_engine.Module))
            : null;
        _otherPlugins = difference is not null && _options.AllowPluginMismatch;
        if (difference is not null && !_options.AllowPluginMismatch)
        {
            return new ReplayDivergence(
                ReplayDivergenceKind.PluginMismatch,
                EventIndex: 0,
                InputIndex: 0,
                Message: EngineText.Of("diag.replay_plugin_mismatch", difference));
        }

        return null;
    }

    private string DescribeBehaviourChange() =>
        EngineText.Of("diag.replay_behaves_differently", _tape.Header.EngineProtocolVersion, _currentInputIndex);

    private string DescribeInitialSnapshotFailure(SaveStateRestoreResult restore)
    {
        // The .hss header is the magic followed by the format version.
        ReadOnlySpan<byte> snapshot = _tape.InitialSnapshotBytes;
        bool older = restore.FailureReason == SaveStateRestoreFailureReason.UnsupportedFormatVersion &&
            BinaryPrimitives.ReadUInt16LittleEndian(snapshot[4..]) < SaveStateMetadata.CurrentFormatVersion;
        return older
            ? EngineText.Of("diag.replay_older_start_state")
            : $"Failed to restore replay initial snapshot: {restore.ErrorMessage}";
    }

    /// <summary>
    /// Feeds the next recorded <see cref="InputResponse"/> into the engine and runs deterministically
    /// until the next <see cref="EngineStepStatus.WaitingInput"/>, completion, or fault.
    /// </summary>
    public ReplayStepResult StepNextInput()
    {
        using var language = EngineText.Use(_engine.Language, _engine.Module);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_detached)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.replay_detached"));
        }

        if (!_initialized)
        {
            ReplayStepResult initRes = Initialize();
            if (!initRes.Succeeded)
            {
                return initRes;
            }
        }

        if (_engine.Status is EngineStepStatus.Completed or EngineStepStatus.Faulted)
        {
            bool faultRepro = _engine.Status == EngineStepStatus.Faulted && IsExpectedRecordedFault();
            return new ReplayStepResult(
                Succeeded: _engine.Status == EngineStepStatus.Completed || faultRepro,
                IsCompleted: true,
                CurrentInputIndex: _currentInputIndex,
                TotalInputCount: _totalInputCount,
                EventCursor: _eventCursor,
                EngineStatus: _engine.Status,
                Divergence: LastDivergence,
                FaultReproduced: faultRepro);
        }

        if (_engine.Status != EngineStepStatus.WaitingInput || _engine.PendingInputRequest is null)
        {
            ReplayStepResult settle = AdvanceUntilInputOrStop();
            if (!settle.Succeeded || _engine.Status != EngineStepStatus.WaitingInput || _engine.PendingInputRequest is null)
            {
                return settle;
            }
        }

        // Consume any pending checkpoint digest recorded right before this input.
        ReplayDivergence? preDigestDiv = ConsumeLeadingCheckpointDigests();
        if (preDigestDiv is not null)
        {
            LastDivergence = preDigestDiv;
            return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, preDigestDiv);
        }

        if (_eventCursor >= _tape.Events.Count)
        {
            return new ReplayStepResult(true, true, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status);
        }

        ReplayEvent nextEv = _tape.Events[_eventCursor];
        if (nextEv.Kind == ReplayEventKind.PluginConfig)
        {
            UseRecordedConfig();
            nextEv = _eventCursor < _tape.Events.Count ? _tape.Events[_eventCursor] : nextEv;
        }

        if (nextEv.Kind != ReplayEventKind.InputResponse)
        {
            var div = new ReplayDivergence(
                ReplayDivergenceKind.UnexpectedBoundaryEvent,
                _eventCursor,
                _currentInputIndex,
                $"Engine requested input ({_engine.PendingInputRequest.Kind}), but tape event #{_eventCursor} is '{nextEv.Kind}'.",
                Expected: nameof(ReplayEventKind.InputResponse),
                Actual: nextEv.Kind.ToString());
            LastDivergence = div;
            return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, div);
        }

        InputRequest liveReq = _engine.PendingInputRequest;
        if (nextEv.ExpectedInputKind != liveReq.Kind)
        {
            var div = new ReplayDivergence(
                ReplayDivergenceKind.InputKindMismatch,
                _eventCursor,
                _currentInputIndex,
                $"Input request kind mismatch at input #{_currentInputIndex}: tape recorded '{nextEv.ExpectedInputKind}', engine requested '{liveReq.Kind}'.",
                Expected: nextEv.ExpectedInputKind.ToString(),
                Actual: liveReq.Kind.ToString());
            LastDivergence = div;
            return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, div);
        }

        _eventCursor++;
        InputResponse response = nextEv.ToInputResponse(liveReq.GenerationId);
        _engine.SubmitInput(response);
        BeginSaveFileTurn(_currentInputIndex);
        _currentInputIndex++;

        return AdvanceUntilInputOrStop();
    }

    /// <summary>
    /// Runs the entire replay tape at full headless speed and verifies boundary determinism and final state digest.
    /// </summary>
    public ReplayRunResult RunToEnd(
        Func<long, INondeterministicBoundary, EmueraEngine>? cleanEngineFactory = null,
        CancellationToken cancellationToken = default)
    {
        using var language = EngineText.Use(_engine.Language, _engine.Module);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_initialized)
        {
            ReplayStepResult initRes = Initialize(cleanEngineFactory);
            if (!initRes.Succeeded)
            {
                return BuildRunResult(initRes.Succeeded, initRes.FaultReproduced, initRes.Divergence);
            }
        }

        while (_currentInputIndex < _totalInputCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_engine.Status is EngineStepStatus.Completed or EngineStepStatus.Faulted)
            {
                break;
            }

            ReplayStepResult step = StepNextInput();
            if (!step.Succeeded)
            {
                return BuildRunResult(false, step.FaultReproduced, step.Divergence);
            }

            if (step.FaultReproduced)
            {
                return BuildRunResult(true, faultReproduced: true, divergence: null);
            }
        }

        bool faultReproduced = _engine.Status == EngineStepStatus.Faulted && IsExpectedRecordedFault();
        string actualFinalDigest = _engine.ComputeDeterministicStateDigestHex();
        bool finalDigestMatched = string.IsNullOrWhiteSpace(_tape.Header.FinalStateDigest) ||
            string.Equals(actualFinalDigest, _tape.Header.FinalStateDigest, StringComparison.OrdinalIgnoreCase);

        if (_options.VerifyFinalStateDigest && ComparesDigests && !finalDigestMatched && !faultReproduced)
        {
            var div = new ReplayDivergence(
                ReplayDivergenceKind.FinalDigestMismatch,
                _eventCursor,
                _currentInputIndex,
                DescribeBehaviourChange(),
                Expected: _tape.Header.FinalStateDigest,
                Actual: actualFinalDigest);
            LastDivergence = div;
            return BuildRunResult(false, false, div, finalDigestMatched: false);
        }

        return BuildRunResult(true, faultReproduced, divergence: null, finalDigestMatched: finalDigestMatched);
    }

    /// <summary>
    /// Seeks directly to <paramref name="targetInputIndex"/> (<c>0..TotalInputCount</c>) using the nearest
    /// embedded <c>.hss</c> keyframe and fast-forwarding any remaining turns deterministically.
    /// </summary>
    public ReplaySeekResult SeekToInputIndex(
        int targetInputIndex,
        Func<long, INondeterministicBoundary, EmueraEngine>? cleanEngineFactory = null,
        CancellationToken cancellationToken = default)
    {
        using var language = EngineText.Use(_engine.Language, _engine.Module);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_detached)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.replay_seek_detached"));
        }

        int clampedTarget = Math.Clamp(targetInputIndex, 0, _totalInputCount);
        bool usedKeyframe = false;
        int? keyframeIndex = null;

        // 1. Check whether an embedded keyframe gets us closer (or is needed to move backwards).
        // A keyframe that cannot be restored (one of an older .hss format, say) is passed over: the turns
        // are replayed instead, from the start when moving backwards.
        bool needRewind = clampedTarget < _currentInputIndex;
        // Keyframes skip the start of the tape, so the plugins and the fingerprint are checked before any of them.
        // The start itself runs only when no keyframe can be used.
        if (!_initialized && SelectEngine(cleanEngineFactory) is { } refused)
        {
            return new ReplaySeekResult(false, clampedTarget, _currentInputIndex, false, null, _engine.Status, refused);
        }

        int keyframeLimit = clampedTarget;
        while (_canSeekWithKeyframes && FindNearestKeyframeAtOrBefore(keyframeLimit) is { } keyframe &&
               (needRewind || !_initialized || keyframe.InputIndex > _currentInputIndex))
        {
            AttachBoundaryToEngine(_engine);
            SaveStateRestoreResult restore = _engine.ImportSaveState(
                keyframe.HssBytes,
                RestoreOptions);
            if (!restore.Succeeded)
            {
                keyframeLimit = keyframe.InputIndex - 1;
                continue;
            }

            SeekSaveFiles(keyframe.InputIndex);
            _eventCursor = keyframe.EventCursor;
            _emptyLooks = default;
            UseRecordedConfig();
            _currentInputIndex = keyframe.InputIndex;
            _pendingBoundaryDivergence = null;
            LastDivergence = null;
            _initialized = true;
            needRewind = false;
            usedKeyframe = true;
            keyframeIndex = keyframe.InputIndex;
            break;
        }

        if (needRewind || !_initialized)
        {
            ReplayStepResult reset = _initialized ? Initialize(cleanEngineFactory) : Start();
            if (!reset.Succeeded)
            {
                return new ReplaySeekResult(false, clampedTarget, _currentInputIndex, false, null, _engine.Status, reset.Divergence);
            }
        }

        // 2. Fast-forward the remaining turns deterministically.
        while (_currentInputIndex < clampedTarget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReplayStepResult step = StepNextInput();
            if (!step.Succeeded)
            {
                return new ReplaySeekResult(false, clampedTarget, _currentInputIndex, usedKeyframe, keyframeIndex, _engine.Status, step.Divergence);
            }

            if (step.IsCompleted)
            {
                break;
            }
        }

        return new ReplaySeekResult(true, clampedTarget, _currentInputIndex, usedKeyframe, keyframeIndex, _engine.Status);
    }

    /// <summary>
    /// Detaches replay control and restores live <see cref="INondeterministicBoundary"/> and undo settings
    /// so the player can seamlessly continue playing from the current frame.
    /// </summary>
    public void DetachAndResumeLive()
    {
        using var language = EngineText.Use(_engine.Language, _engine.Module);
        if (_detached)
        {
            return;
        }

        _detached = true;
        RestoreOriginalEngineSettings();
        _engine.InterruptTasksWithoutCall();
        _saveFiles.Clear();
        _saveFilesBefore.Clear();
        _saveFilesCopied.Clear();
        _saveFilesAtEnd.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachAndResumeLive();
    }

    /// <summary>
    /// Makes the save files what they were at <paramref name="inputIndex"/>, the start of the tape or a keyframe,
    /// as far as the replay has been there.
    /// </summary>
    private void SeekSaveFiles(int inputIndex)
    {
        if (_saveFileTurn >= _saveFileFurthestTurn)
        {
            _saveFilesAtEnd.Clear();
            _saveFilesAtEnd.AddRange(_saveFiles.Values.Select(static copy => copy()));
        }

        foreach (Action restore in _saveFilesAtEnd)
        {
            restore();
        }

        int first = SaveFileInterval(inputIndex);
        foreach ((_, Action restore) in _saveFilesBefore.AsEnumerable().Reverse()
            .Where(copy => copy.Interval >= first)
            .OrderByDescending(static copy => copy.Interval))
        {
            restore();
        }

        _saveFileTurn = Math.Max(-1, inputIndex - 1);
    }

    private void BeginSaveFileTurn(int turn)
    {
        _saveFileTurn = turn;
        _saveFileFurthestTurn = Math.Max(_saveFileFurthestTurn, turn);
    }

    private void KeepSaveFileCopy(object file, Func<Action> copy)
    {
        _saveFiles[file] = copy;
        int interval = SaveFileInterval(_saveFileTurn);
        if (_saveFilesCopied.Add((interval, file)))
        {
            _saveFilesBefore.Add((interval, copy()));
        }
    }

    private int SaveFileInterval(int turn) =>
        _canSeekWithKeyframes ? _tape.Keyframes.Count(keyframe => keyframe.InputIndex <= turn) : 0;

    internal int SaveFileCopyCount => _saveFilesBefore.Count + _saveFilesAtEnd.Count;

    private void AttachBoundaryToEngine(EmueraEngine engine)
    {
        engine.SaveFileJournal = KeepSaveFileCopy;
        engine.MaxUndoSteps = 0;
        engine.Boundary = _replayingBoundary;
        engine.HostEnvironment = _tape.Header.Environment ?? engine.HostEnvironment;
        engine.TakesConfigFromTape = true;
        engine.Capabilities = engine.Capabilities with { Limits = _tape.Header.PluginLimits ?? engine.Capabilities.Limits };
    }

    private void UseRecordedConfig()
    {
        while (_eventCursor < _tape.Events.Count && _tape.Events[_eventCursor].Kind == ReplayEventKind.PluginConfig)
        {
            _eventCursor++;
        }

        PluginConfigValues recorded = _tape.ConfigBefore(_eventCursor);
        _engine.UseConfig(recorded, (plugin, key) => recorded.Find(plugin, key) == "1");
    }

    private void RestoreOriginalEngineSettings()
    {
        if (ReferenceEquals(_engine.Boundary, _replayingBoundary))
        {
            _engine.Boundary = _originalBoundary;
        }

        _engine.MaxUndoSteps = _originalMaxUndoSteps;
        _engine.HostEnvironment = _originalEnvironment;
        _engine.Capabilities = _engine.Capabilities with { Limits = _originalLimits };
        _engine.TakesConfigFromTape = false;
        _engine.SaveFileJournal = null;
    }

    private ReplayStepResult AdvanceUntilInputOrStop()
    {
        int slices = 0;
        while (_engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded or EngineStepStatus.WaitingAsync)
        {
            if (slices++ >= _options.MaxSlicesPerTurn)
            {
                var div = new ReplayDivergence(
                    ReplayDivergenceKind.ExecutionBudgetExceeded,
                    _eventCursor,
                    _currentInputIndex,
                    $"Replay turn exceeded {_options.MaxSlicesPerTurn} VM step slices without reaching input or completion.");
                LastDivergence = div;
                return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, div);
            }

            int cursorBefore = _eventCursor;
            _engine.Step(_options.MaxInstructionsPerSlice);

            if (_pendingBoundaryDivergence is not null)
            {
                LastDivergence = _pendingBoundaryDivergence;
                ReplayDivergence d = _pendingBoundaryDivergence;
                _pendingBoundaryDivergence = null;
                return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, d);
            }

            if (_engine.Status != EngineStepStatus.WaitingAsync || _eventCursor != cursorBefore)
            {
                continue;
            }

            if (_eventCursor >= _tape.Events.Count)
            {
                break;
            }

            LastDivergence = new ReplayDivergence(
                ReplayDivergenceKind.UnexpectedBoundaryEvent,
                _eventCursor,
                _currentInputIndex,
                $"The engine waits for a task, but tape event #{_eventCursor} is '{_tape.Events[_eventCursor].Kind}'.",
                Expected: nameof(ReplayEventKind.AsyncTaskCompleted),
                Actual: _tape.Events[_eventCursor].Kind.ToString());
            return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, LastDivergence);
        }

        if (_engine.Status == EngineStepStatus.Faulted)
        {
            if (IsExpectedRecordedFault())
            {
                return new ReplayStepResult(
                    Succeeded: true,
                    IsCompleted: true,
                    CurrentInputIndex: _currentInputIndex,
                    TotalInputCount: _totalInputCount,
                    EventCursor: _eventCursor,
                    EngineStatus: _engine.Status,
                    Divergence: null,
                    FaultReproduced: true);
            }

            var div = new ReplayDivergence(
                ReplayDivergenceKind.EngineFaulted,
                _eventCursor,
                _currentInputIndex,
                $"Engine faulted unexpectedly during replay: {_engine.FaultException?.GetType().Name}: {_engine.FaultException?.Message}");
            LastDivergence = div;
            return new ReplayStepResult(false, true, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, div);
        }

        if (_engine.Status == EngineStepStatus.WaitingInput)
        {
            ReplayDivergence? digestDiv = ConsumeLeadingCheckpointDigests();
            if (digestDiv is not null)
            {
                LastDivergence = digestDiv;
                return new ReplayStepResult(false, false, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status, digestDiv);
            }
        }

        bool isDone = _engine.Status == EngineStepStatus.Completed || _currentInputIndex >= _totalInputCount;
        return new ReplayStepResult(true, isDone, _currentInputIndex, _totalInputCount, _eventCursor, _engine.Status);
    }

    private ReplayDivergence? ConsumeLeadingCheckpointDigests()
    {
        while (_eventCursor < _tape.Events.Count && _tape.Events[_eventCursor].Kind == ReplayEventKind.StateCheckpointDigest)
        {
            ReplayEvent ev = _tape.Events[_eventCursor++];
            if (!_options.VerifyStateDigests || !ComparesDigests)
            {
                continue;
            }

            ulong expected = unchecked((ulong)ev.Int64Value);
            ulong actual = _engine.ComputeDeterministicStateDigest();
            if (actual != expected)
            {
                return new ReplayDivergence(
                    ReplayDivergenceKind.StateDigestMismatch,
                    _eventCursor - 1,
                    _currentInputIndex,
                    DescribeBehaviourChange(),
                    Expected: expected.ToString("x16", CultureInfo.InvariantCulture),
                    Actual: actual.ToString("x16", CultureInfo.InvariantCulture));
            }
        }

        return null;
    }

    private bool IsExpectedRecordedFault()
    {
        if (!_options.ExpectRecordedFault || _tape.Header.FaultSummary is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_tape.Header.FaultSummary.ExceptionType) || _engine.FaultException is null)
        {
            return true;
        }

        return string.Equals(
            _tape.Header.FaultSummary.ExceptionType,
            _engine.FaultException.GetType().Name,
            StringComparison.Ordinal);
    }

    private ReplayRunResult BuildRunResult(
        bool succeeded,
        bool faultReproduced,
        ReplayDivergence? divergence,
        bool? finalDigestMatched = null)
    {
        string finalDigest = _engine.ComputeDeterministicStateDigestHex();
        bool matched = finalDigestMatched ?? (string.IsNullOrWhiteSpace(_tape.Header.FinalStateDigest) ||
            string.Equals(finalDigest, _tape.Header.FinalStateDigest, StringComparison.OrdinalIgnoreCase));

        return new ReplayRunResult(
            Succeeded: succeeded,
            InputsReplayed: _currentInputIndex,
            TotalInputCount: _totalInputCount,
            EventsConsumed: _eventCursor,
            TotalEventCount: _tape.Events.Count,
            FinalStatus: _engine.Status,
            FinalStateDigest: finalDigest,
            FinalDigestMatched: matched,
            FaultReproduced: faultReproduced,
            Divergence: divergence);
    }

    private bool TryFindKeyframeAtInputIndex(int inputIndex, out ReplayKeyframe? found)
    {
        for (int i = 0; i < _tape.Keyframes.Count; i++)
        {
            ReplayKeyframe kf = _tape.Keyframes[i];
            if (kf.InputIndex == inputIndex && kf.HssBytes.Length > 0)
            {
                found = kf;
                return true;
            }
        }

        found = null;
        return false;
    }

    private ReplayKeyframe? FindNearestKeyframeAtOrBefore(int targetInputIndex)
    {
        ReplayKeyframe? best = null;
        for (int i = 0; i < _tape.Keyframes.Count; i++)
        {
            ReplayKeyframe kf = _tape.Keyframes[i];
            if (kf.HssBytes.Length > 0 &&
                kf.InputIndex <= targetInputIndex &&
                (best is null || kf.InputIndex > best.InputIndex))
            {
                best = kf;
            }
        }

        return best;
    }

    private ImmutableArray<PluginTaskNews> ReadLook(bool isWaiting)
    {
        int looksBefore = _emptyLooks.Cursor == _eventCursor ? _emptyLooks.Count : 0;
        int cursor = _eventCursor;
        if (TaskEvents.TryReadLook(_tape.Events, ref cursor, out ImmutableArray<PluginTaskNews> look, out int recordedLooks)
            && (isWaiting || recordedLooks == looksBefore))
        {
            _eventCursor = cursor;
            return look;
        }

        _emptyLooks = (_eventCursor, looksBefore + (isWaiting ? 0 : 1));
        return [];
    }

    private bool TryConsumeBoundaryEvent(ReplayEventKind expectedKind, out ReplayEvent ev)
    {
        if (_eventCursor >= _tape.Events.Count)
        {
            _pendingBoundaryDivergence ??= new ReplayDivergence(
                ReplayDivergenceKind.BoundaryEventExhausted,
                _eventCursor,
                _currentInputIndex,
                $"Replay tape exhausted while engine requested boundary event '{expectedKind}'.",
                Expected: expectedKind.ToString(),
                Actual: "<EOF>");
            ev = default;
            return false;
        }

        ReplayEvent candidate = _tape.Events[_eventCursor];
        if (candidate.Kind != expectedKind)
        {
            _pendingBoundaryDivergence ??= new ReplayDivergence(
                ReplayDivergenceKind.UnexpectedBoundaryEvent,
                _eventCursor,
                _currentInputIndex,
                $"Boundary event mismatch at event #{_eventCursor}: engine requested '{expectedKind}', tape contains '{candidate.Kind}'.",
                Expected: expectedKind.ToString(),
                Actual: candidate.Kind.ToString());
            ev = default;
            return false;
        }

        _eventCursor++;
        ev = candidate;
        return true;
    }

    private sealed class ReplayingBoundary : INondeterministicBoundary
    {
        private readonly ReplayPlayer _owner;
        private readonly long _initialRandomSeed;
        private readonly bool _interceptsNewRandomDraws;

        public ReplayingBoundary(ReplayPlayer owner, long initialRandomSeed, bool interceptsNewRandomDraws)
        {
            _owner = owner;
            _initialRandomSeed = initialRandomSeed;
            _interceptsNewRandomDraws = interceptsNewRandomDraws;
        }

        public ITimeProvider TimeProvider => SystemTimeProvider.Instance;
        public bool InterceptsNewRandomDraws => _interceptsNewRandomDraws;

        public DateTime ReadLocalNow() =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.LocalTime, out ReplayEvent ev)
                ? new DateTime(ev.Int64Value, DateTimeKind.Unspecified)
                : DateTime.UnixEpoch;

        // A tape of format 1 holds no time for this, its recorder read the clock directly.
        public DateTime ReadSaveTime() =>
            _owner._tape.Header.FormatVersion < 2 ? SystemTimeProvider.Instance.GetLocalNow() : ReadLocalNow();

        public long ReadUnixTimeMilliseconds() =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.UnixTimeMs, out ReplayEvent ev)
                ? ev.Int64Value
                : 0L;

        public long ReadUnixTimeSeconds() =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.UnixTimeSec, out ReplayEvent ev)
                ? ev.Int64Value
                : 0L;

        public long ReadDataTableRowId(long lastRowId) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.DataTableRowId, out ReplayEvent ev)
                ? ev.Int64Value
                : lastRowId + 1;

        public long ReadInitialRandomSeed() => _initialRandomSeed;

        public long ReadUnseededRandomizeSeed() =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.UnseededRandomizeSeed, out ReplayEvent ev)
                ? ev.Int64Value
                : _initialRandomSeed;

        public bool TryReplayNewRandomDraw(out long value)
        {
            if (_owner.TryConsumeBoundaryEvent(ReplayEventKind.NewRandomDraw, out ReplayEvent ev))
            {
                value = ev.Int64Value;
                return true;
            }

            value = 0L;
            return true;
        }

        public void RecordNewRandomDraw(long value)
        {
        }

        public long ReadMemoryUsageBytes() =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.MemoryUsageBytes, out ReplayEvent ev)
                ? ev.Int64Value
                : 0L;

        public bool ReadWindowActive(bool liveValue) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.WindowActive, out ReplayEvent ev) && ev.Flags != 0;

        public bool ReadAudioPlaying(int channel, bool liveValue) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.AudioPlaying, out ReplayEvent ev) && ev.Flags != 0;

        public bool ReadSkipFlag(BoundarySkipKind kind, bool liveValue) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.SkipFlag, out ReplayEvent ev) && ev.Flags != 0;

        public bool ReadKeyState(int virtualKeyCode, bool isTriggeredQuery, bool liveValue) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.KeyState, out ReplayEvent ev) && ev.Flags != 0;

        public int ReadMouseCoordinate(bool isY, int liveValue) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.MouseCoord, out ReplayEvent ev)
                ? ev.Int32Aux0
                : 0;

        public long ReadElapsedAnimationMs(long liveValue) =>
            _owner.TryConsumeBoundaryEvent(ReplayEventKind.ElapsedAnimationMs, out ReplayEvent ev)
                ? ev.Int64Value
                : 0L;

        public ImmutableArray<PluginTaskNews> ReadTaskNews(ImmutableArray<PluginTaskNews> arrived, bool isWaiting) =>
            _owner.ReadLook(isWaiting);

        public PluginWaitEnd ReadTaskWait(PluginWaitEnd liveValue) =>
            _owner._eventCursor < _owner._tape.Events.Count
            && _owner._tape.Events[_owner._eventCursor] is { Kind: ReplayEventKind.AsyncWaitTimedOut } ev
            && _owner.TryConsumeBoundaryEvent(ev.Kind, out _)
                ? ev.Flags == (byte)PluginWaitEnd.Skipped ? PluginWaitEnd.Skipped : PluginWaitEnd.TimeOver
                : PluginWaitEnd.None;

        public bool ReadTaskRequest(long taskId, string digest)
        {
            int at = _owner._eventCursor;
            if (_owner.TryConsumeBoundaryEvent(ReplayEventKind.RequestSent, out ReplayEvent ev)
                && (ev.Int64Value != taskId || ev.StringValue != digest))
            {
                _owner._pendingBoundaryDivergence ??= new ReplayDivergence(
                    ReplayDivergenceKind.UnexpectedBoundaryEvent,
                    at,
                    _owner._currentInputIndex,
                    $"The request of a plugin at event #{at} is not the recorded one.",
                    Expected: ev.StringValue,
                    Actual: digest);
            }

            return false;
        }
    }
}
