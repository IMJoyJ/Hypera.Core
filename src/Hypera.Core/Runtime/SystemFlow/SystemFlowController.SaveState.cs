using System.Text;
using Hypera.Bytecode;
using Hypera.Persistence;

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
            tiers[i] = [.. _priorityTiers[i]];
        }

        return new EventDispatchCursorSaveState(
            EventName: EventName,
            CallerStackDepth: CallerStackDepth,
            HasOnly: _hasOnly,
            CurrentTier: _currentTier,
            IndexInTier: _indexInTier,
            ActiveHandler: ActiveHandler,
            PriorityTiers: tiers);
    }

    internal static EventDispatchCursor RestoreFromSaveState(EventDispatchCursorSaveState saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        const int tierCount = 4;
        var tiers = new List<EventHandlerEntry>[tierCount];
        for (int i = 0; i < tierCount; i++)
        {
            tiers[i] = i < saved.PriorityTiers.Length && saved.PriorityTiers[i] is { Length: > 0 } arr
                ? [.. arr]
                : [];
        }

        return new EventDispatchCursor(
            saved.EventName,
            saved.CallerStackDepth,
            tiers,
            saved.HasOnly,
            saved.CurrentTier,
            saved.IndexInTier,
            saved.ActiveHandler);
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
            CallFrameSaveState[] savedFrames = SaveStateCallStackMapper.CaptureCallFrames(modal.SavedCallStack, liveArrayToTarget);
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

    internal void RestoreSaveStateSnapshot(SystemFlowSaveStateSnapshot snapshot, VariableStore? vars)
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
        if (snapshot.SuspendedModalState is { } modal)
        {
            List<CallFrame> frames = SaveStateCallStackMapper.RestoreCallFrames(modal.SavedCallStack, vars);
            List<EventDispatchCursor> events = SaveStateCallStackMapper.RestoreEventCursors(modal.SavedEventStack);
            _suspendedModalState = new SuspendedSystemSnapshot(modal.FlowState, modal.CurrentPhase, frames, events);
        }
        else
        {
            _suspendedModalState = null;
        }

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
        Dictionary<object, BoundRefTargetSaveState> externalArrayToTarget)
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

            result[f] = new CallFrameSaveState(
                FunctionId: frame.FunctionId,
                FunctionName: frame.FunctionName,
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
                LocalSlots: localStates);
        }

        return result;
    }

    /// <summary>
    /// Validates every <see cref="BoundRefTargetSaveState"/> in <paramref name="frames"/> against incoming
    /// variable/character snapshots and live <paramref name="vars"/> BEFORE any state mutation begins.
    /// </summary>
    public static bool ValidateBoundRefTargets(
        CallFrameSaveState[] frames,
        VariableStore? vars,
        VariableStoreSaveStateSnapshot incomingVariables,
        CharacterStoreSaveStateSnapshot incomingCharacters,
        out string? error)
    {
        StringComparer cmp = vars is not null && !vars.CompilerOptions.IgnoreCase
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

        for (int f = 0; f < frames.Length; f++)
        {
            FrameLocalSaveState[] locals = frames[f].LocalSlots;
            for (int i = 0; i < locals.Length; i++)
            {
                FrameLocalSaveState ls = locals[i];
                if (ls.Scope != VariableScopeKind.Reference || !ls.IsBoundRef)
                {
                    continue;
                }

                if (ls.BoundRefTarget is not { } target)
                {
                    error = $"Frame {f} ('{frames[f].FunctionName}') bound reference '{ls.Name}' is missing its BoundRefTarget descriptor.";
                    return false;
                }

                if (ls.Offset < 0 || ls.Dim0 < 0 || ls.Dim1 < 0 || ls.Dim2 < 0)
                {
                    error = $"Frame {f} ('{frames[f].FunctionName}') bound reference '{ls.Name}' has negative dimensions or offset.";
                    return false;
                }

                switch (target.Kind)
                {
                    case BoundRefTargetKind.Unbound:
                        break;

                    case BoundRefTargetKind.GlobalSlot:
                        if (vars is null || !vars.CanResolveGlobalRefTarget(target.SlotId, target.SlotName, ls.ValueKind, incomingVariables))
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' references missing or incompatible global slot {target.SlotId} ('{target.SlotName}').";
                            return false;
                        }

                        break;

                    case BoundRefTargetKind.FrameLocalSlot:
                        if ((uint)target.FrameIndex >= (uint)frames.Length)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' references out-of-range frame index {target.FrameIndex}.";
                            return false;
                        }

                        FrameLocalSaveState[] targetLocals = frames[target.FrameIndex].LocalSlots;
                        if ((uint)target.LocalSlotIndex >= (uint)targetLocals.Length)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' references out-of-range local slot {target.LocalSlotIndex}.";
                            return false;
                        }

                        FrameLocalSaveState owner = targetLocals[target.LocalSlotIndex];
                        if (owner.Scope == VariableScopeKind.Reference)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' cannot target non-owning reference local '{owner.Name}'.";
                            return false;
                        }

                        if (ls.ValueKind != VariableValueKind.Str && owner.IntArray is null)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' expects numeric array on frame local '{owner.Name}'.";
                            return false;
                        }

                        if (ls.ValueKind == VariableValueKind.Str && owner.StrArray is null)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIMS REF '{ls.Name}' expects string array on frame local '{owner.Name}'.";
                            return false;
                        }

                        break;

                    case BoundRefTargetKind.CharacterSlot:
                        if (vars is null)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' requires a VariableStore for character slot binding.";
                            return false;
                        }

                        if ((uint)target.CharacterIndex >= (uint)incomingCharacters.Characters.Length)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' references out-of-range character index {target.CharacterIndex} (roster count {incomingCharacters.Characters.Length}).";
                            return false;
                        }

                        CharacterSlotSchema[] schemas = ls.ValueKind != VariableValueKind.Str
                            ? incomingCharacters.IntSchemas
                            : incomingCharacters.StrSchemas;
                        bool schemaMatched = false;
                        for (int s = 0; s < schemas.Length; s++)
                        {
                            bool idMatch = schemas[s].GlobalSlotId == target.SlotId &&
                                           (string.IsNullOrEmpty(target.SlotName) || cmp.Equals(schemas[s].Name, target.SlotName));
                            bool nameMatch = !string.IsNullOrEmpty(target.SlotName) && cmp.Equals(schemas[s].Name, target.SlotName);
                            if (idMatch || nameMatch)
                            {
                                schemaMatched = true;
                                break;
                            }
                        }

                        if (!schemaMatched)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' references missing character slot {target.SlotId} ('{target.SlotName}').";
                            return false;
                        }

                        break;

                    case BoundRefTargetKind.DetachedInline:
                        if (ls.ValueKind != VariableValueKind.Str && target.DetachedIntArray is null)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') detached #DIM REF '{ls.Name}' is missing numeric array data.";
                            return false;
                        }

                        if (ls.ValueKind == VariableValueKind.Str && target.DetachedStrArray is null)
                        {
                            error = $"Frame {f} ('{frames[f].FunctionName}') detached #DIMS REF '{ls.Name}' is missing string array data.";
                            return false;
                        }

                        break;

                    default:
                        error = $"Frame {f} ('{frames[f].FunctionName}') #DIM REF '{ls.Name}' has unsupported BoundRefTargetKind '{target.Kind}'.";
                        return false;
                }
            }
        }

        error = null;
        return true;
    }

    public static List<CallFrame> RestoreCallFrames(CallFrameSaveState[] savedFrames, VariableStore? vars)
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

            var frame = new CallFrame(
                s.FunctionId,
                s.FunctionName,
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
            };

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

                RebindReferenceLocal(liveLocals[i], ls, ls.BoundRefTarget, restored, vars);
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

    public static List<EventDispatchCursor> RestoreEventCursors(EventDispatchCursorSaveState[] saved)
    {
        var result = new List<EventDispatchCursor>(saved.Length);
        for (int i = 0; i < saved.Length; i++)
        {
            result.Add(EventDispatchCursor.RestoreFromSaveState(saved[i]));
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
                return found;
            }

            return new BoundRefTargetSaveState(BoundRefTargetKind.DetachedInline, DetachedIntArray: [.. intArr]);
        }

        if (refSlot.StrArray is string[] strArr)
        {
            if (lookup.TryGetValue(strArr, out BoundRefTargetSaveState? found))
            {
                return found;
            }

            return new BoundRefTargetSaveState(BoundRefTargetKind.DetachedInline, DetachedStrArray: [.. strArr]);
        }

        return new BoundRefTargetSaveState(BoundRefTargetKind.Unbound);
    }

    private static void RebindReferenceLocal(
        FrameLocalStorage liveRef,
        FrameLocalSaveState ls,
        BoundRefTargetSaveState target,
        List<CallFrame> restoredFrames,
        VariableStore? vars)
    {
        switch (target.Kind)
        {
            case BoundRefTargetKind.Unbound:
                liveRef.ResetUnboundRef();
                return;

            case BoundRefTargetKind.GlobalSlot:
            {
                if (vars is null)
                {
                    throw new InvalidOperationException($"Cannot rebind global reference '{liveRef.Name}' without a VariableStore.");
                }

                StringComparer cmp = vars.CompilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                VariableSlotStorage? slot = vars.TryGetSlot(target.SlotId);
                if (slot is not null && !string.IsNullOrEmpty(target.SlotName) && !cmp.Equals(slot.Name, target.SlotName))
                {
                    slot = null;
                }

                if (slot is null && !string.IsNullOrEmpty(target.SlotName) && vars.TryResolveSlot(target.SlotName, out int resolvedId))
                {
                    slot = vars.TryGetSlot(resolvedId);
                }

                if (slot is null)
                {
                    throw new InvalidDataException($"Cannot rebind #DIM REF '{liveRef.Name}': target global slot {target.SlotId} ('{target.SlotName}') does not exist.");
                }

                if (ls.ValueKind != VariableValueKind.Str)
                {
                    liveRef.BindIntArray(slot.IntData!, ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }
                else
                {
                    liveRef.BindStrArray(slot.StrData!, ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }

                return;
            }

            case BoundRefTargetKind.FrameLocalSlot:
            {
                if ((uint)target.FrameIndex >= (uint)restoredFrames.Count)
                {
                    throw new InvalidDataException($"Cannot rebind #DIM REF '{liveRef.Name}': frame index {target.FrameIndex} out of bounds.");
                }

                FrameLocalStorage[] targetLocals = restoredFrames[target.FrameIndex].LocalSlots;
                if ((uint)target.LocalSlotIndex >= (uint)targetLocals.Length)
                {
                    throw new InvalidDataException($"Cannot rebind #DIM REF '{liveRef.Name}': local slot {target.LocalSlotIndex} out of bounds.");
                }

                FrameLocalStorage owner = targetLocals[target.LocalSlotIndex];
                if (ls.ValueKind != VariableValueKind.Str)
                {
                    liveRef.BindIntArray(owner.IntArray!, ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }
                else
                {
                    liveRef.BindStrArray(owner.StrArray!, ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }

                return;
            }

            case BoundRefTargetKind.CharacterSlot:
            {
                if (vars is null)
                {
                    throw new InvalidOperationException($"Cannot rebind character reference '{liveRef.Name}' without a VariableStore.");
                }

                StringComparer cmp = vars.CompilerOptions.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                CharacterStore chars = vars.Characters;
                int slotId = target.SlotId;
                if (!chars.TryGetSchema(slotId, out CharacterSlotSchema? schema) ||
                    schema is null ||
                    (!string.IsNullOrEmpty(target.SlotName) && !cmp.Equals(schema.Name, target.SlotName)))
                {
                    if (!string.IsNullOrEmpty(target.SlotName) &&
                        chars.TryGetSchemaByName(target.SlotName, out CharacterSlotSchema? byName) &&
                        byName is not null)
                    {
                        slotId = byName.GlobalSlotId;
                    }
                    else
                    {
                        throw new InvalidDataException($"Cannot rebind #DIM REF '{liveRef.Name}': character slot {target.SlotId} ('{target.SlotName}') does not exist.");
                    }
                }

                if ((uint)target.CharacterIndex >= (uint)chars.Count)
                {
                    throw new InvalidDataException($"Cannot rebind #DIM REF '{liveRef.Name}': character index {target.CharacterIndex} out of bounds.");
                }

                if (ls.ValueKind != VariableValueKind.Str)
                {
                    liveRef.BindIntArray(chars.GetRawIntArray(target.CharacterIndex, slotId), ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }
                else
                {
                    liveRef.BindStrArray(chars.GetRawStrArray(target.CharacterIndex, slotId), ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }

                return;
            }

            case BoundRefTargetKind.DetachedInline:
            {
                if (ls.ValueKind != VariableValueKind.Str && target.DetachedIntArray is not null)
                {
                    liveRef.BindIntArray([.. target.DetachedIntArray], ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }
                else if (ls.ValueKind == VariableValueKind.Str && target.DetachedStrArray is not null)
                {
                    liveRef.BindStrArray([.. target.DetachedStrArray], ls.Offset, ls.Rank, ls.Dim0, ls.Dim1, ls.Dim2);
                }
                else
                {
                    liveRef.ResetUnboundRef();
                }

                return;
            }

            default:
                throw new InvalidDataException($"Unsupported BoundRefTargetKind '{target.Kind}'.");
        }
    }
}
