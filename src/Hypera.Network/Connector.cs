using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Hypera.Plugins;

namespace Hypera.Network;

internal sealed class ConnectRefusal(PluginNetworkProblem problem) : Exception
{
    public PluginNetworkProblem Problem => problem;
}

internal sealed class Connector(PluginNetworkOptions options) : DelegatingHandler(Handler(options))
{
    private static readonly HttpRequestOptionsKey<CancellationToken> Caller = new("Hypera.Caller");
    private static readonly HttpRequestOptionsKey<CancellationTokenRegistration> Abandon = new("Hypera.Abandon");

    public static async ValueTask<Stream> DialAsync(IPEndPoint target, CancellationToken cancellationToken)
    {
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(target, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Options.Set(Caller, cancellationToken);
        return base.SendAsync(request, cancellationToken);
    }

    private static SocketsHttpHandler Handler(PluginNetworkOptions options)
    {
        var chain = new X509ChainPolicy
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck,
            VerificationTimeIgnored = true,
        };
        if (options.TrustedRoot is { } root)
        {
            chain.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.CustomTrustStore.Add(root);
        }

        return new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            PreAuthenticate = false,
            Credentials = null,
            ActivityHeadersPropagator = null,
            AutomaticDecompression = DecompressionMethods.All,
            MaxResponseHeadersLength = 64,
            MaxResponseDrainSize = 0,
            ConnectTimeout = options.ConnectTime,
            SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = chain },
            ConnectCallback = (context, cancellationToken) => ConnectAsync(options, context, cancellationToken),
            PlaintextStreamFilter = static (context, _) =>
            {
                if (context.InitialRequestMessage.Options.TryGetValue(Abandon, out CancellationTokenRegistration abandon))
                {
                    abandon.Dispose();
                }

                return ValueTask.FromResult(context.PlaintextStream);
            },
        };
    }

    private static async ValueTask<Stream> ConnectAsync(
        PluginNetworkOptions options, SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        context.InitialRequestMessage.Options.TryGetValue(Caller, out CancellationToken caller);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, caller);
        int port = context.DnsEndPoint.Port;
        IPAddress[] found = await ResolveAsync(options, context.DnsEndPoint.Host, either.Token).ConfigureAwait(false);
        IPAddress[] allowed = [.. found.Where(address => options.Guard.MayConnect(address, port))];
        if (allowed.Length == 0)
        {
            throw new ConnectRefusal(found.Length == 0 ? PluginNetworkProblem.UnknownHost : PluginNetworkProblem.Blocked);
        }

        foreach (IPAddress address in allowed)
        {
            using var share = CancellationTokenSource.CreateLinkedTokenSource(either.Token);
            share.CancelAfter(options.ConnectTime > TimeSpan.Zero ? options.ConnectTime / allowed.Length : Timeout.InfiniteTimeSpan);
            try
            {
                var target = new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, port);
                Stream stream = await options.Dial(target, share.Token).ConfigureAwait(false);
                context.InitialRequestMessage.Options.Set(
                    Abandon, caller.UnsafeRegister(static state => ((Stream)state!).Dispose(), stream));
                return stream;
            }
            catch (Exception exception) when (exception is SocketException or OperationCanceledException && !either.IsCancellationRequested)
            {
            }
        }

        throw new ConnectRefusal(PluginNetworkProblem.Unreachable);
    }

    private static async Task<IPAddress[]> ResolveAsync(PluginNetworkOptions options, string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return [literal];
        }

        try
        {
            return await options.Resolve(host, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConnectRefusal(PluginNetworkProblem.UnknownHost);
        }
    }
}
