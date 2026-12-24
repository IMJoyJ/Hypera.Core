using Hypera.VirtualFs;

namespace Hypera.Bytecode;

/// <summary>
/// Defense-in-depth deserialization and static verification resource caps for <c>.heb</c> bytecode modules.
/// Prevents tiny-file OOM bombs, integer overflows in array dimensions, and malformed VM metadata.
/// </summary>
public sealed record BytecodeReadOptions
{
    public static BytecodeReadOptions Default { get; } = new();

    public int MaxInstructionCount { get; init; } = 20_000_000;
    public int MaxFunctionCount { get; init; } = 500_000;
    public int MaxConstantCount { get; init; } = 5_000_000;
    public int MaxStaticVariableCount { get; init; } = 500_000;
    public int MaxStringByteLength { get; init; } = 16 * 1024 * 1024; // 16 MiB
    public int MaxEventGroupCount { get; init; } = 10_000;
    public int MaxEventHandlersPerGroup { get; init; } = 100_000;
    public int MaxParametersPerFunction { get; init; } = 4_096;
    public int MaxLocalVariablesPerFunction { get; init; } = 65_535;
    public int MaxArrayDimensions { get; init; } = 3;
    public long MaxVariableTotalElements { get; init; } = 100_000_000L;
    public int MaxDefaultValueCount { get; init; } = 1_000_000;
    public int MaxDefinedMacroCount { get; init; } = 500_000;
    /// <summary>Characters of one <c>#DEFINE</c> replacement text.</summary>
    public int MaxMacroBodyLength { get; init; } = 64 * 1024;
    /// <summary>Characters of all <c>#DEFINE</c> replacement texts together.</summary>
    public int MaxMacroTextLength { get; init; } = 8 * 1024 * 1024;
    public long MaxCharacterVariableElements { get; init; } = 1_000_000L;
    /// <summary>Elements that all character variables give to one character.</summary>
    public long MaxElementsPerCharacter { get; init; } = 8_000_000L;
    /// <summary>Characters of all names of the form <c>VARIABLE@FUNCTION</c>, which the file stores in two parts.</summary>
    public long MaxScopedNameTextLength { get; init; } = 64L * 1024 * 1024;
    /// <summary>References from functions to their static variables, all functions together.</summary>
    public int MaxStaticLocalReferenceCount { get; init; } = 4_000_000;
    public int MaxSourceFileCount { get; init; } = 200_000;
    public int MaxSourceMapRunCount { get; init; } = 20_000_000;
    public int MaxLongListCount { get; init; } = 1_000_000;
    public int MaxRegisterCount { get; init; } = 65_535;
    public int MaxJumpTableCount { get; init; } = 200_000;
    public int MaxJumpTableEntryCount { get; init; } = 4_000_000;

    /// <summary>Feature names that this engine accepts in a <c>FEAT</c> section. Replaced only by tests.</summary>
    internal IReadOnlySet<string> SupportedFeatures { get; init; } = BytecodeFeatures.Supported;

    /// <summary>
    /// When <see langword="true"/>, <see cref="Persistence.BytecodeSerializer"/> automatically
    /// runs <see cref="BytecodeVerifier.Verify"/> before returning the deserialized module.
    /// </summary>
    public bool VerifyBytecode { get; init; } = false;

    /// <summary>
    /// Optional headless callback invoked when a configurable soft bytecode limit (such as
    /// <see cref="MaxInstructionCount"/>, <see cref="MaxStaticVariableCount"/>, or
    /// <see cref="MaxConstantCount"/>) is exceeded on a structurally valid stream.
    /// Return <see langword="true"/> to allow or <see langword="false"/> to reject with
    /// <see cref="ResourceLimitExceededException"/>. Defaults to <see langword="null"/> (fail-safe deny).
    /// Hard structural/truncation/CLR-ceiling violations always throw <see cref="InvalidDataException"/>
    /// and never invoke this callback.
    /// </summary>
    public Func<ResourceLimitPromptContext, bool>? SoftLimitApprovalCallback { get; init; }

    /// <summary>
    /// Maximum decode parallelism for bytecode deserialization (<c>0</c> = auto bounded by CPU,
    /// <c>1</c> = strictly single-threaded for high-concurrency Web/server hosts or WASM;
    /// negative values are clamped to <c>1</c>).
    /// </summary>
    public int MaxDecodeParallelism { get; init; } = 0;

    /// <summary>
    /// Resolves <see cref="MaxDecodeParallelism"/> to a concrete positive worker count.
    /// </summary>
    public int ResolveDecodeParallelism()
    {
        if (MaxDecodeParallelism < 0)
        {
            return 1;
        }

        int cpu = Math.Max(1, Environment.ProcessorCount);
        return MaxDecodeParallelism == 0 ? cpu : Math.Min(MaxDecodeParallelism, cpu);
    }
}
