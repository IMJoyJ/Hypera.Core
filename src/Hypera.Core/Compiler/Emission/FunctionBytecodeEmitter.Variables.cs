using System.Collections.Immutable;
using Hypera.Bytecode;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    // -------------------------------------------------------------------------
    // Variable Load / Store / IncDec Emission
    // -------------------------------------------------------------------------

    private bool CanLower1DZeroTo0D(VariableAccessExpr va)
    {
        if (!IsOptimized)
        {
            return false;
        }

        ResolvedVariable v = va.Variable;
        return !v.IsByRef
            && !v.IsCharaData
            && !v.IsCalc
            && v.Scope != VariableScopeKind.Reference
            && v.ArrayRank == 1
            && !v.Dimensions.IsDefaultOrEmpty
            && v.Dimensions[0] >= 1
            && va.Subscripts is [IntLiteralExpr { Value: 0L }];
    }

    private bool TryFoldStaticLineBuiltin(VariableAccessExpr va, out long lineNo)
    {
        if (va.Variable.IsCalc
            && va.Subscripts.Length == 0
            && va.Variable.Name.Equals("__LINE__", StringComparison.OrdinalIgnoreCase)
            && va.Span.StartLine > 0)
        {
            lineNo = va.Span.StartLine;
            return true;
        }

        lineNo = 0L;
        return false;
    }

    private bool TryFoldStaticFileBuiltin(VariableAccessExpr va, out string? displayName)
    {
        if (va.Variable.IsCalc
            && va.Subscripts.Length == 0
            && va.Variable.Name.Equals("__FILE__", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(_fn.FilePath))
        {
            displayName = Path.GetFileName(_fn.FilePath);
            return true;
        }

        displayName = null;
        return false;
    }

    internal bool TryGetImplicitCharaKind(ExprNode expr, out ImplicitCharaKind kind)
    {
        if (IsOptimized
            && expr is VariableAccessExpr va
            && !va.Variable.IsByRef
            && !va.Variable.IsCalc
            && !va.Variable.IsCharaData
            && va.Variable.Scope != VariableScopeKind.Reference
            && !_localSlotMap.ContainsKey(va.Variable)
            && (va.Subscripts.Length == 0 || va.Subscripts is [IntLiteralExpr { Value: 0L }]))
        {
            int slotId = va.Variable.SlotId;
            if (slotId >= 0)
            {
                if (slotId == _module.TargetSlotId) { kind = ImplicitCharaKind.Target; return true; }
                if (slotId == _module.MasterSlotId) { kind = ImplicitCharaKind.Master; return true; }
                if (slotId == _module.PlayerSlotId) { kind = ImplicitCharaKind.Player; return true; }
                if (slotId == _module.AssiSlotId) { kind = ImplicitCharaKind.Assi; return true; }
            }
        }

        kind = ImplicitCharaKind.Reg;
        return false;
    }

    public static bool IsPureCannotMutateImplicitChara(ExprNode? expr)
    {
        switch (expr)
        {
            case null:
            case IntLiteralExpr:
            case RealLiteralExpr:
            case StrLiteralExpr:
                return true;

            case CastExpr c:
                return IsPureCannotMutateImplicitChara(c.Operand);

            case UnaryExpr u:
                return IsPureCannotMutateImplicitChara(u.Operand);

            case BinaryExpr b:
                return IsPureCannotMutateImplicitChara(b.Left) && IsPureCannotMutateImplicitChara(b.Right);

            case TernaryExpr t:
                for (ExprNode rest = t; ; )
                {
                    if (rest is not TernaryExpr arm)
                    {
                        return IsPureCannotMutateImplicitChara(rest);
                    }

                    if (!IsPureCannotMutateImplicitChara(arm.Condition) || !IsPureCannotMutateImplicitChara(arm.TrueExpr))
                    {
                        return false;
                    }

                    rest = arm.FalseExpr;
                }

            case ChainExpr chain:
                return IsPureCannotMutateImplicitChara(chain.First) && chain.Steps.TrueForAll(IsPureCannotMutateImplicitChara);

            case ChainValueExpr:
                return true;

            case VariableAccessExpr va:
                if (va.Variable.IsCalc)
                {
                    return false;
                }

                for (int i = 0; i < va.Subscripts.Length; i++)
                {
                    if (!IsPureCannotMutateImplicitChara(va.Subscripts[i]))
                    {
                        return false;
                    }
                }

                return true;

            case StrFormExpr sf:
                for (int i = 0; i < sf.Segments.Length; i++)
                {
                    switch (sf.Segments[i])
                    {
                        case LiteralFormSegment:
                            break;

                        case ValueFormSegment v:
                            if (!IsPureCannotMutateImplicitChara(v.Value) || !IsPureCannotMutateImplicitChara(v.Width))
                            {
                                return false;
                            }

                            break;

                        case ConditionalFormSegment c:
                            if (!IsPureCannotMutateImplicitChara(c.Condition)
                                || !IsPureCannotMutateImplicitChara(c.TrueBranch)
                                || !IsPureCannotMutateImplicitChara(c.FalseBranch))
                            {
                                return false;
                            }

                            break;

                        default:
                            return false;
                    }
                }

                return true;

            default:
                return false;
        }
    }

    private bool TryGetStatic1DImmIndex(VariableAccessExpr va, out int idx0)
    {
        if (IsOptimized
            && va.Subscripts.Length == 1
            && va.Variable is { IsByRef: false, IsCharaData: false, IsCalc: false, ArrayRank: 1 } v
            && v.Scope != VariableScopeKind.Reference
            && TryGetStaticIntLiteral(va.Subscripts[0], out long raw)
            && raw is >= 0L and <= int.MaxValue)
        {
            idx0 = (int)raw;
            return true;
        }

        idx0 = 0;
        return false;
    }

    private void ResolveStaticSlot(ResolvedVariable v, out int slot, out ushort originAux)
    {
        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        slot = isFrameLocal ? frameIdx : v.SlotId;
        originAux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;
    }

    private bool TryEmitOptimizedCharaAccess(VariableAccessExpr va, ushort valReg, bool isStore, bool isStr)
    {
        ResolvedVariable v = va.Variable;
        if (!IsOptimized || !v.IsCharaData || v.IsByRef || v.IsCalc || va.Subscripts.Length == 0)
        {
            return false;
        }

        var mark = MarkTempRegs();
        if (v.ArrayRank == 0 && va.Subscripts.Length == 1)
        {
            bool isImplicit = TryGetImplicitCharaKind(va.Subscripts[0], out ImplicitCharaKind imp);
            ushort charaReg = isImplicit ? (ushort)0 : EmitExprToIntReg(va.Subscripts[0]);
            OpCode op = isStore
                ? (isStr ? OpCode.StoreCharaStr1DImm : OpCode.StoreCharaInt1DImm)
                : (isStr ? OpCode.LoadCharaStr1DImm : OpCode.LoadCharaInt1DImm);
            _module.Emit(Instruction.Reg3(op, valReg, charaReg, 0, v.SlotId, BytecodeAbi.PackCharaAux(1, imp)));
            ReleaseTempRegs(mark);
            return true;
        }

        if (v.ArrayRank == 1 && va.Subscripts.Length == 2)
        {
            if (TryGetStaticIntLiteral(va.Subscripts[1], out long elemRaw)
                && elemRaw is >= 0L and <= ushort.MaxValue)
            {
                bool isImplicit = TryGetImplicitCharaKind(va.Subscripts[0], out ImplicitCharaKind imp);
                ushort charaReg = isImplicit ? (ushort)0 : EmitExprToIntReg(va.Subscripts[0]);
                OpCode op = isStore
                    ? (isStr ? OpCode.StoreCharaStr1DImm : OpCode.StoreCharaInt1DImm)
                    : (isStr ? OpCode.LoadCharaStr1DImm : OpCode.LoadCharaInt1DImm);
                _module.Emit(Instruction.Reg3(op, valReg, charaReg, (ushort)elemRaw, v.SlotId, BytecodeAbi.PackCharaAux(0, imp)));
                ReleaseTempRegs(mark);
                return true;
            }

            if (IsPureCannotMutateImplicitChara(va.Subscripts[1])
                && TryGetImplicitCharaKind(va.Subscripts[0], out ImplicitCharaKind dynImp))
            {
                ushort elemReg = EmitExprToIntReg(va.Subscripts[1]);
                OpCode op = isStore
                    ? (isStr ? OpCode.StoreCharaStr1D : OpCode.StoreCharaInt1D)
                    : (isStr ? OpCode.LoadCharaStr1D : OpCode.LoadCharaInt1D);
                _module.Emit(Instruction.Reg3(op, valReg, 0, elemReg, v.SlotId, BytecodeAbi.PackCharaAux(0, dynImp)));
                ReleaseTempRegs(mark);
                return true;
            }

            ReleaseTempRegs(mark);
            return false;
        }

        if (v.ArrayRank == 2
            && va.Subscripts.Length == 3
            && IsPureCannotMutateImplicitChara(va.Subscripts[1])
            && IsPureCannotMutateImplicitChara(va.Subscripts[2])
            && TryGetImplicitCharaKind(va.Subscripts[0], out ImplicitCharaKind imp2D))
        {
            ushort s1 = EmitExprToIntReg(va.Subscripts[1]);
            ushort s2 = EmitExprToIntReg(va.Subscripts[2]);
            OpCode op = isStore
                ? (isStr ? OpCode.StoreCharaStr1D : OpCode.StoreCharaInt2D)
                : (isStr ? OpCode.LoadCharaStr1D : OpCode.LoadCharaInt2D);
            _module.Emit(Instruction.Reg4(op, valReg, 0, s1, s2, v.SlotId, BytecodeAbi.PackCharaAux(2, imp2D)));
            ReleaseTempRegs(mark);
            return true;
        }

        ReleaseTempRegs(mark);
        return false;
    }

    public bool TryEmitStoreCharaInt1DImmVal(VariableAccessExpr va, ExprNode rhsExpr)
    {
        ResolvedVariable v = va.Variable;
        if (!IsOptimized
            || va.ValueKind != VariableValueKind.Int
            || v is not { IsCharaData: true, IsByRef: false, IsCalc: false, IsConst: false, IsReadOnly: false, ValueKind: VariableValueKind.Int }
            || !TryGetStaticIntLiteral(rhsExpr, out long rhsVal)
            || rhsVal is < short.MinValue or > short.MaxValue)
        {
            return false;
        }

        ushort rankBits;
        ushort elem;
        if (v.ArrayRank == 0 && va.Subscripts.Length == 1)
        {
            rankBits = 1;
            elem = 0;
        }
        else if (v.ArrayRank == 1
            && va.Subscripts.Length == 2
            && TryGetStaticIntLiteral(va.Subscripts[1], out long elemRaw)
            && elemRaw is >= 0L and <= ushort.MaxValue)
        {
            rankBits = 0;
            elem = (ushort)elemRaw;
        }
        else
        {
            return false;
        }

        var mark = MarkTempRegs();
        bool isImplicit = TryGetImplicitCharaKind(va.Subscripts[0], out ImplicitCharaKind imp);
        ushort charaReg = isImplicit ? (ushort)0 : EmitExprToIntReg(va.Subscripts[0]);
        // ABI: A = charaReg (0 if implicit != Reg), B = i16 val, C = u16 elem, Imm = slotId.
        _module.Emit(Instruction.Reg3(
            OpCode.StoreCharaInt1DImmVal,
            charaReg,
            unchecked((ushort)(short)rhsVal),
            elem,
            v.SlotId,
            BytecodeAbi.PackCharaAux(rankBits, imp)));
        ReleaseTempRegs(mark);
        return true;
    }

    public bool TryEmitAddStoreStaticInt1DImm(
        VariableAccessExpr va,
        short delta,
        bool isPrefix,
        bool discardDst,
        ushort dstReg)
    {
        ResolvedVariable v = va.Variable;
        if (!IsOptimized
            || va.ValueKind != VariableValueKind.Int
            || v is not { ValueKind: VariableValueKind.Int, IsByRef: false, IsCharaData: false, IsCalc: false, IsConst: false, IsReadOnly: false }
            || v.Scope == VariableScopeKind.Reference)
        {
            return false;
        }

        int idx0;
        if ((v.ArrayRank == 0 || v.ArrayRank == 1) && va.Subscripts.Length == 0)
        {
            idx0 = 0;
        }
        else if (v.ArrayRank == 1
            && va.Subscripts.Length == 1
            && TryGetStaticIntLiteral(va.Subscripts[0], out long raw)
            && raw is >= 0L and <= int.MaxValue)
        {
            idx0 = (int)raw;
        }
        else
        {
            return false;
        }

        ResolveStaticSlot(v, out int slot, out ushort originAux);
        BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
        ushort aux = BytecodeAbi.PackAddStoreAux((VariableSlotOrigin)originAux, isPrefix, discardDst);
        _module.Emit(Instruction.Reg4(
            OpCode.AddStoreStaticInt1DImm,
            discardDst ? (ushort)0 : dstReg,
            unchecked((ushort)delta),
            lo,
            hi,
            slot,
            aux));
        return true;
    }

    public void EmitVariableLoadInt(VariableAccessExpr va, ushort dstIntReg)
    {
        if (IsOptimized && TryFoldStaticLineBuiltin(va, out long lineNo))
        {
            EmitLoadIntLiteral(dstIntReg, lineNo);
            return;
        }

        if (CanLower1DZeroTo0D(va))
        {
            EmitResolvedLoadInt(va.Variable, dstIntReg, 0, 0, 0, 0);
            return;
        }

        if (TryGetStatic1DImmIndex(va, out int idx0))
        {
            ResolveStaticSlot(va.Variable, out int slot, out ushort originAux);
            BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
            _module.Emit(Instruction.Reg4(OpCode.LoadStaticInt1DImm, dstIntReg, 0, lo, hi, slot, originAux));
            return;
        }

        if (TryEmitOptimizedCharaAccess(va, dstIntReg, isStore: false, isStr: false))
        {
            return;
        }

        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedLoadInt(va.Variable, dstIntReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    public void EmitVariableStoreInt(VariableAccessExpr va, ushort srcIntReg)
    {
        if (CanLower1DZeroTo0D(va))
        {
            EmitResolvedStoreInt(va.Variable, srcIntReg, 0, 0, 0, 0);
            return;
        }

        if (TryGetStatic1DImmIndex(va, out int idx0))
        {
            ResolveStaticSlot(va.Variable, out int slot, out ushort originAux);
            BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
            _module.Emit(Instruction.Reg4(OpCode.StoreStaticInt1DImm, srcIntReg, 0, lo, hi, slot, originAux));
            return;
        }

        if (TryEmitOptimizedCharaAccess(va, srcIntReg, isStore: true, isStr: false))
        {
            return;
        }

        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedStoreInt(va.Variable, srcIntReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    public void EmitVariableLoadStr(VariableAccessExpr va, ushort dstStrReg)
    {
        if (IsOptimized && TryFoldStaticFileBuiltin(va, out string? displayName))
        {
            EmitLoadStrLiteral(dstStrReg, displayName!);
            return;
        }

        if (CanLower1DZeroTo0D(va))
        {
            EmitResolvedLoadStr(va.Variable, dstStrReg, 0, 0, 0, 0);
            return;
        }

        if (TryGetStatic1DImmIndex(va, out int idx0))
        {
            ResolveStaticSlot(va.Variable, out int slot, out ushort originAux);
            BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
            _module.Emit(Instruction.Reg4(OpCode.LoadStaticStr1DImm, dstStrReg, 0, lo, hi, slot, originAux));
            return;
        }

        if (TryEmitOptimizedCharaAccess(va, dstStrReg, isStore: false, isStr: true))
        {
            return;
        }

        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedLoadStr(va.Variable, dstStrReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    public void EmitVariableStoreStr(VariableAccessExpr va, ushort srcStrReg)
    {
        if (CanLower1DZeroTo0D(va))
        {
            EmitResolvedStoreStr(va.Variable, srcStrReg, 0, 0, 0, 0);
            return;
        }

        if (TryGetStatic1DImmIndex(va, out int idx0))
        {
            ResolveStaticSlot(va.Variable, out int slot, out ushort originAux);
            BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
            _module.Emit(Instruction.Reg4(OpCode.StoreStaticStr1DImm, srcStrReg, 0, lo, hi, slot, originAux));
            return;
        }

        if (TryEmitOptimizedCharaAccess(va, srcStrReg, isStore: true, isStr: true))
        {
            return;
        }

        var mark = MarkTempRegs();
        EmitSubscriptRegs(va.Subscripts, out ushort s0, out ushort s1, out ushort s2);
        EmitResolvedStoreStr(va.Variable, srcStrReg, va.Subscripts.Length, s0, s1, s2);
        ReleaseTempRegs(mark);
    }

    private void EmitIncDecInto(IncDecExpr incDec, ushort dstReg)
    {
        short incDelta = incDec.Operator == OperatorKind.Increment ? (short)1 : (short)-1;
        if (TryEmitAddStoreStaticInt1DImm(incDec.Target, incDelta, isPrefix: !incDec.IsPostfix, discardDst: false, dstReg))
        {
            return;
        }

        // Evaluate subscripts ONCE so side-effects inside A:(I++)++ only run once!
        var mark = MarkTempRegs();
        VariableAccessExpr va = incDec.Target;
        bool lower0D = CanLower1DZeroTo0D(va);
        int subCount = lower0D ? 0 : va.Subscripts.Length;
        ushort s0 = 0;
        ushort s1 = 0;
        ushort s2 = 0;
        if (!lower0D)
        {
            EmitSubscriptRegs(va.Subscripts, out s0, out s1, out s2);
        }

        // When dstReg was allocated before MarkTempRegs(), it is guaranteed disjoint from s0/s1/s2 and any temps allocated below.
        bool canReuseDst = IsOptimized && dstReg < mark.IntMark;
        ushort curReg;
        ushort updatedReg;
        if (canReuseDst)
        {
            curReg = dstReg;
            updatedReg = incDec.IsPostfix ? AllocateIntReg() : dstReg;
        }
        else
        {
            curReg = AllocateIntReg();
            updatedReg = AllocateIntReg();
        }

        EmitResolvedLoadInt(va.Variable, curReg, subCount, s0, s1, s2);
        if (va.ValueKind == VariableValueKind.Real)
        {
            ushort deltaReg = AllocateIntReg();
            EmitLoadRealLiteral(deltaReg, incDec.Operator == OperatorKind.Increment ? 1.0 : -1.0);
            _module.Emit(Instruction.Reg3(OpCode.AddReal, updatedReg, curReg, deltaReg));
        }
        else if (IsOptimized)
        {
            _module.Emit(Instruction.Reg2(OpCode.AddIntImm, updatedReg, curReg, incDelta));
        }
        else
        {
            ushort deltaReg = AllocateIntReg();
            EmitLoadIntLiteral(deltaReg, incDelta);
            _module.Emit(Instruction.Reg3(OpCode.AddInt, updatedReg, curReg, deltaReg));
        }

        EmitResolvedStoreInt(va.Variable, updatedReg, subCount, s0, s1, s2);

        ushort resultSrc = incDec.IsPostfix ? curReg : updatedReg;
        if (resultSrc != dstReg)
        {
            _module.Emit(Instruction.Reg2(OpCode.MoveInt, dstReg, resultSrc));
        }

        ReleaseTempRegs(mark);
    }

    public void EmitSubscriptRegs(ImmutableArray<ExprNode> subs, out ushort s0, out ushort s1, out ushort s2)
    {
        s0 = subs.Length >= 1 ? EmitExprToIntReg(subs[0]) : (ushort)0;
        s1 = subs.Length >= 2 ? EmitExprToIntReg(subs[1]) : (ushort)0;
        s2 = subs.Length >= 3 ? EmitExprToIntReg(subs[2]) : (ushort)0;
    }

    public void EmitResolvedLoadInt(ResolvedVariable v, ushort dstReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.LoadRefInt, dstReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.LoadCharaInt2D, dstReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.LoadCharaInt1D, dstReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.LoadCharaInt1D, dstReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.LoadStaticInt, dstReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.LoadStaticInt1D, dstReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.LoadStaticInt2D, dstReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.LoadStaticInt3D, dstReg, s0, s1, s2, slot, aux));
                break;
        }
    }

    public void EmitResolvedStoreInt(ResolvedVariable v, ushort srcReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.StoreRefInt, srcReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.StoreCharaInt2D, srcReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.StoreCharaInt1D, srcReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.StoreCharaInt1D, srcReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.StoreStaticInt, srcReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticInt1D, srcReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.StoreStaticInt2D, srcReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.StoreStaticInt3D, srcReg, s0, s1, s2, slot, aux));
                break;
        }
    }

    public void EmitResolvedLoadStr(ResolvedVariable v, ushort dstReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.LoadRefStr, dstReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.LoadCharaStr1D, dstReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.LoadCharaStr1D, dstReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.LoadCharaStr1D, dstReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.LoadStaticStr, dstReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.LoadStaticStr1D, dstReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.LoadStaticStr2D, dstReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.LoadStaticStr3D, dstReg, s0, s1, s2, slot, aux));
                break;
        }
    }

    public void EmitResolvedStoreStr(ResolvedVariable v, ushort srcReg, int subCount, ushort s0, ushort s1, ushort s2)
    {
        if (v.IsByRef)
        {
            int localSlot = _localSlotMap[v];
            _module.Emit(Instruction.Reg4(OpCode.StoreRefStr, srcReg, s0, s1, s2, localSlot, aux: (ushort)subCount));
            return;
        }

        if (v.IsCharaData)
        {
            if (v.ArrayRank == 2)
            {
                _module.Emit(Instruction.Reg4(OpCode.StoreCharaStr1D, srcReg, s0, s1, s2, v.SlotId, aux: 2));
            }
            else if (v.ArrayRank == 1)
            {
                _module.Emit(Instruction.Reg3(OpCode.StoreCharaStr1D, srcReg, s0, s1, v.SlotId, aux: 0));
            }
            else
            {
                _module.Emit(Instruction.Reg2(OpCode.StoreCharaStr1D, srcReg, s0, v.SlotId, aux: 1));
            }

            return;
        }

        bool isFrameLocal = _localSlotMap.TryGetValue(v, out int frameIdx);
        int slot = isFrameLocal ? frameIdx : v.SlotId;
        ushort aux = isFrameLocal ? (ushort)VariableSlotOrigin.FrameLocal : (ushort)VariableSlotOrigin.ModuleStatic;

        switch (subCount)
        {
            case 0:
                _module.Emit(Instruction.Reg1(OpCode.StoreStaticStr, srcReg, slot, aux));
                break;
            case 1:
                _module.Emit(Instruction.Reg2(OpCode.StoreStaticStr1D, srcReg, s0, slot, aux));
                break;
            case 2:
                _module.Emit(Instruction.Reg3(OpCode.StoreStaticStr2D, srcReg, s0, s1, slot, aux));
                break;
            default:
                _module.Emit(Instruction.Reg4(OpCode.StoreStaticStr3D, srcReg, s0, s1, s2, slot, aux));
                break;
        }
    }
}
