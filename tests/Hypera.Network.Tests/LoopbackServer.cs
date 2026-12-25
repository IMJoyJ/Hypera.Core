using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Hypera.Network.Tests;

internal sealed record ServerRequest(string Method, string Target, IReadOnlyList<KeyValuePair<string, string>> Headers, string Body)
{
    public string? Header(string name)
    {
        string[] values = [.. Headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(static h => h.Value)];
        return values.Length == 0 ? null : string.Join(",", values);
    }
}

internal sealed class Connection(Stream stream)
{
    public Stream Stream => stream;

    public bool IsDone { get; private set; }

    public void Done() => IsDone = true;

    public Task Send(byte[] bytes) => stream.WriteAsync(bytes).AsTask();

    public Task Send(string text) => Send(Encoding.UTF8.GetBytes(text));

    public Task Reply(string body = "", int status = 200, params string[] headers) => Reply(Encoding.UTF8.GetBytes(body), status, headers);

    public async Task Reply(byte[] body, int status, params string[] headers)
    {
        await Send($"HTTP/1.1 {status} Said\r\n{Lines(headers)}Content-Length: {body.Length}\r\n\r\n");
        await Send(body);
    }

    public Task StartChunked(params string[] headers) =>
        Send($"HTTP/1.1 200 OK\r\n{Lines(headers)}Transfer-Encoding: chunked\r\n\r\n");

    public async Task Chunk(byte[] bytes)
    {
        await Send($"{bytes.Length:x}\r\n");
        await Send(bytes);
        await Send("\r\n");
    }

    public Task Chunk(string text) => Chunk(Encoding.UTF8.GetBytes(text));

    public Task EndChunks() => Send("0\r\n\r\n");

    public async Task WaitForClose()
    {
        var buffer = new byte[1024];
        try
        {
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        }
        catch (IOException)
        {
        }
    }

    public async Task<WebSocket> Upgrade(ServerRequest request)
    {
        byte[] key = Encoding.ASCII.GetBytes(request.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
#pragma warning disable CA5350
        string accept = Convert.ToBase64String(SHA1.HashData(key));
#pragma warning restore CA5350
        await Send($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        Done();
        return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
    }

    private static string Lines(string[] headers) => string.Concat(headers.Select(static h => h + "\r\n"));
}

internal sealed class LoopbackServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly Func<ServerRequest, Connection, Task> _handle;
    private readonly X509Certificate2? _certificate;
    private readonly bool _isSilent;
    private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _connections;

    public LoopbackServer(
        Func<ServerRequest, Connection, Task>? handle = null, X509Certificate2? certificate = null, bool isSilent = false)
    {
        _handle = handle ?? (static (_, c) => c.Reply("ok"));
        _certificate = certificate;
        _isSilent = isSilent;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref _connections);

    public ConcurrentQueue<ServerRequest> Requests { get; } = new();

    public Task Accepted => _accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

    public Task Asked => _asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

    public Task Closed => _closed.Task.WaitAsync(TimeSpan.FromSeconds(3));

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        foreach (TcpClient client in _clients)
        {
            client.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync();
                _clients.Add(client);
                Interlocked.Increment(ref _connections);
                _accepted.TrySetResult();
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            Stream stream = client.GetStream();
            if (_certificate is not null)
            {
                var secure = new SslStream(stream);
                stream = secure;
                await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = SslStreamCertificateContext.Create(_certificate, null, offline: true),
                });
            }

            var connection = new Connection(stream);
            if (_isSilent)
            {
                await connection.WaitForClose();
                return;
            }

            while (!connection.IsDone && await ReadRequestAsync(stream) is { } request)
            {
                Requests.Enqueue(request);
                _asked.TrySetResult();
                await _handle(request, connection);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or WebSocketException
            or System.Security.Authentication.AuthenticationException)
        {
        }
        finally
        {
            _closed.TrySetResult();
            client.Dispose();
        }
    }

    private static async Task<ServerRequest?> ReadRequestAsync(Stream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head is not [.., 13, 10, 13, 10])
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return null;
            }

            head.Add(one[0]);
        }

        string[] lines = Encoding.Latin1.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        KeyValuePair<string, string>[] headers =
        [
            .. lines.Skip(1).Select(static l => KeyValuePair.Create(l[..l.IndexOf(':')], l[(l.IndexOf(':') + 1)..].Trim())),
        ];
        string[] first = lines[0].Split(' ');
        var request = new ServerRequest(first[0], first[1], headers, string.Empty);
        var body = new byte[int.Parse(request.Header("Content-Length") ?? "0", System.Globalization.CultureInfo.InvariantCulture)];
        await stream.ReadExactlyAsync(body);
        return request with { Body = Encoding.UTF8.GetString(body) };
    }
}
