using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Tests.Plugins;

/// <summary>Short spellings for binder inputs.</summary>
internal static class BindingTestData
{
    public static ExtensionSignature Signature(string name, string parameters = "", ExtensionValueKind returns = ExtensionValueKind.None)
    {
        Assert.True(ExtensionParameterParser.TryParseList(
            parameters, returns == ExtensionValueKind.None, out ParsedExtensionParameters parsed, out _));
        return new(name, returns, parsed.Parameters, parsed.IsVariadic);
    }

    public static ExtensionImport Used(string name, string parameters = "") => new(Signature(name, parameters), IsUsed: true);

    public static ExtensionImport Declared(string name, string parameters = "") => new(Signature(name, parameters), IsUsed: false);

    public static PluginInstruction Offers(string name, string parameters = "", string? group = null) =>
        new(Signature(name, parameters), IsForm: false, "H_" + name, group);

    public static BindingCandidate Plugin(string id, params PluginInstruction[] instructions) => new(id, [.. instructions], []);

    public static BindingCandidate Importing(this BindingCandidate plugin, params ExtensionImport[] imports) =>
        plugin with { Imports = [.. imports] };
}
