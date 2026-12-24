using Hypera.Localization;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;

namespace Hypera.Runtime;

/// <summary>
/// Blazing-fast stackless register bytecode dispatcher executing flat 16-byte <see cref="Instruction"/> streams
/// with local register array caching (<c>long[] intRegs</c>, <c>string[] strRegs</c>, <c>ReadOnlySpan&lt;Instruction&gt;</c>).
/// </summary>
internal static partial class VmDispatcher
{
    public static EngineStepStatus ExecuteStep(EmueraEngine engine, int budget, int minCallDepth = 0)
    {
        BytecodeModule module = engine.Module;
        ReadOnlySpan<Instruction> insns = module.Instructions.AsSpan();
        ReadOnlySpan<long> intConsts = module.IntConstants.AsSpan();
        ImmutableArray<string> strConstsArray = module.StringConstants;
        ReadOnlySpan<string> strConsts = strConstsArray.AsSpan();
        ImmutableArray<DenseIntJumpTable> denseJumpTables = module.DenseIntJumpTables;
        ImmutableArray<SparseIntJumpTable> sparseJumpTables = module.SparseIntJumpTables;
        ImmutableArray<StringJumpTable> strJumpTables = module.StringJumpTables;
        CompilerOptions compilerOpts = module.CompilerOptions;
        List<CallFrame> callStack = engine.InternalCallStack;
        VariableStore? fastVars = engine.FastVariables;
        VariableSlotStorage?[]? hotSlots = fastVars?.HotSlotsArray;
        CharacterStore? fastChars = engine.FastCharacters;

        int executed = 0;

        try
        {
        ReloadFrame:
            while (executed < budget)
        {
            if (minCallDepth > 0 && callStack.Count <= minCallDepth)
            {
                return EngineStepStatus.Yielded;
            }

            if (callStack.Count == 0)
            {
                if (engine.TryAdvanceEventsOrSystemFlow())
                {
                    if (engine.Status == EngineStepStatus.WaitingInput)
                    {
                        return EngineStepStatus.WaitingInput;
                    }

                    if (callStack.Count > 0)
                    {
                        continue;
                    }
                }

                return EngineStepStatus.Completed;
            }

            CallFrame frame = callStack[^1];
            if (frame.Code is { } segment)
            {
                insns = segment.Instructions.AsSpan();
                intConsts = segment.IntConstants.AsSpan();
                strConstsArray = segment.StringConstants;
                strConsts = strConstsArray.AsSpan();
                denseJumpTables = segment.DenseIntJumpTables;
                sparseJumpTables = segment.SparseIntJumpTables;
                strJumpTables = segment.StringJumpTables;
                compilerOpts = segment.Owner?.Options ?? module.CompilerOptions;
            }
            else
            {
                insns = module.Instructions.AsSpan();
                intConsts = module.IntConstants.AsSpan();
                strConstsArray = module.StringConstants;
                strConsts = strConstsArray.AsSpan();
                denseJumpTables = module.DenseIntJumpTables;
                sparseJumpTables = module.SparseIntJumpTables;
                strJumpTables = module.StringJumpTables;
                compilerOpts = module.CompilerOptions;
            }

            long[] intRegs = frame.IntRegisters;
            string[] strRegs = frame.StrRegisters;
            int pc = frame.ProgramCounter;
            int insnLen = insns.Length;

            while (executed < budget)
            {
                if ((uint)pc >= (uint)insnLen)
                {
                    frame.ProgramCounter = pc;
                    engine.CompleteCurrentFrameVoid();
                    goto ReloadFrame;
                }

                Instruction insn = insns[pc++];
                executed++;

                switch (insn.Op)
                {
                    // ---------------------------------------------------------
                    // 0x0000..0x0014: Control & Constant / Register Moves
                    // ---------------------------------------------------------
                    case OpCode.Nop:
                        break;

                    case OpCode.Halt:
                        frame.ProgramCounter = pc;
                        callStack.Clear();
                        engine.ClearEventStack();
                        return EngineStepStatus.Completed;

                    case OpCode.LoadIntImm:
                    case OpCode.LoadByRefTarget:
                        intRegs[insn.A] = insn.WideImmediate;
                        break;

                    case OpCode.LoadIntConst:
                        intRegs[insn.A] = intConsts[insn.Immediate];
                        break;

                    case OpCode.LoadStrConst:
                        strRegs[insn.A] = strConsts[insn.Immediate];
                        break;

                    case OpCode.MoveInt:
                        intRegs[insn.A] = intRegs[insn.B];
                        break;

                    case OpCode.MoveStr:
                        strRegs[insn.A] = strRegs[insn.B] ?? string.Empty;
                        break;

                    // ---------------------------------------------------------
                    // 0x0020..0x0039: 64-bit Arithmetic, Bitwise & Comparisons
                    // ---------------------------------------------------------
                    case OpCode.AddInt:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] + intRegs[insn.C]; }
                        break;

                    case OpCode.SubInt:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] - intRegs[insn.C]; }
                        break;

                    case OpCode.MulInt:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] * intRegs[insn.C]; }
                        break;

                    case OpCode.DivInt:
                    {
                        long rhs = intRegs[insn.C];
                        if (rhs == 0L)
                        {
                            frame.ProgramCounter = pc;
                            throw new DivideByZeroException(EngineText.Of("diag.runtime.division_by_zero"));
                        }

                        intRegs[insn.A] = rhs == -1L && intRegs[insn.B] == long.MinValue
                            ? long.MinValue
                            : intRegs[insn.B] / rhs;
                        break;
                    }

                    case OpCode.ModInt:
                    {
                        long rhs = intRegs[insn.C];
                        if (rhs == 0L)
                        {
                            frame.ProgramCounter = pc;
                            throw new DivideByZeroException(EngineText.Of("diag.runtime.modulo_by_zero"));
                        }

                        intRegs[insn.A] = rhs == -1L && intRegs[insn.B] == long.MinValue
                            ? 0L
                            : intRegs[insn.B] % rhs;
                        break;
                    }

                    case OpCode.NegInt:
                        unchecked { intRegs[insn.A] = -intRegs[insn.B]; }
                        break;

                    case OpCode.PowerInt:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = SpanBuiltins.Power(intRegs[insn.B], intRegs[insn.C]);
                        break;

                    case OpCode.TimesFloat:
                    {
                        double factor = insn.Aux == 1
                            ? BitConverter.Int64BitsToDouble(intRegs[insn.C])
                            : (uint)insn.Immediate < (uint)intConsts.Length
                                ? BitConverter.Int64BitsToDouble(intConsts[insn.Immediate])
                                : BitConverter.Int64BitsToDouble(insn.WideImmediate);
                        intRegs[insn.A] = SpanBuiltins.Times(intRegs[insn.B], factor, compilerOpts.TimesNotRigorousCalculation);
                        break;
                    }

                    case OpCode.BitAnd:
                        intRegs[insn.A] = intRegs[insn.B] & intRegs[insn.C];
                        break;

                    case OpCode.BitOr:
                        intRegs[insn.A] = intRegs[insn.B] | intRegs[insn.C];
                        break;

                    case OpCode.BitXor:
                        intRegs[insn.A] = intRegs[insn.B] ^ intRegs[insn.C];
                        break;

                    case OpCode.BitNot:
                        intRegs[insn.A] = ~intRegs[insn.B];
                        break;

                    case OpCode.ShiftLeft:
                        intRegs[insn.A] = intRegs[insn.B] << (int)intRegs[insn.C];
                        break;

                    case OpCode.ShiftRight:
                        intRegs[insn.A] = intRegs[insn.B] >> (int)intRegs[insn.C];
                        break;

                    case OpCode.LogicalAnd:
                        intRegs[insn.A] = (intRegs[insn.B] != 0L && intRegs[insn.C] != 0L) ? 1L : 0L;
                        break;

                    case OpCode.LogicalNot:
                        intRegs[insn.A] = intRegs[insn.B] == 0L ? 1L : 0L;
                        break;

                    case OpCode.CmpEqInt:
                        intRegs[insn.A] = intRegs[insn.B] == intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpNeInt:
                        intRegs[insn.A] = intRegs[insn.B] != intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpLtInt:
                        intRegs[insn.A] = intRegs[insn.B] < intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpLeInt:
                        intRegs[insn.A] = intRegs[insn.B] <= intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpGtInt:
                        intRegs[insn.A] = intRegs[insn.B] > intRegs[insn.C] ? 1L : 0L;
                        break;

                    case OpCode.CmpGeInt:
                        intRegs[insn.A] = intRegs[insn.B] >= intRegs[insn.C] ? 1L : 0L;
                        break;

                    // ---------------------------------------------------------
                    // 0x0040..0x004F: String & StrForm Building
                    // ---------------------------------------------------------
                    case OpCode.ConcatStr:
                        strRegs[insn.A] = string.Concat(strRegs[insn.B], strRegs[insn.C]);
                        break;

                    case OpCode.CmpEqStr:
                        intRegs[insn.A] = string.Equals(strRegs[insn.B], strRegs[insn.C], StringComparison.Ordinal) ? 1L : 0L;
                        break;

                    case OpCode.CmpNeStr:
                        intRegs[insn.A] = !string.Equals(strRegs[insn.B], strRegs[insn.C], StringComparison.Ordinal) ? 1L : 0L;
                        break;

                    case OpCode.CmpLtStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) < 0 ? 1L : 0L;
                        break;

                    case OpCode.CmpLeStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) <= 0 ? 1L : 0L;
                        break;

                    case OpCode.CmpGtStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) > 0 ? 1L : 0L;
                        break;

                    case OpCode.CmpGeStr:
                        intRegs[insn.A] = string.CompareOrdinal(strRegs[insn.B], strRegs[insn.C]) >= 0 ? 1L : 0L;
                        break;

                    case OpCode.ToStr:
                        strRegs[insn.A] = insn.Aux != 0 && !string.IsNullOrEmpty(strRegs[insn.C])
                            ? intRegs[insn.B].ToString(strRegs[insn.C], CultureInfo.InvariantCulture)
                            : intRegs[insn.B].ToString(CultureInfo.InvariantCulture);
                        break;

                    case OpCode.ToInt:
                        intRegs[insn.A] = EastAsianStringOps.ParseEmueraInt(strRegs[insn.B], engine.Options.LanguageCodePage);
                        break;

                    case OpCode.StrFormBegin:
                        frame.BeginStrForm();
                        break;

                    case OpCode.StrFormAppendLiteral:
                        if (insn.Aux != 0xFFFE && (insn.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0)
                        {
                            frame.BeginStrForm();
                        }

                        frame.GetOrCreateStrForm().Append(
                            (uint)insn.Immediate < (uint)strConsts.Length ? strConsts[insn.Immediate] : strRegs[insn.A]);
                        break;

                    case OpCode.StrFormAppendInt:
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

                        break;
                    }

                    case OpCode.StrFormAppendStr:
                    {
                        if (insn.Aux != 0xFFFE && (insn.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0)
                        {
                            frame.BeginStrForm();
                        }

                        ushort srcStr = insn.Aux == 0xFFFE ? insn.B : insn.A;
                        frame.GetOrCreateStrForm().Append(strRegs[srcStr]);
                        break;
                    }

                    case OpCode.StrFormAppendFormatted:
                        ExecuteStrFormAppendFormatted(engine, frame, insn, intRegs, strRegs);
                        break;

                    case OpCode.StrFormBuild:
                        strRegs[insn.A] = frame.FinishStrForm();
                        break;

                    // ---------------------------------------------------------
                    // 0x0050..0x005A: Immediate Arithmetic, Chara 1D Imm & Hot Superinstructions
                    // ---------------------------------------------------------
                    case OpCode.AddIntImm:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] + insn.Immediate; }
                        break;

                    case OpCode.SubIntImm:
                        unchecked
                        {
                            intRegs[insn.A] = insn.Aux == 1
                                ? (long)insn.Immediate - intRegs[insn.B]
                                : intRegs[insn.B] - insn.Immediate;
                        }

                        break;

                    case OpCode.MulIntImm:
                        unchecked { intRegs[insn.A] = intRegs[insn.B] * insn.Immediate; }
                        break;

                    case OpCode.CmpIntImm:
                        intRegs[insn.A] = EvaluateCmp(intRegs[insn.B], insn.Immediate, (CmpPredicate)insn.Aux) ? 1L : 0L;
                        break;

                    case OpCode.LoadCharaInt1DImm:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadCharaInt1DImm(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaInt1DImm:
                        frame.ProgramCounter = pc;
                        StoreCharaInt1DImm(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.LoadCharaStr1DImm:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadCharaStr1DImm(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaStr1DImm:
                        frame.ProgramCounter = pc;
                        StoreCharaStr1DImm(engine, fastVars, fastChars, insn, intRegs, strRegs[insn.A]);
                        break;

                    case OpCode.FormatStr1:
                        frame.ProgramCounter = pc;
                        if (ExecuteFormatStr1(engine, frame, insn, intRegs, strRegs, strConsts))
                        {
                            return EngineStepStatus.WaitingInput;
                        }

                        break;

                    case OpCode.AddStoreStaticInt1DImm:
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

                                break;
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

                                    break;
                                }
                            }
                        }

                        frame.ProgramCounter = pc;
                        ExecuteAddStoreStaticInt1DImmSlow(engine, fastVars, frame, insn, intRegs, origin, isPrefix, discardDst, delta, idx0);
                        break;
                    }

                    case OpCode.StoreCharaInt1DImmVal:
                        frame.ProgramCounter = pc;
                        StoreCharaInt1DImmVal(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    // ---------------------------------------------------------
                    // 0x0060..0x007A: Static, Local, Character & Ref Load/Store
                    // ---------------------------------------------------------
                    case OpCode.LoadStaticInt:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                intRegs[insn.A] = local.IntArray![0];
                                break;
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
                                && slot.ValueKind != VariableValueKind.Str
                                && slot.Rank <= 1
                                && slot.Dim0 >= 1)
                            {
                                long[]? dense = slot.FastDenseInt;
                                if (dense is not null)
                                {
                                    intRegs[insn.A] = dense.Length > 0 ? dense[0] : 0L;
                                    break;
                                }

                                intRegs[insn.A] = slot.ReadIntFlat(0);
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt0D(engine, fastVars, frame, insn);
                        break;

                    case OpCode.StoreStaticInt:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                local.IntArray![0] = intRegs[insn.A];
                                break;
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
                                && slot.Dim0 >= 1)
                            {
                                long val = intRegs[insn.A];
                                long[]? dense = slot.FastDenseInt;
                                if (dense is not null && dense.Length > 0)
                                {
                                    if (dense[0] != val)
                                    {
                                        slot.NotifyBeforeMutation();
                                        dense[0] = val;
                                    }

                                    break;
                                }

                                slot.WriteIntFlat(0, val);
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreInt0D(engine, fastVars, frame, insn, intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                strRegs[insn.A] = local.StrArray![0];
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr0D(engine, fastVars, frame, insn);
                        break;

                    case OpCode.StoreStaticStr:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference)
                            {
                                local.StrArray![0] = strRegs[insn.A] ?? string.Empty;
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreStr0D(engine, fastVars, frame, insn, strRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticInt1D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            long i0 = intRegs[insn.B];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                            {
                                intRegs[insn.A] = local.IntArray![(int)i0];
                                break;
                            }
                        }
                        else if (hotSlots is not null && (uint)insn.Immediate < (uint)hotSlots.Length)
                        {
                            VariableSlotStorage? slot = hotSlots[insn.Immediate];
                            if (slot is not null && slot.IsSimpleInt1D)
                            {
                                long i0 = intRegs[insn.B];
                                if ((ulong)i0 < (ulong)slot.Dim0)
                                {
                                    long[]? dense = slot.FastDenseInt;
                                    if (dense is not null)
                                    {
                                        intRegs[insn.A] = (uint)i0 < (uint)dense.Length ? dense[(int)i0] : 0L;
                                        break;
                                    }

                                    long[]?[]? pages = slot.FastIntPages;
                                    if (pages is not null)
                                    {
                                        int flat = (int)i0;
                                        long[]? page = pages[flat >> 8];
                                        intRegs[insn.A] = page is not null ? page[flat & 255] : 0L;
                                        break;
                                    }
                                }
                            }
                        }

                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt1D(engine, fastVars, frame, insn, intRegs[insn.B]);
                        break;

                    case OpCode.StoreStaticInt1D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            long i0 = intRegs[insn.B];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                            {
                                local.IntArray![(int)i0] = intRegs[insn.A];
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreInt1D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticInt2D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C]);
                        break;

                    case OpCode.StoreStaticInt2D:
                        frame.ProgramCounter = pc;
                        StoreInt2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticInt3D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D]);
                        break;

                    case OpCode.StoreStaticInt3D:
                        frame.ProgramCounter = pc;
                        StoreInt3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D], intRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr1D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            long i0 = intRegs[insn.B];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                            {
                                strRegs[insn.A] = local.StrArray![(int)i0];
                                break;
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
                                            break;
                                        }

                                        string?[]?[]? pages = slot.RawStrPages;
                                        if (pages is not null)
                                        {
                                            int flat = (int)i0;
                                            string?[]? page = pages[flat >> 8];
                                            strRegs[insn.A] = page is not null ? (page[flat & 255] ?? string.Empty) : string.Empty;
                                            break;
                                        }

                                        strRegs[insn.A] = string.Empty;
                                        break;
                                    }

                                    strRegs[insn.A] = slot.ReadStrFlat((int)i0);
                                    break;
                                }
                            }
                        }

                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr1D(engine, fastVars, frame, insn, intRegs[insn.B]);
                        break;

                    case OpCode.StoreStaticStr1D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            long i0 = intRegs[insn.B];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (ulong)i0 < (ulong)local.Dim0)
                            {
                                local.StrArray![(int)i0] = strRegs[insn.A] ?? string.Empty;
                                break;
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

                                            break;
                                        }
                                    }

                                    slot.WriteStrFlat((int)i0, norm);
                                    break;
                                }
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreStr1D(engine, fastVars, frame, insn, intRegs[insn.B], strRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr2D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C]);
                        break;

                    case OpCode.StoreStaticStr2D:
                        frame.ProgramCounter = pc;
                        StoreStr2D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], strRegs[insn.A]);
                        break;

                    case OpCode.LoadStaticStr3D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D]);
                        break;

                    case OpCode.StoreStaticStr3D:
                        frame.ProgramCounter = pc;
                        StoreStr3D(engine, fastVars, frame, insn, intRegs[insn.B], intRegs[insn.C], intRegs[insn.D], strRegs[insn.A]);
                        break;

                    case OpCode.LoadCharaInt1D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadCharaInt1D(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaInt1D:
                        frame.ProgramCounter = pc;
                        StoreCharaInt1D(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.LoadCharaInt2D:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadCharaInt2D(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaInt2D:
                        frame.ProgramCounter = pc;
                        StoreCharaInt2D(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.LoadCharaStr1D:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadCharaStr1D(engine, fastVars, fastChars, insn, intRegs);
                        break;

                    case OpCode.StoreCharaStr1D:
                        frame.ProgramCounter = pc;
                        StoreCharaStr1D(engine, fastVars, fastChars, insn, intRegs, strRegs[insn.A]);
                        break;

                    case OpCode.BindRefSlot:
                        frame.ProgramCounter = pc;
                        ExecuteBindRefSlot(engine, frame, insn, intRegs, strRegs);
                        break;

                    case OpCode.LoadRefInt:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        intRegs[insn.A] = refSlot.IntArray![idx];
                        break;
                    }

                    case OpCode.StoreRefInt:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        refSlot.IntArray![idx] = intRegs[insn.A];
                        break;
                    }

                    case OpCode.LoadRefStr:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        strRegs[insn.A] = refSlot.StrArray![idx];
                        break;
                    }

                    case OpCode.StoreRefStr:
                    {
                        FrameLocalStorage refSlot = frame.LocalSlots[insn.Immediate];
                        int idx = ComputeRefIndex(refSlot, insn, intRegs);
                        refSlot.StrArray![idx] = strRegs[insn.A] ?? string.Empty;
                        break;
                    }

                    case OpCode.LoadStaticInt1DImm:
                    {
                        int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                            {
                                intRegs[insn.A] = local.IntArray![idx0];
                                break;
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
                                    break;
                                }

                                long[]?[]? pages = slot.FastIntPages;
                                if (pages is not null)
                                {
                                    long[]? page = pages[idx0 >> 8];
                                    intRegs[insn.A] = page is not null ? page[idx0 & 255] : 0L;
                                    break;
                                }
                            }
                        }

                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = LoadInt1D(engine, fastVars, frame, insn, idx0);
                        break;
                    }

                    case OpCode.StoreStaticInt1DImm:
                    {
                        int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                            {
                                local.IntArray![idx0] = intRegs[insn.A];
                                break;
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

                                    break;
                                }

                                slot.WriteIntFlat(idx0, val);
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreInt1D(engine, fastVars, frame, insn, idx0, intRegs[insn.A]);
                        break;
                    }

                    case OpCode.LoadStaticStr1DImm:
                    {
                        int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                            {
                                strRegs[insn.A] = local.StrArray![idx0];
                                break;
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
                                        break;
                                    }

                                    string?[]?[]? pages = slot.RawStrPages;
                                    if (pages is not null)
                                    {
                                        string?[]? page = pages[idx0 >> 8];
                                        strRegs[insn.A] = page is not null ? (page[idx0 & 255] ?? string.Empty) : string.Empty;
                                        break;
                                    }

                                    strRegs[insn.A] = string.Empty;
                                    break;
                                }

                                strRegs[insn.A] = slot.ReadStrFlat(idx0);
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = LoadStr1D(engine, fastVars, frame, insn, idx0);
                        break;
                    }

                    case OpCode.StoreStaticStr1DImm:
                    {
                        int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                        if (insn.Aux == (ushort)VariableSlotOrigin.FrameLocal)
                        {
                            FrameLocalStorage local = frame.LocalSlots[insn.Immediate];
                            if (local.Scope != VariableScopeKind.Reference && local.Rank == 1 && (uint)idx0 < (uint)local.Dim0)
                            {
                                local.StrArray![idx0] = strRegs[insn.A] ?? string.Empty;
                                break;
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

                                        break;
                                    }
                                }

                                slot.WriteStrFlat(idx0, norm);
                                break;
                            }
                        }

                        frame.ProgramCounter = pc;
                        StoreStr1D(engine, fastVars, frame, insn, idx0, strRegs[insn.A]);
                        break;
                    }

                    // ---------------------------------------------------------
                    // 0x0080..0x0085: Zero-Allocation Loop & Compare-Branch Superinstructions
                    // ---------------------------------------------------------
                    case OpCode.ForInit:
                    {
                        long cur;
                        long end;
                        long step;
                        if ((insn.Aux & 1) != 0)
                        {
                            // 4-operand mode: A=cnt, B=start, C=end, D=step
                            cur = intRegs[insn.B];
                            intRegs[insn.A] = cur;
                            end = intRegs[insn.C];
                            step = intRegs[insn.D];
                        }
                        else
                        {
                            // Symmetric 3-operand mode: A=cnt (pre-loaded with start), B=end, C=step
                            cur = intRegs[insn.A];
                            end = intRegs[insn.B];
                            step = intRegs[insn.C];
                        }

                        if (!((step > 0 && cur < end) || (step < 0 && cur > end)))
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.ForStep:
                    {
                        long end = (insn.Aux & 1) != 0 ? intRegs[insn.C] : intRegs[insn.B];
                        long step = (insn.Aux & 1) != 0 ? intRegs[insn.D] : intRegs[insn.C];
                        long next = unchecked(intRegs[insn.A] + step);
                        intRegs[insn.A] = next;
                        if ((step > 0 && next < end) || (step < 0 && next > end))
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.RepeatInit:
                    {
                        long end = intRegs[insn.A];
                        frame.RepeatEnd = end;
                        SetCountFast(engine, fastVars, 0L);
                        if (end <= 0L)
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.RepeatStep:
                    {
                        long end = (insn.Aux & 1) != 0 ? intRegs[insn.A] : frame.RepeatEnd;
                        long next = unchecked(GetCountFast(engine, fastVars) + 1L);
                        SetCountFast(engine, fastVars, next);
                        if (next < end)
                        {
                            pc = insn.Immediate;
                        }

                        break;
                    }

                    case OpCode.JumpIfCmpInt:
                        if (EvaluateCmp(intRegs[insn.A], intRegs[insn.B], (CmpPredicate)insn.Aux))
                        {
                            pc = insn.Immediate;
                        }

                        break;

                    case OpCode.JumpIfCmpImm:
                        if (EvaluateCmp(intRegs[insn.A], BytecodeAbi.UnpackInt32FromRegs(insn.B, insn.C), (CmpPredicate)insn.Aux))
                        {
                            pc = insn.Immediate;
                        }

                        break;

                    case OpCode.JumpTableStr:
                    {
                        int insnPc = pc - 1;
                        if (strJumpTables.IsDefault || (uint)insn.Immediate >= (uint)strJumpTables.Length)
                        {
                            frame.ProgramCounter = pc;
                            ThrowInvalidJumpTableIndex(insn.Op, insn.Aux, insn.Immediate);
                        }

                        pc = insnPc + ResolveStringJumpRelPc(strJumpTables[insn.Immediate], strRegs[insn.A], strConstsArray);
                        break;
                    }

                    // ---------------------------------------------------------
                    // 0x0090..0x00A1: Jumps, Calls, Catch & Phase Unwinding
                    // ---------------------------------------------------------
                    case OpCode.Jump:
                        pc = insn.Immediate;
                        break;

                    case OpCode.JumpIfTrue:
                        if (intRegs[insn.A] != 0L)
                        {
                            pc = insn.Immediate;
                        }

                        break;

                    case OpCode.JumpIfFalse:
                        if (intRegs[insn.A] == 0L)
                        {
                            pc = insn.Immediate;
                        }

                        break;

                    case OpCode.JumpTable:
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
                            pc = insnPc + rel;
                        }
                        else if (insn.Aux == 1)
                        {
                            if (sparseJumpTables.IsDefault || (uint)insn.Immediate >= (uint)sparseJumpTables.Length)
                            {
                                frame.ProgramCounter = pc;
                                ThrowInvalidJumpTableIndex(insn.Op, insn.Aux, insn.Immediate);
                            }

                            pc = insnPc + ResolveSparseJumpRelPc(sparseJumpTables[insn.Immediate], intRegs[insn.A]);
                        }
                        else
                        {
                            frame.ProgramCounter = pc;
                            ThrowInvalidJumpTableMode(insn.Aux);
                        }

                        break;
                    }

                    case OpCode.CatchEnter:
                        frame.ActiveCatchTargetPc = insn.Immediate;
                        break;

                    case OpCode.CatchLeave:
                        frame.ActiveCatchTargetPc = null;
                        break;

                    case OpCode.Call:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: false, isJump: false);
                        goto ReloadFrame;

                    case OpCode.TryCall:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: true, isJump: false);
                        goto ReloadFrame;

                    case OpCode.JumpFunc:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: false, isJump: true);
                        goto ReloadFrame;

                    case OpCode.TryJumpFunc:
                        frame.ProgramCounter = pc;
                        engine.InvokeStaticCall(frame, insn, isTry: true, isJump: true);
                        goto ReloadFrame;

                    case OpCode.CallDynamic:
                        frame.ProgramCounter = pc;
                        engine.InvokeDynamicCall(frame, insn, isJump: false);
                        goto ReloadFrame;

                    case OpCode.JumpFuncDynamic:
                        frame.ProgramCounter = pc;
                        engine.InvokeDynamicCall(frame, insn, isJump: true);
                        goto ReloadFrame;

                    case OpCode.CallEventGroup:
                    {
                        frame.ProgramCounter = pc;
                        string evName = (uint)insn.Immediate < (uint)strConsts.Length
                            ? strConsts[insn.Immediate]
                            : strRegs[insn.A];
                        engine.InvokeScriptCallEvent(evName, isJump: (insn.Aux & 1) != 0);
                        goto ReloadFrame;
                    }

                    case OpCode.CallSharpPlugin:
                        frame.ProgramCounter = pc;
                        engine.InvokeSharpPlugin(frame, insn);
                        break;

                    case OpCode.CallExtension:
                        frame.ProgramCounter = pc;
                        engine.InvokeExtension(frame, insn);
                        goto ReloadFrame;

                    case OpCode.ReturnVoid:
                        frame.ProgramCounter = pc;
                        engine.CompleteCurrentFrameVoid();
                        goto ReloadFrame;

                    case OpCode.ReturnInt:
                        frame.ProgramCounter = pc;
                        engine.CompleteCurrentFrameInt(
                            insn.Aux == 1 ? insn.Immediate : intRegs[insn.A],
                            syncResultArray: !frame.IsMethodFunction);
                        goto ReloadFrame;

                    case OpCode.ReturnStr:
                        frame.ProgramCounter = pc;
                        engine.CompleteCurrentFrameStr(
                            insn.Aux == 1 ? strConsts[insn.Immediate] : (strRegs[insn.A] ?? string.Empty),
                            syncResultsArray: !frame.IsMethodFunction);
                        goto ReloadFrame;

                    // ---------------------------------------------------------
                    // 0x0104..0x0105: Hot Built-in Expression Calls
                    // ---------------------------------------------------------
                    case OpCode.BuiltinCallInt:
                        frame.ProgramCounter = pc;
                        intRegs[insn.A] = VmBuiltinExecutor.ExecuteBuiltinMethodInt(engine, frame, insn);
                        break;

                    case OpCode.BuiltinCallStr:
                        frame.ProgramCounter = pc;
                        strRegs[insn.A] = VmBuiltinExecutor.ExecuteBuiltinMethodStr(engine, frame, insn);
                        break;

                    default:
                    {
                        EngineStepStatus? coldStatus = ExecuteColdOp(engine, frame, insn, intRegs, strRegs, ref pc);
                        if (coldStatus.HasValue)
                        {
                            if (coldStatus.Value == EngineStepStatus.Running)
                            {
                                goto ReloadFrame;
                            }

                            return coldStatus.Value;
                        }

                        break;
                    }
                }
            }

            frame.ProgramCounter = pc;
        }

        return callStack.Count == 0 && !engine.SystemFlow.IsActive
            ? EngineStepStatus.Completed
            : EngineStepStatus.Yielded;
        }
        finally
        {
            engine.AccumulateStepInstructions(executed);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ResolveSparseJumpRelPc(SparseIntJumpTable table, long key)
    {
        int idx = table.Keys.AsSpan().BinarySearch(key);
        return idx >= 0 ? table.RelTargets[idx] : table.DefaultRelPc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ResolveStringJumpRelPc(StringJumpTable table, string? key, ImmutableArray<string> stringConstants) =>
        table.LookupRelPc(key ?? string.Empty, stringConstants);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidJumpTableIndex(OpCode op, ushort aux, int tableIndex) =>
        throw new IndexOutOfRangeException(EngineText.Of("diag.runtime.jump_table_index", tableIndex, op, aux));

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidJumpTableMode(ushort aux) =>
        throw new InvalidOperationException(EngineText.Of("diag.runtime.jump_table_mode", aux));
}
