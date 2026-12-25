using System.Collections.Immutable;
using Hypera.Compiler;

namespace Hypera.Bytecode;

public static partial class BytecodeVerifier
{
    internal const ushort KnownPrintModifierMask = 0x3FFF; // PrintModifierFlags bits 0..13
    private const ushort KnownCharaAuxMask = 0x001F;      // rankBits(0..1) | implicitChara(2..4)
    private const ushort KnownAddStoreAuxMask = 0x000F;   // origin(0..1) | isPrefix(2) | discardDst(3)

    private static bool VerifyInstruction(
        FunctionDescriptor fn,
        int pc,
        int fnStart,
        int fnEnd,
        Instruction insn,
        int funcCount,
        int importCount,
        ImmutableArray<long> intConsts,
        ImmutableArray<string> strConsts,
        ImmutableArray<DenseIntJumpTable> denseJumpTables,
        ImmutableArray<SparseIntJumpTable> sparseJumpTables,
        ImmutableArray<StringJumpTable> strJumpTables,
        HashSet<int> staticSlotIds,
        Dictionary<int, VariableSlotDescriptor>? frameLocalSlots,
        ref int requiredIntRegs,
        ref int requiredStrRegs,
        out string? error)
    {
        string? localError = null;
        int intRegs = fn.IntRegisterCount;
        int strRegs = fn.StrRegisterCount;
        int intConstCount = intConsts.Length;
        int strConstCount = strConsts.Length;
        int maxInt = requiredIntRegs;
        int maxStr = requiredStrRegs;

        bool CheckInt(ushort reg, string op)
        {
            int needed = reg + 1;
            if (needed > maxInt) maxInt = needed;
            if (reg < intRegs) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): int register {op}={reg} out of bounds (IntRegisterCount={intRegs}).";
            return false;
        }

        bool CheckStr(ushort reg, string op)
        {
            int needed = reg + 1;
            if (needed > maxStr) maxStr = needed;
            if (reg < strRegs) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): str register {op}={reg} out of bounds (StrRegisterCount={strRegs}).";
            return false;
        }

        bool CheckPc(int target, string label)
        {
            if (target >= fnStart && target < fnEnd) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): {label} target PC {target} outside function range [{fnStart}..{fnEnd}).";
            return false;
        }

        bool CheckRelPc(int relPc, string label)
        {
            long target = (long)pc + relPc;
            if (target >= fnStart && target < fnEnd) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): {label} target PC {target} (rel={relPc}) outside function range [{fnStart}..{fnEnd}).";
            return false;
        }

        bool CheckIntConst(int idx)
        {
            if ((uint)idx < (uint)intConstCount) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): IntConstants index {idx} out of bounds (Length={intConstCount}).";
            return false;
        }

        bool CheckStrConst(int idx)
        {
            if ((uint)idx < (uint)strConstCount) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): StringConstants index {idx} out of bounds (Length={strConstCount}).";
            return false;
        }

        bool CheckStaticSlot(int slotId)
        {
            if (slotId >= 0 && staticSlotIds.Contains(slotId)) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): invalid static variable SlotId {slotId}.";
            return false;
        }

        bool CheckStaticOrLocalSlot(ushort aux, int slotId)
        {
            var origin = (VariableSlotOrigin)aux;
            if (origin == VariableSlotOrigin.FrameLocal)
            {
                if (frameLocalSlots is not null && frameLocalSlots.ContainsKey(slotId)) return true;
                localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): invalid frame-local SlotId {slotId}.";
                return false;
            }

            if (origin == VariableSlotOrigin.ModuleStatic)
            {
                return CheckStaticSlot(slotId);
            }

            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): unsupported VariableSlotOrigin {aux}.";
            return false;
        }

        bool CheckFrameLocalSlot(int slotId, out VariableSlotDescriptor? localDesc)
        {
            if (frameLocalSlots is not null && frameLocalSlots.TryGetValue(slotId, out localDesc)) return true;
            localDesc = null;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): invalid frame-local SlotId {slotId}.";
            return false;
        }

        bool CheckCmpPredicate(ushort aux)
        {
            if (aux <= (ushort)CmpPredicate.Ge) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): invalid CmpPredicate {aux} (allowed: 0..5).";
            return false;
        }

        bool CheckCharaAux(ushort aux, out ImplicitCharaKind chara)
        {
            chara = BytecodeAbi.UnpackImplicitChara(aux);
            if ((aux & ~KnownCharaAuxMask) == 0 && (ushort)chara <= (ushort)ImplicitCharaKind.Assi)
            {
                return true;
            }

            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): invalid character access Aux 0x{aux:X4} (ImplicitCharaKind={(ushort)chara}).";
            return false;
        }

        bool CheckNonNegativeStatic1DIndex(ushort lo, ushort hi)
        {
            int idx0 = BytecodeAbi.UnpackInt32FromRegs(lo, hi);
            if (idx0 >= 0) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): negative immediate static 1D index {idx0}.";
            return false;
        }

        bool ok = VerifyOp();
        if (ok)
        {
            requiredIntRegs = maxInt;
            requiredStrRegs = maxStr;
        }

        error = localError;
        return ok;

        bool VerifyOp()
        {
            if (!Enum.IsDefined(insn.Op))
            {
                localError = $"Function '{fn.Name}' PC {pc}: unknown OpCode 0x{(ushort)insn.Op:X4}.";
                return false;
            }

            switch (insn.Op)
            {
                case OpCode.Nop:
                case OpCode.Halt:
                case OpCode.StrFormBegin:
                case OpCode.CatchLeave:
                case OpCode.ReturnVoid:
                case OpCode.BeginSystemPhase:
                case OpCode.YieldFrame:
                case OpCode.CbgClear:
                    return true;

                case OpCode.LoadIntImm:
                    return CheckInt(insn.A, "A");

                case OpCode.LoadIntConst:
                    return CheckInt(insn.A, "A") && CheckIntConst(insn.Immediate);

                case OpCode.LoadByRefTarget:
                {
                    var (slotId, origin, _) = BytecodeAbi.UnpackByRefTarget(insn.WideImmediate);
                    if (origin > VariableSlotOrigin.RefPassthrough)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (LoadByRefTarget): unsupported VariableSlotOrigin {(ushort)origin}.";
                        return false;
                    }

                    return CheckInt(insn.A, "A")
                        && (origin == VariableSlotOrigin.ModuleStatic ? CheckStaticSlot(slotId) : CheckFrameLocalSlot(slotId, out _));
                }

                case OpCode.LoadStrConst:
                    return CheckStr(insn.A, "A") && CheckStrConst(insn.Immediate);

                case OpCode.MoveInt:
                case OpCode.NegInt:
                case OpCode.BitNot:
                case OpCode.LogicalNot:
                case OpCode.IntToReal:
                case OpCode.RealToInt:
                case OpCode.NegReal:
                case OpCode.LogicalNotReal:
                case OpCode.GraphicsDispose:
                case OpCode.AddIntImm:
                case OpCode.MulIntImm:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B");

                case OpCode.SubIntImm:
                    if (insn.Aux > 1)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (SubIntImm): invalid Aux {insn.Aux} (expected 0 or 1).";
                        return false;
                    }

                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B");

                case OpCode.CmpIntImm:
                    return CheckCmpPredicate(insn.Aux) && CheckInt(insn.A, "A") && CheckInt(insn.B, "B");

                case OpCode.MoveStr:
                    return CheckStr(insn.A, "A") && CheckStr(insn.B, "B");

                case OpCode.AddInt:
                case OpCode.SubInt:
                case OpCode.MulInt:
                case OpCode.DivInt:
                case OpCode.ModInt:
                case OpCode.PowerInt:
                case OpCode.BitAnd:
                case OpCode.BitOr:
                case OpCode.BitXor:
                case OpCode.ShiftLeft:
                case OpCode.ShiftRight:
                case OpCode.LogicalAnd:
                case OpCode.CmpEqInt:
                case OpCode.CmpNeInt:
                case OpCode.CmpLtInt:
                case OpCode.CmpLeInt:
                case OpCode.CmpGtInt:
                case OpCode.CmpGeInt:
                case OpCode.AddReal:
                case OpCode.SubReal:
                case OpCode.MulReal:
                case OpCode.DivReal:
                case OpCode.ModReal:
                case OpCode.PowerReal:
                case OpCode.CmpEqReal:
                case OpCode.CmpNeReal:
                case OpCode.CmpLtReal:
                case OpCode.CmpLeReal:
                case OpCode.CmpGtReal:
                case OpCode.CmpGeReal:
                case OpCode.PrintBar:
                case OpCode.GraphicsClear:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C");

                case OpCode.TimesFloat:
                    return CheckInt(insn.A, "A")
                        && CheckInt(insn.B, "B")
                        && (insn.Aux != 1 || CheckInt(insn.C, "C"));

                case OpCode.GraphicsCreate:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D");

                case OpCode.ConcatStr:
                    return CheckStr(insn.A, "A") && CheckStr(insn.B, "B") && CheckStr(insn.C, "C");

                case OpCode.CmpEqStr:
                case OpCode.CmpNeStr:
                case OpCode.CmpLtStr:
                case OpCode.CmpLeStr:
                case OpCode.CmpGtStr:
                case OpCode.CmpGeStr:
                    return CheckInt(insn.A, "A") && CheckStr(insn.B, "B") && CheckStr(insn.C, "C");

                case OpCode.ToStr:
                case OpCode.RealToStr:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && (insn.Aux == 0 || CheckStr(insn.C, "C"));

                case OpCode.ToInt:
                case OpCode.DynamicEvalExprInt:
                case OpCode.DynamicGetVarInt:
                case OpCode.DynamicExistVar:
                case OpCode.SpriteDispose:
                    return CheckInt(insn.A, "A") && CheckStr(insn.B, "B");

                case OpCode.DynamicEvalExprStr:
                case OpCode.DynamicEvalStrForm:
                case OpCode.DynamicGetVarStr:
                case OpCode.DynamicSetVarStr:
                    return CheckStr(insn.A, "A") && CheckStr(insn.B, "B");

                case OpCode.DynamicSetVarInt:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B");

                case OpCode.DynamicExistVarCell:
                    return CheckInt(insn.A, "A") && CheckStr(insn.B, "B") && CheckInt(insn.C, "C");

                case OpCode.StrFormAppendLiteral:
                    return (uint)insn.Immediate < (uint)strConstCount || CheckStr(insn.A, "A");

                case OpCode.StrFormAppendInt:
                case OpCode.StrFormAppendReal:
                    return CheckInt(insn.Aux == 0xFFFE ? insn.B : insn.A, insn.Aux == 0xFFFE ? "B" : "A");

                case OpCode.StrFormAppendStr:
                    return CheckStr(insn.Aux == 0xFFFE ? insn.B : insn.A, insn.Aux == 0xFFFE ? "B" : "A");

                case OpCode.StrFormAppendFormatted:
                {
                    var fmtFlags = (StrFormFormatFlags)(insn.Aux & 0xFF);
                    bool aOk = (fmtFlags & StrFormFormatFlags.IsString) != 0
                        ? CheckStr(insn.A, "A")
                        : CheckInt(insn.A, "A");
                    return aOk && CheckInt(insn.B, "B");
                }

                case OpCode.FormatStr1:
                {
                    BytecodeAbi.UnpackFormatStr1Aux(
                        insn.Aux,
                        out FormatStr1ValueKind valKind,
                        out bool directPrint,
                        out FormatStr1PrintKind printKind);
                    if ((ushort)valKind > (ushort)FormatStr1ValueKind.Real)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): invalid FormatStr1ValueKind {(ushort)valKind}.";
                        return false;
                    }

                    if ((ushort)printKind > (ushort)FormatStr1PrintKind.HtmlPrint)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): invalid FormatStr1PrintKind {(ushort)printKind}.";
                        return false;
                    }

                    if (BytecodeAbi.PackFormatStr1Aux(valKind, directPrint, printKind) != insn.Aux)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): invalid reserved bits in Aux 0x{insn.Aux:X4}.";
                        return false;
                    }

                    if (!CheckStrConst(insn.Immediate))
                    {
                        return false;
                    }

                    int combinedLen = strConsts[insn.Immediate]?.Length ?? 0;
                    if (insn.C > combinedLen)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): prefix length C={insn.C} exceeds StringConstants[{insn.Immediate}].Length ({combinedLen}).";
                        return false;
                    }

                    if ((insn.D & ~KnownPrintModifierMask) != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): unknown PrintModifierFlags bits in D=0x{insn.D:X4}.";
                        return false;
                    }

                    var printFlags = (PrintModifierFlags)insn.D;
                    if (directPrint)
                    {
                        if ((printFlags & (PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm)) != 0)
                        {
                            localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): PrintModifierFlags ConstString/FromStrForm are not valid on FormatStr1 (D=0x{insn.D:X4}).";
                            return false;
                        }

                        if (printKind == FormatStr1PrintKind.HtmlPrint && (printFlags & PrintModifierFlags.HtmlIsland) != 0)
                        {
                            localError = $"Function '{fn.Name}' PC {pc} (FormatStr1): HtmlIsland is not supported on FormatStr1 direct HtmlPrint.";
                            return false;
                        }
                    }
                    else if (!CheckStr(insn.A, "A"))
                    {
                        return false;
                    }

                    return valKind == FormatStr1ValueKind.Str
                        ? CheckStr(insn.B, "B")
                        : CheckInt(insn.B, "B");
                }

                case OpCode.StrFormBuild:
                case OpCode.BuiltinCallStr:
                case OpCode.PrintImg:
                    return CheckStr(insn.A, "A");

                case OpCode.ReturnInt:
                    if (insn.Aux == 0)
                    {
                        return CheckInt(insn.A, "A");
                    }

                    if (insn.Aux == 1)
                    {
                        return true;
                    }

                    localError = $"Function '{fn.Name}' PC {pc} (ReturnInt): invalid Aux {insn.Aux} (expected 0 or 1).";
                    return false;

                case OpCode.ReturnStr:
                    if (insn.Aux == 0)
                    {
                        return CheckStr(insn.A, "A");
                    }

                    if (insn.Aux == 1)
                    {
                        return CheckStrConst(insn.Immediate);
                    }

                    localError = $"Function '{fn.Name}' PC {pc} (ReturnStr): invalid Aux {insn.Aux} (expected 0 or 1).";
                    return false;

                case OpCode.BuiltinCallInt:
                    return CheckInt(insn.A, "A");

                case OpCode.LoadStaticInt:
                case OpCode.StoreStaticInt:
                    return CheckInt(insn.A, "A") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr:
                case OpCode.StoreStaticStr:
                    return CheckStr(insn.A, "A") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticInt1D:
                case OpCode.StoreStaticInt1D:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticInt1DImm:
                case OpCode.StoreStaticInt1DImm:
                    return CheckInt(insn.A, "A")
                        && CheckNonNegativeStatic1DIndex(insn.C, insn.D)
                        && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.AddStoreStaticInt1DImm:
                {
                    if ((insn.Aux & ~KnownAddStoreAuxMask) != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (AddStoreStaticInt1DImm): invalid reserved bits in Aux 0x{insn.Aux:X4}.";
                        return false;
                    }

                    BytecodeAbi.UnpackAddStoreAux(insn.Aux, out VariableSlotOrigin origin, out _, out bool discardDst);
                    return (discardDst || CheckInt(insn.A, "A"))
                        && CheckNonNegativeStatic1DIndex(insn.C, insn.D)
                        && CheckStaticOrLocalSlot((ushort)origin, insn.Immediate);
                }

                case OpCode.LoadStaticInt2D:
                case OpCode.StoreStaticInt2D:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticInt3D:
                case OpCode.StoreStaticInt3D:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr1D:
                case OpCode.StoreStaticStr1D:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr1DImm:
                case OpCode.StoreStaticStr1DImm:
                    return CheckStr(insn.A, "A")
                        && CheckNonNegativeStatic1DIndex(insn.C, insn.D)
                        && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr2D:
                case OpCode.StoreStaticStr2D:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr3D:
                case OpCode.StoreStaticStr3D:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadCharaInt1D:
                case OpCode.StoreCharaInt1D:
                {
                    if (!CheckCharaAux(insn.Aux, out ImplicitCharaKind chara)) return false;
                    ushort rank = BytecodeAbi.UnpackCharaRank(insn.Aux);
                    return CheckInt(insn.A, "A")
                        && (chara != ImplicitCharaKind.Reg || CheckInt(insn.B, "B"))
                        && (rank == 1 || CheckInt(insn.C, "C"))
                        && CheckStaticSlot(insn.Immediate);
                }

                case OpCode.LoadCharaInt1DImm:
                case OpCode.StoreCharaInt1DImm:
                {
                    if (!CheckCharaAux(insn.Aux, out ImplicitCharaKind chara)) return false;
                    return CheckInt(insn.A, "A")
                        && (chara != ImplicitCharaKind.Reg || CheckInt(insn.B, "B"))
                        && CheckStaticSlot(insn.Immediate);
                }

                case OpCode.StoreCharaInt1DImmVal:
                {
                    if (!CheckCharaAux(insn.Aux, out ImplicitCharaKind chara)) return false;
                    return (chara != ImplicitCharaKind.Reg || CheckInt(insn.A, "A"))
                        && CheckStaticSlot(insn.Immediate);
                }

                case OpCode.LoadCharaInt2D:
                case OpCode.StoreCharaInt2D:
                {
                    if (!CheckCharaAux(insn.Aux, out ImplicitCharaKind chara)) return false;
                    return CheckInt(insn.A, "A")
                        && (chara != ImplicitCharaKind.Reg || CheckInt(insn.B, "B"))
                        && CheckInt(insn.C, "C")
                        && CheckInt(insn.D, "D")
                        && CheckStaticSlot(insn.Immediate);
                }

                case OpCode.LoadCharaStr1D:
                case OpCode.StoreCharaStr1D:
                {
                    if (!CheckCharaAux(insn.Aux, out ImplicitCharaKind chara)) return false;
                    ushort rank = BytecodeAbi.UnpackCharaRank(insn.Aux);
                    return CheckStr(insn.A, "A")
                        && (chara != ImplicitCharaKind.Reg || CheckInt(insn.B, "B"))
                        && (rank == 1 || CheckInt(insn.C, "C"))
                        && (rank != 2 || CheckInt(insn.D, "D"))
                        && CheckStaticSlot(insn.Immediate);
                }

                case OpCode.LoadCharaStr1DImm:
                case OpCode.StoreCharaStr1DImm:
                {
                    if (!CheckCharaAux(insn.Aux, out ImplicitCharaKind chara)) return false;
                    return CheckStr(insn.A, "A")
                        && (chara != ImplicitCharaKind.Reg || CheckInt(insn.B, "B"))
                        && CheckStaticSlot(insn.Immediate);
                }

                case OpCode.BindRefSlot:
                {
                    if (!CheckFrameLocalSlot(insn.A, out _)) return false;
                    var origin = (VariableSlotOrigin)(insn.Aux & 0xFF);
                    bool hasCharaIdx = (insn.Aux & 0x100) != 0;
                    if (origin == VariableSlotOrigin.DynamicByName)
                    {
                        return CheckStr(insn.B, "B") && (!hasCharaIdx || CheckInt(insn.C, "C"));
                    }

                    if (origin is VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough)
                    {
                        return CheckFrameLocalSlot(insn.Immediate, out _);
                    }

                    return CheckStaticSlot(insn.Immediate) && (!hasCharaIdx || CheckInt(insn.B, "B"));
                }

                case OpCode.LoadRefInt:
                case OpCode.StoreRefInt:
                {
                    if (!CheckInt(insn.A, "A") || !CheckFrameLocalSlot(insn.Immediate, out VariableSlotDescriptor? localDesc))
                    {
                        return false;
                    }

                    int dims = insn.Aux > 0 ? insn.Aux : (localDesc!.Dimensions.IsDefault ? 0 : localDesc.Dimensions.Length);
                    if (dims >= 1 && !CheckInt(insn.B, "B")) return false;
                    if (dims >= 2 && !CheckInt(insn.C, "C")) return false;
                    if (dims >= 3 && !CheckInt(insn.D, "D")) return false;
                    return true;
                }

                case OpCode.LoadRefStr:
                case OpCode.StoreRefStr:
                {
                    if (!CheckStr(insn.A, "A") || !CheckFrameLocalSlot(insn.Immediate, out VariableSlotDescriptor? localDesc))
                    {
                        return false;
                    }

                    int dims = insn.Aux > 0 ? insn.Aux : (localDesc!.Dimensions.IsDefault ? 0 : localDesc.Dimensions.Length);
                    if (dims >= 1 && !CheckInt(insn.B, "B")) return false;
                    if (dims >= 2 && !CheckInt(insn.C, "C")) return false;
                    if (dims >= 3 && !CheckInt(insn.D, "D")) return false;
                    return true;
                }

                case OpCode.ForInit:
                    return ((insn.Aux & 1) != 0
                            ? CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D")
                            : CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C"))
                        && CheckPc(insn.Immediate, "ForInit");

                case OpCode.ForStep:
                    return ((insn.Aux & 1) != 0
                            ? CheckInt(insn.A, "A") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D")
                            : CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C"))
                        && CheckPc(insn.Immediate, "ForStep");

                case OpCode.RepeatInit:
                    return CheckInt(insn.A, "A") && CheckPc(insn.Immediate, "RepeatInit");

                case OpCode.RepeatStep:
                    return ((insn.Aux & 1) == 0 || CheckInt(insn.A, "A")) && CheckPc(insn.Immediate, "RepeatStep");

                case OpCode.Jump:
                case OpCode.CatchEnter:
                case OpCode.BeginDebugGuard:
                    return CheckPc(insn.Immediate, insn.Op.ToString());

                case OpCode.JumpIfTrue:
                case OpCode.JumpIfFalse:
                    return CheckInt(insn.A, "A") && CheckPc(insn.Immediate, insn.Op.ToString());

                case OpCode.JumpIfCmpInt:
                    return CheckCmpPredicate(insn.Aux)
                        && CheckInt(insn.A, "A")
                        && CheckInt(insn.B, "B")
                        && CheckPc(insn.Immediate, "JumpIfCmpInt");

                case OpCode.JumpIfCmpImm:
                    return CheckCmpPredicate(insn.Aux)
                        && CheckInt(insn.A, "A")
                        && CheckPc(insn.Immediate, "JumpIfCmpImm");

                case OpCode.JumpTable:
                {
                    if (!CheckInt(insn.A, "A")) return false;
                    if (insn.B != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (JumpTable): unused operand B must be 0 (got {insn.B}).";
                        return false;
                    }

                    int tableIdx = insn.Immediate;
                    if (insn.Aux == 0)
                    {
                        if ((uint)tableIdx >= (uint)denseJumpTables.Length)
                        {
                            localError = $"Function '{fn.Name}' PC {pc} (JumpTable): dense table index {tableIdx} out of bounds (Length={denseJumpTables.Length}).";
                            return false;
                        }

                        DenseIntJumpTable tbl = denseJumpTables[tableIdx];
                        if (!CheckRelPc(tbl.DefaultRelPc, "JumpTable(Dense) default"))
                        {
                            return false;
                        }

                        (int min, int max) = tbl.TargetBounds;
                        return tbl.RelTargets.IsEmpty
                            || (CheckRelPc(min, "JumpTable(Dense) entry") && CheckRelPc(max, "JumpTable(Dense) entry"));
                    }

                    if (insn.Aux == 1)
                    {
                        if ((uint)tableIdx >= (uint)sparseJumpTables.Length)
                        {
                            localError = $"Function '{fn.Name}' PC {pc} (JumpTable): sparse table index {tableIdx} out of bounds (Length={sparseJumpTables.Length}).";
                            return false;
                        }

                        SparseIntJumpTable tbl = sparseJumpTables[tableIdx];
                        if (!CheckRelPc(tbl.DefaultRelPc, "JumpTable(Sparse) default"))
                        {
                            return false;
                        }

                        (int min, int max) = tbl.TargetBounds;
                        return tbl.RelTargets.IsEmpty
                            || (CheckRelPc(min, "JumpTable(Sparse) entry") && CheckRelPc(max, "JumpTable(Sparse) entry"));
                    }

                    localError = $"Function '{fn.Name}' PC {pc} (JumpTable): invalid Aux {insn.Aux} (expected 0=Dense or 1=Sparse).";
                    return false;
                }

                case OpCode.JumpTableStr:
                {
                    if (insn.Aux != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (JumpTableStr): invalid Aux {insn.Aux} (expected 0).";
                        return false;
                    }

                    if (!CheckStr(insn.A, "A")) return false;
                    int tableIdx = insn.Immediate;
                    if ((uint)tableIdx >= (uint)strJumpTables.Length)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (JumpTableStr): string table index {tableIdx} out of bounds (Length={strJumpTables.Length}).";
                        return false;
                    }

                    StringJumpTable tbl = strJumpTables[tableIdx];
                    if (!CheckRelPc(tbl.DefaultRelPc, "JumpTableStr default"))
                    {
                        return false;
                    }

                    (int min, int max) = tbl.TargetBounds;
                    return tbl.RelTargets.IsEmpty
                        || (CheckRelPc(min, "JumpTableStr entry") && CheckRelPc(max, "JumpTableStr entry"));
                }

                case OpCode.Call:
                case OpCode.JumpFunc:
                {
                    if ((uint)insn.Immediate >= (uint)funcCount)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): target FunctionId {insn.Immediate} out of bounds (Functions.Length={funcCount}).";
                        return false;
                    }

                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, ref maxInt, ref maxStr, out localError);
                }

                case OpCode.CallExtension:
                {
                    if ((uint)insn.Immediate >= (uint)importCount)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): import index {insn.Immediate} out of bounds (ExtensionImports.Length={importCount}).";
                        return false;
                    }

                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, ref maxInt, ref maxStr, out localError);
                }

                case OpCode.TryCall:
                case OpCode.TryJumpFunc:
                {
                    if (insn.Immediate != -1 && (uint)insn.Immediate >= (uint)funcCount)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): target FunctionId {insn.Immediate} out of bounds (Functions.Length={funcCount}).";
                        return false;
                    }

                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, ref maxInt, ref maxStr, out localError);
                }

                case OpCode.CallDynamic:
                case OpCode.JumpFuncDynamic:
                {
                    const int knownDynamicCallImmMask = 0xFFFF | BytecodeAbi.DynamicCallTryBit | BytecodeAbi.DynamicCallHasRefWindowBit;
                    if ((insn.Immediate & ~knownDynamicCallImmMask) != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): unknown flags in Immediate=0x{insn.Immediate:X8}.";
                        return false;
                    }

                    ushort nameStrReg = (ushort)(insn.Immediate & 0xFFFF);
                    if (!CheckStr(nameStrReg, "Immediate(nameStrReg)")) return false;
                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, ref maxInt, ref maxStr, out localError);
                }

                case OpCode.CallBase:
                {
                    const int known = 0xFFFF | BytecodeAbi.DynamicCallTryBit | BytecodeAbi.DynamicCallHasRefWindowBit;
                    if ((insn.Immediate & ~known) != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): unknown flags in Immediate=0x{insn.Immediate:X8}.";
                        return false;
                    }

                    if ((insn.Immediate & BytecodeAbi.DynamicCallTryBit) != 0 && !CheckStr((ushort)(insn.Immediate & 0xFFFF), "Immediate(nameStrReg)")) return false;
                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, ref maxInt, ref maxStr, out localError);
                }

                case OpCode.CallEventGroup:
                case OpCode.CallSharpPlugin:
                    return (uint)insn.Immediate < (uint)strConstCount || CheckStr(insn.A, "A");

                case OpCode.Print:
                case OpCode.PrintLine:
                case OpCode.PrintWait:
                case OpCode.PrintSingle:
                case OpCode.PrintColumn:
                case OpCode.ReuseLastLine:
                case OpCode.HtmlPrint:
                {
                    if ((insn.Aux & ~KnownPrintModifierMask) != 0)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): unknown PrintModifierFlags bits in Aux=0x{insn.Aux:X4}.";
                        return false;
                    }

                    var flags = (PrintModifierFlags)insn.Aux;
                    bool isConst = (flags & PrintModifierFlags.ConstString) != 0;
                    bool isFromStrForm = (flags & PrintModifierFlags.FromStrForm) != 0;
                    if (isConst && isFromStrForm)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): ConstString and FromStrForm flags are mutually exclusive.";
                        return false;
                    }

                    if (isConst)
                    {
                        if (insn.Op == OpCode.HtmlPrint
                            && (flags & PrintModifierFlags.HtmlIsland) != 0
                            && (flags & PrintModifierFlags.HtmlIslandDepthReg) == 0)
                        {
                            localError = $"Function '{fn.Name}' PC {pc} (HtmlPrint): ConstString cannot be combined with literal-depth HtmlIsland (requires HtmlIslandDepthReg).";
                            return false;
                        }

                        return CheckStrConst(insn.Immediate);
                    }

                    return true;
                }

                case OpCode.PrintButton:
                    return CheckStr(insn.A, "A")
                        && ((insn.Aux & 0x8000) != 0 ? CheckStr(insn.B, "B") : CheckInt(insn.B, "B"));

                case OpCode.SetColor:
                case OpCode.SetBgColor:
                case OpCode.SetStyle:
                    return insn.Aux == 0xFFFF || CheckInt(insn.A, "A");

                case OpCode.CbgSetGraphics:
                    return CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D");

                case OpCode.CbgSetButtonMap:
                    return CheckInt(insn.B, "B");

                case OpCode.CbgSetSprite:
                    return CheckStr(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D");

                case OpCode.AwaitMillis:
                    return (insn.Aux & 1) == 0 || CheckInt(insn.A, "A");

                case OpCode.WaitInput:
                case OpCode.DrawLine:
                case OpCode.ClearLine:
                case OpCode.PrintShape:
                case OpCode.SetAlignment:
                case OpCode.SetFont:
                case OpCode.GraphicsDrawSprite:
                case OpCode.GraphicsDrawText:
                case OpCode.GraphicsDrawRect:
                case OpCode.GraphicsCompose:
                case OpCode.SpriteCreate:
                case OpCode.AudioOp:
                case OpCode.BuiltinInstruction:
                    return true;

                default:
                    localError = $"Function '{fn.Name}' PC {pc}: unhandled OpCode '{insn.Op}'.";
                    return false;
            }
        }
    }

    private static bool CheckUserCallWindow(
        FunctionDescriptor fn,
        int pc,
        Instruction insn,
        int intRegs,
        int strRegs,
        ref int maxInt,
        ref int maxStr,
        out string? error)
    {
        error = null;
        bool isMethod = (insn.Aux & BytecodeAbi.CallIsMethodBit) != 0;
        bool expectsStr = (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) != 0;

        if (isMethod)
        {
            if (expectsStr)
            {
                if (insn.A + 1 > maxStr) maxStr = insn.A + 1;
                if (insn.A >= strRegs)
                {
                    error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): method str return register A={insn.A} out of bounds (StrRegisterCount={strRegs}).";
                    return false;
                }
            }
            else
            {
                if (insn.A + 1 > maxInt) maxInt = insn.A + 1;
                if (insn.A >= intRegs)
                {
                    error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): method int return register A={insn.A} out of bounds (IntRegisterCount={intRegs}).";
                    return false;
                }
            }
        }

        int argCount = insn.D;
        int inlineCount = Math.Min(argCount, BytecodeAbi.MaxInlineUserCallArgs);
        for (int i = 0; i < inlineCount; i++)
        {
            CallArgTag tag = BytecodeAbi.UnpackUserCallArgTag(insn.Aux, i);
            if (tag is CallArgTag.Int or CallArgTag.ByRef)
            {
                int r = insn.B + i;
                if (r + 1 > maxInt) maxInt = r + 1;
                if (r >= intRegs)
                {
                    error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): call int arg register {r} out of bounds (IntRegisterCount={intRegs}).";
                    return false;
                }
            }
            else if (tag == CallArgTag.Str)
            {
                int r = insn.C + i;
                if (r + 1 > maxStr) maxStr = r + 1;
                if (r >= strRegs)
                {
                    error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): call str arg register {r} out of bounds (StrRegisterCount={strRegs}).";
                    return false;
                }
            }
        }

        if (argCount > BytecodeAbi.MaxInlineUserCallArgs)
        {
            int lastIntReg = insn.B + (argCount * 2) - 1;
            int lastStrReg = insn.C + argCount - 1;
            if (lastIntReg + 1 > maxInt) maxInt = lastIntReg + 1;
            if (lastIntReg >= intRegs)
            {
                error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): spilled call int/tag register {lastIntReg} out of bounds (IntRegisterCount={intRegs}).";
                return false;
            }

            if (lastStrReg + 1 > maxStr) maxStr = lastStrReg + 1;
            if (lastStrReg >= strRegs)
            {
                error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): spilled call str register {lastStrReg} out of bounds (StrRegisterCount={strRegs}).";
                return false;
            }
        }

        if (argCount > 0 && BytecodeAbi.HasRefWindow(in insn))
        {
            int refBase = BytecodeAbi.GetDynamicCallRefWindowBase(insn.B, argCount);
            int lastRefReg = refBase + argCount - 1;
            if (lastRefReg + 1 > maxInt) maxInt = lastRefReg + 1;
            if (lastRefReg >= intRegs)
            {
                error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): dynamic call ref-window register {lastRefReg} out of bounds (IntRegisterCount={intRegs}).";
                return false;
            }
        }

        return true;
    }
}
