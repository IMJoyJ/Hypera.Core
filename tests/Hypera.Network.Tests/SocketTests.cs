using System.Net.WebSockets;
using System.Text;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class SocketTests
{
    private const string Japanese = "\u65E5\u672C\u8A9E";

    private static Game Open(PluginNetwork network, LoopbackServer server, string body) => new(
        network.For(static (_, _) => "canary-7f3a9"),
        Game.Script("T = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SECRET T, \"X-Key\", \"\", \"apiKey\"\nHPR_HTTP_SEND T\n" + body),
        $"ws://api.test:{server.Port}/talk",
        [$"http://api.test:{server.Port}"]);

    private static async Task<string> Read(WebSocket socket)
    {
        var buffer = new byte[1000];
        WebSocketReceiveResult got = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), default);
        return got.MessageType == WebSocketMessageType.Close
            ? "close " + got.CloseStatus
            : Encoding.UTF8.GetString(buffer, 0, got.Count);
    }

    private static Task Say(WebSocket socket, byte[] bytes, WebSocketMessageType type = WebSocketMessageType.Text, bool isEnd = true) =>
        socket.SendAsync(bytes.AsMemory(), type, isEnd, default).AsTask();

    [Fact]
    public async Task ASocket_EchoesText_JoinsFrames_PassesBytes_AndClosesWithAHandshake()
    {
        var last = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackServer(async (request, c) =>
        {
            using WebSocket socket = await c.Upgrade(request);
            await Say(socket, Encoding.UTF8.GetBytes(await Read(socket)));
            byte[] text = Encoding.UTF8.GetBytes(Japanese);
            await Say(socket, text[..4], isEnd: false);
            await Say(socket, text[4..]);
            await Say(socket, [1, 2], WebSocketMessageType.Binary, isEnd: false);
            await Say(socket, [3], WebSocketMessageType.Binary);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
            last.SetResult(await Read(socket));
        });
        using var network = new PluginNetwork(Nets.Local);
        using Game game = Open(network, server, $"HPR_WS_SEND T, \"{Japanese} hello\"\n"
            + "REPEAT 4\nHPR_TASK_NEXT T\nPRINTFORML {RESULT} %RESULTS% %RESULTS:1%\nREND\n"
            + "HPR_TASK_WAIT T\nPRINTFORML {RESULT} {HPR_HTTP_STATUS(T)}");
        Assert.Equal(
            $"1 {Japanese} hello text\n1 {Japanese} text\n1 AQID binary\n0  \n3 101",
            await game.Finish());
        Assert.Equal("close NormalClosure", await last.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        ServerRequest request = Assert.Single(server.Requests);
        Assert.Equal(("canary-7f3a9", "Hypera"), (request.Header("X-Key"), request.Header("User-Agent")));
    }

    [Fact]
    public async Task BytesGoOut_AsTheyCameIn()
    {
        await using var server = new LoopbackServer(async (request, c) =>
        {
            using WebSocket socket = await c.Upgrade(request);
            byte[] bytes = [0, 255, 254, 10, 13];
            await Say(socket, bytes, WebSocketMessageType.Binary);
            var buffer = new byte[100];
            foreach (WebSocketMessageType expected in new[] { WebSocketMessageType.Binary, WebSocketMessageType.Text, WebSocketMessageType.Binary })
            {
                WebSocketReceiveResult got = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), default);
                await Say(socket, Encoding.UTF8.GetBytes($"{got.MessageType == expected} {Convert.ToHexString(buffer, 0, got.Count)}"));
            }
        });
        using var network = new PluginNetwork(Nets.Local);
        using Game game = Open(network, server, "HPR_TASK_NEXT T\nHPR_WS_SEND T, RESULTS, RESULTS:1\nHPR_WS_SEND T, RESULTS\nHPR_WS_SEND T, \"\", \"BINARY\"\n"
            + "REPEAT 3\nHPR_TASK_NEXT T\nPRINTFORML %RESULTS%\nREND");
        Assert.Equal($"True 00FFFE0A0D\nTrue {Convert.ToHexString("AP/+Cg0="u8)}\nTrue ", await game.Finish());
    }

    [Theory]
    [InlineData("\"AQID\", \"bytes\"", "bytes")]
    [InlineData("\"no Base64!\", \"binary\"", "Base64")]
    public async Task AMessageThatCannotBeSent_IsAnErrorOfTheScript(string message, string said)
    {
        await using var server = new LoopbackServer(static async (request, c) => (await c.Upgrade(request)).Dispose());
        using var network = new PluginNetwork(Nets.Local);
        using Game game = Open(network, server, $"HPR_WS_SEND T, {message}");
        Assert.Contains(said, (await Assert.ThrowsAnyAsync<Exception>(game.Finish)).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASocketThatTheScriptCancels_IsClosed()
    {
        await using var server = new LoopbackServer(async (request, c) =>
        {
            using WebSocket socket = await c.Upgrade(request);
            await Say(socket, "hi"u8.ToArray());
            await c.WaitForClose();
        });
        using var network = new PluginNetwork(Nets.Local);
        using Game game = Open(network, server, "HPR_TASK_NEXT T\nHPR_TASK_CANCEL T\nHPR_TASK_WAIT T\nPRINTFORML {RESULT}");
        Assert.Equal("-4", await game.Finish());
        await server.Closed;
    }

    [Fact]
    public async Task ASocketThatDropsWithoutClosing_IsBroken()
    {
        await using var server = new LoopbackServer(async (request, c) => (await c.Upgrade(request)).Dispose());
        using var network = new PluginNetwork(Nets.Local);
        using Game game = Open(network, server, "HPR_TASK_WAIT T\nPRINTFORML {RESULT} {HPR_HTTP_STATUS(T)}");
        Assert.Equal("-1 101", await game.Finish());
    }

    [Theory]
    [InlineData(401)]
    [InlineData(302)]
    [InlineData(200)]
    public async Task ARefusedHandshake_TellsTheStatusAndTheHeaders(int status)
    {
        await using var server = new LoopbackServer((_, c) => c.Reply("no", status, "X-Why: because", "Location: /elsewhere"));
        using var network = new PluginNetwork(Nets.Local);
        using Game game = Open(network, server, "HPR_TASK_WAIT T\nPRINTFORML {RESULT} {HPR_HTTP_STATUS(T)} %HPR_HTTP_GETHEADER(T, \"x-why\")% [%HPR_TASK_TEXT(T)%]");
        Assert.Equal($"3 {status} because []", await game.Finish());
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ASocketAnswerThatIsTooLarge_IsStopped()
    {
        await using var server = new LoopbackServer(async (request, c) =>
        {
            using WebSocket socket = await c.Upgrade(request);
            while (true)
            {
                await Say(socket, new byte[1000], isEnd: false);
            }
        });
        using var network = new PluginNetwork(Nets.Local);
        using var game = new Game(
            network.For(), Game.Ask(), $"ws://api.test:{server.Port}/", [$"http://api.test:{server.Port}"], limits: new() { AnswerBytes = 4000 });
        Assert.StartsWith("-6 101", await game.Finish(), StringComparison.Ordinal);
        await server.Closed;
    }
}
