using Hypera.Localization;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class RuntimeDynamicCompiler
{
    public long GetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_numeric_variable", variableExpression));
        }

        long raw;
        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarInt:
                    raw = fastVars.GetInt0D(cached.SlotId);
                    return cached.ValueKind == VariableValueKind.Real
                        ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                        : raw;

                case DynamicVarFastKind.Global1DConstInt:
                    raw = fastVars.GetInt1D(cached.SlotId, cached.ConstIndex0);
                    return cached.ValueKind == VariableValueKind.Real
                        ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                        : raw;

                case DynamicVarFastKind.Global1DLocalIntSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        raw = fastVars.GetInt1D(cached.SlotId, arr[0]);
                        return cached.ValueKind == VariableValueKind.Real
                            ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                            : raw;
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticIntSub:
                    raw = fastVars.GetInt1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex));
                    return cached.ValueKind == VariableValueKind.Real
                        ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
                        : raw;
            }
        }

        raw = ReadVariableInt(cached.Ast, engine, activeFrame);
        return cached.ValueKind == VariableValueKind.Real
            ? ExpressionParser.TruncateDoubleToInt64(BitConverter.Int64BitsToDouble(raw))
            : raw;
    }

    public string GetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_string_variable", variableExpression));
        }

        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarStr:
                    return fastVars.GetStr0D(cached.SlotId);

                case DynamicVarFastKind.Global1DConstStr:
                    return fastVars.GetStr1D(cached.SlotId, cached.ConstIndex0);

                case DynamicVarFastKind.Global1DLocalStrSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        return fastVars.GetStr1D(cached.SlotId, arr[0]);
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticStrSub:
                    return fastVars.GetStr1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex));
            }
        }

        return ReadVariableStr(cached.Ast, engine, activeFrame);
    }

    public void SetVariableInt(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, long value)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.IsReadOnly)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.read_only_variable", cached.Ast.Variable.Name));
        }

        if (cached.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_numeric_variable", variableExpression));
        }

        long stored = cached.ValueKind == VariableValueKind.Real
            ? BitConverter.DoubleToInt64Bits((double)value)
            : value;
        WriteCachedNumericVariable(cached, stored, engine, activeFrame);
    }

    public void SetVariableReal(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, double value)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.IsReadOnly)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.read_only_variable", cached.Ast.Variable.Name));
        }

        if (cached.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_numeric_variable", variableExpression));
        }

        long stored = cached.ValueKind == VariableValueKind.Real
            ? BitConverter.DoubleToInt64Bits(value)
            : ExpressionParser.TruncateDoubleToInt64(value);
        WriteCachedNumericVariable(cached, stored, engine, activeFrame);
    }

    private void WriteCachedNumericVariable(CachedDynamicVarAccess cached, long rawBits, EmueraEngine engine, CallFrame? activeFrame)
    {
        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarInt:
                    fastVars.SetInt0D(cached.SlotId, rawBits);
                    return;

                case DynamicVarFastKind.Global1DConstInt:
                    fastVars.SetInt1D(cached.SlotId, cached.ConstIndex0, rawBits);
                    return;

                case DynamicVarFastKind.Global1DLocalIntSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        fastVars.SetInt1D(cached.SlotId, arr[0], rawBits);
                        return;
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticIntSub:
                    fastVars.SetInt1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex), rawBits);
                    return;
            }
        }

        WriteVariableInt(cached.Ast, rawBits, engine, activeFrame);
    }

    public void SetVariableStr(EmueraEngine engine, CallFrame? activeFrame, string variableExpression, string value)
    {
        ArgumentNullException.ThrowIfNull(engine);
        CachedDynamicVarAccess cached = GetOrParseDynamicVariableAccess(variableExpression, activeFrame);
        if (cached.IsReadOnly)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.read_only_variable", cached.Ast.Variable.Name));
        }

        if (cached.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_string_variable", variableExpression));
        }

        string safeValue = value ?? string.Empty;
        VariableStore? fastVars = engine.FastVariables;
        if (fastVars is not null)
        {
            switch (cached.FastKind)
            {
                case DynamicVarFastKind.GlobalScalarStr:
                    fastVars.SetStr0D(cached.SlotId, safeValue);
                    return;

                case DynamicVarFastKind.Global1DConstStr:
                    fastVars.SetStr1D(cached.SlotId, cached.ConstIndex0, safeValue);
                    return;

                case DynamicVarFastKind.Global1DLocalStrSub when activeFrame is not null && (uint)cached.SubscriptSlotIndex < (uint)activeFrame.LocalSlots.Length:
                {
                    long[]? arr = activeFrame.LocalSlots[cached.SubscriptSlotIndex].IntArray;
                    if (arr is { Length: > 0 })
                    {
                        fastVars.SetStr1D(cached.SlotId, arr[0], safeValue);
                        return;
                    }

                    break;
                }

                case DynamicVarFastKind.Global1DStaticStrSub:
                    fastVars.SetStr1D(cached.SlotId, fastVars.GetInt0D(cached.SubscriptSlotIndex), safeValue);
                    return;
            }
        }

        WriteVariableStr(cached.Ast, safeValue, engine, activeFrame);
    }

    public long VariableExists(EmueraEngine engine, CallFrame? activeFrame, string variableName)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return 0L;
        }

        string trimmed = variableName.Trim();
        if (trimmed.Contains(':'))
        {
            return 0L;
        }

        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        string? explicitFunc = null;
        int atIdx = trimmed.IndexOf('@');
        if (atIdx > 0)
        {
            explicitFunc = trimmed[(atIdx + 1)..].Trim();
            trimmed = trimmed[..atIdx].Trim();
        }

        if (_symbols.TryResolveVariable(trimmed, explicitFunc, fnSym, out ResolvedVariable? resolved) && resolved is not null)
        {
            return resolved.ValueKind == VariableValueKind.Str ? 2L : 1L;
        }

        return DefaultRuntimeDynamicEvaluator.Instance.VariableExists(engine, activeFrame, variableName);
    }

    public long VariableCellExists(EmueraEngine engine, CallFrame? activeFrame, string variableCellExpression, long flag)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (flag == 0L)
        {
            return VariableExists(engine, activeFrame, variableCellExpression);
        }

        if (string.IsNullOrWhiteSpace(variableCellExpression))
        {
            return 0L;
        }

        try
        {
            UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
            var diagnostics = new DiagnosticBag();
            var span = new SourceSpan(0, 1, 1, 1, variableCellExpression.Length);
            ImmutableArray<ErbToken> tokens = _lexer.Tokenize(variableCellExpression, 0, "<existvar>", 1, 1, diagnostics, LexModeFlags.None);
            if (diagnostics.HasErrors)
            {
                return 0L;
            }

            var stream = new TokenStream(tokens, span);
            VariableAccessExpr? va = _exprParser.ParseVariableLValue(stream, fnSym, "<existvar>", diagnostics, requireWritable: false);
            if (diagnostics.HasErrors || va is null || !stream.IsAtEnd)
            {
                return 0L;
            }

            Span<long> subs = stackalloc long[3];
            int subCount = EvalSubscripts(va.Subscripts, subs, engine, activeFrame);
            ResolvedVariable v = va.Variable;

            if (v.Scope == VariableScopeKind.Constant)
            {
                int d0 = v.Dimensions.Length >= 1 ? Math.Max(1, v.Dimensions[0]) : 1;
                int d1 = v.Dimensions.Length >= 2 ? Math.Max(1, v.Dimensions[1]) : 1;
                int d2 = v.Dimensions.Length >= 3 ? Math.Max(1, v.Dimensions[2]) : 1;
                return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                    v.ArrayRank, d0, d1, d2, subCount,
                    subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
            }

            if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference)
            {
                if (activeFrame is null
                    || !activeFrame.TryGetLocal(v.Name, _options.IgnoreCase, out FrameLocalStorage? local)
                    || local is null)
                {
                    return 0L;
                }

                if (v.Scope == VariableScopeKind.Reference && !local.IsBoundRef)
                {
                    return 0L;
                }

                return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                    local.Rank, local.Dim0, local.Dim1, local.Dim2, subCount,
                    subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
            }

            VariableStore store = engine.RequireVariableStore();
            if (v.IsCharaData)
            {
                CharacterStore chars = store.Characters;
                if (!chars.TryGetSchema(v.SlotId, out CharacterSlotSchema? schema) || schema is null)
                {
                    return 0L;
                }

                long charaIdx = subCount >= 1 ? subs[0] : store.Target;
                if ((ulong)charaIdx >= (ulong)chars.Count)
                {
                    return 0L;
                }

                int remCount = Math.Max(0, subCount - 1);
                return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                    schema.SubRank, schema.Dim0, schema.Dim1, schema.Dim2, remCount,
                    remCount >= 1 ? subs[1] : 0, remCount >= 2 ? subs[2] : 0, 0) ? 1L : 0L;
            }

            int cellSlotId = v.SlotId;
            if (cellSlotId < 0)
            {
                if (v.Scope == VariableScopeKind.FunctionStatic
                    && !string.IsNullOrEmpty(v.OwnerFunctionName))
                {
                    if (store.TryResolveExistingSlot($"{v.Name}@{v.OwnerFunctionName}", out int existingSlotId))
                    {
                        cellSlotId = existingSlotId;
                    }
                    else
                    {
                        int virtualDim0 = v.Dimensions.IsDefaultOrEmpty ? 0 : v.Dimensions[0];
                        return virtualDim0 > 0 && DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                            v.ArrayRank, virtualDim0, 1, 1, subCount,
                            subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
                    }
                }
                else
                {
                    return 0L;
                }
            }

            if (!store.TryGetSlotShape(cellSlotId, out _, out int rank, out int dim0, out int dim1, out int dim2))
            {
                return 0L;
            }

            return DefaultRuntimeDynamicEvaluator.AreIndicesInBounds(
                rank, dim0, dim1, dim2, subCount,
                subCount >= 1 ? subs[0] : 0, subCount >= 2 ? subs[1] : 0, subCount >= 3 ? subs[2] : 0) ? 1L : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private const int SharedDynamicVarCacheFunctionId = -1;
    private const int NullFramePrivateCacheFunctionId = -2;
    private readonly Dictionary<string, string[]> _sharedDynamicVarIdentifiers = new(256, StringComparer.Ordinal);

    internal int DynamicVarCacheCount => _dynamicVarCache.Count;

    internal bool HasSharedDynamicVarCacheEntry(string variableExpression) =>
        _dynamicVarCache.ContainsKey(new DynamicVarCacheKey(SharedDynamicVarCacheFunctionId, variableExpression));

    internal string? TryGetDynamicVarFastKindName(int functionId, string variableExpression) =>
        _dynamicVarCache.TryGetValue(new DynamicVarCacheKey(functionId, variableExpression), out CachedDynamicVarAccess? cached)
            ? cached.FastKind.ToString()
            : null;

    private CachedDynamicVarAccess GetOrParseDynamicVariableAccess(string variableExpression, CallFrame? activeFrame)
    {
        int fnId = activeFrame?.FunctionId ?? NullFramePrivateCacheFunctionId;
        var fnKey = new DynamicVarCacheKey(fnId, variableExpression);
        if (_dynamicVarCache.TryGetValue(fnKey, out CachedDynamicVarAccess? cached))
        {
            return cached;
        }

        var sharedKey = new DynamicVarCacheKey(SharedDynamicVarCacheFunctionId, variableExpression);
        if (_dynamicVarCache.TryGetValue(sharedKey, out CachedDynamicVarAccess? sharedCached))
        {
            if (activeFrame is null || !IsSharedEntryShadowedByFrame(variableExpression, activeFrame))
            {
                return sharedCached;
            }
        }

        VariableAccessExpr va = ParseDynamicVariableAccess(variableExpression, activeFrame, requireWritable: false, out ImmutableArray<ErbToken> tokens);
        CachedDynamicVarAccess entry = BuildCachedDynamicVarAccess(va, activeFrame);

        if (_dynamicVarCache.Count >= MaxDynamicVarCacheEntries)
        {
            _dynamicVarCache.Clear();
            _sharedDynamicVarIdentifiers.Clear();
        }

        if (TryExtractSharedIdentifiers(tokens, va, out string[] sharedIdentifiers))
        {
            _dynamicVarCache[sharedKey] = entry;
            _sharedDynamicVarIdentifiers[variableExpression] = sharedIdentifiers;
        }
        else
        {
            _dynamicVarCache[fnKey] = entry;
        }

        return entry;
    }

    private bool IsSharedEntryShadowedByFrame(string variableExpression, CallFrame activeFrame)
    {
        bool hasModuleDesc = _module.TryGetFunctionById(activeFrame.FunctionId, out FunctionDescriptor? fd) && fd is not null;
        FrameLocalStorage[] locals = activeFrame.LocalSlots;

        if (hasModuleDesc && fd!.LocalVariables.IsEmpty && locals.Length == 0)
        {
            return false;
        }

        if (!_sharedDynamicVarIdentifiers.TryGetValue(variableExpression, out string[]? identifiers))
        {
            return true;
        }

        if (identifiers.Length == 0)
        {
            return false;
        }

        StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        for (int i = 0; i < locals.Length; i++)
        {
            FrameLocalStorage? loc = locals[i];
            if (loc is null)
            {
                continue;
            }

            for (int k = 0; k < identifiers.Length; k++)
            {
                if (string.Equals(loc.Name, identifiers[k], cmp))
                {
                    return true;
                }
            }
        }

        if (hasModuleDesc)
        {
            ImmutableArray<VariableSlotDescriptor> descLocals = fd!.LocalVariables;
            for (int i = 0; i < descLocals.Length; i++)
            {
                string rawName = descLocals[i].Name;
                int atIdx = rawName.IndexOf('@');
                ReadOnlySpan<char> shortName = atIdx >= 0 ? rawName.AsSpan(0, atIdx) : rawName.AsSpan();
                for (int k = 0; k < identifiers.Length; k++)
                {
                    if (shortName.Equals(identifiers[k].AsSpan(), cmp))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        if (fnSym is not null && fnSym.PrivateVariables.Count > 0)
        {
            for (int k = 0; k < identifiers.Length; k++)
            {
                if (fnSym.PrivateVariables.ContainsKey(identifiers[k]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryExtractSharedIdentifiers(ImmutableArray<ErbToken> tokens, VariableAccessExpr va, out string[] identifiers)
    {
        identifiers = [];
        if (!IsFunctionIndependentExpr(va))
        {
            return false;
        }

        List<string>? collected = null;
        StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < tokens.Length; i++)
        {
            ErbToken tok = tokens[i];
            if (tok.Kind is ErbTokenKind.FormStringLiteral or ErbTokenKind.InlineYenAtForm)
            {
                return false;
            }

            if (tok.Kind != ErbTokenKind.Identifier || string.IsNullOrEmpty(tok.Text))
            {
                continue;
            }

            if (i > 0 && tokens[i - 1].Kind == ErbTokenKind.At)
            {
                return false;
            }

            string text = tok.Text;
            if (IsContextDependentIdentifier(text))
            {
                return false;
            }

            collected ??= new List<string>(2);
            bool exists = false;
            for (int j = 0; j < collected.Count; j++)
            {
                if (string.Equals(collected[j], text, cmp))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                collected.Add(text);
            }
        }

        identifiers = collected is not null ? collected.ToArray() : [];
        return true;
    }

    private static bool IsContextDependentIdentifier(string name) =>
        name.Equals("__FUNCTION__", StringComparison.OrdinalIgnoreCase)
        || name.Equals("__LINE__", StringComparison.OrdinalIgnoreCase)
        || name.Equals("__FILE__", StringComparison.OrdinalIgnoreCase)
        || name.Equals("LOCAL", StringComparison.OrdinalIgnoreCase)
        || name.Equals("LOCALS", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ARG", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ARGS", StringComparison.OrdinalIgnoreCase)
        || name.Equals("LOCALF", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ARGF", StringComparison.OrdinalIgnoreCase)
        || name.Equals("EXISTVAR", StringComparison.OrdinalIgnoreCase)
        || name.Equals("VARSIZE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("STRFORM", StringComparison.OrdinalIgnoreCase)
        || name.Equals("GETVAR", StringComparison.OrdinalIgnoreCase)
        || name.Equals("GETVARS", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SETVAR", StringComparison.OrdinalIgnoreCase)
        || name.Equals("EVALUATE", StringComparison.OrdinalIgnoreCase)
        || name.Equals("GETNUM", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ERDNAME", StringComparison.OrdinalIgnoreCase);

    private static bool IsFunctionIndependentExpr(ExprNode node)
    {
        switch (node)
        {
            case VariableAccessExpr va:
            {
                ResolvedVariable v = va.Variable;
                if (v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference or VariableScopeKind.FunctionStatic
                    || v.OwnerFunctionName is not null
                    || v.Name.Equals("__FUNCTION__", StringComparison.OrdinalIgnoreCase)
                    || v.Name.Equals("__LINE__", StringComparison.OrdinalIgnoreCase)
                    || v.Name.Equals("__FILE__", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                ImmutableArray<ExprNode> subs = va.Subscripts;
                for (int i = 0; i < subs.Length; i++)
                {
                    if (!IsFunctionIndependentExpr(subs[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            case IntLiteralExpr il:
                return il.ConstArraySource is null || IsFunctionIndependentExpr(il.ConstArraySource);

            case RealLiteralExpr rl:
                return rl.ConstArraySource is null || IsFunctionIndependentExpr(rl.ConstArraySource);

            case StrLiteralExpr sl:
                return sl.ConstArraySource is null || IsFunctionIndependentExpr(sl.ConstArraySource);

            case CastExpr cast:
                return IsFunctionIndependentExpr(cast.Operand);

            case UnaryExpr unary:
                return IsFunctionIndependentExpr(unary.Operand);

            case IncDecExpr incDec:
                return IsFunctionIndependentExpr(incDec.Target);

            case BinaryExpr binary:
                return IsFunctionIndependentExpr(binary.Left) && IsFunctionIndependentExpr(binary.Right);

            case TernaryExpr ternary:
                for (ExprNode rest = ternary; ; )
                {
                    if (rest is not TernaryExpr arm)
                    {
                        return IsFunctionIndependentExpr(rest);
                    }

                    if (!IsFunctionIndependentExpr(arm.Condition) || !IsFunctionIndependentExpr(arm.TrueExpr))
                    {
                        return false;
                    }

                    rest = arm.FalseExpr;
                }

            case ChainExpr chain:
                return IsFunctionIndependentExpr(chain.First) && chain.Steps.TrueForAll(IsFunctionIndependentExpr);

            case ChainValueExpr:
                return true;

            case KeywordSubscriptExpr kw:
                return IsFunctionIndependentExpr(kw.KeyStringExpr);

            case BuiltinMethodCallExpr builtin:
            {
                if (IsContextDependentIdentifier(builtin.Method.Name))
                {
                    return false;
                }

                ImmutableArray<ExprNode?> args = builtin.Arguments;
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] is { } arg && !IsFunctionIndependentExpr(arg))
                    {
                        return false;
                    }
                }

                return true;
            }

            case UserMethodCallExpr userCall:
            {
                ImmutableArray<ExprNode?> args = userCall.Arguments;
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] is { } arg && !IsFunctionIndependentExpr(arg))
                    {
                        return false;
                    }
                }

                return true;
            }

            case StrFormExpr:
            default:
                return false;
        }
    }

    private CachedDynamicVarAccess BuildCachedDynamicVarAccess(VariableAccessExpr va, CallFrame? activeFrame)
    {
        ResolvedVariable v = va.Variable;
        bool isReadOnly = v.IsConst || v.IsReadOnly;
        DynamicVarFastKind fastKind = DynamicVarFastKind.GeneralAst;
        long constIndex0 = 0;
        int subSlotIndex = -1;

        bool isDirectGlobalOrFuncStatic =
            !v.IsCharaData
            && v.SlotId >= 0
            && v.ArrayRank <= 1
            && v.Scope is VariableScopeKind.BuiltinStatic or VariableScopeKind.GlobalDim or VariableScopeKind.GlobalDimSavedata or VariableScopeKind.FunctionStatic;

        if (isDirectGlobalOrFuncStatic)
        {
            bool isStr = v.ValueKind == VariableValueKind.Str;
            if (va.Subscripts.Length == 0)
            {
                fastKind = isStr ? DynamicVarFastKind.GlobalScalarStr : DynamicVarFastKind.GlobalScalarInt;
            }
            else if (va.Subscripts.Length == 1)
            {
                ExprNode sub = va.Subscripts[0];
                if (sub is IntLiteralExpr lit)
                {
                    fastKind = isStr ? DynamicVarFastKind.Global1DConstStr : DynamicVarFastKind.Global1DConstInt;
                    constIndex0 = lit.Value;
                }
                else if (sub is VariableAccessExpr subVa
                         && subVa.ValueKind == VariableValueKind.Int
                         && (subVa.Subscripts.Length == 0
                             || (subVa.Subscripts.Length == 1 && subVa.Subscripts[0] is IntLiteralExpr { Value: 0L })))
                {
                    ResolvedVariable sv = subVa.Variable;
                    if (sv.Scope == VariableScopeKind.FunctionDynamic && sv.ArrayRank <= 1 && activeFrame is not null)
                    {
                        StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        FrameLocalStorage[] locals = activeFrame.LocalSlots;
                        for (int i = 0; i < locals.Length; i++)
                        {
                            FrameLocalStorage? loc = locals[i];
                            if (loc is not null
                                && loc.Scope == VariableScopeKind.FunctionDynamic
                                && loc.ValueKind == VariableValueKind.Int
                                && loc.Rank <= 1
                                && loc.Offset == 0
                                && loc.IntArray is { Length: > 0 }
                                && string.Equals(loc.Name, sv.Name, cmp))
                            {
                                fastKind = isStr ? DynamicVarFastKind.Global1DLocalStrSub : DynamicVarFastKind.Global1DLocalIntSub;
                                subSlotIndex = i;
                                break;
                            }
                        }
                    }
                    else if (!sv.IsCharaData
                             && sv.SlotId >= 0
                             && sv.ArrayRank <= 1
                             && sv.Scope is VariableScopeKind.BuiltinStatic or VariableScopeKind.GlobalDim or VariableScopeKind.GlobalDimSavedata or VariableScopeKind.FunctionStatic)
                    {
                        fastKind = isStr ? DynamicVarFastKind.Global1DStaticStrSub : DynamicVarFastKind.Global1DStaticIntSub;
                        subSlotIndex = sv.SlotId;
                    }
                }
            }
        }

        return new CachedDynamicVarAccess
        {
            Ast = va,
            FastKind = fastKind,
            ValueKind = va.ValueKind,
            IsReadOnly = isReadOnly,
            SlotId = v.SlotId,
            ConstIndex0 = constIndex0,
            SubscriptSlotIndex = subSlotIndex,
        };
    }

    private VariableAccessExpr ParseDynamicVariableAccess(string variableExpression, CallFrame? activeFrame, bool requireWritable) =>
        ParseDynamicVariableAccess(variableExpression, activeFrame, requireWritable, out _);

    private VariableAccessExpr ParseDynamicVariableAccess(
        string variableExpression,
        CallFrame? activeFrame,
        bool requireWritable,
        out ImmutableArray<ErbToken> tokens)
    {
        UserFunctionSymbol? fnSym = ResolveActiveFunctionSymbol(activeFrame);
        var diagnostics = new DiagnosticBag();
        var span = new SourceSpan(0, 1, 1, 1, Math.Max(1, variableExpression.Length));
        tokens = _lexer.Tokenize(variableExpression, 0, "<dynamic-var>", 1, 1, diagnostics, LexModeFlags.None);
        var stream = new TokenStream(tokens, span);

        VariableAccessExpr? va = _exprParser.ParseVariableLValue(stream, fnSym, "<dynamic-var>", diagnostics, requireWritable: requireWritable);
        if (!stream.IsAtEnd)
        {
            string tok = stream.Current.Text ?? stream.Current.Kind.ToString();
            diagnostics.ReportError("ERA1903", $"Unexpected token '{tok}' in variable designator '{variableExpression}'.", stream.Current.Span, "<dynamic-var>", null, [tok, variableExpression]);
        }

        if (diagnostics.ToImmutableArray().FirstOrDefault(static d => d.Code == "ERA1426") is { Arguments: [string unknown, ..] })
        {
            throw new KeyNotFoundException(EngineText.Of(
                activeFrame?.Owner is null ? "diag.runtime.no_variable" : "diag.runtime.no_variable.plugin",
                unknown));
        }

        diagnostics.ThrowIfErrors();
        return va ?? throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", variableExpression));
    }
}
