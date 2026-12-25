using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    /// <summary>
    /// The language of the user of this engine, such as <c>en</c>, <c>ja</c> or <c>zh-CN</c>: what the engine says
    /// while the game runs is in it. Null takes the default of the whole program,
    /// <see cref="HyperaLocalizer.CurrentLocale"/> of <see cref="HyperaLocalizer.Default"/>. A script cannot read it.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>Read by the <c>HPR_ENV_*</c> variables.</summary>
    public HyperaEnvironment HostEnvironment { get; set; } = HyperaEnvironment.Unknown;

    /// <summary>Set by a host: whether something is bound to this extension instruction.</summary>
    internal Func<string, bool>? IsExtensionBound { get; set; }

    private Plugins.BindingReport? _binding;

    /// <summary>
    /// Why instructions are or are not bound, named in the fault of an unbound one. A linked module carries its
    /// own; a host sets it for a game whose plugins serve nothing.
    /// </summary>
    internal Plugins.BindingReport? Binding
    {
        get => _binding ?? Module.Linked?.Report;
        set => _binding = value;
    }

    /// <summary>The answer of <c>HPR_HASINSTR</c>: built in, or bound for the code that asks.</summary>
    internal bool HasInstruction(string name, Plugins.PluginUnit? asker)
    {
        if (Imports(asker).Any(i => string.Equals(i.Signature.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return IsBound(name, asker) || IsExtensionBound?.Invoke(name) == true;
        }

        CompilerOptions options = asker?.Options ?? Module.CompilerOptions;
        return BuiltinInstructionCatalog.TryGet(name, options.IgnoreCase, options.UseScopedVariableInstruction, out _)
            || BuiltinMethodCatalog.TryGet(name, options.IgnoreCase && !options.CompatiFunctionNoIgnoreCase, options.SkiaRealNumericProfile, out _)
            || IsExtensionBound?.Invoke(name) == true;
    }

    private ImmutableArray<ExtensionImport> Imports(Plugins.PluginUnit? asker)
    {
        ImmutableArray<ExtensionImport> imports = asker?.Package.Module.ExtensionImports ?? Module.ExtensionImports;
        return imports.IsDefault ? [] : imports;
    }

    private bool IsBound(string name, Plugins.PluginUnit? asker)
    {
        if (Module.Linked is not { } linked)
        {
            return false;
        }

        ImmutableArray<ExtensionImport> imports = Imports(asker);
        int[] bindings = asker?.Bindings ?? linked.GameBindings;
        for (int i = 0; i < imports.Length; i++)
        {
            if (string.Equals(imports[i].Signature.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return bindings[i] >= 0;
            }
        }

        return false;
    }

    /// <summary>Runs <c>CallExtension</c>: a call of the function bound in the import table of the calling code.</summary>
    internal void InvokeExtension(CallFrame caller, Instruction instruction)
    {
        int functionId = BoundFunction(caller.Owner, instruction.Immediate);
        InvokeResolvedTarget(caller, instruction, Module.Functions[functionId], isJump: false);
    }

    /// <summary>The function that serves an entry of an importer's import table; faults when nothing does.</summary>
    internal int BoundFunction(Plugins.PluginUnit? importer, int importIndex)
    {
        int[]? bindings = importer?.Bindings ?? Module.Linked?.GameBindings;
        return bindings is not null && (uint)importIndex < (uint)bindings.Length && bindings[importIndex] >= 0
            ? bindings[importIndex]
            : throw UnboundExtension(importer, importIndex);
    }

    /// <summary>The fault for running an extension instruction that nothing serves.</summary>
    internal static InvalidOperationException UnboundExtension(string name, Diagnostic? reason = null)
    {
        string message = EngineText.Of("diag.runtime.extension_unbound", name);
        return new(reason is { } why ? message + " " + why.FormatMessage(HyperaLocalizer.Default, EngineText.Language) : message);
    }

    internal InvalidOperationException UnboundExtension(Plugins.PluginUnit? importer, int importIndex)
    {
        ImmutableArray<ExtensionImport> imports = importer?.Package.Module.ExtensionImports ?? Module.ExtensionImports;
        string name = (uint)importIndex < (uint)imports.Length ? imports[importIndex].Signature.Name : "#" + importIndex;
        Plugins.InstructionBinding? binding = Binding?.Instructions.FirstOrDefault(
            b => b.ImporterId == importer?.Id && b.ImportIndex == importIndex);
        return UnboundExtension(name, binding?.Notes.FirstOrDefault());
    }
}
