using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Base node for all statically type-checked ERH/ERB expressions.
/// </summary>
/// <param name="ValueKind">Static type of the value this node yields.</param>
/// <param name="Span">Source range this node was parsed from.</param>
/// <param name="Height">Height of the tree from this node down: how deep a walk over it recurses.</param>
public abstract record ExprNode(VariableValueKind ValueKind, SourceSpan Span, int Height = 1)
{
    protected ExprNode(VariableValueKind ValueKind, SourceSpan Span)
        : this(ValueKind, Span, Height: 1)
    {
    }

    public void Deconstruct(out VariableValueKind ValueKind, out SourceSpan Span)
    {
        ValueKind = this.ValueKind;
        Span = this.Span;
    }

    private protected static int Above(ExprNode? child) => child is null ? 1 : child.Height + 1;

    private protected static int Above<T>(ImmutableArray<T> children)
        where T : ExprNode?
    {
        int height = 1;
        foreach (ExprNode? child in children)
        {
            height = Math.Max(height, Above(child));
        }

        return height;
    }

    private protected static int Above(ImmutableArray<CompiledFormSegment> segments)
    {
        int height = 1;
        foreach (CompiledFormSegment segment in segments)
        {
            height = Math.Max(height, segment switch
            {
                ValueFormSegment value => Math.Max(Above(value.Value), Above(value.Width)),
                ConditionalFormSegment conditional => Math.Max(
                    Above(conditional.Condition),
                    Math.Max(Above(conditional.TrueBranch), Above(conditional.FalseBranch))),
                _ => 1,
            });
        }

        return height;
    }
}

public sealed record IntLiteralExpr(long Value, SourceSpan Span)
    : ExprNode(VariableValueKind.Int, Span)
{
    public VariableAccessExpr? ConstArraySource { get; init; }
}

public sealed record RealLiteralExpr(double Value, SourceSpan Span)
    : ExprNode(VariableValueKind.Real, Span)
{
    public VariableAccessExpr? ConstArraySource { get; init; }
}

public enum CastKind : byte
{
    IntToReal = 0,
    RealToInt = 1,
}

public sealed record CastExpr(
    CastKind Kind,
    ExprNode Operand,
    VariableValueKind ValueKind,
    SourceSpan Span)
    : ExprNode(ValueKind, Span, Above(Operand));

public sealed record StrLiteralExpr(string Value, SourceSpan Span)
    : ExprNode(VariableValueKind.Str, Span)
{
    public VariableAccessExpr? ConstArraySource { get; init; }
    public bool IsBareSubscriptIdentifier { get; init; }
}

public sealed record UnaryExpr(
    OperatorKind Operator,
    ExprNode Operand,
    VariableValueKind ValueKind,
    SourceSpan Span)
    : ExprNode(ValueKind, Span, Above(Operand));

public sealed record IncDecExpr(
    OperatorKind Operator,
    VariableAccessExpr Target,
    bool IsPostfix,
    SourceSpan Span)
    : ExprNode(Target.ValueKind, Span, Above(Target));

public sealed record BinaryExpr(
    OperatorKind Operator,
    ExprNode Left,
    ExprNode Right,
    VariableValueKind ValueKind,
    SourceSpan Span)
    : ExprNode(ValueKind, Span, Math.Max(Above(Left), Above(Right)));

public sealed record TernaryExpr(
    ExprNode Condition,
    ExprNode TrueExpr,
    ExprNode FalseExpr,
    VariableValueKind ValueKind,
    SourceSpan Span)
    : ExprNode(ValueKind, Span, Math.Max(Math.Max(Above(Condition), Above(TrueExpr)), FalseExpr is TernaryExpr ? FalseExpr.Height : Above(FalseExpr)));

public sealed record KeywordSubscriptExpr(
    string VariableName,
    int DimensionIndex,
    ExprNode KeyStringExpr,
    SourceSpan Span)
    : ExprNode(VariableValueKind.Int, Span, Above(KeyStringExpr))
{
    /// <summary>
    /// <see cref="DimensionIndex"/> is the position of the subscript, resolved as the compiler resolves it for a
    /// known game. Set in plugin units.
    /// </summary>
    public bool ByPosition { get; init; }
}

public sealed record VariableAccessExpr(
    ResolvedVariable Variable,
    ImmutableArray<ExprNode> Subscripts,
    bool IsBareArrayReference,
    SourceSpan Span)
    : ExprNode(Variable.ValueKind, Span, Above(Subscripts));

public abstract record CompiledFormSegment(SourceSpan Span);

public sealed record LiteralFormSegment(string Text, SourceSpan Span)
    : CompiledFormSegment(Span);

public sealed record ValueFormSegment(
    ExprNode Value,
    ExprNode? Width,
    bool LeftAlign,
    SourceSpan Span)
    : CompiledFormSegment(Span);

public sealed record ConditionalFormSegment(
    ExprNode Condition,
    StrFormExpr TrueBranch,
    StrFormExpr? FalseBranch,
    SourceSpan Span)
    : CompiledFormSegment(Span);

public sealed record StrFormExpr(
    ImmutableArray<CompiledFormSegment> Segments,
    SourceSpan Span)
    : ExprNode(VariableValueKind.Str, Span, Above(Segments));

public sealed record BuiltinMethodCallExpr(
    BuiltinMethodSpec Method,
    ImmutableArray<ExprNode?> Arguments,
    SourceSpan Span,
    VariableValueKind? ReturnKindOverride = null,
    MethodOverloadSpec? MatchedOverload = null)
    : ExprNode(ReturnKindOverride ?? Method.ReturnKind, Span, Above(Arguments));

/// <summary>A use of a declared <c>#HPR_FUNC</c> or <c>#HPR_FUNCS</c> inside an expression.</summary>
public sealed record ExtensionCallExpr(
    ExtensionDeclaration Declaration,
    ImmutableArray<ExprNode?> Arguments,
    SourceSpan Span)
    : ExprNode(Declaration.Signature.ReturnKind == ExtensionValueKind.Str ? VariableValueKind.Str : VariableValueKind.Int, Span, Above(Arguments));

public sealed record UserMethodCallExpr(
    string FunctionName,
    int TargetFunctionId,
    VariableValueKind ReturnKind,
    ImmutableArray<ExprNode?> Arguments,
    SourceSpan Span)
    : ExprNode(ReturnKind, Span, Above(Arguments));

/// <summary>
/// The tail of a long chain of left-associative operators. <see cref="First"/> is evaluated, then every step
/// takes the value so far, written as <see cref="ChainValueExpr"/>, as its left operand. A long line of script
/// is then a list and not a tree as deep as the line is long.
/// </summary>
public sealed record ChainExpr(
    ExprNode First,
    List<BinaryExpr> Steps,
    int TallestPart,
    VariableValueKind ValueKind,
    SourceSpan Span)
    : ExprNode(ValueKind, Span, TallestPart + 1);

public sealed record ChainValueExpr(VariableValueKind ValueKind, SourceSpan Span)
    : ExprNode(ValueKind, Span);

public enum CaseMatchKind : byte
{
    Exact = 0,
    RangeTo = 1,
    IsRelational = 2,
}

public sealed record CaseClauseCondition(
    CaseMatchKind Kind,
    ExprNode PrimaryExpr,
    ExprNode? SecondaryExpr = null,
    OperatorKind RelationalOperator = OperatorKind.None);

/// <summary>
/// Represents a statically resolved variable symbol in <see cref="SymbolTable"/>.
/// </summary>
public sealed class ResolvedVariable
{
    public required string Name { get; init; }
    public required int SlotId { get; set; }
    public required VariableValueKind ValueKind { get; init; }
    public required VariableScopeKind Scope { get; init; }
    public required int ArrayRank { get; init; }
    public required ImmutableArray<int> Dimensions { get; set; }
    public bool IsCharaData { get; init; }
    public bool IsSavedata { get; init; }
    public bool IsGlobal { get; init; }
    public bool IsConst { get; init; }
    public bool IsCalc { get; init; }
    public bool IsReadOnly { get; init; }
    public bool IsByRef { get; init; }
    public string? OwnerFunctionName { get; init; }
    public string? AssociatedCsvNameTable { get; init; }

    /// <summary>
    /// Built-in variable seen by a plugin unit: its size, its index names and its contents belong to a game
    /// that is not known at compile time.
    /// </summary>
    public bool IsSetByGame { get; init; }

    /// <summary>Where a <c>#DIM</c> declares it, for errors about the declaration; unset for built-in variables.</summary>
    public SourceSpan DeclaredAt { get; init; }

    public string? DeclaredIn { get; init; }

    /// <summary>One of the engine's own variables, not one that the game declared.</summary>
    public bool IsEngineBuiltin { get; init; }

    /// <summary>
    /// True if this dynamic scalar local is promoted directly to a <see cref="Runtime.CallFrame"/> register.
    /// </summary>
    public bool IsRegisterPromoted { get; set; }

    public ushort PromotedRegisterIndex { get; set; }

    /// <summary>
    /// Compile-time initializers for <c>#DIM</c> / <c>#DIMS</c> (and <c>CONST</c> folding values).
    /// </summary>
    public ImmutableArray<long> DefaultIntValues { get; init; } = [];
    public ImmutableArray<string> DefaultStrValues { get; init; } = [];

    /// <summary>
    /// Compile-time-only runtime initializer expressions for non-CONST <c>FunctionDynamic</c>
    /// <c>#DIM</c>/<c>#DIMS</c> elements that cannot fold at compile time (never serialized into <c>.heb</c>).
    /// </summary>
    public ImmutableArray<ExprNode?> RuntimeInitExprs { get; init; } = [];

    /// <summary>
    /// Compile-time-only deferred initializer token slices for non-CONST <c>FunctionDynamic</c>
    /// <c>#DIM</c>/<c>#DIMS</c> elements referencing symbols bound after Phase 2
    /// (e.g., <c>ARG</c>, <c>ARGS</c>, <c>LOCAL</c>, <c>LOCALS</c>, or forward-declared <c>#FUNCTION</c>s).
    /// Never serialized into <c>.heb</c>.
    /// </summary>
    public ImmutableArray<DeferredRuntimeInitTokens?> DeferredRuntimeInits { get; init; } = [];

    public bool IsScalarZeroDim => !IsCharaData && ArrayRank == 0;

    public VariableSlotDescriptor ToDescriptor() =>
        new(
            SlotId,
            OwnerFunctionName is null ? Name : $"{Name}@{OwnerFunctionName}",
            ValueKind,
            Scope,
            Dimensions,
            IsCharaData,
            IsSavedata,
            IsGlobal,
            IsConst,
            DefaultIntValues,
            DefaultStrValues,
            IsGameDefined: !IsEngineBuiltin);
}

/// <summary>
/// Compile-time-only deferred token slice for a non-CONST <c>FunctionDynamic</c> <c>#DIM</c>/<c>#DIMS</c>
/// initializer element parsed during Phase 4 prologue emission after <c>ARG</c>/<c>LOCAL</c> binding.
/// </summary>
public sealed record DeferredRuntimeInitTokens(
    ImmutableArray<ErbToken> Tokens,
    SourceSpan FallbackSpan,
    string? FilePath,
    string? RawLineText);

/// <summary>
/// Represents a <c>#DEFINE</c> token-replacement macro declared in an <c>.ERH</c> header.
/// </summary>
[method: JsonConstructor]
public sealed record DefineMacroSymbol(
    string Name,
    ImmutableArray<ErbToken> ReplacementTokens,
    SourceSpan DeclarationSpan,
    string Body = "")
{
    public DefineMacroSymbol(
        string Name,
        ImmutableArray<ErbToken> ReplacementTokens,
        SourceSpan DeclarationSpan)
        : this(
            Name,
            ReplacementTokens,
            DeclarationSpan,
            Body: "")
    {
    }

    public void Deconstruct(
        out string Name,
        out ImmutableArray<ErbToken> ReplacementTokens,
        out SourceSpan DeclarationSpan)
    {
        Name = this.Name;
        ReplacementTokens = this.ReplacementTokens;
        DeclarationSpan = this.DeclarationSpan;
    }
}

/// <summary>
/// Represents a <c>#FUNCTION</c> / <c>#FUNCTIONS</c> function reference variable declared in <c>.ERH</c>.
/// </summary>
public sealed record FunctionReferenceSymbol(
    string Name,
    VariableValueKind ReturnKind,
    SourceSpan DeclarationSpan);
