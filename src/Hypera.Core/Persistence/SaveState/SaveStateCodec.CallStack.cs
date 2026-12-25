using Hypera.Bytecode;

namespace Hypera.Persistence;

public static partial class SaveStateCodec
{
    private static ReadOnlySpan<byte> StackTag => "STCK"u8;

    // A frame of a function from a game or plugin file. An engine that pushes frames of its own adds a kind.
    private const byte ScriptFrameKind = 0;
    private const byte WrapLayerFrameKind = 2;
    private const int GameOwner = -1;

    private static void WriteCallStackSection(
        PayloadWriter w,
        CallFrameSaveState[] callStack,
        EventDispatchCursorSaveState[] eventStack)
    {
        WriteTag(w, StackTag);
        WriteCallFrames(w, callStack);
        WriteEventCursors(w, eventStack);
    }

    private static (CallFrameSaveState[] CallStack, EventDispatchCursorSaveState[] EventStack) ReadCallStackSection(
        PayloadReader r,
        SaveStateReadOptions opts)
    {
        ExpectTag(r, StackTag, "CallStack");
        CallFrameSaveState[] frames = ReadCallFrames(r, opts);
        EventDispatchCursorSaveState[] events = ReadEventCursors(r, opts);
        return (frames, events);
    }

    private static void WriteCallFrames(PayloadWriter w, CallFrameSaveState[] frames)
    {
        w.Write(frames.Length);
        for (int f = 0; f < frames.Length; f++)
        {
            CallFrameSaveState fr = frames[f];
            w.Write(fr.IsWrapLayer ? WrapLayerFrameKind : ScriptFrameKind);
            w.Write(fr.Owner);
            w.Write(fr.FunctionId);
            WriteString(w, fr.FunctionName);
            w.Write(fr.EntryPc);
            w.Write(fr.ProgramCounter);
            w.Write(fr.CallerReturnRegister);
            w.Write(fr.ExpectsStringReturn);
            w.Write(fr.ActiveCatchTargetPc.HasValue);
            if (fr.ActiveCatchTargetPc.HasValue)
            {
                w.Write(fr.ActiveCatchTargetPc.Value);
            }

            w.Write(fr.PassiveDebugGuardEndPc);
            w.Write(fr.IsMethodFunction);
            w.Write(fr.DiscardCallerRegisterWrite);
            w.Write(fr.RepeatEnd);
            w.Write(fr.ArgumentCount);

            WriteNullableString(w, fr.ActiveStrForm);
            w.Write(fr.NestedStrForms.Length);
            for (int n = 0; n < fr.NestedStrForms.Length; n++)
            {
                WriteString(w, fr.NestedStrForms[n]);
            }

            w.Write(fr.IntRegisters.Length);
            for (int i = 0; i < fr.IntRegisters.Length; i++)
            {
                w.Write(fr.IntRegisters[i]);
            }

            w.Write(fr.StrRegisters.Length);
            for (int i = 0; i < fr.StrRegisters.Length; i++)
            {
                WriteString(w, fr.StrRegisters[i]);
            }

            w.Write(fr.LocalSlots.Length);
            for (int i = 0; i < fr.LocalSlots.Length; i++)
            {
                WriteFrameLocal(w, fr.LocalSlots[i]);
            }
        }
    }

    private static CallFrameSaveState[] ReadCallFrames(PayloadReader r, SaveStateReadOptions opts)
    {
        int count = ReadBoundedCount(r, opts.MaxCollectionCount, "call frame count");
        var frames = new CallFrameSaveState[count];
        for (int f = 0; f < count; f++)
        {
            byte kind = r.ReadByte();
            if (kind is not (ScriptFrameKind or WrapLayerFrameKind))
            {
                throw NewerVersion();
            }

            int owner = r.ReadInt32();
            int functionId = r.ReadInt32();
            string functionName = ReadString(r, opts);
            int entryPc = r.ReadInt32();
            int pc = r.ReadInt32();
            ushort callerRetReg = r.ReadUInt16();
            bool expectsStrRet = r.ReadBoolean();
            int? activeCatchPc = r.ReadBoolean() ? r.ReadInt32() : null;
            int passiveGuardEndPc = r.ReadInt32();
            bool isMethod = r.ReadBoolean();
            bool discardCallerReg = r.ReadBoolean();
            long repeatEnd = r.ReadInt64();
            int argumentCount = r.ReadInt32();

            string? activeStrForm = ReadNullableString(r, opts);
            int nestedCount = ReadBoundedCount(r, opts.MaxCollectionCount, "nested strForm count");
            var nestedStrForms = new string[nestedCount];
            for (int n = 0; n < nestedCount; n++)
            {
                nestedStrForms[n] = ReadString(r, opts);
            }

            int intRegCount = ReadBoundedCount(r, opts.MaxCollectionCount, "int register count");
            var intRegs = new long[intRegCount];
            for (int i = 0; i < intRegCount; i++)
            {
                intRegs[i] = r.ReadInt64();
            }

            int strRegCount = ReadBoundedCount(r, opts.MaxCollectionCount, "str register count");
            var strRegs = new string[strRegCount];
            for (int i = 0; i < strRegCount; i++)
            {
                strRegs[i] = ReadString(r, opts);
            }

            int localCount = ReadBoundedCount(r, opts.MaxCollectionCount, "frame local count");
            var locals = new FrameLocalSaveState[localCount];
            for (int i = 0; i < localCount; i++)
            {
                locals[i] = ReadFrameLocal(r, opts);
            }

            frames[f] = new CallFrameSaveState(
                FunctionId: functionId,
                FunctionName: functionName,
                EntryPc: entryPc,
                ProgramCounter: pc,
                IntRegisters: intRegs,
                StrRegisters: strRegs,
                CallerReturnRegister: callerRetReg,
                ExpectsStringReturn: expectsStrRet,
                ActiveCatchTargetPc: activeCatchPc,
                PassiveDebugGuardEndPc: passiveGuardEndPc,
                IsMethodFunction: isMethod,
                DiscardCallerRegisterWrite: discardCallerReg,
                RepeatEnd: repeatEnd,
                ActiveStrForm: activeStrForm,
                NestedStrForms: nestedStrForms,
                LocalSlots: locals,
                ArgumentCount: argumentCount,
                Owner: owner,
                IsWrapLayer: kind == WrapLayerFrameKind);
        }

        return frames;
    }

    private static void WriteFrameLocal(PayloadWriter w, FrameLocalSaveState loc)
    {
        w.Write(loc.LocalSlotIndex);
        WriteString(w, loc.Name);
        w.Write((byte)loc.ValueKind);
        w.Write((byte)loc.Scope);
        w.Write(loc.Rank);
        w.Write(loc.Dim0);
        w.Write(loc.Dim1);
        w.Write(loc.Dim2);
        w.Write(loc.Offset);
        w.Write(loc.TotalLength);
        w.Write(loc.IsBoundRef);

        if (loc.Scope == VariableScopeKind.Reference)
        {
            BoundRefTargetSaveState target = loc.BoundRefTarget ?? new BoundRefTargetSaveState(BoundRefTargetKind.Unbound);
            w.Write((byte)target.Kind);
            w.Write(target.SlotId);
            WriteNullableString(w, target.SlotName);
            w.Write(target.FrameIndex);
            w.Write(target.LocalSlotIndex);
            w.Write(target.CharacterIndex);

            w.Write(target.DetachedIntArray is not null);
            if (target.DetachedIntArray is not null)
            {
                w.Write(target.DetachedIntArray.Length);
                for (int i = 0; i < target.DetachedIntArray.Length; i++) w.Write(target.DetachedIntArray[i]);
            }

            w.Write(target.DetachedStrArray is not null);
            if (target.DetachedStrArray is not null)
            {
                w.Write(target.DetachedStrArray.Length);
                for (int i = 0; i < target.DetachedStrArray.Length; i++) WriteString(w, target.DetachedStrArray[i]);
            }
        }
        else
        {
            w.Write(loc.IntArray is not null);
            if (loc.IntArray is not null)
            {
                w.Write(loc.IntArray.Length);
                for (int i = 0; i < loc.IntArray.Length; i++) w.Write(loc.IntArray[i]);
            }

            w.Write(loc.StrArray is not null);
            if (loc.StrArray is not null)
            {
                w.Write(loc.StrArray.Length);
                for (int i = 0; i < loc.StrArray.Length; i++) WriteString(w, loc.StrArray[i]);
            }
        }
    }

    private static FrameLocalSaveState ReadFrameLocal(PayloadReader r, SaveStateReadOptions opts)
    {
        int localSlotIndex = r.ReadInt32();
        string name = ReadString(r, opts);
        var valueKind = (VariableValueKind)r.ReadByte();
        var scope = (VariableScopeKind)r.ReadByte();
        int rank = r.ReadInt32();
        int dim0 = r.ReadInt32();
        int dim1 = r.ReadInt32();
        int dim2 = r.ReadInt32();
        int offset = r.ReadInt32();
        int totalLength = r.ReadInt32();
        bool isBoundRef = r.ReadBoolean();

        if (scope == VariableScopeKind.Reference)
        {
            var kind = (BoundRefTargetKind)r.ReadByte();
            int slotId = r.ReadInt32();
            string? slotName = ReadNullableString(r, opts);
            int frameIndex = r.ReadInt32();
            int targetLocalIdx = r.ReadInt32();
            int charaIndex = r.ReadInt32();

            long[]? detachedInt = null;
            if (r.ReadBoolean())
            {
                int len = ReadBoundedCount(r, opts.MaxCollectionCount, "detached ref int array");
                detachedInt = new long[len];
                for (int i = 0; i < len; i++) detachedInt[i] = r.ReadInt64();
            }

            string[]? detachedStr = null;
            if (r.ReadBoolean())
            {
                int len = ReadBoundedCount(r, opts.MaxCollectionCount, "detached ref str array");
                detachedStr = new string[len];
                for (int i = 0; i < len; i++) detachedStr[i] = ReadString(r, opts);
            }

            var target = new BoundRefTargetSaveState(kind, slotId, slotName, frameIndex, targetLocalIdx, charaIndex, detachedInt, detachedStr);
            return new FrameLocalSaveState(localSlotIndex, name, valueKind, scope, rank, dim0, dim1, dim2, offset, totalLength, isBoundRef, null, null, target);
        }

        long[]? intArr = null;
        if (r.ReadBoolean())
        {
            int len = ReadBoundedCount(r, opts.MaxCollectionCount, "frame local int array");
            intArr = new long[len];
            for (int i = 0; i < len; i++) intArr[i] = r.ReadInt64();
        }

        string[]? strArr = null;
        if (r.ReadBoolean())
        {
            int len = ReadBoundedCount(r, opts.MaxCollectionCount, "frame local str array");
            strArr = new string[len];
            for (int i = 0; i < len; i++) strArr[i] = ReadString(r, opts);
        }

        return new FrameLocalSaveState(localSlotIndex, name, valueKind, scope, rank, dim0, dim1, dim2, offset, totalLength, isBoundRef, intArr, strArr, null);
    }

    private static void WriteEventCursors(PayloadWriter w, EventDispatchCursorSaveState[] cursors)
    {
        w.Write(cursors.Length);
        for (int i = 0; i < cursors.Length; i++)
        {
            EventDispatchCursorSaveState c = cursors[i];
            w.Write(GameOwner);
            WriteString(w, c.EventName);
            w.Write(c.CallerStackDepth);
            w.Write(c.HasOnly);
            w.Write(c.CurrentTier);
            w.Write(c.IndexInTier);
            w.Write(c.ActiveHandler.HasValue);
            if (c.ActiveHandler is EventHandlerEntry active)
            {
                w.Write(active.FunctionId);
                w.Write((byte)active.Flags);
                w.Write(active.DefinitionOrder);
            }

            w.Write(c.PriorityTiers.Length);
            for (int t = 0; t < c.PriorityTiers.Length; t++)
            {
                EventHandlerEntry[] tier = c.PriorityTiers[t];
                w.Write(tier.Length);
                for (int k = 0; k < tier.Length; k++)
                {
                    w.Write(tier[k].FunctionId);
                    w.Write((byte)tier[k].Flags);
                    w.Write(tier[k].DefinitionOrder);
                }
            }
        }
    }

    private static EventDispatchCursorSaveState[] ReadEventCursors(PayloadReader r, SaveStateReadOptions opts)
    {
        int count = ReadBoundedCount(r, opts.MaxCollectionCount, "event cursor count");
        var cursors = new EventDispatchCursorSaveState[count];
        for (int i = 0; i < count; i++)
        {
            // Only the game has events.
            if (r.ReadInt32() != GameOwner)
            {
                throw NewerVersion();
            }

            string eventName = ReadString(r, opts);
            int callerDepth = r.ReadInt32();
            bool hasOnly = r.ReadBoolean();
            int currentTier = r.ReadInt32();
            int indexInTier = r.ReadInt32();
            EventHandlerEntry? activeHandler = r.ReadBoolean()
                ? new EventHandlerEntry(r.ReadInt32(), (EventDirectiveFlags)r.ReadByte(), r.ReadInt32())
                : null;

            int tierCount = ReadBoundedCount(r, 16, "event priority tier count");
            var tiers = new EventHandlerEntry[tierCount][];
            for (int t = 0; t < tierCount; t++)
            {
                int entryCount = ReadBoundedCount(r, opts.MaxCollectionCount, "event tier handler count");
                var tier = new EventHandlerEntry[entryCount];
                for (int k = 0; k < entryCount; k++)
                {
                    tier[k] = new EventHandlerEntry(r.ReadInt32(), (EventDirectiveFlags)r.ReadByte(), r.ReadInt32());
                }

                tiers[t] = tier;
            }

            cursors[i] = new EventDispatchCursorSaveState(eventName, callerDepth, hasOnly, currentTier, indexInTier, activeHandler, tiers);
        }

        return cursors;
    }
}
