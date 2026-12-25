using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Runtime;

namespace Hypera.Plugins;

/// <summary>One plugin inside a linked module. Everything here is in the linked module's numbers.</summary>
internal sealed class PluginUnit
{
    public required PluginPackage Package { get; init; }

    /// <summary>The plugin's place in the order.</summary>
    public required int Index { get; init; }

    public string Id => Package.Id;

    public string State => Package.Manifest.State;

    public required int StateIndex { get; init; }

    /// <summary>The options the plugin was compiled with; its code runs with them.</summary>
    public CompilerOptions Options => Package.Module.CompilerOptions;

    /// <summary>The id of the plugin's first function.</summary>
    public required int FunctionBase { get; init; }

    public CodeSegment Code { get; set; } = null!;

    /// <summary>For every entry of the plugin's own import table the id of the function that serves it, or -1.</summary>
    public required int[] Bindings { get; init; }

    /// <summary>The plugin's functions by the names its own code uses.</summary>
    public required IReadOnlyDictionary<string, int> Functions { get; init; }

    /// <summary>The plugin's static variables, from the name its own code uses to the name they are stored under.</summary>
    public required IReadOnlyDictionary<string, string> Variables { get; init; }

    /// <summary>Its event functions, by the name that they share. They are not among <see cref="Functions"/>.</summary>
    public required IReadOnlyDictionary<string, EventFunctionGroup> Events { get; init; }

    /// <summary>A variable name that is told apart from an earlier one of the same spelling; <c>~</c> is in no identifier.</summary>
    public static string Numbered(string name, int number)
    {
        int at = name.IndexOf('@');
        string suffix = "~" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return at < 0 ? name + suffix : name[..at] + suffix + name[at..];
    }

    /// <summary>The name a function of this plugin has in the linked module, without the plugin's id.</summary>
    /// <summary>The function that a name means, also when it is the name of event functions.</summary>
    public bool TryGetNamedFunction(string name, out int functionId)
    {
        if (Functions.TryGetValue(name, out functionId))
        {
            return true;
        }

        if (Events.TryGetValue(name, out EventFunctionGroup? group) && !group.OrderedHandlers.IsEmpty)
        {
            functionId = group.OrderedHandlers.MinBy(static h => h.DefinitionOrder).FunctionId;
            return true;
        }

        return false;
    }

    public string ShortName(string linkedName) => linkedName[(Id.Length + 1)..];

    public string LinkedName(string name) => Id + "!" + name;

    public string StateName(string name) => StoredIn(State, name);

    public static string StoredIn(string state, string name) => state + "!" + name;

    /// <summary>The name a variable is stored under: <c>state!NAME</c>, and <c>LOCAL@id!FUNC</c> for a function's own.</summary>
    public string StoredName(string name)
    {
        int at = name.IndexOf('@');
        return at < 0 ? StateName(name) : name[..(at + 1)] + LinkedName(name[(at + 1)..]);
    }
}

/// <summary>
/// What a linked module knows besides its tables: the game it was made from, and who owns what. The game's
/// functions, variables and names keep their numbers; the plugins' come after them.
/// </summary>
internal sealed class LinkedPlugins
{
    /// <summary>
    /// Plugin variables are numbered from here, both those of the modules and those made while the game runs, so
    /// that no number of the game depends on which plugins are enabled.
    /// </summary>
    public const int FirstPluginSlot = 1 << 30;

    public required BytecodeModule Game { get; init; }

    public required ImmutableArray<PluginUnit> Units { get; init; }

    /// <summary>For every entry of the game's import table the id of the function that serves it, or -1.</summary>
    public required int[] GameBindings { get; init; }

    public required BindingReport Report { get; init; }

    /// <summary>The plugins' static variables; slot <see cref="FirstPluginSlot"/> + i is entry i.</summary>
    public required ImmutableArray<VariableSlotDescriptor> Variables { get; init; }

    /// <summary>The plugins' static variables by the name they are stored under.</summary>
    public required IReadOnlyDictionary<string, int> SlotsByName { get; init; }

    /// <summary>Which plugin has the function of a linked name.</summary>
    public required IReadOnlyDictionary<string, PluginUnit> FunctionOwners { get; init; }

    public WrapTable Wraps { get; init; } = WrapTable.None;

    public VariableSlotDescriptor? TryGetDescriptor(int slotId)
    {
        int index = slotId - FirstPluginSlot;
        return (uint)index < (uint)Variables.Length ? Variables[index] : null;
    }

    /// <summary>The plugin whose function a name such as <c>LOCAL@id!FUNC</c> belongs to.</summary>
    /// <summary>Whether a script of <paramref name="asker"/>, or of the game, can name the variable stored under a name.</summary>
    public bool CanName(PluginUnit? asker, string storedName)
    {
        if (OwnerOfFunctionStatic(storedName) is { } owner)
        {
            return owner == asker;
        }

        return SlotsByName.TryGetValue(storedName, out int slotId)
            ? TryGetDescriptor(slotId)?.Owner?.StateIndex == asker?.StateIndex
            : asker is null || string.Equals(ScopeVariableName(asker, storedName), storedName, StringComparison.Ordinal);
    }

    /// <summary>The plugin whose event functions run under a name such as <c>id!EVENTTURNEND</c>.</summary>
    public PluginUnit? OwnerOfEvent(string eventName)
    {
        int end = eventName.IndexOf('!');
        return end < 0 ? null : Units.FirstOrDefault(u => eventName.AsSpan(0, end).SequenceEqual(u.Id));
    }

    public PluginUnit? OwnerOfFunctionStatic(string storedName)
    {
        int at = storedName.IndexOf('@');
        return at >= 0 && FunctionOwners.TryGetValue(storedName[(at + 1)..], out PluginUnit? owner) ? owner : null;
    }

    /// <summary>Whether a variable is stored under this name for a plugin.</summary>
    public bool IsPluginName(string name) => SlotsByName.ContainsKey(name) || OwnerOfFunctionStatic(name) is not null;

    /// <summary>
    /// The stored name of the variable that a script means when code of <paramref name="owner"/> writes
    /// <paramref name="name"/>: a plugin's own first, then the game's. A name that the script must not see comes
    /// back as one that does not exist.
    /// </summary>
    public string ScopeVariableName(PluginUnit? owner, string name)
    {
        if (owner is not null)
        {
            if (owner.Variables.TryGetValue(name, out string? stored))
            {
                return stored;
            }

            // LOCAL and ARG of an own function have no descriptor when the plugin never uses them.
            int at = name.IndexOf('@');
            if (at > 0 && owner.TryGetNamedFunction(name[(at + 1)..], out int functionId))
            {
                string candidate = name[..(at + 1)] + owner.LinkedName(owner.Package.Module.Functions[functionId - owner.FunctionBase].Name);

                // Taken by a function of another spelling, which the game's rule for case does not keep apart.
                return SlotsByName.ContainsKey(candidate)
                    ? owner.StoredName(PluginUnit.Numbered(name[..(at + 1)] + owner.Package.Module.Functions[functionId - owner.FunctionBase].Name, functionId - owner.FunctionBase))
                    : candidate;
            }
        }

        // U+0001 cannot be part of an identifier.
        return IsPluginName(name) ? name + "\u0001" : name;
    }
}
