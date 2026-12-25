using Hypera.Data;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    /// <summary>
    /// The functions that the game calls, and those that it may yet call: named in quotes or in a macro, or anything
    /// at all once a string can be read as script. A call of the first kind makes the errors of its target errors of
    /// the game. One of the second kind keeps a body that compiles and never adds an error.
    /// </summary>
    private sealed record Reachability(HashSet<UserFunctionSymbol> Called, HashSet<UserFunctionSymbol> Named);

    /// <param name="units">The function bodies of the game.</param>
    /// <param name="symbols">The names of the game.</param>
    /// <param name="compile">Whether a body compiles, and the functions that its code calls, as the compiler reads it.</param>
    /// <returns>Null when no function may be called uncalled.</returns>
    private Reachability? ComputeReachableFunctions(
        List<ParsedFunctionUnit> units,
        SymbolTable symbols,
        Func<ParsedFunctionUnit, (bool Compiles, HashSet<int> Targets)> compile)
    {
        // Every function of a plugin can be entered from outside it, so none is uncalled.
        if (symbols.External.IsPluginUnit
            || (!_options.IgnoreUncalledFunction && _options.FunctionNotCalledWarning == DisplayWarningFlag.IGNORE)
            || units.Count == 0)
        {
            return null;
        }

        var roots = new List<UserFunctionSymbol>();
        var unitsBySymbol = new Dictionary<UserFunctionSymbol, List<ParsedFunctionUnit>>();
        bool readsRunTimeText = false;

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
                roots.Add(unit.Symbol);
            }

            foreach (PreprocessedLine line in unit.BodyLines)
            {
                ReadOnlySpan<char> trimmed = TrimLeadingSpaces(line.Text.AsSpan());
                if (trimmed.IsEmpty || trimmed[0] == '$') continue;
                readsRunTimeText = readsRunTimeText || NamesRunTimeText(trimmed);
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

        if (roots.Count == 0)
        {
            return null;
        }

        var called = new HashSet<UserFunctionSymbol>();
        var pending = new Queue<UserFunctionSymbol>();
        void Call(UserFunctionSymbol target)
        {
            if (called.Add(target))
            {
                pending.Enqueue(target);
            }
        }

        var compiles = new Dictionary<UserFunctionSymbol, bool>();
        bool Compiles(UserFunctionSymbol target)
        {
            if (!compiles.TryGetValue(target, out bool result))
            {
                compiles[target] = result = !unitsBySymbol.TryGetValue(target, out List<ParsedFunctionUnit>? bodies)
                    || bodies.TrueForAll(body => compile(body).Compiles);
            }

            return result;
        }

        roots.ForEach(Call);
        while (pending.Count > 0)
        {
            if (!unitsBySymbol.TryGetValue(pending.Dequeue(), out List<ParsedFunctionUnit>? fnUnits))
            {
                continue;
            }

            foreach (ParsedFunctionUnit unit in fnUnits)
            {
                var quoted = new List<UserFunctionSymbol>();
                foreach (PreprocessedLine line in unit.BodyLines)
                {
                    ScanNames(line.Text, symbols, includeQuoted: false, Call);
                    if (line.Text.Contains('"'))
                    {
                        ScanNames(line.Text, symbols, includeQuoted: true, quoted.Add);
                    }
                }

                // Quotes hide a call in @"..." or in the placeholders of FORM text, which only the compiler can tell.
                if (quoted.Exists(f => !called.Contains(f)))
                {
                    HashSet<int> targets = compile(unit).Targets;
                    foreach (UserFunctionSymbol target in quoted.Where(f => targets.Contains(f.FunctionId) && !called.Contains(f) && Compiles(f)))
                    {
                        Call(target);
                    }
                }
            }
        }

        if (readsRunTimeText || symbols.Macros.Values.Any(m => NamesRunTimeText(m.Body)))
        {
            return new(called, [.. unitsBySymbol.Keys]);
        }

        var named = new HashSet<UserFunctionSymbol>();
        void Name(UserFunctionSymbol target)
        {
            if (named.Add(target))
            {
                pending.Enqueue(target);
            }
        }

        foreach (UserFunctionSymbol fn in called)
        {
            Name(fn);
        }

        // Here the names of the functions are looked for as they are, however a name may look: 3P_CHECK, A-B. What
        // only this finds stays on the harmless side, for a word search never saw it and no error of it counted.
        var finder = new FunctionNameFinder(unitsBySymbol.Keys, symbols);
        foreach (DefineMacroSymbol macro in symbols.Macros.Values)
        {
            finder.Find(macro.Body, Name);
        }

        while (pending.Count > 0)
        {
            if (!unitsBySymbol.TryGetValue(pending.Dequeue(), out List<ParsedFunctionUnit>? fnUnits))
            {
                continue;
            }

            foreach (PreprocessedLine line in fnUnits.SelectMany(u => u.BodyLines))
            {
                finder.Find(line.Text, Name);
            }
        }

        return new(called, named);
    }

    /// <summary>
    /// Whether the text names something that reads a string as script while the game runs. Such a string can call any
    /// function. The text is raw source, and a mention inside quotes counts.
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

    /// <summary>
    /// Finds the names of given functions where they stand in a text on their own: a name that begins or ends like a
    /// word is not found inside a longer word, and none begins in the letters of a quoted string outside its FORM
    /// placeholders.
    /// </summary>
    private sealed class FunctionNameFinder
    {
        private readonly Dictionary<string, List<UserFunctionSymbol>> _functions;
        private readonly Dictionary<string, List<UserFunctionSymbol>>.AlternateLookup<ReadOnlySpan<char>> _lookup;
        private readonly Dictionary<char, SortedSet<int>> _lengthsByFirstChar = [];

        public FunctionNameFinder(IEnumerable<UserFunctionSymbol> functions, SymbolTable symbols)
        {
            _functions = new(symbols.FunctionComparer);
            foreach (UserFunctionSymbol fn in functions)
            {
                if (!_functions.TryGetValue(fn.Name, out List<UserFunctionSymbol>? list))
                {
                    _functions[fn.Name] = list = [];
                }

                list.Add(fn);
                char first = char.ToUpperInvariant(fn.Name[0]);
                if (!_lengthsByFirstChar.TryGetValue(first, out SortedSet<int>? lengths))
                {
                    _lengthsByFirstChar[first] = lengths = [];
                }

                lengths.Add(fn.Name.Length);
            }

            _lookup = _functions.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        public void Find(string text, Action<UserFunctionSymbol> onTarget)
        {
            bool quoted = false;
            char placeholder = '\0'; // What ends the placeholder that the position is in; '@' stands for \@.
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool letter = quoted && placeholder == '\0';
                if (quoted)
                {
                    if (c == '\\' && i + 1 < text.Length)
                    {
                        if (text[i + 1] == '@')
                        {
                            placeholder = placeholder == '@' ? '\0' : '@';
                        }

                        i++;
                        continue;
                    }

                    if (placeholder == '\0')
                    {
                        placeholder = c == '{' ? '}' : c == '%' ? '%' : '\0';
                        quoted = c != '"';
                    }
                    else if (c == placeholder)
                    {
                        placeholder = '\0';
                    }
                }
                else
                {
                    quoted = c == '"';
                }

                if ((letter && c != '"')
                    || (i > 0 && IsWordChar(text[i - 1]) && IsWordChar(text[i]))
                    || !_lengthsByFirstChar.TryGetValue(char.ToUpperInvariant(text[i]), out SortedSet<int>? lengths))
                {
                    continue;
                }

                foreach (int length in lengths)
                {
                    int end = i + length;
                    if (end > text.Length)
                    {
                        break;
                    }

                    if ((end == text.Length || !IsWordChar(text[end - 1]) || !IsWordChar(text[end]))
                        && _lookup.TryGetValue(text.AsSpan(i, length), out List<UserFunctionSymbol>? found))
                    {
                        found.ForEach(onTarget);
                    }
                }
            }
        }

        private static bool IsWordChar(char c) =>
            !char.IsWhiteSpace(c) && (char.IsLetterOrDigit(c) || c == '_' || c > 0x7F);
    }

    /// <summary>Reports the functions whose names stand in the text, inside quotes only when asked to.</summary>
    private static void ScanNames(
        string text,
        SymbolTable symbols,
        bool includeQuoted,
        Action<UserFunctionSymbol> onTarget)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '"' && !includeQuoted)
            {
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\') i++;
                    i++;
                }

                if (i < text.Length) i++;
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

            i++;
        }
    }
}
