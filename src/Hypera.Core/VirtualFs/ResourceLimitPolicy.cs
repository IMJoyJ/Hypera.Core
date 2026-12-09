namespace Hypera.VirtualFs;

/// <summary>
/// Identifies which configurable soft resource cap was exceeded while opening a <c>.hep</c> archive
/// or deserializing a <c>.heb</c> bytecode module.
/// </summary>
public enum ResourceLimitKind : byte
{
    HepSingleEntryUncompressedBytes = 0,
    HepTotalUncompressedBytes = 1,
    HepEntryCount = 2,
    BytecodeInstructionCount = 10,
    BytecodeFunctionCount = 11,
    BytecodeIntConstantCount = 12,
    BytecodeStringConstantCount = 13,
    BytecodeStaticVariableCount = 14,
    BytecodeStringByteLength = 15,
    BytecodeEventGroupCount = 16,
    BytecodeEventHandlersPerGroup = 17,
    BytecodeParametersPerFunction = 18,
    BytecodeLocalVariablesPerFunction = 19,
    BytecodeDefaultValueCount = 20,
    BytecodeDefinedMacroCount = 21,
    BytecodeSourceFileCount = 22,
    BytecodeSourceMapRunCount = 23,
    BytecodeLongListCount = 24,
    BytecodeJumpTableCount = 25,
    BytecodeJumpTableEntryCount = 26,
}

/// <summary>
/// Immutable diagnostic payload describing a soft resource cap exceedance for headless callbacks,
/// CLI/GUI confirmation prompts, and structured <see cref="ResourceLimitExceededException"/> handling.
/// </summary>
public sealed record ResourceLimitPromptContext(
    ResourceLimitKind Kind,
    string? PackagePath,
    string? EntryPath,
    string? PackageFingerprint,
    long CompressedBytes,
    long UncompressedBytes,
    double CompressionRatio,
    long LimitBytesOrCount,
    long ActualBytesOrCount,
    string UnitLabel);

/// <summary>
/// Thrown when a soft resource cap in <see cref="HepReadOptions"/> or <see cref="Hypera.Bytecode.BytecodeReadOptions"/>
/// is exceeded and no <c>SoftLimitApprovalCallback</c> approved the override.
/// Derives from <see cref="IOException"/> (because <see cref="InvalidDataException"/> is <c>sealed</c> in .NET,
/// matching <c>SaveStateFormatException</c>) so fail-safe callers reject oversized payloads while aware hosts
/// can inspect <see cref="Context"/>.
/// </summary>
public sealed class ResourceLimitExceededException : IOException
{
    public ResourceLimitExceededException(ResourceLimitPromptContext context, string message)
        : base(message)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
    }

    public ResourceLimitExceededException(ResourceLimitPromptContext context, string message, Exception? innerException)
        : base(message, innerException)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
    }

    public ResourceLimitPromptContext Context { get; }
}

/// <summary>
/// Centralizes non-bypassable hard structural/CLR ceilings versus configurable soft resource limits.
/// Hard caps (structural corruption, integer overflow, CRC mismatch, CLR <see cref="Array.MaxLength"/>)
/// always throw <see cref="InvalidDataException"/> and never consult soft-limit approval callbacks.
/// </summary>
public static class ResourceLimitPolicy
{
    /// <summary>
    /// Non-bypassable CLR single <c>byte[]</c> materialization limit (~2 GiB - 57 bytes).
    /// </summary>
    public static int HardMaxByteArrayLength => Array.MaxLength;

    /// <summary>
    /// Non-bypassable signed 64-bit stream byte length ceiling for streaming archive entries.
    /// </summary>
    public const long HardMaxStreamEntryBytes = long.MaxValue;

    /// <summary>
    /// Non-bypassable ceiling on archive entry count to prevent structural memory exhaustion.
    /// </summary>
    public const int HardMaxHepEntryCount = 10_000_000;

    /// <summary>
    /// Non-bypassable ceiling on bytecode instructions so <c>count * 16</c> never overflows <c>int</c>
    /// or exceeds the CLR single-array limit (~134.2M instructions / ~2 GiB).
    /// </summary>
    public static int HardMaxInstructionCount => Array.MaxLength / Hypera.Bytecode.Instruction.SizeInBytes;

    /// <summary>
    /// Non-bypassable ceiling on function descriptors per bytecode module.
    /// </summary>
    public const int HardMaxFunctionCount = 10_000_000;

    /// <summary>
    /// Non-bypassable ceiling on integer or string constants per bytecode module.
    /// </summary>
    public const int HardMaxConstantCount = 100_000_000;

    /// <summary>
    /// Non-bypassable ceiling on static variable slots per bytecode module.
    /// </summary>
    public const int HardMaxStaticVariableCount = 50_000_000;

    /// <summary>
    /// Non-bypassable ceiling on a single UTF-8 string's byte length.
    /// </summary>
    public static int HardMaxStringByteLength => Array.MaxLength;

    /// <summary>
    /// Non-bypassable ceiling on source-map runs per bytecode module.
    /// </summary>
    public static int HardMaxSourceMapRunCount => Array.MaxLength / 12;

    /// <summary>
    /// Non-bypassable ceiling on secondary metadata lists (event groups, handlers, macros, source files, etc.).
    /// </summary>
    public const int HardMaxMetadataListCount = 50_000_000;

    /// <summary>
    /// Non-bypassable ceiling on total jump tables (dense + sparse + string) per bytecode module.
    /// </summary>
    public const int HardMaxJumpTableCount = 10_000_000;

    /// <summary>
    /// Non-bypassable ceiling on total jump-table entries across all jump tables per bytecode module.
    /// </summary>
    public const int HardMaxJumpTableEntryCount = 100_000_000;

    /// <summary>
    /// Computes uncompressed-to-compressed expansion ratio (<c>Uncompressed / Compressed</c>).
    /// Returns <c>0.0</c> when uncompressed size is zero and <see cref="double.PositiveInfinity"/>
    /// when non-empty uncompressed data reports zero compressed bytes.
    /// </summary>
    public static double ComputeCompressionRatio(long uncompressedBytes, long compressedBytes)
    {
        if (uncompressedBytes <= 0)
        {
            return 0.0;
        }

        if (compressedBytes <= 0)
        {
            return double.PositiveInfinity;
        }

        return (double)uncompressedBytes / compressedBytes;
    }

    /// <summary>
    /// Evaluates a soft-limit exceedance. Fail-safe denies (throwing <see cref="ResourceLimitExceededException"/>)
    /// when <paramref name="approvalCallback"/> is <see langword="null"/> or returns <see langword="false"/>.
    /// </summary>
    internal static void EnforceSoftLimit(
        ResourceLimitPromptContext context,
        Func<ResourceLimitPromptContext, bool>? approvalCallback,
        string message)
    {
        if (approvalCallback is not null && approvalCallback(context))
        {
            return;
        }

        throw new ResourceLimitExceededException(context, message);
    }
}
