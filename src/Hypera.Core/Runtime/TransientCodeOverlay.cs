using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Runtime;

/// <summary>
/// Isolated transient bytecode segment executed on a single <see cref="CallFrame"/> without mutating
/// the engine's shared read-only <see cref="BytecodeModule"/>. Used by the Side Console multi-line ERB
/// evaluator and serves as the low-level foundation for future runtime overlay modules.
/// </summary>
internal sealed record TransientCodeOverlay(
    FunctionDescriptor Function,
    ImmutableArray<Instruction> Instructions,
    ImmutableArray<long> IntConstants,
    ImmutableArray<string> StringConstants,
    ImmutableArray<DenseIntJumpTable> DenseIntJumpTables,
    ImmutableArray<SparseIntJumpTable> SparseIntJumpTables,
    ImmutableArray<StringJumpTable> StringJumpTables,
    SourceMap SourceMap);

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
