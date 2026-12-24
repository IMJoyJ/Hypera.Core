using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;

namespace Hypera.Compiler;

internal sealed partial class FunctionBytecodeEmitter
{
    internal bool IsOptimized =>
        _module.Symbols.Options.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized;

    internal bool TryGetInt32Literal(ExprNode expr, out int value)
    {
        if (expr.ValueKind == VariableValueKind.Int
            && TryGetStaticIntLiteral(expr, out long raw)
            && raw is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)raw;
            return true;
        }

        value = 0;
        return false;
    }

    internal bool TryGetStaticStrConst(ExprNode expr, out string text)
    {
        switch (expr)
        {
            case StrLiteralExpr lit:
                text = lit.Value;
                return true;

            case VariableAccessExpr va when TryFoldStaticFileBuiltin(va, out string? fileName):
                text = fileName!;
                return true;

            case StrFormExpr form when TryAnalyzeSingleValueStrForm(form, out string prefix, out ExprNode? val, out _) && val is null:
                text = prefix;
                return true;

            case BinaryExpr { Operator: OperatorKind.Plus } concat
                when concat.Left.ValueKind == VariableValueKind.Str
                    && concat.Right.ValueKind == VariableValueKind.Str
                    && TryGetStaticStrConst(concat.Left, out string leftText)
                    && TryGetStaticStrConst(concat.Right, out string rightText)
                    && _module.Symbols.MayFold((long)leftText.Length + rightText.Length):
                text = string.Concat(leftText, rightText);
                return true;

            default:
                text = string.Empty;
                return false;
        }
    }

    internal static bool TryGetCmpPredicate(OperatorKind op, out CmpPredicate pred)
    {
        switch (op)
        {
            case OperatorKind.Equal: pred = CmpPredicate.Eq; return true;
            case OperatorKind.NotEqual: pred = CmpPredicate.Ne; return true;
            case OperatorKind.Less: pred = CmpPredicate.Lt; return true;
            case OperatorKind.LessEqual: pred = CmpPredicate.Le; return true;
            case OperatorKind.Greater: pred = CmpPredicate.Gt; return true;
            case OperatorKind.GreaterEqual: pred = CmpPredicate.Ge; return true;
            default: pred = default; return false;
        }
    }

    internal static CmpPredicate InvertCmpPredicate(CmpPredicate pred) =>
        pred switch
        {
            CmpPredicate.Eq => CmpPredicate.Ne,
            CmpPredicate.Ne => CmpPredicate.Eq,
            CmpPredicate.Lt => CmpPredicate.Ge,
            CmpPredicate.Le => CmpPredicate.Gt,
            CmpPredicate.Gt => CmpPredicate.Le,
            CmpPredicate.Ge => CmpPredicate.Lt,
            _ => pred,
        };

    internal static CmpPredicate SwapCmpPredicate(CmpPredicate pred) =>
        pred switch
        {
            CmpPredicate.Eq => CmpPredicate.Eq,
            CmpPredicate.Ne => CmpPredicate.Ne,
            CmpPredicate.Lt => CmpPredicate.Gt,
            CmpPredicate.Le => CmpPredicate.Ge,
            CmpPredicate.Gt => CmpPredicate.Lt,
            CmpPredicate.Ge => CmpPredicate.Le,
            _ => pred,
        };

    internal static bool TryGetFormatStr1PrintKind(OpCode printOp, out FormatStr1PrintKind kind)
    {
        switch (printOp)
        {
            case OpCode.Print: kind = FormatStr1PrintKind.Print; return true;
            case OpCode.PrintLine: kind = FormatStr1PrintKind.PrintLine; return true;
            case OpCode.PrintWait: kind = FormatStr1PrintKind.PrintWait; return true;
            case OpCode.PrintSingle: kind = FormatStr1PrintKind.PrintSingle; return true;
            case OpCode.PrintColumn: kind = FormatStr1PrintKind.PrintColumn; return true;
            case OpCode.ReuseLastLine: kind = FormatStr1PrintKind.ReuseLastLine; return true;
            case OpCode.HtmlPrint: kind = FormatStr1PrintKind.HtmlPrint; return true;
            default: kind = default; return false;
        }
    }

    private void EmitIntCmpBranch(ExprNode left, ExprNode right, CmpPredicate pred, List<int> targetJumps)
    {
        var mark = MarkTempRegs();
        if (TryGetInt32Literal(right, out int rImm))
        {
            ushort lhs = EmitExprToIntReg(left);
            BytecodeAbi.PackInt32ToRegs(rImm, out ushort lo, out ushort hi);
            targetJumps.Add(_module.Emit(Instruction.Reg3(OpCode.JumpIfCmpImm, lhs, lo, hi, immediate: 0, aux: (ushort)pred)));
        }
        else if (TryGetInt32Literal(left, out int lImm))
        {
            ushort rhs = EmitExprToIntReg(right);
            BytecodeAbi.PackInt32ToRegs(lImm, out ushort lo, out ushort hi);
            targetJumps.Add(_module.Emit(Instruction.Reg3(OpCode.JumpIfCmpImm, rhs, lo, hi, immediate: 0, aux: (ushort)SwapCmpPredicate(pred))));
        }
        else
        {
            ushort lhs = EmitExprToIntReg(left);
            ushort rhs = EmitExprToIntReg(right);
            targetJumps.Add(_module.Emit(Instruction.Reg2(OpCode.JumpIfCmpInt, lhs, rhs, immediate: 0, aux: (ushort)pred)));
        }

        ReleaseTempRegs(mark);
    }

    // -------------------------------------------------------------------------
    // Short-Circuit Branch Lowering (Frozen Contract for Statement Emission)
    // -------------------------------------------------------------------------

    public void EmitBranchIfFalse(ExprNode cond, List<int> falseJumps)
    {
        if (!IsOptimized)
        {
            var unoptMark = MarkTempRegs();
            ushort r = EmitExprToIntReg(cond);
            falseJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, r, immediate: 0)));
            ReleaseTempRegs(unoptMark);
            return;
        }

        switch (cond)
        {
            case IntLiteralExpr lit:
                if (lit.Value == 0L)
                {
                    falseJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                }
                return;

            case UnaryExpr { Operator: OperatorKind.LogicalNot } un when un.Operand.ValueKind == VariableValueKind.Int:
                EmitBranchIfTrue(un.Operand, falseJumps);
                return;

            case BinaryExpr { Operator: OperatorKind.LogicalAnd } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                EmitBranchIfFalse(bin.Left, falseJumps);
                EmitBranchIfFalse(bin.Right, falseJumps);
                return;

            case BinaryExpr { Operator: OperatorKind.LogicalOr } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                {
                    var takeJumps = new List<int>(2);
                    EmitBranchIfTrue(bin.Left, takeJumps);
                    EmitBranchIfFalse(bin.Right, falseJumps);
                    PatchJumpList(takeJumps, _module.CurrentPc);
                    return;
                }

            case BinaryExpr { Operator: OperatorKind.LogicalNand } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                {
                    // !(A && B) is false iff A is true AND B is true (if A is false, skip B and fall through).
                    var skipJumps = new List<int>(2);
                    EmitBranchIfFalse(bin.Left, skipJumps);
                    EmitBranchIfTrue(bin.Right, falseJumps);
                    PatchJumpList(skipJumps, _module.CurrentPc);
                    return;
                }

            case BinaryExpr { Operator: OperatorKind.LogicalNor } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                // !(A || B) is false iff A is true OR B is true (if A is true, skip B and jump to falseJumps).
                EmitBranchIfTrue(bin.Left, falseJumps);
                EmitBranchIfTrue(bin.Right, falseJumps);
                return;

            case BinaryExpr cmpBin
                when cmpBin.Left.ValueKind == VariableValueKind.Int
                    && cmpBin.Right.ValueKind == VariableValueKind.Int
                    && TryGetCmpPredicate(cmpBin.Operator, out CmpPredicate cmpPred):
                EmitIntCmpBranch(cmpBin.Left, cmpBin.Right, InvertCmpPredicate(cmpPred), falseJumps);
                return;
        }

        var mark = MarkTempRegs();
        ushort condReg = EmitExprToIntReg(cond);
        falseJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0)));
        ReleaseTempRegs(mark);
    }

    public void EmitBranchIfTrue(ExprNode cond, List<int> trueJumps)
    {
        if (!IsOptimized)
        {
            var unoptMark = MarkTempRegs();
            ushort r = EmitExprToIntReg(cond);
            trueJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, r, immediate: 0)));
            ReleaseTempRegs(unoptMark);
            return;
        }

        switch (cond)
        {
            case IntLiteralExpr lit:
                if (lit.Value != 0L)
                {
                    trueJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                }
                return;

            case UnaryExpr { Operator: OperatorKind.LogicalNot } un when un.Operand.ValueKind == VariableValueKind.Int:
                EmitBranchIfFalse(un.Operand, trueJumps);
                return;

            case BinaryExpr { Operator: OperatorKind.LogicalOr } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                EmitBranchIfTrue(bin.Left, trueJumps);
                EmitBranchIfTrue(bin.Right, trueJumps);
                return;

            case BinaryExpr { Operator: OperatorKind.LogicalAnd } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                {
                    var skipJumps = new List<int>(2);
                    EmitBranchIfFalse(bin.Left, skipJumps);
                    EmitBranchIfTrue(bin.Right, trueJumps);
                    PatchJumpList(skipJumps, _module.CurrentPc);
                    return;
                }

            case BinaryExpr { Operator: OperatorKind.LogicalNand } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                // !(A && B) is true iff A is false OR B is false (if A is false, skip B and jump to trueJumps).
                EmitBranchIfFalse(bin.Left, trueJumps);
                EmitBranchIfFalse(bin.Right, trueJumps);
                return;

            case BinaryExpr { Operator: OperatorKind.LogicalNor } bin
                when bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int:
                {
                    // !(A || B) is true iff A is false AND B is false (if A is true, skip B and fall through).
                    var skipJumps = new List<int>(2);
                    EmitBranchIfTrue(bin.Left, skipJumps);
                    EmitBranchIfFalse(bin.Right, trueJumps);
                    PatchJumpList(skipJumps, _module.CurrentPc);
                    return;
                }

            case BinaryExpr cmpBin
                when cmpBin.Left.ValueKind == VariableValueKind.Int
                    && cmpBin.Right.ValueKind == VariableValueKind.Int
                    && TryGetCmpPredicate(cmpBin.Operator, out CmpPredicate cmpPred):
                EmitIntCmpBranch(cmpBin.Left, cmpBin.Right, cmpPred, trueJumps);
                return;
        }

        var mark = MarkTempRegs();
        ushort condReg = EmitExprToIntReg(cond);
        trueJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, condReg, immediate: 0)));
        ReleaseTempRegs(mark);
    }

    private void PatchJumpList(List<int> jumpIndices, int targetPc)
    {
        for (int i = 0; i < jumpIndices.Count; i++)
        {
            _module.PatchImmediate(jumpIndices[i], targetPc);
        }
    }

    private static bool ProducesBoolean01(ExprNode expr) => expr switch
    {
        IntLiteralExpr { Value: 0L or 1L } => true,
        UnaryExpr { Operator: OperatorKind.LogicalNot } => true,
        BinaryExpr
        {
            Operator: OperatorKind.Equal or OperatorKind.NotEqual
                or OperatorKind.Less or OperatorKind.LessEqual
                or OperatorKind.Greater or OperatorKind.GreaterEqual
                or OperatorKind.LogicalAnd or OperatorKind.LogicalOr
                or OperatorKind.LogicalNand or OperatorKind.LogicalNor
                or OperatorKind.LogicalXor
        } => true,
        _ => false,
    };

    // -------------------------------------------------------------------------
    // Expression Emission
    // -------------------------------------------------------------------------

    public void EmitLoadIntLiteral(ushort dstIntReg, long value)
    {
        _module.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, dstIntReg, value));
    }

    public void EmitLoadRealLiteral(ushort dstIntReg, double value)
    {
        int poolIdx = _module.InternInt(BitConverter.DoubleToInt64Bits(value));
        _module.Emit(Instruction.Reg1(OpCode.LoadIntConst, dstIntReg, poolIdx));
    }

    public void EmitLoadStrLiteral(ushort dstStrReg, string value)
    {
        int strIdx = _module.InternString(value);
        _module.Emit(Instruction.Reg1(OpCode.LoadStrConst, dstStrReg, strIdx));
    }

    public ushort EmitExprToIntReg(ExprNode expr)
    {
        ushort dst = AllocateIntReg();
        EmitIntExprInto(expr, dst);
        return dst;
    }

    public ushort EmitExprToStrReg(ExprNode expr)
    {
        ushort dst = AllocateStrReg();
        EmitStrExprInto(expr, dst);
        return dst;
    }

    public void EmitIntExprInto(ExprNode expr, ushort dstReg)
    {
        switch (expr)
        {
            case IntLiteralExpr lit:
                EmitLoadIntLiteral(dstReg, lit.Value);
                return;

            case RealLiteralExpr realLit:
                EmitLoadRealLiteral(dstReg, realLit.Value);
                return;

            case CastExpr cast:
                EmitIntExprInto(cast.Operand, dstReg);
                _module.Emit(Instruction.Reg2(
                    cast.Kind == CastKind.IntToReal ? OpCode.IntToReal : OpCode.RealToInt,
                    dstReg,
                    dstReg));
                return;

            case UnaryExpr un:
                {
                    EmitIntExprInto(un.Operand, dstReg);
                    OpCode op = un.Operand.ValueKind == VariableValueKind.Real
                        ? un.Operator switch
                        {
                            OperatorKind.Minus => OpCode.NegReal,
                            OperatorKind.LogicalNot => OpCode.LogicalNotReal,
                            _ => OpCode.Nop,
                        }
                        : un.Operator switch
                        {
                            OperatorKind.Minus => OpCode.NegInt,
                            OperatorKind.BitNot => OpCode.BitNot,
                            OperatorKind.LogicalNot => OpCode.LogicalNot,
                            _ => OpCode.Nop,
                        };
                    if (op != OpCode.Nop)
                    {
                        _module.Emit(Instruction.Reg2(op, dstReg, dstReg));
                    }

                    return;
                }

            case IncDecExpr incDec:
                EmitIncDecInto(incDec, dstReg);
                return;

            case BinaryExpr bin:
                EmitIntBinaryInto(bin, dstReg);
                return;

            case TernaryExpr tern:
                EmitTernaryInto(tern, dstReg, isStr: false);
                return;

            case ChainExpr chain:
                EmitChainInto(chain, dstReg);
                return;

            case ChainValueExpr:
                if (dstReg != _chainValueReg)
                {
                    _module.Emit(Instruction.Reg2(OpCode.MoveInt, dstReg, _chainValueReg));
                }

                return;

            case VariableAccessExpr va:
                EmitVariableLoadInt(va, dstReg);
                return;

            case KeywordSubscriptExpr kw:
                {
                    // Dynamic string keyword subscript resolution via BuiltinCallInt(ResolveKeywordIndex)
                    var mark = MarkTempRegs();
                    int argCount = kw.ByPosition ? 4 : 3;
                    ushort strBase = AllocateContiguousStrRegs(argCount);
                    ushort intBase = AllocateContiguousIntRegs(argCount);
                    EmitLoadStrLiteral(strBase, kw.VariableName);
                    EmitLoadIntLiteral((ushort)(intBase + 1), kw.DimensionIndex);
                    EmitStrExprInto(kw.KeyStringExpr, (ushort)(strBase + 2));

                    // The fourth argument tells the run time that the number is a subscript position.
                    if (kw.ByPosition)
                    {
                        EmitLoadIntLiteral((ushort)(intBase + 3), 1);
                    }

                    ushort aux = BytecodeAbi.PackBuiltinArgTags(kw.ByPosition
                        ? [CallArgTag.Str, CallArgTag.Int, CallArgTag.Str, CallArgTag.Int]
                        : [CallArgTag.Str, CallArgTag.Int, CallArgTag.Str]);
                    _module.Emit(Instruction.Reg4(
                        OpCode.BuiltinCallInt,
                        dstReg,
                        intBase,
                        strBase,
                        (ushort)argCount,
                        (int)BuiltinMethodKind.ResolveKeywordIndex,
                        aux));
                    ReleaseTempRegs(mark);
                    return;
                }

            case BuiltinMethodCallExpr bm:
                EmitBuiltinMethodCall(bm, dstReg);
                return;

            case ExtensionCallExpr ext:
                EmitExtensionCall(ext.Declaration, ext.Arguments, dstReg, isMethodCall: true);
                return;

            case UserMethodCallExpr um:
                if (um.TargetFunctionId < 0)
                {
                    EmitDynamicUserCall(
                        new StrLiteralExpr(um.FunctionName, um.Span),
                        um.Arguments,
                        dstReg,
                        expectsStr: false,
                        isMethodCall: true,
                        isTry: false,
                        isJump: false);
                }
                else
                {
                    EmitUserCall(um.TargetFunctionId, um.Arguments, dstReg, expectsStr: false, isMethodCall: true, isTry: false, isJump: false);
                }
                return;

            default:
                EmitLoadIntLiteral(dstReg, 0);
                return;
        }
    }

    public void EmitStrExprInto(ExprNode expr, ushort dstReg)
    {
        switch (expr)
        {
            case StrLiteralExpr lit:
                EmitLoadStrLiteral(dstReg, lit.Value);
                return;

            case StrFormExpr form:
                EmitStrFormInto(form, dstReg);
                return;

            case BinaryExpr { Operator: OperatorKind.Plus } concat:
                {
                    if (IsOptimized)
                    {
                        if (TryGetStaticStrConst(concat.Left, out string leftConst))
                        {
                            if (TryGetStaticStrConst(concat.Right, out string rightConst)
                                && _module.Symbols.MayFold((long)leftConst.Length + rightConst.Length))
                            {
                                EmitLoadStrLiteral(dstReg, string.Concat(leftConst, rightConst));
                                return;
                            }

                            if (leftConst.Length == 0)
                            {
                                EmitStrExprInto(concat.Right, dstReg);
                                return;
                            }

                            if (leftConst.Length <= ushort.MaxValue)
                            {
                                EmitFormatStr1(dstReg, leftConst, concat.Right, string.Empty, directPrint: false, default, PrintModifierFlags.None);
                                return;
                            }
                        }
                        else if (TryGetStaticStrConst(concat.Right, out string rightConst))
                        {
                            if (rightConst.Length == 0)
                            {
                                EmitStrExprInto(concat.Left, dstReg);
                                return;
                            }

                            EmitFormatStr1(dstReg, string.Empty, concat.Left, rightConst, directPrint: false, default, PrintModifierFlags.None);
                            return;
                        }
                    }

                    var mark = MarkTempRegs();
                    ushort lhs = EmitExprToStrReg(concat.Left);
                    ushort rhs = EmitExprToStrReg(concat.Right);
                    _module.Emit(Instruction.Reg3(OpCode.ConcatStr, dstReg, lhs, rhs));
                    ReleaseTempRegs(mark);
                    return;
                }

            case BinaryExpr { Operator: OperatorKind.Multiply } repeat:
                {
                    var mark = MarkTempRegs();
                    ushort intBase = AllocateContiguousIntRegs(2);
                    ushort strBase = AllocateContiguousStrRegs(2);
                    EmitStrExprInto(repeat.Left, strBase);
                    EmitIntExprInto(repeat.Right, (ushort)(intBase + 1));
                    ushort aux = BytecodeAbi.PackBuiltinArgTags([CallArgTag.Str, CallArgTag.Int]);
                    _module.Emit(Instruction.Reg4(OpCode.BuiltinCallStr, dstReg, intBase, strBase, 2, (int)BuiltinMethodKind.RepeatString, aux));
                    ReleaseTempRegs(mark);
                    return;
                }

            case TernaryExpr tern:
                EmitTernaryInto(tern, dstReg, isStr: true);
                return;

            case ChainExpr chain:
                EmitChainInto(chain, dstReg);
                return;

            case ChainValueExpr:
                if (dstReg != _chainValueReg)
                {
                    _module.Emit(Instruction.Reg2(OpCode.MoveStr, dstReg, _chainValueReg));
                }

                return;

            case VariableAccessExpr va:
                EmitVariableLoadStr(va, dstReg);
                return;

            case BuiltinMethodCallExpr bm:
                EmitBuiltinMethodCall(bm, dstReg);
                return;

            case ExtensionCallExpr ext:
                EmitExtensionCall(ext.Declaration, ext.Arguments, dstReg, isMethodCall: true);
                return;

            case UserMethodCallExpr um:
                if (um.TargetFunctionId < 0)
                {
                    EmitDynamicUserCall(
                        new StrLiteralExpr(um.FunctionName, um.Span),
                        um.Arguments,
                        dstReg,
                        expectsStr: true,
                        isMethodCall: true,
                        isTry: false,
                        isJump: false);
                }
                else
                {
                    EmitUserCall(um.TargetFunctionId, um.Arguments, dstReg, expectsStr: true, isMethodCall: true, isTry: false, isJump: false);
                }
                return;

            default:
                EmitLoadStrLiteral(dstReg, string.Empty);
                return;
        }
    }

    /// <summary>The register that holds the value so far of the chain being emitted.</summary>
    private ushort _chainValueReg;

    private void EmitChainInto(ChainExpr chain, ushort dstReg)
    {
        var mark = MarkTempRegs();
        ushort outer = _chainValueReg;
        bool isStr = chain.First.ValueKind == VariableValueKind.Str;
        ushort value = isStr ? EmitExprToStrReg(chain.First) : EmitExprToIntReg(chain.First);
        foreach (BinaryExpr step in chain.Steps)
        {
            _chainValueReg = value;
            bool stepIsStr = step.ValueKind == VariableValueKind.Str;
            ushort next = stepIsStr == isStr ? value : stepIsStr ? AllocateStrReg() : AllocateIntReg();
            var stepMark = MarkTempRegs();
            if (stepIsStr)
            {
                EmitStrExprInto(step, next);
            }
            else
            {
                EmitIntExprInto(step, next);
            }

            ReleaseTempRegs(stepMark);
            value = next;
            isStr = stepIsStr;
        }

        _chainValueReg = outer;
        _module.Emit(Instruction.Reg2(isStr ? OpCode.MoveStr : OpCode.MoveInt, dstReg, value));
        ReleaseTempRegs(mark);
    }

    /// <summary>A chain of <c>a ? b # c ? d # e</c> is one loop here, however long it is.</summary>
    private void EmitTernaryInto(TernaryExpr tern, ushort dstReg, bool isStr)
    {
        var ends = new List<int>(1);
        ExprNode rest = tern;
        while (rest is TernaryExpr arm)
        {
            var falseJumps = new List<int>(2);
            if (IsOptimized)
            {
                EmitBranchIfFalse(arm.Condition, falseJumps);
            }
            else
            {
                var mark = MarkTempRegs();
                ushort condReg = EmitExprToIntReg(arm.Condition);
                falseJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0)));
                ReleaseTempRegs(mark);
            }

            EmitValueInto(arm.TrueExpr, dstReg, isStr);
            ends.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
            PatchJumpList(falseJumps, _module.CurrentPc);
            rest = arm.FalseExpr;
        }

        EmitValueInto(rest, dstReg, isStr);
        PatchJumpList(ends, _module.CurrentPc);
    }

    private void EmitValueInto(ExprNode expr, ushort dstReg, bool isStr)
    {
        if (isStr)
        {
            EmitStrExprInto(expr, dstReg);
        }
        else
        {
            EmitIntExprInto(expr, dstReg);
        }
    }

    private void EmitIntBinaryInto(BinaryExpr bin, ushort dstReg)
    {
        // Short-circuiting logical operators (&&, !&, ||, !|)
        if (bin.Operator is OperatorKind.LogicalAnd or OperatorKind.LogicalNand)
        {
            bool canOptInt = IsOptimized && bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int;
            EmitIntExprInto(bin.Left, dstReg);
            int jmpShort = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, dstReg, immediate: 0));
            EmitIntExprInto(bin.Right, dstReg);

            if (canOptInt)
            {
                if (bin.Operator == OperatorKind.LogicalAnd)
                {
                    if (!ProducesBoolean01(bin.Right))
                    {
                        _module.Emit(Instruction.Reg2(OpCode.CmpIntImm, dstReg, dstReg, immediate: 0, aux: (ushort)CmpPredicate.Ne));
                    }

                    // dstReg already holds 0L on the Int JumpIfFalse short-circuit path.
                    _module.PatchImmediate(jmpShort, _module.CurrentPc);
                }
                else
                {
                    // LogicalNot maps 0L -> 1L and any non-zero Int -> 0L, so both paths join straight into LogicalNot.
                    _module.PatchImmediate(jmpShort, _module.CurrentPc);
                    _module.Emit(Instruction.Reg2(OpCode.LogicalNot, dstReg, dstReg));
                }

                return;
            }

            // Normalize truthy non-zero to 1 / 0
            var mark = MarkTempRegs();
            ushort zReg = AllocateIntReg();
            EmitLoadIntLiteral(zReg, 0);
            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, dstReg, dstReg, zReg));
            ReleaseTempRegs(mark);
            int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

            _module.PatchImmediate(jmpShort, _module.CurrentPc);
            EmitLoadIntLiteral(dstReg, 0);
            _module.PatchImmediate(jmpDone, _module.CurrentPc);

            if (bin.Operator == OperatorKind.LogicalNand)
            {
                _module.Emit(Instruction.Reg2(OpCode.LogicalNot, dstReg, dstReg));
            }

            return;
        }

        if (bin.Operator is OperatorKind.LogicalOr or OperatorKind.LogicalNor)
        {
            bool canOptInt = IsOptimized && bin.Left.ValueKind == VariableValueKind.Int && bin.Right.ValueKind == VariableValueKind.Int;
            EmitIntExprInto(bin.Left, dstReg);
            int jmpShort = _module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, dstReg, immediate: 0));
            EmitIntExprInto(bin.Right, dstReg);

            if (canOptInt && bin.Operator == OperatorKind.LogicalNor)
            {
                // LogicalNot maps any non-zero Int (including truthy lhs like 5) -> 0L and 0L -> 1L.
                _module.PatchImmediate(jmpShort, _module.CurrentPc);
                _module.Emit(Instruction.Reg2(OpCode.LogicalNot, dstReg, dstReg));
                return;
            }

            if (!(canOptInt && ProducesBoolean01(bin.Right)))
            {
                if (IsOptimized)
                {
                    _module.Emit(Instruction.Reg2(OpCode.CmpIntImm, dstReg, dstReg, immediate: 0, aux: (ushort)CmpPredicate.Ne));
                }
                else
                {
                    var mark = MarkTempRegs();
                    ushort zeroReg = AllocateIntReg();
                    EmitLoadIntLiteral(zeroReg, 0);
                    _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, dstReg, dstReg, zeroReg));
                    ReleaseTempRegs(mark);
                }
            }

            int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

            _module.PatchImmediate(jmpShort, _module.CurrentPc);
            // Always materialize 1L on A || B short-circuit because truthy lhs may be any non-zero value (e.g. 5).
            EmitLoadIntLiteral(dstReg, 1);
            _module.PatchImmediate(jmpDone, _module.CurrentPc);

            if (bin.Operator == OperatorKind.LogicalNor)
            {
                _module.Emit(Instruction.Reg2(OpCode.LogicalNot, dstReg, dstReg));
            }

            return;
        }

        // String comparisons (Ordinal!)
        if (bin.Left.ValueKind == VariableValueKind.Str && bin.Right.ValueKind == VariableValueKind.Str)
        {
            var mark = MarkTempRegs();
            ushort ls = EmitExprToStrReg(bin.Left);
            ushort rs = EmitExprToStrReg(bin.Right);
            OpCode strCmp = bin.Operator switch
            {
                OperatorKind.Equal => OpCode.CmpEqStr,
                OperatorKind.NotEqual => OpCode.CmpNeStr,
                OperatorKind.Less => OpCode.CmpLtStr,
                OperatorKind.LessEqual => OpCode.CmpLeStr,
                OperatorKind.Greater => OpCode.CmpGtStr,
                OperatorKind.GreaterEqual => OpCode.CmpGeStr,
                _ => OpCode.CmpEqStr,
            };
            _module.Emit(Instruction.Reg3(strCmp, dstReg, ls, rs));
            ReleaseTempRegs(mark);
            return;
        }

        // Real arithmetic & comparisons (both operands promoted to Real at parse time)
        if (bin.Left.ValueKind == VariableValueKind.Real && bin.Right.ValueKind == VariableValueKind.Real)
        {
            var realMark = MarkTempRegs();
            ushort lr = EmitExprToIntReg(bin.Left);
            ushort rr = EmitExprToIntReg(bin.Right);
            OpCode realOp = bin.Operator switch
            {
                OperatorKind.Plus => OpCode.AddReal,
                OperatorKind.Minus => OpCode.SubReal,
                OperatorKind.Multiply => OpCode.MulReal,
                OperatorKind.Divide => OpCode.DivReal,
                OperatorKind.Modulo => OpCode.ModReal,
                OperatorKind.Equal => OpCode.CmpEqReal,
                OperatorKind.NotEqual => OpCode.CmpNeReal,
                OperatorKind.Less => OpCode.CmpLtReal,
                OperatorKind.LessEqual => OpCode.CmpLeReal,
                OperatorKind.Greater => OpCode.CmpGtReal,
                OperatorKind.GreaterEqual => OpCode.CmpGeReal,
                _ => OpCode.AddReal,
            };
            _module.Emit(Instruction.Reg3(realOp, dstReg, lr, rr));
            ReleaseTempRegs(realMark);
            return;
        }

        if (IsOptimized
            && bin.Left.ValueKind == VariableValueKind.Int
            && bin.Right.ValueKind == VariableValueKind.Int)
        {
            switch (bin.Operator)
            {
                case OperatorKind.Plus:
                    if (TryGetInt32Literal(bin.Right, out int addR))
                    {
                        EmitIntExprInto(bin.Left, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.AddIntImm, dstReg, dstReg, addR));
                        return;
                    }

                    if (TryGetInt32Literal(bin.Left, out int addL))
                    {
                        EmitIntExprInto(bin.Right, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.AddIntImm, dstReg, dstReg, addL));
                        return;
                    }

                    break;

                case OperatorKind.Minus:
                    if (TryGetInt32Literal(bin.Right, out int subR))
                    {
                        EmitIntExprInto(bin.Left, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.SubIntImm, dstReg, dstReg, subR, aux: 0));
                        return;
                    }

                    if (TryGetInt32Literal(bin.Left, out int subL))
                    {
                        EmitIntExprInto(bin.Right, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.SubIntImm, dstReg, dstReg, subL, aux: 1));
                        return;
                    }

                    break;

                case OperatorKind.Multiply:
                    if (TryGetInt32Literal(bin.Right, out int mulR))
                    {
                        EmitIntExprInto(bin.Left, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.MulIntImm, dstReg, dstReg, mulR));
                        return;
                    }

                    if (TryGetInt32Literal(bin.Left, out int mulL))
                    {
                        EmitIntExprInto(bin.Right, dstReg);
                        _module.Emit(Instruction.Reg2(OpCode.MulIntImm, dstReg, dstReg, mulL));
                        return;
                    }

                    break;

                default:
                    if (TryGetCmpPredicate(bin.Operator, out CmpPredicate cmpPred))
                    {
                        if (TryGetInt32Literal(bin.Right, out int cmpR))
                        {
                            EmitIntExprInto(bin.Left, dstReg);
                            _module.Emit(Instruction.Reg2(OpCode.CmpIntImm, dstReg, dstReg, cmpR, aux: (ushort)cmpPred));
                            return;
                        }

                        if (TryGetInt32Literal(bin.Left, out int cmpL))
                        {
                            EmitIntExprInto(bin.Right, dstReg);
                            _module.Emit(Instruction.Reg2(OpCode.CmpIntImm, dstReg, dstReg, cmpL, aux: (ushort)SwapCmpPredicate(cmpPred)));
                            return;
                        }
                    }

                    break;
            }
        }

        var tempMark = MarkTempRegs();
        ushort lhs = EmitExprToIntReg(bin.Left);
        ushort rhs = EmitExprToIntReg(bin.Right);

        if (bin.Operator == OperatorKind.LogicalXor)
        {
            if (IsOptimized)
            {
                _module.Emit(Instruction.Reg2(OpCode.CmpIntImm, lhs, lhs, immediate: 0, aux: (ushort)CmpPredicate.Ne));
                _module.Emit(Instruction.Reg2(OpCode.CmpIntImm, rhs, rhs, immediate: 0, aux: (ushort)CmpPredicate.Ne));
            }
            else
            {
                ushort zeroReg = AllocateIntReg();
                EmitLoadIntLiteral(zeroReg, 0);
                _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, lhs, lhs, zeroReg));
                _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, rhs, rhs, zeroReg));
            }

            _module.Emit(Instruction.Reg3(OpCode.CmpNeInt, dstReg, lhs, rhs));
            ReleaseTempRegs(tempMark);
            return;
        }

        OpCode intOp = bin.Operator switch
        {
            OperatorKind.Plus => OpCode.AddInt,
            OperatorKind.Minus => OpCode.SubInt,
            OperatorKind.Multiply => OpCode.MulInt,
            OperatorKind.Divide => OpCode.DivInt,
            OperatorKind.Modulo => OpCode.ModInt,
            OperatorKind.ShiftLeft => OpCode.ShiftLeft,
            OperatorKind.ShiftRight => OpCode.ShiftRight,
            OperatorKind.Less => OpCode.CmpLtInt,
            OperatorKind.LessEqual => OpCode.CmpLeInt,
            OperatorKind.Greater => OpCode.CmpGtInt,
            OperatorKind.GreaterEqual => OpCode.CmpGeInt,
            OperatorKind.Equal => OpCode.CmpEqInt,
            OperatorKind.NotEqual => OpCode.CmpNeInt,
            OperatorKind.BitAnd => OpCode.BitAnd,
            OperatorKind.BitXor => OpCode.BitXor,
            OperatorKind.BitOr => OpCode.BitOr,
            _ => OpCode.AddInt,
        };

        _module.Emit(Instruction.Reg3(intOp, dstReg, lhs, rhs));
        ReleaseTempRegs(tempMark);
    }

    public void EmitPrintExpr(
        OpCode printOp,
        ExprNode expr,
        PrintModifierFlags flags,
        bool allowConstAndDirect = true)
    {
        if (!IsOptimized)
        {
            var unoptMark = MarkTempRegs();
            ushort reg = EmitExprToStrReg(expr);
            _module.Emit(Instruction.Reg1(printOp, reg, aux: (ushort)flags));
            ReleaseTempRegs(unoptMark);
            return;
        }

        FormatStr1PrintKind printKind = default;
        bool canDirectFormat = allowConstAndDirect && TryGetFormatStr1PrintKind(printOp, out printKind);

        if (allowConstAndDirect && TryGetStaticStrConst(expr, out string constText))
        {
            int strIdx = _module.InternString(constText);
            _module.Emit(Instruction.Simple(printOp, strIdx, aux: (ushort)(flags | PrintModifierFlags.ConstString)));
            return;
        }

        if (expr is StrFormExpr form)
        {
            if (canDirectFormat
                && TryAnalyzeSingleValueStrForm(form, out string prefix, out ExprNode? valueExpr, out string suffix))
            {
                if (valueExpr is null)
                {
                    int strIdx = _module.InternString(prefix);
                    _module.Emit(Instruction.Simple(printOp, strIdx, aux: (ushort)(flags | PrintModifierFlags.ConstString)));
                    return;
                }

                if (valueExpr.ValueKind != VariableValueKind.Str || prefix.Length > 0 || suffix.Length > 0)
                {
                    EmitFormatStr1(0, prefix, valueExpr, suffix, directPrint: true, printKind, flags);
                    return;
                }

                var singleStrMark = MarkTempRegs();
                ushort singleStrReg = EmitExprToStrReg(valueExpr);
                _module.Emit(Instruction.Reg1(printOp, singleStrReg, aux: (ushort)flags));
                ReleaseTempRegs(singleStrMark);
                return;
            }

            if (form.Segments is [ConditionalFormSegment singleCond])
            {
                var falseJumps = new List<int>(2);
                EmitBranchIfFalse(singleCond.Condition, falseJumps);
                EmitPrintExpr(printOp, singleCond.TrueBranch, flags, allowConstAndDirect);
                int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                PatchJumpList(falseJumps, _module.CurrentPc);
                if (singleCond.FalseBranch is not null)
                {
                    EmitPrintExpr(printOp, singleCond.FalseBranch, flags, allowConstAndDirect);
                }
                else if (allowConstAndDirect)
                {
                    int emptyIdx = _module.InternString(string.Empty);
                    _module.Emit(Instruction.Simple(printOp, emptyIdx, aux: (ushort)(flags | PrintModifierFlags.ConstString)));
                }
                else
                {
                    var emptyMark = MarkTempRegs();
                    ushort emptyReg = AllocateStrReg();
                    EmitLoadStrLiteral(emptyReg, string.Empty);
                    _module.Emit(Instruction.Reg1(printOp, emptyReg, aux: (ushort)flags));
                    ReleaseTempRegs(emptyMark);
                }

                _module.PatchImmediate(jmpDone, _module.CurrentPc);
                return;
            }

            ushort depth = _strFormDepth++;
            bool canImplicitBegin = depth < 0x3FFF;
            bool began = !canImplicitBegin;
            if (!canImplicitBegin)
            {
                _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, 0, aux: depth));
            }

            EmitStrFormSegments(form.Segments, 0, depth, ref began);
            _strFormDepth--;

            if (!began)
            {
                if (allowConstAndDirect)
                {
                    int emptyIdx = _module.InternString(string.Empty);
                    _module.Emit(Instruction.Simple(printOp, emptyIdx, aux: (ushort)(flags | PrintModifierFlags.ConstString)));
                }
                else
                {
                    var emptyMark = MarkTempRegs();
                    ushort emptyReg = AllocateStrReg();
                    EmitLoadStrLiteral(emptyReg, string.Empty);
                    _module.Emit(Instruction.Reg1(printOp, emptyReg, aux: (ushort)flags));
                    ReleaseTempRegs(emptyMark);
                }

                return;
            }

            _module.Emit(Instruction.Simple(printOp, immediate: 0, aux: (ushort)(flags | PrintModifierFlags.FromStrForm)));
            return;
        }

        if (canDirectFormat
            && expr is BinaryExpr { Operator: OperatorKind.Plus } concat
            && concat.Left.ValueKind == VariableValueKind.Str
            && concat.Right.ValueKind == VariableValueKind.Str)
        {
            if (TryGetStaticStrConst(concat.Left, out string leftConst))
            {
                if (leftConst.Length == 0)
                {
                    EmitPrintExpr(printOp, concat.Right, flags, allowConstAndDirect);
                    return;
                }

                if (leftConst.Length <= ushort.MaxValue)
                {
                    EmitFormatStr1(0, leftConst, concat.Right, string.Empty, directPrint: true, printKind, flags);
                    return;
                }
            }
            else if (TryGetStaticStrConst(concat.Right, out string rightConst))
            {
                if (rightConst.Length == 0)
                {
                    EmitPrintExpr(printOp, concat.Left, flags, allowConstAndDirect);
                    return;
                }

                EmitFormatStr1(0, string.Empty, concat.Left, rightConst, directPrint: true, printKind, flags);
                return;
            }
        }

        var mark = MarkTempRegs();
        ushort textReg = EmitExprToStrReg(expr);
        _module.Emit(Instruction.Reg1(printOp, textReg, aux: (ushort)flags));
        ReleaseTempRegs(mark);
    }

    public void EmitFormatStr1(
        ushort dstStrReg,
        string prefix,
        ExprNode valueExpr,
        string suffix,
        bool directPrint,
        FormatStr1PrintKind printKind,
        PrintModifierFlags printFlags)
    {
        var mark = MarkTempRegs();
        FormatStr1ValueKind valKind;
        ushort valReg;
        if (valueExpr.ValueKind == VariableValueKind.Int)
        {
            valKind = FormatStr1ValueKind.Int;
            valReg = EmitExprToIntReg(valueExpr);
        }
        else if (valueExpr.ValueKind == VariableValueKind.Real)
        {
            valKind = FormatStr1ValueKind.Real;
            valReg = EmitExprToIntReg(valueExpr);
        }
        else
        {
            valKind = FormatStr1ValueKind.Str;
            valReg = EmitExprToStrReg(valueExpr);
        }

        string combined = suffix.Length == 0
            ? prefix
            : (prefix.Length == 0 ? suffix : string.Concat(prefix, suffix));
        int strIdx = _module.InternString(combined);
        ushort aux = BytecodeAbi.PackFormatStr1Aux(valKind, directPrint, printKind);
        _module.Emit(Instruction.Reg4(
            OpCode.FormatStr1,
            directPrint ? (ushort)0 : dstStrReg,
            valReg,
            (ushort)prefix.Length,
            directPrint ? (ushort)printFlags : (ushort)0,
            strIdx,
            aux));
        ReleaseTempRegs(mark);
    }

    private bool TryAnalyzeSingleValueStrForm(
        StrFormExpr form,
        out string prefix,
        out ExprNode? valueExpr,
        out string suffix)
    {
        valueExpr = null;
        prefix = string.Empty;
        suffix = string.Empty;
        long length = 0;
        foreach (CompiledFormSegment segment in form.Segments)
        {
            length += segment switch
            {
                LiteralFormSegment literal => literal.Text.Length,
                ValueFormSegment { Width: null, Value: StrLiteralExpr text } => text.Value.Length,
                _ => 0,
            };
        }

        if (!_module.Symbols.MayFold(length))
        {
            return false;
        }

        string? singlePrefix = null;
        StringBuilder? prefixBuilder = null;
        string? singleSuffix = null;
        StringBuilder? suffixBuilder = null;

        static void AppendPart(string text, ref string? single, ref StringBuilder? sb)
        {
            if (text.Length == 0)
            {
                return;
            }

            if (sb is not null)
            {
                sb.Append(text);
            }
            else if (single is null)
            {
                single = text;
            }
            else
            {
                sb = new StringBuilder(single.Length + text.Length);
                sb.Append(single);
                sb.Append(text);
                single = null;
            }
        }

        foreach (CompiledFormSegment seg in form.Segments)
        {
            switch (seg)
            {
                case LiteralFormSegment lit:
                    if (valueExpr is null)
                    {
                        AppendPart(lit.Text, ref singlePrefix, ref prefixBuilder);
                    }
                    else
                    {
                        AppendPart(lit.Text, ref singleSuffix, ref suffixBuilder);
                    }

                    break;

                case ValueFormSegment { Width: null } valSeg:
                    if (TryGetStaticStrFormLiteral(valSeg.Value, out string? folded))
                    {
                        if (valueExpr is null)
                        {
                            AppendPart(folded!, ref singlePrefix, ref prefixBuilder);
                        }
                        else
                        {
                            AppendPart(folded!, ref singleSuffix, ref suffixBuilder);
                        }
                    }
                    else if (valueExpr is null)
                    {
                        valueExpr = valSeg.Value;
                    }
                    else
                    {
                        prefix = string.Empty;
                        suffix = string.Empty;
                        valueExpr = null;
                        return false;
                    }

                    break;

                default:
                    prefix = string.Empty;
                    suffix = string.Empty;
                    valueExpr = null;
                    return false;
            }
        }

        prefix = prefixBuilder?.ToString() ?? singlePrefix ?? string.Empty;
        suffix = suffixBuilder?.ToString() ?? singleSuffix ?? string.Empty;
        if (valueExpr is not null && prefix.Length > ushort.MaxValue)
        {
            prefix = string.Empty;
            suffix = string.Empty;
            valueExpr = null;
            return false;
        }

        return true;
    }

    private void EmitStrFormInto(StrFormExpr form, ushort dstStrReg)
    {
        if (form.Segments.Length == 0)
        {
            EmitLoadStrLiteral(dstStrReg, string.Empty);
            return;
        }

        if (form.Segments is [LiteralFormSegment singleLit])
        {
            EmitLoadStrLiteral(dstStrReg, singleLit.Text);
            return;
        }

        if (IsOptimized)
        {
            if (TryAnalyzeSingleValueStrForm(form, out string prefix, out ExprNode? valueExpr, out string suffix))
            {
                if (valueExpr is null)
                {
                    EmitLoadStrLiteral(dstStrReg, prefix);
                    return;
                }

                if (prefix.Length == 0 && suffix.Length == 0)
                {
                    if (valueExpr.ValueKind == VariableValueKind.Str)
                    {
                        EmitStrExprInto(valueExpr, dstStrReg);
                        return;
                    }

                    var mark = MarkTempRegs();
                    ushort numReg = EmitExprToIntReg(valueExpr);
                    OpCode convOp = valueExpr.ValueKind == VariableValueKind.Real ? OpCode.RealToStr : OpCode.ToStr;
                    _module.Emit(Instruction.Reg2(convOp, dstStrReg, numReg, aux: 0));
                    ReleaseTempRegs(mark);
                    return;
                }

                EmitFormatStr1(dstStrReg, prefix, valueExpr, suffix, directPrint: false, default, PrintModifierFlags.None);
                return;
            }

            if (form.Segments is [ConditionalFormSegment singleCond])
            {
                var falseJumps = new List<int>(2);
                EmitBranchIfFalse(singleCond.Condition, falseJumps);
                EmitStrFormInto(singleCond.TrueBranch, dstStrReg);
                int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                PatchJumpList(falseJumps, _module.CurrentPc);
                if (singleCond.FalseBranch is not null)
                {
                    EmitStrFormInto(singleCond.FalseBranch, dstStrReg);
                }
                else
                {
                    EmitLoadStrLiteral(dstStrReg, string.Empty);
                }

                _module.PatchImmediate(jmpDone, _module.CurrentPc);
                return;
            }

            ushort optDepth = _strFormDepth++;
            bool canImplicitBegin = optDepth < 0x3FFF;
            bool began = !canImplicitBegin;
            if (!canImplicitBegin)
            {
                _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, dstStrReg, aux: optDepth));
            }

            EmitStrFormSegments(form.Segments, dstStrReg, optDepth, ref began);
            _strFormDepth--;

            if (!began)
            {
                EmitLoadStrLiteral(dstStrReg, string.Empty);
                return;
            }

            _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, dstStrReg, aux: optDepth));
            return;
        }

        ushort depth = _strFormDepth++;
        _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, dstStrReg, aux: depth));
        bool unoptBegan = true;
        EmitStrFormSegments(form.Segments, dstStrReg, depth, ref unoptBegan);
        _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, dstStrReg, aux: depth));
        _strFormDepth--;
    }

    private void EmitStrFormSegments(ImmutableArray<CompiledFormSegment> segments, ushort dstStrReg, ushort depth, ref bool began)
    {
        ushort ConsumeAppendAux(ushort baseAux, ref bool hasBegun)
        {
            if (hasBegun)
            {
                return baseAux;
            }

            hasBegun = true;
            if (baseAux != 0xFFFE && (baseAux | BytecodeAbi.StrFormImplicitBeginBit) != 0xFFFE)
            {
                return (ushort)(baseAux | BytecodeAbi.StrFormImplicitBeginBit);
            }

            _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, dstStrReg, aux: depth));
            return baseAux;
        }

        foreach (CompiledFormSegment seg in segments)
        {
            var mark = MarkTempRegs();
            switch (seg)
            {
                case LiteralFormSegment lit:
                    {
                        if (IsOptimized && lit.Text.Length == 0)
                        {
                            break;
                        }

                        int poolIdx = _module.InternString(lit.Text);
                        ushort aux = ConsumeAppendAux(depth, ref began);
                        _module.Emit(Instruction.Reg1(OpCode.StrFormAppendLiteral, dstStrReg, poolIdx, aux: aux));
                        break;
                    }

                case ValueFormSegment valSeg:
                    {
                        if (valSeg.Width is null)
                        {
                            if (IsOptimized && TryGetStaticStrFormLiteral(valSeg.Value, out string? foldedText))
                            {
                                if (foldedText!.Length > 0)
                                {
                                    int poolIdx = _module.InternString(foldedText);
                                    ushort aux = ConsumeAppendAux(depth, ref began);
                                    _module.Emit(Instruction.Reg1(OpCode.StrFormAppendLiteral, dstStrReg, poolIdx, aux: aux));
                                }

                                break;
                            }

                            if (valSeg.Value.ValueKind == VariableValueKind.Int)
                            {
                                ushort r = EmitExprToIntReg(valSeg.Value);
                                ushort aux = ConsumeAppendAux(depth, ref began);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendInt, r, aux: aux));
                            }
                            else if (valSeg.Value.ValueKind == VariableValueKind.Real)
                            {
                                ushort r = EmitExprToIntReg(valSeg.Value);
                                ushort aux = ConsumeAppendAux(depth, ref began);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendReal, r, aux: aux));
                            }
                            else
                            {
                                ushort r = EmitExprToStrReg(valSeg.Value);
                                ushort aux = ConsumeAppendAux(depth, ref began);
                                _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, r, aux: aux));
                            }
                        }
                        else
                        {
                            ushort widthReg = EmitExprToIntReg(valSeg.Width);
                            StrFormFormatFlags fmt = valSeg.LeftAlign ? StrFormFormatFlags.LeftAlign : StrFormFormatFlags.IntRightAlign;
                            if (valSeg.Value.ValueKind == VariableValueKind.Str)
                            {
                                fmt |= StrFormFormatFlags.IsString;
                                ushort valReg = EmitExprToStrReg(valSeg.Value);
                                ushort aux = ConsumeAppendAux((ushort)fmt, ref began);
                                _module.Emit(Instruction.Reg2(
                                    OpCode.StrFormAppendFormatted,
                                    valReg,
                                    widthReg,
                                    aux: aux));
                            }
                            else
                            {
                                if (valSeg.Value.ValueKind == VariableValueKind.Real)
                                {
                                    fmt |= StrFormFormatFlags.IsReal;
                                }

                                ushort valReg = EmitExprToIntReg(valSeg.Value);
                                ushort aux = ConsumeAppendAux((ushort)fmt, ref began);
                                _module.Emit(Instruction.Reg2(
                                    OpCode.StrFormAppendFormatted,
                                    valReg,
                                    widthReg,
                                    aux: aux));
                            }
                        }
                        break;
                    }

                case ConditionalFormSegment condSeg:
                    {
                        if (IsOptimized)
                        {
                            bool falseEmpty = IsEmptyStrForm(condSeg.FalseBranch);
                            bool trueEmpty = IsEmptyStrForm(condSeg.TrueBranch);
                            if (trueEmpty && falseEmpty)
                            {
                                // Preserve any condition side-effects even when both formatted branches are empty.
                                _ = EmitExprToIntReg(condSeg.Condition);
                                break;
                            }

                            // Must emit explicit StrFormBegin before branching when segment 0 is conditional!
                            if (!began)
                            {
                                _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, dstStrReg, aux: depth));
                                began = true;
                            }

                            if (falseEmpty)
                            {
                                var falseJumps = new List<int>(2);
                                EmitBranchIfFalse(condSeg.Condition, falseJumps);
                                EmitStrFormSegments(condSeg.TrueBranch.Segments, dstStrReg, depth, ref began);
                                PatchJumpList(falseJumps, _module.CurrentPc);
                                break;
                            }

                            if (trueEmpty)
                            {
                                var trueJumps = new List<int>(2);
                                EmitBranchIfTrue(condSeg.Condition, trueJumps);
                                EmitStrFormSegments(condSeg.FalseBranch!.Segments, dstStrReg, depth, ref began);
                                PatchJumpList(trueJumps, _module.CurrentPc);
                                break;
                            }

                            var branchFalseJumps = new List<int>(2);
                            EmitBranchIfFalse(condSeg.Condition, branchFalseJumps);
                            EmitStrFormSegments(condSeg.TrueBranch.Segments, dstStrReg, depth, ref began);
                            int jmpBranchDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                            PatchJumpList(branchFalseJumps, _module.CurrentPc);
                            EmitStrFormSegments(condSeg.FalseBranch!.Segments, dstStrReg, depth, ref began);
                            _module.PatchImmediate(jmpBranchDone, _module.CurrentPc);
                            break;
                        }

                        ushort branchStrReg = AllocateStrReg();
                        ushort condReg = EmitExprToIntReg(condSeg.Condition);
                        int jmpFalse = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));

                        EmitStrFormInto(condSeg.TrueBranch, branchStrReg);
                        int jmpDone = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));

                        _module.PatchImmediate(jmpFalse, _module.CurrentPc);
                        if (condSeg.FalseBranch is not null)
                        {
                            EmitStrFormInto(condSeg.FalseBranch, branchStrReg);
                        }
                        else
                        {
                            EmitLoadStrLiteral(branchStrReg, string.Empty);
                        }

                        _module.PatchImmediate(jmpDone, _module.CurrentPc);
                        _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, branchStrReg, aux: depth));
                        break;
                    }
            }

            ReleaseTempRegs(mark);
        }
    }

    private static bool IsEmptyStrForm(StrFormExpr? form) =>
        form is null
        || form.Segments.Length == 0
        || form.Segments is [LiteralFormSegment { Text.Length: 0 }];

    private bool TryGetStaticIntLiteral(ExprNode expr, out long value)
    {
        if (expr is IntLiteralExpr lit)
        {
            value = lit.Value;
            return true;
        }

        if (expr is VariableAccessExpr va && TryFoldStaticLineBuiltin(va, out value))
        {
            return true;
        }

        value = 0L;
        return false;
    }

    private bool TryGetStaticStrFormLiteral(ExprNode expr, out string? text)
    {
        if (expr is StrLiteralExpr sLit)
        {
            text = sLit.Value;
            return true;
        }

        if (expr is VariableAccessExpr va && TryFoldStaticFileBuiltin(va, out text))
        {
            return true;
        }

        if (expr.ValueKind == VariableValueKind.Int && TryGetStaticIntLiteral(expr, out long iVal))
        {
            text = iVal.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        text = null;
        return false;
    }
}
