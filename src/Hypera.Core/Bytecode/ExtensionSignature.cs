using System.Collections.Immutable;

namespace Hypera.Bytecode;

/// <summary>
/// Type of an extension instruction parameter or return value.
/// </summary>
public enum ExtensionValueKind : byte
{
    None = 0,
    Int = 1,
    Str = 2,
    IntRef = 3,
    StrRef = 4,
}

/// <summary>
/// One declared parameter of an extension instruction. <paramref name="Name"/> is informational only and
/// does not take part in equality.
/// </summary>
public readonly record struct ExtensionParameter(ExtensionValueKind Kind, bool IsOptional, string? Name = null)
{
    public bool Equals(ExtensionParameter other) => Kind == other.Kind && IsOptional == other.IsOptional;

    public override int GetHashCode() => HashCode.Combine(Kind, IsOptional);
}

/// <summary>
/// An extension instruction that a game declares. <c>CallExtension</c> refers to it by its position in
/// <see cref="BytecodeModule.ExtensionImports"/>.
/// </summary>
/// <param name="Signature">The declared call shape.</param>
/// <param name="IsUsed">The game's code uses the instruction directly; otherwise it is only declared.</param>
/// <param name="IsForm">
/// The game writes the last argument as <c>FORM</c> text. It has no influence on which plugin fits. It is recorded
/// because a package without source has no declarations left, and the side console still has to parse the line.
/// </param>
public sealed record ExtensionImport(ExtensionSignature Signature, bool IsUsed, bool IsForm = false);

/// <summary>
/// Call shape of an instruction that a game imports, or that a plugin provides.
/// </summary>
/// <param name="Name">Instruction name, compared without regard to case.</param>
/// <param name="ReturnKind"><see cref="ExtensionValueKind.None"/> for a statement instruction.</param>
/// <param name="Parameters">Declared parameters; optional ones only at the end.</param>
/// <param name="IsVariadic">
/// The last parameter repeats without limit. Its <see cref="ExtensionParameter.IsOptional"/> says whether
/// zero arguments are accepted in its place (<c>INT...</c> is an optional tail).
/// </param>
public sealed record ExtensionSignature(
    string Name,
    ExtensionValueKind ReturnKind,
    ImmutableArray<ExtensionParameter> Parameters,
    bool IsVariadic)
{
    public int MinArguments => Parameters.IsDefaultOrEmpty ? 0 : Parameters.Count(p => !p.IsOptional);

    /// <summary><see langword="null"/> when <see cref="IsVariadic"/>.</summary>
    public int? MaxArguments => IsVariadic ? null : DeclaredCount;

    private int DeclaredCount => Parameters.IsDefaultOrEmpty ? 0 : Parameters.Length;

    /// <summary>
    /// Returns whether <paramref name="provider"/> accepts every call that this declaration allows: same name
    /// and return type, every argument count within the provider's range, and the same type at every position.
    /// </summary>
    public bool CanBeServedBy(ExtensionSignature provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if ((IsVariadic && DeclaredCount == 0) || (provider.IsVariadic && provider.DeclaredCount == 0))
        {
            return false; // Malformed: there is no parameter to repeat.
        }

        if (!string.Equals(Name, provider.Name, StringComparison.OrdinalIgnoreCase)
            || ReturnKind != provider.ReturnKind
            || MinArguments < provider.MinArguments
            || (provider.MaxArguments is int providerMax && (MaxArguments is not int max || max > providerMax)))
        {
            return false;
        }

        // Past both declared lengths the kinds only repeat the variadic tails, so these positions are enough.
        int positions = IsVariadic ? Math.Max(DeclaredCount, provider.DeclaredCount) : DeclaredCount;
        for (int i = 0; i < positions; i++)
        {
            if (KindAt(i) != provider.KindAt(i))
            {
                return false;
            }
        }

        return true;
    }

    private ExtensionValueKind KindAt(int position) => Parameters[Math.Min(position, Parameters.Length - 1)].Kind;

    public bool Equals(ExtensionSignature? other) =>
        other is not null
        && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase)
        && ReturnKind == other.ReturnKind
        && IsVariadic == other.IsVariadic
        && Parameters.AsSpan().SequenceEqual(other.Parameters.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name, StringComparer.OrdinalIgnoreCase);
        hash.Add(ReturnKind);
        hash.Add(IsVariadic);
        foreach (ExtensionParameter parameter in Parameters.AsSpan())
        {
            hash.Add(parameter);
        }

        return hash.ToHashCode();
    }
}
