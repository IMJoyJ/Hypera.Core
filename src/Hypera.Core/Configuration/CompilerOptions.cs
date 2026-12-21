using Hypera.Data;

namespace Hypera.Configuration;

/// <summary>
/// Controls how SIF interacts with blank or comment-only lines immediately following the SIF condition.
/// </summary>
public enum SifBlankLineBehavior : byte
{
    /// <summary>Modern Emuera behavior: warns/handles blank lines and skips comment lines consistently.</summary>
    EmueraStandard = 0,

    /// <summary>Legacy eramaker compatibility: a blank line immediately after SIF acts as a no-op target.</summary>
    EramakerBlankLineConsumesCondition = 1,
}

/// <summary>
/// 3-tier bytecode optimization profile controlling compile-time lowering, source-map fidelity,
/// and release-only aggressive transformations.
/// </summary>
public enum BytecodeOptimizationProfile : byte
{
    /// <summary>Minimal lowering with full debug fidelity and uncompacted instruction encoding by default.</summary>
    DebugUnoptimized = 0,

    /// <summary>Lossless debug-preserving optimizations with full line-level source maps (default).</summary>
    DebugOptimized = 1,

    /// <summary>Aggressive release optimizations (function-header source maps, ICF, dead-code/arg pruning).</summary>
    Release = 2,
}

/// <summary>
/// Immutable compile-time options resolved from _default.config, emuera.config, _fixed.config, and setting.json.
/// These constants are baked into compilation and recorded in the .heb module metadata.
/// </summary>
public sealed record CompilerOptions
{
    public static CompilerOptions Default { get; } = new();

    // Identifier & lexical scanning rules
    public bool IgnoreCase { get; init; } = true;
    public bool CompatiFunctionNoIgnoreCase { get; init; }
    public bool SystemAllowFullSpace { get; init; } = true;

    /// <summary>
    /// When false (default), special comment prefixes ';!;', ';^;', and ';#;' are recognized by the lexer.
    /// Maps to upstream !SystemIgnoreTripleSymbol.
    /// </summary>
    public bool SystemIgnoreTripleSymbol { get; init; }
    public bool EnableSpecialCommentPrefixes => !SystemIgnoreTripleSymbol;

    public string ReplaceContinuationBR { get; init; } = "\n";
    public SifBlankLineBehavior SifBlankLineBehavior { get; init; } = SifBlankLineBehavior.EmueraStandard;

    // Eramaker & legacy compatibility switches
    public bool CompatiErrorLine { get; init; }
    public bool CompatiRAND { get; init; }
    public bool CompatiCALLNAME { get; init; }
    public bool CompatiFuncArgOptional { get; init; }
    public bool CompatiFuncArgAutoConvert { get; init; }
    public bool CompatiSPChara { get; init; }
    public bool CompatiCallEvent { get; init; }
    public bool CompatiLinefeedAs1739 { get; init; }
    public bool TimesNotRigorousCalculation { get; init; }
    public bool SystemNoTarget { get; init; }
    public bool SystemIgnoreStringSet { get; init; }

    // Function & variable resolution switches
    public ReduceArgumentOnLoadFlag ReduceArgumentOnLoad { get; init; } = ReduceArgumentOnLoadFlag.NO;
    public bool IgnoreUncalledFunction { get; init; } = true;
    public DisplayWarningFlag FunctionNotFoundWarning { get; init; } = DisplayWarningFlag.IGNORE;
    public DisplayWarningFlag FunctionNotCalledWarning { get; init; } = DisplayWarningFlag.IGNORE;
    public int DisplayWarningLevel { get; init; } = 1;
    public bool WarnBackCompatibility { get; init; } = true;
    public bool AllowFunctionOverloading { get; init; } = true;
    public bool WarnFunctionOverloading { get; init; } = true;
    public bool WarnNormalFunctionOverloading { get; init; }
    public bool CheckDuplicateIdentifier { get; init; }
    public bool UseRenameFile { get; init; }
    public bool UseReplaceFile { get; init; } = true;
    public bool SearchSubdirectory { get; init; }
    public bool SortWithFilename { get; init; }
    public bool UseERD { get; init; } = true;
    public bool VarsizeDimConfig { get; init; }

    // Virtual file system & packaging discovery switches
    /// <summary>
    /// When false (default), directories whose name starts with <c>'.'</c> (such as <c>.git</c>, <c>.hg</c>,
    /// <c>.svn</c>, <c>.github</c>, <c>.vs</c>, <c>.vscode</c>) are excluded during directory scanning,
    /// compilation, and <c>.hep</c> packaging. Set to true only if a project intentionally stores game
    /// assets or scripts inside a dot-prefixed directory.
    /// </summary>
    public bool IncludeDotDirectories { get; init; }

    // setting.json gated features
    public bool UseScopedVariableInstruction { get; init; }
    public bool UseNewRandom { get; init; }
    public bool UseButtonFocusBackgroundColor { get; init; }

    /// <summary>
    /// Enables the isolated Skia-fork real-number numeric profile (floating-point literals, Real slots,
    /// and extended math/EXISTVAR overloads). Defaults to <see langword="false"/> for standard Int64 ERA semantics.
    /// </summary>
    public bool SkiaRealNumericProfile { get; init; }

    // Bytecode optimization profile & opt-in aggressive switches
    /// <summary>
    /// 3-tier compile-time optimization profile (default: <see cref="BytecodeOptimizationProfile.DebugOptimized"/>).
    /// </summary>
    public BytecodeOptimizationProfile OptimizationProfile { get; init; } = BytecodeOptimizationProfile.DebugOptimized;

    /// <summary>
    /// Opt-in flag to strip <c>DEBUGPRINT*</c> / debug-only statements during compilation (default: <see langword="false"/>).
    /// </summary>
    public bool StripDebugStatements { get; init; }

    /// <summary>
    /// Opt-in flag allowing aggressive dead-code elimination to elide side-effect-free bounds checks
    /// on discarded pure branches (default: <see langword="false"/>).
    /// </summary>
    public bool AdceElideBoundsChecks { get; init; }

    /// <summary>
    /// Opt-in flag forcing dead built-in <c>ARG</c>/<c>ARGS</c> parameter discard even when unconstrained
    /// dynamic variable reads are present (default: <see langword="false"/>).
    /// </summary>
    public bool ForceDiscardDeadArgParams { get; init; }

    /// <summary>
    /// Controls compact instruction wire encoding. When <see langword="null"/> (auto, default), resolves to
    /// <see langword="false"/> for <see cref="BytecodeOptimizationProfile.DebugUnoptimized"/> and
    /// <see langword="true"/> for <see cref="BytecodeOptimizationProfile.DebugOptimized"/> and
    /// <see cref="BytecodeOptimizationProfile.Release"/>.
    /// </summary>
    public bool? CompactInstructions { get; init; }

    /// <summary>
    /// Effective resolved value of <see cref="CompactInstructions"/> according to <see cref="OptimizationProfile"/>.
    /// </summary>
    public bool EffectiveCompactInstructions =>
        CompactInstructions ?? (OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized);
}
