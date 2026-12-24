using Hypera.Data;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private HashSet<UserFunctionSymbol>? ComputeReachableFunctions(
        List<ParsedFunctionUnit> units,
        SymbolTable symbols)
    {
        // Every function of a plugin can be entered from outside it, so none is uncalled.
        if (symbols.External.IsPluginUnit
            || (!_options.IgnoreUncalledFunction && _options.FunctionNotCalledWarning == DisplayWarningFlag.IGNORE)
            || units.Count == 0)
        {
            return null;
        }

        var roots = new Queue<UserFunctionSymbol>();
        var reachable = new HashSet<UserFunctionSymbol>();
        var unitsBySymbol = new Dictionary<UserFunctionSymbol, List<ParsedFunctionUnit>>();

        foreach (ParsedFunctionUnit unit in units)
        {
            if (!unitsBySymbol.TryGetValue(unit.Symbol, out List<ParsedFunctionUnit>? list))
            {
                list = [];
                unitsBySymbol[unit.Symbol] = list;
            }

            list.Add(unit);

            if (unit.Symbol.IsEvent || unit.Symbol.IsSystem || unit.Symbol.IsExported)
            {
                if (reachable.Add(unit.Symbol))
                {
                    roots.Enqueue(unit.Symbol);
                }
            }

            foreach (PreprocessedLine line in unit.BodyLines)
            {
                ReadOnlySpan<char> trimmed = TrimLeadingSpaces(line.Text.AsSpan());
                if (trimmed.IsEmpty || trimmed[0] == '$') continue;
                if (NamesRunTimeText(trimmed)) return null;
                ReadFirstKeyword(trimmed, out ReadOnlySpan<char> kw, out _);
                if (!kw.IsEmpty
                    && BuiltinInstructionCatalog.TryGet(kw.ToString(), _options.IgnoreCase, _options.UseScopedVariableInstruction, out BuiltinInstructionSpec? spec)
                    && spec is not null)
                {
                    if (spec.Kind is BuiltinInstructionKind.CALLFORM
                        or BuiltinInstructionKind.JUMPFORM
                        or BuiltinInstructionKind.TRYCALLFORM
                        or BuiltinInstructionKind.TRYJUMPFORM
                        or BuiltinInstructionKind.TRYCCALLFORM
                        or BuiltinInstructionKind.TRYCJUMPFORM
                        or BuiltinInstructionKind.CALLFORMF
                        or BuiltinInstructionKind.TRYCALLFORMF
                        or BuiltinInstructionKind.TRYCALLLIST
                        or BuiltinInstructionKind.TRYJUMPLIST)
                    {
                        return null;
                    }
                }
            }
        }

        foreach (DefineMacroSymbol macro in symbols.Macros.Values)
        {
            if (NamesRunTimeText(macro.Body))
            {
                return null;
            }

            ScanStaticFunctionReferencesInLine(macro.Body, symbols, target =>
            {
                if (reachable.Add(target))
                {
                    roots.Enqueue(target);
                }
            });
        }

        if (roots.Count == 0)
        {
            return null;
        }

        while (roots.Count > 0)
        {
            UserFunctionSymbol fn = roots.Dequeue();
            if (!unitsBySymbol.TryGetValue(fn, out List<ParsedFunctionUnit>? fnUnits))
            {
                continue;
            }

            foreach (ParsedFunctionUnit u in fnUnits)
            {
                foreach (PreprocessedLine line in u.BodyLines)
                {
                    ScanStaticFunctionReferencesInLine(line.Text, symbols, target =>
                    {
                        if (reachable.Add(target))
                        {
                            roots.Enqueue(target);
                        }
                    });
                }
            }
        }

        return reachable;
    }

    /// <summary>
    /// Whether the text names something that reads a string as script while the game runs. Such a string can call any
    /// function, so no body may be left out. The text is raw source, and a mention inside quotes counts.
    /// </summary>
    private static bool NamesRunTimeText(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiLetter(text[i]))
            {
                continue;
            }

            int start = i;
            while (i + 1 < text.Length && (char.IsAsciiLetterOrDigit(text[i + 1]) || text[i + 1] == '_'))
            {
                i++;
            }

            ReadOnlySpan<char> word = text[start..(i + 1)];
            foreach (string name in RunTimeTextNames)
            {
                if (word.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // PRINTFORMS and its variants (PRINTFORMSL, PRINTSINGLEFORMS, ...).
            if (word.StartsWith("PRINT", StringComparison.OrdinalIgnoreCase)
                && word.Contains("FORMS", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string[] RunTimeTextNames =
        ["STRFORM", "GETVAR", "GETVARS", "SETVAR", "EXISTVAR", "GETMETH", "GETMETHS", "VARSETEX", "RETURNFORM"];

    private static void ScanStaticFunctionReferencesInLine(
        string text,
        SymbolTable symbols,
        Action<UserFunctionSymbol> onTarget) =>
        ScanCodeForReferences(text, 0, stop: '\0', symbols, onTarget);

    /// <summary>
    /// Reports the functions named in code, up to <paramref name="stop"/> outside brackets; a stop of '@' stands
    /// for <c>\@</c>. Returns where it stopped.
    /// </summary>
    private static int ScanCodeForReferences(
        string text,
        int i,
        char stop,
        SymbolTable symbols,
        Action<UserFunctionSymbol> onTarget)
    {
        int depth = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (depth == 0
                && (stop == '@' ? c == '\\' && i + 1 < text.Length && text[i + 1] == '@' : c == stop && stop != '\0'))
            {
                return i;
            }

            if (c == '"')
            {
                i = ScanQuotedForReferences(text, i + 1, symbols, onTarget);
                continue;
            }

            if (char.IsLetter(c) || c == '_' || c > 0x7F)
            {
                int start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] > 0x7F))
                {
                    i++;
                }

                string word = text[start..i];
                if (symbols.TryGetFunctionsByName(word, out IReadOnlyList<UserFunctionSymbol> defs))
                {
                    foreach (UserFunctionSymbol d in defs)
                    {
                        onTarget(d);
                    }
                }

                continue;
            }

            depth += c is '(' or '[' ? 1 : c is ')' or ']' ? -1 : 0;
            i++;
        }

        return i;
    }

    /// <summary>
    /// Quoted text names no function, except inside its FORM placeholders: the quotes may belong to an
    /// <c>@"..."</c> string or be ordinary characters of a FORM line. Returns the position after the closing quote.
    /// </summary>
    private static int ScanQuotedForReferences(
        string text,
        int i,
        SymbolTable symbols,
        Action<UserFunctionSymbol> onTarget)
    {
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"')
            {
                return i + 1;
            }

            if (c == '\\')
            {
                i = i + 1 < text.Length && text[i + 1] == '@'
                    ? ScanCodeForReferences(text, i + 2, stop: '@', symbols, onTarget) + 2
                    : i + 2;
            }
            else if (c is '%' or '{')
            {
                i = ScanCodeForReferences(text, i + 1, c == '{' ? '}' : '%', symbols, onTarget) + 1;
            }
            else
            {
                i++;
            }
        }

        return i;
    }
}
