using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;

namespace Hypera.Plugins;

internal sealed record PluginNetworkAccess(ImmutableArray<NetworkPattern> Allowed)
{
    private static readonly FrozenSet<string> OwnHeaders = new[]
    {
        "host", "connection", "content-length", "content-type", "transfer-encoding", "te", "trailer", "upgrade", "expect", "keep-alive",
        "accept-encoding",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public FrozenDictionary<string, ImmutableArray<NetworkPattern>> SecretHosts { get; init; } =
        FrozenDictionary<string, ImmutableArray<NetworkPattern>>.Empty;

    public static PluginNetworkAccess Of(PluginManifest plugin, PluginConfigValues config)
    {
        ImmutableArray<NetworkPattern> Resolve(PluginHosts hosts) =>
        [
            .. hosts.Listed,
            .. hosts.FromConfig.Select(key => NetworkPattern.TryGetAddress(config.Find(plugin.Id, key), out Uri? address)
                ? NetworkPattern.OriginOf(address)
                : null).OfType<NetworkPattern>(),
        ];

        return new(Resolve(plugin.Needs.Network))
        {
            SecretHosts = plugin.Config.Where(static f => f.Kind == PluginConfigKind.Secret)
                .ToFrozenDictionary(static f => f.Key, f => f.Hosts.IsEmpty ? Resolve(plugin.Needs.Network) : Resolve(f.Hosts)),
        };
    }

    public bool MayReach(Uri address) => Allowed.Any(p => p.Matches(address));

    public bool MayReceive(string secretKey, Uri address) =>
        SecretHosts.TryGetValue(secretKey, out ImmutableArray<NetworkPattern> hosts)
        && hosts.Any(p => p.Matches(address));

    public static bool IsHeaderText(string text) => text.All(static c => c is '\t' or (>= ' ' and <= '~'));

    public PluginRefusal? Refuse(HttpRequest request, PluginCallLimits limits, out Uri? address)
    {
        if (!NetworkPattern.TryGetAddress(request.Address, out address))
        {
            return PluginRefusal.Failed("diag.task.bad_address", PluginProblems.Shorten(request.Address));
        }

        if (!MayReach(address))
        {
            return PluginRefusal.Denied("diag.task.not_listed", NetworkPattern.OriginOf(address).ToString());
        }

        if (!IsToken(request.Method) || request.Method is "CONNECT" or "TRACE")
        {
            return PluginRefusal.Failed("diag.task.bad_method", PluginProblems.Shorten(request.Method));
        }

        foreach (PluginHeader header in request.Headers)
        {
            if (!IsToken(header.Name) || !IsHeaderText(header.Value) || IsReserved(header.Name))
            {
                return PluginRefusal.Failed("diag.task.bad_header", PluginProblems.Shorten(header.Name));
            }

            if (header.SecretKey is not { } secret)
            {
                continue;
            }

            if (!SecretHosts.ContainsKey(secret))
            {
                return PluginRefusal.Failed("diag.HPX1149", PluginProblems.Shorten(secret));
            }

            if (!MayReceive(secret, address))
            {
                return PluginRefusal.Denied("diag.task.secret_elsewhere", secret, NetworkPattern.OriginOf(address).ToString());
            }
        }

        return !IsHeaderText(request.ContentType) ? PluginRefusal.Failed("diag.task.bad_header", "Content-Type")
            : Encoding.UTF8.GetByteCount(request.Body ?? string.Empty) > limits.RequestBytes
                ? PluginRefusal.Failed("diag.task.request_too_large", limits.RequestBytes)
            : request.Mode is < PluginAnswerMode.Whole or > PluginAnswerMode.Base64
                ? PluginRefusal.Failed("diag.task.bad_mode", (int)request.Mode)
            : null;
    }

    private static bool IsReserved(string header) =>
        OwnHeaders.Contains(header)
        || header.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase)
        || header.StartsWith("sec-", StringComparison.OrdinalIgnoreCase);

    private static bool IsToken(string text) =>
        text.Length is > 0 and <= 128 && text.All(static c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal));
}
