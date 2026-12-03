using System.Collections.Immutable;
using Hypera.Compiler;

namespace Hypera.Bytecode;

public static partial class BytecodeVerifier
{
    private static bool VerifyInstruction(
        FunctionDescriptor fn,
        int pc,
        int fnStart,
        int fnEnd,
        Instruction insn,
        int funcCount,
        ImmutableArray<long> intConsts,
        int strConstCount,
        HashSet<int> staticSlotIds,
        Dictionary<int, VariableSlotDescriptor> frameLocalSlots,
        out string? error)
    {
        string? localError = null;
        int intRegs = fn.IntRegisterCount;
        int strRegs = fn.StrRegisterCount;
        int intConstCount = intConsts.Length;

        bool CheckInt(ushort reg, string op)
        {
            if (reg < intRegs) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): int register {op}={reg} out of bounds (IntRegisterCount={intRegs}).";
            return false;
        }

        bool CheckStr(ushort reg, string op)
        {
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
                if (frameLocalSlots.ContainsKey(slotId)) return true;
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
            if (frameLocalSlots.TryGetValue(slotId, out localDesc)) return true;
            localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): invalid frame-local SlotId {slotId}.";
            return false;
        }

        bool ok = VerifyOp();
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
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B");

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
                case OpCode.UnsignedShiftRight:
                case OpCode.LogicalAnd:
                case OpCode.LogicalOr:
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

                case OpCode.SelectInt:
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

                case OpCode.SelectStr:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckStr(insn.C, "C") && CheckStr(insn.D, "D");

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

                case OpCode.StrFormBuild:
                case OpCode.ReturnStr:
                case OpCode.BuiltinCallStr:
                case OpCode.PrintImg:
                    return CheckStr(insn.A, "A");

                case OpCode.ReturnInt:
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

                case OpCode.LoadStaticInt2D:
                case OpCode.StoreStaticInt2D:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticInt3D:
                case OpCode.StoreStaticInt3D:
                    return CheckInt(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr1D:
                case OpCode.StoreStaticStr1D:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr2D:
                case OpCode.StoreStaticStr2D:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadStaticStr3D:
                case OpCode.StoreStaticStr3D:
                    return CheckStr(insn.A, "A") && CheckInt(insn.B, "B") && CheckInt(insn.C, "C") && CheckInt(insn.D, "D") && CheckStaticOrLocalSlot(insn.Aux, insn.Immediate);

                case OpCode.LoadCharaInt1D:
                case OpCode.StoreCharaInt1D:
                    return CheckInt(insn.A, "A")
                        && CheckInt(insn.B, "B")
                        && (insn.Aux == 1 || CheckInt(insn.C, "C"))
                        && CheckStaticSlot(insn.Immediate);

                case OpCode.LoadCharaInt2D:
                case OpCode.StoreCharaInt2D:
                    return CheckInt(insn.A, "A")
                        && CheckInt(insn.B, "B")
                        && CheckInt(insn.C, "C")
                        && CheckInt(insn.D, "D")
                        && CheckStaticSlot(insn.Immediate);

                case OpCode.LoadCharaStr1D:
                case OpCode.StoreCharaStr1D:
                    return CheckStr(insn.A, "A")
                        && CheckInt(insn.B, "B")
                        && (insn.Aux == 1 || CheckInt(insn.C, "C"))
                        && (insn.Aux != 2 || CheckInt(insn.D, "D"))
                        && CheckStaticSlot(insn.Immediate);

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

                case OpCode.JumpTable:
                {
                    if (!CheckInt(insn.A, "A")) return false;
                    int tableBase = insn.Immediate;
                    int count = insn.Aux;
                    if (tableBase < 0 || tableBase > intConstCount || count > intConstCount - tableBase)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} (JumpTable): table slice [{tableBase}..+{count}) exceeds IntConstants.Length ({intConstCount}).";
                        return false;
                    }

                    for (int k = 0; k < count; k++)
                    {
                        long rawTarget = intConsts[tableBase + k];
                        if (rawTarget < fnStart || rawTarget >= fnEnd)
                        {
                            localError = $"Function '{fn.Name}' PC {pc} (JumpTable): entry[{k}] target PC {rawTarget} outside function range [{fnStart}..{fnEnd}).";
                            return false;
                        }
                    }

                    if (insn.B > 0 && !CheckPc(insn.B, "JumpTable default"))
                    {
                        return false;
                    }

                    return true;
                }

                case OpCode.Call:
                case OpCode.JumpFunc:
                {
                    if ((uint)insn.Immediate >= (uint)funcCount)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): target FunctionId {insn.Immediate} out of bounds (Functions.Length={funcCount}).";
                        return false;
                    }

                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, out localError);
                }

                case OpCode.TryCall:
                case OpCode.TryJumpFunc:
                {
                    if (insn.Immediate != -1 && (uint)insn.Immediate >= (uint)funcCount)
                    {
                        localError = $"Function '{fn.Name}' PC {pc} ({insn.Op}): target FunctionId {insn.Immediate} out of bounds (Functions.Length={funcCount}).";
                        return false;
                    }

                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, out localError);
                }

                case OpCode.CallDynamic:
                case OpCode.JumpFuncDynamic:
                {
                    ushort nameStrReg = (ushort)(insn.Immediate & 0xFFFF);
                    if (!CheckStr(nameStrReg, "Immediate(nameStrReg)")) return false;
                    return CheckUserCallWindow(fn, pc, insn, intRegs, strRegs, out localError);
                }

                case OpCode.CallEventGroup:
                case OpCode.CallSharpPlugin:
                    return (uint)insn.Immediate < (uint)strConstCount || CheckStr(insn.A, "A");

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
                case OpCode.Print:
                case OpCode.PrintLine:
                case OpCode.PrintWait:
                case OpCode.PrintSingle:
                case OpCode.PrintColumn:
                case OpCode.DrawLine:
                case OpCode.ClearLine:
                case OpCode.ReuseLastLine:
                case OpCode.HtmlPrint:
                case OpCode.PrintShape:
                case OpCode.SetAlignment:
                case OpCode.SetFont:
                case OpCode.GraphicsDrawSprite:
                case OpCode.GraphicsDrawText:
                case OpCode.GraphicsDrawRect:
                case OpCode.GraphicsCompose:
                case OpCode.SpriteCreate:
                case OpCode.DataTableOp:
                case OpCode.XmlOp:
                case OpCode.MapOp:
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
        out string? error)
    {
        error = null;
        bool isMethod = (insn.Aux & BytecodeAbi.CallIsMethodBit) != 0;
        bool expectsStr = (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) != 0;

        if (isMethod)
        {
            if (expectsStr && insn.A >= strRegs)
            {
                error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): method str return register A={insn.A} out of bounds (StrRegisterCount={strRegs}).";
                return false;
            }

            if (!expectsStr && insn.A >= intRegs)
            {
                error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): method int return register A={insn.A} out of bounds (IntRegisterCount={intRegs}).";
                return false;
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
                if (r >= intRegs)
                {
                    error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): call int arg register {r} out of bounds (IntRegisterCount={intRegs}).";
                    return false;
                }
            }
            else if (tag == CallArgTag.Str)
            {
                int r = insn.C + i;
                if (r >= strRegs)
                {
                    error = $"Function '{fn.Name}' PC {pc} ({insn.Op}): call str arg register {r} out of bounds (StrRegisterCount={strRegs}).";
                    return false;
                }
            }
        }

        return true;
    }
}
