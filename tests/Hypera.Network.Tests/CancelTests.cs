using System.Net;
using Xunit;

namespace Hypera.Network.Tests;

public sealed class CancelTests
{
    private static readonly string Script = Game.Script(
        "T = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SEND T\nINPUT\nHPR_TASK_CANCEL T\nHPR_TASK_WAIT T\nPRINTFORML {RESULT}");

    public enum Stall
    {
        NoAnswer,
        NoHandshake,
        NoSocketAnswer,
        HalfAnAnswer,
    }

    [Theory]
    [InlineData(Stall.NoAnswer, false)]
    [InlineData(Stall.NoAnswer, true)]
    [InlineData(Stall.NoHandshake, false)]
    [InlineData(Stall.NoHandshake, true)]
    [InlineData(Stall.NoSocketAnswer, false)]
    [InlineData(Stall.HalfAnAnswer, false)]
    public async Task ACanceledCall_ClosesItsConnection(Stall stall, bool byDisposing)
    {
        await using var server = new LoopbackServer(
            async (_, c) =>
            {
                if (stall == Stall.HalfAnAnswer)
                {
                    await c.StartChunked();
                    await c.Chunk("half");
                }

                await c.WaitForClose();
            },
            isSilent: stall == Stall.NoHandshake);
        string scheme = stall switch { Stall.NoHandshake => "https", Stall.NoSocketAnswer => "ws", _ => "http" };
        string listed = $"{(scheme == "ws" ? "http" : scheme)}://api.test:{server.Port}";
        using var network = new PluginNetwork(Nets.Local);
        var game = new Game(network.For(), Script, $"{scheme}://api.test:{server.Port}/", [listed]);
        try
        {
            await game.UntilAsked();
            await (stall == Stall.NoHandshake ? server.Accepted : server.Asked);
            if (byDisposing)
            {
                game.Dispose();
            }
            else
            {
                game.Answer();
                Assert.Equal("-4", (await game.Finish()).Split('\n')[^1]);
            }

            await server.Closed;
        }
        finally
        {
            if (!byDisposing)
            {
                game.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACanceledCall_StopsLookingUpAndDialing(bool isResolving)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<T> Hang<T>(CancellationToken cancellationToken)
        {
            cancellationToken.Register(stopped.SetResult);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, CancellationToken.None).WaitAsync(cancellationToken);
            throw new InvalidOperationException();
        }

        PluginNetworkOptions options = isResolving
            ? Nets.Local with { Resolve = (_, cancellationToken) => Hang<IPAddress[]>(cancellationToken) }
            : Nets.Local with { Dial = (_, cancellationToken) => new(Hang<Stream>(cancellationToken)) };
        using var network = new PluginNetwork(options);
        using var game = new Game(network.For(), Script, "http://api.test:8080/", ["http://api.test:8080"]);
        await game.UntilAsked();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        game.Answer();
        Assert.Equal("-4", (await game.Finish()).Split('\n')[^1]);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }
}
