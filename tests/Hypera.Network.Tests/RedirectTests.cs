using System.Net;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class RedirectTests
{
    private const string Secret = "canary-7f3a9";

    private static readonly PluginNetworkOptions Options = Nets.Local with
    {
        Resolve = static (host, _) => Task.FromResult(new[] { host == "private.test" ? IPAddress.Parse("10.0.0.1") : IPAddress.Loopback }),
    };

    private static async Task<string> Run(LoopbackServer server, string script)
    {
        string[] listed = [.. new[] { "api", "other", "private" }.Select(h => $"http://{h}.test:{server.Port}")];
        return await Game.Run(
            Options, script, listed[0] + "/start", listed, static (_, _) => Secret, secretHosts: [listed[0]]);
    }

    private static LoopbackServer Sending(int status, Func<int, string> location) => new((request, c) =>
        request.Target == "/start"
            ? c.Reply("moved", status, "Location: " + location(((IPEndPoint)((System.Net.Sockets.NetworkStream)c.Stream).Socket.LocalEndPoint!).Port))
            : c.Reply("there"));

    private const string Loaded =
        "HPR_HTTP_BODY T, \"body\"\nHPR_HTTP_HEADER T, \"Authorization\", \"plain\"\nHPR_HTTP_SECRET T, \"X-Key\", \"\", \"apiKey\"";

    [Theory]
    [InlineData(307, "api", "POST", "body", true)]
    [InlineData(308, "other", "POST", "body", false)]
    [InlineData(303, "api", "GET", "", true)]
    [InlineData(302, "other", "GET", "", false)]
    public async Task ARedirect_IsFollowed_WithoutSecretsForAnotherHost(int status, string host, string method, string body, bool keeps)
    {
        await using LoopbackServer server = Sending(status, port => $"http://{host}.test:{port}/next");
        Assert.Equal("3 200 [there] ", await Run(server, Game.Ask(Loaded, "POST")));
        ServerRequest next = server.Requests.Last();
        Assert.Equal(
            (method, body, $"{host}.test:{server.Port}", keeps ? Secret : null, keeps ? "plain" : null),
            (next.Method, next.Body, next.Header("Host"), next.Header("X-Key"), next.Header("Authorization")));
    }

    [Theory]
    [InlineData("http://private.test:{0}/next", "-2 0", "Plugins may not reach")]
    [InlineData("http://evil.test:{0}/next", "-2 0", "does not list it")]
    [InlineData("http://127.0.0.1:{0}/next", "-2 0", "does not list it")]
    [InlineData("/start", "-1 0", "redirected the call more than 5 times")]
    public async Task ARedirectThatMayNotBeFollowed_EndsTheCall(string location, string state, string said)
    {
        await using var server = new LoopbackServer();
        await using LoopbackServer first = Sending(302, port => string.Format(System.Globalization.CultureInfo.InvariantCulture, location, port));
        string output = (await Run(first, Game.Ask(Loaded))).ReplaceLineEndings("");
        Assert.StartsWith(state, output, StringComparison.Ordinal);
        Assert.Contains(said, output, StringComparison.Ordinal);
        Assert.Equal(location == "/start" ? 6 : 1, first.Requests.Count);
    }

    [Fact]
    public void ASecretThatIsEmpty_IsNotThere()
    {
        using var network = new PluginNetwork();
        var game = network.For(static (plugin, key) => plugin == "p" && key == "full" ? "x" : key == "empty" ? "" : null);
        Assert.Equal(
            (true, false, false, false),
            (game.HasSecret("p", "full"), game.HasSecret("p", "empty"), game.HasSecret("q", "full"), network.For().HasSecret("p", "full")));
    }
}
