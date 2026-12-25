using System.IO.Compression;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Network.Tests;

[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;

[Collection(nameof(Alone))]
public sealed class LoadTests
{
    private const long Plenty = 32 * 1024 * 1024;

    private static async Task<(string Output, long Allocated)> Measure(LoopbackServer server, int mode)
    {
        string origin = $"http://api.test:{server.Port}";
        using var network = new PluginNetwork(Nets.Local);
        using var game = new Game(network.For(), Game.Ask(mode: mode), origin + "/", [origin], limits: new() { AnswerBytes = 64 * 1024 });
        long before = GC.GetTotalAllocatedBytes(precise: true);
        string output = await game.Finish();
        return (output, GC.GetTotalAllocatedBytes(precise: true) - before);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AGzipBomb_IsStoppedEarly(int mode)
    {
        using var packed = new MemoryStream();
        using (var packer = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var zeros = new byte[1024 * 1024];
            for (int i = 0; i < 128; i++)
            {
                packer.Write(zeros);
            }
        }

        byte[] bomb = packed.ToArray();
        await using var server = new LoopbackServer((_, c) => c.Reply(bomb, 200, "Content-Encoding: gzip"));
        (string output, long allocated) = await Measure(server, mode);
        Assert.StartsWith("-6 200", output, StringComparison.Ordinal);
        Assert.InRange(allocated, 0, Plenty);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AnAnswerWithoutEnd_IsStopped_AndItsConnectionClosed(int mode)
    {
        long sent = 0;
        await using var server = new LoopbackServer(async (_, c) =>
        {
            var piece = new byte[16 * 1024];
            await c.StartChunked();
            while (true)
            {
                await c.Chunk(piece);
                sent += piece.Length;
            }
        });
        (string output, long allocated) = await Measure(server, mode);
        Assert.StartsWith("-6 200", output, StringComparison.Ordinal);
        await server.Closed;
        Assert.InRange(Interlocked.Read(ref sent), 0, Plenty);
        Assert.InRange(allocated, 0, Plenty);
    }

    [Fact]
    public async Task ManyCallsFromSeveralGames_EachCarryTheirOwnSecret()
    {
        const int Games = 5;
        const int Calls = 10;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrived = 0;
        await using var server = new LoopbackServer(async (request, c) =>
        {
            if (Interlocked.Increment(ref arrived) == Games * Calls)
            {
                all.SetResult();
            }

            await all.Task;
            await c.Reply(request.Header("X-Game")!);
        });
        string origin = $"http://api.test:{server.Port}";
        using var network = new PluginNetwork(Nets.Local);
        Game[] games =
        [
            .. Enumerable.Range(0, Games).Select(number => new Game(
                network.For((_, _) => "secret-of-" + number),
                Game.Script($"#DIM IDS, {Calls}\nFOR T, 0, {Calls}\nIDS:T = HPR_HTTP(\"GET\", URL)\nHPR_HTTP_SECRET IDS:T, \"X-Key\", \"\", \"apiKey\"\n"
                    + $"HPR_HTTP_HEADER IDS:T, \"X-Game\", \"{number}\"\nHPR_HTTP_SEND IDS:T\nNEXT\n"
                    + $"FOR T, 0, {Calls}\nHPR_TASK_WAIT IDS:T\nPRINTFORM {{RESULT}}%HPR_TASK_TEXT(IDS:T)% \nNEXT\nPRINTL"),
                origin + "/",
                [origin])),
        ];
        try
        {
            string[] outputs = await Task.WhenAll(games.Select(static g => g.Finish()));
            Assert.Equal(
                Enumerable.Range(0, Games).Select(number => string.Concat(Enumerable.Repeat($"3{number} ", Calls)).TrimEnd()),
                outputs.Select(static o => o.Trim()));
            Assert.Equal(Games * Calls, server.Requests.Count);
            Assert.All(server.Requests, static r => Assert.Equal("secret-of-" + r.Header("X-Game"), r.Header("X-Key")));
        }
        finally
        {
            foreach (Game game in games)
            {
                game.Dispose();
            }
        }
    }
}
