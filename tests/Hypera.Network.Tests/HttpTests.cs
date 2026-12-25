using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class HttpTests
{
    private const string Japanese = "\u65E5\u672C\u8A9E";

    private static string Url(LoopbackServer server, string path = "/a") => $"http://api.test:{server.Port}{path}";

    private static string[] Listed(LoopbackServer server) => [$"http://api.test:{server.Port}"];

    private static Task<string> Run(LoopbackServer server, string script) =>
        Game.Run(Nets.Local, script, Url(server), Listed(server));

    [Fact]
    public async Task AGet_SendsTheHeaders_AndReturnsStatusAndText()
    {
        await using var server = new LoopbackServer((_, c) => c.Reply(Japanese, 418, "X-Kind: tea", "X-Kind: pot"));
        string output = await Run(server, Game.Script(
            "T = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_HEADER T, \"X-One\", \"1\"\nHPR_HTTP_HEADER T, \"Content-Language\", \"ja\"\n"
            + "HPR_HTTP_SEND T\nHPR_TASK_WAIT T\nPRINTFORML {RESULT} {HPR_HTTP_STATUS(T)} [%HPR_TASK_TEXT(T)%]\n"
            + "PRINTFORML %HPR_HTTP_GETHEADER(T, \"x-kind\")%\nPRINTFORML %HPR_HTTP_GETHEADER(T, \"content-length\")%"));
        Assert.Equal($"3 418 [{Japanese}]\ntea, pot\n9", output);
        ServerRequest request = Assert.Single(server.Requests);
        Assert.Equal(("GET", "/a", "1", "ja", "Hypera"), (request.Method, request.Target, request.Header("X-One"),
            request.Header("Content-Language"), request.Header("User-Agent")));
        Assert.Equal($"api.test:{server.Port}", request.Header("Host"));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("GET")]
    public async Task ABody_IsSentAsUtf8_WithItsContentType(string method)
    {
        await using var server = new LoopbackServer();
        await Run(server, Game.Ask($"HPR_HTTP_BODY T, \"{Japanese}\"\nHPR_HTTP_HEADER T, \"User-Agent\", \"mine\"", method));
        ServerRequest request = Assert.Single(server.Requests);
        Assert.Equal(
            (method, Japanese, "application/json; charset=utf-8", "mine"),
            (request.Method, request.Body, request.Header("Content-Type"), request.Header("User-Agent")));
    }

    [Theory]
    [InlineData(1, "one", "two", "|")]
    [InlineData(2, "data: one\n\n", "event: tick\nid: 7\ndata: two\n\n", "tick|7")]
    public async Task Pieces_Arrive_BeforeTheAnswerHasEnded(int mode, string first, string second, string extra)
    {
        var goOn = new TaskCompletionSource();
        await using var server = new LoopbackServer(async (_, c) =>
        {
            await c.StartChunked("Content-Type: text/event-stream");
            await c.Chunk(first);
            await goOn.Task;
            await c.Chunk(second);
            await c.EndChunks();
        });
        using var network = new PluginNetwork(Nets.Local);
        using var game = new Game(
            network.For(),
            Game.Script($"T = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SEND T, {mode}\nHPR_TASK_NEXT T\nPRINTFORML a %RESULTS%\n"
                + "HPR_TASK_NEXT T\nPRINTFORML b %RESULTS% %RESULTS:1%|%RESULTS:2%\nHPR_TASK_WAIT T\nPRINTFORML {RESULT}"),
            Url(server),
            Listed(server));
        await game.Until(() => game.Output.Contains("a one", StringComparison.Ordinal));
        Assert.DoesNotContain("two", game.Output, StringComparison.Ordinal);
        goOn.SetResult();
        string output = await game.Finish();
        Assert.Contains($"b two {(extra == "|" ? "|" : extra)}", output, StringComparison.Ordinal);
        Assert.EndsWith("\n3", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Base64Mode_KeepsTheBytes()
    {
        await using var server = new LoopbackServer((_, c) => c.Reply([0, 255, 1], 200));
        Assert.Equal("3 200 [AP8B] ", await Run(server, Game.Ask(mode: 3)));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public async Task ACompressedAnswer_IsUnpacked(string encoding)
    {
        await using var server = new LoopbackServer((_, c) => c.Reply(Packed(encoding, Encoding.UTF8.GetBytes(Japanese)), 200, "Content-Encoding: " + encoding));
        Assert.Equal($"3 200 [{Japanese}] ", await Run(server, Game.Ask()));
        Assert.Contains(encoding, Assert.Single(server.Requests).Header("Accept-Encoding"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChunkedAnswer_IsPutTogether_EvenInsideACharacter()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Japanese);
        await using var server = new LoopbackServer(async (_, c) =>
        {
            await c.StartChunked();
            foreach (byte b in bytes)
            {
                await c.Chunk([b]);
            }

            await c.EndChunks();
        });
        Assert.Equal($"3 200 [{Japanese}] ", await Run(server, Game.Ask()));
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nshort")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nshort\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: 4\r\n\r\nnope")]
    [InlineData("SSH-2.0-nothing\r\n\r\n")]
    [InlineData("")]
    public async Task AnAnswerThatIsCutOffOrCannotBeRead_IsBroken(string answer)
    {
        await using var server = new LoopbackServer(async (_, c) =>
        {
            await c.Send(answer);
            c.Done();
        });
        string output = await Run(server, Game.Ask());
        Assert.StartsWith("-1 ", output, StringComparison.Ordinal);
        Assert.EndsWith($"The answer of http://api.test:{server.Port} ended too early or cannot be read.", output.ReplaceLineEndings(""), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoreThan64KBOfHeaders_IsBroken()
    {
        await using var server = new LoopbackServer((_, c) => c.Reply("", 200, "X-Long: " + new string('a', 66 * 1024)));
        Assert.StartsWith("-1 0", await Run(server, Game.Ask()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CookiesAndCredentials_AreNeverKeptOrSent()
    {
        await using var server = new LoopbackServer((_, c) =>
            c.Reply("", 401, "Set-Cookie: session=1", "WWW-Authenticate: Negotiate", "WWW-Authenticate: Basic realm=x"));
        using var network = new PluginNetwork(Nets.Local);
        for (int call = 0; call < 2; call++)
        {
            using var game = new Game(network.For(), Game.Ask(), Url(server), Listed(server));
            Assert.StartsWith("3 401", await game.Finish(), StringComparison.Ordinal);
        }

        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, static r => Assert.Equal((null, null), (r.Header("Cookie"), r.Header("Authorization"))));
    }

    [Fact]
    public async Task NoTracingHeader_IsAdded()
    {
        await using var server = new LoopbackServer();
        using var activity = new Activity("host");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();
        await Run(server, Game.Ask());
        ServerRequest request = Assert.Single(server.Requests);
        Assert.Equal((null, null, null), (request.Header("traceparent"), request.Header("Request-Id"), request.Header("baggage")));
    }

    [Fact]
    public async Task AltSvc_IsNotFollowed()
    {
        await using var server = new LoopbackServer((_, c) => c.Reply("tcp", 200, "Alt-Svc: h3=\":443\"; ma=60"));
        using var network = new PluginNetwork(Nets.Local);
        for (int call = 0; call < 2; call++)
        {
            using var game = new Game(network.For(), Game.Ask(), Url(server), Listed(server));
            Assert.Equal("3 200 [tcp] ", await game.Finish());
        }

        Assert.Equal((2, 1), (server.Requests.Count, server.Connections));
    }

    private static byte[] Packed(string encoding, byte[] bytes)
    {
        using var output = new MemoryStream();
        using (Stream packer = encoding switch
        {
            "gzip" => new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true),
            "deflate" => new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true),
            _ => new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true),
        })
        {
            packer.Write(bytes);
        }

        return output.ToArray();
    }
}
