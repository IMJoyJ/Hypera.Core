using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Localization;

namespace Hypera.Runtime;

internal static partial class VmDispatcher
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStrFormAppendLiteral(CallFrame frame, in Instruction insn, string[] strRegs, ReadOnlySpan<string> strConsts)
    {
                if (insn.Aux != 0xFFFE && (insn.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0)
                {
                    frame.BeginStrForm();
                }

                frame.GetOrCreateStrForm().Append(
                    (uint)insn.Immediate < (uint)strConsts.Length ? strConsts[insn.Immediate] : strRegs[insn.A]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStrFormAppendInt(CallFrame frame, in Instruction insn, long[] intRegs)
    {
                if (insn.Aux != 0xFFFE && (insn.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0)
                {
                    frame.BeginStrForm();
                }

                // Compiler emits Reg1(StrFormAppendInt, valIntReg, aux: depth) -> value is in A (fallback Aux==0xFFFE uses B)
                ushort srcInt = insn.Aux == 0xFFFE ? insn.B : insn.A;
                Span<char> numBuf = stackalloc char[24];
                if (intRegs[srcInt].TryFormat(numBuf, out int written, provider: CultureInfo.InvariantCulture))
                {
                    frame.GetOrCreateStrForm().Append(numBuf[..written]);
                }
                else
                {
                    frame.GetOrCreateStrForm().Append(intRegs[srcInt].ToString(CultureInfo.InvariantCulture));
                }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStrFormAppendStr(CallFrame frame, in Instruction insn, string[] strRegs)
    {
                if (insn.Aux != 0xFFFE && (insn.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0)
                {
                    frame.BeginStrForm();
                }

                ushort srcStr = insn.Aux == 0xFFFE ? insn.B : insn.A;
                frame.GetOrCreateStrForm().Append(strRegs[srcStr]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpTimesFloat(in Instruction insn, long[] intRegs, ReadOnlySpan<long> intConsts, CompilerOptions compilerOpts)
    {
                double factor = insn.Aux == 1
                    ? BitConverter.Int64BitsToDouble(intRegs[insn.C])
                    : (uint)insn.Immediate < (uint)intConsts.Length
                        ? BitConverter.Int64BitsToDouble(intConsts[insn.Immediate])
                        : BitConverter.Int64BitsToDouble(insn.WideImmediate);
                intRegs[insn.A] = SpanBuiltins.Times(intRegs[insn.B], factor, compilerOpts.TimesNotRigorousCalculation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpToStr(in Instruction insn, long[] intRegs, string[] strRegs)
    {
                strRegs[insn.A] = insn.Aux != 0 && !string.IsNullOrEmpty(strRegs[insn.C])
                    ? intRegs[insn.B].ToString(strRegs[insn.C], CultureInfo.InvariantCulture)
                    : intRegs[insn.B].ToString(CultureInfo.InvariantCulture);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpAddStoreStaticInt1DImm(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                BytecodeAbi.UnpackAddStoreAux(insn.Aux, out VariableSlotOrigin origin, out bool isPrefix, out bool discardDst);
                long delta = (short)insn.B;
                int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);

                if (origin == VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference
                        && local.ValueKind == VariableValueKind.Int
                        && local.Rank <= 1
                        && (uint)idx0 < (uint)local.Dim0)
                    {
                        long[] arr = local.IntArray!;
                        long oldVal = arr[idx0];
                        long newVal = unchecked(oldVal + delta);
                        arr[idx0] = newVal;
                        if (!discardDst)
                        {
                            intRegs[insn.A] = isPrefix ? newVal : oldVal;
                        }

                        return;
                    }
                }
                else if (origin == VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null
                        && !slot.IsConst
                        && !slot.IsReadOnly
                        && !slot.IsCharaData
                        && slot.CalcKind == BuiltinCalcKind.None
                        && slot.ValueKind == VariableValueKind.Int
                        && slot.Rank <= 1
                        && (uint)idx0 < (uint)slot.Dim0)
                    {
                        long[]? dense = slot.FastDenseInt;
                        if (dense is not null && (uint)idx0 < (uint)dense.Length)
                        {
                            long oldVal = dense[idx0];
                            long newVal = unchecked(oldVal + delta);
                            if (newVal != oldVal)
                            {
                                slot.NotifyBeforeMutation();
                                dense[idx0] = newVal;
                            }

                            if (!discardDst)
                            {
                                intRegs[insn.A] = isPrefix ? newVal : oldVal;
                            }

                            return;
                        }
                    }
                }

                frame.ProgramCounter = pc;
                ExecuteAddStoreStaticInt1DImmSlow(engine, fastVars, frame, insn, intRegs, origin, isPrefix, discardDst, delta, idx0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpLoadStaticStr(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, string[] strRegs, VariableStore? fastVars)
    {
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference)
                    {
                        strRegs[insn.A] = local.StrArray![0];
                        return;
                    }
                }

                frame.ProgramCounter = pc;
                strRegs[insn.A] = LoadStr0D(engine, fastVars, frame, insn);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStoreStaticStr(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, string[] strRegs, VariableStore? fastVars)
    {
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference)
                    {
                        local.StrArray![0] = strRegs[insn.A] ?? string.Empty;
                        return;
                    }
                }

                frame.ProgramCounter = pc;
                StoreStr0D(engine, fastVars, frame, insn, strRegs[insn.A]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpLoadStaticStr1D(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, string[] strRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    long i0 = intRegs[insn.B];
                    if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                    {
                        strRegs[insn.A] = local.StrArray![(int)i0];
                        return;
                    }
                }
                else if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null
                        && !slot.IsCharaData
                        && slot.CalcKind == BuiltinCalcKind.None
                        && slot.ValueKind == VariableValueKind.Str
                        && slot.Rank == 1)
                    {
                        long i0 = intRegs[insn.B];
                        if ((ulong)i0 < (ulong)slot.Dim0)
                        {
                            if (slot.BackingInitialized)
                            {
                                string?[]? dense = slot.RawDenseStr;
                                if (dense is not null)
                                {
                                    strRegs[insn.A] = (uint)i0 < (uint)dense.Length ? (dense[(int)i0] ?? string.Empty) : string.Empty;
                                    return;
                                }

                                string?[]?[]? pages = slot.RawStrPages;
                                if (pages is not null)
                                {
                                    int flat = (int)i0;
                                    string?[]? page = pages[flat >> 8];
                                    strRegs[insn.A] = page is not null ? (page[flat & 255] ?? string.Empty) : string.Empty;
                                    return;
                                }

                                strRegs[insn.A] = string.Empty;
                                return;
                            }

                            strRegs[insn.A] = slot.ReadStrFlat((int)i0);
                            return;
                        }
                    }
                }

                frame.ProgramCounter = pc;
                strRegs[insn.A] = LoadStr1D(engine, fastVars, frame, insn, intRegs[insn.B]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStoreStaticStr1D(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, string[] strRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    long i0 = intRegs[insn.B];
                    if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                    {
                        local.StrArray![(int)i0] = strRegs[insn.A] ?? string.Empty;
                        return;
                    }
                }
                else if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null
                        && !slot.IsConst
                        && !slot.IsReadOnly
                        && !slot.IsCharaData
                        && slot.CalcKind == BuiltinCalcKind.None
                        && slot.ValueKind == VariableValueKind.Str
                        && slot.Rank == 1)
                    {
                        long i0 = intRegs[insn.B];
                        if ((ulong)i0 < (ulong)slot.Dim0)
                        {
                            string norm = strRegs[insn.A] ?? string.Empty;
                            if (slot.BackingInitialized)
                            {
                                string?[]? dense = slot.RawDenseStr;
                                if (dense is not null && (uint)i0 < (uint)dense.Length)
                                {
                                    string? stored = norm.Length == 0 ? null : norm;
                                    if (!string.Equals(dense[(int)i0], stored, StringComparison.Ordinal))
                                    {
                                        slot.NotifyBeforeMutation();
                                        dense[(int)i0] = stored;
                                    }

                                    return;
                                }
                            }

                            slot.WriteStrFlat((int)i0, norm);
                            return;
                        }
                    }
                }

                frame.ProgramCounter = pc;
                StoreStr1D(engine, fastVars, frame, insn, intRegs[insn.B], strRegs[insn.A]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpLoadStaticInt1DImm(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                    {
                        intRegs[insn.A] = local.IntArray![idx0];
                        return;
                    }
                }
                else if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null && slot.IsSimpleInt1D && (uint)idx0 < (uint)slot.Dim0)
                    {
                        long[]? dense = slot.FastDenseInt;
                        if (dense is not null)
                        {
                            intRegs[insn.A] = (uint)idx0 < (uint)dense.Length ? dense[idx0] : 0L;
                            return;
                        }

                        long[]?[]? pages = slot.FastIntPages;
                        if (pages is not null)
                        {
                            long[]? page = pages[idx0 >> 8];
                            intRegs[insn.A] = page is not null ? page[idx0 & 255] : 0L;
                            return;
                        }
                    }
                }

                frame.ProgramCounter = pc;
                intRegs[insn.A] = LoadInt1D(engine, fastVars, frame, insn, idx0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStoreStaticInt1DImm(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                    {
                        local.IntArray![idx0] = intRegs[insn.A];
                        return;
                    }
                }
                else if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null
                        && !slot.IsConst
                        && !slot.IsReadOnly
                        && !slot.IsCharaData
                        && slot.CalcKind == BuiltinCalcKind.None
                        && slot.ValueKind != VariableValueKind.Str
                        && slot.Rank <= 1
                        && (uint)idx0 < (uint)slot.Dim0)
                    {
                        long val = intRegs[insn.A];
                        long[]? dense = slot.FastDenseInt;
                        if (dense is not null && (uint)idx0 < (uint)dense.Length)
                        {
                            if (dense[idx0] != val)
                            {
                                slot.NotifyBeforeMutation();
                                dense[idx0] = val;
                            }

                            return;
                        }

                        slot.WriteIntFlat(idx0, val);
                        return;
                    }
                }

                frame.ProgramCounter = pc;
                StoreInt1D(engine, fastVars, frame, insn, idx0, intRegs[insn.A]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpLoadStaticStr1DImm(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, string[] strRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                    {
                        strRegs[insn.A] = local.StrArray![idx0];
                        return;
                    }
                }
                else if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null
                        && !slot.IsCharaData
                        && slot.CalcKind == BuiltinCalcKind.None
                        && slot.ValueKind == VariableValueKind.Str
                        && slot.Rank == 1
                        && (uint)idx0 < (uint)slot.Dim0)
                    {
                        if (slot.BackingInitialized)
                        {
                            string?[]? dense = slot.RawDenseStr;
                            if (dense is not null)
                            {
                                strRegs[insn.A] = (uint)idx0 < (uint)dense.Length ? (dense[idx0] ?? string.Empty) : string.Empty;
                                return;
                            }

                            string?[]?[]? pages = slot.RawStrPages;
                            if (pages is not null)
                            {
                                string?[]? page = pages[idx0 >> 8];
                                strRegs[insn.A] = page is not null ? (page[idx0 & 255] ?? string.Empty) : string.Empty;
                                return;
                            }

                            strRegs[insn.A] = string.Empty;
                            return;
                        }

                        strRegs[insn.A] = slot.ReadStrFlat(idx0);
                        return;
                    }
                }

                frame.ProgramCounter = pc;
                strRegs[insn.A] = LoadStr1D(engine, fastVars, frame, insn, idx0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStoreStaticStr1DImm(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, string[] strRegs, VariableStore? fastVars, VariableSlotStorage?[]? hotSlots)
    {
                int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                {
                    FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                    if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                    {
                        local.StrArray![idx0] = strRegs[insn.A] ?? string.Empty;
                        return;
                    }
                }
                else if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic
                         && hotSlots is not null
                         && (uint)insn.Immediate < (uint)hotSlots.Length)
                {
                    VariableSlotStorage? slot = hotSlots[insn.Immediate];
                    if (slot is not null
                        && !slot.IsConst
                        && !slot.IsReadOnly
                        && !slot.IsCharaData
                        && slot.CalcKind == BuiltinCalcKind.None
                        && slot.ValueKind == VariableValueKind.Str
                        && slot.Rank == 1
                        && (uint)idx0 < (uint)slot.Dim0)
                    {
                        string norm = strRegs[insn.A] ?? string.Empty;
                        if (slot.BackingInitialized)
                        {
                            string?[]? dense = slot.RawDenseStr;
                            if (dense is not null && (uint)idx0 < (uint)dense.Length)
                            {
                                string? stored = norm.Length == 0 ? null : norm;
                                if (!string.Equals(dense[idx0], stored, StringComparison.Ordinal))
                                {
                                    slot.NotifyBeforeMutation();
                                    dense[idx0] = stored;
                                }

                                return;
                            }
                        }

                        slot.WriteStrFlat(idx0, norm);
                        return;
                    }
                }

                frame.ProgramCounter = pc;
                StoreStr1D(engine, fastVars, frame, insn, idx0, strRegs[insn.A]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OpRepeatInit(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, VariableStore? fastVars)
    {
                long end = intRegs[insn.A];
                frame.RepeatEnd = end;
                SetCountFast(engine, fastVars, 0L);
                if (end <= 0L)
                {
                    return insn.Immediate;
                }

        return pc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OpRepeatStep(EmueraEngine engine, CallFrame frame, in Instruction insn, int pc, long[] intRegs, VariableStore? fastVars)
    {
                long end = (insn.Aux & 1) != 0 ? intRegs[insn.A] : frame.RepeatEnd;
                long next = unchecked(GetCountFast(engine, fastVars) + 1L);
                SetCountFast(engine, fastVars, next);
                if (next < end)
                {
                    return insn.Immediate;
                }

        return pc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpLoadRefInt(CallFrame frame, in Instruction insn, long[] intRegs)
    {
                FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                int idx = ComputeRefIndex(refSlot, insn, intRegs);
                intRegs[insn.A] = refSlot.IntArray![idx];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStoreRefInt(CallFrame frame, in Instruction insn, long[] intRegs)
    {
                FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                int idx = ComputeRefIndex(refSlot, insn, intRegs);
                refSlot.IntArray![idx] = intRegs[insn.A];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpLoadRefStr(CallFrame frame, in Instruction insn, long[] intRegs, string[] strRegs)
    {
                FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                int idx = ComputeRefIndex(refSlot, insn, intRegs);
                strRegs[insn.A] = refSlot.StrArray![idx];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpStoreRefStr(CallFrame frame, in Instruction insn, long[] intRegs, string[] strRegs)
    {
                FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                int idx = ComputeRefIndex(refSlot, insn, intRegs);
                refSlot.StrArray![idx] = strRegs[insn.A] ?? string.Empty;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OpJumpTable(CallFrame frame, in Instruction insn, int pc, long[] intRegs, ImmutableArray<DenseIntJumpTable> denseJumpTables, ImmutableArray<SparseIntJumpTable> sparseJumpTables)
    {
                int insnPc = pc - 1;
                if (insn.Aux == 0)
                {
                    if (denseJumpTables.IsDefault || (uint)insn.Immediate >= (uint)denseJumpTables.Length)
                    {
                        frame.ProgramCounter = pc;
                        ThrowInvalidJumpTableIndex(insn.Op, insn.Aux, insn.Immediate);
                    }

                    DenseIntJumpTable tbl = denseJumpTables[insn.Immediate];
                    long key = intRegs[insn.A];
                    ulong offset = unchecked((ulong)(key - tbl.MinKey));
                    ReadOnlySpan<int> targets = tbl.RelTargets.AsSpan();
                    int rel = key >= tbl.MinKey && offset < (ulong)targets.Length
                        ? targets[(int)offset]
                        : tbl.DefaultRelPc;
                    return insnPc + rel;
                }
                else if (insn.Aux == 1)
                {
                    if (sparseJumpTables.IsDefault || (uint)insn.Immediate >= (uint)sparseJumpTables.Length)
                    {
                        frame.ProgramCounter = pc;
                        ThrowInvalidJumpTableIndex(insn.Op, insn.Aux, insn.Immediate);
                    }

                    return insnPc + ResolveSparseJumpRelPc(sparseJumpTables[insn.Immediate], intRegs[insn.A]);
                }
                else
                {
                    frame.ProgramCounter = pc;
                    ThrowInvalidJumpTableMode(insn.Aux);
            return pc;
                }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int OpJumpTableStr(CallFrame frame, in Instruction insn, int pc, string[] strRegs, ImmutableArray<StringJumpTable> strJumpTables, ImmutableArray<string> strConstsArray)
    {
                int insnPc = pc - 1;
                if (strJumpTables.IsDefault || (uint)insn.Immediate >= (uint)strJumpTables.Length)
                {
                    frame.ProgramCounter = pc;
                    ThrowInvalidJumpTableIndex(insn.Op, insn.Aux, insn.Immediate);
                }

                return insnPc + ResolveStringJumpRelPc(strJumpTables[insn.Immediate], strRegs[insn.A], strConstsArray);
    }
}
