using Hypera.Localization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.Plugins;

namespace Hypera.Runtime;

public sealed partial class CallFrame
{
    internal (string? Active, string[] Nested) CaptureStrFormState()
    {
        string? active = _activeStrForm?.ToString();
        if (_nestedStrForms is null || _nestedStrForms.Count == 0)
        {
            return (active, []);
        }

        // Stack.ToArray() returns top-to-bottom; store bottom-to-top so restore pushes in order.
        StringBuilder[] topFirst = _nestedStrForms.ToArray();
        var nested = new string[topFirst.Length];
        for (int i = 0; i < topFirst.Length; i++)
        {
            nested[i] = topFirst[topFirst.Length - 1 - i].ToString();
        }

        return (active, nested);
    }

    internal void RestoreStrFormState(string? active, string[] nested)
    {
        _activeStrForm = active is not null ? new StringBuilder(active) : null;
        _reusableStrForm = null;
        if (nested is { Length: > 0 })
        {
            _nestedStrForms = new Stack<StringBuilder>(nested.Length);
            for (int i = 0; i < nested.Length; i++)
            {
                _nestedStrForms.Push(new StringBuilder(nested[i]));
            }
        }
        else
        {
            _nestedStrForms = null;
        }
    }
}

public sealed partial class EventDispatchCursor
{
    internal EventDispatchCursorSaveState CaptureSaveState()
    {
        var tiers = new EventHandlerEntry[_priorityTiers.Length][];
        for (int i = 0; i < _priorityTiers.Length; i++)
        {
            tiers[i] = [.. _priorityTiers[i].Select(h => h with { FunctionId = h.FunctionId - FunctionBase })];
        }

        return new EventDispatchCursorSaveState(
            EventName: EventName,
            CallerStackDepth: CallerStackDepth,
            HasOnly: _hasOnly,
            CurrentTier: _currentTier,
            IndexInTier: _indexInTier,
            ActiveHandler: ActiveHandler is { } active ? active with { FunctionId = active.FunctionId - FunctionBase } : null,
            PriorityTiers: tiers);
    }

    internal static EventDispatchCursor RestoreFromSaveState(EventDispatchCursorSaveState saved, int functionBase = 0)
    {
        ArgumentNullException.ThrowIfNull(saved);
        const int tierCount = 4;
        var tiers = new List<EventHandlerEntry>[tierCount];
        for (int i = 0; i < tierCount; i++)
        {
            tiers[i] = i < saved.PriorityTiers.Length && saved.PriorityTiers[i] is { Length: > 0 } arr
                ? [.. arr.Select(h => h with { FunctionId = h.FunctionId + functionBase })]
                : [];
        }

        return new EventDispatchCursor(
            saved.EventName,
            saved.CallerStackDepth,
            tiers,
            saved.HasOnly,
            saved.CurrentTier,
            saved.IndexInTier,
            saved.ActiveHandler is { } active ? active with { FunctionId = active.FunctionId + functionBase } : null)
        {
            FunctionBase = functionBase,
        };
    }
}

public sealed partial class SystemFlowController
{
    internal SystemFlowSaveStateSnapshot CaptureSaveStateSnapshot(
        Dictionary<object, BoundRefTargetSaveState> liveArrayToTarget)
    {
        SuspendedModalSaveState? modalSaved = null;
        if (_suspendedModalState is { } modal)
        {
            CallFrameSaveState[] savedFrames = SaveStateCallStackMapper.CaptureCallFrames(modal.SavedCallStack, liveArrayToTarget, _engine.Wraps);
            EventDispatchCursorSaveState[] savedEvents = SaveStateCallStackMapper.CaptureEventCursors(modal.SavedEventStack);
            modalSaved = new SuspendedModalSaveState(modal.FlowState, modal.CurrentPhase, savedFrames, savedEvents);
        }

        return new SystemFlowSaveStateSnapshot(
            State: State,
            CurrentPhase: CurrentPhase,
            IsAwaitingSystemInput: IsAwaitingSystemInput,
            ComAbleMap: _comAbleMap.Length > 0 ? [.. _comAbleMap] : [],
            LastCheckedComCode: _lastCheckedComCode,
            LastAddedDisplayCom: _lastAddedDisplayCom,
            PrintedComColumns: _printedComColumns,
            DoTrainCom: _doTrainCom,
            NeedWaitAfterEventComEnd: _needWaitAfterEventComEnd,
            CallTrainCommands: _callTrainCommands.Count > 0 ? _callTrainCommands.ToArray() : [],
            IsCallTrainActive: _isCallTrainActive,
            SuspendedModalState: modalSaved,
            SaveDialogPage: _saveDialogPage,
            PendingSaveTargetSlot: _pendingSaveTargetSlot,
            SlotAvailableFlags: [.. _slotAvailableFlags]);
    }

    internal void RestoreSaveStateSnapshot(SystemFlowSaveStateSnapshot snapshot, SuspendedSystemSnapshot? modal)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        State = snapshot.State;
        CurrentPhase = snapshot.CurrentPhase;
        IsAwaitingSystemInput = snapshot.IsAwaitingSystemInput;
        _comAbleMap = snapshot.ComAbleMap.Length > 0 ? [.. snapshot.ComAbleMap] : [];
        _lastCheckedComCode = snapshot.LastCheckedComCode;
        _lastAddedDisplayCom = snapshot.LastAddedDisplayCom;
        _printedComColumns = snapshot.PrintedComColumns;
        _doTrainCom = snapshot.DoTrainCom;
        _needWaitAfterEventComEnd = snapshot.NeedWaitAfterEventComEnd;

        _callTrainCommands.Clear();
        for (int i = 0; i < snapshot.CallTrainCommands.Length; i++)
        {
            _callTrainCommands.Enqueue(snapshot.CallTrainCommands[i]);
        }

        _isCallTrainActive = snapshot.IsCallTrainActive;
        _suspendedModalState = modal;
        _saveDialogPage = snapshot.SaveDialogPage;
        _pendingSaveTargetSlot = snapshot.PendingSaveTargetSlot;
        _slotAvailableFlags = snapshot.SlotAvailableFlags.Length > 0 ? [.. snapshot.SlotAvailableFlags] : new bool[21];
    }
}

/// <summary>
/// Maps live <see cref="CallFrame"/> / <see cref="EventDispatchCursor"/> stacks to and from self-contained
/// save state records, encoding every <c>#DIM REF</c>/<c>#DIMS REF</c> <see cref="FrameLocalStorage"/> as a
/// canonical target handle (<see cref="BoundRefTargetKind.GlobalSlot"/>, <see cref="BoundRefTargetKind.FrameLocalSlot"/>,
/// or <see cref="BoundRefTargetKind.CharacterSlot"/>), pre-validating all handles before restore, and rebinding faithfully.
/// </summary>
internal static class SaveStateCallStackMapper
{
    public static CallFrameSaveState[] CaptureCallFrames(
        IReadOnlyList<CallFrame> frames,
        Dictionary<object, BoundRefTargetSaveState> externalArrayToTarget,
        WrapTable wraps)
    {
        if (frames.Count == 0)
        {
            return [];
        }

        var lookup = new Dictionary<object, BoundRefTargetSaveState>(externalArrayToTarget.Count + (frames.Count * 4), ReferenceEqualityComparer.Instance);
        foreach (KeyValuePair<object, BoundRefTargetSaveState> kv in externalArrayToTarget)
        {
            lookup[kv.Key] = kv.Value;
        }

        for (int f = 0; f < frames.Count; f++)
        {
            FrameLocalStorage[] locals = frames[f].LocalSlots;
            for (int i = 0; i < locals.Length; i++)
            {
                FrameLocalStorage loc = locals[i];
                if (loc is null || loc.Scope == VariableScopeKind.Reference)
                {
                    continue;
                }

                if (loc.IntArray is not null)
                {
                    lookup[loc.IntArray] = new BoundRefTargetSaveState(
                        BoundRefTargetKind.FrameLocalSlot,
                        FrameIndex: f,
                        LocalSlotIndex: i);
                }

                if (loc.StrArray is not null)
                {
                    lookup[loc.StrArray] = new BoundRefTargetSaveState(
                        BoundRefTargetKind.FrameLocalSlot,
                        FrameIndex: f,
                        LocalSlotIndex: i);
                }
            }
        }

        var result = new CallFrameSaveState[frames.Count];
        for (int f = 0; f < frames.Count; f++)
        {
            CallFrame frame = frames[f];
            (string? activeStrForm, string[] nestedStrForms) = frame.CaptureStrFormState();

            var localStates = frame.LocalSlots.Length > 0
                ? new FrameLocalSaveState[frame.LocalSlots.Length]
                : [];

            for (int i = 0; i < frame.LocalSlots.Length; i++)
            {
                FrameLocalStorage loc = frame.LocalSlots[i];
                if (loc.Scope == VariableScopeKind.Reference)
                {
                    BoundRefTargetSaveState target = ResolveBoundRefTarget(loc, lookup);
                    localStates[i] = new FrameLocalSaveState(
                        LocalSlotIndex: loc.LocalSlotIndex,
                        Name: loc.Name,
                        ValueKind: loc.ValueKind,
                        Scope: loc.Scope,
                        Rank: loc.Rank,
                        Dim0: loc.Dim0,
                        Dim1: loc.Dim1,
                        Dim2: loc.Dim2,
                        Offset: loc.Offset,
                        TotalLength: loc.TotalLength,
                        IsBoundRef: loc.IsBoundRef,
                        IntArray: null,
                        StrArray: null,
                        BoundRefTarget: target);
                }
                else
                {
                    localStates[i] = new FrameLocalSaveState(
                        LocalSlotIndex: loc.LocalSlotIndex,
                        Name: loc.Name,
                        ValueKind: loc.ValueKind,
                        Scope: loc.Scope,
                        Rank: loc.Rank,
                        Dim0: loc.Dim0,
                        Dim1: loc.Dim1,
                        Dim2: loc.Dim2,
                        Offset: loc.Offset,
                        TotalLength: loc.TotalLength,
                        IsBoundRef: false,
                        IntArray: loc.IntArray is not null ? [.. loc.IntArray] : null,
                        StrArray: loc.StrArray is not null ? [.. loc.StrArray] : null,
                        BoundRefTarget: null);
                }
            }

            WrapLayer? layer = wraps.LayerOf(frame.FunctionId);
            result[f] = new CallFrameSaveState(
                FunctionId: layer is null ? frame.FunctionId - (frame.Owner?.FunctionBase ?? 0) : 0,
                FunctionName: layer?.Chain.Target ?? frame.Owner?.ShortName(frame.FunctionName) ?? frame.FunctionName,
                EntryPc: frame.EntryPc,
                ProgramCounter: frame.ProgramCounter,
                IntRegisters: frame.IntRegisters.Length > 0 ? [.. frame.IntRegisters] : [],
                StrRegisters: frame.StrRegisters.Length > 0 ? [.. frame.StrRegisters] : [],
                CallerReturnRegister: frame.CallerReturnRegister,
                ExpectsStringReturn: frame.ExpectsStringReturn,
                ActiveCatchTargetPc: frame.ActiveCatchTargetPc,
                PassiveDebugGuardEndPc: frame.PassiveDebugGuardEndPc,
                IsMethodFunction: frame.IsMethodFunction,
                DiscardCallerRegisterWrite: frame.DiscardCallerRegisterWrite,
                RepeatEnd: frame.RepeatEnd,
                ActiveStrForm: activeStrForm,
                NestedStrForms: nestedStrForms,
                LocalSlots: localStates,
                ArgumentCount: frame.ArgumentCount,
                Owner: (layer is null ? frame.Owner : layer.Owner)?.Index ?? -1,
                IsWrapLayer: layer is not null);
        }

        return result;
    }

    /// <summary>Builds frames whose references point at the arrays of <paramref name="targets"/>.</summary>
    /// <exception cref="InvalidDataException">A reference cannot be bound.</exception>
    public static List<CallFrame> RestoreCallFrames(CallFrameSaveState[] savedFrames, SaveStateRefTargets targets, BytecodeModule? module = null)
    {
        var restored = new List<CallFrame>(savedFrames.Length);
        if (savedFrames.Length == 0)
        {
            return restored;
        }

        // Pass 1: Materialize all CallFrames and all frame-owned dynamic local arrays.
        for (int f = 0; f < savedFrames.Length; f++)
        {
            CallFrameSaveState s = savedFrames[f];
            var locals = s.LocalSlots.Length > 0 ? new FrameLocalStorage[s.LocalSlots.Length] : [];
            for (int i = 0; i < s.LocalSlots.Length; i++)
            {
                FrameLocalSaveState ls = s.LocalSlots[i];
                if (ls.Scope == VariableScopeKind.Reference)
                {
                    locals[i] = new FrameLocalStorage
                    {
                        LocalSlotIndex = ls.LocalSlotIndex,
                        Name = ls.Name,
                        ValueKind = ls.ValueKind,
                        Scope = ls.Scope,
                        Rank = ls.Rank,
                        Dim0 = ls.Dim0,
                        Dim1 = ls.Dim1,
                        Dim2 = ls.Dim2,
                        Offset = ls.Offset,
                        TotalLength = ls.TotalLength,
                        IsBoundRef = false,
                    };
                }
                else
                {
                    locals[i] = new FrameLocalStorage
                    {
                        LocalSlotIndex = ls.LocalSlotIndex,
                        Name = ls.Name,
                        ValueKind = ls.ValueKind,
                        Scope = ls.Scope,
                        Rank = ls.Rank,
                        Dim0 = ls.Dim0,
                        Dim1 = ls.Dim1,
                        Dim2 = ls.Dim2,
                        Offset = ls.Offset,
                        TotalLength = ls.TotalLength,
                        IsBoundRef = false,
                        IntArray = ls.IntArray is not null ? [.. ls.IntArray] : null,
                        StrArray = ls.StrArray is not null ? [.. ls.StrArray] : null,
                    };
                }
            }

            // The file numbers and names a plugin's functions as the plugin does.
            PluginUnit? owner = s.Owner < 0 ? null : module?.Linked?.Units[s.Owner];
            int functionId = s.IsWrapLayer
                ? module!.Linked!.Wraps.Find(s.FunctionName, s.Owner)!.FrameFunctionId
                : s.FunctionId + (owner?.FunctionBase ?? 0);
            var frame = new CallFrame(
                functionId,
                owner?.LinkedName(s.FunctionName) ?? s.FunctionName,
                s.EntryPc,
                s.IntRegisters.Length,
                s.StrRegisters.Length,
                s.CallerReturnRegister,
                s.ExpectsStringReturn)
            {
                ProgramCounter = s.ProgramCounter,
                ActiveCatchTargetPc = s.ActiveCatchTargetPc,
                PassiveDebugGuardEndPc = s.PassiveDebugGuardEndPc,
                IsMethodFunction = s.IsMethodFunction,
                DiscardCallerRegisterWrite = s.DiscardCallerRegisterWrite,
                RepeatEnd = s.RepeatEnd,
                LocalSlots = locals,
                ArgumentCount = s.ArgumentCount,
            };

            if (module is not null && (uint)functionId < (uint)module.Functions.Length)
            {
                frame.Code = module.Functions[functionId].Segment;
                frame.Owner = frame.Code?.Owner;
                if (s.IsWrapLayer && s.Owner < 0 && s.IntRegisters[WrapFrame.Origin] >= 0)
                {
                    frame.Owner = restored[(int)s.IntRegisters[WrapFrame.Origin]].Owner;
                }
            }

            s.IntRegisters.AsSpan().CopyTo(frame.IntRegisters);
            s.StrRegisters.AsSpan().CopyTo(frame.StrRegisters);
            frame.RestoreStrFormState(s.ActiveStrForm, s.NestedStrForms);
            restored.Add(frame);
        }

        // Pass 2: Rebind every #DIM REF / #DIMS REF local slot to its canonical live backing array.
        for (int f = 0; f < savedFrames.Length; f++)
        {
            FrameLocalSaveState[] savedLocals = savedFrames[f].LocalSlots;
            FrameLocalStorage[] liveLocals = restored[f].LocalSlots;
            for (int i = 0; i < savedLocals.Length; i++)
            {
                FrameLocalSaveState ls = savedLocals[i];
                if (ls.Scope != VariableScopeKind.Reference || !ls.IsBoundRef || ls.BoundRefTarget is null)
                {
                    continue;
                }

                RebindReferenceLocal(liveLocals[i], ls, ls.BoundRefTarget, restored, targets);
            }
        }

        return restored;
    }

    public static EventDispatchCursorSaveState[] CaptureEventCursors(IReadOnlyList<EventDispatchCursor> cursors)
    {
        if (cursors.Count == 0)
        {
            return [];
        }

        var result = new EventDispatchCursorSaveState[cursors.Count];
        for (int i = 0; i < cursors.Count; i++)
        {
            result[i] = cursors[i].CaptureSaveState();
        }

        return result;
    }

    public static List<EventDispatchCursor> RestoreEventCursors(EventDispatchCursorSaveState[] saved, BytecodeModule? module)
    {
        var result = new List<EventDispatchCursor>(saved.Length);
        for (int i = 0; i < saved.Length; i++)
        {
            PluginUnit? owner = module?.Linked?.OwnerOfEvent(saved[i].EventName);
            result.Add(EventDispatchCursor.RestoreFromSaveState(saved[i], owner?.FunctionBase ?? 0));
        }

        return result;
    }

    private static BoundRefTargetSaveState ResolveBoundRefTarget(
        FrameLocalStorage refSlot,
        Dictionary<object, BoundRefTargetSaveState> lookup)
    {
        if (!refSlot.IsBoundRef)
        {
            return new BoundRefTargetSaveState(BoundRefTargetKind.Unbound);
        }

        if (refSlot.IntArray is long[] intArr)
        {
            if (lookup.TryGetValue(intArr, out BoundRefTargetSaveState? found))
            {
                return IsOfPlugin(found) ? found with { DetachedIntArray = [.. intArr] } : found;
            }

            return new BoundRefTargetSaveState(BoundRefTargetKind.DetachedInline, DetachedIntArray: [.. intArr]);
        }

        if (refSlot.StrArray is string[] strArr)
        {
            if (lookup.TryGetValue(strArr, out BoundRefTargetSaveState? found))
            {
                return IsOfPlugin(found) ? found with { DetachedStrArray = [.. strArr] } : found;
            }

            return new BoundRefTargetSaveState(BoundRefTargetKind.DetachedInline, DetachedStrArray: [.. strArr]);
        }

        return new BoundRefTargetSaveState(BoundRefTargetKind.Unbound);
    }

    // A frame of the game never needs a plugin, so the state keeps what a variable of a plugin holds.
    private static bool IsOfPlugin(BoundRefTargetSaveState target) =>
        target.Kind == BoundRefTargetKind.GlobalSlot && target.SlotId >= LinkedPlugins.FirstPluginSlot;

    private static void RebindReferenceLocal(
        FrameLocalStorage liveRef,
        FrameLocalSaveState ls,
        BoundRefTargetSaveState target,
        List<CallFrame> restoredFrames,
        SaveStateRefTargets targets)
    {
        bool isStr = ls.ValueKind == VariableValueKind.Str;
        long[]? ints = null;
        string[]? strs = null;
        switch (target.Kind)
        {
            case BoundRefTargetKind.Unbound:
                liveRef.ResetUnboundRef();
                return;

            case BoundRefTargetKind.GlobalSlot:
            {
                if (targets.Variables is not { } vars)
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_no_store", liveRef.Name));
                }

                string name = target.SlotName ?? string.Empty;
                Array? copy = isStr ? target.DetachedStrArray : target.DetachedIntArray;
                if (!vars.TryGetReference(name, ls.ValueKind, copy is not null, copy?.Length ?? 0, out ints, out strs))
                {
                    if (copy is null)
                    {
                        throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_no_global", liveRef.Name, target.SlotId, target.SlotName));
                    }

                    // Without the plugin the reference has a variable of its own, one for all that shared it.
                    if (!targets.Copies.TryGetValue(name, out Array? own))
                    {
                        targets.Copies[name] = own = (Array)copy.Clone();
                    }

                    ints = own as long[];
                    strs = own as string[];
                }

                break;
            }

            case BoundRefTargetKind.FrameLocalSlot:
            {
                if ((uint)target.FrameIndex >= (uint)restoredFrames.Count)
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_frame", liveRef.Name, target.FrameIndex));
                }

                FrameLocalStorage[] targetLocals = restoredFrames[target.FrameIndex].LocalSlots;
                if ((uint)target.LocalSlotIndex >= (uint)targetLocals.Length
                    || targetLocals[target.LocalSlotIndex].Scope == VariableScopeKind.Reference)
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_local", liveRef.Name, target.LocalSlotIndex));
                }

                ints = targetLocals[target.LocalSlotIndex].IntArray;
                strs = targetLocals[target.LocalSlotIndex].StrArray;
                break;
            }

            case BoundRefTargetKind.CharacterSlot:
            {
                if (targets.Characters is not { } characters)
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_no_store_character", liveRef.Name));
                }

                if ((uint)target.CharacterIndex >= (uint)characters.Count)
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_character_index", liveRef.Name, target.CharacterIndex));
                }

                if (!characters.TryGetReference(target.SlotName ?? string.Empty, ls.ValueKind, target.CharacterIndex, out ints, out strs))
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_no_character_slot", liveRef.Name, target.SlotId, target.SlotName));
                }

                break;
            }

            case BoundRefTargetKind.DetachedInline:
                ints = target.DetachedIntArray is { } detachedInt ? [.. detachedInt] : null;
                strs = target.DetachedStrArray is { } detachedStr ? [.. detachedStr] : null;
                break;

            default:
                throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_kind", target.Kind));
        }

        int length = (isStr ? strs?.Length : ints?.Length)
            ?? throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_range", liveRef.Name));
        if (ls.Offset < 0 || ls.Dim0 < 0 || ls.Dim1 < 0 || ls.Dim2 < 0
            || ls.Offset + ((double)ls.Dim0 * ls.Dim1 * ls.Dim2) > length)
        {
            throw new InvalidDataException(EngineText.Of("diag.runtime.rebind_range", liveRef.Name));
        }

        if (isStr)
        {
            liveRef.BindStrArray(strs!, ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
        }
        else
        {
            liveRef.BindIntArray(ints!, ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
        }
    }
}

/// <summary>What the references in the frames of a state are bound to, built before anything is changed.</summary>
internal sealed class SaveStateRefTargets(VariableStore.PreparedRestore? variables, CharacterStore.PreparedRestore? characters)
{
    public VariableStore.PreparedRestore? Variables { get; } = variables;

    public CharacterStore.PreparedRestore? Characters { get; } = characters;

    /// <summary>The variables that stand in for those of plugins, by name.</summary>
    public Dictionary<string, Array> Copies { get; } = new(StringComparer.Ordinal);
}
