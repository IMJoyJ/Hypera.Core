using System.Buffers.Binary;
using Hypera.Configuration;
using Hypera.Persistence.Replay;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Hypera.Runtime.Replay;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class ReplayDeterminismTests
{
    private static MemoryTestVfs CreateBoundaryRichVfs()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,ReplayBoundaryTest\nコード,777\nバージョン,1000\n");
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            #DIM DYNAMIC I
            #DIM DYNAMIC ROWID
            #DIM DYNAMIC RVAL
            DT_CREATE "RECORDS"
            DT_COLUMN_ADD "RECORDS", "val", "int64"
            FOR I, 0, 3
                GETTIME
                PRINTFORML T{I}:PACK={RESULT}|STR=%RESULTS%|FN={GETTIME()}|FNS=%GETTIMES()%|MS={GETMILLISECOND()}|SEC={GETSECOND()}
                RANDOMIZE
                RVAL = RAND(100000)
                ROWID = DT_ROW_ADD("RECORDS", "val", RVAL)
                PRINTFORML R{I}:VAL={RVAL}|ROW={ROWID}|ACT={ISACTIVE()}|MX={MOUSEX()}|MY={MOUSEY()}|MSKP={MOUSESKIP()}|SKIP={MESSKIP()}|KEY={GETKEY(65)}|MEM={GETMEMORYUSAGE()}
                INPUT
                PRINTFORML IN{I}={RESULT}
            NEXT
            QUIT
            """);
        return vfs;
    }

    private static MemoryTestVfs CreateMultiTurnRngVfs(int turns)
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,ReplayRngTest\nコード,888\nバージョン,1000\n");
        vfs.AddFile("erb/Main.erb", $$"""
            @SYSTEM_TITLE
            #DIM DYNAMIC I
            #DIM DYNAMIC ACC = 0
            FOR I, 0, {{turns}}
                IF I == 2
                    RANDOMIZE
                ENDIF
                ACC += RAND(100000)
                PRINTFORML TURN={I}|ACC={ACC}|ROLL={RAND(1000)}
                INPUT
                ACC += RESULT * 7
            NEXT
            PRINTFORML FINAL={ACC}
            QUIT
            """);
        return vfs;
    }

    private static MemoryTestVfs CreateCrashableVfs()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,ReplayCrashTest\nコード,999\nバージョン,1000\n");
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            #DIM DYNAMIC TURN = 0
            #DIM DYNAMIC DENOM = 1
            WHILE TURN < 20
                PRINTFORML STEP={TURN}|TIME={GETMILLISECOND()}
                INPUT
                IF RESULT == 999
                    DENOM = 0
                    PRINTFORML BOOM={100 / DENOM}
                ENDIF
                TURN += 1
            WEND
            QUIT
            """);
        return vfs;
    }

    private static void AdvanceUntilWaitOrStop(EmueraEngine engine)
    {
        for (int i = 0; i < 64 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(200_000);
        }
    }

    [Fact]
    public void BoundaryCapturesAllTimeAndUnseededRandomizeAndDataTableRowIds_ReplaysBitExact()
    {
        var vfs = CreateBoundaryRichVfs();
        var clock = new FixedTimeProvider(
            new DateTime(2026, 5, 1, 9, 30, 45, 123, DateTimeKind.Unspecified),
            new DateTimeOffset(2026, 5, 1, 0, 30, 45, 123, TimeSpan.Zero));
        long seedCounter = 1001;
        var liveBoundary = new SystemNondeterministicBoundary(
            clock,
            fixedInitialSeed: 424242L,
            unseededRandomizeProvider: () => seedCounter += 77);

        byte[] hrepBytes;
        IReadOnlyList<string> recordedLines;
        string recordedDigest;

        using (HyperaGameHost recordHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            Boundary = liveBoundary,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(recordHost.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 1,
                Summary = "Full boundary capture test",
            });

            Assert.False(recorder.StartsFromSnapshot);
            recordHost.Engine.StartSystemFlow();

            long[] choices = [11, 22, 33];
            for (int i = 0; i < choices.Length; i++)
            {
                recordHost.Engine.MouseX = 100 + (i * 25);
                recordHost.Engine.MouseY = 200 + (i * 15);
                recordHost.Engine.IsWindowActive = (i % 2) == 0;
                recordHost.Engine.IsMouseSkip = i == 1;
                recordHost.Engine.IsMessageSkip = i == 2;
                recordHost.Engine.SetKeyState(65, i == 1);
                clock.Advance(TimeSpan.FromMilliseconds(1350));

                AdvanceUntilWaitOrStop(recordHost.Engine);
                Assert.Equal(EngineStepStatus.WaitingInput, recordHost.Engine.Status);
                recordHost.Engine.SubmitInput(new InputResponse(
                    recordHost.Engine.PendingInputRequest!.GenerationId,
                    IntValue: choices[i]));
            }

            AdvanceUntilWaitOrStop(recordHost.Engine);
            Assert.Equal(EngineStepStatus.Completed, recordHost.Engine.Status);

            recordedLines = [.. recordHost.Engine.ConsoleBuffer.GetAllPlainTextLines()];
            recordedDigest = recordHost.Engine.ComputeDeterministicStateDigestHex();

            recorder.Stop();
            ReplayTape tape = recorder.BuildTape();
            Assert.Equal(3, tape.Header.InputEventCount);
            Assert.True(tape.Events.Count > 20);
            Assert.True(tape.Keyframes.Count >= 2);

            hrepBytes = ReplayCodec.Serialize(tape);
        }

        // Microsecond header peek
        ReplayHeader peeked = ReplayCodec.PeekHeader(hrepBytes);
        Assert.Equal(ReplayHeader.CurrentFormatVersion, peeked.FormatVersion);
        Assert.Equal("ReplayBoundaryTest", peeked.GameTitle);
        Assert.Equal(424242L, peeked.InitialRandomSeed);
        Assert.Equal(3, peeked.InputEventCount);
        Assert.Equal(recordedDigest, peeked.FinalStateDigest);
        Assert.Equal("Full boundary capture test", peeked.Summary);

        // Full replay on a brand-new host with completely different system clock & host states
        ReplayTape loadedTape = ReplayCodec.Deserialize(hrepBytes);
        var differentClock = new FixedTimeProvider(
            new DateTime(2031, 12, 31, 23, 59, 59, 999, DateTimeKind.Unspecified),
            new DateTimeOffset(2031, 12, 31, 23, 59, 59, 999, TimeSpan.Zero));

        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = loadedTape.Header.InitialRandomSeed,
            TimeProvider = differentClock,
            AutoStartSystemFlow = false,
        });
        replayHost.Engine.MouseX = 999;
        replayHost.Engine.MouseY = 888;
        replayHost.Engine.IsWindowActive = false;

        using var player = new ReplayPlayer(replayHost.Engine, loadedTape);
        ReplayRunResult run = player.RunToEnd();

        Assert.True(run.Succeeded, run.Divergence?.Message);
        Assert.True(run.FinalDigestMatched);
        Assert.Equal(EngineStepStatus.Completed, run.FinalStatus);
        Assert.Equal(3, run.InputsReplayed);
        Assert.Equal(recordedDigest, run.FinalStateDigest);
        Assert.Equal(recordedLines, replayHost.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void UseNewRandomMode_FromStartAndKeyframeSeek_ReplaysBitExact()
    {
        var vfs = CreateMultiTurnRngVfs(turns: 6);
        var opts = new CompilerOptions { UseNewRandom = true };

        byte[] hrepBytes;
        IReadOnlyList<string> recordedLines;
        string recordedDigest;
        var perTurnDigests = new List<string>();

        using (HyperaGameHost recordHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = opts,
            RandomSeed = 9001L,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(recordHost.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 2,
            });
            recordHost.Engine.StartSystemFlow();

            for (int i = 0; i < 6; i++)
            {
                AdvanceUntilWaitOrStop(recordHost.Engine);
                Assert.Equal(EngineStepStatus.WaitingInput, recordHost.Engine.Status);
                perTurnDigests.Add(recordHost.Engine.ComputeDeterministicStateDigestHex());
                recordHost.Engine.SubmitInput(new InputResponse(
                    recordHost.Engine.PendingInputRequest!.GenerationId,
                    IntValue: i + 1));
            }

            AdvanceUntilWaitOrStop(recordHost.Engine);
            Assert.Equal(EngineStepStatus.Completed, recordHost.Engine.Status);
            recordedLines = [.. recordHost.Engine.ConsoleBuffer.GetAllPlainTextLines()];
            recordedDigest = recordHost.Engine.ComputeDeterministicStateDigestHex();

            ReplayTape tape = recorder.BuildTape();
            Assert.True(tape.Header.UseNewRandom);
            Assert.True(tape.Header.IncludesNewRandomDraws);
            Assert.True(tape.Keyframes.Count >= 3);
            hrepBytes = ReplayCodec.Serialize(tape);
        }

        ReplayTape loaded = ReplayCodec.Deserialize(hrepBytes);
        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = opts,
            RandomSeed = loaded.Header.InitialRandomSeed,
            AutoStartSystemFlow = false,
        });

        using var player = new ReplayPlayer(replayHost.Engine, loaded);
        ReplayRunResult fullRun = player.RunToEnd();
        Assert.True(fullRun.Succeeded, fullRun.Divergence?.Message);
        Assert.Equal(recordedDigest, fullRun.FinalStateDigest);
        Assert.Equal(recordedLines, replayHost.Engine.ConsoleBuffer.GetAllPlainTextLines());

        // Seek backwards to turn 3 via keyframe #2 (inputIndex=2) and then seek forward to end.
        ReplaySeekResult seek3 = player.SeekToInputIndex(3);
        Assert.True(seek3.Succeeded, seek3.Divergence?.Message);
        Assert.True(seek3.UsedKeyframe);
        Assert.Equal(2, seek3.KeyframeInputIndex);
        Assert.Equal(perTurnDigests[3], replayHost.Engine.ComputeDeterministicStateDigestHex());

        ReplayRunResult finishRun = player.RunToEnd();
        Assert.True(finishRun.Succeeded, finishRun.Divergence?.Message);
        Assert.Equal(recordedDigest, finishRun.FinalStateDigest);
        Assert.Equal(recordedLines, replayHost.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void UseNewRandomMode_WithoutDrawCapture_ReplaysFromStartAndFallsBackSafelyOnSeek()
    {
        var vfs = CreateMultiTurnRngVfs(turns: 5);
        var opts = new CompilerOptions { UseNewRandom = true };
        byte[] hrepBytes;
        string recordedDigest;

        using (HyperaGameHost recordHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = opts,
            RandomSeed = 314159L,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(recordHost.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 2,
                CaptureNewRandomDraws = false,
            });
            recordHost.Engine.StartSystemFlow();

            for (int i = 0; i < 5; i++)
            {
                AdvanceUntilWaitOrStop(recordHost.Engine);
                recordHost.Engine.SubmitInput(new InputResponse(
                    recordHost.Engine.PendingInputRequest!.GenerationId,
                    IntValue: i + 10));
            }

            AdvanceUntilWaitOrStop(recordHost.Engine);
            recordedDigest = recordHost.Engine.ComputeDeterministicStateDigestHex();
            ReplayTape tape = recorder.BuildTape();
            Assert.True(tape.Header.UseNewRandom);
            Assert.False(tape.Header.IncludesNewRandomDraws);
            hrepBytes = ReplayCodec.Serialize(tape);
        }

        ReplayTape loaded = ReplayCodec.Deserialize(hrepBytes);
        SharedGamePackage shared = HyperaGameHost.LoadSharedPackage(vfs, compilerOptionsOverride: opts);
        HyperaGameHost? activeHost = null;

        EmueraEngine CreateClean(long seed, INondeterministicBoundary boundary)
        {
            activeHost?.Dispose();
            activeHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
            {
                SharedPackage = shared,
                RandomSeed = seed,
                Boundary = boundary,
                AutoStartSystemFlow = false,
            });
            return activeHost.Engine;
        }

        try
        {
            EmueraEngine initialEngine = CreateClean(loaded.Header.InitialRandomSeed, SystemNondeterministicBoundary.Default);
            using var player = new ReplayPlayer(initialEngine, loaded);
            ReplayRunResult run = player.RunToEnd();
            Assert.True(run.Succeeded, run.Divergence?.Message);
            Assert.Equal(recordedDigest, run.FinalStateDigest);

            // Backward seek must bypass mid-stream keyframes and safely fast-forward from clean start.
            ReplaySeekResult seek2 = player.SeekToInputIndex(2, CreateClean);
            Assert.True(seek2.Succeeded, seek2.Divergence?.Message);
            Assert.False(seek2.UsedKeyframe);
            Assert.Equal(2, seek2.LandedInputIndex);

            ReplayRunResult secondRun = player.RunToEnd();
            Assert.True(secondRun.Succeeded, secondRun.Divergence?.Message);
            Assert.Equal(recordedDigest, secondRun.FinalStateDigest);
        }
        finally
        {
            activeHost?.Dispose();
        }
    }

    [Fact]
    public void MidGameSnapshotRecording_And_DetachAndResumeLive_WorksSeamlessly()
    {
        var vfs = CreateMultiTurnRngVfs(turns: 6);
        byte[] hrepBytes;
        string digestAtEndOfRecording;

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 555L,
            AutoStartSystemFlow = true,
        }))
        {
            // Play first 2 turns unrecorded
            for (int i = 0; i < 2; i++)
            {
                AdvanceUntilWaitOrStop(host.Engine);
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 100 + i));
            }

            AdvanceUntilWaitOrStop(host.Engine);

            // Start recording mid-game -> must automatically capture InitialSnapshot
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 2,
            });
            Assert.True(recorder.StartsFromSnapshot);

            for (int i = 2; i < 6; i++)
            {
                Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 200 + i));
                AdvanceUntilWaitOrStop(host.Engine);
            }

            Assert.Equal(EngineStepStatus.Completed, host.Engine.Status);
            digestAtEndOfRecording = host.Engine.ComputeDeterministicStateDigestHex();
            hrepBytes = ReplayCodec.Serialize(recorder.BuildTape());
        }

        // Load into a completely different host already sitting at turn 0 -> snapshot restores turn 2 cleanly!
        ReplayTape loaded = ReplayCodec.Deserialize(hrepBytes);
        Assert.True(loaded.Header.StartsFromSnapshot);
        Assert.Equal(4, loaded.Header.InputEventCount);

        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 999999L,
            AutoStartSystemFlow = true,
        });
        replayHost.Engine.MaxUndoSteps = 4;
        AdvanceUntilWaitOrStop(replayHost.Engine);

        using var player = new ReplayPlayer(replayHost.Engine, loaded);
        ReplayStepResult init = player.Initialize();
        Assert.True(init.Succeeded, init.Divergence?.Message);
        Assert.Equal(EngineStepStatus.WaitingInput, init.EngineStatus);

        // Step 2 turns then detach and take over live gameplay with different inputs!
        Assert.True(player.StepNextInput().Succeeded);
        Assert.True(player.StepNextInput().Succeeded);
        Assert.Equal(2, player.CurrentInputIndex);

        player.DetachAndResumeLive();
        Assert.True(player.IsDetached);
        Assert.Equal(4, replayHost.Engine.MaxUndoSteps);
        Assert.IsType<SystemNondeterministicBoundary>(replayHost.Engine.Boundary);

        // Finish remaining 2 turns with completely different inputs (live takeover!)
        for (int k = 0; k < 2; k++)
        {
            Assert.Equal(EngineStepStatus.WaitingInput, replayHost.Engine.Status);
            replayHost.Engine.SubmitInput(new InputResponse(replayHost.Engine.PendingInputRequest!.GenerationId, IntValue: 7777));
            AdvanceUntilWaitOrStop(replayHost.Engine);
        }

        Assert.Equal(EngineStepStatus.Completed, replayHost.Engine.Status);
        Assert.NotEqual(digestAtEndOfRecording, replayHost.Engine.ComputeDeterministicStateDigestHex());
    }

    [Fact]
    public void KeyframeSeek_ForwardAndBackward_UsesKeyframesAndMatchesEveryTurn()
    {
        var vfs = CreateMultiTurnRngVfs(turns: 10);
        var expectedDigests = new List<string>();
        byte[] hrepBytes;

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 123456L,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 3,
            });
            host.Engine.StartSystemFlow();

            for (int i = 0; i < 10; i++)
            {
                AdvanceUntilWaitOrStop(host.Engine);
                expectedDigests.Add(host.Engine.ComputeDeterministicStateDigestHex());
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: i * 3 + 1));
            }

            AdvanceUntilWaitOrStop(host.Engine);
            expectedDigests.Add(host.Engine.ComputeDeterministicStateDigestHex());
            hrepBytes = ReplayCodec.Serialize(recorder.BuildTape());
        }

        ReplayTape tape = ReplayCodec.Deserialize(hrepBytes);
        Assert.True(tape.Keyframes.Count >= 4); // InputIndex 0, 3, 6, 9

        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = tape.Header.InitialRandomSeed,
            AutoStartSystemFlow = false,
        });
        using var player = new ReplayPlayer(replayHost.Engine, tape);

        // Jump forward to 8 -> hits keyframe 6 and advances 2 turns
        ReplaySeekResult s8 = player.SeekToInputIndex(8);
        Assert.True(s8.Succeeded, s8.Divergence?.Message);
        Assert.True(s8.UsedKeyframe);
        Assert.Equal(6, s8.KeyframeInputIndex);
        Assert.Equal(expectedDigests[8], replayHost.Engine.ComputeDeterministicStateDigestHex());

        // Jump backward to 4 -> hits keyframe 3 and advances 1 turn
        ReplaySeekResult s4 = player.SeekToInputIndex(4);
        Assert.True(s4.Succeeded, s4.Divergence?.Message);
        Assert.True(s4.UsedKeyframe);
        Assert.Equal(3, s4.KeyframeInputIndex);
        Assert.Equal(expectedDigests[4], replayHost.Engine.ComputeDeterministicStateDigestHex());

        // Jump backward to 0 -> hits keyframe 0 directly
        ReplaySeekResult s0 = player.SeekToInputIndex(0);
        Assert.True(s0.Succeeded, s0.Divergence?.Message);
        Assert.True(s0.UsedKeyframe);
        Assert.Equal(0, s0.KeyframeInputIndex);
        Assert.Equal(expectedDigests[0], replayHost.Engine.ComputeDeterministicStateDigestHex());

        // Jump to final turn 10 -> hits keyframe 9 and completes
        ReplaySeekResult s10 = player.SeekToInputIndex(10);
        Assert.True(s10.Succeeded, s10.Divergence?.Message);
        Assert.True(s10.UsedKeyframe);
        Assert.Equal(9, s10.KeyframeInputIndex);
        Assert.Equal(EngineStepStatus.Completed, s10.EngineStatus);
        Assert.Equal(expectedDigests[10], replayHost.Engine.ComputeDeterministicStateDigestHex());
    }

    [Fact]
    public void KeyframesOfAnOlderHypera_AreIgnoredBySeeking()
    {
        var vfs = CreateMultiTurnRngVfs(turns: 10);
        var digests = new List<string>();
        ReplayTape tape;

        HyperaGameHost Load() => HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 123456L,
            AutoStartSystemFlow = false,
        });

        using (HyperaGameHost host = Load())
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions { KeyframeIntervalInputs = 3 });
            host.Engine.StartSystemFlow();
            for (int i = 0; i < 10; i++)
            {
                AdvanceUntilWaitOrStop(host.Engine);
                digests.Add(host.Engine.ComputeDeterministicStateDigestHex());
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: i));
            }

            AdvanceUntilWaitOrStop(host.Engine);
            tape = recorder.BuildTape();
        }

        foreach (ReplayKeyframe keyframe in tape.Keyframes)
        {
            keyframe.HssBytes[4] = 1;
        }

        var hosts = new List<HyperaGameHost> { Load() };
        EmueraEngine CreateClean(long seed, INondeterministicBoundary boundary)
        {
            hosts.Add(Load());
            hosts[^1].Engine.Boundary = boundary;
            return hosts[^1].Engine;
        }

        try
        {
            using var player = new ReplayPlayer(hosts[0].Engine, tape);
            foreach (int target in new[] { 8, 9, 2, 0, 7 })
            {
                ReplaySeekResult seek = player.SeekToInputIndex(target, CreateClean);

                Assert.True(seek.Succeeded, seek.Divergence?.Message);
                Assert.False(seek.UsedKeyframe);
                Assert.Equal(target, seek.LandedInputIndex);
                Assert.Equal(digests[target], player.Engine.ComputeDeterministicStateDigestHex());
            }
        }
        finally
        {
            hosts.ForEach(h => h.Dispose());
        }
    }

    [Fact]
    public void ReplayStartingFromAStateOfAnOlderHypera_SaysSo()
    {
        var vfs = CreateMultiTurnRngVfs(turns: 3);
        ReplayTape tape;
        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions { AutoStartSystemFlow = false }))
        {
            host.Engine.StartSystemFlow();
            AdvanceUntilWaitOrStop(host.Engine);
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 1));
            AdvanceUntilWaitOrStop(host.Engine);
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions());
            tape = recorder.BuildTape();
        }

        Assert.True(tape.InitialSnapshotBytes.Length > 0);
        tape.InitialSnapshotBytes[4] = 1;
        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions { AutoStartSystemFlow = false });
        using var player = new ReplayPlayer(replayHost.Engine, tape);

        ReplayStepResult result = player.Initialize();

        Assert.False(result.Succeeded);
        Assert.Equal(ReplayDivergenceKind.SnapshotRestoreFailed, result.Divergence!.Kind);
        Assert.Equal(Hypera.Localization.HyperaLocalizer.Default.Get("diag.replay_older_start_state", null), result.Divergence.Message);
        foreach (string locale in new[] { "en", "ja", "zh-CN" })
        {
            Assert.Contains("Hypera", Hypera.Localization.HyperaLocalizer.Default.Get("diag.replay_older_start_state", locale));
        }
    }

    [Fact]
    public void MinimalReproExporter_FromRecorderCrash_TrimsToNearestKeyframeAndReproducesExactFault()
    {
        var vfs = CreateCrashableVfs();
        byte[] reproBytes;

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 42L,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions
            {
                KeyframeIntervalInputs = 3,
            });
            host.Engine.StartSystemFlow();

            for (int i = 0; i < 8; i++)
            {
                AdvanceUntilWaitOrStop(host.Engine);
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: i));
            }

            // Turn 8: send 999 -> triggers DivideByZeroException!
            AdvanceUntilWaitOrStop(host.Engine);
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 999));
            AdvanceUntilWaitOrStop(host.Engine);
            Assert.Equal(EngineStepStatus.Faulted, host.Engine.Status);
            Assert.IsType<DivideByZeroException>(host.Engine.FaultException);

            ReplayTape reproTape = MinimalReproExporter.ExportFromRecorder(recorder, maxTrailingInputs: 3);
            Assert.True(reproTape.Header.IsMinimalRepro);
            Assert.True(reproTape.Header.StartsFromSnapshot);
            Assert.InRange(reproTape.Header.InputEventCount, 1, 3);
            Assert.NotNull(reproTape.Header.FaultSummary);
            Assert.Equal(nameof(DivideByZeroException), reproTape.Header.FaultSummary!.ExceptionType);
            Assert.NotEmpty(reproTape.Header.FaultSummary.ErbStackTrace);
            Assert.NotEmpty(reproTape.Header.FaultSummary.RecentConsoleLines);

            reproBytes = ReplayCodec.Serialize(reproTape);
        }

        // Replaying the tiny repro .hrep must instantly reproduce the exact DivideByZeroException!
        ReplayTape loadedRepro = ReplayCodec.Deserialize(reproBytes);
        using HyperaGameHost reproHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 99999L,
            AutoStartSystemFlow = false,
        });
        using var player = new ReplayPlayer(reproHost.Engine, loadedRepro);
        ReplayRunResult result = player.RunToEnd();

        Assert.True(result.Succeeded, result.Divergence?.Message);
        Assert.True(result.FaultReproduced);
        Assert.Equal(EngineStepStatus.Faulted, result.FinalStatus);
        Assert.IsType<DivideByZeroException>(reproHost.Engine.FaultException);
    }

    [Fact]
    public void MinimalReproExporter_UnrecordedAutoRollbackFault_ExportsSingleInputRepro()
    {
        var vfs = CreateCrashableVfs();
        byte[] reproBytes;

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 88L,
            AutoStartSystemFlow = true,
        }))
        {
            host.Engine.MaxUndoSteps = 3;
            AdvanceUntilWaitOrStop(host.Engine);
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 1));
            AdvanceUntilWaitOrStop(host.Engine);

            // Trigger crash unrecorded
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 999));
            AdvanceUntilWaitOrStop(host.Engine);
            Assert.Equal(EngineStepStatus.Faulted, host.Engine.Status);

            ReplayFaultSummary faultSummary = MinimalReproExporter.CaptureFaultSummary(host.Engine);
            Assert.True(host.Engine.TryUndo());
            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);

            ReplayTape repro = MinimalReproExporter.ExportFromEngineState(
                host.Engine,
                faultSummary,
                includeLastAcceptedInput: true);
            Assert.True(repro.Header.IsMinimalRepro);
            Assert.Equal(1, repro.Header.InputEventCount);
            reproBytes = ReplayCodec.Serialize(repro);
        }

        // Load minimal repro into fresh host -> reproduces DivideByZeroException in 1 input!
        ReplayTape loaded = ReplayCodec.Deserialize(reproBytes);
        using HyperaGameHost verifyHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = false,
        });
        using var player = new ReplayPlayer(verifyHost.Engine, loaded);
        ReplayRunResult res = player.RunToEnd();

        Assert.True(res.Succeeded, res.Divergence?.Message);
        Assert.True(res.FaultReproduced);
        Assert.IsType<DivideByZeroException>(verifyHost.Engine.FaultException);
    }

    [Fact]
    public void DivergenceDetection_DetectsFingerprintMismatch_DigestMismatch_AndBoundaryMismatch()
    {
        var vfs1 = CreateMultiTurnRngVfs(turns: 2);
        var vfs2 = CreateMultiTurnRngVfs(turns: 4);

        ReplayTape goodTape;
        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs1, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 77L,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(host.Engine, new ReplayRecordingOptions { KeyframeIntervalInputs = 0 });
            host.Engine.StartSystemFlow();
            for (int i = 0; i < 2; i++)
            {
                AdvanceUntilWaitOrStop(host.Engine);
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: i));
            }

            AdvanceUntilWaitOrStop(host.Engine);
            goodTape = recorder.BuildTape();
        }

        // 1. Fingerprint mismatch
        using (HyperaGameHost wrongHost = HyperaGameHost.LoadFromVfs(vfs2, ownsVfs: false, options: new HyperaGameLoadOptions { AutoStartSystemFlow = false }))
        using (var player = new ReplayPlayer(wrongHost.Engine, goodTape))
        {
            ReplayRunResult res = player.RunToEnd();
            Assert.False(res.Succeeded);
            Assert.Equal(ReplayDivergenceKind.FingerprintMismatch, res.Divergence?.Kind);
        }

        // 2. StateCheckpointDigest mismatch
        var tamperedDigestEvents = goodTape.Events.ToList();
        int digestIdx = tamperedDigestEvents.FindIndex(e => e.Kind == ReplayEventKind.StateCheckpointDigest);
        Assert.True(digestIdx >= 0);
        tamperedDigestEvents[digestIdx] = tamperedDigestEvents[digestIdx] with { Int64Value = tamperedDigestEvents[digestIdx].Int64Value ^ 0x1234L };
        var tamperedDigestTape = new ReplayTape(goodTape.Header, goodTape.InitialSnapshotBytes, tamperedDigestEvents, []);

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs1, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = goodTape.Header.InitialRandomSeed,
            AutoStartSystemFlow = false,
        }))
        using (var player = new ReplayPlayer(host.Engine, tamperedDigestTape))
        {
            ReplayRunResult res = player.RunToEnd();
            Assert.False(res.Succeeded);
            Assert.Equal(ReplayDivergenceKind.StateDigestMismatch, res.Divergence?.Kind);
        }

        // 3. InputKind mismatch
        var tamperedInputEvents = goodTape.Events.ToList();
        int inputIdx = tamperedInputEvents.FindIndex(e => e.Kind == ReplayEventKind.InputResponse);
        Assert.True(inputIdx >= 0);
        tamperedInputEvents[inputIdx] = tamperedInputEvents[inputIdx] with { Int32Aux0 = (int)InputRequestKind.StringValue };
        var tamperedInputTape = new ReplayTape(goodTape.Header, goodTape.InitialSnapshotBytes, tamperedInputEvents, []);

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs1, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = goodTape.Header.InitialRandomSeed,
            AutoStartSystemFlow = false,
        }))
        using (var player = new ReplayPlayer(host.Engine, tamperedInputTape))
        {
            ReplayRunResult res = player.RunToEnd();
            Assert.False(res.Succeeded);
            Assert.Equal(ReplayDivergenceKind.InputKindMismatch, res.Divergence?.Kind);
        }
    }

    [Fact]
    public void ReplayCodec_RejectsCorruptMagic_UnsupportedVersion_UnknownFlags_ChecksumMismatch_AndLimits()
    {
        var tape = new ReplayTape(
            new ReplayHeader { GameTitle = "CodecSecurity", ModuleFingerprint = "abc" },
            [],
            [ReplayEvent.LocalTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified))],
            []);
        byte[] valid = ReplayCodec.Serialize(tape);

        // Bad magic
        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.False(ReplayCodec.TryDeserialize(badMagic, out _, out ReplayFailureReason rMagic, out _));
        Assert.Equal(ReplayFailureReason.InvalidMagic, rMagic);

        // Unsupported version
        byte[] badVer = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
        Assert.False(ReplayCodec.TryDeserialize(badVer, out _, out ReplayFailureReason rVer, out _));
        Assert.Equal(ReplayFailureReason.UnsupportedVersion, rVer);

        // Unsupported flags
        byte[] badFlags = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badFlags.AsSpan(6, 2), 0x8000);
        Assert.False(ReplayCodec.TryDeserialize(badFlags, out _, out ReplayFailureReason rFlags, out _));
        Assert.Equal(ReplayFailureReason.UnsupportedFlags, rFlags);

        // Checksum mismatch (flip byte in compressed events payload)
        byte[] badCrc = (byte[])valid.Clone();
        int headerLen = BinaryPrimitives.ReadInt32LittleEndian(badCrc.AsSpan(8, 4));
        int crcOffset = 12 + headerLen + 8; // inside 20B envelope -> Crc32 field
        badCrc[crcOffset] ^= 0xFF;
        Assert.False(ReplayCodec.TryDeserialize(badCrc, out _, out ReplayFailureReason rCrc, out _));
        Assert.Equal(ReplayFailureReason.ChecksumMismatch, rCrc);

        // Header limit exceeded
        Assert.False(ReplayCodec.TryDeserialize(
            valid,
            out _,
            out ReplayFailureReason rLim,
            out _,
            new ReplayReadOptions { MaxHeaderJsonBytes = 8 }));
        Assert.Equal(ReplayFailureReason.LimitExceeded, rLim);
    }

    [Fact]
    public void TimedInputAndSkipWithDefault_ReplaysExactTimeoutAndSkipBranch()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,ReplaySkipTest\nコード,101\nバージョン,1000\n");
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            TINPUT 500, 42, 0, "TIMEDOUT"
            PRINTFORML AFTER_TINPUT={RESULT}
            INPUT 77, 0, 1
            PRINTFORML AFTER_SKIP_INPUT={RESULT}
            QUIT
            """);

        byte[] hrepBytes;
        IReadOnlyList<string> expectedLines;

        using (HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = 11L,
            AutoStartSystemFlow = false,
        }))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            host.Engine.StartSystemFlow();

            // 1. TINPUT times out
            AdvanceUntilWaitOrStop(host.Engine);
            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
            // Turn on IsMouseSkip right before submitting timeout so the next INPUT 77,1 triggers skipWithDefault!
            host.Engine.IsMouseSkip = true;
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IsTimeout: true));

            AdvanceUntilWaitOrStop(host.Engine);
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Status);
            expectedLines = [.. host.Engine.ConsoleBuffer.GetAllPlainTextLines()];
            Assert.Contains("AFTER_TINPUT=42", expectedLines);
            Assert.Contains("AFTER_SKIP_INPUT=77", expectedLines);

            hrepBytes = ReplayCodec.Serialize(recorder.BuildTape());
        }

        // Replay with IsMouseSkip = false on host: SkipFlag boundary event must replay true so skipWithDefault still fires!
        ReplayTape loaded = ReplayCodec.Deserialize(hrepBytes);
        using HyperaGameHost replayHost = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            RandomSeed = loaded.Header.InitialRandomSeed,
            AutoStartSystemFlow = false,
        });
        replayHost.Engine.IsMouseSkip = false;

        using var player = new ReplayPlayer(replayHost.Engine, loaded);
        ReplayRunResult res = player.RunToEnd();

        Assert.True(res.Succeeded, res.Divergence?.Message);
        Assert.Equal(EngineStepStatus.Completed, res.FinalStatus);
        Assert.Equal(expectedLines, replayHost.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void FixedTimeProvider_StandaloneInjection_ControlsGetTimeAndGetTimes()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            GETTIME
            PRINTFORML {RESULT}|%RESULTS%|{GETMILLISECOND()}|{GETSECOND()}
            QUIT
            """);
        var fixedClock = new FixedTimeProvider(
            new DateTime(2026, 7, 15, 14, 22, 33, 456, DateTimeKind.Unspecified),
            new DateTimeOffset(2026, 7, 15, 5, 22, 33, 456, TimeSpan.Zero));

        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            TimeProvider = fixedClock,
            AutoStartSystemFlow = true,
        });
        AdvanceUntilWaitOrStop(host.Engine);

        IReadOnlyList<string> lines = host.Engine.ConsoleBuffer.GetAllPlainTextLines();
        DateTime localNow = fixedClock.GetLocalNow();
        long expectedMs = localNow.Ticks / TimeSpan.TicksPerMillisecond;
        long expectedSec = localNow.Ticks / TimeSpan.TicksPerSecond;
        Assert.Equal((14 * 3600) + (22 * 60) + 33, expectedSec % 86400);
        Assert.Contains($"20260715142233456|2026/07/15 14:22:33|{expectedMs}|{expectedSec}", lines);
    }

    [Fact]
    public void SystemNondeterministicBoundary_UnixTimeMethods_ReturnUtcUnixEpochValues()
    {
        var fixedClock = new FixedTimeProvider(
            new DateTime(2026, 7, 15, 14, 22, 33, 456, DateTimeKind.Unspecified),
            new DateTimeOffset(2026, 7, 15, 5, 22, 33, 456, TimeSpan.Zero));
        var boundary = new SystemNondeterministicBoundary(fixedClock);

        Assert.Equal(fixedClock.GetUtcNow().ToUnixTimeMilliseconds(), boundary.ReadUnixTimeMilliseconds());
        Assert.Equal(fixedClock.GetUtcNow().ToUnixTimeSeconds(), boundary.ReadUnixTimeSeconds());
    }

    [Fact]
    public void ReplayEvent_ReservedPhaseCAsyncStubs_RoundTripThroughCodec()
    {
        byte[] payload = [0xDE, 0xAD, 0xBE, 0xEF, 0x42];
        var events = new List<ReplayEvent>
        {
            new(ReplayEventKind.AsyncTaskCompleted, Int64Value: 200L, Int32Aux0: 7, Flags: 1, StringValue: "ok", BinaryPayload: payload),
            new(ReplayEventKind.HttpResponseChunk, Int64Value: 12L, Int32Aux0: 7, Flags: 0, StringValue: "data: hello", BinaryPayload: null),
            new(ReplayEventKind.WebSocketFrame, Int64Value: 5L, Int32Aux0: 9, Flags: 2, StringValue: null, BinaryPayload: payload),
        };
        var tape = new ReplayTape(new ReplayHeader { GameTitle = "PhaseCStubs" }, [], events, []);

        byte[] encoded = ReplayCodec.Serialize(tape);
        ReplayTape decoded = ReplayCodec.Deserialize(encoded);

        Assert.Equal(3, decoded.Events.Count);
        Assert.Equal(ReplayEventKind.AsyncTaskCompleted, decoded.Events[0].Kind);
        Assert.Equal("ok", decoded.Events[0].StringValue);
        Assert.Equal(payload, decoded.Events[0].BinaryPayload);
        Assert.Equal(ReplayEventKind.HttpResponseChunk, decoded.Events[1].Kind);
        Assert.Equal("data: hello", decoded.Events[1].StringValue);
        Assert.Equal(ReplayEventKind.WebSocketFrame, decoded.Events[2].Kind);
        Assert.Equal(payload, decoded.Events[2].BinaryPayload);
    }
}
