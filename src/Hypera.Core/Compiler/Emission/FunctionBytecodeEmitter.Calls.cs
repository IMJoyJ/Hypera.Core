using System.Collections.Immutable;
using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    // -------------------------------------------------------------------------
    // Built-in Method, User Call, & Dynamic Eval Emission
    // -------------------------------------------------------------------------

    public void EmitBuiltinMethodCall(BuiltinMethodCallExpr bm, ushort dstReg)
    {
        // Route explicit dynamic evaluation built-ins directly to Dynamic* opcodes!
        switch (bm.Method.Kind)
        {
            case BuiltinMethodKind.STRFORM when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicEvalStrForm, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.GETVAR when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicGetVarInt, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.GETVARS when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicGetVarStr, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.EXISTVAR when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    _module.Emit(Instruction.Reg2(OpCode.DynamicExistVar, dstReg, src));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.EXISTVAR when bm.Arguments is [ExprNode strArg, ExprNode flagArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToStrReg(strArg);
                    ushort flagReg = EmitExprToIntReg(flagArg);
                    _module.Emit(Instruction.Reg3(OpCode.DynamicExistVarCell, dstReg, src, flagReg));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.SETVAR when bm.Arguments is [ExprNode nameArg, ExprNode valArg]:
                {
                    var m = MarkTempRegs();
                    ushort nameReg = EmitExprToStrReg(nameArg);
                    if (valArg.ValueKind == VariableValueKind.Str)
                    {
                        ushort valReg = EmitExprToStrReg(valArg);
                        _module.Emit(Instruction.Reg2(OpCode.DynamicSetVarStr, nameReg, valReg));
                    }
                    else
                    {
                        ushort valReg = EmitExprToIntReg(valArg);
                        ushort realFlag = valArg.ValueKind == VariableValueKind.Real ? (ushort)1 : (ushort)0;
                        _module.Emit(Instruction.Reg2(OpCode.DynamicSetVarInt, nameReg, valReg, aux: realFlag));
                    }

                    EmitLoadIntLiteral(dstReg, 1);
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.TOSTR when bm.Arguments.Length is 1 or 2 && bm.Arguments[0] is ExprNode numArg && (bm.Arguments.Length == 1 || bm.Arguments[1] is null):
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToIntReg(numArg);
                    OpCode op = numArg.ValueKind == VariableValueKind.Real ? OpCode.RealToStr : OpCode.ToStr;
                    _module.Emit(Instruction.Reg2(op, dstReg, src, aux: 0));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.TOSTR when bm.Arguments is [ExprNode numArg, ExprNode fmtArg]:
                {
                    var m = MarkTempRegs();
                    ushort src = EmitExprToIntReg(numArg);
                    ushort fmt = EmitExprToStrReg(fmtArg);
                    OpCode op = numArg.ValueKind == VariableValueKind.Real ? OpCode.RealToStr : OpCode.ToStr;
                    _module.Emit(Instruction.Reg3(op, dstReg, src, fmt, aux: 1));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.TOINT when bm.Arguments is [ExprNode strArg]:
                {
                    var m = MarkTempRegs();
                    if (strArg.ValueKind == VariableValueKind.Real)
                    {
                        EmitIntExprInto(strArg, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.RealToInt, dstReg, dstReg));
                    }
                    else if (strArg.ValueKind == VariableValueKind.Int)
                    {
                        EmitIntExprInto(strArg, dstReg);
                    }
                    else
                    {
                        ushort src = EmitExprToStrReg(strArg);
                        _module.Emit(Instruction.Reg2(OpCode.ToInt, dstReg, src));
                    }

                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.POWER when bm.Arguments is [ExprNode bArg, ExprNode eArg]:
                {
                    var m = MarkTempRegs();
                    ushort bReg = EmitExprToIntReg(bArg);
                    ushort eReg = EmitExprToIntReg(eArg);
                    OpCode op = bm.ValueKind == VariableValueKind.Real ? OpCode.PowerReal : OpCode.PowerInt;
                    _module.Emit(Instruction.Reg3(op, dstReg, bReg, eReg));
                    ReleaseTempRegs(m);
                    return;
                }

            case BuiltinMethodKind.GETBIT when IsOptimized
                && bm.Arguments is [ExprNode valArg, IntLiteralExpr { Value: >= 0L and <= 63L } bitLit]
                && valArg.ValueKind == VariableValueKind.Int:
                {
                    var m = MarkTempRegs();
                    EmitIntExprInto(valArg, dstReg);
                    ushort tmpReg = AllocateIntReg();
                    if (tmpReg == dstReg)
                    {
                        tmpReg = AllocateIntReg();
                    }

                    if (bitLit.Value != 0L)
                    {
                        EmitLoadIntLiteral(tmpReg, bitLit.Value);
                        _module.Emit(Instruction.Reg3(OpCode.ShiftRight, dstReg, dstReg, tmpReg));
                    }

                    EmitLoadIntLiteral(tmpReg, 1L);
                    _module.Emit(Instruction.Reg3(OpCode.BitAnd, dstReg, dstReg, tmpReg));
                    ReleaseTempRegs(m);
                    return;
                }
        }

        if (bm.Method.Kind == BuiltinMethodKind.HPR_HASINSTR && bm.Arguments is [ExprNode asked])
        {
            UseExtensionNamedBy(asked);
        }

        // Determine matching overload so ByRef arguments are tagged as CallArgTag.ByRef
        MethodOverloadSpec? matchedOv = bm.MatchedOverload;
        if (matchedOv is null)
        {
            foreach (MethodOverloadSpec ov in bm.Method.Overloads)
            {
                if (bm.Arguments.Length >= ov.MinArgs && (ov.IsVariadic || bm.Arguments.Length <= ov.ParameterKinds.Length))
                {
                    matchedOv = ov;
                    break;
                }
            }
        }

        var mark = MarkTempRegs();
        bool useCharaElem = bm.Method.Kind is BuiltinMethodKind.CMATCH
            or BuiltinMethodKind.SUMCARRAY
            or BuiltinMethodKind.MAXCARRAY
            or BuiltinMethodKind.MINCARRAY
            or BuiltinMethodKind.INRANGECARRAY
            or BuiltinMethodKind.FINDCHARA
            or BuiltinMethodKind.FINDLASTCHARA;
        PrepareCallArgumentWindow(
            bm.Arguments,
            argIdx => matchedOv is not null && IsRefParamAt(matchedOv, argIdx),
            BytecodeAbi.MaxInlineBuiltinArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags,
            byRefUsesCharaElementSubscript: useCharaElem);

        ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
        OpCode callOp = bm.Method.ReturnKind == VariableValueKind.Str ? OpCode.BuiltinCallStr : OpCode.BuiltinCallInt;
        BuiltinMethodKind emittedKind = bm.Method.Kind == BuiltinMethodKind.RAND && _module.Symbols.Options.UseNewRandom
            ? BuiltinMethodKind.RandNew
            : bm.Method.Kind;
        _module.Emit(Instruction.Reg4(callOp, dstReg, intBase, strBase, (ushort)bm.Arguments.Length, (int)emittedKind, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitBuiltinInstruction(
        BuiltinInstructionKind kind,
        IReadOnlyList<ExprNode?> args,
        Func<int, bool>? isByRefAt = null)
    {
        var mark = MarkTempRegs();
        PrepareCallArgumentWindow(
            args,
            isByRefAt ?? (static _ => false),
            BytecodeAbi.MaxInlineBuiltinArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags,
            byRefUsesCharaElementSubscript: kind == BuiltinInstructionKind.CVARSET);

        ushort aux = BytecodeAbi.PackBuiltinArgTags(tags);
        _module.Emit(Instruction.Reg4(OpCode.BuiltinInstruction, 0, intBase, strBase, (ushort)args.Count, (int)kind, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitUserCall(
        int targetFunctionId,
        ImmutableArray<ExprNode?> args,
        ushort dstReturnReg,
        bool expectsStr,
        bool isMethodCall,
        bool isTry,
        bool isJump,
        Action? beforeCall = null)
    {
        // Left-out arguments at the end are no arguments, in every profile: HPR_ARGCOUNT counts what a call passes.
        args = TrimTrailingNullArgs(args);

        UserFunctionSymbol? targetSym = targetFunctionId >= 0 && targetFunctionId < _module.Symbols.AllFunctions.Count
            ? _module.Symbols.AllFunctions[targetFunctionId]
            : null;

        var mark = MarkTempRegs();
        PrepareCallArgumentWindow(
            args,
            argIdx => targetSym is not null && argIdx < targetSym.Parameters.Count && targetSym.Parameters[argIdx].TargetVariable.Variable.IsByRef,
            BytecodeAbi.MaxInlineUserCallArgs,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags);

        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStr, isMethodCall);
        OpCode op = isJump
            ? (isTry ? OpCode.TryJumpFunc : OpCode.JumpFunc)
            : (isTry ? OpCode.TryCall : OpCode.Call);

        beforeCall?.Invoke();
        _module.Emit(Instruction.Reg4(op, dstReturnReg, intBase, strBase, (ushort)args.Length, targetFunctionId, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitDynamicUserCall(
        ExprNode funcNameExpr,
        ImmutableArray<ExprNode?> args,
        ushort dstReturnReg,
        bool expectsStr,
        bool isMethodCall,
        bool isTry,
        bool isJump,
        Action? beforeCall = null)
    {
        args = TrimTrailingNullArgs(args);

        var mark = MarkTempRegs();
        ushort nameStrReg = EmitExprToStrReg(funcNameExpr);
        PrepareDynamicUserCallArgumentWindow(
            args,
            out ushort intBase,
            out ushort strBase,
            out CallArgTag[] tags,
            out bool hasRefWindow);

        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStr, isMethodCall);
        int imm = nameStrReg
            | (isTry ? BytecodeAbi.DynamicCallTryBit : 0)
            | (hasRefWindow ? BytecodeAbi.DynamicCallHasRefWindowBit : 0);
        OpCode op = isJump ? OpCode.JumpFuncDynamic : OpCode.CallDynamic;
        beforeCall?.Invoke();
        _module.Emit(Instruction.Reg4(op, dstReturnReg, intBase, strBase, (ushort)args.Length, imm, aux));
        ReleaseTempRegs(mark);
    }

    public void EmitCallBase(ExprNode? newName, ImmutableArray<ExprNode?> args)
    {
        args = TrimTrailingNullArgs(args);
        var mark = MarkTempRegs();
        int imm = newName is null ? 0 : EmitExprToStrReg(newName) | BytecodeAbi.DynamicCallTryBit;
        PrepareDynamicUserCallArgumentWindow(args, out ushort intBase, out ushort strBase, out CallArgTag[] tags, out bool hasRefWindow);
        _module.Emit(Instruction.Reg4(
            OpCode.CallBase, 0, intBase, strBase, (ushort)args.Length,
            imm | (hasRefWindow ? BytecodeAbi.DynamicCallHasRefWindowBit : 0),
            BytecodeAbi.PackUserCallAux(tags, expectsStringReturn: false, isMethodCall: false)));
        ReleaseTempRegs(mark);
    }

    private static bool CanBeDynamicByRefCandidate(VariableAccessExpr va)
    {
        ResolvedVariable v = va.Variable;
        if (v.IsConst || v.IsReadOnly || v.IsCalc || v.ArrayRank <= 0)
        {
            return false;
        }

        // Bare array references (1D/2D/3D/Chara) are always ByRef-capable.
        if (va.IsBareArrayReference)
        {
            return true;
        }

        // For explicit subscripts, allow 1D non-chara (e.g. LOCAL:0) and CharaData 1D/2D (e.g. CFLAG:0 / CFLAG:0:0),
        // matching static CALL ByRef behavior, while keeping subscripted 2D/3D non-chara element reads (MAT:1:2) scalar-only.
        return v.ArrayRank == 1 || v.IsCharaData;
    }

    private static bool IsBareOnlyDynamicByRef(VariableAccessExpr va) =>
        va.IsBareArrayReference
        && va.Subscripts.Length == 0
        && (va.Variable.ArrayRank >= 2 || va.Variable.IsCharaData);

    private void PrepareDynamicUserCallArgumentWindow(
        IReadOnlyList<ExprNode?> args,
        out ushort intBase,
        out ushort strBase,
        out CallArgTag[] tags,
        out bool hasRefWindow)
    {
        int count = args.Count;
        tags = count == 0 ? [] : new CallArgTag[count];
        hasRefWindow = false;
        if (count == 0)
        {
            intBase = 0;
            strBase = 0;
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (args[i] is VariableAccessExpr va && CanBeDynamicByRefCandidate(va) && !IsBareOnlyDynamicByRef(va))
            {
                hasRefWindow = true;
                break;
            }
        }

        bool spillTags = count > BytecodeAbi.MaxInlineUserCallArgs;
        int intWindowLen = count * (1 + (spillTags ? 1 : 0) + (hasRefWindow ? 1 : 0));
        intBase = AllocateContiguousIntRegs(intWindowLen);
        strBase = AllocateContiguousStrRegs(count);
        int refBase = hasRefWindow ? BytecodeAbi.GetDynamicCallRefWindowBase(intBase, count) : 0;

        for (int i = 0; i < count; i++)
        {
            ExprNode? arg = args[i];
            if (arg is null)
            {
                tags[i] = CallArgTag.Omitted;
                if (hasRefWindow)
                {
                    EmitLoadIntLiteral((ushort)(refBase + i), BytecodeAbi.NoDynamicByRefTarget);
                }
            }
            else if (arg is VariableAccessExpr pureRefVa && IsBareOnlyDynamicByRef(pureRefVa) && CanBeDynamicByRefCandidate(pureRefVa))
            {
                tags[i] = CallArgTag.ByRef;
                EmitByRefVariableInto(pureRefVa, (ushort)(intBase + i), useCharaElementSubscript: false);
                if (hasRefWindow)
                {
                    EmitLoadIntLiteral((ushort)(refBase + i), BytecodeAbi.NoDynamicByRefTarget);
                }
            }
            else if (hasRefWindow && arg is VariableAccessExpr dualVa && CanBeDynamicByRefCandidate(dualVa))
            {
                EmitDualDynamicArgInto(dualVa, (ushort)(intBase + i), (ushort)(strBase + i), (ushort)(refBase + i), out tags[i]);
            }
            else if (arg.ValueKind == VariableValueKind.Str)
            {
                tags[i] = CallArgTag.Str;
                EmitStrExprInto(arg, (ushort)(strBase + i));
                if (hasRefWindow)
                {
                    EmitLoadIntLiteral((ushort)(refBase + i), BytecodeAbi.NoDynamicByRefTarget);
                }
            }
            else
            {
                tags[i] = CallArgTag.Int;
                EmitIntExprInto(arg, (ushort)(intBase + i));
                if (hasRefWindow)
                {
                    EmitLoadIntLiteral((ushort)(refBase + i), BytecodeAbi.NoDynamicByRefTarget);
                }
            }

            if (spillTags)
            {
                EmitLoadIntLiteral((ushort)(intBase + count + i), (long)tags[i]);
            }
        }
    }

    private void EmitDualDynamicArgInto(
        VariableAccessExpr dualVa,
        ushort intDstReg,
        ushort strDstReg,
        ushort refDstReg,
        out CallArgTag tag)
    {
        ResolveByRefSlot(dualVa.Variable, out int slotId, out VariableSlotOrigin origin);

        if (!dualVa.Variable.IsCharaData)
        {
            if (dualVa.ValueKind == VariableValueKind.Str)
            {
                tag = CallArgTag.Str;
                EmitStrExprInto(dualVa, strDstReg);
            }
            else
            {
                tag = CallArgTag.Int;
                EmitIntExprInto(dualVa, intDstReg);
            }

            // Non-chara ByRef binding ignores fixedIdx0, so never re-evaluate any subscript expression.
            EmitLoadByRefTarget(refDstReg, slotId, origin);
            return;
        }

        ExprNode? charaSub = SelectByRefIndexExpr(dualVa, useCharaElementSubscript: false);
        if (charaSub is null || charaSub is IntLiteralExpr)
        {
            if (dualVa.ValueKind == VariableValueKind.Str)
            {
                tag = CallArgTag.Str;
                EmitStrExprInto(dualVa, strDstReg);
            }
            else
            {
                tag = CallArgTag.Int;
                EmitIntExprInto(dualVa, intDstReg);
            }

            int fixedIdx0 = charaSub is IntLiteralExpr c0 ? (int)c0.Value : -1;
            EmitLoadByRefTarget(refDstReg, slotId, origin, fixedIdx0);
            return;
        }

        // Dynamic CharaData subscript: evaluate subscripts ONCE for both the scalar snapshot and the ByRef target!
        var subMark = MarkTempRegs();
        EmitSubscriptRegs(dualVa.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        if (dualVa.ValueKind == VariableValueKind.Str)
        {
            tag = CallArgTag.Str;
            EmitResolvedLoadStr(dualVa.Variable, strDstReg, dualVa.Subscripts.Length, s0, s1, s2);
        }
        else
        {
            tag = CallArgTag.Int;
            EmitResolvedLoadInt(dualVa.Variable, intDstReg, dualVa.Subscripts.Length, s0, s1, s2);
        }

        EmitDynamicByRefSubscriptPack(slotId, origin, s0, refDstReg);
        ReleaseTempRegs(subMark);
    }

    private static ImmutableArray<ExprNode?> TrimTrailingNullArgs(ImmutableArray<ExprNode?> args)
    {
        int len = args.Length;
        while (len > 0 && args[len - 1] is null)
        {
            len--;
        }

        if (len == args.Length)
        {
            return args;
        }

        return len == 0 ? [] : args.RemoveRange(len, args.Length - len);
    }

    public void PrepareCallArgumentWindow(
        IReadOnlyList<ExprNode?> args,
        Func<int, bool> isByRefAt,
        int maxInlineTags,
        out ushort intBase,
        out ushort strBase,
        out CallArgTag[] tags,
        bool byRefUsesCharaElementSubscript = false)
    {
        int count = args.Count;
        tags = count == 0 ? [] : new CallArgTag[count];
        if (count == 0)
        {
            intBase = 0;
            strBase = 0;
            return;
        }

        bool spillTags = count > maxInlineTags;
        int intWindowLen = spillTags ? count * 2 : count;
        intBase = AllocateContiguousIntRegs(intWindowLen);
        strBase = AllocateContiguousStrRegs(count);

        for (int i = 0; i < count; i++)
        {
            ExprNode? arg = args[i];
            if (arg is null)
            {
                tags[i] = CallArgTag.Omitted;
            }
            else if (isByRefAt(i) && arg is VariableAccessExpr refVa)
            {
                tags[i] = CallArgTag.ByRef;
                EmitByRefVariableInto(refVa, (ushort)(intBase + i), byRefUsesCharaElementSubscript);
            }
            else if (arg.ValueKind == VariableValueKind.Str)
            {
                tags[i] = CallArgTag.Str;
                EmitStrExprInto(arg, (ushort)(strBase + i));
            }
            else
            {
                tags[i] = CallArgTag.Int;
                EmitIntExprInto(arg, (ushort)(intBase + i));
            }

            if (spillTags)
            {
                EmitLoadIntLiteral((ushort)(intBase + count + i), (long)tags[i]);
            }
        }
    }

    private static ExprNode? SelectByRefIndexExpr(VariableAccessExpr va, bool useCharaElementSubscript)
    {
        if (va.IsBareArrayReference || va.Subscripts.Length == 0)
        {
            return null;
        }

        if (useCharaElementSubscript && va.Variable.IsCharaData)
        {
            return va.Variable.ArrayRank >= 1 && va.Subscripts.Length >= 2
                ? va.Subscripts[1]
                : null;
        }

        return va.Subscripts[0];
    }

    private void ResolveByRefSlot(ResolvedVariable v, out int slotId, out VariableSlotOrigin origin)
    {
        if (v.IsByRef && _localSlotMap.TryGetValue(v, out int refIdx))
        {
            slotId = refIdx;
            origin = VariableSlotOrigin.RefPassthrough;
        }
        else if (_localSlotMap.TryGetValue(v, out int localIdx))
        {
            slotId = localIdx;
            origin = VariableSlotOrigin.FrameLocal;
        }
        else
        {
            slotId = v.SlotId;
            origin = VariableSlotOrigin.ModuleStatic;
        }
    }

    private void EmitByRefVariableInto(VariableAccessExpr va, ushort dstReg, bool useCharaElementSubscript)
    {
        ResolveByRefSlot(va.Variable, out int slotId, out VariableSlotOrigin origin);

        ExprNode? subExpr = SelectByRefIndexExpr(va, useCharaElementSubscript);
        if (subExpr is null)
        {
            EmitLoadByRefTarget(dstReg, slotId, origin);
            return;
        }

        if (subExpr is IntLiteralExpr c0)
        {
            EmitLoadByRefTarget(dstReg, slotId, origin, (int)c0.Value);
            return;
        }

        // Dynamic ByRef subscript (e.g. VARSET TEQUIP:LOCAL:0, 0 / VARSET DOWNBASE:キャラ_ID:0, 0 /
        // MATCH(CFLAG:LOCAL:0, 1) / CMATCH(CFLAG:IDX, 1)): pack runtime index into bits 40..63.
        var mark = MarkTempRegs();
        EmitIntExprInto(subExpr, dstReg);
        EmitDynamicByRefSubscriptPack(slotId, origin, dstReg, dstReg);
        ReleaseTempRegs(mark);
    }

    private void EmitDynamicByRefSubscriptPack(int slotId, VariableSlotOrigin origin, ushort subReg, ushort dstReg)
    {
        var mark = MarkTempRegs();
        ushort tmp = AllocateIntReg();
        EmitLoadIntLiteral(tmp, 1L);
        _module.Emit(Instruction.Reg3(OpCode.AddInt, dstReg, subReg, tmp));
        EmitLoadIntLiteral(tmp, 0xFF_FFFFL);
        _module.Emit(Instruction.Reg3(OpCode.BitAnd, dstReg, dstReg, tmp));
        EmitLoadIntLiteral(tmp, 40L);
        _module.Emit(Instruction.Reg3(OpCode.ShiftLeft, dstReg, dstReg, tmp));
        EmitLoadByRefTarget(tmp, slotId, origin);
        _module.Emit(Instruction.Reg3(OpCode.BitOr, dstReg, dstReg, tmp));
        ReleaseTempRegs(mark);
    }

    /// <summary>
    /// By-reference targets get their own opcode so that every static slot number in an instruction stream
    /// can be recognised, and rewritten, from the opcode alone.
    /// </summary>
    private void EmitLoadByRefTarget(ushort dstReg, int slotId, VariableSlotOrigin origin, int fixedIndex0 = -1) =>
        _module.Emit(Instruction.FromWideImmediate(
            OpCode.LoadByRefTarget,
            dstReg,
            BytecodeAbi.PackByRefTarget(slotId, origin, fixedIndex0)));

    private static bool IsRefParamAt(MethodOverloadSpec ov, int idx)
    {
        MethodParamKind pk = idx < ov.ParameterKinds.Length
            ? ov.ParameterKinds[idx]
            : ov.VariadicPairsKeyAndValue && ov.ParameterKinds.Length >= 2
                ? ov.ParameterKinds[ov.ParameterKinds.Length - 2 + ((idx - (ov.ParameterKinds.Length - 2)) % 2)]
                : ov.ParameterKinds[^1];

        return pk is MethodParamKind.CharaVar
            or MethodParamKind.RefInt1D or MethodParamKind.RefInt2D or MethodParamKind.RefInt3D or MethodParamKind.RefIntAny
            or MethodParamKind.RefStr or MethodParamKind.RefStr1D
            or MethodParamKind.RefAny1D or MethodParamKind.RefAnyArray
            or MethodParamKind.RefIntScalar;
    }
}
