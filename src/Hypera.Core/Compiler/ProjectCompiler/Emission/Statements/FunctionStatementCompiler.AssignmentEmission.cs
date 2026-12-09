using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private void CompileIntAssignmentRhs(VariableAccessExpr lhs, SourceSpan opSpan, OperatorKind assignOp, TokenStream rhsStream)
        {
            ExprNode firstRhs = assignOp == OperatorKind.Assign
                ? ParseCommaItemNumeric(rhsStream, lhs.ValueKind)
                : ParseCommaItemRawNumeric(rhsStream, lhs.ValueKind);

            // Comma-list bulk array assignment: `A:10 = 1, 2, 3`!
            if (rhsStream.Match(ErbTokenKind.Comma))
            {
                if (assignOp != OperatorKind.Assign)
                {
                    _diagnostics.ReportError("ERA1559", "Compound assignment cannot be combined with comma-separated bulk array assignment.", opSpan, _fn.FilePath);
                    return;
                }

                if (lhs.Variable.ArrayRank == 0 && !lhs.Variable.IsByRef)
                {
                    _diagnostics.ReportError("ERA1560", $"Cannot perform bulk comma-list assignment to 0D scalar variable '{lhs.Variable.Name}'.", lhs.Span, _fn.FilePath, null, [lhs.Variable.Name]);
                    return;
                }

                var items = new List<ExprNode> { firstRhs };
                while (!rhsStream.IsAtEnd)
                {
                    items.Add(ParseCommaItemNumeric(rhsStream, lhs.ValueKind));
                    if (!rhsStream.Match(ErbTokenKind.Comma))
                    {
                        break;
                    }
                }

                if (!rhsStream.IsAtEnd)
                {
                    string tok = rhsStream.Current.Text ?? rhsStream.Current.Kind.ToString();
                    _diagnostics.ReportError("ERA1561", $"Unexpected token '{tok}' in array assignment.", rhsStream.Current.Span, _fn.FilePath, null, [tok]);
                    return;
                }

                EmitIntBulkArrayAssignment(lhs, items);
                return;
            }

            if (!rhsStream.IsAtEnd)
            {
                string tok = rhsStream.Current.Text ?? rhsStream.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1561", $"Unexpected token '{tok}' after assignment expression.", rhsStream.Current.Span, _fn.FilePath, null, [tok]);
                return;
            }

            if (assignOp == OperatorKind.Assign)
            {
                if (_emitter.TryEmitStoreCharaInt1DImmVal(lhs, firstRhs))
                {
                    return;
                }

                var mark = _emitter.MarkTempRegs();
                ushort rhsReg = _emitter.EmitExprToIntReg(firstRhs);
                _emitter.EmitVariableStoreInt(lhs, rhsReg);
                _emitter.ReleaseTempRegs(mark);
                return;
            }

            EmitCompoundIntAssignment(lhs, opSpan, assignOp, firstRhs);
        }

        private void EmitRawFormStringAssignment(
            PreprocessedLine line,
            VariableAccessExpr lhs,
            SourceSpan opSpan,
            ReadOnlySpan<char> fullLineText,
            ReadOnlySpan<char> rawRhs,
            int col1Based,
            SourceSpan lineSpan)
        {
            if (_options.SystemIgnoreStringSet)
            {
                _diagnostics.ReportError(
                    "ERA1562",
                    $"Assigning to string variable '{lhs.Variable.Name}' with '=' is forbidden when SystemIgnoreStringSet is enabled; use ''=''.",
                    opSpan,
                    _fn.FilePath,
                    null,
                    [lhs.Variable.Name]);
                return;
            }

            // Match Emuera SP_SET_ArgumentBuilder: SkipHalfSpace + AnalyseFormattedString(EoL, trim: true)
            // trims ASCII spaces/tabs at both ends while preserving full-width spaces (U+3000) and inner spaces.
            int leadingWs = 0;
            while (leadingWs < rawRhs.Length && (rawRhs[leadingWs] == ' ' || rawRhs[leadingWs] == '\t'))
            {
                leadingWs++;
            }

            rawRhs = rawRhs[leadingWs..];

            int rhsCol = col1Based + (fullLineText.Length - rawRhs.Length);
            StrFormExpr formExpr = ParseFormString(rawRhs.ToString(), line, rhsCol, lineSpan, trimOuterSpaces: true);
            var mark = _emitter.MarkTempRegs();
            ushort valReg = _emitter.EmitExprToStrReg(formExpr);
            _emitter.EmitVariableStoreStr(lhs, valReg);
            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileStringAssignment(
            PreprocessedLine line,
            ReadOnlySpan<char> fullLineText,
            int col1Based,
            VariableAccessExpr lhs,
            ErbToken opTok,
            OperatorKind assignOp,
            TokenStream stream,
            SourceSpan lineSpan)
        {
            if (assignOp == OperatorKind.Assign)
            {
                int eqIdx = FindTopLevelEquals(fullLineText);
                ReadOnlySpan<char> rawRhs = (eqIdx >= 0 && eqIdx + 1 < fullLineText.Length)
                    ? fullLineText[(eqIdx + 1)..]
                    : ReadOnlySpan<char>.Empty;
                if (!rawRhs.IsEmpty && rawRhs[0] == '=')
                {
                    rawRhs = rawRhs[1..]; // handle `==` warning case
                }

                EmitRawFormStringAssignment(line, lhs, opTok.Span, fullLineText, rawRhs, col1Based, lineSpan);
                return;
            }

            if (assignOp is not (OperatorKind.AssignStr or OperatorKind.AddAssign))
            {
                string opText = opTok.Text ?? opTok.Operator.ToString();
                _diagnostics.ReportError("ERA1563", $"Operator '{opText}' cannot be applied to string variable '{lhs.Variable.Name}'.", opTok.Span, _fn.FilePath, null, [opText, lhs.Variable.Name]);
                return;
            }

            if (stream.IsAtEnd)
            {
                _diagnostics.ReportError("ERA1558", $"Missing string expression in assignment to '{lhs.Variable.Name}'.", opTok.Span, _fn.FilePath, null, [lhs.Variable.Name]);
                return;
            }

            ExprNode firstStr = ParseCommaItemStr(stream);
            if (stream.Match(ErbTokenKind.Comma))
            {
                if (assignOp != OperatorKind.AssignStr)
                {
                    _diagnostics.ReportError("ERA1559", "Compound '+=' cannot be combined with comma-separated string array assignment.", opTok.Span, _fn.FilePath);
                    return;
                }

                if (lhs.Variable.ArrayRank == 0 && !lhs.Variable.IsByRef)
                {
                    _diagnostics.ReportError("ERA1560", $"Cannot perform bulk comma-list assignment to 0D string variable '{lhs.Variable.Name}'.", lhs.Span, _fn.FilePath, null, [lhs.Variable.Name]);
                    return;
                }

                var items = new List<ExprNode> { firstStr };
                while (!stream.IsAtEnd)
                {
                    items.Add(ParseCommaItemStr(stream));
                    if (!stream.Match(ErbTokenKind.Comma))
                    {
                        break;
                    }
                }

                if (!stream.IsAtEnd)
                {
                    string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
                    _diagnostics.ReportError("ERA1561", $"Unexpected token '{tok}' in string array assignment.", stream.Current.Span, _fn.FilePath, null, [tok]);
                    return;
                }

                EmitStrBulkArrayAssignment(lhs, items);
                return;
            }

            if (!stream.IsAtEnd)
            {
                string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1561", $"Unexpected token '{tok}' after string assignment.", stream.Current.Span, _fn.FilePath, null, [tok]);
                return;
            }

            var m = _emitter.MarkTempRegs();
            if (assignOp == OperatorKind.AssignStr)
            {
                ushort r = _emitter.EmitExprToStrReg(firstStr);
                _emitter.EmitVariableStoreStr(lhs, r);
            }
            else
            {
                _emitter.EmitSubscriptRegs(lhs.Subscripts, out ushort s0, out ushort s1, out ushort s2);
                ushort curReg = _emitter.AllocateStrReg();
                _emitter.EmitResolvedLoadStr(lhs.Variable, curReg, lhs.Subscripts.Length, s0, s1, s2);
                ushort rhsReg = _emitter.EmitExprToStrReg(firstStr);
                _module.Emit(Instruction.Reg3(OpCode.ConcatStr, curReg, curReg, rhsReg));
                _emitter.EmitResolvedStoreStr(lhs.Variable, curReg, lhs.Subscripts.Length, s0, s1, s2);
            }

            _emitter.ReleaseTempRegs(m);
        }

        private ExprNode ParseCommaItemInt(TokenStream stream)
        {
            ExprNode expr = _exprParser.ParseExpression(stream, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, expectedValueKind: VariableValueKind.Int);
            if (expr.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
            {
                return ExpressionParser.TruncateToInt(expr);
            }

            if (expr.ValueKind != VariableValueKind.Int)
            {
                _diagnostics.ReportError("ERA1401", "Expected an integer expression.", expr.Span, _fn.FilePath);
                return new IntLiteralExpr(0, expr.Span);
            }

            return expr;
        }

        private ExprNode ParseCommaItemNumeric(TokenStream stream, VariableValueKind targetKind)
        {
            if (targetKind != VariableValueKind.Real)
            {
                return ParseCommaItemInt(stream);
            }

            ExprNode expr = _exprParser.ParseExpression(stream, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, expectedValueKind: VariableValueKind.Real);
            if (expr.ValueKind == VariableValueKind.Real)
            {
                return expr;
            }

            if (expr.ValueKind == VariableValueKind.Int)
            {
                return ExpressionParser.PromoteToReal(expr);
            }

            _diagnostics.ReportError("ERA1401", "Expected a numeric expression.", expr.Span, _fn.FilePath);
            return new RealLiteralExpr(0.0, expr.Span);
        }

        private ExprNode ParseCommaItemRawNumeric(TokenStream stream, VariableValueKind expectedKind)
        {
            ExprNode expr = _exprParser.ParseExpression(stream, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, expectedValueKind: expectedKind);
            if (expr.ValueKind == VariableValueKind.Int)
            {
                return expr;
            }

            if (expr.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
            {
                return expr;
            }

            _diagnostics.ReportError("ERA1401", "Expected an integer expression.", expr.Span, _fn.FilePath);
            return expectedKind == VariableValueKind.Real
                ? new RealLiteralExpr(0.0, expr.Span)
                : new IntLiteralExpr(0, expr.Span);
        }

        private ExprNode ParseCommaItemStr(TokenStream stream)
        {
            ExprNode expr = _exprParser.ParseExpression(stream, _fn, _fn.FilePath, _diagnostics, stopAtComma: true, expectedValueKind: VariableValueKind.Str);
            if (expr.ValueKind != VariableValueKind.Str)
            {
                _diagnostics.ReportError("ERA1402", "Expected a string expression.", expr.Span, _fn.FilePath);
                return new StrLiteralExpr(string.Empty, expr.Span);
            }

            return expr;
        }

        private static bool TryGetConstantBulkBaseIndex(ImmutableArray<ExprNode> subscripts, int valueCount, out long baseIdx)
        {
            baseIdx = 0;
            if (valueCount <= 0 || subscripts.Length > 3)
            {
                return false;
            }

            if (subscripts.Length == 0)
            {
                return true;
            }

            if (subscripts[^1] is IntLiteralExpr lit && lit.Value >= 0 && lit.Value <= int.MaxValue - valueCount)
            {
                baseIdx = lit.Value;
                return true;
            }

            return false;
        }

        private void EmitIntBulkArrayAssignment(VariableAccessExpr lhs, List<ExprNode> values)
        {
            var mark = _emitter.MarkTempRegs();
            ushort valBase = _emitter.AllocateContiguousIntRegs(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                _emitter.EmitIntExprInto(values[i], (ushort)(valBase + i));
            }

            int subCount = Math.Max(1, lhs.Subscripts.Length);
            if (IsOptimizationEnabled && TryGetConstantBulkBaseIndex(lhs.Subscripts, values.Count, out long baseIdx))
            {
                if (subCount == 1)
                {
                    for (int i = 0; i < values.Count; i++)
                    {
                        var elemAccess = new VariableAccessExpr(
                            lhs.Variable,
                            [new IntLiteralExpr(baseIdx + i, lhs.Span)],
                            IsBareArrayReference: false,
                            lhs.Span);
                        _emitter.EmitVariableStoreInt(elemAccess, (ushort)(valBase + i));
                    }
                }
                else if (subCount == 2
                    && lhs.Variable is { IsCharaData: true, IsByRef: false, IsCalc: false, ArrayRank: 1 }
                    && baseIdx + values.Count - 1 <= ushort.MaxValue)
                {
                    bool isImplicit = _emitter.TryGetImplicitCharaKind(lhs.Subscripts[0], out ImplicitCharaKind imp);
                    ushort lead0 = isImplicit ? (ushort)0 : _emitter.EmitExprToIntReg(lhs.Subscripts[0]);
                    ushort aux = BytecodeAbi.PackCharaAux(0, imp);
                    for (int i = 0; i < values.Count; i++)
                    {
                        _module.Emit(Instruction.Reg3(
                            OpCode.StoreCharaInt1DImm,
                            (ushort)(valBase + i),
                            lead0,
                            (ushort)(baseIdx + i),
                            lhs.Variable.SlotId,
                            aux));
                    }
                }
                else
                {
                    // Evaluate leading dynamic subscripts once, preserving exact order after RHS evaluation.
                    ushort lead0 = _emitter.EmitExprToIntReg(lhs.Subscripts[0]);
                    ushort lead1 = subCount == 3 ? _emitter.EmitExprToIntReg(lhs.Subscripts[1]) : (ushort)0;
                    ushort idxReg = _emitter.AllocateIntReg();
                    for (int i = 0; i < values.Count; i++)
                    {
                        _emitter.EmitLoadIntLiteral(idxReg, baseIdx + i);
                        _emitter.EmitResolvedStoreInt(
                            lhs.Variable,
                            (ushort)(valBase + i),
                            subCount,
                            lead0,
                            subCount == 2 ? idxReg : lead1,
                            subCount == 3 ? idxReg : (ushort)0);
                    }
                }

                _emitter.ReleaseTempRegs(mark);
                return;
            }

            _emitter.EmitSubscriptRegs(lhs.Subscripts, out ushort s0, out ushort s1, out ushort s2);
            ushort lastSubReg = _emitter.AllocateIntReg();
            ushort baseLastSub = subCount switch
            {
                1 => lhs.Subscripts.Length >= 1 ? s0 : lastSubReg,
                2 => s1,
                _ => s2,
            };
            if (lhs.Subscripts.Length == 0)
            {
                _emitter.EmitLoadIntLiteral(lastSubReg, 0);
            }
            else if (baseLastSub != lastSubReg)
            {
                _module.Emit(Instruction.Reg2(OpCode.MoveInt, lastSubReg, baseLastSub));
            }

            ushort oneReg = _emitter.AllocateIntReg();
            _emitter.EmitLoadIntLiteral(oneReg, 1);

            for (int i = 0; i < values.Count; i++)
            {
                ushort eff0 = subCount == 1 ? lastSubReg : s0;
                ushort eff1 = subCount == 2 ? lastSubReg : s1;
                ushort eff2 = subCount >= 3 ? lastSubReg : s2;
                _emitter.EmitResolvedStoreInt(lhs.Variable, (ushort)(valBase + i), subCount, eff0, eff1, eff2);
                if (i + 1 < values.Count)
                {
                    _module.Emit(Instruction.Reg3(OpCode.AddInt, lastSubReg, lastSubReg, oneReg));
                }
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void EmitStrBulkArrayAssignment(VariableAccessExpr lhs, List<ExprNode> values)
        {
            var mark = _emitter.MarkTempRegs();
            ushort valBase = _emitter.AllocateContiguousStrRegs(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                _emitter.EmitStrExprInto(values[i], (ushort)(valBase + i));
            }

            int subCount = Math.Max(1, lhs.Subscripts.Length);
            if (IsOptimizationEnabled && TryGetConstantBulkBaseIndex(lhs.Subscripts, values.Count, out long baseIdx))
            {
                if (subCount == 1)
                {
                    for (int i = 0; i < values.Count; i++)
                    {
                        var elemAccess = new VariableAccessExpr(
                            lhs.Variable,
                            [new IntLiteralExpr(baseIdx + i, lhs.Span)],
                            IsBareArrayReference: false,
                            lhs.Span);
                        _emitter.EmitVariableStoreStr(elemAccess, (ushort)(valBase + i));
                    }
                }
                else if (subCount == 2
                    && lhs.Variable is { IsCharaData: true, IsByRef: false, IsCalc: false, ArrayRank: 1 }
                    && baseIdx + values.Count - 1 <= ushort.MaxValue)
                {
                    bool isImplicit = _emitter.TryGetImplicitCharaKind(lhs.Subscripts[0], out ImplicitCharaKind imp);
                    ushort lead0 = isImplicit ? (ushort)0 : _emitter.EmitExprToIntReg(lhs.Subscripts[0]);
                    ushort aux = BytecodeAbi.PackCharaAux(0, imp);
                    for (int i = 0; i < values.Count; i++)
                    {
                        _module.Emit(Instruction.Reg3(
                            OpCode.StoreCharaStr1DImm,
                            (ushort)(valBase + i),
                            lead0,
                            (ushort)(baseIdx + i),
                            lhs.Variable.SlotId,
                            aux));
                    }
                }
                else
                {
                    // Evaluate leading dynamic subscripts once, preserving exact order after RHS evaluation.
                    ushort lead0 = _emitter.EmitExprToIntReg(lhs.Subscripts[0]);
                    ushort lead1 = subCount == 3 ? _emitter.EmitExprToIntReg(lhs.Subscripts[1]) : (ushort)0;
                    ushort idxReg = _emitter.AllocateIntReg();
                    for (int i = 0; i < values.Count; i++)
                    {
                        _emitter.EmitLoadIntLiteral(idxReg, baseIdx + i);
                        _emitter.EmitResolvedStoreStr(
                            lhs.Variable,
                            (ushort)(valBase + i),
                            subCount,
                            lead0,
                            subCount == 2 ? idxReg : lead1,
                            subCount == 3 ? idxReg : (ushort)0);
                    }
                }

                _emitter.ReleaseTempRegs(mark);
                return;
            }

            _emitter.EmitSubscriptRegs(lhs.Subscripts, out ushort s0, out ushort s1, out ushort s2);
            ushort lastSubReg = _emitter.AllocateIntReg();
            ushort baseLastSub = subCount switch
            {
                1 => lhs.Subscripts.Length >= 1 ? s0 : lastSubReg,
                2 => s1,
                _ => s2,
            };
            if (lhs.Subscripts.Length == 0)
            {
                _emitter.EmitLoadIntLiteral(lastSubReg, 0);
            }
            else if (baseLastSub != lastSubReg)
            {
                _module.Emit(Instruction.Reg2(OpCode.MoveInt, lastSubReg, baseLastSub));
            }

            ushort oneReg = _emitter.AllocateIntReg();
            _emitter.EmitLoadIntLiteral(oneReg, 1);

            for (int i = 0; i < values.Count; i++)
            {
                ushort eff0 = subCount == 1 ? lastSubReg : s0;
                ushort eff1 = subCount == 2 ? lastSubReg : s1;
                ushort eff2 = subCount >= 3 ? lastSubReg : s2;
                _emitter.EmitResolvedStoreStr(lhs.Variable, (ushort)(valBase + i), subCount, eff0, eff1, eff2);
                if (i + 1 < values.Count)
                {
                    _module.Emit(Instruction.Reg3(OpCode.AddInt, lastSubReg, lastSubReg, oneReg));
                }
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void EmitCompoundIntAssignment(VariableAccessExpr lhs, SourceSpan opSpan, OperatorKind assignOp, ExprNode rhs)
        {
            if (lhs.ValueKind == VariableValueKind.Real)
            {
                OpCode realOp = assignOp switch
                {
                    OperatorKind.AddAssign => OpCode.AddReal,
                    OperatorKind.SubAssign => OpCode.SubReal,
                    OperatorKind.MulAssign => OpCode.MulReal,
                    OperatorKind.DivAssign => OpCode.DivReal,
                    OperatorKind.ModAssign => OpCode.ModReal,
                    _ => OpCode.Nop,
                };
                if (realOp == OpCode.Nop)
                {
                    string opText = assignOp.ToString();
                    _diagnostics.ReportError("ERA1557", $"Invalid real compound assignment operator '{opText}'.", opSpan, _fn.FilePath, null, [opText]);
                    return;
                }

                var realMark = _emitter.MarkTempRegs();
                _emitter.EmitSubscriptRegs(lhs.Subscripts, out ushort rs0, out ushort rs1, out ushort rs2);
                ushort curRealReg = _emitter.AllocateIntReg();
                _emitter.EmitResolvedLoadInt(lhs.Variable, curRealReg, lhs.Subscripts.Length, rs0, rs1, rs2);
                ushort rhsRealReg = _emitter.EmitExprToIntReg(ExpressionParser.PromoteToReal(rhs));
                _module.Emit(Instruction.Reg3(realOp, curRealReg, curRealReg, rhsRealReg));
                _emitter.EmitResolvedStoreInt(lhs.Variable, curRealReg, lhs.Subscripts.Length, rs0, rs1, rs2);
                _emitter.ReleaseTempRegs(realMark);
                return;
            }

            if (rhs.ValueKind == VariableValueKind.Real && _options.SkiaRealNumericProfile)
            {
                OpCode mixedRealOp = assignOp switch
                {
                    OperatorKind.AddAssign => OpCode.AddReal,
                    OperatorKind.SubAssign => OpCode.SubReal,
                    OperatorKind.MulAssign => OpCode.MulReal,
                    OperatorKind.DivAssign => OpCode.DivReal,
                    OperatorKind.ModAssign => OpCode.ModReal,
                    _ => OpCode.Nop,
                };
                if (mixedRealOp != OpCode.Nop)
                {
                    var mixedMark = _emitter.MarkTempRegs();
                    _emitter.EmitSubscriptRegs(lhs.Subscripts, out ushort ms0, out ushort ms1, out ushort ms2);
                    ushort curIntReg = _emitter.AllocateIntReg();
                    _emitter.EmitResolvedLoadInt(lhs.Variable, curIntReg, lhs.Subscripts.Length, ms0, ms1, ms2);
                    _module.Emit(Instruction.Reg2(OpCode.IntToReal, curIntReg, curIntReg));
                    ushort rhsRealReg = _emitter.EmitExprToIntReg(rhs);
                    _module.Emit(Instruction.Reg3(mixedRealOp, curIntReg, curIntReg, rhsRealReg));
                    _module.Emit(Instruction.Reg2(OpCode.RealToInt, curIntReg, curIntReg));
                    _emitter.EmitResolvedStoreInt(lhs.Variable, curIntReg, lhs.Subscripts.Length, ms0, ms1, ms2);
                    _emitter.ReleaseTempRegs(mixedMark);
                    return;
                }

                rhs = ExpressionParser.TruncateToInt(rhs);
            }

            if (IsOptimizationEnabled
                && assignOp is OperatorKind.AddAssign or OperatorKind.SubAssign
                && _emitter.TryGetInt32Literal(rhs, out int compoundDelta32))
            {
                // Widen to long BEFORE negating so `-= (-32768)` (+32768) properly falls back instead of overflowing short!
                long signedDelta = assignOp == OperatorKind.SubAssign ? -(long)compoundDelta32 : compoundDelta32;
                if (signedDelta is >= short.MinValue and <= short.MaxValue
                    && _emitter.TryEmitAddStoreStaticInt1DImm(lhs, (short)signedDelta, isPrefix: true, discardDst: true, dstReg: 0))
                {
                    return;
                }
            }

            var mark = _emitter.MarkTempRegs();
            ushort curReg;
            bool rhsIsPureForChara = FunctionBytecodeEmitter.IsPureCannotMutateImplicitChara(rhs);

            // Optimized character 0D / 1D constant-element compound assignment:
            // Snapshot chara subscript when RHS can mutate TARGET/MASTER/PLAYER/ASSI!
            bool usedChara1DImm = false;
            ushort charaImmReg = 0;
            ushort charaImmElem = 0;
            ushort charaImmAux = 0;
            bool usedPureStatic1DImm = false;

            if (IsOptimizationEnabled
                && lhs.Variable is { IsCharaData: true, IsByRef: false, IsCalc: false } cv)
            {
                if (cv.ArrayRank == 0 && lhs.Subscripts.Length == 1)
                {
                    ImplicitCharaKind imp = ImplicitCharaKind.Reg;
                    bool useImplicit = rhsIsPureForChara && _emitter.TryGetImplicitCharaKind(lhs.Subscripts[0], out imp);
                    charaImmReg = useImplicit ? (ushort)0 : _emitter.EmitExprToIntReg(lhs.Subscripts[0]);
                    charaImmElem = 0;
                    charaImmAux = BytecodeAbi.PackCharaAux(1, useImplicit ? imp : ImplicitCharaKind.Reg);
                    curReg = _emitter.AllocateIntReg();
                    _module.Emit(Instruction.Reg3(OpCode.LoadCharaInt1DImm, curReg, charaImmReg, charaImmElem, cv.SlotId, charaImmAux));
                    usedChara1DImm = true;
                }
                else if (cv.ArrayRank == 1
                    && lhs.Subscripts.Length == 2
                    && _emitter.TryGetInt32Literal(lhs.Subscripts[1], out int elemIdx)
                    && elemIdx is >= 0 and <= ushort.MaxValue)
                {
                    ImplicitCharaKind imp = ImplicitCharaKind.Reg;
                    bool useImplicit = rhsIsPureForChara && _emitter.TryGetImplicitCharaKind(lhs.Subscripts[0], out imp);
                    charaImmReg = useImplicit ? (ushort)0 : _emitter.EmitExprToIntReg(lhs.Subscripts[0]);
                    charaImmElem = (ushort)elemIdx;
                    charaImmAux = BytecodeAbi.PackCharaAux(0, useImplicit ? imp : ImplicitCharaKind.Reg);
                    curReg = _emitter.AllocateIntReg();
                    _module.Emit(Instruction.Reg3(OpCode.LoadCharaInt1DImm, curReg, charaImmReg, charaImmElem, cv.SlotId, charaImmAux));
                    usedChara1DImm = true;
                }
                else
                {
                    curReg = 0;
                }
            }
            else if (IsOptimizationEnabled
                && lhs.Variable is { IsCharaData: false, IsByRef: false, IsCalc: false, ArrayRank: 1 }
                && lhs.Variable.Scope != VariableScopeKind.Reference
                && lhs.Subscripts.Length == 1
                && _emitter.TryGetInt32Literal(lhs.Subscripts[0], out int staticIdx)
                && staticIdx >= 0)
            {
                curReg = _emitter.AllocateIntReg();
                _emitter.EmitVariableLoadInt(lhs, curReg);
                usedPureStatic1DImm = true;
            }
            else
            {
                curReg = 0;
            }

            ushort s0 = 0, s1 = 0, s2 = 0;
            if (!usedChara1DImm && !usedPureStatic1DImm)
            {
                _emitter.EmitSubscriptRegs(lhs.Subscripts, out s0, out s1, out s2);
                curReg = _emitter.AllocateIntReg();
                _emitter.EmitResolvedLoadInt(lhs.Variable, curReg, lhs.Subscripts.Length, s0, s1, s2);
            }

            if (IsOptimizationEnabled
                && assignOp is OperatorKind.AddAssign or OperatorKind.SubAssign or OperatorKind.MulAssign
                && _emitter.TryGetInt32Literal(rhs, out int rhsImm))
            {
                OpCode immOp = assignOp switch
                {
                    OperatorKind.AddAssign => OpCode.AddIntImm,
                    OperatorKind.SubAssign => OpCode.SubIntImm,
                    _ => OpCode.MulIntImm,
                };
                _module.Emit(Instruction.Reg2(immOp, curReg, curReg, rhsImm, aux: 0));
            }
            else
            {
                ushort rhsReg = _emitter.EmitExprToIntReg(rhs);
                OpCode op = assignOp switch
                {
                    OperatorKind.AddAssign => OpCode.AddInt,
                    OperatorKind.SubAssign => OpCode.SubInt,
                    OperatorKind.MulAssign => OpCode.MulInt,
                    OperatorKind.DivAssign => OpCode.DivInt,
                    OperatorKind.ModAssign => OpCode.ModInt,
                    OperatorKind.BitAndAssign => OpCode.BitAnd,
                    OperatorKind.BitOrAssign => OpCode.BitOr,
                    OperatorKind.BitXorAssign => OpCode.BitXor,
                    OperatorKind.ShiftLeftAssign => OpCode.ShiftLeft,
                    OperatorKind.ShiftRightAssign => OpCode.ShiftRight,
                    _ => OpCode.AddInt,
                };
                _module.Emit(Instruction.Reg3(op, curReg, curReg, rhsReg));
            }

            if (usedChara1DImm)
            {
                _module.Emit(Instruction.Reg3(OpCode.StoreCharaInt1DImm, curReg, charaImmReg, charaImmElem, lhs.Variable.SlotId, charaImmAux));
            }
            else if (usedPureStatic1DImm)
            {
                _emitter.EmitVariableStoreInt(lhs, curReg);
            }
            else
            {
                _emitter.EmitResolvedStoreInt(lhs.Variable, curReg, lhs.Subscripts.Length, s0, s1, s2);
            }

            _emitter.ReleaseTempRegs(mark);
        }
    }
}
