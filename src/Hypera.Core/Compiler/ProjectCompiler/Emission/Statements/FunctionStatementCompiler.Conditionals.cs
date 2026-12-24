using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private const int SelectDenseMinCount = 4;
        private const ulong SelectDenseMaxSpan = 65536UL;
        private const ulong SelectDenseMinDensityNumerator = 35UL; // 35 / 100 = 0.35
        private const ulong SelectDenseMinDensityDenominator = 100UL;
        private const int SelectSparseMinCount = 8;
        private const int SelectStringMinCount = 6;
        private const ulong SelectMaxRangeToExpand = 256UL;

        private readonly Dictionary<IfBlockFrame, int> _ifExtraFalseJumpCounts = new();
        private readonly Dictionary<SelectCaseFrame, SelectCaseTableState> _selectTableStates = new();
        private int _lastSelectScanHint;

        private sealed class SelectCaseTableState(VariableValueKind kind)
        {
            public VariableValueKind Kind { get; } = kind;
            public int DispatchStubPc { get; set; } = -1;
            public bool IsCollectingPrefix { get; set; } = true;
            public int FallbackPc { get; set; } = -1;
            public Dictionary<long, int>? IntTargets { get; } = kind == VariableValueKind.Int ? [] : null;
            public Dictionary<string, int>? StrTargets { get; } = kind == VariableValueKind.Str ? new(StringComparer.Ordinal) : null;
            public List<(string Key, int TargetPc)>? StrOrdered { get; } = kind == VariableValueKind.Str ? [] : null;
        }

        private readonly record struct IntDenseCluster(long MinKey, ulong Span, List<(long Key, int TargetPc)> Entries);

        private readonly record struct IntDispatchPlan(
            List<IntDenseCluster> DenseClusters,
            List<(long Key, int TargetPc)> Outliers)
        {
            public bool HasAnyTable => DenseClusters.Count > 0 || Outliers.Count >= SelectSparseMinCount;
            public bool IsSingleDenseTable => DenseClusters.Count == 1 && Outliers.Count == 0;
            public bool IsSingleSparseTable => DenseClusters.Count == 0 && Outliers.Count >= SelectSparseMinCount;
        }

        private bool IsOptimizationEnabled =>
            _options.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized;

        private void RecordIfFalseJumps(IfBlockFrame frame, List<int> falseJumps)
        {
            if (falseJumps.Count == 0)
            {
                frame.LastFalseJumpIndex = -1;
                return;
            }

            frame.LastFalseJumpIndex = falseJumps[0];
            if (falseJumps.Count > 1)
            {
                // Keep extra false jumps at the tail of EndJumps so unclosed IF blocks under CompatiErrorLine
                // are also patched to eofPc without touching ErbProjectCompiler.FunctionEmission.cs.
                for (int i = 1; i < falseJumps.Count; i++)
                {
                    frame.EndJumps.Add(falseJumps[i]);
                }

                _ifExtraFalseJumpCounts[frame] = falseJumps.Count - 1;
            }
        }

        private void PatchIfFalseJumps(IfBlockFrame frame, int targetPc)
        {
            if (frame.LastFalseJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.LastFalseJumpIndex, targetPc);
                frame.LastFalseJumpIndex = -1;
            }

            if (_ifExtraFalseJumpCounts.Remove(frame, out int extraCount) && extraCount > 0)
            {
                int start = frame.EndJumps.Count - extraCount;
                for (int i = start; i < frame.EndJumps.Count; i++)
                {
                    _module.PatchImmediate(frame.EndJumps[i], targetPc);
                }

                frame.EndJumps.RemoveRange(start, extraCount);
            }
        }

        // --- IF / ELSEIF / ELSE / ENDIF / SIF ---

        private void CompileIfOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode cond = ParseSingleConditionArg("IF", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                cond = new IntLiteralExpr(0, lineSpan);
            }

            var frame = new IfBlockFrame(lineSpan);
            var mark = _emitter.MarkTempRegs();
            if (IsOptimizationEnabled)
            {
                var falseJumps = new List<int>(4);
                _emitter.EmitBranchIfFalse(cond, falseJumps);
                RecordIfFalseJumps(frame, falseJumps);
            }
            else
            {
                ushort condReg = _emitter.EmitExprToIntReg(cond);
                frame.LastFalseJumpIndex = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            }

            _emitter.ReleaseTempRegs(mark);
            _ifStack.Push(frame);
        }

        private void CompileElseIf(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (_ifStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1730", "Unmatched 'ELSEIF' outside any 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            IfBlockFrame frame = _ifStack.Peek();
            if (frame.HasSeenElse)
            {
                _diagnostics.ReportError("ERA1731", "'ELSEIF' cannot appear after 'ELSE' in the same 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            int bodyEndJump = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
            PatchIfFalseJumps(frame, _module.CurrentPc);
            frame.EndJumps.Add(bodyEndJump);

            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode cond = ParseSingleConditionArg("ELSEIF", line, argSpan, argCol, lineSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                cond = new IntLiteralExpr(0, lineSpan);
            }

            var mark = _emitter.MarkTempRegs();
            if (IsOptimizationEnabled)
            {
                var falseJumps = new List<int>(4);
                _emitter.EmitBranchIfFalse(cond, falseJumps);
                RecordIfFalseJumps(frame, falseJumps);
            }
            else
            {
                ushort condReg = _emitter.EmitExprToIntReg(cond);
                frame.LastFalseJumpIndex = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            }

            _emitter.ReleaseTempRegs(mark);
        }

        private void CompileElse(SourceSpan lineSpan)
        {
            if (_ifStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1732", "Unmatched 'ELSE' outside any 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            IfBlockFrame frame = _ifStack.Peek();
            if (frame.HasSeenElse)
            {
                _diagnostics.ReportError("ERA1733", "Duplicate 'ELSE' in the same 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            frame.HasSeenElse = true;
            int bodyEndJump = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
            PatchIfFalseJumps(frame, _module.CurrentPc);
            frame.EndJumps.Add(bodyEndJump);
        }

        private void CompileEndIf(SourceSpan lineSpan)
        {
            if (_ifStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1734", "Unmatched 'ENDIF' outside any 'IF' block.", lineSpan, _fn.FilePath);
                return;
            }

            IfBlockFrame frame = _ifStack.Pop();
            int endPc = _module.CurrentPc;
            PatchIfFalseJumps(frame, endPc);

            foreach (int jmp in frame.EndJumps)
            {
                _module.PatchImmediate(jmp, endPc);
            }
        }

        private void CompileSif(PreprocessedLine sifLine, ReadOnlySpan<char> argSpan, int argCol, SourceSpan sifSpan, ref int nextIndex)
        {
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            ExprNode cond = ParseSingleConditionArg("SIF", sifLine, argSpan, argCol, sifSpan);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, sifSpan))
            {
                // Skip the SIF target line without emitting it so source-map PC monotonicity is preserved.
                if (nextIndex < _lines.Count)
                {
                    nextIndex++;
                }

                return;
            }

            if (nextIndex >= _lines.Count)
            {
                _diagnostics.ReportError("ERA1735", "'SIF' at end of function has no target statement.", sifSpan, _fn.FilePath);
                return;
            }

            PreprocessedLine targetLine = _lines[nextIndex];
            ReadOnlySpan<char> targetTrimmed = TrimLeadingSpaces(targetLine.Text.AsSpan());
            if (targetTrimmed.IsEmpty || targetTrimmed[0] == '$')
            {
                _diagnostics.ReportError("ERA1736", "Goto '$label' cannot be the target of 'SIF'.", targetLine.CreateSpan(0, targetLine.Text.Length), _fn.FilePath);
                return;
            }

            ReadFirstKeyword(targetTrimmed, out ReadOnlySpan<char> targetKw, out _);
            if (!targetKw.IsEmpty
                && BuiltinInstructionCatalog.TryGet(targetKw.ToString(), _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? targetSpec)
                && targetSpec is { IsPartial: true })
            {
                _diagnostics.ReportError(
                    "ERA1737",
                    $"Block/partial instruction '{targetSpec.Name}' cannot be the target of 'SIF'.",
                    targetLine.CreateSpan(0, targetLine.Text.Length),
                    _fn.FilePath,
                    null,
                    [targetSpec.Name]);
                return;
            }

            bool hasInterveningBlankOrCommentLine = targetLine.LineNo > sifLine.EndLineNo + 1;
            if (hasInterveningBlankOrCommentLine && _options.SifBlankLineBehavior == SifBlankLineBehavior.EramakerBlankLineConsumesCondition)
            {
                var m = _emitter.MarkTempRegs();
                _ = _emitter.EmitExprToIntReg(cond);
                _emitter.ReleaseTempRegs(m);
                CompileStatementAt(ref nextIndex);
                return;
            }

            var mark = _emitter.MarkTempRegs();
            if (IsOptimizationEnabled)
            {
                var skipJumps = new List<int>(4);
                _emitter.EmitBranchIfFalse(cond, skipJumps);
                _emitter.ReleaseTempRegs(mark);

                CompileStatementAt(ref nextIndex);
                int afterSifPc = _module.CurrentPc;
                foreach (int jmpSkip in skipJumps)
                {
                    _module.PatchImmediate(jmpSkip, afterSifPc);
                }

                return;
            }

            ushort condReg = _emitter.EmitExprToIntReg(cond);
            int jmpSkipSingle = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condReg, immediate: 0));
            _emitter.ReleaseTempRegs(mark);

            CompileStatementAt(ref nextIndex);
            _module.PatchImmediate(jmpSkipSingle, _module.CurrentPc);
        }

        // --- SELECTCASE / CASE / CASEELSE / ENDSELECT ---

        private void CompileSelectCaseOpen(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (argSpan.IsEmpty)
            {
                _diagnostics.ReportError("ERA1740", "Missing expression after 'SELECTCASE'.", lineSpan, _fn.FilePath);
                return;
            }

            // Every open block holds its value in a register; compiling thousands of them takes quadratic time.
            if (_selectStack.Count >= CompileLimits.MaxBlockNesting)
            {
                _diagnostics.ReportError(
                    "ERA1129",
                    $"'SELECTCASE' blocks are nested more than {CompileLimits.MaxBlockNesting} deep.",
                    lineSpan,
                    _fn.FilePath,
                    null,
                    [CompileLimits.MaxBlockNesting.ToString()]);
                return;
            }

            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ExprNode subject = _exprParser.ParseExpression(ts, _fn, _fn.FilePath, _diagnostics);
            if (!ts.IsAtEnd)
            {
                string tok = ts.Current.Text ?? ts.Current.Kind.ToString();
                _diagnostics.ReportError("ERA1741", $"Unexpected token '{tok}' in 'SELECTCASE'.", ts.Current.Span, _fn.FilePath, null, [tok]);
            }

            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                subject = new IntLiteralExpr(0, lineSpan);
            }

            ushort subjectReg;
            if (subject.ValueKind == VariableValueKind.Str)
            {
                subjectReg = _emitter.AllocateStrReg();
                _emitter.EmitStrExprInto(subject, subjectReg);
            }
            else
            {
                subjectReg = _emitter.AllocateIntReg();
                _emitter.EmitIntExprInto(subject, subjectReg);
            }

            var frame = new SelectCaseFrame(lineSpan, subject.ValueKind, subjectReg);
            _selectStack.Push(frame);

            // HEB v4 Phase 3: strictly exclude SkiaReal (-0.0 == +0.0 bit mismatch, NaN != NaN) and DebugUnoptimized.
            if (IsOptimizationEnabled
                && subject.ValueKind is VariableValueKind.Int or VariableValueKind.Str
                && ShouldUseSelectCaseJumpTable(line, subject.ValueKind))
            {
                _selectTableStates[frame] = new SelectCaseTableState(subject.ValueKind);
            }
        }

        private void CompileCaseClause(PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            if (_selectStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1742", "Unmatched 'CASE' outside any 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            SelectCaseFrame frame = _selectStack.Peek();
            if (frame.HasSeenCaseElse)
            {
                _diagnostics.ReportError("ERA1743", "'CASE' cannot appear after 'CASEELSE'.", lineSpan, _fn.FilePath);
                return;
            }

            _selectTableStates.TryGetValue(frame, out SelectCaseTableState? tableState);

            if (frame.HasSeenAnyClause)
            {
                frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                if (frame.PendingMissJumpIndex >= 0)
                {
                    _module.PatchImmediate(frame.PendingMissJumpIndex, _module.CurrentPc);
                    frame.PendingMissJumpIndex = -1;
                }
            }
            else
            {
                if (frame.PreCaseDispatchJumpIndex >= 0)
                {
                    _module.PatchImmediate(frame.PreCaseDispatchJumpIndex, _module.CurrentPc);
                    frame.PreCaseDispatchJumpIndex = -1;
                }

                if (tableState is not null && tableState.DispatchStubPc < 0)
                {
                    // Reserve 1-instruction slot right after SELECTCASE subject (and after any pre-CASE $labels).
                    // Single-table switches patch this in-place (zero extra jumps); multi-stage switches patch to Jump(dispatchPc).
                    tableState.DispatchStubPc = _module.Emit(Instruction.Simple(OpCode.Nop));
                }
            }

            frame.HasSeenAnyClause = true;
            int clauseStartPc = _module.CurrentPc;
            int prevDiag = _diagnostics.Count;
            int prevErr = _diagnostics.ErrorCount;
            TokenStream ts = MakeStream(argSpan.ToString(), line, argCol, lineSpan);
            ImmutableArray<CaseClauseCondition> conditions = _exprParser.ParseCaseClauseConditions(ts, frame.SubjectKind, _fn, _fn.FilePath, _diagnostics);
            if (TryEmitCompatiHeaderTrap(prevDiag, prevErr, lineSpan))
            {
                if (tableState is { IsCollectingPrefix: true })
                {
                    tableState.IsCollectingPrefix = false;
                    tableState.FallbackPc = clauseStartPc;
                }

                frame.PendingMissJumpIndex = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
                return;
            }

            if (tableState is { IsCollectingPrefix: true })
            {
                if (frame.SubjectKind == VariableValueKind.Int
                    && TryExtractConstantIntCaseKeys(conditions, out List<long>? intKeys))
                {
                    int targetPc = _module.CurrentPc;
                    Dictionary<long, int> map = tableState.IntTargets!;
                    for (int k = 0; k < intKeys!.Count; k++)
                    {
                        // First-match wins on duplicate keys across clauses and within a clause.
                        map.TryAdd(intKeys[k], targetPc);
                    }

                    return;
                }

                if (frame.SubjectKind == VariableValueKind.Str
                    && TryExtractConstantStrCaseKeys(conditions, out List<string>? strKeys))
                {
                    int targetPc = _module.CurrentPc;
                    Dictionary<string, int> map = tableState.StrTargets!;
                    List<(string Key, int TargetPc)> ordered = tableState.StrOrdered!;
                    for (int k = 0; k < strKeys!.Count; k++)
                    {
                        string key = strKeys[k];
                        if (map.TryAdd(key, targetPc))
                        {
                            ordered.Add((key, targetPc));
                        }
                    }

                    return;
                }

                // Non-tableable CASE terminates the constant prefix; unmatched prefix keys jump here.
                tableState.IsCollectingPrefix = false;
                tableState.FallbackPc = clauseStartPc;
            }

            bool invertTail = IsOptimizationEnabled && conditions.Length > 0;
            var matchBodyJumps = new List<int>(invertTail ? Math.Max(0, conditions.Length - 1) : conditions.Length);
            for (int i = 0; i < conditions.Length; i++)
            {
                CaseClauseCondition c = conditions[i];
                bool isInvertedLast = invertTail && i == conditions.Length - 1;
                var mark = _emitter.MarkTempRegs();
                ushort cmpReg = _emitter.AllocateIntReg();

                switch (c.Kind)
                {
                    case CaseMatchKind.Exact:
                        if (frame.SubjectKind == VariableValueKind.Str)
                        {
                            ushort valReg = _emitter.EmitExprToStrReg(c.PrimaryExpr);
                            _module.Emit(Instruction.Reg3(OpCode.CmpEqStr, cmpReg, frame.SubjectReg, valReg));
                        }
                        else if (frame.SubjectKind == VariableValueKind.Real)
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            _module.Emit(Instruction.Reg3(OpCode.CmpEqReal, cmpReg, frame.SubjectReg, valReg));
                        }
                        else
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            _module.Emit(Instruction.Reg3(OpCode.CmpEqInt, cmpReg, frame.SubjectReg, valReg));
                        }

                        break;

                    case CaseMatchKind.IsRelational:
                        if (frame.SubjectKind == VariableValueKind.Str)
                        {
                            ushort valReg = _emitter.EmitExprToStrReg(c.PrimaryExpr);
                            OpCode strOp = c.RelationalOperator switch
                            {
                                OperatorKind.Equal => OpCode.CmpEqStr,
                                OperatorKind.NotEqual => OpCode.CmpNeStr,
                                OperatorKind.Less => OpCode.CmpLtStr,
                                OperatorKind.LessEqual => OpCode.CmpLeStr,
                                OperatorKind.Greater => OpCode.CmpGtStr,
                                OperatorKind.GreaterEqual => OpCode.CmpGeStr,
                                _ => OpCode.CmpEqStr,
                            };
                            _module.Emit(Instruction.Reg3(strOp, cmpReg, frame.SubjectReg, valReg));
                        }
                        else if (frame.SubjectKind == VariableValueKind.Real)
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            OpCode realOp = c.RelationalOperator switch
                            {
                                OperatorKind.Equal => OpCode.CmpEqReal,
                                OperatorKind.NotEqual => OpCode.CmpNeReal,
                                OperatorKind.Less => OpCode.CmpLtReal,
                                OperatorKind.LessEqual => OpCode.CmpLeReal,
                                OperatorKind.Greater => OpCode.CmpGtReal,
                                OperatorKind.GreaterEqual => OpCode.CmpGeReal,
                                _ => OpCode.CmpEqReal,
                            };
                            _module.Emit(Instruction.Reg3(realOp, cmpReg, frame.SubjectReg, valReg));
                        }
                        else
                        {
                            ushort valReg = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                            OpCode intOp = c.RelationalOperator switch
                            {
                                OperatorKind.Equal => OpCode.CmpEqInt,
                                OperatorKind.NotEqual => OpCode.CmpNeInt,
                                OperatorKind.Less => OpCode.CmpLtInt,
                                OperatorKind.LessEqual => OpCode.CmpLeInt,
                                OperatorKind.Greater => OpCode.CmpGtInt,
                                OperatorKind.GreaterEqual => OpCode.CmpGeInt,
                                _ => OpCode.CmpEqInt,
                            };
                            _module.Emit(Instruction.Reg3(intOp, cmpReg, frame.SubjectReg, valReg));
                        }

                        break;

                    case CaseMatchKind.RangeTo:
                        {
                            ushort geReg = _emitter.AllocateIntReg();
                            ExprNode upper = c.SecondaryExpr ?? c.PrimaryExpr;
                            if (frame.SubjectKind == VariableValueKind.Str)
                            {
                                ushort lo = _emitter.EmitExprToStrReg(c.PrimaryExpr);
                                ushort hi = _emitter.EmitExprToStrReg(upper);
                                _module.Emit(Instruction.Reg3(OpCode.CmpGeStr, geReg, frame.SubjectReg, lo));
                                _module.Emit(Instruction.Reg3(OpCode.CmpLeStr, cmpReg, frame.SubjectReg, hi));
                            }
                            else if (frame.SubjectKind == VariableValueKind.Real)
                            {
                                ushort lo = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                                ushort hi = _emitter.EmitExprToIntReg(upper);
                                _module.Emit(Instruction.Reg3(OpCode.CmpGeReal, geReg, frame.SubjectReg, lo));
                                _module.Emit(Instruction.Reg3(OpCode.CmpLeReal, cmpReg, frame.SubjectReg, hi));
                            }
                            else
                            {
                                ushort lo = _emitter.EmitExprToIntReg(c.PrimaryExpr);
                                ushort hi = _emitter.EmitExprToIntReg(upper);
                                _module.Emit(Instruction.Reg3(OpCode.CmpGeInt, geReg, frame.SubjectReg, lo));
                                _module.Emit(Instruction.Reg3(OpCode.CmpLeInt, cmpReg, frame.SubjectReg, hi));
                            }

                            _module.Emit(Instruction.Reg3(OpCode.LogicalAnd, cmpReg, geReg, cmpReg));
                            break;
                        }
                }

                // Keeping the exact Cmp* opcode and only flipping JumpIfTrue -> JumpIfFalse strictly preserves IEEE-754 NaN semantics.
                if (isInvertedLast)
                {
                    frame.PendingMissJumpIndex = _module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, cmpReg, immediate: 0));
                }
                else
                {
                    matchBodyJumps.Add(_module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, cmpReg, immediate: 0)));
                }

                _emitter.ReleaseTempRegs(mark);
            }

            if (!invertTail)
            {
                frame.PendingMissJumpIndex = _module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0));
            }

            int bodyStartPc = _module.CurrentPc;
            foreach (int j in matchBodyJumps)
            {
                _module.PatchImmediate(j, bodyStartPc);
            }
        }

        private void CompileCaseElse(SourceSpan lineSpan)
        {
            if (_selectStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1745", "Unmatched 'CASEELSE' outside any 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            SelectCaseFrame frame = _selectStack.Peek();
            if (frame.HasSeenCaseElse)
            {
                _diagnostics.ReportError("ERA1746", "Duplicate 'CASEELSE' in 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            if (frame.HasSeenAnyClause)
            {
                frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                if (frame.PendingMissJumpIndex >= 0)
                {
                    _module.PatchImmediate(frame.PendingMissJumpIndex, _module.CurrentPc);
                    frame.PendingMissJumpIndex = -1;
                }
            }
            else if (frame.PreCaseDispatchJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PreCaseDispatchJumpIndex, _module.CurrentPc);
                frame.PreCaseDispatchJumpIndex = -1;
            }

            if (_selectTableStates.TryGetValue(frame, out SelectCaseTableState? tableState)
                && tableState.IsCollectingPrefix)
            {
                tableState.IsCollectingPrefix = false;
                tableState.FallbackPc = _module.CurrentPc;
            }

            frame.HasSeenAnyClause = true;
            frame.HasSeenCaseElse = true;
        }

        private void CompileEndSelect(SourceSpan lineSpan)
        {
            if (_selectStack.Count == 0)
            {
                _diagnostics.ReportError("ERA1747", "Unmatched 'ENDSELECT' outside any 'SELECTCASE' block.", lineSpan, _fn.FilePath);
                return;
            }

            SelectCaseFrame frame = _selectStack.Pop();
            if (_selectTableStates.Remove(frame, out SelectCaseTableState? tableState)
                && tableState.DispatchStubPc >= 0)
            {
                FinalizeSelectCaseDispatch(frame, tableState);
            }

            int endPc = _module.CurrentPc;
            if (frame.PreCaseDispatchJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PreCaseDispatchJumpIndex, endPc);
            }

            if (frame.PendingMissJumpIndex >= 0)
            {
                _module.PatchImmediate(frame.PendingMissJumpIndex, endPc);
            }

            foreach (int j in frame.EndJumps)
            {
                _module.PatchImmediate(j, endPc);
            }
        }

        private int FindSelectOpenLineIndex(PreprocessedLine line)
        {
            int count = _lines.Count;
            int start = Math.Clamp(_lastSelectScanHint, 0, count);
            for (int i = start; i < count; i++)
            {
                PreprocessedLine candidate = _lines[i];
                if (candidate.LineNo == line.LineNo
                    && candidate.FileId == line.FileId
                    && candidate.StartColumn == line.StartColumn
                    && ReferenceEquals(candidate.Text, line.Text))
                {
                    _lastSelectScanHint = i + 1;
                    return i;
                }
            }

            for (int i = 0; i < start; i++)
            {
                PreprocessedLine candidate = _lines[i];
                if (candidate.LineNo == line.LineNo
                    && candidate.FileId == line.FileId
                    && candidate.StartColumn == line.StartColumn
                    && ReferenceEquals(candidate.Text, line.Text))
                {
                    _lastSelectScanHint = i + 1;
                    return i;
                }
            }

            return -1;
        }

        private bool ShouldUseSelectCaseJumpTable(PreprocessedLine openLine, VariableValueKind subjectKind)
        {
            int openIdx = FindSelectOpenLineIndex(openLine);
            if (openIdx < 0)
            {
                return false;
            }

            StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            HashSet<long>? distinctInts = subjectKind == VariableValueKind.Int ? [] : null;
            HashSet<string>? distinctStrs = subjectKind == VariableValueKind.Str ? new(StringComparer.Ordinal) : null;
            var probeDiags = new DiagnosticBag();

            bool collectingPrefix = true;
            bool sawEndSelect = false;
            bool inDataBlock = false;
            int selectDepth = 0;

            Action<string, string, SourceSpan, ImmutableArray<string>>? savedMissingHandler = _exprParser.MissingFunctionHandler;
            _exprParser.MissingFunctionHandler = null;
            try
            {
                for (int i = openIdx + 1; i < _lines.Count; i++)
                {
                    PreprocessedLine cur = _lines[i];
                    ReadOnlySpan<char> trimmed = TrimLeadingSpaces(cur.Text.AsSpan());
                    if (trimmed.IsEmpty || trimmed[0] == '$')
                    {
                        continue;
                    }

                    ReadFirstKeyword(trimmed, out ReadOnlySpan<char> kw, out ReadOnlySpan<char> rest);
                    if (kw.IsEmpty)
                    {
                        continue;
                    }

                    if (inDataBlock)
                    {
                        if (kw.Equals("ENDDATA", cmp))
                        {
                            inDataBlock = false;
                        }

                        continue;
                    }

                    if (kw.Equals("SELECTCASE", cmp))
                    {
                        selectDepth++;
                        continue;
                    }

                    if (kw.Equals("ENDSELECT", cmp))
                    {
                        if (selectDepth == 0)
                        {
                            sawEndSelect = true;
                            break;
                        }

                        selectDepth--;
                        continue;
                    }

                    if (BuiltinInstructionCatalog.TryGet(kw.ToString(), _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec)
                        && spec is not null
                        && (spec.Kind == BuiltinInstructionKind.STRDATA || (spec.Traits & InstructionTraitFlags.IsPrintData) != 0))
                    {
                        inDataBlock = true;
                        continue;
                    }

                    if (selectDepth != 0 || !collectingPrefix)
                    {
                        continue;
                    }

                    if (kw.Equals("CASEELSE", cmp))
                    {
                        collectingPrefix = false;
                        continue;
                    }

                    if (!kw.Equals("CASE", cmp))
                    {
                        continue;
                    }

                    // Validate separator matches normal statement dispatch before probing CASE conditions.
                    ReadOnlySpan<char> argSpan = rest;
                    if (!argSpan.IsEmpty)
                    {
                        char sep = argSpan[0];
                        if (sep != ' ' && sep != '\t' && (!_options.SystemAllowFullSpace || sep != '\u3000'))
                        {
                            collectingPrefix = false;
                            continue;
                        }

                        int ws = 0;
                        while (ws < argSpan.Length
                            && (argSpan[ws] == ' ' || argSpan[ws] == '\t' || (_options.SystemAllowFullSpace && argSpan[ws] == '\u3000')))
                        {
                            ws++;
                        }

                        argSpan = argSpan[ws..];
                    }

                    int leadSkip = cur.Text.Length - trimmed.Length;
                    int argCol = cur.StartColumn + (cur.Text.Length - argSpan.Length);
                    SourceSpan curSpan = cur.CreateSpan(leadSkip, trimmed.Length);
                    int errBefore = probeDiags.ErrorCount;
                    TokenStream ts = MakeStream(argSpan.ToString(), cur, argCol, curSpan);
                    ImmutableArray<CaseClauseCondition> conds = _exprParser.ParseCaseClauseConditions(ts, subjectKind, _fn, _fn.FilePath, probeDiags);
                    if (probeDiags.ErrorCount > errBefore)
                    {
                        collectingPrefix = false;
                        continue;
                    }

                    if (subjectKind == VariableValueKind.Int)
                    {
                        if (!TryExtractConstantIntCaseKeys(conds, out List<long>? keys))
                        {
                            collectingPrefix = false;
                            continue;
                        }

                        for (int k = 0; k < keys!.Count; k++)
                        {
                            distinctInts!.Add(keys[k]);
                        }
                    }
                    else
                    {
                        if (!TryExtractConstantStrCaseKeys(conds, out List<string>? keys))
                        {
                            collectingPrefix = false;
                            continue;
                        }

                        for (int k = 0; k < keys!.Count; k++)
                        {
                            distinctStrs!.Add(keys[k]);
                        }
                    }
                }
            }
            finally
            {
                _exprParser.MissingFunctionHandler = savedMissingHandler;
            }

            if (!sawEndSelect)
            {
                // Keep unclosed SELECTCASE on linear path for CompatiErrorLine recovery.
                return false;
            }

            if (subjectKind == VariableValueKind.Str)
            {
                return distinctStrs!.Count >= SelectStringMinCount;
            }

            if (distinctInts!.Count < SelectDenseMinCount)
            {
                return false;
            }

            var dummyEntries = new List<(long Key, int TargetPc)>(distinctInts.Count);
            foreach (long key in distinctInts)
            {
                dummyEntries.Add((key, 0));
            }

            dummyEntries.Sort(static (a, b) => a.Key.CompareTo(b.Key));
            return PlanIntDispatch(dummyEntries).HasAnyTable;
        }

        private static bool TryGetCaseIntLiteral(ExprNode expr, out long value)
        {
            switch (expr)
            {
                case IntLiteralExpr lit:
                    value = lit.Value;
                    return true;

                case UnaryExpr un when un.Operand.ValueKind == VariableValueKind.Int
                    && TryGetCaseIntLiteral(un.Operand, out long uVal):
                    switch (un.Operator)
                    {
                        case OperatorKind.Plus: value = uVal; return true;
                        case OperatorKind.Minus: value = unchecked(-uVal); return true;
                        case OperatorKind.BitNot: value = ~uVal; return true;
                        case OperatorKind.LogicalNot: value = uVal == 0 ? 1L : 0L; return true;
                    }

                    break;

                case BinaryExpr bin when bin.Left.ValueKind == VariableValueKind.Int
                    && bin.Right.ValueKind == VariableValueKind.Int
                    && TryGetCaseIntLiteral(bin.Left, out long lVal)
                    && TryGetCaseIntLiteral(bin.Right, out long rVal):
                    switch (bin.Operator)
                    {
                        case OperatorKind.Plus: value = unchecked(lVal + rVal); return true;
                        case OperatorKind.Minus: value = unchecked(lVal - rVal); return true;
                        case OperatorKind.Multiply: value = unchecked(lVal * rVal); return true;
                        case OperatorKind.BitAnd: value = lVal & rVal; return true;
                        case OperatorKind.BitOr: value = lVal | rVal; return true;
                        case OperatorKind.BitXor: value = lVal ^ rVal; return true;
                        case OperatorKind.ShiftLeft: value = lVal << (int)rVal; return true;
                        case OperatorKind.ShiftRight: value = lVal >> (int)rVal; return true;
                    }

                    break;

                case VariableAccessExpr va when va.Variable.IsCalc
                    && va.Subscripts.Length == 0
                    && va.Variable.Name.Equals("__LINE__", StringComparison.OrdinalIgnoreCase)
                    && va.Span.StartLine > 0:
                    value = va.Span.StartLine;
                    return true;
            }

            value = 0L;
            return false;
        }

        private static bool TryExtractConstantIntCaseKeys(
            ImmutableArray<CaseClauseCondition> conditions,
            out List<long>? keys)
        {
            if (conditions.IsDefaultOrEmpty)
            {
                keys = null;
                return false;
            }

            var result = new List<long>(conditions.Length);
            for (int i = 0; i < conditions.Length; i++)
            {
                CaseClauseCondition c = conditions[i];
                if (c.Kind == CaseMatchKind.Exact)
                {
                    if (!TryGetCaseIntLiteral(c.PrimaryExpr, out long val))
                    {
                        keys = null;
                        return false;
                    }

                    result.Add(val);
                }
                else if (c.Kind == CaseMatchKind.RangeTo)
                {
                    ExprNode upper = c.SecondaryExpr ?? c.PrimaryExpr;
                    if (!TryGetCaseIntLiteral(c.PrimaryExpr, out long lo)
                        || !TryGetCaseIntLiteral(upper, out long hi))
                    {
                        keys = null;
                        return false;
                    }

                    if (hi < lo)
                    {
                        // Empty range matches nothing; safe to skip without breaking the constant prefix.
                        continue;
                    }

                    ulong diff = unchecked((ulong)(hi - lo));
                    if (diff > SelectMaxRangeToExpand)
                    {
                        keys = null;
                        return false;
                    }

                    for (ulong d = 0; d <= diff; d++)
                    {
                        result.Add(unchecked(lo + (long)d));
                    }
                }
                else
                {
                    // CaseMatchKind.IsRelational stops the pure-constant prefix immediately.
                    keys = null;
                    return false;
                }
            }

            keys = result;
            return true;
        }

        private bool TryExtractConstantStrCaseKeys(
            ImmutableArray<CaseClauseCondition> conditions,
            out List<string>? keys)
        {
            if (conditions.IsDefaultOrEmpty)
            {
                keys = null;
                return false;
            }

            var result = new List<string>(conditions.Length);
            for (int i = 0; i < conditions.Length; i++)
            {
                CaseClauseCondition c = conditions[i];
                if (c.Kind != CaseMatchKind.Exact || !_emitter.TryGetStaticStrConst(c.PrimaryExpr, out string text))
                {
                    // Non-constant, IS relational, or Str RangeTo stops the constant prefix immediately.
                    keys = null;
                    return false;
                }

                result.Add(text);
            }

            keys = result;
            return true;
        }

        private static IntDispatchPlan PlanIntDispatch(List<(long Key, int TargetPc)> sortedDistinct)
        {
            var clusters = new List<IntDenseCluster>();
            var remaining = new List<(long Key, int TargetPc)>(sortedDistinct);

            while (remaining.Count >= SelectDenseMinCount)
            {
                int n = remaining.Count;
                int bestL = -1;
                int bestR = -1;
                int bestCount = SelectDenseMinCount - 1;
                ulong bestSpan = ulong.MaxValue;

                int upper = 0;
                for (int l = 0; l < n; l++)
                {
                    if (n - l < bestCount)
                    {
                        break;
                    }

                    if (upper < l)
                    {
                        upper = l;
                    }

                    long leftKey = remaining[l].Key;
                    while (upper + 1 < n && unchecked((ulong)(remaining[upper + 1].Key - leftKey)) < SelectDenseMaxSpan)
                    {
                        upper++;
                    }

                    // Walk r downward from the farthest in-span index and prune as soon as count cannot improve.
                    for (int r = upper; r >= l; r--)
                    {
                        int cnt = r - l + 1;
                        if (cnt < bestCount)
                        {
                            break;
                        }

                        ulong span = unchecked((ulong)(remaining[r].Key - leftKey)) + 1UL;
                        if ((ulong)cnt * SelectDenseMinDensityDenominator >= span * SelectDenseMinDensityNumerator)
                        {
                            if (cnt > bestCount || (cnt == bestCount && span < bestSpan))
                            {
                                bestL = l;
                                bestR = r;
                                bestCount = cnt;
                                bestSpan = span;
                            }

                            break;
                        }
                    }
                }

                if (bestL < 0)
                {
                    break;
                }

                var clusterEntries = new List<(long Key, int TargetPc)>(bestCount);
                for (int i = bestL; i <= bestR; i++)
                {
                    clusterEntries.Add(remaining[i]);
                }

                clusters.Add(new IntDenseCluster(remaining[bestL].Key, bestSpan, clusterEntries));
                remaining.RemoveRange(bestL, bestCount);
            }

            clusters.Sort(static (a, b) => a.MinKey.CompareTo(b.MinKey));
            return new IntDispatchPlan(clusters, remaining);
        }

        private int BuildDenseTable(IntDenseCluster cluster, int jumpInsnPc, int defaultRelPc)
        {
            int len = checked((int)cluster.Span);
            var relTargets = new int[len];
            Array.Fill(relTargets, defaultRelPc);
            long minKey = cluster.MinKey;
            List<(long Key, int TargetPc)> entries = cluster.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                int slot = (int)unchecked((ulong)(entries[i].Key - minKey));
                relTargets[slot] = entries[i].TargetPc - jumpInsnPc;
            }

            return _module.AddDenseIntJumpTable(new DenseIntJumpTable(minKey, defaultRelPc, [.. relTargets]));
        }

        private int BuildSparseTable(List<(long Key, int TargetPc)> sortedEntries, int jumpInsnPc, int defaultRelPc)
        {
            int len = sortedEntries.Count;
            var keys = new long[len];
            var relTargets = new int[len];
            for (int i = 0; i < len; i++)
            {
                keys[i] = sortedEntries[i].Key;
                relTargets[i] = sortedEntries[i].TargetPc - jumpInsnPc;
            }

            return _module.AddSparseIntJumpTable(new SparseIntJumpTable(defaultRelPc, [.. keys], [.. relTargets]));
        }

        private int BuildStringTable(List<(string Key, int TargetPc)> orderedEntries, int jumpInsnPc, int defaultRelPc)
        {
            int len = orderedEntries.Count;
            var strIndices = new int[len];
            var relTargets = new int[len];
            for (int i = 0; i < len; i++)
            {
                strIndices[i] = _module.InternString(orderedEntries[i].Key);
                relTargets[i] = orderedEntries[i].TargetPc - jumpInsnPc;
            }

            return _module.AddStringJumpTable(new StringJumpTable(defaultRelPc, [.. strIndices], [.. relTargets]));
        }

        private void FinalizeSelectCaseDispatch(SelectCaseFrame frame, SelectCaseTableState state)
        {
            int stubPc = state.DispatchStubPc;
            bool fallbackIsEnd = state.IsCollectingPrefix;

            if (state.Kind == VariableValueKind.Str)
            {
                List<(string Key, int TargetPc)> ordered = state.StrOrdered!;
                if (ordered.Count >= SelectStringMinCount)
                {
                    int fallbackPc = fallbackIsEnd ? _module.CurrentPc : state.FallbackPc;
                    int tableIdx = BuildStringTable(ordered, stubPc, fallbackPc - stubPc);
                    _module.SetInstruction(stubPc, Instruction.Reg1(OpCode.JumpTableStr, frame.SubjectReg, immediate: tableIdx, aux: 0));
                    return;
                }

                // Defensive fallback (should not trigger after pre-scan).
                frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                int strDispatchPc = _module.CurrentPc;
                _module.SetInstruction(stubPc, Instruction.Simple(OpCode.Jump, immediate: strDispatchPc));
                var strMark = _emitter.MarkTempRegs();
                ushort tmpStr = _emitter.AllocateStrReg();
                ushort tmpCmp = _emitter.AllocateIntReg();
                for (int i = 0; i < ordered.Count; i++)
                {
                    _emitter.EmitLoadStrLiteral(tmpStr, ordered[i].Key);
                    _module.Emit(Instruction.Reg3(OpCode.CmpEqStr, tmpCmp, frame.SubjectReg, tmpStr));
                    _module.Emit(Instruction.Reg1(OpCode.JumpIfTrue, tmpCmp, immediate: ordered[i].TargetPc));
                }

                _emitter.ReleaseTempRegs(strMark);
                if (!fallbackIsEnd)
                {
                    _module.Emit(Instruction.Simple(OpCode.Jump, immediate: state.FallbackPc));
                }

                return;
            }

            Dictionary<long, int> intMap = state.IntTargets!;
            var sorted = new List<(long Key, int TargetPc)>(intMap.Count);
            foreach ((long key, int targetPc) in intMap)
            {
                sorted.Add((key, targetPc));
            }

            sorted.Sort(static (a, b) => a.Key.CompareTo(b.Key));
            IntDispatchPlan plan = PlanIntDispatch(sorted);

            if (plan.IsSingleDenseTable)
            {
                int fallbackPc = fallbackIsEnd ? _module.CurrentPc : state.FallbackPc;
                int tableIdx = BuildDenseTable(plan.DenseClusters[0], stubPc, fallbackPc - stubPc);
                _module.SetInstruction(stubPc, Instruction.Reg1(OpCode.JumpTable, frame.SubjectReg, immediate: tableIdx, aux: 0));
                return;
            }

            if (plan.IsSingleSparseTable)
            {
                int fallbackPc = fallbackIsEnd ? _module.CurrentPc : state.FallbackPc;
                int tableIdx = BuildSparseTable(plan.Outliers, stubPc, fallbackPc - stubPc);
                _module.SetInstruction(stubPc, Instruction.Reg1(OpCode.JumpTable, frame.SubjectReg, immediate: tableIdx, aux: 1));
                return;
            }

            // Multi-stage dispatch (Dense cluster(s) + Sparse or < 8 inline outlier checks) emitted after last clause body.
            frame.EndJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
            int dispatchPc = _module.CurrentPc;
            _module.SetInstruction(stubPc, Instruction.Simple(OpCode.Jump, immediate: dispatchPc));

            bool hasOutliers = plan.Outliers.Count > 0;
            for (int c = 0; c < plan.DenseClusters.Count; c++)
            {
                bool isLastStage = !hasOutliers && c == plan.DenseClusters.Count - 1;
                int insnPc = _module.CurrentPc;
                int defRel = isLastStage && !fallbackIsEnd ? state.FallbackPc - insnPc : 1;
                int tableIdx = BuildDenseTable(plan.DenseClusters[c], insnPc, defRel);
                _module.Emit(Instruction.Reg1(OpCode.JumpTable, frame.SubjectReg, immediate: tableIdx, aux: 0));
            }

            if (plan.Outliers.Count >= SelectSparseMinCount)
            {
                int insnPc = _module.CurrentPc;
                int defRel = fallbackIsEnd ? 1 : state.FallbackPc - insnPc;
                int tableIdx = BuildSparseTable(plan.Outliers, insnPc, defRel);
                _module.Emit(Instruction.Reg1(OpCode.JumpTable, frame.SubjectReg, immediate: tableIdx, aux: 1));
            }
            else if (plan.Outliers.Count > 0)
            {
                var mark = _emitter.MarkTempRegs();
                ushort wideTmp = 0;
                bool allocatedWideTmp = false;
                for (int i = 0; i < plan.Outliers.Count; i++)
                {
                    (long key, int targetPc) = plan.Outliers[i];
                    if (key is >= int.MinValue and <= int.MaxValue)
                    {
                        BytecodeAbi.PackInt32ToRegs((int)key, out ushort lo, out ushort hi);
                        _module.Emit(Instruction.Reg3(OpCode.JumpIfCmpImm, frame.SubjectReg, lo, hi, immediate: targetPc, aux: (ushort)CmpPredicate.Eq));
                    }
                    else
                    {
                        if (!allocatedWideTmp)
                        {
                            wideTmp = _emitter.AllocateIntReg();
                            allocatedWideTmp = true;
                        }

                        _emitter.EmitLoadIntLiteral(wideTmp, key);
                        _module.Emit(Instruction.Reg2(OpCode.JumpIfCmpInt, frame.SubjectReg, wideTmp, immediate: targetPc, aux: (ushort)CmpPredicate.Eq));
                    }
                }

                _emitter.ReleaseTempRegs(mark);
                if (!fallbackIsEnd)
                {
                    _module.Emit(Instruction.Simple(OpCode.Jump, immediate: state.FallbackPc));
                }
            }
            else if (plan.DenseClusters.Count == 0 && !fallbackIsEnd)
            {
                _module.Emit(Instruction.Simple(OpCode.Jump, immediate: state.FallbackPc));
            }
        }
    }
}
