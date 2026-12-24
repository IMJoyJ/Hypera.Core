using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
    private ExprNode BindExtensionFunctionCall(
        ExtensionDeclaration declaration,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        if (declaration.IsStatement)
        {
            ctx.Diagnostics.ReportError(
                "ERA1926",
                $"'{declaration.Name}' is a statement instruction and returns no value: {declaration.DeclaredForm}",
                callSpan,
                ctx.FilePath,
                null,
                [declaration.Name, declaration.DeclaredForm]);
            return new IntLiteralExpr(0, callSpan);
        }

        ImmutableArray<ExprNode?> args = BindExtensionArguments(declaration, rawArgs, callSpan, ctx.FilePath, ctx.Diagnostics);
        return new ExtensionCallExpr(declaration, args, callSpan);
    }

    /// <summary>
    /// Checks the arguments of one use of an extension instruction against its declaration.
    /// Trailing omitted arguments are dropped.
    /// </summary>
    internal ImmutableArray<ExprNode?> BindExtensionArguments(
        ExtensionDeclaration declaration,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        string? filePath,
        DiagnosticBag diagnostics)
    {
        ExtensionSignature signature = declaration.Signature;
        int count = rawArgs.Length;
        while (count > 0 && rawArgs[count - 1] is null)
        {
            count--;
        }

        if (count < signature.MinArguments || (signature.MaxArguments is int max && count > max))
        {
            diagnostics.ReportError(
                "ERA1922",
                $"Wrong number of arguments ({count}) for '{declaration.Name}': {declaration.DeclaredForm}",
                callSpan,
                filePath,
                null,
                [declaration.Name, count.ToString(), declaration.DeclaredForm]);
            return [];
        }

        var bound = new ExprNode?[count];
        for (int i = 0; i < count; i++)
        {
            ExprNode? arg = rawArgs[i];
            int position = Math.Min(i, signature.Parameters.Length - 1);
            ExtensionParameter parameter = signature.Parameters[position];
            string number = (i + 1).ToString();
            if (arg is null)
            {
                // An empty slot is only an omission of an optional parameter, never of a repeated one.
                bool repeats = signature.IsVariadic && i >= signature.Parameters.Length - 1;
                if (!parameter.IsOptional || repeats)
                {
                    diagnostics.ReportError(
                        "ERA1925",
                        $"Argument {number} of '{declaration.Name}' cannot be omitted: {declaration.DeclaredForm}",
                        callSpan,
                        filePath,
                        null,
                        [number, declaration.Name, declaration.DeclaredForm]);
                }

                continue;
            }

            bool isRef = parameter.Kind is ExtensionValueKind.IntRef or ExtensionValueKind.StrRef;
            VariableValueKind expected = parameter.Kind is ExtensionValueKind.Int or ExtensionValueKind.IntRef
                ? VariableValueKind.Int
                : VariableValueKind.Str;

            if (isRef)
            {
                if (arg is not VariableAccessExpr { Variable: { ArrayRank: > 0, IsConst: false, IsReadOnly: false, IsCalc: false } })
                {
                    diagnostics.ReportError(
                        "ERA1924",
                        $"Argument {number} of '{declaration.Name}' is passed by reference and needs a writable array variable: {declaration.DeclaredForm}",
                        arg.Span,
                        filePath,
                        null,
                        [number, declaration.Name, declaration.DeclaredForm]);
                    continue;
                }
            }
            else if (arg.ValueKind == VariableValueKind.Real && expected == VariableValueKind.Int)
            {
                arg = TruncateToInt(arg);
            }

            if (arg.ValueKind != expected || (!isRef && IsDisallowedBareMultiDim(arg)))
            {
                diagnostics.ReportError(
                    "ERA1923",
                    $"Argument {number} of '{declaration.Name}' has the wrong type: {declaration.DeclaredForm}",
                    arg.Span,
                    filePath,
                    null,
                    [number, declaration.Name, declaration.DeclaredForm]);
                continue;
            }

            if (isRef && arg is VariableAccessExpr { Variable.Scope: VariableScopeKind.FunctionDynamic } local)
            {
                local.Variable.IsRegisterPromoted = false;
            }

            bound[i] = arg;
        }

        return [.. bound];
    }
}
