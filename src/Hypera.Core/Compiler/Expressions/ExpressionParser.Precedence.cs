using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
    private ExprNode ParseTernary(ref ParseContext ctx)
    {
        if (ctx.InSubscript)
        {
            return ParseUnary(ref ctx);
        }

        ExprNode cond = ParseBinary(ref ctx);
        if (!ShouldStop(ref ctx) && ctx.Stream.MatchOperator(OperatorKind.TernaryQuestion))
        {
            return ParseTernaryArms(cond, ref ctx);
        }

        return cond;
    }

    private readonly record struct TernaryArm(ExprNode Condition, ExprNode TrueBranch, ParseContext Context);

    /// <summary>
    /// <c>a ? b # c ? d # e</c> is read in a loop and built from the right, so that its length costs no stack.
    /// </summary>
    private ExprNode ParseTernaryArms(ExprNode cond, ref ParseContext ctx)
    {
        var arms = new List<TernaryArm>();
        ParseContext armCtx = ctx;
        ExprNode result;
        while (true)
        {
            cond = CheckTernaryCondition(cond, ref armCtx);
            Nesting.Enter(Nesting.Operator);
            ExprNode trueBranch = ParseTernary(ref armCtx);
            Nesting.Exit(Nesting.Operator);
            if (!armCtx.Stream.MatchOperator(OperatorKind.TernaryHash))
            {
                armCtx.Diagnostics.ReportError("ERA1413", "Missing '#' separator in ternary 'cond ? trueExpr # falseExpr' expression.", armCtx.Stream.Current.Span, armCtx.FilePath);
                result = trueBranch;
                break;
            }

            arms.Add(new TernaryArm(cond, trueBranch, armCtx));
            VariableValueKind? falseExpected = armCtx.ExpectedValueKind
                ?? (trueBranch is not UserMethodCallExpr { TargetFunctionId: < 0 } ? trueBranch.ValueKind : null);
            if (falseExpected != armCtx.ExpectedValueKind)
            {
                armCtx = armCtx with { ExpectedValueKind = falseExpected };
            }

            result = ParseBinary(ref armCtx);
            if (ShouldStop(ref armCtx) || !armCtx.Stream.MatchOperator(OperatorKind.TernaryQuestion))
            {
                break;
            }

            cond = result;
        }

        for (int i = arms.Count - 1; i >= 0; i--)
        {
            TernaryArm arm = arms[i];
            ParseContext context = arm.Context;
            result = BuildTernary(arm.Condition, arm.TrueBranch, result, ref context);
        }

        return result;
    }

    private ExprNode CheckTernaryCondition(ExprNode cond, ref ParseContext ctx)
    {
        EnsureValueExpression(cond, ref ctx);
        if (cond is UserMethodCallExpr { TargetFunctionId: < 0, ValueKind: not VariableValueKind.Int } deferredCond)
        {
            cond = deferredCond with { ValueKind = VariableValueKind.Int };
        }

        if (cond.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
        {
            cond = BuildRealTruthy(cond);
        }
        else if (cond.ValueKind != VariableValueKind.Int)
        {
            ctx.Diagnostics.ReportError("ERA1412", "Ternary '?' condition must be an integer expression.", cond.Span, ctx.FilePath);
        }

        return cond;
    }

    private ExprNode BuildTernary(ExprNode cond, ExprNode trueBranch, ExprNode falseBranch, ref ParseContext ctx)
    {
        EnsureValueExpression(trueBranch, ref ctx);
        EnsureValueExpression(falseBranch, ref ctx);

        if (trueBranch.ValueKind != falseBranch.ValueKind)
        {
            if (trueBranch is UserMethodCallExpr { TargetFunctionId: < 0 } deferredTrue
                && falseBranch is not UserMethodCallExpr { TargetFunctionId: < 0 })
            {
                trueBranch = deferredTrue with { ValueKind = falseBranch.ValueKind };
            }
            else if (falseBranch is UserMethodCallExpr { TargetFunctionId: < 0 } deferredFalse
                && trueBranch is not UserMethodCallExpr { TargetFunctionId: < 0 })
            {
                falseBranch = deferredFalse with { ValueKind = trueBranch.ValueKind };
            }
            else if (_symbols.Options.SkiaRealNumericProfile
                && trueBranch.ValueKind is VariableValueKind.Int or VariableValueKind.Real
                && falseBranch.ValueKind is VariableValueKind.Int or VariableValueKind.Real)
            {
                trueBranch = PromoteToReal(trueBranch);
                falseBranch = PromoteToReal(falseBranch);
            }
        }

        if (trueBranch.ValueKind != falseBranch.ValueKind)
        {
            ctx.Diagnostics.ReportError(
                "ERA1414",
                $"Ternary branches have mismatched types ({trueBranch.ValueKind} vs {falseBranch.ValueKind}).",
                falseBranch.Span,
                ctx.FilePath,
                null,
                [trueBranch.ValueKind.ToString(), falseBranch.ValueKind.ToString()]);
        }

        if (cond is IntLiteralExpr constCond)
        {
            return constCond.Value != 0 ? trueBranch : falseBranch;
        }

        return new TernaryExpr(cond, trueBranch, falseBranch, trueBranch.ValueKind, MergeSpan(cond.Span, falseBranch.Span));
    }

    private static int Precedence(OperatorKind op) => op switch
    {
        OperatorKind.LogicalAnd or OperatorKind.LogicalNand or OperatorKind.LogicalOr
            or OperatorKind.LogicalNor or OperatorKind.LogicalXor => 0,
        OperatorKind.BitOr => 1,
        OperatorKind.BitXor => 2,
        OperatorKind.BitAnd => 3,
        OperatorKind.Equal or OperatorKind.NotEqual => 4,
        OperatorKind.Less or OperatorKind.LessEqual or OperatorKind.Greater or OperatorKind.GreaterEqual => 5,
        OperatorKind.ShiftLeft or OperatorKind.ShiftRight => 6,
        OperatorKind.Plus or OperatorKind.Minus => 7,
        OperatorKind.Multiply or OperatorKind.Divide or OperatorKind.Modulo => 8,
        _ => -1,
    };

    private readonly record struct PendingOperator(ExprNode Left, OperatorKind Operator, int Level, ParseContext Context);

    /// <summary>
    /// All left-associative operators. Those that wait for their right operand are kept in a list, so that
    /// precedence costs no stack.
    /// </summary>
    private ExprNode ParseBinary(ref ParseContext ctx)
    {
        ParseContext current = ctx;
        ExprNode operand = ParseUnary(ref current);
        List<PendingOperator>? pending = null;
        while (true)
        {
            int level = !ShouldStop(ref current) && current.Stream.Current.Kind == ErbTokenKind.Operator
                ? Precedence(current.Stream.Current.Operator)
                : -1;
            while (pending is { Count: > 0 } && pending[^1].Level >= level)
            {
                PendingOperator top = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                current = top.Context;
                operand = Join(top.Left, top.Operator, operand, ref current);
            }

            if (level < 0)
            {
                return operand;
            }

            OperatorKind op = current.Stream.Advance().Operator;
            (pending ??= []).Add(new PendingOperator(operand, op, level, current));
            VariableValueKind expected = level is 4 or 5 || op == OperatorKind.Plus ? operand.ValueKind : VariableValueKind.Int;
            if (expected != current.ExpectedValueKind)
            {
                current = current with { ExpectedValueKind = expected };
            }

            operand = ParseUnary(ref current);
        }
    }

    private ExprNode Join(ExprNode left, OperatorKind op, ExprNode right, ref ParseContext ctx)
    {
        ExprNode joined = BuildBinary(op, left, right, ref ctx);
        return left is ChainExpr || left.Height >= CompileLimits.ChainHeight ? Chain(left, joined) : joined;
    }

    private static ExprNode Chain(ExprNode left, ExprNode joined)
    {
        if (joined is not BinaryExpr binary)
        {
            return joined;
        }

        ExprNode soFar = new ChainValueExpr(left.ValueKind, left.Span);
        ExprNode operand;
        if (ReferenceEquals(binary.Left, left))
        {
            operand = soFar;
        }
        else if (binary.Left is CastExpr cast && ReferenceEquals(cast.Operand, left))
        {
            operand = new CastExpr(cast.Kind, soFar, cast.ValueKind, cast.Span);
        }
        else
        {
            return joined;
        }

        var step = new BinaryExpr(binary.Operator, operand, binary.Right, binary.ValueKind, binary.Span);
        ChainExpr? chain = left as ChainExpr;
        List<BinaryExpr> steps = chain?.Steps ?? [];
        steps.Add(step);
        int tallest = Math.Max(chain?.TallestPart ?? left.Height, step.Height);
        return new ChainExpr(chain?.First ?? left, steps, tallest, step.ValueKind, step.Span);
    }

    private ExprNode ParseUnary(ref ParseContext ctx)
    {
        if (ctx.Stream.Current.Kind == ErbTokenKind.Operator)
        {
            OperatorKind op = ctx.Stream.Current.Operator;
            if (!ctx.InSubscript && op is OperatorKind.Plus or OperatorKind.Minus
                    or OperatorKind.BitNot or OperatorKind.LogicalNot
                    or OperatorKind.Increment or OperatorKind.Decrement)
            {
                return ParsePrefixOperator(ref ctx);
            }

            // Handle signed literal inside array subscript (e.g., ARR:-1 is an error at runtime/compile, or A:(-1))
            if (ctx.InSubscript && op is OperatorKind.Plus or OperatorKind.Minus)
            {
                return ParseSignedSubscript(ref ctx);
            }
        }

        return ParsePostfix(ref ctx, allowPostfixIncDec: !ctx.InSubscript);
    }

    private ExprNode ParsePrefixOperator(ref ParseContext ctx)
    {
        ErbToken opTok = ctx.Stream.Advance();
        OperatorKind op = opTok.Operator;
        ParseContext intCtx = ctx with { ExpectedValueKind = VariableValueKind.Int };

        if (op is OperatorKind.Increment or OperatorKind.Decrement)
        {
            ExprNode target = ParsePostfix(ref intCtx, allowPostfixIncDec: false);
            return BuildIncDec(op, target, isPostfix: false, opTok.Span, ref ctx);
        }

        Nesting.Enter(Nesting.Operator);
        ExprNode operand = ParseUnary(ref intCtx);
        Nesting.Exit(Nesting.Operator);
        return BuildUnary(opTok, operand, ref ctx);
    }

    private ExprNode BuildUnary(ErbToken opTok, ExprNode operand, ref ParseContext ctx)
    {
        OperatorKind op = opTok.Operator;
        EnsureValueExpression(operand, ref ctx);

        if (operand.ValueKind == VariableValueKind.Real && _symbols.Options.SkiaRealNumericProfile)
        {
            if (op == OperatorKind.Plus)
            {
                return operand;
            }

            if (op == OperatorKind.Minus)
            {
                return operand is RealLiteralExpr rLit
                    ? new RealLiteralExpr(-rLit.Value, MergeSpan(opTok.Span, operand.Span))
                    : new UnaryExpr(OperatorKind.Minus, operand, VariableValueKind.Real, MergeSpan(opTok.Span, operand.Span));
            }

            if (op == OperatorKind.LogicalNot)
            {
                return operand is RealLiteralExpr rLit
                    ? new IntLiteralExpr(rLit.Value == 0.0 ? 1L : 0L, MergeSpan(opTok.Span, operand.Span))
                    : new UnaryExpr(OperatorKind.LogicalNot, operand, VariableValueKind.Int, MergeSpan(opTok.Span, operand.Span));
            }

            ctx.Diagnostics.ReportError("ERA1415", $"Unary operator '{op}' requires an integer operand.", opTok.Span, ctx.FilePath, null, [op.ToString()]);
            return new IntLiteralExpr(0, opTok.Span);
        }

        if (operand.ValueKind != VariableValueKind.Int)
        {
            ctx.Diagnostics.ReportError("ERA1415", $"Unary operator '{op}' requires an integer operand.", opTok.Span, ctx.FilePath, null, [op.ToString()]);
            return new IntLiteralExpr(0, opTok.Span);
        }

        if (operand is IntLiteralExpr lit)
        {
            long folded = op switch
            {
                OperatorKind.Plus => lit.Value,
                OperatorKind.Minus => unchecked(-lit.Value),
                OperatorKind.BitNot => ~lit.Value,
                OperatorKind.LogicalNot => lit.Value == 0 ? 1L : 0L,
                _ => lit.Value,
            };
            return new IntLiteralExpr(folded, MergeSpan(opTok.Span, operand.Span));
        }

        if (op == OperatorKind.Plus)
        {
            return operand;
        }

        return new UnaryExpr(op, operand, VariableValueKind.Int, MergeSpan(opTok.Span, operand.Span));
    }

    private ExprNode ParseSignedSubscript(ref ParseContext ctx)
    {
        ErbToken opTok = ctx.Stream.Advance();
        ExprNode prim = ParsePrimary(ref ctx);
        if (prim.ValueKind != VariableValueKind.Int)
        {
            ctx.Diagnostics.ReportError("ERA1415", $"Unary '{opTok.Operator}' requires an integer.", opTok.Span, ctx.FilePath, null, [opTok.Operator.ToString()]);
            return new IntLiteralExpr(0, opTok.Span);
        }

        if (prim is IntLiteralExpr lit)
        {
            return new IntLiteralExpr(opTok.Operator == OperatorKind.Minus ? -lit.Value : lit.Value, MergeSpan(opTok.Span, prim.Span));
        }

        return opTok.Operator == OperatorKind.Plus
            ? prim
            : new UnaryExpr(OperatorKind.Minus, prim, VariableValueKind.Int, MergeSpan(opTok.Span, prim.Span));
    }

    private ExprNode ParsePostfix(ref ParseContext ctx, bool allowPostfixIncDec)
    {
        ExprNode expr = ParsePrimary(ref ctx);

        if (allowPostfixIncDec && !ShouldStop(ref ctx) && ctx.Stream.Current.Kind == ErbTokenKind.Operator
            && ctx.Stream.Current.Operator is OperatorKind.Increment or OperatorKind.Decrement)
        {
            ErbToken opTok = ctx.Stream.Advance();
            if (ctx.Stream.Current.Kind == ErbTokenKind.Operator
                && ctx.Stream.Current.Operator is OperatorKind.Increment or OperatorKind.Decrement)
            {
                ctx.Diagnostics.ReportError("ERA1416", "Chained '++'/'--' operators on the same expression are invalid.", ctx.Stream.Current.Span, ctx.FilePath);
                ctx.Stream.Advance();
            }

            return BuildIncDec(opTok.Operator, expr, isPostfix: true, MergeSpan(expr.Span, opTok.Span), ref ctx);
        }

        return expr;
    }

    private ExprNode ParsePrimary(ref ParseContext ctx)
    {
        ErbToken cur = ctx.Stream.Current;

        switch (cur.Kind)
        {
            case ErbTokenKind.IntegerLiteral:
                ctx.Stream.Advance();
                return new IntLiteralExpr(cur.IntValue, cur.Span);

            case ErbTokenKind.RealLiteral:
                ctx.Stream.Advance();
                return new RealLiteralExpr(BitConverter.Int64BitsToDouble(cur.IntValue), cur.Span);

            case ErbTokenKind.StringLiteral:
                ctx.Stream.Advance();
                return new StrLiteralExpr(cur.Text ?? string.Empty, cur.Span);

            case ErbTokenKind.FormStringLiteral:
            case ErbTokenKind.InlineYenAtForm:
                return ParseFormPrimary(cur, ref ctx);

            case ErbTokenKind.OpenParen:
                return ParseParenthesized(ref ctx);

            case ErbTokenKind.Identifier:
                return ParseIdentifierPrimary(ref ctx);

            default:
                return ReportNotAnExpression(cur, ref ctx);
        }
    }

    private ExprNode ParseFormPrimary(ErbToken cur, ref ParseContext ctx)
    {
        ctx.Stream.Advance();
        return _strFormParser.ParsePartsToExpression(
            cur.FormParts,
            cur.Span,
            ctx.ActiveFunction,
            ctx.FilePath,
            ctx.Diagnostics,
            ctx.OnUserFunctionReferenced,
            ctx.OnMissingFunction);
    }

    private ExprNode ParseParenthesized(ref ParseContext ctx)
    {
            ErbToken open = ctx.Stream.Advance();
            var innerCtx = ctx with
            {
                StopAtComma = false,
                StopAtAssign = false,
                AllowToKeyword = false,
                StopAtPxSuffix = false,
                InSubscript = false,
                SubscriptVar = null,
                SubscriptDimension = 0,
                IsSortCharaKey = false,
            };
            if (innerCtx.Stream.Match(ErbTokenKind.CloseParen))
            {
                ctx.Diagnostics.ReportError("ERA1417", "Empty parentheses '()' are not a valid expression.", open.Span, ctx.FilePath);
                return new IntLiteralExpr(0, open.Span);
            }

            int weight = ctx.InSubscript ? Nesting.Call : Nesting.Parenthesis;
            Nesting.Enter(weight);
            ExprNode inner = ParseTernary(ref innerCtx);
            Nesting.Exit(weight);
            if (!ctx.Stream.Match(ErbTokenKind.CloseParen))
            {
                ctx.Diagnostics.ReportError("ERA1418", "Missing closing parenthesis ')'.", ctx.Stream.Current.Span, ctx.FilePath);
            }

            return inner;
    }

    private ExprNode ReportNotAnExpression(ErbToken cur, ref ParseContext ctx)
    {
        string curTokText = cur.Text ?? cur.Kind.ToString();
        ctx.Diagnostics.ReportError(
            "ERA1419",
            $"Expected an expression, but found '{curTokText}'.",
            cur.Span,
            ctx.FilePath,
            null,
            [curTokText]);
        if (!ctx.Stream.IsAtEnd && !ShouldStop(ref ctx))
        {
            ctx.Stream.Advance();
        }

        return new IntLiteralExpr(0, cur.Span);
    }

    private ExprNode ParseIdentifierPrimary(ref ParseContext ctx)
    {
        ErbToken idTok = ctx.Stream.Advance();
        string name = idTok.Text ?? string.Empty;
        StringComparison cmp = _symbols.Options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (name.Equals("IS", cmp))
        {
            ctx.Diagnostics.ReportError("ERA1420", "Reserved keyword 'IS' is only valid immediately after 'CASE'.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (name.Equals("TO", cmp))
        {
            ctx.Diagnostics.ReportError("ERA1421", "Unexpected reserved keyword 'TO' in expression.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (ctx.Stream.Match(ErbTokenKind.Dot))
        {
            ctx.Diagnostics.ReportError("ERA1422", "Namespace member access '.' is not supported.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (ctx.Stream.Match(ErbTokenKind.OpenBracket))
        {
            ctx.Diagnostics.ReportError("ERA1423", "Bracketed function call 'FUNC[...]' is not supported in expressions.", idTok.Span, ctx.FilePath);
            return new IntLiteralExpr(0, idTok.Span);
        }

        if (ctx.Stream.Match(ErbTokenKind.OpenParen))
        {
            return ParseCall(idTok, name, ref ctx);
        }

        // Check for scoped variable qualifier: LOCAL@OTHER_FUNC
        string? explicitSubFunc = null;
        SourceSpan endSpan = idTok.Span;
        if (ctx.Stream.Match(ErbTokenKind.At))
        {
            if (ctx.Stream.Current.Kind != ErbTokenKind.Identifier || string.IsNullOrEmpty(ctx.Stream.Current.Text))
            {
                ctx.Diagnostics.ReportError("ERA1424", $"Expected function name after '{name}@'.", ctx.Stream.Current.Span, ctx.FilePath, null, [name]);
                return new IntLiteralExpr(0, idTok.Span);
            }

            ErbToken subTok = ctx.Stream.Advance();
            explicitSubFunc = subTok.Text;
            endSpan = subTok.Span;
        }

        if (_symbols.TryResolveVariable(name, explicitSubFunc, ctx.ActiveFunction, out ResolvedVariable? variable)
            && variable is not null)
        {
            return ParseVariableSubscriptsAndFold(variable, idTok.Span, endSpan, ref ctx);
        }

        if (explicitSubFunc is not null)
        {
            ctx.Diagnostics.ReportError(
                "ERA1425",
                $"Cannot resolve scoped variable '{name}@{explicitSubFunc}' (target function or static variable not found).",
                MergeSpan(idTok.Span, endSpan),
                ctx.FilePath,
                null,
                [name, explicitSubFunc]);
            SourceSpan errEnd = ConsumeUnknownSubscripts(endSpan, ref ctx);
            return new IntLiteralExpr(0, MergeSpan(idTok.Span, errEnd));
        }

        return ParseUnknownName(idTok, name, ref ctx);
    }

    private ExprNode ParseCall(ErbToken idTok, string name, ref ParseContext ctx)
    {
        Nesting.Enter(Nesting.Call);
        ImmutableArray<ExprNode?> rawArgs = ParseArgumentList(
            ctx.Stream,
            ErbTokenKind.CloseParen,
            ctx.ActiveFunction,
            ctx.FilePath,
            ctx.Diagnostics,
            ctx.OnUserFunctionReferenced,
            expectedValueKind: null,
            onMissingFunction: ctx.OnMissingFunction);
        SourceSpan callSpan = MergeSpan(idTok.Span, ctx.Stream.Position > 0 ? ctx.Stream.Peek(-1).Span : idTok.Span);
        Nesting.Exit(Nesting.Call);
        return BindFunctionOrMethodCall(name, rawArgs, callSpan, ref ctx);
    }

    private ExprNode ParseUnknownName(ErbToken idTok, string name, ref ParseContext ctx)
    {
        // Inside an array subscript (e.g. TALENT:小悪魔, ABL:TARGET:技巧, MY_ARR:HP), defer CSV / ERD keyword
        // resolution until ParseVariableSubscriptsAndFold has determined the final dimension index
        // (e.g. 1-arg 1D character variable 'TALENT:小悪魔' prepends implicit TARGET -> final dimIndex = 1).
        if (ctx.InSubscript)
        {
            if (ctx.SubscriptVar is not null)
            {
                return new StrLiteralExpr(name, idTok.Span)
                {
                    IsBareSubscriptIdentifier = true,
                };
            }

            // Inside a recovered subscript of an already-unknown variable: consume bare keyword silently.
            return new IntLiteralExpr(0, idTok.Span);
        }

        _symbols.ReportUnknownName(name, idTok.Span, ctx.FilePath, ctx.Diagnostics);
        SourceSpan recoveryEnd = ConsumeUnknownSubscripts(idTok.Span, ref ctx);
        return new IntLiteralExpr(0, MergeSpan(idTok.Span, recoveryEnd));
    }
}
