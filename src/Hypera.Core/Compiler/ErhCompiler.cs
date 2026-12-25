using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Compiles <c>.ERH</c> header files (<c>#DEFINE</c>, <c>#DIM</c>, <c>#DIMS</c>, <c>#FUNCTION</c>, <c>#FUNCTIONS</c>)
/// and function-scoped <c>#DIM</c>/<c>#DIMS</c> declarations into <see cref="SymbolTable"/>,
/// supporting multi-pass constant dimension sizing and initializers.
/// </summary>
public sealed partial class ErhCompiler
{
    public const int MaxTotalVariableElements = 1_000_000;

    private readonly SymbolTable _symbols;
    private readonly ErbLexer _lexer;
    private long _macroTextLength;
    private readonly ExpressionParser _expressionParser;
    private readonly CompileTimeConstantFolder _constantFolder;

    private readonly List<PendingDimDeclaration> _pendingGlobalDims = [];

    public ErhCompiler(
        SymbolTable symbols,
        ErbLexer lexer,
        ExpressionParser expressionParser,
        CompileTimeConstantFolder? constantFolder = null)
    {
        _symbols = symbols;
        _lexer = lexer;
        _expressionParser = expressionParser;
        _constantFolder = constantFolder ?? new CompileTimeConstantFolder(symbols, lexer: lexer, expressionParser: expressionParser);
    }

    internal BytecodeReadOptions BytecodeLimits { get; init; } = BytecodeReadOptions.Default;

    public void ProcessHeaderLines(ImmutableArray<PreprocessedLine> lines, DiagnosticBag diagnostics)
    {
        StringComparison cmp = (_symbols.Options.IgnoreCase && !_symbols.Options.CompatiFunctionNoIgnoreCase)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (PreprocessedLine line in lines)
        {
            int pos = 0;
            _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);
            if (pos >= line.Text.Length)
            {
                continue;
            }

            if (line.Text[pos] != '#')
            {
                diagnostics.ReportError(
                    "ERA1501",
                    "Every active line in an .ERH header file must begin with '#'.",
                    line.CreateSpan(pos, 1),
                    line.FilePath,
                    line.RawLineText,
                    [],
                    "diag.erh.ERA1501");
                continue;
            }

            pos++; // skip '#'
            string directive = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
            if (string.IsNullOrEmpty(directive))
            {
                diagnostics.ReportError(
                    "ERA1502",
                    "Missing directive name after '#' in .ERH file.",
                    line.CreateSpan(pos - 1, 1),
                    line.FilePath,
                    line.RawLineText,
                    [],
                    "diag.erh.ERA1502");
                continue;
            }

            _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);

            if (directive.Equals("DEFINE", cmp))
            {
                ParseSharpDefine(line, pos, diagnostics);
            }
            else if (directive.Equals("DIM", cmp)
                || directive.Equals("DIMS", cmp)
                || (_symbols.Options.SkiaRealNumericProfile && directive.Equals("DIMF", cmp)))
            {
                VariableValueKind dimKind = directive.Equals("DIMS", cmp)
                    ? VariableValueKind.Str
                    : directive.Equals("DIMF", cmp)
                        ? VariableValueKind.Real
                        : VariableValueKind.Int;
                ImmutableArray<ErbToken> rawTokens = _lexer.TokenizeSlice(
                    line.Text,
                    ref pos,
                    line.FileId,
                    line.FilePath,
                    line.LineNo,
                    line.StartColumn,
                    diagnostics,
                    LexModeFlags.AllowAssignment | LexModeFlags.DisableMacroExpansion,
                    stopChar: '\0');
                _pendingGlobalDims.Add(new PendingDimDeclaration(dimKind, rawTokens, line));
            }
            else if (directive.Equals("FUNCTION", cmp)
                || directive.Equals("FUNCTIONS", cmp)
                || (_symbols.Options.SkiaRealNumericProfile && directive.Equals("FUNCTIONF", cmp)))
            {
                VariableValueKind retKind = directive.Equals("FUNCTIONS", cmp)
                    ? VariableValueKind.Str
                    : directive.Equals("FUNCTIONF", cmp)
                        ? VariableValueKind.Real
                        : VariableValueKind.Int;
                ParseSharpFunctionRef(line, pos, retKind, diagnostics);
            }
            else if (directive.Equals("HPR_INSTR", cmp)
                || directive.Equals("HPR_FUNC", cmp)
                || directive.Equals("HPR_FUNCS", cmp))
            {
                ExtensionValueKind returnKind = directive.Equals("HPR_FUNC", cmp)
                    ? ExtensionValueKind.Int
                    : directive.Equals("HPR_FUNCS", cmp)
                        ? ExtensionValueKind.Str
                        : ExtensionValueKind.None;
                ParseExtensionDeclaration(line, pos, directive, returnKind, diagnostics);
            }
            else
            {
                diagnostics.ReportError(
                    "ERA1503",
                    $"Unrecognized .ERH header directive '#{directive}'.",
                    line.CreateSpan(0, directive.Length + 1),
                    line.FilePath,
                    line.RawLineText,
                    [directive],
                    "diag.erh.ERA1503");
            }
        }
    }

    /// <summary>
    /// Resolves all queued global <c>#DIM</c>/<c>#DIMS</c> declarations in multi-pass order
    /// so forward references between <c>#DIM CONST</c> constants succeed cleanly.
    /// </summary>
    public void FinalizeGlobalDimDeclarations(DiagnosticBag diagnostics)
    {
        if (_pendingGlobalDims.Count == 0)
        {
            return;
        }

        var remaining = new Queue<PendingDimDeclaration>(InResolvableOrder(_pendingGlobalDims));
        _pendingGlobalDims.Clear();

        // What each waiting declaration named that was not declared then. Until one of those appears, trying it
        // again would read the whole line again only to fail the same way.
        var waiting = new Dictionary<PendingDimDeclaration, List<string>>(ReferenceEqualityComparer.Instance);

        while (remaining.Count > 0)
        {
            int passCount = remaining.Count;
            bool madeProgress = false;

            for (int i = 0; i < passCount; i++)
            {
                PendingDimDeclaration item = remaining.Dequeue();
                if (waiting.TryGetValue(item, out List<string>? missing) && !missing.Exists(IsDeclared))
                {
                    remaining.Enqueue(item);
                    continue;
                }

                var probeDiag = new DiagnosticBag();
                ImmutableArray<ErbToken> expanded = ExpandTokensNow(item.UnexpandedTokens, item.Line, probeDiag);

                if (probeDiag.HasErrors)
                {
                    foreach (Diagnostic d in probeDiag.ToImmutableArray()) diagnostics.Add(d);
                    continue;
                }

                ResolvedVariable? resolved = TryParseDimTokens(
                    expanded,
                    item.ValueKind,
                    isPrivate: false,
                    ownerFunction: null,
                    item.Line,
                    probeDiag);

                if (resolved is not null && !probeDiag.HasErrors)
                {
                    _symbols.TryAddGlobalUserVariable(resolved, item.Line.CreateSpan(0, item.Line.Text.Length), item.Line.FilePath, diagnostics);
                    madeProgress = true;
                }
                else if (IsUnresolvedIdentifierError(probeDiag))
                {
                    // Defer for a later pass in case a later #DIM CONST defines the referenced constant!
                    if (!expanded.Any(static token => token.Kind is ErbTokenKind.StringLiteral or ErbTokenKind.FormStringLiteral or ErbTokenKind.InlineYenAtForm))
                    {
                        waiting[item] = [.. expanded
                            .Where(token => token.Kind == ErbTokenKind.Identifier && token.Text is { } text && !IsDeclared(text))
                            .Select(static token => token.Text!)
                            .Distinct()];
                    }

                    remaining.Enqueue(item);
                }
                else
                {
                    foreach (Diagnostic d in probeDiag.ToImmutableArray()) diagnostics.Add(d);
                    if (resolved is not null)
                    {
                        _symbols.TryAddGlobalUserVariable(resolved, item.Line.CreateSpan(0, item.Line.Text.Length), item.Line.FilePath, diagnostics);
                    }

                    madeProgress = true;
                }
            }

            if (!madeProgress)
            {
                // Remaining declarations reference genuinely undefined identifiers or form a cycle; emit all diagnostics
                // and still register placeholder symbols when a typed declaration could be parsed to suppress cascades.
                while (remaining.Count > 0)
                {
                    PendingDimDeclaration stuck = remaining.Dequeue();
                    ImmutableArray<ErbToken> expanded = ExpandTokensNow(stuck.UnexpandedTokens, stuck.Line, diagnostics);
                    ResolvedVariable? fallback = TryParseDimTokens(expanded, stuck.ValueKind, isPrivate: false, ownerFunction: null, stuck.Line, diagnostics);
                    if (fallback is not null)
                    {
                        _symbols.TryAddGlobalUserVariable(fallback, stuck.Line.CreateSpan(0, stuck.Line.Text.Length), stuck.Line.FilePath, diagnostics);
                    }
                }

                break;
            }
        }
    }

    /// <summary>
    /// The passes below retry every declaration that is still waiting, so a long chain of constants that each
    /// use a later one would take quadratic time. For such a chain the order in which the passes would succeed is
    /// computed ahead; anything shorter keeps its order, which decides the variable slots.
    /// </summary>
    private IEnumerable<PendingDimDeclaration> InResolvableOrder(List<PendingDimDeclaration> items)
    {
        var byName = new Dictionary<string, int>(
            _symbols.Options.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var names = new int[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            names[i] = -1;
            ImmutableArray<ErbToken> tokens = items[i].UnexpandedTokens;
            for (int t = 0; t < tokens.Length; t++)
            {
                if (tokens[t] is { Kind: ErbTokenKind.Identifier, Text: { } text } && !IsDimKeyword(text))
                {
                    byName.TryAdd(text, i);
                    names[i] = t;
                    break;
                }
            }
        }

        IEnumerable<int> Uses(int item)
        {
            ImmutableArray<ErbToken> tokens = items[item].UnexpandedTokens;
            for (int t = names[item] + 1; t < tokens.Length; t++)
            {
                if (tokens[t] is { Kind: ErbTokenKind.Identifier, Text: { } text }
                    && byName.TryGetValue(text, out int used)
                    && used != item)
                {
                    yield return used;
                }
            }
        }

        // pass[i]: 0 not visited, -1 being visited, otherwise the pass that would declare it.
        var pass = new int[items.Count];
        var path = new Stack<(int Item, IEnumerator<int> Uses, int Pass)>();
        int last = 0;
        for (int root = 0; root < items.Count; root++)
        {
            if (pass[root] != 0)
            {
                continue;
            }

            pass[root] = -1;
            path.Push((root, Uses(root).GetEnumerator(), 1));
            while (path.Count > 0)
            {
                (int item, IEnumerator<int> uses, int needed) = path.Pop();
                if (!uses.MoveNext())
                {
                    pass[item] = needed;
                    last = Math.Max(last, needed);
                    if (path.Count > 0)
                    {
                        (int parent, IEnumerator<int> rest, int parentPass) = path.Pop();
                        path.Push((parent, rest, Math.Max(parentPass, needed + (item < parent ? 0 : 1))));
                    }

                    continue;
                }

                int used = uses.Current;
                if (pass[used] > 0)
                {
                    needed = Math.Max(needed, pass[used] + (used < item ? 0 : 1));
                }

                path.Push((item, uses, needed));
                if (pass[used] == 0)
                {
                    pass[used] = -1;
                    path.Push((used, Uses(used).GetEnumerator(), 1));
                }
            }
        }

        return last <= 64 ? items : items.Index().OrderBy(p => pass[p.Index]).Select(p => p.Item);
    }

    private bool IsDeclared(string name) => _symbols.TryResolveVariable(name, null, null, out _);

    private static bool IsDimKeyword(string text) =>
        text.ToUpperInvariant() is "CONST" or "REF" or "DYNAMIC" or "STATIC" or "GLOBAL" or "SAVEDATA" or "CHARADATA";

    public ResolvedVariable? ParsePrivateDimDeclaration(
        PreprocessedLine line,
        int afterDirectivePos,
        bool isString,
        UserFunctionSymbol ownerFunction,
        DiagnosticBag diagnostics) =>
        ParsePrivateDimDeclaration(
            line,
            afterDirectivePos,
            isString ? VariableValueKind.Str : VariableValueKind.Int,
            ownerFunction,
            diagnostics);

    public ResolvedVariable? ParsePrivateDimDeclaration(
        PreprocessedLine line,
        int afterDirectivePos,
        VariableValueKind valueKind,
        UserFunctionSymbol ownerFunction,
        DiagnosticBag diagnostics)
    {
        int pos = afterDirectivePos;
        ImmutableArray<ErbToken> tokens = _lexer.TokenizeSlice(
            line.Text,
            ref pos,
            line.FileId,
            line.FilePath,
            line.LineNo,
            line.StartColumn,
            diagnostics,
            LexModeFlags.AllowAssignment,
            stopChar: '\0');

        ResolvedVariable? resolved = TryParseDimTokens(tokens, valueKind, isPrivate: true, ownerFunction, line, diagnostics);
        if (resolved is null)
        {
            return null;
        }

        if (_symbols.ReportLocalVariableNameClash(resolved.Name, line.CreateSpan(0, line.Text.Length), line.FilePath, diagnostics))
        {
            return null;
        }

        bool engineName = _symbols.IsReservedKeyword(resolved.Name) || _symbols.IsFunctionLocalBuiltinName(resolved.Name);
        if (engineName || ownerFunction.PrivateVariables.ContainsKey(resolved.Name))
        {
            diagnostics.ReportError(
                "ERA1504",
                engineName
                    ? $"'{resolved.Name}' belongs to the engine. Give the variable in '@{ownerFunction.Name}' another name."
                    : $"'@{ownerFunction.Name}' declares the variable '{resolved.Name}' twice.",
                line.CreateSpan(0, line.Text.Length),
                line.FilePath,
                line.RawLineText,
                [resolved.Name, ownerFunction.Name],
                engineName ? "diag.erh.ERA1504.Engine" : "diag.erh.ERA1504");
            return null;
        }

        ownerFunction.PrivateVariables[resolved.Name] = resolved;
        return resolved;
    }

    private void ParseSharpDefine(PreprocessedLine line, int pos, DiagnosticBag diagnostics)
    {
        int idStart = pos;
        string macroName = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
        if (string.IsNullOrEmpty(macroName))
        {
            diagnostics.ReportError(
                "ERA1505",
                "Missing identifier name after '#DEFINE'.",
                line.CreateSpan(idStart, 1),
                line.FilePath,
                line.RawLineText,
                [],
                "diag.erh.ERA1505");
            return;
        }

        SourceSpan macroSpan = line.CreateSpan(idStart, pos - idStart);

        // Upstream rule (ErhLoader.cs line 184 & 258): parameterized #DEFINE FOO(x) (no space before '(') is forbidden!
        if (pos < line.Text.Length && line.Text[pos] == '(')
        {
            diagnostics.ReportError(
                "ERA1506",
                $"Function-like parameterized #DEFINE macro '{macroName}(...)' is not supported; declare a #FUNCTION / #FUNCTIONS method instead.",
                macroSpan,
                line.FilePath,
                line.RawLineText,
                [macroName],
                "diag.erh.ERA1506");
            return;
        }

        _lexer.SkipWhitespaceAndSpecialPrefixes(line.Text, ref pos);
        if (pos >= line.Text.Length)
        {
            // Empty macro (allowed in Emuera 1808a3+, e.g. #DEFINE ENABLE_FEATURE for [IF ENABLE_FEATURE])
            _symbols.TryAddMacro(new DefineMacroSymbol(macroName, [], macroSpan), line.FilePath, diagnostics);
            return;
        }

        // Tokenize macro body WITHOUT expanding nested macros yet (expansion happens recursively with guard at use site!)
        int bodyStart = pos;
        ImmutableArray<ErbToken> bodyTokens = _lexer.TokenizeSlice(
            line.Text,
            ref pos,
            line.FileId,
            line.FilePath,
            line.LineNo,
            line.StartColumn,
            diagnostics,
            LexModeFlags.AllowAssignment | LexModeFlags.DisableMacroExpansion,
            stopChar: '\0');

        // Ends at the last token: a trailing ";#;" comment would come alive in the run-time lexer, which is in debug mode.
        string body = bodyTokens.IsEmpty
            ? string.Empty
            : line.Text[bodyStart..Math.Min(line.Text.Length, bodyTokens[^1].Span.EndColumn - line.StartColumn + 1)];
        // A game file keeps this text for the code that is compiled while the game runs, and no reader accepts more.
        (int one, int all) = (BytecodeLimits.MaxMacroBodyLength, BytecodeLimits.MaxMacroTextLength);
        _macroTextLength += body.Length;
        if (body.Length > one || _macroTextLength > all)
        {
            diagnostics.ReportError(
                "ERA1131",
                $"The text of the macro '{macroName}' is too long: a published game holds {one} characters for one macro and {all} for all together.",
                macroSpan,
                line.FilePath,
                null,
                [macroName, one.ToString(CultureInfo.InvariantCulture), all.ToString(CultureInfo.InvariantCulture)]);
        }

        _symbols.TryAddMacro(new DefineMacroSymbol(macroName, bodyTokens, macroSpan, body), line.FilePath, diagnostics);
    }

    private void ParseSharpFunctionRef(PreprocessedLine line, int pos, VariableValueKind returnKind, DiagnosticBag diagnostics)
    {
        int idStart = pos;
        string name = ErbLexer.ReadIdentifierSlice(line.Text, ref pos);
        if (string.IsNullOrEmpty(name))
        {
            string kind = returnKind switch
            {
                VariableValueKind.Str => "FUNCTIONS",
                VariableValueKind.Real => "FUNCTIONF",
                _ => "FUNCTION",
            };
            diagnostics.ReportError(
                "ERA1507",
                $"Missing identifier after '#{kind}' in .ERH file.",
                line.CreateSpan(idStart, 1),
                line.FilePath,
                line.RawLineText,
                [kind],
                "diag.erh.ERA1507");
            return;
        }

        var span = line.CreateSpan(idStart, pos - idStart);
        _symbols.TryAddFunctionReference(
            new FunctionReferenceSymbol(name, returnKind, span),
            line.FilePath,
            diagnostics);
    }

    private ImmutableArray<ErbToken> ExpandTokensNow(
        ImmutableArray<ErbToken> unexpanded,
        PreprocessedLine line,
        DiagnosticBag diagnostics)
    {
        // Tokens still to read, the next one on top, so that the time stays linear in what the macros produce.
        var pending = new Stack<ErbToken>(unexpanded.Length);
        for (int i = unexpanded.Length - 1; i >= 0; i--)
        {
            pending.Push(unexpanded[i]);
        }

        var output = new List<ErbToken>(unexpanded.Length);
        int expansions = 0;
        _lexer.BeginLine();
        try
        {
            while (pending.TryPop(out ErbToken tok))
            {
                if (tok.Kind != ErbTokenKind.Identifier || string.IsNullOrEmpty(tok.Text)
                    || _symbols.TryGetMacroTokens(tok.Text) is not { } replacement)
                {
                    output.Add(tok);
                    continue;
                }

                if (++expansions > ErbLexer.MaxMacroExpansions)
                {
                    diagnostics.ReportError("ERA1118", $"Circular #DEFINE macro '{tok.Text}' exceeded expansion limit.", tok.Span, line.FilePath, line.RawLineText, [ErbLexer.MaxMacroExpansions.ToString(), tok.Text ?? string.Empty]);
                    output.Add(tok);
                    output.AddRange(pending);
                    break;
                }

                if (replacement.Length > 1)
                {
                    _lexer.CountMacroTokens(replacement.Length - 1);
                }

                for (int k = replacement.Length - 1; k >= 0; k--)
                {
                    pending.Push(replacement[k] with { Span = tok.Span });
                }
            }
        }
        catch (LineLimitException limit)
        {
            ErbLexer.ReportLineLimit(limit, line.CreateSpan(0, line.Text.Length), line.FilePath, diagnostics);
            return [];
        }

        return [.. output];
    }

    private static bool IsUnresolvedIdentifierError(DiagnosticBag probeDiag) =>
        probeDiag.ToImmutableArray().Any(static d => d.Code is "ERA1426" or "ERA1514" or "ERA1521");

    private sealed record PendingDimDeclaration(
        VariableValueKind ValueKind,
        ImmutableArray<ErbToken> UnexpandedTokens,
        PreprocessedLine Line);
}
