using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class AddressTests
{
    private readonly ConcurrentQueue<IPEndPoint> _dialed = new();
    private int _resolved;

    private PluginNetworkOptions Options(NetworkGuard guard, params string[] addresses) => new()
    {
        Guard = guard,
        Resolve = (_, _) =>
        {
            int turn = Interlocked.Increment(ref _resolved);
            return Task.FromResult(addresses.Select(a => IPAddress.Parse(a.Split(';')[Math.Min(turn, a.Split(';').Length) - 1])).ToArray());
        },
        Dial = (target, cancellationToken) =>
        {
            _dialed.Enqueue(target);
            return IPAddress.IsLoopback(target.Address) && target.Address.ToString() != "127.0.0.2"
                ? Connector.DialAsync(target, cancellationToken)
                : throw new SocketException((int)SocketError.ConnectionRefused);
        },
    };

    private static async Task<string> Run(PluginNetworkOptions options, LoopbackServer server, string host = "api.test")
    {
        string origin = $"http://{host}:{server.Port}";
        return await Game.Run(options, Game.Ask(), origin + "/", [origin]);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("0.0.0.0")]
    public async Task AName_ThatLeadsToABlockedAddress_IsNotConnected(string address)
    {
        await using var server = new LoopbackServer();
        string output = await Run(Options(NetworkGuard.PublicOnly, address), server);
        Assert.StartsWith("-2 0 [] Plugins may not reach", output, StringComparison.Ordinal);
        Assert.Equal((0, 0), (server.Connections, _dialed.Count));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("0.0.0.0")]
    [InlineData("2130706433")]
    public async Task ABlockedAddressWrittenOut_IsNotConnected(string host)
    {
        await using var server = new LoopbackServer();
        string output = await Run(Options(NetworkGuard.PublicOnly), server, host);
        Assert.StartsWith("-2 0", output, StringComparison.Ordinal);
        Assert.Equal((0, 0, 0), (server.Connections, _dialed.Count, _resolved));
    }

    [Fact]
    public async Task ANameThatChangesItsAddress_GetsOnlyTheOneThatWasChecked()
    {
        await using var server = new LoopbackServer();
        PluginNetworkOptions options = Options(NetworkGuard.PublicOnly, "93.184.215.14;127.0.0.1");
        using var network = new PluginNetwork(options);
        string origin = $"http://api.test:{server.Port}";
        foreach (string expected in new[] { "-1 0", "-2 0" })
        {
            using var game = new Game(network.For(), Game.Ask(), origin + "/", [origin]);
            Assert.StartsWith(expected, await game.Finish(), StringComparison.Ordinal);
        }

        Assert.Equal(new IPEndPoint(IPAddress.Parse("93.184.215.14"), server.Port), Assert.Single(_dialed));
        Assert.Equal((0, 2), (server.Connections, _resolved));
    }

    [Fact]
    public async Task AConnectionThatIsKept_IsNotResolvedAgain()
    {
        await using var server = new LoopbackServer();
        using var network = new PluginNetwork(Options(Nets.Loopback, "127.0.0.1;10.0.0.1"));
        string origin = $"http://api.test:{server.Port}";
        for (int call = 0; call < 2; call++)
        {
            using var game = new Game(network.For(), Game.Ask(), origin + "/", [origin]);
            Assert.Equal("3 200 [ok] ", await game.Finish());
        }

        Assert.Equal((1, 1, 1), (server.Connections, _resolved, _dialed.Count));
    }

    [Fact]
    public async Task OfSeveralAddresses_OnlyTheAllowedOnesAreTried_OneAfterAnother()
    {
        await using var server = new LoopbackServer();
        Assert.Equal("3 200 [ok] ", await Run(Options(Nets.Loopback, "10.0.0.1", "127.0.0.2", "169.254.169.254", "127.0.0.1"), server));
        Assert.Equal(["127.0.0.2", "127.0.0.1"], _dialed.Select(static d => d.Address.ToString()));
    }

    [Fact]
    public async Task AnAddressThatNeverAnswers_LeavesTimeForTheNext()
    {
        await using var server = new LoopbackServer();
        PluginNetworkOptions options = Options(Nets.Loopback, "127.0.0.2", "127.0.0.1") with { ConnectTime = TimeSpan.FromSeconds(2) };
        options = options with
        {
            Dial = async (target, cancellationToken) =>
            {
                if (target.Address.Equals(IPAddress.Parse("127.0.0.2")))
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return await Connector.DialAsync(target, cancellationToken);
            },
        };
        Assert.Equal("3 200 [ok] ", await Run(options, server));
    }

    [Fact]
    public async Task AnIPv4AddressInIPv6Form_IsConnectedAsIPv4()
    {
        await using var server = new LoopbackServer();
        Assert.Equal("3 200 [ok] ", await Run(Options(Nets.Loopback, "::ffff:127.0.0.1"), server));
        Assert.Equal(AddressFamily.InterNetwork, Assert.Single(_dialed).AddressFamily);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANameThatIsNotFound_IsSaidSo(bool throws)
    {
        await using var server = new LoopbackServer();
        var options = new PluginNetworkOptions
        {
            Resolve = (_, _) => throws ? throw new SocketException((int)SocketError.HostNotFound) : Task.FromResult(Array.Empty<IPAddress>()),
        };
        Assert.Equal($"-1 0 [] The name of http://api.test:{server.Port} was not found.", (await Run(options, server)).ReplaceLineEndings(""));
    }

    [Fact]
    public async Task APortNobodyListensOn_IsUnreachable()
    {
        var server = new LoopbackServer();
        await server.DisposeAsync();
        Assert.Equal($"-1 0 [] http://api.test:{server.Port} cannot be reached.", (await Run(Nets.Local, server)).ReplaceLineEndings(""));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("address")]
    [InlineData("handshake")]
    public async Task WhatTakesLongerThanTheConnectTime_IsUnreachable(string slow)
    {
        await using var server = new LoopbackServer(isSilent: true);
        PluginNetworkOptions options = Nets.Local with { ConnectTime = TimeSpan.FromMilliseconds(200) };
        options = slow switch
        {
            "name" => options with { Resolve = static (_, _) => new TaskCompletionSource<IPAddress[]>().Task },
            "address" => options with
            {
                Dial = static async (_, cancellationToken) =>
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return Stream.Null;
                },
            },
            _ => options,
        };
        string origin = $"{(slow == "handshake" ? "https" : "http")}://api.test:{server.Port}";
        string output = await Game.Run(options, Game.Ask(), origin + "/", [origin]);
        Assert.Equal($"-1 0 [] {origin} cannot be reached.", output.ReplaceLineEndings(""));
    }

    [Fact]
    public async Task AHostsProxy_IsNotUsed()
    {
        await using var server = new LoopbackServer();
        await using var proxy = new LoopbackServer();
        IWebProxy before = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{proxy.Port}");
        try
        {
            Assert.Equal("3 200 [ok] ", await Run(Nets.Local, server));
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }

        Assert.Equal((1, 0), (server.Connections, proxy.Connections));
    }
}
