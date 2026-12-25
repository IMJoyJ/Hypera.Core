using System.Net;
using System.Security.Cryptography.X509Certificates;
using Hypera.Plugins;

namespace Hypera.Network;

public sealed record PluginNetworkOptions
{
    public NetworkGuard Guard { get; init; } = NetworkGuard.PublicOnly;

    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } =
        static (host, cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken);

    public TimeSpan ConnectTime { get; init; } = TimeSpan.FromSeconds(15);

    public string UserAgent { get; init; } = "Hypera";

    internal X509Certificate2? TrustedRoot { get; init; }

    internal Func<IPEndPoint, CancellationToken, ValueTask<Stream>> Dial { get; init; } = Connector.DialAsync;
}
