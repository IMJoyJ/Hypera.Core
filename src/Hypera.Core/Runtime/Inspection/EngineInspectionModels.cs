using Hypera.Bytecode;

namespace Hypera.Runtime.Inspection;

/// <summary>
/// Logical variable category surfaced by <see cref="EngineVariableInspector"/>.
/// </summary>
public enum VariableInspectorScope : byte
{
    Global = 0,
    Character = 1,
    FunctionLocal = 2,
    FunctionStatic = 3,
}

/// <summary>
/// Match operator used by <see cref="VariableScanSession"/> for live value scanning.
/// </summary>
public enum VariableScanMode : byte
{
    ExactInt = 0,
    RangeInt = 1,
    ExactReal = 2,
    ContainsText = 3,
    ExactText = 4,
    Increased = 5,
    Decreased = 6,
    Changed = 7,
    Unchanged = 8,
}

/// <summary>
/// Roster entry for a live character in <see cref="CharacterStore"/>.
/// </summary>
public sealed record CharacterRosterEntry(
    int Index,
    long No,
    string Name,
    string CallName,
    bool IsTarget,
    bool IsMaster,
    bool IsAssi);

/// <summary>
/// Summary descriptor for one inspectable variable slot or frame-local variable.
/// </summary>
public sealed record VariableSummaryEntry(
    string Name,
    VariableInspectorScope Scope,
    VariableValueKind ValueKind,
    int Rank,
    int[] Dimensions,
    int TotalLength,
    bool IsReadOnly,
    bool IsConst,
    bool IsCharaData,
    bool IsSavedata,
    bool IsGlobal,
    int NonDefaultCount,
    string? PreviewValue,
    string? FunctionName = null);

/// <summary>
/// Concrete inspected element (scalar or indexed array cell) with optional CSV/ERD semantic label.
/// </summary>
public sealed record VariableElementEntry(
    VariableInspectorScope Scope,
    string VariableName,
    VariableValueKind ValueKind,
    int? CharacterIndex,
    string? CharacterLabel,
    string? FunctionName,
    int[] Indices,
    string CoordinateDisplay,
    string? SemanticLabel,
    string FormattedValue,
    long? IntValue,
    double? RealValue,
    string? StrValue,
    bool IsReadOnly);

/// <summary>
/// Paginated slice of elements inside a single variable.
/// </summary>
public sealed record VariableElementsPage(
    VariableSummaryEntry Summary,
    int TotalMatchingCount,
    int Offset,
    int Limit,
    IReadOnlyList<VariableElementEntry> Entries);

/// <summary>
/// Outcome of an in-place live variable write via <see cref="EngineVariableInspector.TrySetValue"/>.
/// </summary>
public sealed record VariableMutationResult(
    bool Success,
    string? ErrorMessage,
    string? PreviousValue,
    string? NewValue,
    bool UndoCheckpointCaptured);

/// <summary>
/// Filter parameters for <see cref="VariableScanSession.FirstScan"/> and <see cref="VariableScanSession.NextScan"/>.
/// </summary>
public sealed record VariableScanQuery(
    VariableScanMode Mode,
    long? IntValue = null,
    long? IntMaxValue = null,
    double? RealValue = null,
    double RealTolerance = 1e-6,
    string? TextValue = null,
    bool IgnoreCase = true,
    bool IncludeGlobals = true,
    bool IncludeCharacters = true,
    bool IncludeLocals = true,
    int? OnlyCharacterIndex = null);

/// <summary>
/// One candidate hit tracked across successive <see cref="VariableScanSession"/> scans.
/// </summary>
public sealed record VariableScanCandidate(
    VariableInspectorScope Scope,
    string VariableName,
    VariableValueKind ValueKind,
    int? CharacterIndex,
    string? CharacterLabel,
    string? FunctionName,
    int[] Indices,
    string CoordinateDisplay,
    string? SemanticLabel,
    string PreviousValue,
    string CurrentValue,
    long? PreviousIntValue,
    long? CurrentIntValue,
    double? PreviousRealValue,
    double? CurrentRealValue,
    string? PreviousStrValue,
    string? CurrentStrValue);

/// <summary>
/// Result snapshot returned by a scan or refresh operation.
/// </summary>
public sealed record VariableScanResult(
    int TotalMatches,
    bool Truncated,
    IReadOnlyList<VariableScanCandidate> Candidates);
