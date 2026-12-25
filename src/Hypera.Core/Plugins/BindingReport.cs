using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>What the binding rules need to know about one enabled plugin.</summary>
/// <param name="Id">Unique among the candidates.</param>
/// <param name="Instructions">What the plugin offers.</param>
/// <param name="Imports">What the plugin's own code names, see <see cref="BytecodeModule.ExtensionImports"/>.</param>
/// <param name="Obstacle">Set when the plugin cannot run together with this game. It then serves nothing.</param>
public sealed record BindingCandidate(
    string Id,
    ImmutableArray<PluginInstruction> Instructions,
    ImmutableArray<ExtensionImport> Imports,
    Diagnostic? Obstacle = null)
{
    public bool IsAlwaysLinked { get; init; }

    public ImmutableArray<string> BuildsOn { get; init; } = [];

    public string State { get; init; } = Id;
}

/// <summary>Who runs one instruction that the game or a linked plugin names.</summary>
/// <param name="ImporterId">The plugin that names the instruction, or null for the game.</param>
/// <param name="ImportIndex">The position in the importer's own list of imports.</param>
/// <param name="Import">The importer's declaration.</param>
/// <param name="ProviderId">The plugin that runs the instruction for this importer, or null when nothing does.</param>
/// <param name="Handler">The provider's function, or null when nothing runs the instruction.</param>
/// <param name="Notes">Why nothing runs it, or why a plugin that comes earlier was passed over.</param>
public sealed record InstructionBinding(
    string? ImporterId,
    int ImportIndex,
    ExtensionImport Import,
    string? ProviderId,
    string? Handler,
    ImmutableArray<Diagnostic> Notes);

public enum PluginBindingState : byte
{
    /// <summary>Takes part in the linked module.</summary>
    Linked = 0,

    /// <summary>Could run, but nothing needs it.</summary>
    NotNeeded = 1,

    /// <summary>Cannot run together with this game.</summary>
    LeftOut = 2,
}

/// <summary>What became of one enabled plugin.</summary>
/// <param name="Id">The plugin's ID.</param>
/// <param name="State">Whether it was linked, not needed or left out.</param>
/// <param name="Serves">The instructions it runs, whether something names them or they came along with their group.</param>
/// <param name="Notes">Why it was left out or passed over.</param>
public sealed record PluginBinding(
    string Id,
    PluginBindingState State,
    ImmutableArray<string> Serves,
    ImmutableArray<Diagnostic> Notes);

public sealed record WrapBinding(string Target, ImmutableArray<string> Plugins);

public sealed record PluginConflict(string Target, string Winner, string Loser)
{
    public bool IsDeclared { get; init; }
}

public sealed record CrossStateAccess(string PluginId, string State)
{
    public ImmutableArray<string> Variables { get; init; } = [];
}

/// <summary>Which plugin runs which instruction, and why.</summary>
/// <param name="Instructions">The game's imports in their order, then those of each linked plugin in the player's order.</param>
/// <param name="Plugins">Every enabled plugin in the player's order.</param>
public sealed record BindingReport(
    ImmutableArray<InstructionBinding> Instructions,
    ImmutableArray<PluginBinding> Plugins)
{
    public ImmutableArray<WrapBinding> Wraps { get; init; } = [];

    public ImmutableArray<PluginConflict> Conflicts { get; init; } = [];

    public ImmutableArray<CrossStateAccess> CrossStateAccess { get; init; } = [];

    public static BindingReport Empty { get; } = new([], []);
}
