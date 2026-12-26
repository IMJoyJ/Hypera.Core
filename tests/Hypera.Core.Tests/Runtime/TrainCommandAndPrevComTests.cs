using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class TrainCommandAndPrevComTests
{
    private static EmueraEngine CreateTrainEngine(string erbSource, string trainCsv)
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("CSV/TRAIN.CSV", trainCsv)
            .AddFile("ERB/MAIN.ERB", erbSource);

        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);

        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.ApplyGameData(gameData);
        return engine;
    }

    private static void SubmitIntAndStep(EmueraEngine engine, long value)
    {
        InputRequest req = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.IntValue, req.Kind);
        engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: value));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
    }

    private static void SubmitAnyKeyAndStep(EmueraEngine engine)
    {
        InputRequest req = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        Assert.Equal(InputRequestKind.AnyKey, req.Kind);
        engine.SubmitInput(new InputResponse(req.GenerationId, StringValue: string.Empty));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
    }

    [Fact]
    public void SparseTrainCsv_DisplaysExactIndicesDispatchesRealIdsAndRoutesGapsAndOutOfRangeToUserCom()
    {
        const string trainCsv = """
            0,Caress
            5,Kiss
            12,DisabledCmd
            20,DefaultAbleCmd
            """;

        const string erb = """
            @EVENTTRAIN
            FLAG:0 = PREVCOM
            RETURN

            @SHOW_STATUS
            FLAG:1 = PREVCOM
            RETURN

            @COM_ABLE0
            RETURN 1

            @COM_ABLE5
            RETURN 1

            @COM_ABLE12
            RETURN 0

            @COM0
            FLAG:10 += 1
            RETURN 1

            @COM5
            FLAG:15 += 1
            FLAG:20 = SELECTCOM
            RETURN 1

            @COM20
            FLAG:25 += 1
            RETURN 1

            @SOURCE_CHECK
            FLAG:30 = PREVCOM
            RETURN

            @EVENTCOMEND
            FLAG:31 = PREVCOM
            RETURN

            @SHOW_USERCOM
            RETURN

            @USERCOM
            FLAG:40 += 1
            FLAG:41 = RESULT
            RETURN
            """;

        using EmueraEngine engine = CreateTrainEngine(erb, trainCsv);
        engine.StartSystemFlow(SystemPhaseKind.Train);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());

        // PREVCOM starts at -1 before any command completes.
        Assert.Equal(-1L, engine.FastVariables!.PrevCom);
        Assert.Equal(-1L, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal(-1L, engine.FastVariables.GetInt("FLAG", 1));

        // Verify printed buttons use the exact TRAIN.CSV indices and omit disabled command 12.
        InputRequest req = Assert.IsType<InputRequest>(engine.PendingInputRequest);
        IReadOnlyList<ButtonDescriptor> buttons = Assert.IsAssignableFrom<IReadOnlyList<ButtonDescriptor>>(req.ActiveButtons);
        Assert.Equal([0L, 5L, 20L], buttons.Select(b => b.IntValue).ToArray());
        Assert.Equal(["Caress[  0]", "Kiss[  5]", "DefaultAbleCmd[ 20]"], buttons.Select(b => b.Text).ToArray());

        // Gap index 1 -> routes to @USERCOM, does not touch PREVCOM.
        SubmitIntAndStep(engine, 1);
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 40));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 41));
        Assert.Equal(-1L, engine.FastVariables.PrevCom);

        // Disabled command 12 -> routes to @USERCOM, does not touch PREVCOM.
        SubmitIntAndStep(engine, 12);
        Assert.Equal(2L, engine.FastVariables.GetInt("FLAG", 40));
        Assert.Equal(12L, engine.FastVariables.GetInt("FLAG", 41));
        Assert.Equal(-1L, engine.FastVariables.PrevCom);

        // Negative input -5 -> routes to @USERCOM without throwing.
        SubmitIntAndStep(engine, -5);
        Assert.Equal(3L, engine.FastVariables.GetInt("FLAG", 40));
        Assert.Equal(-5L, engine.FastVariables.GetInt("FLAG", 41));
        Assert.Equal(-1L, engine.FastVariables.PrevCom);

        // Out-of-range input 9999 -> routes to @USERCOM without throwing.
        SubmitIntAndStep(engine, 9999);
        Assert.Equal(4L, engine.FastVariables.GetInt("FLAG", 40));
        Assert.Equal(9999L, engine.FastVariables.GetInt("FLAG", 41));
        Assert.Equal(-1L, engine.FastVariables.PrevCom);

        // Real sparse command 5 -> executes @COM5, SOURCE_CHECK (seeing old PREVCOM = -1), then sets PREVCOM = 5 before EVENTCOMEND.
        SubmitIntAndStep(engine, 5);
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 15));
        Assert.Equal(5L, engine.FastVariables.GetInt("FLAG", 20));
        Assert.Equal(-1L, engine.FastVariables.GetInt("FLAG", 30));
        Assert.Equal(5L, engine.FastVariables.GetInt("FLAG", 31));
        Assert.Equal(5L, engine.FastVariables.PrevCom);

        // Advance past AnyKey wait after EVENTCOMEND -> next turn SHOW_STATUS sees PREVCOM == 5.
        SubmitAnyKeyAndStep(engine);
        Assert.Equal(5L, engine.FastVariables.GetInt("FLAG", 1));

        // Real sparse command 20 (no @COM_ABLE20, relies on ComAbleDefault = 1) -> executes @COM20 and updates PREVCOM to 20.
        SubmitIntAndStep(engine, 20);
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 25));
        Assert.Equal(5L, engine.FastVariables.GetInt("FLAG", 30));
        Assert.Equal(20L, engine.FastVariables.GetInt("FLAG", 31));
        Assert.Equal(20L, engine.FastVariables.PrevCom);
    }

    [Fact]
    public void CallTrain_WithSparseTrainCsv_DispatchesAvailableIdsAndRoutesUnavailableToUserCom()
    {
        const string trainCsv = """
            3,Whisper
            8,Blocked
            15,Embrace
            """;

        const string erb = """
            @EVENTTRAIN
            RETURN

            @SHOW_STATUS
            RETURN

            @COM_ABLE3
            RETURN 1

            @COM_ABLE8
            RETURN 0

            @COM_ABLE15
            RETURN 1

            @COM3
            FLAG:0 = FLAG:0 * 100 + 3
            FLAG:10 = PREVCOM
            RETURN 1

            @COM15
            FLAG:0 = FLAG:0 * 100 + 15
            FLAG:11 = PREVCOM
            RETURN 1

            @SOURCE_CHECK
            RETURN

            @EVENTCOMEND
            FLAG:12 = PREVCOM
            RETURN

            @SHOW_USERCOM
            RETURN

            @USERCOM
            IF RESULT == 500
                SELECTCOM:1 = 3
                SELECTCOM:2 = 8
                SELECTCOM:3 = 15
                CALLTRAIN 3
                RETURN
            ENDIF
            FLAG:1 += 1
            FLAG:2 = RESULT
            FLAG:13 = PREVCOM
            RETURN

            @CALLTRAINEND
            FLAG:3 += 1
            FLAG:14 = PREVCOM
            RETURN
            """;

        using EmueraEngine engine = CreateTrainEngine(erb, trainCsv);
        engine.StartSystemFlow(SystemPhaseKind.Train);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());

        // Trigger CALLTRAIN 3 via @USERCOM (input 500).
        SubmitIntAndStep(engine, 500);

        // Both available sparse commands (3 and 15) executed in order; disabled command 8 routed to @USERCOM.
        Assert.Equal(315L, engine.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(8L, engine.FastVariables.GetInt("FLAG", 2));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 3));

        // PREVCOM transitions: -1 before COM3, 3 during USERCOM(8) and COM15, 15 in EVENTCOMEND and CALLTRAINEND.
        Assert.Equal(-1L, engine.FastVariables.GetInt("FLAG", 10));
        Assert.Equal(3L, engine.FastVariables.GetInt("FLAG", 13));
        Assert.Equal(3L, engine.FastVariables.GetInt("FLAG", 11));
        Assert.Equal(15L, engine.FastVariables.GetInt("FLAG", 12));
        Assert.Equal(15L, engine.FastVariables.GetInt("FLAG", 14));
        Assert.Equal(15L, engine.FastVariables.PrevCom);
    }

    [Fact]
    public void DoTrain_WithSparseIndex_ExecutesCommandAndUpdatesPrevCom()
    {
        const string trainCsv = """
            25,SpecialMove
            """;

        const string erb = """
            @EVENTTRAIN
            RETURN

            @SHOW_STATUS
            FLAG:2 = PREVCOM
            RETURN

            @COM_ABLE25
            RETURN 1

            @COM25
            FLAG:0 += 1
            RETURN 1

            @SOURCE_CHECK
            RETURN

            @EVENTCOMEND
            FLAG:1 = PREVCOM
            RETURN

            @SHOW_USERCOM
            RETURN

            @USERCOM
            IF RESULT == 700
                DOTRAIN 25
            ENDIF
            RETURN
            """;

        using EmueraEngine engine = CreateTrainEngine(erb, trainCsv);
        engine.StartSystemFlow(SystemPhaseKind.Train);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
        Assert.Equal(-1L, engine.FastVariables!.PrevCom);

        SubmitIntAndStep(engine, 700);
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal(25L, engine.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(25L, engine.FastVariables.PrevCom);

        SubmitAnyKeyAndStep(engine);
        Assert.Equal(25L, engine.FastVariables.GetInt("FLAG", 2));
    }

    [Fact]
    public void CanceledComReturningZero_PreservesPrevComBeforeAndAfterCompletedCommands()
    {
        const string trainCsv = """
            5,Cancelable
            10,Completable
            """;

        const string erb = """
            @EVENTTRAIN
            RETURN

            @SHOW_STATUS
            RETURN

            @COM_ABLE5
            RETURN 1

            @COM_ABLE10
            RETURN 1

            @COM5
            FLAG:0 += 1
            RETURN 0

            @COM10
            FLAG:1 += 1
            RETURN 1

            @SOURCE_CHECK
            FLAG:2 += 1
            RETURN

            @EVENTCOMEND
            FLAG:3 += 1
            FLAG:4 = PREVCOM
            RETURN

            @SHOW_USERCOM
            RETURN

            @USERCOM
            RETURN
            """;

        using EmueraEngine engine = CreateTrainEngine(erb, trainCsv);
        engine.StartSystemFlow(SystemPhaseKind.Train);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
        Assert.Equal(-1L, engine.FastVariables!.PrevCom);

        // First command cancels by returning 0 -> PREVCOM remains -1, SOURCE_CHECK & EVENTCOMEND skipped.
        SubmitIntAndStep(engine, 5);
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal(0L, engine.FastVariables.GetInt("FLAG", 2));
        Assert.Equal(0L, engine.FastVariables.GetInt("FLAG", 3));
        Assert.Equal(-1L, engine.FastVariables.PrevCom);

        // Second command completes by returning 1 -> PREVCOM becomes 10.
        SubmitIntAndStep(engine, 10);
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 2));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 3));
        Assert.Equal(10L, engine.FastVariables.GetInt("FLAG", 4));
        Assert.Equal(10L, engine.FastVariables.PrevCom);
        SubmitAnyKeyAndStep(engine);

        // Third command cancels by returning 0 -> PREVCOM stays 10.
        SubmitIntAndStep(engine, 5);
        Assert.Equal(2L, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 2));
        Assert.Equal(1L, engine.FastVariables.GetInt("FLAG", 3));
        Assert.Equal(10L, engine.FastVariables.PrevCom);
    }

    [Fact]
    public void SaveStateRoundTrip_DuringTrainWaitInputWithSparseComAbleMap_RestoresAndDispatchesCorrectly()
    {
        const string trainCsv = """
            0,Start
            7,Middle
            15,End
            """;

        const string erb = """
            @EVENTTRAIN
            RETURN

            @SHOW_STATUS
            RETURN

            @COM_ABLE0
            RETURN 1

            @COM_ABLE7
            RETURN 1

            @COM_ABLE15
            RETURN 1

            @COM7
            FLAG:7 += 1
            RETURN 1

            @SOURCE_CHECK
            RETURN

            @EVENTCOMEND
            RETURN

            @SHOW_USERCOM
            RETURN

            @USERCOM
            FLAG:99 = RESULT
            RETURN
            """;

        using EmueraEngine engine = CreateTrainEngine(erb, trainCsv);
        engine.StartSystemFlow(SystemPhaseKind.Train);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());

        using EngineSaveState captured = engine.CaptureSaveState();
        byte[] serialized = SaveStateCodec.Serialize(captured);
        using EngineSaveState restoredDoc = SaveStateCodec.Deserialize(serialized);

        using EmueraEngine restored = CreateTrainEngine(erb, trainCsv);
        Assert.True(restored.RestoreSaveState(restoredDoc).Succeeded);
        Assert.Equal(SystemFlowState.TrainWaitInput, restored.SystemFlow.State);

        // Gap index 1 still routes to @USERCOM after restore.
        SubmitIntAndStep(restored, 1);
        Assert.Equal(1L, restored.FastVariables!.GetInt("FLAG", 99));
        Assert.Equal(-1L, restored.FastVariables.PrevCom);

        // Real sparse index 7 dispatches @COM7 and updates PREVCOM to 7.
        SubmitIntAndStep(restored, 7);
        Assert.Equal(1L, restored.FastVariables.GetInt("FLAG", 7));
        Assert.Equal(7L, restored.FastVariables.PrevCom);
    }
}
