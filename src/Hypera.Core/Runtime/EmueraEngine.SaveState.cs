using System.Collections.Immutable;
using Hypera.Localization;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Rendering;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    /// <summary>
    /// Computes (once per <see cref="BytecodeModule"/>) the lowercase SHA-256 hex fingerprint of this engine's
    /// game. Used to strictly verify save state PC / slot layout compatibility.
    /// </summary>
    public string ComputeModuleFingerprint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Module.GameFingerprint;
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
        using var language = EngineText.Use(Language, Module);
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
        CallFrameSaveState[] callStackSnap = SaveStateCallStackMapper.CaptureCallFrames(_callStack, liveArrayToTarget, Wraps);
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
            Plugins = PluginStamp.Of(Module),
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
            ObjectOwners = CaptureObjectOwners(varSnap, spriteSnap),
            Tasks = [.. Tasks.All.Values.Select(static t => t.Capture())],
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
        using var language = EngineText.Use(Language, Module);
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

        GraphicsManager.PreparedGraphicsRestore? preparedGraphics = null;
        SpriteRegistry.PreparedSpritesRestore? preparedSprites = null;
        var failure = SaveStateRestoreFailureReason.CorruptPayload;
        try
        {
            VariableStore.PreparedRestore? variables;
            CharacterStore.PreparedRestore? characters;
            EngineSaveStatePayload payload;
            List<CallFrame> frames;
            List<EventDispatchCursor> events;
            SuspendedSystemSnapshot? modalState = null;
            System.Collections.Immutable.ImmutableSortedDictionary<long, Plugins.PluginTask> tasks;
            try
            {
                payload = ResolveObjectOwners(state.RequirePayload(), state.Metadata.Plugins);
                SuspendedModalSaveState? modal = payload.SystemFlow.SuspendedModalState;

                CallFrameSaveState[] modalFrames = modal?.SavedCallStack ?? [];
                if ((payload.CallStack.Any(static f => f.Owner >= 0) || modalFrames.Any(static f => f.Owner >= 0))
                    && PluginStamp.DescribeDifference(state.Metadata.Plugins, PluginStamp.Of(Module)) is { } difference)
                {
                    return SaveStateRestoreResult.Failure(
                        SaveStateRestoreFailureReason.PluginMismatch,
                        EngineText.Of("diag.savestate_plugin_mismatch", difference),
                        state.Metadata);
                }

                failure = SaveStateRestoreFailureReason.InvalidState;
                if (!ValidateCallFramesAgainstModule(payload.CallStack, out string? validationError) ||
                    !ValidateEventCursorsAgainstModule(payload.EventStack, out validationError) ||
                    !ValidateCallFramesAgainstModule(modalFrames, out validationError) ||
                    !ValidateEventCursorsAgainstModule(modal?.SavedEventStack ?? [], out validationError))
                {
                    return SaveStateRestoreResult.Failure(failure, validationError!, state.Metadata);
                }

                failure = SaveStateRestoreFailureReason.CorruptPayload;
                variables = FastVariables?.PrepareSaveStateRestore(payload.Variables);
                characters = FastCharacters?.PrepareSaveStateRestore(payload.Characters);
                preparedGraphics = Graphics.PrepareSaveStateRestore(payload.Graphics);
                preparedSprites = Sprites.PrepareSaveStateRestore(payload.Sprites);
                tasks = PrepareTasks(payload.Tasks, opts.KeepsTasksRunning);

                failure = SaveStateRestoreFailureReason.InvalidState;
                var targets = new SaveStateRefTargets(variables, characters);
                frames = SaveStateCallStackMapper.RestoreCallFrames(payload.CallStack, targets, Module);
                events = SaveStateCallStackMapper.RestoreEventCursors(payload.EventStack, Module);
                if (modal is not null)
                {
                    modalState = new SuspendedSystemSnapshot(
                        modal.FlowState,
                        modal.CurrentPhase,
                        SaveStateCallStackMapper.RestoreCallFrames(modal.SavedCallStack, targets, Module),
                        SaveStateCallStackMapper.RestoreEventCursors(modal.SavedEventStack, Module));
                }

                failure = SaveStateRestoreFailureReason.CorruptPayload;
                if (!Enum.IsDefined(payload.Engine.Status))
                {
                    return SaveStateRestoreResult.Failure(failure, $"Undefined engine status {(int)payload.Engine.Status}.", state.Metadata);
                }

                if (!FramesMatchFunctions(payload.CallStack, out validationError) ||
                    !FramesMatchFunctions(modalFrames, out validationError))
                {
                    return SaveStateRestoreResult.Failure(failure, validationError!, state.Metadata);
                }
            }
            catch (Exception ex)
            {
                return SaveStateRestoreResult.Failure(failure, ex.Message, state.Metadata);
            }

            // -----------------------------------------------------------------
            // Phase 2: everything is built, only exchange it. Nothing here may fail.
            // -----------------------------------------------------------------

            if (opts.PushUndoCheckpoint)
            {
                CaptureUndoCheckpointForExternalStateTransition();
            }

            variables?.Commit();
            characters?.Commit();
            Graphics.CommitPreparedRestore(preparedGraphics);
            Sprites.CommitPreparedRestore(preparedSprites);

            _callStack.Clear();
            _callStack.AddRange(frames);
            _eventStack.Clear();
            _eventStack.AddRange(events);
            SystemFlow.RestoreSaveStateSnapshot(payload.SystemFlow, modalState);

            ConsoleBuffer.RestoreSaveStateSnapshot(payload.Console);
            ApplyEngineRuntimeSaveState(payload.Engine, opts.RestoreAudio);
            ReplaceTasks(tasks);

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
        using var language = EngineText.Use(Language, Module);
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
        using var language = EngineText.Use(Language, Module);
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

        EngineSaveState deserialized;
        try
        {
            // An array of this game is read back however large it is.
            int largest = (int)Math.Min(int.MaxValue, SaveArrayLimits().LargestArray);
            SaveStateReadOptions defaults = SaveStateReadOptions.Default;
            deserialized = SaveStateCodec.Deserialize(
                hssStream, defaults with { MaxCollectionCount = Math.Max(defaults.MaxCollectionCount, largest) });
        }
        catch (SaveStateFormatException ex)
        {
            return SaveStateRestoreResult.Failure(ex.FailureReason, ex.Message);
        }
        catch (Exception ex)
        {
            return SaveStateRestoreResult.Failure(SaveStateRestoreFailureReason.CorruptPayload, ex.Message);
        }

        using (deserialized)
        {
            return RestoreSaveState(deserialized, options);
        }
    }

    private EngineRuntimeSaveStateSnapshot CaptureEngineRuntimeSaveState()
    {
        AudioChannelSnapshot bgm = Audio.GetBgmChannel();
        return new EngineRuntimeSaveStateSnapshot(
            Status: StatusToKeep,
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
        _elapsedAnimationMs = eng.ElapsedAnimationMs;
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
            try
            {
                RestoreBgmChannel(eng.BgmChannel);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                RecordDiagnostic("Audio", EngineText.Of("diag.runtime.bgm_restore_failed", ex.Message));
            }
        }
    }

    private bool ValidateCallFramesAgainstModule(CallFrameSaveState[] frames, out string? error)
    {
        for (int i = 0; i < frames.Length; i++)
        {
            CallFrameSaveState fr = frames[i];
            if (fr.IsWrapLayer)
            {
                if (!IsRestorableLayer(frames, i))
                {
                    error = $"Call frame {i} ('{EngineText.Shown(fr.FunctionName)}') is not a layer that the enabled plugins put there.";
                    return false;
                }

                continue;
            }

            // A frame's number is the one its function has in its owner's own file.
            PluginUnit? owner = fr.Owner >= 0 && fr.Owner < Module.Linked?.Units.Length ? Module.Linked.Units[fr.Owner] : null;
            int count = owner?.Package.Module.Functions.Length ?? Module.GameModule.Functions.Length;
            if (fr.Owner >= 0 != owner is not null || (uint)fr.FunctionId >= (uint)count)
            {
                error = $"Call frame {i} references out-of-range function ID {fr.FunctionId} (its file has {count} functions).";
                return false;
            }

            FunctionDescriptor function = Module.Functions[fr.FunctionId + (owner?.FunctionBase ?? 0)];
            if (owner is not null && !string.Equals(owner.ShortName(function.Name), fr.FunctionName, StringComparison.Ordinal))
            {
                error = $"Call frame {i} was running '{EngineText.Shown(fr.FunctionName)}', which plugin '{owner.Id}' does not have at number {fr.FunctionId}.";
                return false;
            }

            int insnCount = (function.Segment?.Instructions ?? Module.Instructions).Length;
            if (fr.ProgramCounter < 0 || fr.ProgramCounter > insnCount)
            {
                error = $"Call frame {i} ('{EngineText.Shown(fr.FunctionName)}') has out-of-range PC {fr.ProgramCounter} (module has {insnCount} instructions).";
                return false;
            }
        }

        error = null;
        return true;
    }

    private bool IsRestorableLayer(CallFrameSaveState[] frames, int index)
    {
        CallFrameSaveState saved = frames[index];
        if (Wraps.Find(saved.FunctionName, saved.Owner) is not { } layer)
        {
            return false;
        }

        SharedFunctionBindingPlan plan = GetOrCreateFunctionPlan(Module.Functions[layer.FrameFunctionId]).Shared;
        if (saved.EntryPc != 0
            || saved.ProgramCounter is not (0 or WrapFrame.EnteredPc)
            || saved.IntRegisters.Length != plan.IntRegCount
            || saved.StrRegisters.Length != plan.StrRegCount
            || saved.LocalSlots.Length != 0)
        {
            return false;
        }

        long[] state = saved.IntRegisters;
        if (saved.ProgramCounter == 0)
        {
            return state[WrapFrame.Flags] is 0 or WrapFrame.Jumped;
        }

        if (state[WrapFrame.Entry] < layer.Index || state[WrapFrame.Entry] >= layer.Chain.Layers.Length
            || state[WrapFrame.Depth] is < 1 or > MaxWrapNesting)
        {
            return false;
        }

        bool PointsAtCode(int frameRegister, int pcRegister)
        {
            long at = state[frameRegister];
            if (at < 0)
            {
                return layer.Chain.Kind is WrapKind.Function or WrapKind.Event;
            }

            return at < index
                && !frames[at].IsWrapLayer
                && CodeOfSaved(frames[at]) is { } code
                && state[pcRegister] >= 0
                && state[pcRegister] < code.Length
                && ((frameRegister == WrapFrame.Source && code[(int)state[pcRegister]].Op == OpCode.CallBase)
                    || Wraps.IsSiteOf(layer.Chain, code, (int)state[pcRegister]));
        }

        if (!PointsAtCode(WrapFrame.Origin, WrapFrame.OriginPc) || !PointsAtCode(WrapFrame.Source, WrapFrame.SourcePc))
        {
            return false;
        }

        long flags = state[WrapFrame.Flags];
        return (flags & WrapFrame.Nested) == 0
            ? (flags & WrapFrame.Jumped) == 0 || index > 0
            : index >= 2
                && frames[index - 2].IsWrapLayer
                && Wraps.Find(frames[index - 2].FunctionName, frames[index - 2].Owner) is { } outer
                && outer.Chain == layer.Chain
                && outer.Index == layer.Index + 1;
    }

    private ImmutableArray<Instruction>? CodeOfSaved(CallFrameSaveState saved)
    {
        PluginUnit? owner = saved.Owner >= 0 && saved.Owner < Module.Linked?.Units.Length ? Module.Linked.Units[saved.Owner] : null;
        int id = saved.FunctionId + (owner?.FunctionBase ?? 0);
        return (uint)id < (uint)Module.Functions.Length ? (Module.Functions[id].Segment ?? Module.OwnCode).Source : null;
    }

    private bool FramesMatchFunctions(CallFrameSaveState[] frames, out string? error)
    {
        for (int i = 0; i < frames.Length; i++)
        {
            CallFrameSaveState frame = frames[i];
            if (frame.IsWrapLayer)
            {
                continue;
            }

            PluginUnit? owner = frame.Owner < 0 ? null : Module.Linked!.Units[frame.Owner];
            FunctionDescriptor function = Module.Functions[frame.FunctionId + (owner?.FunctionBase ?? 0)];
            SharedFunctionBindingPlan plan = GetOrCreateFunctionPlan(function).Shared;

            bool host = frame.EntryPc == Module.Instructions.Length;
            bool fits = host
                ? frame.ProgramCounter == frame.EntryPc && frame.IntRegisters.Length > 0 && frame.StrRegisters.Length > 0
                    && (frame.LocalSlots.Length == 0 || LocalsFit(frame.LocalSlots, plan))
                : frame.ProgramCounter >= function.EntryPc && frame.ProgramCounter <= function.EntryPc + function.InstructionCount
                    && frame.IntRegisters.Length == plan.IntRegCount && frame.StrRegisters.Length == plan.StrRegCount
                    && LocalsFit(frame.LocalSlots, plan);
            if (!fits)
            {
                error = $"Call frame {i} ('{EngineText.Shown(frame.FunctionName)}') does not have the shape of its function.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool LocalsFit(FrameLocalSaveState[] saved, SharedFunctionBindingPlan plan)
    {
        if (saved.Length != plan.FrameLocalCount)
        {
            return false;
        }

        foreach (VariableSlotDescriptor local in plan.DynamicLocals)
        {
            FrameLocalSaveState state = saved[local.SlotId];
            long length = 1;
            foreach (int dimension in local.Dimensions)
            {
                length *= Math.Max(1, dimension);
            }

            int? held = local.ValueKind == VariableValueKind.Str ? state.StrArray?.Length : state.IntArray?.Length;
            if (state.Scope != local.Scope || state.ValueKind != local.ValueKind || state.TotalLength != length || held != length)
            {
                return false;
            }
        }

        foreach (VariableSlotDescriptor local in plan.RefLocals)
        {
            FrameLocalSaveState state = saved[local.SlotId];
            if (state.Scope != local.Scope || state.ValueKind != local.ValueKind)
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateEventCursorsAgainstModule(EventDispatchCursorSaveState[] cursors, out string? error)
    {
        for (int i = 0; i < cursors.Length; i++)
        {
            EventDispatchCursorSaveState cursor = cursors[i];

            // The game's events keep their numbers, a plugin's are counted from its own first function.
            int fnCount = Module.Linked?.OwnerOfEvent(cursor.EventName) is { } owner
                ? owner.Package.Module.Functions.Length
                : Module.GameModule.Functions.Length;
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
