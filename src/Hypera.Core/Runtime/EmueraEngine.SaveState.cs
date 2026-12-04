using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.Rendering;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    private string? _cachedModuleFingerprint;

    /// <summary>
    /// Computes (and caches) the deterministic lowercase SHA-256 hex fingerprint of this engine's compiled
    /// <see cref="BytecodeModule"/>. Used to strictly verify save state PC / slot layout compatibility.
    /// </summary>
    public string ComputeModuleFingerprint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _cachedModuleFingerprint ??= SaveStateGameIdentity.ComputeModuleFingerprint(Module);
    }

    /// <summary>
    /// Computes the deterministic, filesystem-safe multi-game isolation key derived from <c>GAMEBASE</c>
    /// code + title + short hash (falling back to the module fingerprint when unset).
    /// </summary>
    public string ComputeGameKey()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return SaveStateGameIdentity.ComputeGameKey(FastVariables?.GameBase, ComputeModuleFingerprint());
    }

    /// <summary>
    /// Captures a complete, self-contained, immutable in-memory <see cref="EngineSaveState"/> snapshot
    /// with zero disk I/O and zero PNG/Zstd serialization overhead. Safe to restore repeatedly without consuming the snapshot.
    /// Caller owns and should dispose the returned <see cref="EngineSaveState"/> when finished.
    /// </summary>
    public EngineSaveState CaptureSaveState(SaveStateCaptureOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SaveStateCaptureOptions opts = options ?? SaveStateCaptureOptions.Default;

        string fingerprint = ComputeModuleFingerprint();
        string gameKey = ComputeGameKey();

        var liveArrayToTarget = new Dictionary<object, BoundRefTargetSaveState>(ReferenceEqualityComparer.Instance);
        FastVariables?.RegisterLiveArraysForBoundRefLookup(liveArrayToTarget);
        FastCharacters?.RegisterLiveArraysForBoundRefLookup(liveArrayToTarget);

        VariableStoreSaveStateSnapshot varSnap = FastVariables is not null
            ? FastVariables.CaptureSaveStateSnapshot()
            : CreateEmptyVariableStoreSnapshot();
        CharacterStoreSaveStateSnapshot charSnap = FastCharacters is not null
            ? FastCharacters.CaptureSaveStateSnapshot()
            : new CharacterStoreSaveStateSnapshot([], [], []);
        CallFrameSaveState[] callStackSnap = SaveStateCallStackMapper.CaptureCallFrames(_callStack, liveArrayToTarget);
        EventDispatchCursorSaveState[] eventStackSnap = SaveStateCallStackMapper.CaptureEventCursors(_eventStack);
        SystemFlowSaveStateSnapshot flowSnap = SystemFlow.CaptureSaveStateSnapshot(liveArrayToTarget);
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot consoleSnap = ConsoleBuffer.CaptureSaveStateSnapshot();
        GraphicsSaveStateSnapshot graphicsSnap = Graphics.CaptureSaveStateSnapshot();
        SpriteSaveStateSnapshot spriteSnap = Sprites.CaptureSaveStateSnapshot();
        EngineRuntimeSaveStateSnapshot engineSnap = CaptureEngineRuntimeSaveState();

        string functionName = _callStack.Count > 0 ? _callStack[^1].FunctionName : string.Empty;
        long rawLine = ResolveCurrentSourceLine();
        int lineNumber = rawLine > 0 ? (int)Math.Min(rawLine, int.MaxValue) : 0;
        long dayValue = ReadCurrentDayValue();
        string summary = !string.IsNullOrWhiteSpace(opts.Summary)
            ? opts.Summary.Trim()
            : BuildAutoSummary(functionName, dayValue);

        var metadata = new SaveStateMetadata
        {
            GameKey = gameKey,
            GameTitle = FastVariables?.GameBase.Title ?? string.Empty,
            GameCode = FastVariables?.GameBase.Code ?? 0L,
            ModuleFingerprint = fingerprint,
            FormatVersion = SaveStateMetadata.CurrentFormatVersion,
            SavedAtUtc = opts.SavedAtUtc ?? DateTimeOffset.UtcNow,
            Summary = summary,
            FunctionName = functionName,
            LineNumber = lineNumber,
            DayValue = dayValue,
            UncompressedPayloadBytes = 0L,
        };

        var payload = new EngineSaveStatePayload
        {
            Variables = varSnap,
            Characters = charSnap,
            CallStack = callStackSnap,
            EventStack = eventStackSnap,
            SystemFlow = flowSnap,
            Console = consoleSnap,
            Graphics = graphicsSnap,
            Sprites = spriteSnap,
            Engine = engineSnap,
        };

        return new EngineSaveState(metadata, payload);
    }

    /// <summary>
    /// Atomically restores full execution state from an in-memory <see cref="EngineSaveState"/> without consuming
    /// or mutating it. Enforces strict <see cref="SaveStateMetadata.ModuleFingerprint"/> verification, full
    /// CallStack/EventStack/BoundRef/container validation, and pre-decoding of all embedded graphics/sprite PNGs
    /// BEFORE pushing any pre-load Undo checkpoint or mutating live state.
    /// </summary>
    public SaveStateRestoreResult RestoreSaveState(EngineSaveState state, SaveStateRestoreOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(state);
        SaveStateRestoreOptions opts = options ?? SaveStateRestoreOptions.Default;

        if (state.IsDisposed)
        {
            return SaveStateRestoreResult.Failure(
                SaveStateRestoreFailureReason.StateDisposed,
                "Cannot restore a disposed EngineSaveState.",
                state.Metadata);
        }

        // ---------------------------------------------------------------------
        // Phase 1: Pure read-only validation & pre-materialization (ZERO mutation)
        // ---------------------------------------------------------------------

        string expectedFp = ComputeModuleFingerprint();
        string actualFp = state.Metadata.ModuleFingerprint ?? string.Empty;
        if (!string.Equals(expectedFp, actualFp, StringComparison.OrdinalIgnoreCase))
        {
            return SaveStateRestoreResult.Failure(
                SaveStateRestoreFailureReason.ModuleFingerprintMismatch,
                $"Save state module fingerprint mismatch: expected '{expectedFp}', actual '{actualFp}'.",
                state.Metadata,
                expectedFingerprint: expectedFp,
                actualFingerprint: actualFp);
        }

        EngineSaveStatePayload payload = state.RequirePayload();

        if (!ValidateCallFramesAgainstModule(payload.CallStack, out string? validationError) ||
            !ValidateEventCursorsAgainstModule(payload.EventStack, out validationError) ||
            !SaveStateCallStackMapper.ValidateBoundRefTargets(payload.CallStack, FastVariables, payload.Variables, payload.Characters, out validationError))
        {
            return SaveStateRestoreResult.Failure(
                SaveStateRestoreFailureReason.InvalidState,
                validationError ?? "Save state stack contains invalid bytecode or reference targets.",
                state.Metadata);
        }

        if (payload.SystemFlow.SuspendedModalState is { } modal &&
            (!ValidateCallFramesAgainstModule(modal.SavedCallStack, out validationError) ||
             !ValidateEventCursorsAgainstModule(modal.SavedEventStack, out validationError) ||
             !SaveStateCallStackMapper.ValidateBoundRefTargets(modal.SavedCallStack, FastVariables, payload.Variables, payload.Characters, out validationError)))
        {
            return SaveStateRestoreResult.Failure(
                SaveStateRestoreFailureReason.InvalidState,
                validationError ?? "Save state suspended modal stack contains invalid bytecode or reference targets.",
                state.Metadata);
        }

        if (FastVariables is not null && !FastVariables.ValidateContainersForRestore(payload.Variables, out string? containerErr))
        {
            return SaveStateRestoreResult.Failure(
                SaveStateRestoreFailureReason.CorruptPayload,
                containerErr ?? "Save state contains corrupt DataTable or XML container data.",
                state.Metadata);
        }

        GraphicsManager.PreparedGraphicsRestore? preparedGraphics = null;
        SpriteRegistry.PreparedSpritesRestore? preparedSprites = null;
        try
        {
            try
            {
                preparedGraphics = Graphics.PrepareSaveStateRestore(payload.Graphics);
                preparedSprites = Sprites.PrepareSaveStateRestore(payload.Sprites);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
            {
                return SaveStateRestoreResult.Failure(
                    SaveStateRestoreFailureReason.CorruptPayload,
                    ex.Message,
                    state.Metadata);
            }

            // -----------------------------------------------------------------
            // Phase 2: Atomic commit (all inputs validated & PNGs pre-decoded)
            // -----------------------------------------------------------------

            if (opts.PushUndoCheckpoint)
            {
                CaptureUndoCheckpointForExternalStateTransition();
            }

            FastVariables?.RestoreSaveStateSnapshot(payload.Variables);
            FastCharacters?.RestoreSaveStateSnapshot(payload.Characters);
            Graphics.CommitPreparedRestore(preparedGraphics);
            Sprites.CommitPreparedRestore(preparedSprites);

            List<CallFrame> restoredFrames = SaveStateCallStackMapper.RestoreCallFrames(payload.CallStack, FastVariables);
            List<EventDispatchCursor> restoredEvents = SaveStateCallStackMapper.RestoreEventCursors(payload.EventStack);
            _callStack.Clear();
            _callStack.AddRange(restoredFrames);
            _eventStack.Clear();
            _eventStack.AddRange(restoredEvents);
            SystemFlow.RestoreSaveStateSnapshot(payload.SystemFlow, FastVariables);

            ConsoleBuffer.RestoreSaveStateSnapshot(payload.Console);
            ApplyEngineRuntimeSaveState(payload.Engine, opts.RestoreAudio);

            NotifyRedrawFlush();
            EmitSnapshotInternal(DisplayFrameReason.RedrawFlush);
            return SaveStateRestoreResult.Success(state.Metadata);
        }
        finally
        {
            preparedSprites?.Dispose();
            preparedGraphics?.Dispose();
        }
    }

    /// <summary>
    /// Convenience wrapper capturing the current engine state and serializing it into unified <c>.hss</c> bytes.
    /// </summary>
    public byte[] ExportSaveState(SaveStateCaptureOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SaveStateCaptureOptions opts = options ?? SaveStateCaptureOptions.Default;
        using EngineSaveState state = CaptureSaveState(opts);
        return SaveStateCodec.Serialize(state, opts.CompressionLevel);
    }

    /// <summary>
    /// Convenience wrapper validating and deserializing unified <c>.hss</c> bytes and restoring them into this engine.
    /// Peeks header metadata first so module fingerprint mismatches reject in microseconds without decompressing payload.
    /// </summary>
    public SaveStateRestoreResult ImportSaveState(ReadOnlySpan<byte> hssBytes, SaveStateRestoreOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var ms = new MemoryStream(hssBytes.ToArray(), writable: false);
        return ImportSaveState(ms, options);
    }

    /// <summary>
    /// Stream overload of <see cref="ImportSaveState(ReadOnlySpan{byte}, SaveStateRestoreOptions?)"/>.
    /// </summary>
    public SaveStateRestoreResult ImportSaveState(Stream hssStream, SaveStateRestoreOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(hssStream);

        long startPos = hssStream.CanSeek ? hssStream.Position : -1L;

        if (hssStream.CanSeek)
        {
            if (!SaveStateCodec.TryPeekMetadata(hssStream, out SaveStateMetadata? peeked, out SaveStateRestoreFailureReason peekFail, out string? peekErr) ||
                peeked is null)
            {
                return SaveStateRestoreResult.Failure(
                    peekFail == SaveStateRestoreFailureReason.None ? SaveStateRestoreFailureReason.InvalidFormat : peekFail,
                    peekErr ?? "Invalid .hss header.");
            }

            string expectedFp = ComputeModuleFingerprint();
            if (!string.Equals(expectedFp, peeked.ModuleFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return SaveStateRestoreResult.Failure(
                    SaveStateRestoreFailureReason.ModuleFingerprintMismatch,
                    $"Save state module fingerprint mismatch: expected '{expectedFp}', actual '{peeked.ModuleFingerprint}'.",
                    peeked,
                    expectedFingerprint: expectedFp,
                    actualFingerprint: peeked.ModuleFingerprint);
            }

            hssStream.Position = startPos;
        }

        try
        {
            using EngineSaveState deserialized = SaveStateCodec.Deserialize(hssStream);
            return RestoreSaveState(deserialized, options);
        }
        catch (SaveStateFormatException ex)
        {
            return SaveStateRestoreResult.Failure(ex.FailureReason, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return SaveStateRestoreResult.Failure(SaveStateRestoreFailureReason.CorruptPayload, ex.Message);
        }
    }

    private EngineRuntimeSaveStateSnapshot CaptureEngineRuntimeSaveState()
    {
        AudioChannelSnapshot bgm = Audio.GetBgmChannel();
        return new EngineRuntimeSaveStateSnapshot(
            Status: Status,
            PendingInputRequest: CloneInputRequest(PendingInputRequest),
            PendingScriptInputMeta: _pendingScriptInputMeta,
            CurrentCycleButtons: [.. _currentCycleButtons],
            InputGeneration: _inputGeneration,
            ButtonGeneration: _buttonGeneration,
            LastAwaitMilliseconds: LastAwaitMilliseconds,
            IsSkipDisplay: IsSkipDisplay,
            CurrentRedrawMode: CurrentRedrawMode,
            CurrentForeColorRgba: CurrentForeColorRgba,
            CurrentBackColorRgba: CurrentBackColorRgba,
            CurrentFontStyle: CurrentFontStyle,
            CurrentFontName: CurrentFontName,
            CurrentAlignmentName: CurrentAlignmentName,
            TextBoxText: TextBoxText,
            TextBoxBounds: TextBoxBounds,
            AnimeTimerIntervalMs: AnimeTimerIntervalMs,
            ElapsedAnimationMs: ElapsedAnimationMs,
            BitmapCacheEnabledForNextLine: BitmapCacheEnabledForNextLine,
            ForceKanaMode: ForceKanaMode,
            SkipLogEnabled: SkipLogEnabled,
            FlowInputEnabled: FlowInputEnabled,
            FlowInputDefaultInt: FlowInputDefaultInt,
            FlowInputCanSkip: FlowInputCanSkip,
            FlowInputForceSkip: FlowInputForceSkip,
            FlowInputStringEnabled: FlowInputStringEnabled,
            FlowInputDefaultStr: FlowInputDefaultStr,
            LastOutputLog: LastOutputLog,
            BgmChannel: bgm,
            Viewport: Viewport);
    }

    private void ApplyEngineRuntimeSaveState(EngineRuntimeSaveStateSnapshot eng, bool restoreAudio)
    {
        FaultException = eng.Status == EngineStepStatus.Faulted
            ? new InvalidOperationException("Restored from a faulted save state.")
            : null;
        RestartRequested = false;
        Status = eng.Status;
        PendingInputRequest = CloneInputRequest(eng.PendingInputRequest);
        _pendingScriptInputMeta = eng.PendingScriptInputMeta;

        _currentCycleButtons.Clear();
        _currentCycleButtons.AddRange(eng.CurrentCycleButtons);

        _inputGeneration = eng.InputGeneration;
        _buttonGeneration = eng.ButtonGeneration;
        LastAwaitMilliseconds = eng.LastAwaitMilliseconds;
        IsSkipDisplay = eng.IsSkipDisplay;
        CurrentRedrawMode = eng.CurrentRedrawMode;
        CurrentForeColorRgba = eng.CurrentForeColorRgba;
        CurrentBackColorRgba = eng.CurrentBackColorRgba;
        CurrentFontStyle = eng.CurrentFontStyle;
        CurrentFontName = eng.CurrentFontName;
        CurrentAlignmentName = eng.CurrentAlignmentName;
        TextBoxText = eng.TextBoxText;
        TextBoxBounds = eng.TextBoxBounds;
        AnimeTimerIntervalMs = eng.AnimeTimerIntervalMs;
        ElapsedAnimationMs = eng.ElapsedAnimationMs;
        BitmapCacheEnabledForNextLine = eng.BitmapCacheEnabledForNextLine;
        ForceKanaMode = eng.ForceKanaMode;
        SkipLogEnabled = eng.SkipLogEnabled;
        FlowInputEnabled = eng.FlowInputEnabled;
        FlowInputDefaultInt = eng.FlowInputDefaultInt;
        FlowInputCanSkip = eng.FlowInputCanSkip;
        FlowInputForceSkip = eng.FlowInputForceSkip;
        FlowInputStringEnabled = eng.FlowInputStringEnabled;
        FlowInputDefaultStr = eng.FlowInputDefaultStr;
        LastOutputLog = eng.LastOutputLog;
        Viewport = eng.Viewport;
        _displayOperations.Clear();

        if (restoreAudio)
        {
            RestoreBgmChannel(eng.BgmChannel);
        }
    }

    private bool ValidateCallFramesAgainstModule(CallFrameSaveState[] frames, out string? error)
    {
        int fnCount = Module.Functions.Length;
        int insnCount = Module.Instructions.Length;
        for (int i = 0; i < frames.Length; i++)
        {
            CallFrameSaveState fr = frames[i];
            if ((uint)fr.FunctionId >= (uint)fnCount)
            {
                error = $"Call frame {i} references out-of-range function ID {fr.FunctionId} (module has {fnCount} functions).";
                return false;
            }

            if (fr.ProgramCounter < 0 || fr.ProgramCounter > insnCount)
            {
                error = $"Call frame {i} ('{fr.FunctionName}') has out-of-range PC {fr.ProgramCounter} (module has {insnCount} instructions).";
                return false;
            }
        }

        error = null;
        return true;
    }

    private bool ValidateEventCursorsAgainstModule(EventDispatchCursorSaveState[] cursors, out string? error)
    {
        int fnCount = Module.Functions.Length;
        for (int i = 0; i < cursors.Length; i++)
        {
            EventDispatchCursorSaveState cursor = cursors[i];
            if (cursor.CallerStackDepth < 0)
            {
                error = $"Event cursor {i} ('{cursor.EventName}') has negative CallerStackDepth {cursor.CallerStackDepth}.";
                return false;
            }

            if (cursor.ActiveHandler is EventHandlerEntry active && (uint)active.FunctionId >= (uint)fnCount)
            {
                error = $"Event cursor {i} ('{cursor.EventName}') active handler references out-of-range function ID {active.FunctionId}.";
                return false;
            }

            for (int t = 0; t < cursor.PriorityTiers.Length; t++)
            {
                EventHandlerEntry[] tier = cursor.PriorityTiers[t];
                for (int k = 0; k < tier.Length; k++)
                {
                    if ((uint)tier[k].FunctionId >= (uint)fnCount)
                    {
                        error = $"Event cursor {i} ('{cursor.EventName}') tier {t} handler references out-of-range function ID {tier[k].FunctionId}.";
                        return false;
                    }
                }
            }
        }

        error = null;
        return true;
    }

    private long ReadCurrentDayValue()
    {
        if (FastVariables is not { DaySlotId: >= 0 } vars)
        {
            return 0L;
        }

        try
        {
            return vars.GetInt0D(vars.DaySlotId);
        }
        catch
        {
            return 0L;
        }
    }

    private string BuildAutoSummary(string functionName, long dayValue)
    {
        string lastLine = ConsoleBuffer.LastCommittedPlainText.Trim();
        if (lastLine.Length > 60)
        {
            lastLine = lastLine[..60];
        }

        if (!string.IsNullOrEmpty(functionName))
        {
            return dayValue > 0
                ? $"Day {dayValue} @{functionName}"
                : $"@{functionName}";
        }

        if (SystemFlow.IsActive)
        {
            return dayValue > 0
                ? $"Day {dayValue} ({SystemFlow.CurrentPhase})"
                : $"{SystemFlow.CurrentPhase}";
        }

        return lastLine;
    }

    private static InputRequest? CloneInputRequest(InputRequest? req)
    {
        if (req is null)
        {
            return null;
        }

        return req with
        {
            ActiveButtons = req.ActiveButtons is not null ? [.. req.ActiveButtons] : null,
        };
    }

    private static VariableStoreSaveStateSnapshot CreateEmptyVariableStoreSnapshot() =>
        new(
            AllocatedSlots: [],
            SfmtState: new uint[SfmtRandom.N32],
            SfmtIndex: SfmtRandom.N32,
            DataTables: [],
            Xmls: [],
            Maps: [],
            ContextLineCount: 0,
            LastInputWasTimeout: false,
            WindowTitle: string.Empty,
            LastLoadNo: -1,
            LastLoadVersion: -1,
            LastLoadText: string.Empty);
}
