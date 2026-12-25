using Hypera.Persistence.Replay;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Runtime;

public sealed class ReplaySaveFileTests
{
    // Every turn reads what an earlier one wrote.
    private const string Script = """
        @EVENTFIRST
        $AGAIN
        LOADGLOBAL
        GLOBAL:0 += 1
        SAVEGLOBAL
        CHKDATA 3
        PRINTFORML {GLOBAL:0} {RESULT}
        IF GLOBAL:0 == 2
            SAVEDATA 3, "s"
        ENDIF
        INPUT
        GOTO AGAIN
        """;

    private static HyperaGameHost Started(InMemoryWritableStorage? storage)
    {
        HyperaGameHost host = Game(Script, seed: 7);
        if (storage is not null)
        {
            host.Engine.ConfigureWritableStorage(storage);
        }

        return host;
    }

    private static string Last(HyperaGameHost host) => host.Engine.ConsoleBuffer.GetAllPlainTextLines().Last(l => l.Length > 0);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public void SeekingBack_PutsBackTheSaveFilesThatTheReplayWrote(bool stored, int keyframeInterval)
    {
        ReplayTape tape;
        using (HyperaGameHost recorded = Started(stored ? new InMemoryWritableStorage() : null))
        {
            using var recorder = new ReplayRecorder(
                recorded.Engine,
                new ReplayRecordingOptions { KeyframeIntervalInputs = keyframeInterval });
            recorded.Engine.StartSystemFlow();
            recorded.Engine.Step(2_000_000);
            for (int i = 0; i < 6; i++)
            {
                recorded.Engine.SubmitInput(new InputResponse(recorded.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
                recorded.Engine.Step(2_000_000);
            }

            tape = recorder.BuildTape();
        }

        // The files that playing writes to: the same ones for every engine of the player.
        InMemoryWritableStorage? storage = stored ? new InMemoryWritableStorage() : null;
        var hosts = new List<HyperaGameHost> { Started(storage) };
        using var player = new ReplayPlayer(hosts[0].Engine, tape);
        var played = new List<string>();
        Assert.True(player.Initialize().Succeeded);
        played.Add(Last(hosts[0]));
        while (player.CurrentInputIndex < 6)
        {
            Assert.True(player.StepNextInput().Succeeded);
            played.Add(Last(hosts[0]));
        }

        foreach (int target in new[] { 4, 0, 5, 2, 1 })
        {
            ReplaySeekResult seek = player.SeekToInputIndex(target, (_, boundary) =>
            {
                hosts.Add(Started(storage));
                hosts[^1].Engine.Boundary = boundary;
                return hosts[^1].Engine;
            });
            Assert.True(seek.Succeeded, seek.Divergence?.Message);
            Assert.Equal((target, played[target]), (target, player.Engine.ConsoleBuffer.GetAllPlainTextLines().Last(l => l.Length > 0)));

            // The turn after it reads the files.
            Assert.True(player.StepNextInput().Succeeded, player.LastDivergence?.Message);
            Assert.Equal((target, played[target + 1]), (target, player.Engine.ConsoleBuffer.GetAllPlainTextLines().Last(l => l.Length > 0)));
        }

        player.Dispose();
        hosts.ForEach(h => h.Dispose());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Playback_KeepsOneCopyOfAFileBetweenKeyframes_AndStillSeeksToWhatItHeld(int keyframeInterval)
    {
        const string Writes = "@EVENTFIRST\n$AGAIN\nLOADGLOBAL\nGLOBAL:0 += 1\nSAVEGLOBAL\nFLAG:0 = GLOBAL:0\nSAVEDATA 3, \"s\"\nINPUT\nGOTO AGAIN\n";
        const int Turns = 12;
        static HyperaGameHost Host(InMemoryWritableStorage storage)
        {
            HyperaGameHost host = Game(Writes, seed: 7);
            host.Engine.ConfigureWritableStorage(storage);
            return host;
        }

        static string Files(InMemoryWritableStorage storage) => string.Join(
            ";",
            storage.EnumerateFiles("", "*", recursive: true).Order(StringComparer.Ordinal)
                .Select(f => f + "=" + Convert.ToBase64String(storage.ReadAllBytes(f))));

        ReplayTape tape;
        var straight = new List<string>();
        var recordedStorage = new InMemoryWritableStorage();
        using (HyperaGameHost recorded = Host(recordedStorage))
        {
            using var recorder = new ReplayRecorder(recorded.Engine, new ReplayRecordingOptions { KeyframeIntervalInputs = keyframeInterval });
            recorded.Engine.StartSystemFlow();
            recorded.Engine.Step(2_000_000);
            straight.Add(Files(recordedStorage));
            for (int i = 0; i < Turns; i++)
            {
                recorded.Engine.SubmitInput(new InputResponse(recorded.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
                recorded.Engine.Step(2_000_000);
                straight.Add(Files(recordedStorage));
            }

            tape = recorder.BuildTape();
        }

        var storage = new InMemoryWritableStorage();
        var hosts = new List<HyperaGameHost> { Host(storage) };
        var player = new ReplayPlayer(hosts[0].Engine, tape);
        Assert.True(player.RunToEnd().Succeeded);
        Assert.Equal(straight[Turns], Files(storage));
        int intervals = keyframeInterval == 0 ? 1 : (Turns / keyframeInterval) + 2;
        Assert.InRange(player.SaveFileCopyCount, 1, 4 * intervals);

        foreach (int target in new[] { 4, 5, 9, 0, 12, 8, 1, 11, 4, 12 })
        {
            ReplaySeekResult seek = player.SeekToInputIndex(target, (_, boundary) =>
            {
                hosts.Add(Host(storage));
                hosts[^1].Engine.Boundary = boundary;
                return hosts[^1].Engine;
            });
            Assert.True(seek.Succeeded, seek.Divergence?.Message);
            Assert.Equal((target, straight[target]), (target, Files(storage)));
        }

        player.DetachAndResumeLive();
        Assert.Equal(0, player.SaveFileCopyCount);
        player.Dispose();
        hosts.ForEach(h => h.Dispose());
    }
}
