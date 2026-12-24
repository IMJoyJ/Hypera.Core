using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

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
        if (IsNewGameLookup("ERA1936", name, filePath))
        {
            diagnostics.ReportInfo("ERA1936", $"The name '{name}' of '{variable}' is looked up in the game when the code runs.", span, filePath, null, [name, variable]);
        }
    }

    private bool IsNewGameLookup(string code, string name, string? filePath) =>
        External.IsPluginUnit && _reportedGameLookups.Add((code, name.ToUpperInvariant(), filePath ?? string.Empty));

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
        if (ReservedKeywordsCaseInsensitive.Contains(name)
            || IsFunctionLocalBuiltinName(name.ToUpperInvariant())
            || BuiltinInstructionCatalog.TryGet(name, ignoreCase: true, _options.UseScopedVariableInstruction, out _)
            || BuiltinMethodCatalog.TryGet(name, ignoreCase: true, _options.SkiaRealNumericProfile, out _)
            || BuiltinVariableCatalog.TryGet(name, ignoreCase: true, _options.SkiaRealNumericProfile, out _))
        {
            diagnostics.ReportError("ERA1917", $"The extension instruction '{name}' has the name of a built-in instruction, function, variable or keyword.", declaration.Span, declaration.FilePath, null, [name]);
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
