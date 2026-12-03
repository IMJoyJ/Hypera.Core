namespace Hypera.Bytecode;

/// <summary>
/// Defense-in-depth deserialization and static verification resource caps for <c>.heb</c> v3 bytecode modules.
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
    public int MaxSourceFileCount { get; init; } = 200_000;
    public int MaxSourceMapRunCount { get; init; } = 20_000_000;
    public int MaxLongListCount { get; init; } = 1_000_000;
    public int MaxRegisterCount { get; init; } = 65_535;

    /// <summary>
    /// When <see langword="true"/>, <see cref="Persistence.BytecodeSerializer"/> automatically
    /// runs <see cref="BytecodeVerifier.Verify"/> before returning the deserialized module.
    /// </summary>
    public bool VerifyBytecode { get; init; } = false;
}
