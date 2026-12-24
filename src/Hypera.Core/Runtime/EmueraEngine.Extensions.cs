using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Localization;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    /// <summary>Read by the <c>HPR_ENV_*</c> variables.</summary>
    public HyperaEnvironment HostEnvironment { get; set; } = HyperaEnvironment.Unknown;

    /// <summary>Set by the linker: whether something is bound to this extension instruction.</summary>
    internal Func<string, bool>? IsExtensionBound { get; set; }

    /// <summary>The answer of <c>HPR_HASINSTR</c>.</summary>
    internal bool HasInstruction(string name)
    {
        CompilerOptions options = Module.CompilerOptions;
        return BuiltinInstructionCatalog.TryGet(name, options.IgnoreCase, options.UseScopedVariableInstruction, out _)
            || BuiltinMethodCatalog.TryGet(name, options.IgnoreCase && !options.CompatiFunctionNoIgnoreCase, options.SkiaRealNumericProfile, out _)
            || IsExtensionBound?.Invoke(name) == true;
    }

    /// <summary>The fault for running an extension instruction that nothing serves.</summary>
    internal static InvalidOperationException UnboundExtension(string name) =>
        new(HyperaLocalizer.Default.Format(
            "diag.runtime.extension_unbound",
            null,
            "No plugin serves the extension instruction '{0}'.",
            name));

    internal InvalidOperationException UnboundExtension(int importIndex) =>
        UnboundExtension((uint)importIndex < (uint)Module.ExtensionImports.Length
            ? Module.ExtensionImports[importIndex].Signature.Name
            : "#" + importIndex);
}
