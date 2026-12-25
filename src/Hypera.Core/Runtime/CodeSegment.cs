using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Runtime;

/// <summary>
/// The code a <see cref="CallFrame"/> reads: instructions, constants, jump tables and source map. The game's own
/// segment is the module's arrays themselves; a plugin and a side console block each bring their own.
/// </summary>
/// <param name="Owner">The plugin the code belongs to, or <see langword="null"/> for the game.</param>
/// <param name="Instructions">The instructions of all its functions.</param>
/// <param name="IntConstants">The integers that instructions name by index.</param>
/// <param name="StringConstants">The strings that instructions name by index.</param>
/// <param name="DenseIntJumpTables">Jump tables for close integer cases.</param>
/// <param name="SparseIntJumpTables">Jump tables for scattered integer cases.</param>
/// <param name="StringJumpTables">Jump tables for string cases.</param>
/// <param name="SourceMap">Where in the scripts the instructions come from.</param>
internal sealed record CodeSegment(
    Plugins.PluginUnit? Owner,
    ImmutableArray<Instruction> Instructions,
    ImmutableArray<long> IntConstants,
    ImmutableArray<string> StringConstants,
    ImmutableArray<DenseIntJumpTable> DenseIntJumpTables,
    ImmutableArray<SparseIntJumpTable> SparseIntJumpTables,
    ImmutableArray<StringJumpTable> StringJumpTables,
    SourceMap SourceMap)
{
    public ImmutableArray<Instruction> Source { get; init; } = Instructions;
}

/// <summary>A side console block: a function of its own with its own code, compiled while the game runs.</summary>
internal sealed record TransientCodeOverlay(FunctionDescriptor Function, CodeSegment Code);

/// <summary>
/// Structured outcome of executing a single expression, assignment, or multi-line ERB code block
/// through the interactive Side Console (<see cref="Compiler.RuntimeDynamicCompiler.ExecuteSideConsole"/>).
/// </summary>
public sealed record SideConsoleExecutionResult(
    bool Success,
    bool ExecutedAsBlock,
    string OutputText,
    long? ResultInt,
    string? ResultStr,
    bool UndoCheckpointCaptured,
    bool InterruptedByInteractiveOrFlow,
    string? ErrorMessage,
    IReadOnlyList<string> Diagnostics);
