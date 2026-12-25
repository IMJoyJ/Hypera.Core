using System.Diagnostics;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Lifetime;

[CollectionDefinition(nameof(ProcessMemory), DisableParallelization = true)]
public sealed class ProcessMemory;

/// <summary>What an engine gives back when it ends, measured on the whole process, so nothing runs beside it.</summary>
[Collection(nameof(ProcessMemory))]
public sealed class EngineLifetimeTests
{
    private const string Game = """
        @SYSTEM_TITLE
        GCREATE 0, 64, 64
        GCLEAR 0, 0xFF336699
        CBGSETG 0, 0, 0, 1
        PRINTL こんにちは、世界。The quick brown fox jumps over the lazy dog.
        INPUT
        """;

    private static EmueraEngine Start()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("ERB/SYSTEM.ERB", Game);
        return Start(vfs);
    }

    private static EmueraEngine Start(MemoryTestVfs vfs)
    {
        EmueraEngine engine = EmueraEngine.LoadFromVfs(vfs, new HyperaGameLoadOptions { AutoStartSystemFlow = true });
        engine.Step();
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        return engine;
    }

    private static void Render(SkiaFrameCompositor compositor, EmueraEngine engine, ConsoleScene scene, SKBitmap bitmap)
    {
        using var canvas = new SKCanvas(bitmap);
        compositor.RenderScene(canvas, bitmap.Width, bitmap.Height, scene, engine.Graphics, engine.Sprites);
    }

    [Fact]
    public void DisposedEngines_KeepNoNativeMemory()
    {
        // Held until the end, so that no finalizer frees what Dispose left behind.
        var ended = new List<EmueraEngine>();

        long RunRound()
        {
            for (int i = 0; i < 6; i++)
            {
                (EmueraEngine live, EmueraEngine replayed) = BusyGame.Play();
                ended.Add(live);
                ended.Add(replayed);
            }

            return NativePrivateMemory();
        }

        // One canvas or picture of 1024 x 1024 left behind by each engine adds 48 MB to every round.
        // Taking the median of three consecutive round deltas filters one-off spikes from parallel xUnit collections
        // while catching any sustained per-round native leak.
        Assert.InRange(MedianRoundDelta(RunRound), long.MinValue, 30L * 1024 * 1024);
        GC.KeepAlive(ended);
    }

    [Fact]
    public void EnginesThatDrewWithTheirOwnFont_LeaveNoCopyOfItBehind()
    {
        // Large, so that the copies that stay behind stand out from the noise of the process.
        (MemoryTestVfs vfs, _) = SharedFontTests.GameWithItsOwnFont(padding: 4 * 1024 * 1024);
        using var bitmap = new SKBitmap(320, 200);

        long RunRound()
        {
            // One after another, so that each engine loads its own copy of the file.
            for (int i = 0; i < 12; i++)
            {
                EmueraEngine engine = Start(vfs);
                using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
                Render(compositor, engine, engine.ConsoleBuffer.CaptureScene(), bitmap);
                engine.Dispose();
            }

            return NativePrivateMemory();
        }

        Assert.InRange(MedianRoundDelta(RunRound), long.MinValue, 30L * 1024 * 1024);
    }

    private static long MedianRoundDelta(Func<long> runRound)
    {
        runRound(); // warmup
        long r0 = runRound();
        long r1 = runRound();
        long r2 = runRound();
        long r3 = runRound();
        long[] deltas = [r1 - r0, r2 - r1, r3 - r2];
        Array.Sort(deltas);
        return deltas[1];
    }

    /// <summary>Native private memory: total process private bytes minus committed managed GC heap.</summary>
    private static long NativePrivateMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using Process process = Process.GetCurrentProcess();
        long managedCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
        return Math.Max(0L, process.PrivateMemorySize64 - managedCommitted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostThatDrawsWhileTheEngineEnds_FinishesItsFrameAndThenDrawsNothing(bool ownFont)
    {
        for (int round = 0; round < 20; round++)
        {
            EmueraEngine engine = ownFont ? Start(SharedFontTests.GameWithItsOwnFont().Vfs) : Start();
            using var compositor = new SkiaFrameCompositor(engine.Fonts, engine.Glyphs);
            using var bitmap = new SKBitmap(320, 200);
            ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
            using var drawing = new ManualResetEventSlim();
            using var ended = new ManualResetEventSlim();

            Task host = Task.Run(() =>
            {
                while (!ended.IsSet)
                {
                    Render(compositor, engine, scene, bitmap);
                    drawing.Set();
                }
            });

            drawing.Wait();
            engine.Dispose();
            ended.Set();
            await host;

            Render(compositor, engine, scene, bitmap);
            Assert.All(bitmap.Pixels, pixel => Assert.Equal(SKColors.Black, pixel));
        }
    }
}
