using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

public sealed partial class ExpressionParser
{
    private ExprNode BindFunctionOrMethodCall(
        string name,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        bool ignoreFuncCase = _symbols.Options.IgnoreCase && !_symbols.Options.CompatiFunctionNoIgnoreCase;

        if (_symbols.TryGetExtension(name, out ExtensionDeclaration extension))
        {
            return BindExtensionFunctionCall(extension, rawArgs, callSpan, ref ctx);
        }

        UserFunctionSymbol? userFn = _symbols.TryResolveCallableFunction(name, allowEventIfCompati: false);
        BuiltinMethodCatalog.TryGet(name, ignoreFuncCase, _symbols.Options.SkiaRealNumericProfile, out BuiltinMethodSpec? builtinSpec);

        // Priority: when AllowFunctionOverloading is true, user #FUNCTION/#FUNCTIONS overrides built-in method!
        // In text read at run time, a name of the game also wins over a method that is newer than the game.
        if (userFn is { IsMethod: true }
            && (_symbols.Options.AllowFunctionOverloading
                || (builtinSpec is not null && MethodIsNewerThanGame?.Invoke(builtinSpec.Kind) == true)))
        {
            return BindUserMethodCall(userFn, rawArgs, callSpan, ref ctx);
        }

        if (builtinSpec is not null)
        {
            return BindBuiltinMethodCall(builtinSpec, rawArgs, callSpan, ref ctx);
        }

        if (userFn is not null)
        {
            if (!userFn.IsMethod)
            {
                ctx.Diagnostics.ReportError(
                    "ERA1435",
                    $"Function '@{userFn.Name}' is not declared with #FUNCTION or #FUNCTIONS and cannot be called inside an expression.",
                    callSpan,
                    ctx.FilePath,
                    null,
                    [userFn.Name]);
                return new IntLiteralExpr(0, callSpan);
            }

            return BindUserMethodCall(userFn, rawArgs, callSpan, ref ctx);
        }

        if (ctx.OnMissingFunction is null && !AllowDeferredMissingFunctions)
        {
            ctx.Diagnostics.ReportError("ERA1436", $"Unknown expression function or method '{name}'.", callSpan, ctx.FilePath, null, [name]);
            return new IntLiteralExpr(0, callSpan);
        }

        // Deferred binding for unknown expression-position functions (respects FunctionNotFoundWarning;
        // CompileTimeConstantFolder still rejects UserMethodCallExpr so #DIM CONST typos fail at compile time).
        if (ctx.OnMissingFunction is not null)
        {
            ctx.OnMissingFunction(
                "ERA1436",
                $"Unknown expression function or method '{name}'.",
                callSpan,
                [name]);
        }
        else if (_symbols.Options.FunctionNotFoundWarning != DisplayWarningFlag.IGNORE && !_symbols.External.IsPluginUnit)
        {
            ctx.Diagnostics.ReportWarning(
                "ERA1436",
                $"Unknown expression function or method '{name}'.",
                callSpan,
                ctx.FilePath,
                null,
                [name]);
        }

        if (ctx.OnMissingFunction is null)
        {
            _symbols.ReportGameFunction(name, callSpan, ctx.FilePath, ctx.Diagnostics);
        }

        return new UserMethodCallExpr(
            name,
            TargetFunctionId: -1,
            ctx.ExpectedValueKind ?? VariableValueKind.Int,
            rawArgs,
            callSpan);
    }

    private ExprNode BindUserMethodCall(
        UserFunctionSymbol userFn,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        ctx.OnUserFunctionReferenced?.Invoke(userFn);

        ImmutableArray<ExprNode?> converted = ValidateAndConvertUserCallArguments(
            userFn,
            rawArgs,
            callSpan,
            ctx.FilePath,
            ctx.Diagnostics);

        return new UserMethodCallExpr(
            userFn.Name,
            userFn.FunctionId,
            userFn.MethodReturnKind ?? VariableValueKind.Int,
            converted,
            callSpan);
    }

    public ImmutableArray<ExprNode?> ValidateAndConvertUserCallArguments(
        UserFunctionSymbol targetFn,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        string? filePath,
        DiagnosticBag diagnostics)
    {
        // Trim trailing single omitted null when caller wrote FOO() with 0 args
        int effectiveCount = rawArgs.Length;
        if (effectiveCount > targetFn.Parameters.Count)
        {
            diagnostics.ReportError(
                "ERA1437",
                $"Too many arguments in call to '@{targetFn.Name}': expected at most {targetFn.Parameters.Count}, got {effectiveCount}.",
                callSpan,
                filePath,
                null,
                [targetFn.Name, targetFn.Parameters.Count.ToString(), effectiveCount.ToString()]);
            effectiveCount = targetFn.Parameters.Count;
        }

        var converted = new ExprNode?[targetFn.Parameters.Count];
        for (int i = 0; i < targetFn.Parameters.Count; i++)
        {
            ParsedFunctionParameter param = targetFn.Parameters[i];
            ExprNode? arg = i < effectiveCount ? rawArgs[i] : null;
            ResolvedVariable destVar = param.TargetVariable.Variable;

            if (destVar.IsByRef)
            {
                if (arg is null)
                {
                    diagnostics.ReportError("ERA1438", $"By-reference parameter {i + 1} of '@{targetFn.Name}' cannot be omitted.", callSpan, filePath, null, [targetFn.Name, (i + 1).ToString()]);
                    continue;
                }

                if (arg is not VariableAccessExpr refArg || refArg.Variable.ArrayRank == 0)
                {
                    diagnostics.ReportError("ERA1439", $"By-reference parameter {i + 1} of '@{targetFn.Name}' requires an array variable.", arg.Span, filePath, null, [targetFn.Name, (i + 1).ToString()]);
                    continue;
                }

                if (refArg.Variable.ValueKind != destVar.ValueKind || refArg.Variable.ArrayRank != destVar.ArrayRank)
                {
                    diagnostics.ReportError(
                        "ERA1440",
                        $"By-reference argument {i + 1} type/dimension ({refArg.Variable.ValueKind} {refArg.Variable.ArrayRank}D) does not match parameter '{destVar.Name}' ({destVar.ValueKind} {destVar.ArrayRank}D).",
                        arg.Span,
                        filePath,
                        null,
                        [(i + 1).ToString(), refArg.Variable.ValueKind.ToString(), refArg.Variable.ArrayRank.ToString(), destVar.Name, destVar.ValueKind.ToString(), destVar.ArrayRank.ToString()]);
                    continue;
                }

                if (refArg.Variable.Scope == VariableScopeKind.FunctionDynamic)
                {
                    refArg.Variable.IsRegisterPromoted = false;
                }

                converted[i] = refArg;
                continue;
            }

            if (arg is null)
            {
                if (!param.HasExplicitDefault && !_symbols.Options.CompatiFuncArgOptional)
                {
                    diagnostics.ReportError(
                        "ERA1441",
                        $"Argument {i + 1} of '@{targetFn.Name}' cannot be omitted unless a default value is declared or CompatiFuncArgOptional is enabled.",
                        callSpan,
                        filePath,
                        null,
                        [targetFn.Name, (i + 1).ToString()]);
                    continue;
                }

                // Unoptimised code writes the default in here. A callee that counts its arguments must not get it,
                // because HPR_ARGCOUNT is the same in every profile.
                bool omitDefaultAtCallSite = _symbols.Options.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized
                    || targetFn.CountsArguments;
                converted[i] = !omitDefaultAtCallSite && param.HasExplicitDefault
                    ? destVar.ValueKind switch
                    {
                        VariableValueKind.Str => new StrLiteralExpr(param.DefaultStrValue, callSpan),
                        VariableValueKind.Real => new RealLiteralExpr(BitConverter.Int64BitsToDouble(param.DefaultIntValue), callSpan),
                        _ => new IntLiteralExpr(param.DefaultIntValue, callSpan),
                    }
                    : null;
                continue;
            }

            if (IsDisallowedBareMultiDim(arg) && arg is VariableAccessExpr bare)
            {
                if (bare.Variable.ArrayRank >= 2)
                {
                    diagnostics.ReportError("ERA1442", $"Multi-dimensional variable '{bare.Variable.Name}' requires subscripts when passed by value.", bare.Span, filePath, null, [bare.Variable.Name]);
                }
                else
                {
                    diagnostics.ReportError("ERA1450", $"Variable '{bare.Variable.Name}' requires explicit subscripts when evaluated as a scalar value.", bare.Span, filePath, null, [bare.Variable.Name]);
                }

                continue;
            }

            if (arg.ValueKind != destVar.ValueKind)
            {
                if (_symbols.Options.SkiaRealNumericProfile)
                {
                    if (arg.ValueKind == VariableValueKind.Int && destVar.ValueKind == VariableValueKind.Real)
                    {
                        converted[i] = PromoteToReal(arg);
                        continue;
                    }

                    if (arg.ValueKind == VariableValueKind.Real && destVar.ValueKind == VariableValueKind.Int)
                    {
                        converted[i] = TruncateToInt(arg);
                        continue;
                    }
                }

                if (arg.ValueKind is VariableValueKind.Int or VariableValueKind.Real && destVar.ValueKind == VariableValueKind.Str && _symbols.Options.CompatiFuncArgAutoConvert)
                {
                    BuiltinMethodCatalog.TryGet("TOSTR", ignoreCase: true, out BuiltinMethodSpec? toStrSpec);
                    converted[i] = arg switch
                    {
                        IntLiteralExpr constI => new StrLiteralExpr(constI.Value.ToString(CultureInfo.InvariantCulture), arg.Span),
                        RealLiteralExpr constR => new StrLiteralExpr(constR.Value.ToString(CultureInfo.InvariantCulture), arg.Span),
                        _ => new BuiltinMethodCallExpr(toStrSpec!, [arg], arg.Span),
                    };
                    continue;
                }

                diagnostics.ReportError(
                    "ERA1443",
                    $"Argument {i + 1} of '@{targetFn.Name}' expects {destVar.ValueKind}, but got {arg.ValueKind}.",
                    arg.Span,
                    filePath,
                    null,
                    [targetFn.Name, (i + 1).ToString(), destVar.ValueKind.ToString(), arg.ValueKind.ToString()]);
                continue;
            }

            converted[i] = arg;
        }

        if (_symbols.Options.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized)
        {
            int trimmedLen = converted.Length;
            while (trimmedLen > 0 && converted[trimmedLen - 1] is null)
            {
                trimmedLen--;
            }

            if (trimmedLen == 0)
            {
                return [];
            }

            if (trimmedLen < converted.Length)
            {
                return [.. converted.AsSpan(0, trimmedLen)];
            }
        }

        return [.. converted];
    }

    public ExprNode BindBuiltinMethodCall(
        BuiltinMethodSpec spec,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        string? filePath,
        DiagnosticBag diagnostics)
    {
        var dummyCtx = new ParseContext(
            null!, null, filePath, diagnostics, false, false, false, false, false, null, 0, null, null, null);
        return BindBuiltinMethodCall(spec, rawArgs, callSpan, ref dummyCtx);
    }

    private ExprNode BindBuiltinMethodCall(
        BuiltinMethodSpec spec,
        ImmutableArray<ExprNode?> rawArgs,
        SourceSpan callSpan,
        ref ParseContext ctx)
    {
        if (_symbols.Options.SkiaRealNumericProfile
            && TryBindSkiaRealBuiltinOverload(spec, rawArgs, callSpan, out ExprNode? skiaBound))
        {
            return skiaBound!;
        }

        if (!_symbols.External.IsPluginUnit && FeatureTable.Current.IsPluginOnly(spec.Kind))
        {
            ctx.Diagnostics.ReportError(PluginOnlyCode, $"{spec.Name} only works in the ERB files of a plugin.", callSpan, ctx.FilePath, null, [spec.Name]);
        }

        string? lastMismatchReason = null;
        foreach (MethodOverloadSpec ov in spec.Overloads)
        {
            if (TryMatchOverload(spec, ov, rawArgs, _symbols.Options.SkiaRealNumericProfile, out ImmutableArray<ExprNode?> resolvedArgs, out string? mismatch))
            {
                // Mark any local dynamic array passed by ref so it is not scalar-register-promoted!
                for (int i = 0; i < resolvedArgs.Length; i++)
                {
                    MethodParamKind pk = GetParamKindAt(ov, i);
                    if (IsRefParamKind(pk) && resolvedArgs[i] is VariableAccessExpr va && va.Variable.Scope == VariableScopeKind.FunctionDynamic)
                    {
                        va.Variable.IsRegisterPromoted = false;
                    }
                }

                if (spec.Kind == BuiltinMethodKind.HPR_HASINSTR && resolvedArgs is [ExprNode asked])
                {
                    _symbols.ReportAlwaysMissingInstruction(asked, callSpan, ctx.FilePath, ctx.Diagnostics);
                }

                bool canFold = spec.CanConstantFold
                    || (_symbols.Options.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized
                        && spec.Kind is BuiltinMethodKind.COLOR_FROMNAME or BuiltinMethodKind.GETNUM);
                if (canFold && TryFoldBuiltinMethod(spec.Kind, resolvedArgs, callSpan, ctx.ActiveFunction, out ExprNode? folded))
                {
                    return folded!;
                }

                if (spec.Kind is BuiltinMethodKind.GETNUM or BuiltinMethodKind.GETNUMB
                    && resolvedArgs is [_, StrLiteralExpr keyword, ..])
                {
                    string? variable = resolvedArgs[0] switch
                    {
                        VariableAccessExpr { Variable.IsSetByGame: true } access => access.Variable.Name,
                        StrLiteralExpr named => named.Value,
                        _ => null,
                    };
                    if (variable is not null)
                    {
                        _symbols.ReportGameName(keyword.Value, variable, keyword.Span, ctx.FilePath, ctx.Diagnostics);
                    }
                }

                return new BuiltinMethodCallExpr(spec, resolvedArgs, callSpan, MatchedOverload: ov);
            }

            lastMismatchReason = mismatch;
        }

        string reason = lastMismatchReason ?? "no matching overload";
        ctx.Diagnostics.ReportError(
            "ERA1444",
            $"Invalid arguments to built-in method '{spec.Name}': {reason}.",
            callSpan,
            ctx.FilePath,
            null,
            [spec.Name, reason]);
        return spec.ReturnKind switch
        {
            VariableValueKind.Str => new StrLiteralExpr(string.Empty, callSpan),
            VariableValueKind.Real => new RealLiteralExpr(0.0, callSpan),
            _ => new IntLiteralExpr(0, callSpan),
        };
    }
}
