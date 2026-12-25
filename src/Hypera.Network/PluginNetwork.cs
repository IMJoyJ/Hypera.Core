using System.Security.Authentication;
using Hypera.Plugins;

namespace Hypera.Network;

public sealed class PluginNetwork : IDisposable
{
    private readonly HttpMessageInvoker _invoker;
    private readonly string _userAgent;

    public PluginNetwork(PluginNetworkOptions? options = null)
    {
        options ??= new();
        _userAgent = options.UserAgent;
        _invoker = new(new Connector(options));
    }

    public IPluginNetwork For(Func<string, string, string?>? secretOf = null) => new Game(this, secretOf);

    public void Dispose() => _invoker.Dispose();

    private static PluginNetworkProblem ProblemOf(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            switch (exception)
            {
                case ConnectRefusal refusal:
                    return refusal.Problem;
                case AuthenticationException:
                    return PluginNetworkProblem.Untrusted;
                case TimeoutException or OperationCanceledException:
                    return PluginNetworkProblem.Unreachable;
            }
        }

        return PluginNetworkProblem.Broken;
    }

    private sealed class Game(PluginNetwork network, Func<string, string, string?>? secretOf) : IPluginNetwork
    {
        public bool HasSecret(string pluginId, string key) => SecretOf(pluginId, key) is not null;

        public async Task SendAsync(PluginExchange exchange, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(exchange);
            string? Secret(string key) => SecretOf(exchange.PluginId, key);
            try
            {
                await (exchange.IsSocket
                    ? SocketTransfer.RunAsync(network._invoker, network._userAgent, exchange, Secret, cancellationToken)
                    : HttpTransfer.RunAsync(network._invoker, network._userAgent, exchange, Secret, cancellationToken))
                    .ConfigureAwait(false);
            }
            catch (PluginCallException)
            {
                throw;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception exception)
            {
                throw exchange.Failure(ProblemOf(exception));
            }
        }

        private string? SecretOf(string pluginId, string key) =>
            secretOf?.Invoke(pluginId, key) is { Length: > 0 } secret ? secret : null;
    }
}
