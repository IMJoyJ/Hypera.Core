using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Runtime;

/// <summary>
/// The code a <see cref="CallFrame"/> reads: instructions, constants, jump tables and source map. The game's own
/// segment is the module's arrays themselves; a plugin and a side console block each bring their own.
/// </summary>
/// <param name="Owner">The plugin the code belongs to, or <see langword="null"/> for the game.</param>
internal sealed record CodeSegment(
    Plugins.PluginUnit? Owner,
    ImmutableArray<Instruction> Instructions,
    ImmutableArray<long> IntConstants,
    ImmutableArray<string> StringConstants,
    ImmutableArray<DenseIntJumpTable> DenseIntJumpTables,
    ImmutableArray<SparseIntJumpTable> SparseIntJumpTables,
    ImmutableArray<StringJumpTable> StringJumpTables,
    SourceMap SourceMap);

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
