using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class TlsTests : IDisposable
{
    private readonly X509Certificate2 _root = TestCertificates.Authority("Hypera test root");

    public void Dispose() => _root.Dispose();

    private static Task Secure(ServerRequest request, Connection c) => request.Header("Upgrade") is null ? c.Reply("secret") : Echo(request, c);

    private static async Task Echo(ServerRequest request, Connection c)
    {
        using WebSocket socket = await c.Upgrade(request);
        var buffer = new byte[100];
        ValueWebSocketReceiveResult got = await socket.ReceiveAsync(buffer.AsMemory(), default);
        await socket.SendAsync(buffer.AsMemory(0, got.Count), WebSocketMessageType.Text, true, default);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
    }

    private static string Script(string scheme) => scheme == "https"
        ? Game.Ask()
        : Game.Script("T = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SEND T\nHPR_WS_SEND T, \"secret\"\nHPR_TASK_NEXT T\nLOCALS = %RESULTS%\n"
            + "HPR_TASK_WAIT T\nPRINTFORML {RESULT} {HPR_HTTP_STATUS(T)} [%LOCALS%] %HPR_TASK_ERROR(T)%");

    [Theory]
    [InlineData("https", "secure.test", true, "3 200 [secret] ")]
    [InlineData("wss", "secure.test", true, "3 101 [secret] ")]
    [InlineData("https", "secure.test", false, "-1 0 [] The connection to https://secure.test:{0} is not secure.")]
    [InlineData("wss", "secure.test", false, "-1 0 [] The connection to https://secure.test:{0} is not secure.")]
    [InlineData("https", "other.test", true, "-1 0 [] The connection to https://other.test:{0} is not secure.")]
    public async Task ACertificate_HasToBeTrusted_AndToNameTheHost(string scheme, string host, bool trusted, string expected)
    {
        using X509Certificate2 certificate = TestCertificates.Server("secure.test", _root);
        await using var server = new LoopbackServer(Secure, certificate);
        PluginNetworkOptions options = Nets.Local with { TrustedRoot = trusted ? _root : null };
        string output = await Game.Run(options, Script(scheme), $"{scheme}://{host}:{server.Port}/", [$"https://{host}:{server.Port}"]);
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, expected, server.Port), output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task ACertificateThatIsNotForServers_IsUntrusted()
    {
        using X509Certificate2 certificate = TestCertificates.Server("secure.test", _root, purpose: "1.3.6.1.5.5.7.3.2");
        await using var server = new LoopbackServer(Secure, certificate);
        string origin = $"https://secure.test:{server.Port}";
        string output = await Game.Run(Nets.Local with { TrustedRoot = _root }, Game.Ask(), origin, [origin]);
        Assert.Equal($"-1 0 [] The connection to {origin} is not secure.", output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task AnExpiredCertificate_IsUntrusted()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 certificate = TestCertificates.Server(
            "secure.test",
            _root,
            notBefore: now.AddDays(-2),
            notAfter: now.AddHours(-1));
        await using var server = new LoopbackServer(Secure, certificate);
        string origin = $"https://secure.test:{server.Port}";
        string output = await Game.Run(Nets.Local with { TrustedRoot = _root }, Game.Ask(), origin, [origin]);
        Assert.Equal($"-1 0 [] The connection to {origin} is not secure.", output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task TheAddressACertificateNamesForItsIssuer_IsNotFetched()
    {
        using X509Certificate2 between = TestCertificates.Authority("Hypera test between", _root);
        await using var elsewhere = new LoopbackServer((_, c) => c.Reply(between.Export(X509ContentType.Cert), 200));
        using X509Certificate2 certificate = TestCertificates.Server("secure.test", between, $"http://127.0.0.1:{elsewhere.Port}/issuer.cer");
        await using var server = new LoopbackServer(Secure, certificate);
        string origin = $"https://secure.test:{server.Port}";
        string output = await Game.Run(Nets.Local with { TrustedRoot = _root }, Game.Ask(), origin, [origin]);
        Assert.StartsWith("-1 0", output, StringComparison.Ordinal);
        Assert.Equal(0, elsewhere.Connections);
    }
}
