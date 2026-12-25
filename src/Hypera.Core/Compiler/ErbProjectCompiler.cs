using System.Buffers;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;

namespace Hypera.Compiler;

/// <summary>
/// Full result of compiling an ERH/ERB project, including the immutable <see cref="BytecodeModule"/>,
/// resolved <see cref="SymbolTable"/>, and any warnings/errors collected during compilation.
/// </summary>
public sealed record CompilationResult(
    BytecodeModule Module,
    SymbolTable Symbols,
    ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>
    /// Seeds compile-time <c>#DIM</c>/<c>#DIMS</c> default initializers into <paramref name="store"/>.
    /// </summary>
    public void ApplyStaticInitializers(VariableStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        foreach (VariableSlotDescriptor desc in Module.StaticVariables)
        {
            if (desc.IsCharaData || desc.SlotId < 0)
            {
                continue;
            }

            if (desc.ValueKind is VariableValueKind.Int or VariableValueKind.Real
                && !desc.DefaultIntValues.IsDefaultOrEmpty)
            {
                VariableSlotStorage slot = store.GetSlotOrThrow(desc.SlotId);
                slot.ApplyInitialIntValues([.. desc.DefaultIntValues]);
            }
            else if (desc.ValueKind == VariableValueKind.Str
                && !desc.DefaultStrValues.IsDefaultOrEmpty)
            {
                VariableSlotStorage slot = store.GetSlotOrThrow(desc.SlotId);
                slot.ApplyInitialStrValues([.. desc.DefaultStrValues]);
            }
        }
    }
}

/// <summary>
/// Complete multi-pass ERH/ERB static compiler frontend, variable slot binder, and flat 16-byte register bytecode emitter.
/// Compiles all 304 Emuera / EM+EE / Emuera.NET instructions into an AOT/JIT-ready <see cref="BytecodeModule"/>.
/// </summary>
public sealed partial class ErbProjectCompiler
{
    private readonly CompilerOptions _options;
    private readonly CompilerExternalContext? _externalOverride;
    private readonly ConfigLoadResult? _configOverride;
    private readonly GameData? _gameDataOverride;

    public ErbProjectCompiler(
        CompilerOptions? options = null,
        CompilerExternalContext? external = null,
        ConfigLoadResult? config = null,
        GameData? gameData = null)
    {
        _options = options ?? CompilerOptions.Default;
        _externalOverride = external;
        _configOverride = config;
        _gameDataOverride = gameData;
    }

    public BytecodeReadOptions BytecodeLimits
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(BytecodeLimits));
    } = BytecodeReadOptions.Default;

    /// <summary>Instructions of plugins that the game may use without declaring them.</summary>
    public ImmutableArray<PluginInstruction> ProvidedInstructions { get; init; }

    /// <summary>
    /// Compiles an entire Emuera game directory or VFS into a <see cref="BytecodeModule"/>.
    /// Throws <see cref="EmueraCompileException"/> if any syntax, binding, or type errors exist.
    /// </summary>
    public static BytecodeModule Compile(
        IVirtualFileSystem vfs,
        CompilerOptions? options = null,
        CompilerExternalContext? external = null) =>
        Compile(vfs, options, external, bytecodeLimits: null);

    public static BytecodeModule Compile(
        IVirtualFileSystem vfs,
        CompilerOptions? options,
        CompilerExternalContext? external,
        BytecodeReadOptions? bytecodeLimits)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ConfigLoadResult? loadedConfig = options is null ? ConfigLoader.Default.Load(vfs) : null;
        CompilerOptions resolvedOptions = options ?? loadedConfig!.CompilerOptions;
        GameData? loadedGameData = external is null ? CsvGameDataLoader.Default.Load(vfs, resolvedOptions) : null;
        CompilerExternalContext resolvedExternal = external
            ?? CompilerExternalContext.FromGameData(loadedGameData!, resolvedOptions.IgnoreCase);

        var compiler = new ErbProjectCompiler(resolvedOptions, resolvedExternal, loadedConfig, loadedGameData)
        {
            BytecodeLimits = bytecodeLimits ?? BytecodeReadOptions.Default,
        };
        return compiler.CompileProject(vfs, throwOnError: true).Module;
    }

    /// <summary>Only tests set this, to run their games from the <c>.heb</c> file instead of from the compiler's memory.</summary>
    internal static AsyncLocal<Func<CompilationResult, CompilerExternalContext, CompilationResult>?> ThroughFile { get; } = new();

    /// <summary>
    /// Runs the 4-pass static compilation pipeline on <paramref name="vfs"/>.
    /// </summary>
    public CompilationResult CompileProject(IVirtualFileSystem vfs, bool throwOnError = true)
    {
        ArgumentNullException.ThrowIfNull(vfs);

        var diagnostics = new DiagnosticBag();
        GameData? loadedGameData = _gameDataOverride;
        CompilerExternalContext external;
        if (_externalOverride is not null)
        {
            external = _externalOverride;
        }
        else
        {
            loadedGameData ??= CsvGameDataLoader.Default.Load(vfs, _options);
            external = CompilerExternalContext.FromGameData(loadedGameData, _options.IgnoreCase);
        }

        if (external.IsPluginUnit)
        {
            external = external.WithoutGameData();
            loadedGameData = null;
        }

        ConfigLoadResult config = _configOverride ?? ConfigLoader.Default.Load(vfs);
        GameBaseData gameBase = loadedGameData?.GameBase
            ?? (!external.IsPluginUnit && vfs.FileExists("csv/GameBase.csv")
                ? CsvGameDataLoader.ParseGameBase(vfs.ReadAllText("csv/GameBase.csv"))
                : GameBaseData.Default);

        var symbols = new SymbolTable(_options, external);
        var preprocessor = new ErbPreprocessor(_options, external.IsDebugMode, external.RenameDictionary);
        var lexer = new ErbLexer(_options, external.IsDebugMode, symbols.TryGetMacroTokens);
        var exprParser = new ExpressionParser(symbols);
        var constantFolder = new CompileTimeConstantFolder(
            symbols,
            config,
            gameBase,
            lexer,
            exprParser,
            lazyGameDataProvider: loadedGameData is null && !external.IsPluginUnit
                ? () => CsvGameDataLoader.Default.Load(vfs, _options)
                : null,
            preloadedGameData: loadedGameData);
        var erhCompiler = new ErhCompiler(symbols, lexer, exprParser, constantFolder) { BytecodeLimits = BytecodeLimits };
        var moduleBuilder = new ModuleEmitBuilder(symbols);

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------------------------------------------------------------------
        // Phase 1: Discover & Compile .ERH Headers
        // ---------------------------------------------------------------------
        List<string> erhPaths = DiscoverErhFiles(vfs, preprocessor, seenFiles);
        var erhPreprocessed = new List<ImmutableArray<PreprocessedLine>>(erhPaths.Count);
        foreach (string erhPath in erhPaths)
        {
            int fileId = moduleBuilder.SourceMap.GetOrAddFile(erhPath);
            string text = vfs.ReadAllText(erhPath);
            ImmutableArray<PreprocessedLine> lines = preprocessor.PreprocessFile(
                fileId,
                erhPath,
                text,
                diagnostics,
                symbols.IsMacroDefined,
                isErhFile: true);
            erhPreprocessed.Add(lines);
        }

        foreach (ImmutableArray<PreprocessedLine> lines in erhPreprocessed)
        {
            erhCompiler.ProcessHeaderLines(lines, diagnostics);
        }

        symbols.SortExtensions();
        erhCompiler.FinalizeGlobalDimDeclarations(diagnostics);
        if (_options.CompatiErrorLine && diagnostics.HasErrors)
        {
            diagnostics.DowngradeErrorsFrom(0);
        }

        // ---------------------------------------------------------------------
        // Phase 2: Discover .ERB Files & Scan Function Headers, Directives, Labels
        // ---------------------------------------------------------------------
        List<string> erbPaths = DiscoverErbFiles(vfs, preprocessor, seenFiles);
        var parsedUnits = new List<ParsedFunctionUnit>();

        foreach (string erbPath in erbPaths)
        {
            int fileId = moduleBuilder.SourceMap.GetOrAddFile(erbPath);
            string text = vfs.ReadAllText(erbPath);
            int preDiagCount = diagnostics.Count;
            int preErrCount = diagnostics.ErrorCount;
            ImmutableArray<PreprocessedLine> lines = preprocessor.PreprocessFile(
                fileId,
                erbPath,
                text,
                diagnostics,
                symbols.IsMacroDefined,
                isErhFile: false);
            if (_options.CompatiErrorLine && diagnostics.ErrorCount > preErrCount)
            {
                diagnostics.DowngradeErrorsFrom(preDiagCount);
            }

            ScanErbFileFunctions(erbPath, lines, symbols, lexer, exprParser, erhCompiler, constantFolder, diagnostics, external.IsDebugMode, parsedUnits);
        }

        erhCompiler.FinalizeGlobalDimDeclarations(diagnostics);
        symbols.ValidateExtensionNames(diagnostics);
        symbols.DeclareProvidedInstructions(NamedByTheGame(ProvidedInstructions, parsedUnits, symbols));
        if (_options.CompatiErrorLine && diagnostics.HasErrors)
        {
            diagnostics.DowngradeErrorsFrom(0);
        }

        // ---------------------------------------------------------------------
        // Phase 3: Bind Function-Static Slots & Parse @Function Parameter Lists
        // ---------------------------------------------------------------------
        symbols.BindFunctionStaticVariables();

        foreach (ParsedFunctionUnit unit in parsedUnits)
        {
            int paramDiagCount = diagnostics.Count;
            int paramErrCount = diagnostics.ErrorCount;
            ParseFunctionParameters(unit, symbols, lexer, exprParser, constantFolder, diagnostics);
            if (_options.CompatiErrorLine && diagnostics.ErrorCount > paramErrCount)
            {
                string? firstErr = diagnostics.DowngradeErrorsFrom(paramDiagCount);
                if (!string.IsNullOrEmpty(firstErr))
                {
                    unit.EntryErrorTrapMessage ??= firstErr;
                }
            }
        }

        // ---------------------------------------------------------------------
        // Phase 4: Reachability Analysis & Flat Register Bytecode Emission
        // ---------------------------------------------------------------------
        // A body compiled on the side: it tells what the body calls and whether it compiles, and leaves no trace.
        (bool Compiles, HashSet<int> Targets) Try(ParsedFunctionUnit unit)
        {
            var scratch = new ModuleEmitBuilder(symbols);
            var found = new DiagnosticBag();
            int restartPc = unit.Symbol.RestartBodyPc;
            symbols.IsSideCompile = true;
            try
            {
                CompileFunctionUnit(unit, skipBody: false, external.IsDebugMode, scratch, symbols, lexer, exprParser, found, null, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return (false, []);
            }
            finally
            {
                unit.Symbol.RestartBodyPc = restartPc;
                symbols.IsSideCompile = false;
            }

            HashSet<int> targets = [.. scratch.ToInstructionArray()
                .Where(static i => i.Op is OpCode.Call or OpCode.TryCall or OpCode.JumpFunc or OpCode.TryJumpFunc)
                .Select(static i => (int)i.Immediate)];
            return (!found.HasErrors && unit.EntryErrorTrapMessage is null, targets);
        }

        Reachability? reachable = ComputeReachableFunctions(parsedUnits, symbols, Try);

        var descriptorsById = new FunctionDescriptor[symbols.AllFunctions.Count];
        var missingFuncWarnedFiles = _options.FunctionNotFoundWarning == DisplayWarningFlag.ONCE
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        var deferredMissingFuncWarnings = _options.FunctionNotFoundWarning == DisplayWarningFlag.LATER
            ? new List<Diagnostic>()
            : null;
        var uncalledWarnedFiles = _options.FunctionNotCalledWarning == DisplayWarningFlag.ONCE
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        var deferredUncalledWarnings = _options.FunctionNotCalledWarning == DisplayWarningFlag.LATER
            ? new List<Diagnostic>()
            : null;
        var reportedUncalledFunctions = _options.FunctionNotCalledWarning != DisplayWarningFlag.IGNORE
            ? new HashSet<UserFunctionSymbol>()
            : null;

        foreach (ParsedFunctionUnit unit in parsedUnits)
        {
            UserFunctionSymbol fn = unit.Symbol;
            bool isUncalled = reachable is not null && !reachable.Called.Contains(fn);
            bool skipBody = false;
            if (isUncalled)
            {
                bool named = reachable!.Named.Contains(fn);
                skipBody = _options.IgnoreUncalledFunction && !(named && Try(unit).Compiles);
                isUncalled = skipBody || !named;
            }

            if (isUncalled
                && !fn.IsEvent
                && !fn.IsSystem
                && reportedUncalledFunctions is not null
                && reportedUncalledFunctions.Add(fn))
            {
                string fileKey = fn.FilePath ?? string.Empty;
                var uncalledDiag = new Diagnostic(
                    "ERA1707",
                    DiagnosticSeverity.Warning,
                    $"Function '@{fn.Name}' is never called.",
                    fn.HeaderSpan,
                    fn.FilePath,
                    null,
                    [fn.Name]);

                switch (_options.FunctionNotCalledWarning)
                {
                    case DisplayWarningFlag.ONCE:
                        if (uncalledWarnedFiles!.Add(fileKey))
                        {
                            diagnostics.Add(uncalledDiag);
                        }
                        break;

                    case DisplayWarningFlag.LATER:
                        deferredUncalledWarnings!.Add(uncalledDiag);
                        break;

                    case DisplayWarningFlag.DISPLAY:
                        diagnostics.Add(uncalledDiag);
                        break;
                }
            }

            descriptorsById[fn.FunctionId] = CompileFunctionUnit(
                unit,
                skipBody,
                external.IsDebugMode,
                moduleBuilder,
                symbols,
                lexer,
                exprParser,
                diagnostics,
                missingFuncWarnedFiles,
                deferredMissingFuncWarnings);
        }

        if (deferredMissingFuncWarnings is not null)
        {
            foreach (Diagnostic w in deferredMissingFuncWarnings)
            {
                diagnostics.Add(w);
            }
        }

        if (deferredUncalledWarnings is not null)
        {
            foreach (Diagnostic w in deferredUncalledWarnings)
            {
                diagnostics.Add(w);
            }
        }

        if (_options.CompatiErrorLine && diagnostics.HasErrors)
        {
            diagnostics.DowngradeErrorsFrom(0);
        }

        ReportWhatNoFileHolds(parsedUnits, descriptorsById, symbols, BytecodeLimits, diagnostics);

        if (_options.DisplayWarningLevel >= 3)
        {
            diagnostics.RemoveWarnings();
        }

        if (throwOnError)
        {
            diagnostics.ThrowIfErrors();
        }

        ImmutableArray<Instruction> instructions = moduleBuilder.ToInstructionArray();
        ImmutableArray<long> intConsts = moduleBuilder.ToIntConstantArray();
        ImmutableArray<string> strConsts = moduleBuilder.ToStringConstantArray();
        ImmutableArray<DenseIntJumpTable> denseJumpTables = moduleBuilder.ToDenseIntJumpTableArray();
        ImmutableArray<SparseIntJumpTable> sparseJumpTables = moduleBuilder.ToSparseIntJumpTableArray();
        ImmutableArray<StringJumpTable> strJumpTables = moduleBuilder.ToStringJumpTableArray();
        ImmutableArray<FunctionDescriptor> functions = [.. descriptorsById];
        ImmutableArray<EventFunctionGroup> eventGroups = symbols.BuildEventGroups();
        ImmutableArray<VariableSlotDescriptor> staticVars = [.. symbols.StaticVariables.Select(static v => v.ToDescriptor())];
        ImmutableArray<string> definedMacros = [.. symbols.Macros.Keys];
        ImmutableArray<string> definedMacroBodies = [.. symbols.Macros.Values.Select(static m => m.Body)];

        BytecodeModule module = BytecodePostLinkOptimizer.BuildOptimizedModule(
            _options,
            external,
            symbols,
            diagnostics,
            instructions,
            intConsts,
            strConsts,
            functions,
            eventGroups,
            staticVars,
            definedMacros,
            moduleBuilder.SourceMap.Build(),
            denseJumpTables,
            sparseJumpTables,
            strJumpTables,
            [.. symbols.Extensions.Select(d => new ExtensionImport(d.Signature, moduleBuilder.UsedExtensions.Contains(d.Index), d.IsForm))],
            definedMacroBodies: definedMacroBodies);

        var result = new CompilationResult(module, symbols, diagnostics.ToImmutableArray());
        return ThroughFile.Value is { } throughFile ? throughFile(result, external) : result;
    }

    /// <summary>
    /// Leaves out what the game's text does not contain, so that a plugin the game has nothing to do with does not
    /// change its bytecode, on which its save states depend.
    /// </summary>
    private static ImmutableArray<PluginInstruction> NamedByTheGame(
        ImmutableArray<PluginInstruction> provided, List<ParsedFunctionUnit> units, SymbolTable symbols)
    {
        if (provided.IsDefaultOrEmpty)
        {
            return [];
        }

        SearchValues<string> names = SearchValues.Create([.. provided.Select(static p => p.Signature.Name)], StringComparison.OrdinalIgnoreCase);
        var named = new HashSet<PluginInstruction>();
        foreach (string text in units
            .SelectMany(static u => u.BodyLines.Select(static l => l.Text).Prepend(u.RawArgsTail))
            .Concat(symbols.Macros.Values.Select(static m => m.Body)))
        {
            ReadOnlySpan<char> span = text.AsSpan().TrimStart();
            if (span.IsEmpty || span[0] == ';' || !span.ContainsAny(names))
            {
                continue;
            }

            foreach (PluginInstruction p in provided)
            {
                if (!named.Contains(p) && ContainsIdentifier(span, p.Signature.Name))
                {
                    named.Add(p);
                }
            }
        }

        return [.. provided.Where(named.Contains)];
    }

    private static bool ContainsIdentifier(ReadOnlySpan<char> text, string identifier)
    {
        ReadOnlySpan<char> needle = identifier.AsSpan();
        int offset = 0;
        while (offset <= text.Length - needle.Length)
        {
            int idx = text[offset..].IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            int start = offset + idx;
            int end = start + needle.Length;
            bool leftOk = start == 0 || !IsIdentifierChar(text[start - 1]);
            bool rightOk = end == text.Length || !IsIdentifierChar(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            offset = start + 1;
        }

        return false;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private sealed class ParsedFunctionUnit(
        UserFunctionSymbol symbol,
        PreprocessedLine headerLine,
        string rawArgsTail)
    {
        public UserFunctionSymbol Symbol { get; } = symbol;
        public PreprocessedLine HeaderLine { get; } = headerLine;
        public string RawArgsTail { get; } = rawArgsTail;
        public List<PreprocessedLine> BodyLines { get; } = [];
        public string? EntryErrorTrapMessage { get; set; }
    }
}
