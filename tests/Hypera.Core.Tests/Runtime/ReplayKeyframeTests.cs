using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence.Replay;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Hypera.Tests.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Hypera.Runtime.Replay;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Runtime;

/// <summary>A keyframe taken at any input of the system flow continues as playing from the start does.</summary>
public sealed class ReplayKeyframeTests
{
    private const string Script = """
        @EVENTFIRST
        ADDVOIDCHARA
        BEGIN SHOP
        @SYSTEM_AUTOSAVE
        PRINTL autosave
        @EVENTSHOP
        PRINTL event shop
        @SHOW_SHOP
        PRINTL shop
        @EVENTBUY
        PRINTL bought
        @USERSHOP
        PRINTFORML user shop {RESULT}
        SELECTCASE RESULT
            CASE 200
                BEGIN TRAIN
            CASE 201
                BEGIN ABLUP
            CASE 202
                SAVEGAME
                PRINTL back from saving
            CASE 203
                LOADGAME
                PRINTL back from loading
        ENDSELECT
        @EVENTTRAIN
        PRINTL event train
        @SHOW_STATUS
        PRINTL status
        @COM_ABLE0
        RETURN 1
        @COM0
        PRINTL com0
        RETURN 1
        @SHOW_USERCOM
        PRINTL user commands
        @USERCOM
        PRINTFORML user com {RESULT}
        IF RESULT == 900
            BEGIN SHOP
        ENDIF
        @EVENTCOM
        PRINTL before com
        @SOURCE_CHECK
        PRINTL source check
        @EVENTCOMEND
        PRINTL com end
        @SHOW_JUEL
        PRINTL juel
        @SHOW_ABLUP_SELECT
        PRINTL ablup select
        @ABLUP0
        PRINTL ablup 0
        @USERABLUP
        PRINTFORML user ablup {RESULT}
        IF RESULT == 900
            BEGIN SHOP
        ENDIF
        """;

    private static readonly long[] Inputs =
    [
        1, 100, // the load dialog from the title, left
        5, 0, // the title, an answer it does not know
        150, 200, 0, 0, 999, 0, 0, 900, // shop and training
        201, 0, 100, 900, // abilities
        202, 100, // the save dialog, left
        203, 100, // the load dialog, left
        202, 0, 0, // saving over a slot
        7,
    ];

    private static byte[] SavedSlot()
    {
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Game("@MAIN\nSAVEDATA 0, \"seed\"\n", seed: 7);
        host.Engine.ConfigureWritableStorage(storage);
        Start(host);
        return storage.ReadAllBytes(storage.GetSaveSlotVirtualPath(0, host.Engine.Options.UseSaveFolder));
    }

    /// <summary>The game with one command to train, and a slot that is taken.</summary>
    private static HyperaGameHost Played(byte[] slot)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("CSV/Train.csv", "0,talk\n");
        vfs.AddFile("ERB/MAIN.ERB", Script);
        HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
            RandomSeed = 7,
        });
        var storage = new InMemoryWritableStorage();
        storage.WriteAllBytes(storage.GetSaveSlotVirtualPath(0, host.Engine.Options.UseSaveFolder), slot);
        host.Engine.ConfigureWritableStorage(storage);
        return host;
    }

    private static void Advance(EmueraEngine engine)
    {
        while (engine.Status == EngineStepStatus.Running)
        {
            engine.Step(100_000);
        }

        Assert.Null(engine.FaultException);
    }

    private static string State(EmueraEngine engine) =>
        engine.ComputeDeterministicStateDigestHex() + " " + engine.PendingInputRequest?.Kind + " gen=" + engine.PendingInputRequest?.GenerationId
        + " status=" + engine.Status + " phase=" + engine.SystemFlow.CurrentPhase + "\n" + string.Join('\n', engine.ConsoleBuffer.GetAllPlainTextLines());

    [Fact]
    public void SeekingToAnyInput_GivesWhatPlayingFromTheStartGives()
    {
        byte[] slot = SavedSlot();
        var states = new HashSet<SystemFlowState>();
        ReplayTape tape;
        using (HyperaGameHost host = Played(slot))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 1,
                CaptureStateDigests = false,
            });
            host.Engine.StartSystemFlow();
            Advance(host.Engine);
            foreach (long input in Inputs)
            {
                long value = host.Engine.PendingInputRequest!.Kind == InputRequestKind.AnyKey ? 0 : input;
                states.Add(host.Engine.SystemFlow.State);
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest.GenerationId, IntValue: value));
                Advance(host.Engine);
            }

            tape = recorder.BuildTape();
        }

        var played = new List<string>();
        using (HyperaGameHost host = Played(slot))
        {
            using var player = new ReplayPlayer(host.Engine, tape);
            Assert.True(player.Initialize().Succeeded);
            played.Add(State(host.Engine));
            while (!player.IsAtEnd)
            {
                ReplayStepResult step = player.StepNextInput();
                Assert.True(step.Succeeded, step.Divergence?.Message);
                played.Add(State(host.Engine));
            }
        }

        // Every state in which the system flow waits for the player had a keyframe.
        Assert.Equal(
            Enum.GetValues<SystemFlowState>().Where(static s => s.ToString().Contains("Wait", StringComparison.Ordinal)).Order(),
            states.Order());
        Assert.Contains("back from saving", played[^1]);
        for (int target = 1; target < played.Count; target++)
        {
            using HyperaGameHost host = Played(slot);
            using var player = new ReplayPlayer(host.Engine, tape);
            ReplaySeekResult seek = player.SeekToInputIndex(target);
            Assert.True(seek.Succeeded, $"{target}: {seek.Divergence?.Message}");
            Assert.Equal((target, played[target]), (target, State(host.Engine)));
            while (!player.IsAtEnd)
            {
                ReplayStepResult step = player.StepNextInput();
                Assert.True(step.Succeeded, $"{target}: {step.Divergence?.Message}");
                Assert.Equal((target, played[player.CurrentInputIndex]), (target, State(host.Engine)));
            }
        }
    }

    [Fact]
    public void TheTimeThatASaveCarries_IsTheRecordedOne()
    {
        const string Saving = "@EVENTFIRST\nBEGIN SHOP\n@SHOW_SHOP\nPRINTFORML %SAVEDATA_TEXT%\n@USERSHOP\nSAVEGAME\n";
        ReplayTape tape;
        string recorded;
        using (HyperaGameHost host = Game(Saving, seed: 7))
        {
            host.Engine.Boundary = new SystemNondeterministicBoundary(
                new FixedTimeProvider(new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero), TimeSpan.Zero));
            using var recorder = new ReplayRecorder(host.Engine);
            host.Engine.StartSystemFlow();
            Advance(host.Engine);
            foreach (long input in new long[] { 0, 150, 1 }) // a new game, the save screen, its first slot
            {
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: input));
                Advance(host.Engine);
            }

            tape = recorder.BuildTape();
            recorded = string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
        }

        using HyperaGameHost replay = Game(Saving, seed: 7);
        using var player = new ReplayPlayer(replay.Engine, tape);
        ReplaySeekResult seek = player.SeekToInputIndex(3);

        Assert.True(seek.Succeeded, seek.Divergence?.Message);
        Assert.Contains("2001/02/03", recorded);
        Assert.Equal(recorded, string.Join('\n', replay.Engine.ConsoleBuffer.GetAllPlainTextLines()));
    }
}
