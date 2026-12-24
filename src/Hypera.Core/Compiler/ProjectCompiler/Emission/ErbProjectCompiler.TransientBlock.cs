using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    /// <summary>
    /// Compiles an ad-hoc ERB statement block (including <c>#DIM</c>/<c>#DIMS</c>, <c>VARI</c>/<c>VARS</c>,
    /// <c>IF</c>/<c>FOR</c>/<c>WHILE</c>/<c>REPEAT</c>/<c>SELECTCASE</c>, <c>$label</c>, <c>PRINT*</c>,
    /// and <c>CALL</c>/<c>CALLFORM</c> into the host module) into a self-contained <see cref="TransientCodeOverlay"/>
    /// without mutating <paramref name="symbols"/> or <paramref name="targetModule"/>.
    /// </summary>
    internal TransientCodeOverlay? CompileTransientScriptBlock(
        string scriptText,
        SymbolTable symbols,
        BytecodeModule targetModule,
        DiagnosticBag diagnostics,
        bool isDebugMode = true,
        Plugins.PluginUnit? owner = null)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(targetModule);
        ArgumentNullException.ThrowIfNull(diagnostics);

        const string virtualPath = "<side-console>";
        var moduleBuilder = new ModuleEmitBuilder(symbols);
        int fileId = moduleBuilder.SourceMap.GetOrAddFile(virtualPath);

        var preprocessor = new ErbPreprocessor(_options, isDebugMode, symbols.External.RenameDictionary);
        var lexer = new ErbLexer(_options, isDebugMode, symbols.TryGetMacroTokens);
        var exprParser = new ExpressionParser(symbols);
        var configPlaceholder = new ConfigLoadResult(
            _options,
            RuntimeOptions.Default,
            new Dictionary<ConfigCode, object>(),
            new HashSet<ConfigCode>(),
            new SettingJsonData());
        var constantFolder = new CompileTimeConstantFolder(
            symbols,
            configPlaceholder,
            GameBaseData.Default,
            lexer,
            exprParser);
        var erhCompiler = new ErhCompiler(symbols, lexer, exprParser, constantFolder);

        ImmutableArray<PreprocessedLine> preprocessed = preprocessor.PreprocessFile(
            fileId,
            virtualPath,
            scriptText ?? string.Empty,
            diagnostics,
            symbols.IsMacroDefined,
            isErhFile: false);

        if (diagnostics.HasErrors)
        {
            return null;
        }

        var span0 = new SourceSpan(fileId, 1, 1, 1, 1);
        var fn = new UserFunctionSymbol
        {
            FunctionId = -1,
            Name = "__HYPERA_SIDE_CONSOLE__",
            HeaderSpan = span0,
            FilePath = virtualPath,
            DefinitionOrder = int.MaxValue,
            IsEvent = false,
            IsSystem = false,
            PrivateVariables = new Dictionary<string, ResolvedVariable>(symbols.IdentifierComparer),
            DollarLabels = new Dictionary<string, int>(symbols.IdentifierComparer),
            DollarLabelSpans = new Dictionary<string, SourceSpan>(symbols.IdentifierComparer),
            IsReachable = true,
        };

        var headerLine = new PreprocessedLine(fileId, virtualPath, 1, 1, 1, "@__HYPERA_SIDE_CONSOLE__", "@__HYPERA_SIDE_CONSOLE__");
        var unit = new ParsedFunctionUnit(fn, headerLine, string.Empty);

        bool seenBodyStatement = false;
        int dataOrCallListDepth = 0;

        for (int i = 0; i < preprocessed.Length; i++)
        {
            PreprocessedLine line = preprocessed[i];
            ReadOnlySpan<char> trimmed = TrimLeadingSpaces(line.Text.AsSpan());
            if (trimmed.IsEmpty)
            {
                continue;
            }

            int leadSkip = line.Text.Length - trimmed.Length;
            if (trimmed[0] == '#')
            {
                if (seenBodyStatement)
                {
                    string dirText = trimmed.ToString();
                    diagnostics.ReportError(
                        "ERA1502",
                        $"Directive '{dirText}' must appear at the top of the code block before executable statements.",
                        line.CreateSpan(leadSkip, trimmed.Length),
                        virtualPath,
                        line.RawLineText);
                    continue;
                }

                ParseFunctionDirectiveLine(unit, line, trimmed, leadSkip, symbols, lexer, exprParser, erhCompiler, constantFolder, diagnostics);
                continue;
            }

            seenBodyStatement = true;
            unit.BodyLines.Add(line);

            if (trimmed[0] == '$')
            {
                ReadOnlySpan<char> labelSpan = trimmed[1..].Trim();
                if (labelSpan.IsEmpty)
                {
                    diagnostics.ReportError("ERA1600", "Empty '$' goto label name.", line.CreateSpan(leadSkip, 1), virtualPath, line.RawLineText);
                    continue;
                }

                int endId = 0;
                while (endId < labelSpan.Length
                    && !char.IsWhiteSpace(labelSpan[endId])
                    && !IsCommentStartAt(labelSpan, endId, _options.EnableSpecialCommentPrefixes, isDebugMode))
                {
                    endId++;
                }

                string labelName = labelSpan[..endId].ToString();
                SourceSpan lblSpan = line.CreateSpan(leadSkip, trimmed.Length);
                if (dataOrCallListDepth > 0)
                {
                    diagnostics.ReportError("ERA1603", $"Goto label '${labelName}' cannot be declared inside PRINTDATA/STRDATA/TRYCALLLIST blocks.", lblSpan, virtualPath, line.RawLineText);
                }
                else if (!fn.DollarLabels.TryAdd(labelName, -1))
                {
                    diagnostics.ReportError("ERA1602", $"Duplicate goto label '${labelName}' in side console block.", lblSpan, virtualPath, line.RawLineText);
                }
                else
                {
                    fn.DollarLabelSpans[labelName] = lblSpan;
                }

                continue;
            }

            ReadFirstKeyword(trimmed, out ReadOnlySpan<char> kw, out ReadOnlySpan<char> tail);
            StringComparison cmp = _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (kw.Equals("PRINTDATA", cmp) || kw.Equals("PRINTDATAL", cmp) || kw.Equals("PRINTDATAW", cmp) ||
                kw.Equals("PRINTDATAK", cmp) || kw.Equals("PRINTDATAKL", cmp) || kw.Equals("PRINTDATAKW", cmp) ||
                kw.Equals("PRINTDATAD", cmp) || kw.Equals("PRINTDATADL", cmp) || kw.Equals("PRINTDATADW", cmp) ||
                kw.Equals("STRDATA", cmp) || kw.Equals("TRYCALLLIST", cmp) || kw.Equals("TRYJUMPLIST", cmp) || kw.Equals("TRYGOTOLIST", cmp))
            {
                dataOrCallListDepth++;
            }
            else if (kw.Equals("ENDDATA", cmp) || kw.Equals("ENDLIST", cmp))
            {
                if (dataOrCallListDepth > 0) dataOrCallListDepth--;
            }
            else if (_options.UseScopedVariableInstruction && (kw.Equals("VARI", cmp) || kw.Equals("VARS", cmp)))
            {
                PreRegisterScopedVariable(
                    fn,
                    isString: kw.Equals("VARS", cmp),
                    tail,
                    line,
                    leadSkip,
                    symbols,
                    lexer,
                    exprParser,
                    constantFolder,
                    diagnostics,
                    isDebugMode);
            }
        }

        // Force all block-local #DIM/#DIMS variables into frame-dynamic storage so they never pollute VariableStore.
        foreach (string key in fn.PrivateVariables.Keys.ToArray())
        {
            ResolvedVariable priv = fn.PrivateVariables[key];
            if (priv.Scope == VariableScopeKind.FunctionStatic)
            {
                fn.PrivateVariables[key] = new ResolvedVariable
                {
                    Name = priv.Name,
                    SlotId = -1,
                    ValueKind = priv.ValueKind,
                    Scope = VariableScopeKind.FunctionDynamic,
                    ArrayRank = priv.ArrayRank,
                    Dimensions = priv.Dimensions,
                    IsConst = priv.IsConst,
                    IsReadOnly = priv.IsReadOnly,
                    OwnerFunctionName = priv.OwnerFunctionName,
                    DefaultIntValues = priv.DefaultIntValues,
                    DefaultStrValues = priv.DefaultStrValues,
                    RuntimeInitExprs = priv.RuntimeInitExprs,
                    DeferredRuntimeInits = priv.DeferredRuntimeInits,
                };
            }
        }

        // Provision frame-dynamic LOCAL / LOCALS / ARG / ARGS (and LOCALF / ARGF if enabled) so scripts like
        // "FOR LOCAL, 0, CHARANUM ... NEXT" work out-of-the-box without polluting static variable slots.
        FunctionStaticDefaultSizes defaults = (owner?.Package.Module ?? targetModule).DefaultFunctionStaticSizes;
        ProvisionTransientLocalArray(fn, "LOCAL", VariableValueKind.Int, fn.ExplicitLocalSize > 0 ? fn.ExplicitLocalSize : Math.Max(100, Math.Min(1000, defaults.Local)));
        ProvisionTransientLocalArray(fn, "LOCALS", VariableValueKind.Str, fn.ExplicitLocalsSize > 0 ? fn.ExplicitLocalsSize : Math.Max(100, Math.Min(1000, defaults.Locals)));
        ProvisionTransientLocalArray(fn, "ARG", VariableValueKind.Int, Math.Max(16, Math.Min(100, defaults.Arg)));
        ProvisionTransientLocalArray(fn, "ARGS", VariableValueKind.Str, Math.Max(16, Math.Min(100, defaults.Args)));
        if (_options.SkiaRealNumericProfile)
        {
            ProvisionTransientLocalArray(fn, "LOCALF", VariableValueKind.Real, fn.ExplicitLocalfSize > 0 ? fn.ExplicitLocalfSize : Math.Max(100, Math.Min(1000, defaults.Localf)));
            ProvisionTransientLocalArray(fn, "ARGF", VariableValueKind.Real, Math.Max(16, Math.Min(100, defaults.Argf)));
        }

        if (diagnostics.HasErrors)
        {
            return null;
        }

        FunctionDescriptor descriptor = CompileFunctionUnit(
            unit,
            skipBody: false,
            isDebugMode: isDebugMode,
            moduleBuilder,
            symbols,
            lexer,
            exprParser,
            diagnostics,
            missingFuncWarnedFiles: null,
            deferredMissingFuncWarnings: null);

        if (diagnostics.HasErrors)
        {
            return null;
        }

        return new TransientCodeOverlay(
            descriptor,
            new CodeSegment(
            owner,
            Instructions: moduleBuilder.ToInstructionArray(),
            IntConstants: moduleBuilder.ToIntConstantArray(),
            StringConstants: moduleBuilder.ToStringConstantArray(),
            DenseIntJumpTables: moduleBuilder.ToDenseIntJumpTableArray(),
            SparseIntJumpTables: moduleBuilder.ToSparseIntJumpTableArray(),
            StringJumpTables: moduleBuilder.ToStringJumpTableArray(),
            SourceMap: moduleBuilder.SourceMap.Build()));
    }

    private static void ProvisionTransientLocalArray(
        UserFunctionSymbol fn,
        string name,
        VariableValueKind kind,
        int size)
    {
        if (fn.PrivateVariables.ContainsKey(name))
        {
            return;
        }

        var rv = new ResolvedVariable
        {
            SlotId = -1,
            Name = name,
            ValueKind = kind,
            Scope = VariableScopeKind.FunctionDynamic,
            ArrayRank = 1,
            Dimensions = [Math.Max(1, size)],
        };

        fn.PrivateVariables[name] = rv;
        switch (name)
        {
            case "LOCAL": fn.LocalArray = rv; break;
            case "LOCALS": fn.LocalsArray = rv; break;
            case "LOCALF": fn.LocalfArray = rv; break;
            case "ARG": fn.ArgArray = rv; break;
            case "ARGS": fn.ArgsArray = rv; break;
            case "ARGF": fn.ArgfArray = rv; break;
        }
    }
}
