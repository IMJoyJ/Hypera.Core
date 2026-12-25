using System.Collections.Immutable;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

public enum PluginTrustState : byte
{
    Unsigned = 0,
    Verified = 1,
    UntrustedKey = 2,
    Revoked = 3,
    Tampered = 4,
    Unverifiable = 5,
}

public sealed record PluginAuthor(string Id, string Name, ImmutableArray<string> Namespaces);

public enum PluginRevocationKind : byte
{
    Key = 0,
    Package = 1,
    Code = 2,
}

public sealed record PluginRevocation(PluginRevocationKind Kind, string Value, string Reason)
{
    public DateTimeOffset? RevokedAt { get; init; }

    public string? Note { get; init; }

    public string? ReplacedBy { get; init; }
}

public sealed record PluginTrust(PluginTrustState State)
{
    public Diagnostic? Reason { get; init; }

    public PluginAuthor? Author { get; init; }

    public PluginRevocation? Revocation { get; init; }

    public ImmutableArray<string> ForeignIds { get; init; }

    public bool MustNotRun => State is PluginTrustState.Revoked or PluginTrustState.Tampered;

    public static PluginTrust WithoutTrustData(PluginPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return (package.Signature is null ? Unsigned(package) : Unverifiable(package)) with { ForeignIds = OtherIdsOf(package) };
    }

    internal static PluginTrust Of(PluginPackage package, PluginPolicy policy)
    {
        PluginTrust trust = policy.Trust?.Evaluate(package) ?? WithoutTrustData(package);
        return trust with
        {
            Reason = trust.Reason ?? (trust.State == PluginTrustState.Verified ? null : UsualReason(package, trust.State)),
            ForeignIds = trust.ForeignIds.IsDefault ? OtherIdsOf(package) : trust.ForeignIds,
        };
    }

    internal static ImmutableArray<string> OtherIdsOf(PluginPackage package) =>
        [.. package.Manifest.Replaces.Select(static r => r.Id).Append(package.Manifest.State).Distinct().Where(id => id != package.Id)];

    internal bool IsRefusedBy(PluginPolicy policy) => MustNotRun || (policy.RequireVerified && State != PluginTrustState.Verified);

    internal Diagnostic? Refusal(PluginPolicy policy) => IsRefusedBy(policy) ? Reason : null;

    private static Diagnostic? UsualReason(PluginPackage package, PluginTrustState state) => state switch
    {
        PluginTrustState.Unsigned => Unsigned(package).Reason,
        PluginTrustState.Tampered => Tampered(package).Reason,
        PluginTrustState.UntrustedKey => UnknownKey(package).Reason,
        PluginTrustState.Unverifiable => Unverifiable(package).Reason,
        _ => Revoked(package, new(PluginRevocationKind.Package, package.PackageDigest, "policy")).Reason,
    };

    internal static PluginTrust Unsigned(PluginPackage package) => new(PluginTrustState.Unsigned)
    {
        Reason = Problem(package, "HPX1304", "'{0}' is not signed, so nobody vouches for it."),
    };

    internal static PluginTrust Unverifiable(PluginPackage package) => new(PluginTrustState.Unverifiable)
    {
        Reason = Problem(package, "HPX1305", "'{0}' is signed, but the key that could prove it is not at hand."),
    };

    internal static PluginTrust Tampered(PluginPackage package) => new(PluginTrustState.Tampered)
    {
        Reason = Problem(package, "HPX1302", "'{0}' was changed after it was signed, so it must not run."),
    };

    internal static PluginTrust UnknownKey(PluginPackage package) => new(PluginTrustState.UntrustedKey)
    {
        Reason = Problem(package, "HPX1303", "'{0}' is signed with a key that the trust data does not know."),
    };

    internal static PluginTrust ForeignId(PluginPackage package, PluginAuthor author) => new(PluginTrustState.UntrustedKey)
    {
        Author = author,
        Reason = Problem(package, "HPX1303", "'{0}' is signed by '{1}', who may not publish plugins with this id.", author.Name)
            with { MessageKey = "diag.HPX1303.Id" },
    };

    internal static PluginTrust Revoked(PluginPackage package, PluginRevocation revocation) => new(PluginTrustState.Revoked)
    {
        Revocation = revocation,
        Reason = revocation.Kind == PluginRevocationKind.Key
            ? Problem(package, "HPX1301", "The key that signed '{0}' was revoked, so it must not run: {1}", revocation.Note ?? revocation.Reason)
                with { MessageKey = "diag.HPX1301.Key" }
            : Problem(package, "HPX1301", "'{0}' was revoked, so it must not run: {1}", revocation.Note ?? revocation.Reason),
    };

    private static Diagnostic Problem(PluginPackage package, string code, string format, params ReadOnlySpan<string> args) =>
        PluginProblems.Warning(code, package.Location, format, [package.Id, .. args]);
}

public interface IPluginTrustProvider
{
    PluginTrust Evaluate(PluginPackage package);
}
