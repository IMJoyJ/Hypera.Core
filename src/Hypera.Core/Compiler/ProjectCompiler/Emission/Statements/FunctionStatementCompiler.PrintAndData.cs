using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private sealed partial class FunctionStatementCompiler
    {
        private void CompileStandardPrintInstruction(BuiltinInstructionSpec spec, PreprocessedLine line, ReadOnlySpan<char> argSpan, int argCol, SourceSpan lineSpan)
        {
            PrintModifierFlags flags = spec.PrintFlags;
            OpCode op;
            if ((flags & PrintModifierFlags.SingleLine) != 0)
            {
                op = OpCode.PrintSingle;
            }
            else if (spec.Name.Contains("PRINTLC", StringComparison.OrdinalIgnoreCase)
                     || spec.Name.Contains("PRINTFORMLC", StringComparison.OrdinalIgnoreCase)
                     || spec.Name.StartsWith("PRINTC", StringComparison.OrdinalIgnoreCase)
                     || spec.Name.StartsWith("PRINTFORMC", StringComparison.OrdinalIgnoreCase))
            {
                op = OpCode.PrintColumn;
            }
            else if ((flags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0)
            {
                op = OpCode.PrintWait;
            }
            else if ((flags & PrintModifierFlags.NewLine) != 0)
            {
                op = OpCode.PrintLine;
            }
            else
            {
                op = OpCode.Print;
            }

            switch (spec.ArgPattern)
            {
                case InstructionArgumentPattern.RawStringNullable:
                    _emitter.EmitPrintExpr(op, new StrLiteralExpr(argSpan.ToString(), lineSpan), flags);
                    return;

                case InstructionArgumentPattern.FormStringNullable:
                {
                    StrFormExpr form = ParseFormString(argSpan.ToString(), line, argCol, lineSpan);
                    _emitter.EmitPrintExpr(op, form, flags);
                    return;
                }

                case InstructionArgumentPattern.StrExpr:
                {
                    ReadOnlySpan<char> strippedStrArg = StripComment(argSpan);
                    if (strippedStrArg.IsEmpty)
                    {
                        _emitter.EmitPrintExpr(op, new StrLiteralExpr(string.Empty, lineSpan), flags);
                        return;
                    }

                    ExprNode expr = ParseSingleStrArg(spec.Name, line, strippedStrArg, argCol, lineSpan);
                    if (spec.Name.Contains("FORMS", StringComparison.OrdinalIgnoreCase))
                    {
                        var mark = _emitter.MarkTempRegs();
                        ushort rawReg = _emitter.EmitExprToStrReg(expr);
                        ushort strReg = _emitter.AllocateStrReg();
                        _module.Emit(Instruction.Reg2(OpCode.DynamicEvalStrForm, strReg, rawReg));
                        _module.Emit(Instruction.Reg1(op, strReg, aux: (ushort)flags));
                        _emitter.ReleaseTempRegs(mark);
                    }
                    else
                    {
                        _emitter.EmitPrintExpr(op, expr, flags);
                    }

                    return;
                }

                case InstructionArgumentPattern.PrintV:
                {
                    if (argSpan.IsEmpty)
                    {
                        _emitter.EmitPrintExpr(op, new StrLiteralExpr(string.Empty, lineSpan), flags);
                        return;
                    }

                    TokenStream stream = MakeStream(argSpan.ToString(), line, argCol, lineSpan, LexModeFlags.AnalyzePrintV);
                    var items = new List<ExprNode>(4);
                    while (!stream.IsAtEnd)
                    {
                        if (stream.Match(ErbTokenKind.Comma))
                        {
                            continue;
                        }

                        items.Add(_exprParser.ParseExpression(stream, _fn, _fn.FilePath, _diagnostics, stopAtComma: true));
                        if (!stream.Match(ErbTokenKind.Comma))
                        {
                            break;
                        }
                    }

                    if (IsOptimizationEnabled)
                    {
                        if (items.Count == 0)
                        {
                            _emitter.EmitPrintExpr(op, new StrLiteralExpr(string.Empty, lineSpan), flags);
                            return;
                        }

                        var segments = new CompiledFormSegment[items.Count];
                        for (int i = 0; i < items.Count; i++)
                        {
                            segments[i] = new ValueFormSegment(items[i], Width: null, LeftAlign: false, items[i].Span);
                        }

                        var printVForm = new StrFormExpr([.. segments], lineSpan);
                        _emitter.EmitPrintExpr(op, printVForm, flags);
                        return;
                    }

                    var unoptMark = _emitter.MarkTempRegs();
                    ushort unoptReg = _emitter.AllocateStrReg();
                    _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, unoptReg));
                    foreach (ExprNode item in items)
                    {
                        if (item.ValueKind == VariableValueKind.Str)
                        {
                            ushort r = _emitter.EmitExprToStrReg(item);
                            _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, r));
                        }
                        else if (item.ValueKind == VariableValueKind.Real)
                        {
                            ushort r = _emitter.EmitExprToIntReg(item);
                            _module.Emit(Instruction.Reg1(OpCode.StrFormAppendReal, r));
                        }
                        else
                        {
                            ushort r = _emitter.EmitExprToIntReg(item);
                            _module.Emit(Instruction.Reg1(OpCode.StrFormAppendInt, r));
                        }
                    }

                    _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, unoptReg));
                    _module.Emit(Instruction.Reg1(op, unoptReg, aux: (ushort)flags));
                    _emitter.ReleaseTempRegs(unoptMark);
                    return;
                }

                default:
                    _emitter.EmitPrintExpr(op, new StrLiteralExpr(argSpan.ToString(), lineSpan), flags);
                    return;
            }
        }

        private void CompilePrintOrStrDataBlock(
            BuiltinInstructionSpec openSpec,
            PreprocessedLine openLine,
            ReadOnlySpan<char> argSpan,
            int argCol,
            SourceSpan openSpan,
            ref int index)
        {
            bool isStrData = openSpec.Kind == BuiltinInstructionKind.STRDATA;
            VariableAccessExpr? targetVar = null;
            string? headerTrapMessage = null;
            bool deferArgs = _options.CompatiErrorLine || _options.ReduceArgumentOnLoad == ReduceArgumentOnLoadFlag.NO;

            int hdrDiag = _diagnostics.Count;
            int hdrErr = _diagnostics.ErrorCount;
            if (isStrData)
            {
                if (argSpan.IsEmpty)
                {
                    if (_symbols.TryResolveVariable("RESULTS", null, null, out ResolvedVariable? resVar) && resVar is not null)
                    {
                        targetVar = new VariableAccessExpr(resVar, [new IntLiteralExpr(0, openSpan)], IsBareArrayReference: false, openSpan);
                    }
                }
                else
                {
                    TokenStream ts = MakeStream(argSpan.ToString(), openLine, argCol, openSpan);
                    targetVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                    if (_diagnostics.ErrorCount == hdrErr && targetVar is not null && targetVar.ValueKind != VariableValueKind.Str)
                    {
                        string msg = $"'STRDATA' target '{targetVar.Variable.Name}' must be a string variable.";
                        _diagnostics.ReportWarning("ERA1722", msg, targetVar.Span, _fn.FilePath, null, [targetVar.Variable.Name]);
                        headerTrapMessage = msg;
                        targetVar = null;
                    }
                }
            }
            else if (!argSpan.IsEmpty)
            {
                TokenStream ts = MakeStream(argSpan.ToString(), openLine, argCol, openSpan);
                targetVar = _exprParser.ParseVariableLValue(ts, _fn, _fn.FilePath, _diagnostics);
                if (_diagnostics.ErrorCount == hdrErr && targetVar is not null && targetVar.ValueKind != VariableValueKind.Int)
                {
                    string msg = $"'{openSpec.Name}' target '{targetVar.Variable.Name}' must be an integer variable.";
                    _diagnostics.ReportWarning("ERA1723", msg, targetVar.Span, _fn.FilePath, null, [openSpec.Name, targetVar.Variable.Name]);
                    headerTrapMessage = msg;
                    targetVar = null;
                }
            }

            if (_diagnostics.ErrorCount > hdrErr && deferArgs)
            {
                headerTrapMessage = _diagnostics.DowngradeErrorsFrom(hdrDiag) ?? "Compile error line.";
                targetVar = null;
            }

            var entries = new List<List<(ExprNode Expr, string? TrapMessage, SourceSpan Span)>>();
            List<(ExprNode Expr, string? TrapMessage, SourceSpan Span)>? activeDataList = null;
            bool closed = false;
            StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            while (index < _lines.Count)
            {
                PreprocessedLine bl = _lines[index++];
                ReadOnlySpan<char> bt = TrimLeadingSpaces(bl.Text.AsSpan());
                if (bt.IsEmpty || bt[0] == '$') continue;

                int bLead = bl.Text.Length - bt.Length;
                SourceSpan bSpan = bl.CreateSpan(bLead, bt.Length);
                ReadFirstKeyword(bt, out ReadOnlySpan<char> bKw, out ReadOnlySpan<char> bRest);

                if (bKw.Equals("ENDDATA", cmp))
                {
                    if (activeDataList is not null)
                    {
                        _diagnostics.ReportError("ERA1724", "Unclosed 'DATALIST' before 'ENDDATA' (missing 'ENDLIST').", bSpan, _fn.FilePath);
                    }

                    closed = true;
                    break;
                }

                if (bKw.Equals("DATALIST", cmp))
                {
                    if (activeDataList is not null)
                    {
                        _diagnostics.ReportError("ERA1725", "Nested 'DATALIST' is not allowed.", bSpan, _fn.FilePath);
                    }

                    activeDataList = [];
                    continue;
                }

                if (bKw.Equals("ENDLIST", cmp))
                {
                    if (activeDataList is null)
                    {
                        _diagnostics.ReportError("ERA1726", "Unmatched 'ENDLIST' without 'DATALIST'.", bSpan, _fn.FilePath);
                    }
                    else
                    {
                        entries.Add(activeDataList);
                        activeDataList = null;
                    }

                    continue;
                }

                if (bKw.Equals("DATA", cmp) || bKw.Equals("DATAFORM", cmp))
                {
                    bool isForm = bKw.Equals("DATAFORM", cmp);
                    ReadOnlySpan<char> payload = bRest;
                    if (!payload.IsEmpty && (payload[0] == ' ' || payload[0] == '\t'))
                    {
                        payload = payload[1..];
                    }

                    int pCol = bl.StartColumn + (bl.Text.Length - payload.Length);
                    string? itemTrap = null;
                    ExprNode segExpr;
                    if (isForm)
                    {
                        int dfDiag = _diagnostics.Count;
                        int dfErr = _diagnostics.ErrorCount;
                        segExpr = ParseFormString(payload.ToString(), bl, pCol, bSpan);
                        if (_diagnostics.ErrorCount > dfErr && deferArgs)
                        {
                            itemTrap = _diagnostics.DowngradeErrorsFrom(dfDiag) ?? "Compile error line.";
                        }
                    }
                    else
                    {
                        segExpr = new StrLiteralExpr(payload.ToString(), bSpan);
                    }

                    if (activeDataList is not null)
                    {
                        activeDataList.Add((segExpr, itemTrap, bSpan));
                    }
                    else
                    {
                        entries.Add([(segExpr, itemTrap, bSpan)]);
                    }

                    continue;
                }

                string badKw = bKw.ToString();
                _diagnostics.ReportError(
                    "ERA1727",
                    $"Invalid instruction '{badKw}' inside '{openSpec.Name}': only DATA, DATAFORM, DATALIST, ENDLIST, and ENDDATA are permitted.",
                    bSpan,
                    _fn.FilePath,
                    null,
                    [badKw, openSpec.Name]);
            }

            if (!closed)
            {
                _diagnostics.ReportError("ERA1728", $"Unclosed '{openSpec.Name}' block in function '@{_fn.Name}' (missing 'ENDDATA').", openSpan, _fn.FilePath, null, [_fn.Name, openSpec.Name]);
                return;
            }

            if (headerTrapMessage is not null)
            {
                _emitter.EmitBuiltinInstruction(
                    BuiltinInstructionKind.THROW,
                    [new StrLiteralExpr(headerTrapMessage, openSpan)]);
                return;
            }

            if (entries.Count == 0)
            {
                return;
            }

            var mark = _emitter.MarkTempRegs();
            BuiltinMethodSpec randSpec = BuiltinMethodCatalog.ByKind[BuiltinMethodKind.RAND];
            ushort choiceReg = _emitter.EmitExprToIntReg(new BuiltinMethodCallExpr(randSpec, [new IntLiteralExpr(entries.Count, openSpan)], openSpan));

            if (!isStrData && targetVar is not null)
            {
                _emitter.EmitVariableStoreInt(targetVar, choiceReg);
            }

            bool optimize = IsOptimizationEnabled;
            bool emitJumpTable = !optimize || entries.Count > 1;
            int jumpTableInsnPc = -1;
            int[]? branchRelTargets = null;
            if (emitJumpTable)
            {
                branchRelTargets = new int[entries.Count];
                jumpTableInsnPc = _module.Emit(Instruction.Reg1(OpCode.JumpTable, choiceReg, immediate: 0, aux: 0));
            }

            var endJumps = new List<int>(optimize ? Math.Max(0, entries.Count - 1) : entries.Count);
            PrintModifierFlags itemPrintFlags = openSpec.PrintFlags & (PrintModifierFlags.DefaultColor | PrintModifierFlags.ForceKana);
            bool hasTailWait = (openSpec.PrintFlags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0;
            bool hasTailNewLine = (openSpec.PrintFlags & PrintModifierFlags.NewLine) != 0;
            PrintModifierFlags tailWaitFlags = openSpec.PrintFlags & (PrintModifierFlags.NewLine | PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait);
            bool mergeTailPrint = optimize && !isStrData && (hasTailWait || hasTailNewLine);

            for (int eIdx = 0; eIdx < entries.Count; eIdx++)
            {
                if (emitJumpTable)
                {
                    branchRelTargets![eIdx] = _module.CurrentPc - jumpTableInsnPc;
                }

                var linesInEntry = entries[eIdx];

                if (isStrData)
                {
                    string? firstTrap = null;
                    SourceSpan trapSpan = openSpan;
                    for (int k = 0; k < linesInEntry.Count; k++)
                    {
                        if (linesInEntry[k].TrapMessage is not null)
                        {
                            firstTrap = linesInEntry[k].TrapMessage;
                            trapSpan = linesInEntry[k].Span;
                            break;
                        }
                    }

                    if (firstTrap is not null)
                    {
                        _emitter.EmitBuiltinInstruction(
                            BuiltinInstructionKind.THROW,
                            [new StrLiteralExpr(firstTrap, trapSpan)]);
                    }
                    else
                    {
                        ushort outReg = _emitter.AllocateStrReg();
                        if (linesInEntry.Count == 0)
                        {
                            _emitter.EmitLoadStrLiteral(outReg, string.Empty);
                        }
                        else if (linesInEntry.Count == 1)
                        {
                            _emitter.EmitStrExprInto(linesInEntry[0].Expr, outReg);
                        }
                        else
                        {
                            if (!optimize)
                            {
                                _module.Emit(Instruction.Reg1(OpCode.StrFormBegin, outReg));
                            }

                            int nlIdx = _module.InternString("\n");
                            for (int k = 0; k < linesInEntry.Count; k++)
                            {
                                ushort appendAux = (optimize && k == 0) ? BytecodeAbi.StrFormImplicitBeginBit : (ushort)0;
                                if (optimize && _emitter.TryGetStaticStrConst(linesInEntry[k].Expr, out string lineConst))
                                {
                                    int lineIdx = _module.InternString(lineConst);
                                    _module.Emit(Instruction.Reg1(OpCode.StrFormAppendLiteral, outReg, lineIdx, aux: appendAux));
                                }
                                else
                                {
                                    ushort lr = _emitter.EmitExprToStrReg(linesInEntry[k].Expr);
                                    _module.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, lr, aux: appendAux));
                                }

                                if (k + 1 < linesInEntry.Count)
                                {
                                    _module.Emit(Instruction.Reg1(OpCode.StrFormAppendLiteral, outReg, nlIdx));
                                }
                            }

                            _module.Emit(Instruction.Reg1(OpCode.StrFormBuild, outReg));
                        }

                        if (targetVar is not null)
                        {
                            _emitter.EmitVariableStoreStr(targetVar, outReg);
                        }
                    }
                }
                else if (linesInEntry.Count == 0)
                {
                    if (mergeTailPrint)
                    {
                        int emptyIdx = _module.InternString(string.Empty);
                        if (hasTailWait)
                        {
                            _module.Emit(Instruction.Simple(OpCode.PrintWait, emptyIdx, aux: (ushort)(tailWaitFlags | PrintModifierFlags.ConstString)));
                        }
                        else
                        {
                            _module.Emit(Instruction.Simple(OpCode.PrintLine, emptyIdx, aux: (ushort)(PrintModifierFlags.NewLine | PrintModifierFlags.ConstString)));
                        }
                    }
                }
                else
                {
                    for (int k = 0; k < linesInEntry.Count; k++)
                    {
                        if (linesInEntry[k].TrapMessage is { } trapMsg)
                        {
                            _emitter.EmitBuiltinInstruction(
                                BuiltinInstructionKind.THROW,
                                [new StrLiteralExpr(trapMsg, linesInEntry[k].Span)]);
                            break;
                        }

                        bool hasIntermediateNewLine = k + 1 < linesInEntry.Count;
                        OpCode pOp;
                        PrintModifierFlags pf;
                        if (hasIntermediateNewLine)
                        {
                            pOp = OpCode.PrintLine;
                            pf = itemPrintFlags | PrintModifierFlags.NewLine;
                        }
                        else if (mergeTailPrint && hasTailWait)
                        {
                            pOp = OpCode.PrintWait;
                            pf = itemPrintFlags | tailWaitFlags;
                        }
                        else if (mergeTailPrint && hasTailNewLine)
                        {
                            pOp = OpCode.PrintLine;
                            pf = itemPrintFlags | PrintModifierFlags.NewLine;
                        }
                        else
                        {
                            pOp = OpCode.Print;
                            pf = itemPrintFlags;
                        }

                        _emitter.EmitPrintExpr(pOp, linesInEntry[k].Expr, pf);
                    }
                }

                if (!optimize || eIdx + 1 < entries.Count)
                {
                    endJumps.Add(_module.Emit(Instruction.Simple(OpCode.Jump, immediate: 0)));
                }
            }

            int afterBranchesPc = _module.CurrentPc;
            if (emitJumpTable)
            {
                int denseIdx = _module.AddDenseIntJumpTable(new DenseIntJumpTable(
                    minKey: 0L,
                    defaultRelPc: afterBranchesPc - jumpTableInsnPc,
                    relTargets: [.. branchRelTargets!]));
                _module.PatchImmediate(jumpTableInsnPc, denseIdx);
            }

            foreach (int j in endJumps)
            {
                _module.PatchImmediate(j, afterBranchesPc);
            }

            if (!isStrData && !mergeTailPrint)
            {
                if (hasTailWait)
                {
                    ushort emptyReg = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(emptyReg, string.Empty);
                    _module.Emit(Instruction.Reg1(OpCode.PrintWait, emptyReg, aux: (ushort)tailWaitFlags));
                }
                else if (hasTailNewLine)
                {
                    ushort emptyReg = _emitter.AllocateStrReg();
                    _emitter.EmitLoadStrLiteral(emptyReg, string.Empty);
                    _module.Emit(Instruction.Reg1(OpCode.PrintLine, emptyReg, aux: (ushort)PrintModifierFlags.NewLine));
                }
            }

            _emitter.ReleaseTempRegs(mark);
        }
    }
}
