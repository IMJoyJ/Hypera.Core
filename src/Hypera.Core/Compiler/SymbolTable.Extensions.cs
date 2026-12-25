using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.Plugins;

namespace Hypera.Compiler;

/// <summary>
/// An extension instruction known to a <see cref="SymbolTable"/>, from an ERH declaration or from the
/// import table of a compiled module.
/// </summary>
public sealed class ExtensionDeclaration(ExtensionSignature signature, bool isForm, SourceSpan span, string? filePath)
{
    public ExtensionSignature Signature { get; } = signature;
    public bool IsForm { get; } = isForm;
    public SourceSpan Span { get; } = span;
    public string? FilePath { get; } = filePath;

    /// <summary>Position in <see cref="BytecodeModule.ExtensionImports"/>.</summary>
    public int Index { get; internal set; }

    public string Name => Signature.Name;
    public bool IsStatement => Signature.ReturnKind == ExtensionValueKind.None;

    /// <summary>The declaration as a game writes it in an ERH file.</summary>
    public string DeclaredForm
    {
        get
        {
            ImmutableArray<ExtensionParameter> parameters = Signature.Parameters;
            var parts = new string[parameters.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                ExtensionParameter p = parameters[i];
                bool repeats = Signature.IsVariadic && i == parts.Length - 1;
                string type = p.Kind switch
                {
                    ExtensionValueKind.Int => "INT",
                    ExtensionValueKind.Str => IsForm && i == parts.Length - 1 ? "FORM" : "STR",
                    ExtensionValueKind.IntRef => "REF",
                    _ => "REFS",
                };
                string name = string.IsNullOrEmpty(p.Name) ? string.Empty : " " + p.Name;
                parts[i] = type + (repeats ? "..." : string.Empty) + name + (p.IsOptional && !repeats ? "?" : string.Empty);
            }

            string directive = Signature.ReturnKind switch
            {
                ExtensionValueKind.Int => "#HPR_FUNC",
                ExtensionValueKind.Str => "#HPR_FUNCS",
                _ => "#HPR_INSTR",
            };
            return $"{directive} {Name}({string.Join(", ", parts)})";
        }
    }
}

public sealed partial class SymbolTable
{
    /// <summary>Names with this prefix belong to the engine.</summary>
    public const string ReservedPrefix = "HPR_";

    private readonly List<ExtensionDeclaration> _extensions = [];
    private readonly Dictionary<string, ExtensionDeclaration> _extensionsByName = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<(string Code, string Name, string File)> _reportedGameLookups = [];
    private readonly HashSet<(string Name, SourceSpan Span, string? File)> _reportedMissingInstructions = [];

    internal bool IsSideCompile { get; set; }

    internal void ReportUnknownName(string name, SourceSpan span, string? filePath, DiagnosticBag diagnostics) =>
        diagnostics.ReportError(
            "ERA1426",
            External.IsPluginUnit
                ? $"'{name}' is neither the plugin's own name nor built into the engine. A variable of the game is read with GETVAR(\"{name}\") and written with SETVAR."
                : $"Unknown variable or identifier '{name}'.",
            span,
            filePath,
            null,
            [name],
            External.IsPluginUnit ? "diag.ERA1426.Plugin" : null);

    /// <summary>A constant name that nothing declares and the engine does not have is most likely misspelt.</summary>
    internal void ReportAlwaysMissingInstruction(ExprNode asked, SourceSpan span, string? filePath, DiagnosticBag diagnostics)
    {
        if (ConstantName(asked) is not { } name
            || TryGetExtension(name, out _)
            || BuiltinInstructionCatalog.TryGet(name, _options.IgnoreCase, _options.UseScopedVariableInstruction, out _)
            || BuiltinMethodCatalog.TryGet(name, _options.IgnoreCase && !_options.CompatiFunctionNoIgnoreCase, _options.SkiaRealNumericProfile, out _)
            || IsSideCompile
            || !_reportedMissingInstructions.Add((name, span, filePath)))
        {
            return;
        }

        diagnostics.ReportWarning(
            "ERA1937",
            $"HPR_HASINSTR(\"{name}\") can only give 0 here: '{name}' is neither declared nor built into the engine.",
            span,
            filePath,
            null,
            [name]);
    }

    /// <summary>The value of a string that is known when the code is compiled.</summary>
    internal static string? ConstantName(ExprNode? name) => name switch
    {
        StrLiteralExpr literal => literal.Value,
        VariableAccessExpr { Variable: { IsConst: true, IsCalc: false, DefaultStrValues: { IsDefaultOrEmpty: false } values }, Subscripts.Length: 0 } => values[0],
        _ => null,
    };

    /// <summary>
    /// Lists, for a plugin unit, a function that is looked for in the game when the code runs. A misspelt name can
    /// only be found this way.
    /// </summary>
    internal void ReportGameFunction(string name, SourceSpan span, string? filePath, DiagnosticBag diagnostics)
    {
        if (IsNewGameLookup("ERA1935", name, filePath))
        {
            diagnostics.ReportInfo("ERA1935", $"The function '@{name}' is not in this plugin. It is looked up in the game when the code runs.", span, filePath, null, [name]);
        }
    }

    /// <summary>The same for a name that the game's CSV data gives an index.</summary>
    internal void ReportGameName(string name, string variable, SourceSpan span, string? filePath, DiagnosticBag diagnostics)
    {
        // The same name may be missing from one variable's CSV and present in another's.
        if (IsNewGameLookup("ERA1936", $"{variable}:{name}", filePath))
        {
            diagnostics.ReportInfo("ERA1936", $"The name '{name}' of '{variable}' is looked up in the game when the code runs.", span, filePath, null, [name, variable]);
        }
    }

    private bool IsNewGameLookup(string code, string name, string? filePath) =>
        External.IsPluginUnit && !IsSideCompile && _reportedGameLookups.Add((code, name.ToUpperInvariant(), filePath ?? string.Empty));

    /// <summary>Where the game declares its global variables, for messages about them.</summary>
    private readonly Dictionary<string, (SourceSpan Span, string? FilePath)> _userGlobalSites = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Declared extension instructions, in import-table order.</summary>
    public IReadOnlyList<ExtensionDeclaration> Extensions => _extensions;

    public bool TryGetExtension(string name, out ExtensionDeclaration declaration)
    {
        // Extension names never depend on case, so that swapping the plugin cannot change what a game means.
        if (_extensionsByName.TryGetValue(name, out ExtensionDeclaration? found))
        {
            declaration = found;
            return true;
        }

        declaration = null!;
        return false;
    }

    public static bool HasReservedPrefix(string name) => name.StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool ReportReservedPrefix(string name, SourceSpan span, string? filePath, DiagnosticBag diagnostics)
    {
        if (!HasReservedPrefix(name))
        {
            return false;
        }

        diagnostics.ReportError("ERA1915", $"'{name}' cannot be declared: names that start with 'HPR_' are reserved for the engine.", span, filePath, null, [name]);
        return true;
    }

    /// <summary>Reports a local variable that would hide an extension instruction, or takes a reserved name.</summary>
    internal bool ReportLocalVariableNameClash(string name, SourceSpan span, string? filePath, DiagnosticBag diagnostics)
    {
        if (ReportReservedPrefix(name, span, filePath, diagnostics))
        {
            return true;
        }

        if (!TryGetExtension(name, out _))
        {
            return false;
        }

        diagnostics.ReportError("ERA1919", $"The variable '{name}' has the name of a declared extension instruction.", span, filePath, null, [name]);
        return true;
    }

    internal void DeclareExtension(ExtensionDeclaration declaration, DiagnosticBag diagnostics)
    {
        string name = declaration.Name;
        if (ReportReservedPrefix(name, declaration.Span, declaration.FilePath, diagnostics))
        {
            return;
        }

        // Case never separates an extension name from a built-in one, whatever the game's settings say.
        if (BuiltinKindOf(name, declaration.IsStatement) is var (kind, what))
        {
            diagnostics.ReportError("ERA1917", $"'{name}' cannot be declared as an extension instruction: it is {what}.", declaration.Span, declaration.FilePath, null, [name], $"diag.ERA1917.{kind}");
            return;
        }

        if (_extensionsByName.TryGetValue(name, out ExtensionDeclaration? existing))
        {
            if (!existing.Signature.Equals(declaration.Signature) || existing.IsForm != declaration.IsForm)
            {
                diagnostics.ReportError("ERA1916", $"'{name}' is already declared differently: {existing.DeclaredForm}", declaration.Span, declaration.FilePath, null, [name, existing.DeclaredForm]);
            }

            return;
        }

        AddExtension(declaration);
    }

    /// <summary>What a built-in name is already, or null. Some names are both an instruction and a function.</summary>
    private (string Kind, string What)? BuiltinKindOf(string name, bool asStatement)
    {
        bool instruction = BuiltinInstructionCatalog.TryGet(name, ignoreCase: true, _options.UseScopedVariableInstruction, out _);
        bool function = BuiltinMethodCatalog.TryGet(name, ignoreCase: true, _options.SkiaRealNumericProfile, out _);
        if (instruction && (asStatement || !function))
        {
            return ("Instruction", "already an instruction of the engine");
        }

        if (function)
        {
            return ("Function", "already a function of the engine");
        }

        if (IsFunctionLocalBuiltinName(name.ToUpperInvariant())
            || BuiltinVariableCatalog.TryGet(name, ignoreCase: true, _options.SkiaRealNumericProfile, out _))
        {
            return ("Variable", "already a variable of the engine");
        }

        return ReservedKeywordsCaseInsensitive.Contains(name) ? ("Keyword", "a word of the language") : null;
    }

    /// <summary>Takes over an import table as it is; its order gives the indexes that the code uses.</summary>
    internal void ImportExtensions(ImmutableArray<ExtensionImport> imports)
    {
        foreach (ExtensionImport import in imports)
        {
            AddExtension(new ExtensionDeclaration(import.Signature, import.IsForm, default, null));
        }
    }

    /// <summary>Fixes the import order, so that it does not depend on where the declarations are written.</summary>
    internal void SortExtensions()
    {
        _extensions.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        for (int i = 0; i < _extensions.Count; i++)
        {
            _extensions[i].Index = i;
        }
    }

    internal void DeclareProvidedInstructions(ImmutableArray<PluginInstruction> provided)
    {
        if (provided.IsDefaultOrEmpty || External.IsPluginUnit)
        {
            return;
        }

        HashSet<string> taken = new(_macros.Keys, StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(_globalVariables.Keys);
        taken.UnionWith(_funcRefs.Keys);
        taken.UnionWith(_allFunctions.Select(f => f.Name));
        taken.UnionWith(_allFunctions.SelectMany(f => f.PrivateVariables.Keys));

        foreach (PluginInstruction instruction in provided)
        {
            var declaration = new ExtensionDeclaration(instruction.Signature, instruction.IsForm, default, null);
            string name = declaration.Name;
            if (!HasReservedPrefix(name)
                && !_extensionsByName.ContainsKey(name)
                && !taken.Contains(name)
                && BuiltinKindOf(name, declaration.IsStatement) is null)
            {
                AddExtension(declaration);
            }
        }

        SortExtensions();
    }

    /// <summary>Checks against names that are only known after all sources have been scanned.</summary>
    internal void ValidateExtensionNames(DiagnosticBag diagnostics)
    {
        foreach (ExtensionDeclaration d in _extensions)
        {
            if (_macros.Keys.Any(n => string.Equals(n, d.Name, StringComparison.OrdinalIgnoreCase)))
            {
                diagnostics.ReportError("ERA1918", $"The extension instruction '{d.Name}' has the name of a #DEFINE macro.", d.Span, d.FilePath, null, [d.Name]);
            }
            else if (_userGlobalSites.TryGetValue(d.Name, out (SourceSpan Span, string? FilePath) variable))
            {
                diagnostics.ReportError("ERA1919", $"The variable '{d.Name}' has the name of a declared extension instruction.", variable.Span, variable.FilePath, null, [d.Name]);
            }
            else if (_funcRefs.Keys.Any(n => string.Equals(n, d.Name, StringComparison.OrdinalIgnoreCase))
                || _allFunctions.Any(f => string.Equals(f.Name, d.Name, StringComparison.OrdinalIgnoreCase)))
            {
                diagnostics.ReportError("ERA1920", $"The extension instruction '{d.Name}' has the name of a function of the game.", d.Span, d.FilePath, null, [d.Name]);
            }
        }
    }

    private void AddExtension(ExtensionDeclaration declaration)
    {
        declaration.Index = _extensions.Count;
        _extensions.Add(declaration);
        _extensionsByName[declaration.Name] = declaration;
    }
}
