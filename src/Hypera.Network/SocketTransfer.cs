using System.Net;
using System.Net.WebSockets;
using Hypera.Plugins;

namespace Hypera.Network;

internal static class SocketTransfer
{
    public static async Task RunAsync(
        HttpMessageInvoker invoker, string userAgent, PluginExchange exchange, Func<string, string?> secretOf, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        SetHeaders(socket.Options, userAgent, exchange.GetHeaders(secretOf));
        try
        {
            await socket.ConnectAsync(exchange.Address, invoker, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is not (0 or HttpStatusCode.SwitchingProtocols)
            && !cancellationToken.IsCancellationRequested)
        {
            exchange.Started((int)socket.HttpStatusCode, Pairs(socket.HttpResponseHeaders));
            return;
        }

        exchange.Started((int)HttpStatusCode.SwitchingProtocols, Pairs(socket.HttpResponseHeaders));
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sending = SendAsync(socket, exchange, waiting.Token, cancellationToken);
        bool isClosedByServer = false;
        try
        {
            await ReceiveAsync(socket, exchange, cancellationToken).ConfigureAwait(false);
            isClosedByServer = true;
        }
        finally
        {
            await waiting.CancelAsync().ConfigureAwait(false);
            if (!isClosedByServer)
            {
                socket.Abort();
            }

            await sending.ConfigureAwait(false);
        }

        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
        }
    }

    private static async Task SendAsync(
        ClientWebSocket socket, PluginExchange exchange, CancellationToken waiting, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (PluginSocketMessage message in exchange.GetMessagesToSend(waiting).ConfigureAwait(false))
            {
                WebSocketMessageType type = message.IsText ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
                await socket.SendAsync(message.Data, type, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            socket.Abort();
        }
    }

    private static async Task ReceiveAsync(ClientWebSocket socket, PluginExchange exchange, CancellationToken cancellationToken)
    {
        var buffer = new byte[8 * 1024];
        while (true)
        {
            ValueWebSocketReceiveResult piece = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (piece.MessageType == WebSocketMessageType.Close)
            {
                return;
            }

            exchange.ReceiveMessage(buffer.AsSpan(0, piece.Count), piece.MessageType == WebSocketMessageType.Text, piece.EndOfMessage);
        }
    }

    private static void SetHeaders(ClientWebSocketOptions options, string userAgent, IEnumerable<KeyValuePair<string, string>> headers)
    {
        var all = headers.ToLookup(static h => h.Key, static h => h.Value, StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, string> header in all)
        {
            string separator = header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ";
            options.SetRequestHeader(header.Key, string.Join(separator, header));
        }

        if (!all.Contains("User-Agent"))
        {
            options.SetRequestHeader("User-Agent", userAgent);
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> Pairs(IReadOnlyDictionary<string, IEnumerable<string>>? headers) =>
        from header in headers ?? new Dictionary<string, IEnumerable<string>>()
        from value in header.Value
        select KeyValuePair.Create(header.Key, value);
}
