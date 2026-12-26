using System.Collections.Immutable;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.Tests.Plugins;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class SaveStateEngineTests
{
    private static EmueraEngine CompileAndCreateEngine(
        string erbSource,
        long gameCode = 1000,
        string gameTitle = "SaveStateEngineTest",
        bool pushMain = true)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erbSource);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        engine.ApplyGameData(CreateMinimalGameData(gameCode, gameTitle, 100));
        if (pushMain)
        {
            engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        }

        return engine;
    }

    private static GameData CreateMinimalGameData(long code, string title, long version) =>
        new()
        {
            GameBase = new GameBaseData { Code = code, Title = title, Version = version },
            ReplaceConfig = ReplaceConfiguration.Default,
            RenameDictionary = new Dictionary<string, string>(),
            VariableSizes = new Dictionary<string, int[]>(),
            NameTables = new Dictionary<string, CsvNameTable>(),
            ItemPrices = [],
            Characters = new Dictionary<int, CharacterTemplate>(),
            SpCharacters = new Dictionary<int, CharacterTemplate>(),
            ErdDefinitions = [],
            VarExtDefinitions = [],
            Resources = ResourceCatalog.Empty,
        };

    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 30 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    [Fact]
    public void MemoryTier_MultipleRestoresFromSameState_AreImmutableAndDeterministic()
    {
        const string erb = """
@MAIN
ADDVOIDCHARA
FLAG:1 = 100
CFLAG:0:2 = 50
GCREATE 5, 4, 4
GCLEAR 5, 0xFFFF0000
SPRITECREATE "HERO", 5
PRINTL [1] Branch Alpha
PRINTL [2] Branch Beta
BINPUT
IF RESULT == 1
    FLAG:1 = 1000 + RAND(100000)
    CFLAG:0:2 = 111
    GCLEAR 5, 0xFF00FF00
    SPRITEDISPOSE "HERO"
    PRINTL Took Alpha
ELSE
    FLAG:1 = 2000 + RAND(100000)
    CFLAG:0:2 = 222
    GCLEAR 5, 0xFF0000FF
    SPRITECREATE "BETA_ONLY", 5
    PRINTL Took Beta
ENDIF
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        using EngineSaveState snap = engine.CaptureSaveState(new SaveStateCaptureOptions { Summary = "Decision Point" });

        // First run: Branch 1 (Alpha)
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        long alphaResult1 = engine.FastVariables!.GetInt("FLAG", 1);
        Assert.Equal(111L, engine.FastVariables.GetInt("CFLAG", 0, 2));
        Assert.Equal(0xFF00FF00L, engine.Graphics.GetColor(5, 0, 0));
        Assert.False(engine.Sprites.Exists("HERO"));

        // Restore #1 from SAME immutable EngineSaveState -> take Branch 2 (Beta)
        SaveStateRestoreResult r1 = engine.RestoreSaveState(snap);
        Assert.True(r1.Succeeded, r1.ErrorMessage);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(100L, engine.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(50L, engine.FastVariables.GetInt("CFLAG", 0, 2));
        Assert.Equal(0xFFFF0000L, engine.Graphics.GetColor(5, 0, 0));
        Assert.True(engine.Sprites.Exists("HERO"));
        Assert.False(engine.Sprites.Exists("BETA_ONLY"));

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 2));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(222L, engine.FastVariables.GetInt("CFLAG", 0, 2));
        Assert.Equal(0xFF0000FFL, engine.Graphics.GetColor(5, 0, 0));
        Assert.True(engine.Sprites.Exists("BETA_ONLY"));

        // Restore #2 from SAME immutable EngineSaveState -> re-run Branch 1 -> IDENTICAL SFMT result!
        SaveStateRestoreResult r2 = engine.RestoreSaveState(snap);
        Assert.True(r2.Succeeded, r2.ErrorMessage);
        Assert.Equal(100L, engine.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(0xFFFF0000L, engine.Graphics.GetColor(5, 0, 0));
        Assert.False(engine.Sprites.Exists("BETA_ONLY"));

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(alphaResult1, engine.FastVariables.GetInt("FLAG", 1));
    }

    [Fact]
    public void StrictModuleFingerprint_MismatchRejectedCleanly_NeverModifiesLiveEngine()
    {
        const string erbV1 = """
@MAIN
FLAG:0 = 42
PRINTL V1
INPUT
RETURN
""";
        const string erbV2 = """
@MAIN
FLAG:0 = 777
FLAG:1 = 888
PRINTL V2
INPUT
RETURN
""";

        using EmueraEngine engineV1 = CompileAndCreateEngine(erbV1);
        using EmueraEngine engineV2 = CompileAndCreateEngine(erbV2);

        StepUntilNotRunning(engineV1);
        StepUntilNotRunning(engineV2);

        Assert.NotEqual(engineV1.ComputeModuleFingerprint(), engineV2.ComputeModuleFingerprint());

        using EngineSaveState stateV1 = engineV1.CaptureSaveState();
        byte[] hssV1 = SaveStateCodec.Serialize(stateV1);

        // Memory-tier mismatch rejection
        SaveStateRestoreResult memRes = engineV2.RestoreSaveState(stateV1);
        Assert.False(memRes.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.ModuleFingerprintMismatch, memRes.FailureReason);
        Assert.Equal(engineV2.ComputeModuleFingerprint(), memRes.ExpectedModuleFingerprint);
        Assert.Equal(engineV1.ComputeModuleFingerprint(), memRes.ActualModuleFingerprint);

        // Binary-tier mismatch rejection
        SaveStateRestoreResult binRes = engineV2.ImportSaveState(hssV1);
        Assert.False(binRes.Succeeded);
        Assert.Equal(SaveStateRestoreFailureReason.ModuleFingerprintMismatch, binRes.FailureReason);
        Assert.Equal(engineV2.ComputeModuleFingerprint(), binRes.ExpectedModuleFingerprint);
        Assert.Equal(engineV1.ComputeModuleFingerprint(), binRes.ActualModuleFingerprint);

        // Live engineV2 state completely untouched!
        Assert.Equal(777L, engineV2.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal(888L, engineV2.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(EngineStepStatus.WaitingInput, engineV2.Status);
    }

    [Fact]
    public void PreLoadUndoCheckpoint_RestoresPreLoadStateAcrossVariablesCharactersGraphicsAndSprites()
    {
        const string erb = """
@MAIN
ADDVOIDCHARA
FLAG:0 = 111
CFLAG:0:1 = 222
GCREATE 10, 4, 4
GCLEAR 10, 0xFFFF0000
SPRITECREATE "SPR_A", 10
PRINTL State A Screen
INPUT
FLAG:0 = 999
CFLAG:0:1 = 888
GCLEAR 10, 0xFF0000FF
GCREATE 11, 4, 4
GCLEAR 11, 0xFF00FF00
SPRITEDISPOSE "SPR_A"
SPRITECREATE "SPR_B", 11
CLEARLINE 1
PRINTL State B Screen
INPUT
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 3;
        StepUntilNotRunning(engine);
        engine.Audio.PlayBgm("sound/a.ogg", volume: 80, loop: true);

        // Capture State A
        using EngineSaveState stateA = engine.CaptureSaveState(new SaveStateCaptureOptions { Summary = "State A" });

        // Advance to State B
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        engine.Audio.StopBgm();

        Assert.Equal(999L, engine.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal(888L, engine.FastVariables.GetInt("CFLAG", 0, 1));
        Assert.Equal(0xFF0000FFL, engine.Graphics.GetColor(10, 0, 0));
        Assert.True(engine.Graphics.IsCreated(11));
        Assert.False(engine.Sprites.Exists("SPR_A"));
        Assert.True(engine.Sprites.Exists("SPR_B"));
        Assert.False(engine.Audio.GetBgmChannel().IsPlaying);

        int undoCountBeforeLoad = engine.UndoCount;

        // Accidental F4 Load State -> loads State A with PushUndoCheckpoint = true (default)
        SaveStateRestoreResult loadRes = engine.RestoreSaveState(stateA);
        Assert.True(loadRes.Succeeded, loadRes.ErrorMessage);
        Assert.Equal(undoCountBeforeLoad + 1, engine.UndoCount);
        Assert.Equal(111L, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal(222L, engine.FastVariables.GetInt("CFLAG", 0, 1));
        Assert.Equal(0xFFFF0000L, engine.Graphics.GetColor(10, 0, 0));
        Assert.False(engine.Graphics.IsCreated(11));
        Assert.True(engine.Sprites.Exists("SPR_A"));
        Assert.False(engine.Sprites.Exists("SPR_B"));
        Assert.True(engine.Audio.GetBgmChannel().IsPlaying);
        Assert.Equal("sound/a.ogg", engine.Audio.GetBgmChannel().VirtualPath);
        Assert.Contains("State A Screen", string.Join("\n", engine.ConsoleBuffer.GetAllPlainTextLines()));

        // Undo reverts the accidental F4 Load State right back to State B (including BGM rollback)!
        Assert.True(engine.TryUndo());
        Assert.Equal(999L, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal(888L, engine.FastVariables.GetInt("CFLAG", 0, 1));
        Assert.Equal(0xFF0000FFL, engine.Graphics.GetColor(10, 0, 0));
        Assert.True(engine.Graphics.IsCreated(11));
        Assert.False(engine.Sprites.Exists("SPR_A"));
        Assert.True(engine.Sprites.Exists("SPR_B"));
        Assert.False(engine.Audio.GetBgmChannel().IsPlaying);
        Assert.Contains("State B Screen", string.Join("\n", engine.ConsoleBuffer.GetAllPlainTextLines()));

        // PushUndoCheckpoint = false does not push a checkpoint.
        int countBeforeNoUndo = engine.UndoCount;
        Assert.True(engine.RestoreSaveState(stateA, new SaveStateRestoreOptions { PushUndoCheckpoint = false }).Succeeded);
        Assert.Equal(countBeforeNoUndo, engine.UndoCount);
    }

    [Fact]
    public void DimRef_AcrossFramesGlobalsAndCharacters_RebindsFaithfullyAfterBinaryRoundTrip()
    {
        const string erb = """
@MAIN
#DIM DYNAMIC OUTER_ARR, 5
#DIMS DYNAMIC OUTER_STR, 3
ADDVOIDCHARA
ADDVOIDCHARA
TARGET = 0
FLAG:20 = 10
OUTER_ARR:2 = 20
OUTER_STR:1 '= "OrigStr"
CFLAG:0:3 = 30
CFLAG:1:3 = 40
CALL MIDDLE, FLAG, OUTER_ARR, OUTER_STR
FLAG:21 = OUTER_ARR:2
STR:5 '= OUTER_STR:1
RETURN

@MIDDLE(G_REF, L_REF, S_REF)
#DIM REF G_REF, 0
#DIM REF L_REF, 0
#DIMS REF S_REF, 0
CALL LEAF, G_REF, L_REF, S_REF
RETURN

@LEAF(G_REF2, L_REF2, S_REF2)
#DIM REF G_REF2, 0
#DIM REF L_REF2, 0
#DIMS REF S_REF2, 0
#DIM REF C_REF, 0
REF C_REF, CFLAG:0
INPUT
G_REF2:20 += RESULT
L_REF2:2 += RESULT * 2
S_REF2:1 '= "MutatedAfterRestore"
C_REF:3 += RESULT * 3
RETURN
""";

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);

        byte[] hssBytes;
        using (var src = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default))
        {
            src.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
            StepUntilNotRunning(src);
            Assert.Equal(EngineStepStatus.WaitingInput, src.Status);
            Assert.Equal(3, src.CallStack.Count); // MAIN -> MIDDLE -> LEAF
            hssBytes = src.ExportSaveState();
        }

        // Import into a brand new engine and verify all 4 #DIM REF bindings (Global, chained FrameLocal int & str, Chara) write live targets!
        using var dst = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        SaveStateRestoreResult restored = dst.ImportSaveState(hssBytes, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
        Assert.True(restored.Succeeded, restored.ErrorMessage);
        Assert.Equal(3, dst.CallStack.Count);

        dst.SubmitInput(new InputResponse(dst.PendingInputRequest!.GenerationId, IntValue: 7));
        StepUntilNotRunning(dst);
        Assert.Equal(EngineStepStatus.Completed, dst.Status);

        Assert.Equal(17L, dst.FastVariables!.GetInt("FLAG", 20));       // 10 + 7
        Assert.Equal(34L, dst.FastVariables.GetInt("FLAG", 21));        // OUTER_ARR:2 == 20 + 14
        Assert.Equal("MutatedAfterRestore", dst.FastVariables.GetStr("STR", 5));
        Assert.Equal(51L, dst.FastVariables.GetInt("CFLAG", 0, 3));     // 30 + 21
        Assert.Equal(40L, dst.FastVariables.GetInt("CFLAG", 1, 3));     // untouched chara 1
    }

    [Fact]
    public void SystemFlow_ShopPhaseRoundTrip_ResumesUsershopCleanly()
    {
        const string erb = """
@EVENTSHOP
FLAG:10 = 5
RETURN

@SHOW_SHOP
PRINTL [100] Custom Action
RETURN

@USERSHOP
IF RESULT == 100
    FLAG:10 += 95
    PRINTL Usershop Executed
    QUIT
ENDIF
RETURN
""";

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);

        byte[] hssBytes;
        using (var src = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default))
        {
            src.StartSystemFlow(SystemPhaseKind.Shop);
            StepUntilNotRunning(src);
            Assert.Equal(EngineStepStatus.WaitingInput, src.Status);
            Assert.True(src.SystemFlow.IsAwaitingSystemInput);
            Assert.Equal(SystemPhaseKind.Shop, src.SystemFlow.CurrentPhase);
            hssBytes = src.ExportSaveState();
        }

        using var dst = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        SaveStateRestoreResult restored = dst.ImportSaveState(hssBytes, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
        Assert.True(restored.Succeeded, restored.ErrorMessage);
        Assert.Equal(EngineStepStatus.WaitingInput, dst.Status);
        Assert.True(dst.SystemFlow.IsAwaitingSystemInput);
        Assert.Equal(SystemPhaseKind.Shop, dst.SystemFlow.CurrentPhase);

        dst.SubmitInput(new InputResponse(dst.PendingInputRequest!.GenerationId, IntValue: 100));
        StepUntilNotRunning(dst);
        Assert.Equal(EngineStepStatus.Completed, dst.Status);
        Assert.Equal(100L, dst.FastVariables!.GetInt("FLAG", 10));
        Assert.Contains("Usershop Executed", string.Join("\n", dst.ConsoleBuffer.GetAllPlainTextLines()));
    }

    [Fact]
    public void AudioRestore_StopsLiveBgmWhenStateSilent_AndRespectsRestoreAudioOption()
    {
        const string erb = """
@MAIN
FLAG:0 = 1
INPUT
RETURN
""";
        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);

        // Capture while BGM is silent
        Assert.False(engine.Audio.GetBgmChannel().IsPlaying);
        using EngineSaveState silentSnap = engine.CaptureSaveState();

        // Now start BGM live
        engine.Audio.PlayBgm("sound/battle.ogg", volume: 65, loop: true);
        Assert.True(engine.Audio.GetBgmChannel().IsPlaying);

        // Restore with RestoreAudio = false -> live BGM remains untouched
        Assert.True(engine.RestoreSaveState(silentSnap, new SaveStateRestoreOptions { PushUndoCheckpoint = false, RestoreAudio = false }).Succeeded);
        Assert.True(engine.Audio.GetBgmChannel().IsPlaying);
        Assert.Equal("sound/battle.ogg", engine.Audio.GetBgmChannel().VirtualPath);

        // Restore with RestoreAudio = true -> live BGM is stopped cleanly
        Assert.True(engine.RestoreSaveState(silentSnap, new SaveStateRestoreOptions { PushUndoCheckpoint = false, RestoreAudio = true }).Succeeded);
        Assert.False(engine.Audio.GetBgmChannel().IsPlaying);
    }

    [Fact]
    public void EventStackAndRepeatLoop_PreservedAcrossBinaryRoundTrip()
    {
        const string erb = """
@EVENTFIRST
#PRI
FLAG:1 = 10
REPEAT 3
    FLAG:2 += COUNT + 1
    IF COUNT == 1
        INPUT
        FLAG:3 = RESULT
    ENDIF
REND
RETURN

@EVENTFIRST
#LATER
FLAG:4 = FLAG:2 + FLAG:3
QUIT
RETURN
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);

        byte[] hssBytes;
        using (var src = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default))
        {
            src.StartSystemFlow(SystemPhaseKind.First);
            StepUntilNotRunning(src);
            Assert.Equal(EngineStepStatus.WaitingInput, src.Status);
            Assert.Equal(10L, src.FastVariables!.GetInt("FLAG", 1));
            Assert.Equal(3L, src.FastVariables.GetInt("FLAG", 2)); // 1 + 2
            hssBytes = src.ExportSaveState();
        }

        // Import into fresh engine via non-seekable-like Stream path and verify REPEAT completes & #LATER fires!
        using var dst = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        using var ms = new MemoryStream(hssBytes, writable: false);
        SaveStateRestoreResult res = dst.ImportSaveState(ms, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
        Assert.True(res.Succeeded, res.ErrorMessage);

        dst.SubmitInput(new InputResponse(dst.PendingInputRequest!.GenerationId, IntValue: 50));
        StepUntilNotRunning(dst);
        Assert.Equal(EngineStepStatus.Completed, dst.Status);
        Assert.Equal(6L, dst.FastVariables!.GetInt("FLAG", 2));  // 1 + 2 + 3
        Assert.Equal(50L, dst.FastVariables.GetInt("FLAG", 3));
        Assert.Equal(56L, dst.FastVariables.GetInt("FLAG", 4));  // #LATER event handler ran!
    }

    [Fact]
    public void PreLoadUndo_WhenMaxUndoStepsZero_DoesNotPushCheckpoint_AndUndoRestoresActiveBoundRef()
    {
        const string erb = """
@MAIN
#DIM DYNAMIC ARR, 3
ARR:1 = 10
FLAG:0 = 1
CALL INNER, ARR
FLAG:1 = ARR:1
RETURN

@INNER(R)
#DIM REF R, 0
INPUT
R:1 += RESULT
INPUT
R:1 += RESULT * 10
RETURN
""";
        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);
        using EngineSaveState firstPromptSnap = engine.CaptureSaveState();

        // Advance past first INPUT with +5 -> ARR:1 is now 15, paused at second INPUT inside @INNER with live #DIM REF R!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 5));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        // MaxUndoSteps = 0 -> PushUndoCheckpoint = true stays safe with UndoCount == 0
        engine.MaxUndoSteps = 0;
        Assert.True(engine.RestoreSaveState(firstPromptSnap, new SaveStateRestoreOptions { PushUndoCheckpoint = true }).Succeeded);
        Assert.Equal(0, engine.UndoCount);

        // Re-enable undo, advance to second INPUT (+5 -> ARR:1 == 15), then load firstPromptSnap with PushUndoCheckpoint = true
        engine.MaxUndoSteps = 2;
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 5));
        StepUntilNotRunning(engine);
        Assert.True(engine.RestoreSaveState(firstPromptSnap, new SaveStateRestoreOptions { PushUndoCheckpoint = true }).Succeeded);

        // Undo brings us back to second INPUT inside @INNER with R still bound to ARR (where ARR:1 == 15)!
        Assert.True(engine.TryUndo());
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 3));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(45L, engine.FastVariables!.GetInt("FLAG", 1)); // 10 + 5 + 30 == 45
    }

    [Fact]
    public void DynamicFunctionStaticSlots_ReversedCreationOrderAcrossEngines_ResetsStaleAndRebindsRefByName()
    {
        const string erb = """
@MAIN
CALL USE_FOO_REF
RETURN

@USE_FOO_REF
#DIM REF R, 0
REFBYNAME R, "LOCAL@FOO"
INPUT
R:1 += RESULT
RETURN

@FOO
RETURN

@BAR
RETURN
""";
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);

        // Strip LOCAL@FOO and LOCAL@BAR from module static descriptors to exercise runtime dynamic auto-provisioning
        // for existing functions in reversed creation order across Engine A and Engine B.
        ImmutableArray<VariableSlotDescriptor> strippedStatics =
            [.. compiled.Module.StaticVariables.Where(static v =>
                !v.Name.Equals("LOCAL@FOO", StringComparison.OrdinalIgnoreCase) &&
                !v.Name.Equals("LOCAL@BAR", StringComparison.OrdinalIgnoreCase))];
        var testModule = new BytecodeModule
        {
            Header = compiled.Module.Header with { StaticVariableCount = (uint)strippedStatics.Length },
            CompilerOptions = compiled.Module.CompilerOptions,
            ReplaceConfig = compiled.Module.ReplaceConfig,
            Instructions = compiled.Module.Instructions,
            IntConstants = compiled.Module.IntConstants,
            StringConstants = compiled.Module.StringConstants,
            Functions = compiled.Module.Functions,
            EventGroups = compiled.Module.EventGroups,
            StaticVariables = strippedStatics,
            DefinedMacros = compiled.Module.DefinedMacros,
            SourceMap = compiled.Module.SourceMap,
            DefaultFunctionStaticSizes = compiled.Module.DefaultFunctionStaticSizes,
        };

        // Engine A creates dynamic LOCAL@FOO first (gets slot N), sets LOCAL@FOO:1 = 111, binds REF R to LOCAL@FOO, pauses at INPUT.
        byte[] hssFromA;
        int fooSlotInA;
        using (var engineA = new EmueraEngine(testModule, vfs, RuntimeOptions.Default))
        {
            Assert.True(engineA.FastVariables!.TryResolveSlot("LOCAL@FOO", out fooSlotInA));
            engineA.FastVariables.SetInt1D(fooSlotInA, 1, 111L);
            engineA.PushEntryFrame(testModule.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
            StepUntilNotRunning(engineA);
            Assert.Equal(EngineStepStatus.WaitingInput, engineA.Status);
            hssFromA = engineA.ExportSaveState();
        }

        // Engine B creates LOCAL@BAR FIRST (taking colliding slot N with value 999!) and LOCAL@FOO SECOND (slot N+1 with value 777!).
        using var engineB = new EmueraEngine(testModule, vfs, RuntimeOptions.Default);
        Assert.True(engineB.FastVariables!.TryResolveSlot("LOCAL@BAR", out int barSlotInB));
        Assert.True(engineB.FastVariables.TryResolveSlot("LOCAL@FOO", out int fooSlotInB));
        Assert.Equal(fooSlotInA, barSlotInB);
        Assert.NotEqual(fooSlotInA, fooSlotInB);
        engineB.FastVariables.SetInt1D(barSlotInB, 1, 999L);
        engineB.FastVariables.SetInt1D(fooSlotInB, 1, 777L);

        // Import A's save state into B with PushUndoCheckpoint = true and MaxUndoSteps = 4 so both input + F4 load undo cleanly.
        engineB.MaxUndoSteps = 4;
        SaveStateRestoreResult importRes = engineB.ImportSaveState(hssFromA, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
        Assert.True(importRes.Succeeded, importRes.ErrorMessage);

        // Stale colliding LOCAL@BAR (slot N) MUST be reset to 0, while LOCAL@FOO (slot N+1) MUST hold 111!
        Assert.Equal(0L, engineB.FastVariables.GetInt1D(barSlotInB, 1));
        Assert.Equal(111L, engineB.FastVariables.GetInt1D(fooSlotInB, 1));

        // Submit +22 -> #DIM REF R must write to LOCAL@FOO (slot N+1 -> 133), NEVER to colliding LOCAL@BAR (slot N -> 0)!
        engineB.SubmitInput(new InputResponse(engineB.PendingInputRequest!.GenerationId, IntValue: 22));
        StepUntilNotRunning(engineB);
        Assert.Equal(EngineStepStatus.Completed, engineB.Status);
        Assert.Equal(133L, engineB.FastVariables.GetInt1D(fooSlotInB, 1));
        Assert.Equal(0L, engineB.FastVariables.GetInt1D(barSlotInB, 1));

        // Undo #1 (input +22) -> back to post-load state (LOCAL@FOO=111, LOCAL@BAR=0)
        Assert.True(engineB.TryUndo());
        Assert.Equal(111L, engineB.FastVariables.GetInt1D(fooSlotInB, 1));
        Assert.Equal(0L, engineB.FastVariables.GetInt1D(barSlotInB, 1));

        // Undo #2 (F4 load) -> back to B's pre-load state (LOCAL@BAR=999, LOCAL@FOO=777)!
        Assert.True(engineB.TryUndo());
        Assert.Equal(999L, engineB.FastVariables.GetInt1D(barSlotInB, 1));
        Assert.Equal(777L, engineB.FastVariables.GetInt1D(fooSlotInB, 1));
    }

    [Fact]
    public void AtomicRestore_CorruptPngInvalidBoundRefInvalidEventCursorAndCorruptDataTable_LeavesLiveEngineAndUndoUntouched()
    {
        const string erb = """
@MAIN
FLAG:0 = 555
GCREATE 10, 4, 4
GCLEAR 10, 0xFFFF0000
SPRITECREATE "KEEP", 10
INPUT
RETURN
""";
        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(0, engine.UndoCount);

        using EngineSaveState baseline = engine.CaptureSaveState();
        EngineSaveStatePayload basePayload = baseline.RequirePayload();

        void AssertLiveUntouched()
        {
            Assert.Equal(555L, engine.FastVariables!.GetInt("FLAG", 0));
            Assert.Equal(0xFFFF0000L, engine.Graphics.GetColor(10, 0, 0));
            Assert.True(engine.Sprites.Exists("KEEP"));
            Assert.Equal(0, engine.UndoCount);
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        }

        // 1. Corrupt embedded PNG in GraphicsSaveStateSnapshot
        using (var badGfxState = new EngineSaveState(
            baseline.Metadata,
            new EngineSaveStatePayload
            {
                Variables = basePayload.Variables,
                Characters = basePayload.Characters,
                CallStack = basePayload.CallStack,
                EventStack = basePayload.EventStack,
                SystemFlow = basePayload.SystemFlow,
                Console = basePayload.Console,
                Graphics = new GraphicsSaveStateSnapshot
                {
                    Surfaces =
                    [
                        new GraphicsSurfaceSaveStateEntry
                        {
                            Id = 10,
                            Width = 4,
                            Height = 4,
                            InstanceToken = 1,
                            MutationVersion = 1,
                            BrushColorArgb = 0xFFFFFFFFu,
                            PenColorArgb = 0xFFFFFFFFu,
                            PenWidth = 1f,
                            DashStyle = GraphicsDashStyle.Solid,
                            DashCap = GraphicsDashCap.Flat,
                            FontFamily = "MS Gothic",
                            FontSize = 18f,
                            FontStyle = FontStyleFlags.Regular,
                            EncodedPng = [0xDE, 0xAD, 0xBE, 0xEF],
                        },
                    ],
                    MemorySavedImages = [],
                },
                Sprites = basePayload.Sprites,
                Engine = basePayload.Engine,
            }))
        {
            SaveStateRestoreResult r = engine.RestoreSaveState(badGfxState, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
            Assert.False(r.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.CorruptPayload, r.FailureReason);
            AssertLiveUntouched();
        }

        // 2. Corrupt embedded PNG in SpriteSaveStateSnapshot
        using (var badSpriteState = new EngineSaveState(
            baseline.Metadata,
            new EngineSaveStatePayload
            {
                Variables = basePayload.Variables,
                Characters = basePayload.Characters,
                CallStack = basePayload.CallStack,
                EventStack = basePayload.EventStack,
                SystemFlow = basePayload.SystemFlow,
                Console = basePayload.Console,
                Graphics = new GraphicsSaveStateSnapshot { Surfaces = [], MemorySavedImages = [] },
                Sprites = new SpriteSaveStateSnapshot(
                [
                    new DynamicSpriteSaveStateEntry(
                        "BROKEN_SPR",
                        4,
                        4,
                        0,
                        0,
                        false,
                        [new SpriteFrameSaveStateEntry(null, 0, 0, 4, 4, 0, 0, 0, null, 0, [0x01, 0x02, 0x03])]),
                ]),
                Engine = basePayload.Engine,
            }))
        {
            SaveStateRestoreResult r = engine.RestoreSaveState(badSpriteState, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
            Assert.False(r.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.CorruptPayload, r.FailureReason);
            AssertLiveUntouched();
        }

        // 3. Invalid BoundRefTarget (out-of-range FrameIndex = 99)
        CallFrameSaveState baseFrame = basePayload.CallStack[0];
        CallFrameSaveState badRefFrame = baseFrame with
        {
            LocalSlots =
            [
                new FrameLocalSaveState(
                    LocalSlotIndex: 0,
                    Name: "BAD_REF",
                    ValueKind: VariableValueKind.Int,
                    Scope: VariableScopeKind.Reference,
                    Rank: 1,
                    Dim0: 4,
                    Dim1: 1,
                    Dim2: 1,
                    Offset: 0,
                    TotalLength: 4,
                    IsBoundRef: true,
                    IntArray: null,
                    StrArray: null,
                    BoundRefTarget: new BoundRefTargetSaveState(BoundRefTargetKind.FrameLocalSlot, FrameIndex: 99, LocalSlotIndex: 0)),
            ],
        };
        using (var badRefState = new EngineSaveState(
            baseline.Metadata,
            new EngineSaveStatePayload
            {
                Variables = basePayload.Variables,
                Characters = basePayload.Characters,
                CallStack = [badRefFrame],
                EventStack = basePayload.EventStack,
                SystemFlow = basePayload.SystemFlow,
                Console = basePayload.Console,
                Graphics = new GraphicsSaveStateSnapshot { Surfaces = [], MemorySavedImages = [] },
                Sprites = basePayload.Sprites,
                Engine = basePayload.Engine,
            }))
        {
            SaveStateRestoreResult r = engine.RestoreSaveState(badRefState, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
            Assert.False(r.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.InvalidState, r.FailureReason);
            AssertLiveUntouched();
        }

        // 4. Invalid EventStack FunctionId
        using (var badEventState = new EngineSaveState(
            baseline.Metadata,
            new EngineSaveStatePayload
            {
                Variables = basePayload.Variables,
                Characters = basePayload.Characters,
                CallStack = basePayload.CallStack,
                EventStack =
                [
                    new EventDispatchCursorSaveState(
                        "EVENTFIRST",
                        CallerStackDepth: 0,
                        HasOnly: false,
                        CurrentTier: 2,
                        IndexInTier: 0,
                        ActiveHandler: new EventHandlerEntry(99999, EventDirectiveFlags.None, 0),
                        PriorityTiers: [[], [], [], []]),
                ],
                SystemFlow = basePayload.SystemFlow,
                Console = basePayload.Console,
                Graphics = new GraphicsSaveStateSnapshot { Surfaces = [], MemorySavedImages = [] },
                Sprites = basePayload.Sprites,
                Engine = basePayload.Engine,
            }))
        {
            SaveStateRestoreResult r = engine.RestoreSaveState(badEventState, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
            Assert.False(r.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.InvalidState, r.FailureReason);
            AssertLiveUntouched();
        }

        // 5. Corrupt DataTable XML
        VariableStoreSaveStateSnapshot badDtVars = basePayload.Variables with
        {
            DataTables = [new DataTableSaveStateEntry("BROKEN_DT", "<bad-xml", "<bad-xml", true, false, false, false)],
        };
        using (var badDtState = new EngineSaveState(
            baseline.Metadata,
            new EngineSaveStatePayload
            {
                Variables = badDtVars,
                Characters = basePayload.Characters,
                CallStack = basePayload.CallStack,
                EventStack = basePayload.EventStack,
                SystemFlow = basePayload.SystemFlow,
                Console = basePayload.Console,
                Graphics = new GraphicsSaveStateSnapshot { Surfaces = [], MemorySavedImages = [] },
                Sprites = basePayload.Sprites,
                Engine = basePayload.Engine,
            }))
        {
            SaveStateRestoreResult r = engine.RestoreSaveState(badDtState, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
            Assert.False(r.Succeeded);
            Assert.Equal(SaveStateRestoreFailureReason.CorruptPayload, r.FailureReason);
            AssertLiveUntouched();
        }
    }

    [Fact]
    public void SaveStateRoundTrip_PreservesPendingInputIsButtonOnlyForMemoryAndHss()
    {
        const string erb = """
@MAIN
PRINTBUTTON "[1] Pick", 1
PRINTL
BINPUT
INPUT
RETURN
""";

        using EmueraEngine src = CompileAndCreateEngine(erb);
        StepUntilNotRunning(src);
        Assert.Equal(EngineStepStatus.WaitingInput, src.Status);
        Assert.True(src.PendingInputRequest!.IsButtonOnly);

        using EngineSaveState memButtonOnly = src.CaptureSaveState();
        byte[] hssButtonOnly = src.ExportSaveState();

        src.SubmitInput(new InputResponse(src.PendingInputRequest.GenerationId, IntValue: 1));
        StepUntilNotRunning(src);
        Assert.Equal(EngineStepStatus.WaitingInput, src.Status);
        Assert.False(src.PendingInputRequest!.IsButtonOnly);

        byte[] hssRegularInput = src.ExportSaveState();

        // Memory-tier restore preserves IsButtonOnly == true
        SaveStateRestoreResult memRestore = src.RestoreSaveState(memButtonOnly);
        Assert.True(memRestore.Succeeded, memRestore.ErrorMessage);
        Assert.True(src.PendingInputRequest!.IsButtonOnly);

        // .hss v1 binary codec restores IsButtonOnly == true for BINPUT and false for INPUT
        using EmueraEngine dst = CompileAndCreateEngine(erb);
        SaveStateRestoreResult binputRestore = dst.ImportSaveState(hssButtonOnly);
        Assert.True(binputRestore.Succeeded, binputRestore.ErrorMessage);
        Assert.True(dst.PendingInputRequest!.IsButtonOnly);

        SaveStateRestoreResult inputRestore = dst.ImportSaveState(hssRegularInput);
        Assert.True(inputRestore.Succeeded, inputRestore.ErrorMessage);
        Assert.False(dst.PendingInputRequest!.IsButtonOnly);
    }

    private static EngineSaveState WithMadeUpSlots(EngineSaveState state, int count, Func<int, int> slotId, string prefix = "ZZ")
    {
        EngineSaveStatePayload p = state.RequirePayload();
        VariableSlotSaveStateEntry[] made = [.. Enumerable.Range(0, count).Select(i => new VariableSlotSaveStateEntry(
            slotId(i), prefix + i, VariableValueKind.Int, VariableScopeKind.FunctionStatic, 1, 0, 1, 1, 0, false, false, true, false,
            VariableSlotStorageEncoding.Unallocated, null, 0, null, null, 0, null))];
        return new EngineSaveState(state.Metadata, new EngineSaveStatePayload
        {
            Variables = p.Variables with { AllocatedSlots = [.. p.Variables.AllocatedSlots, .. made] },
            Characters = p.Characters, CallStack = p.CallStack, EventStack = p.EventStack, SystemFlow = p.SystemFlow,
            Console = p.Console, Graphics = p.Graphics, Sprites = p.Sprites, Engine = p.Engine, ObjectOwners = p.ObjectOwners,
        });
    }

    [Fact]
    public void ImportingAStateWithManyRunTimeSlots_TakesTimeInProportionToThem()
    {
        TimeSpan Restore(Func<int, int> slotId)
        {
            using EmueraEngine engine = CompileAndCreateEngine("@MAIN\nINPUT\n");
            StepUntilNotRunning(engine);
            using EngineSaveState state = engine.CaptureSaveState();
            byte[] crafted = SaveStateCodec.Serialize(WithMadeUpSlots(state, 60_000, slotId));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            SaveStateRestoreResult result = engine.ImportSaveState(crafted);
            Assert.True(result.Succeeded, result.ErrorMessage);
            return watch.Elapsed;
        }

        TimeSpan taken = Restore(_ => 0);
        TimeSpan distinct = Restore(i => 1_000_000 + i);

        Assert.True(distinct < TimeSpan.FromSeconds(2) + (taken * 5), $"{distinct} against {taken}");
    }

    [Fact]
    public void ASavedSlotNumberFarAboveTheGames_IsNotReused()
    {
        using EmueraEngine engine = CompileAndCreateEngine(
            "@MAIN\nINPUT\nSETVAR \"LOCAL@OTHER:0\", 5\nINPUT\n@OTHER\nA = 1\n");
        StepUntilNotRunning(engine);
        using EngineSaveState state = engine.CaptureSaveState();
        for (int i = 0; i < 64; i++)
        {
            int asked = (int)Math.Min((long)(i + 1) << 24, (1 << 30) - 1);
            SaveStateRestoreResult result = engine.ImportSaveState(
                SaveStateCodec.Serialize(WithMadeUpSlots(state, 1, _ => asked - 1, $"ZZ{i}_")));
            Assert.True(result.Succeeded, result.ErrorMessage);
        }

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);

        Assert.NotEmpty(engine.ExportSaveState());
    }

    [Fact]
    public void AStateWithABadMusicPath_IsLoadedAndTheFailureReported()
    {
        const string erb = "@MAIN\nFLAG:0 = 1\nPLAYBGM \"../x.wav\"\nINPUT\n";
        using EmueraEngine writer = CompileAndCreateEngine(erb);
        StepUntilNotRunning(writer);
        byte[] saved = writer.ExportSaveState();

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        using var reader = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default, audio: new CrossPlatformAudioMixer(vfs));
        reader.ApplyGameData(CreateMinimalGameData(1000, "SaveStateEngineTest", 100));

        SaveStateRestoreResult result = reader.ImportSaveState(saved);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Contains(reader.TraceLog, d => d.Category == "Audio");
    }

    private static EmueraEngine CompileAndCreateEngineWithGameBase(
        string erbSource,
        GameBaseData gameBase,
        InMemoryWritableStorage? storage = null,
        string? erHeader = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erbSource);
        if (erHeader is not null)
        {
            vfs.AddFile("ERB/HEADER.ERH", erHeader);
        }

        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult compiled = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(compiled.Module, vfs, RuntimeOptions.Default);
        GameData gameData = CreateMinimalGameData(gameBase.Code, gameBase.Title, gameBase.Version);
        gameData = new GameData
        {
            GameBase = gameBase,
            ReplaceConfig = gameData.ReplaceConfig,
            RenameDictionary = gameData.RenameDictionary,
            VariableSizes = gameData.VariableSizes,
            NameTables = gameData.NameTables,
            ItemPrices = gameData.ItemPrices,
            Characters = gameData.Characters,
            SpCharacters = gameData.SpCharacters,
            ErdDefinitions = gameData.ErdDefinitions,
            VarExtDefinitions = gameData.VarExtDefinitions,
            Resources = gameData.Resources,
        };
        engine.ApplyGameData(gameData);
        if (storage is not null)
        {
            engine.ConfigureWritableStorage(storage);
        }

        return engine;
    }

    [Theory]
    [InlineData("wrong_type", 600L, 7153L, 900L, EraSaveFileType.Global, 4L)]
    [InlineData("wrong_code", 600L, 9999L, 900L, EraSaveFileType.Normal, 2L)]
    [InlineData("below_allow", 600L, 7153L, 599L, EraSaveFileType.Normal, 3L)]
    [InlineData("older_no_allow", -1L, 7153L, 899L, EraSaveFileType.Normal, 3L)]
    [InlineData("newer_no_allow", -1L, 7153L, 901L, EraSaveFileType.Normal, 3L)]
    public void LoadFromSlot_RejectsInvalidSaveHeader_AndLeavesLiveStateUntouched(
        string scenario,
        long allowVersion,
        long headerCode,
        long headerVersion,
        EraSaveFileType headerType,
        long expectedCheckCode)
    {
        _ = scenario;
        var storage = new InMemoryWritableStorage();
        var gameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = allowVersion };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", gameBase, storage);
        engine.FastVariables!.SetInt("FLAG", 777L, 1);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(headerCode, headerVersion, "BadSlot", headerType),
        };
        snap.Variables["FLAG"] = EraSaveValue.FromIntArray([0L, 123L]);
        string relPath = storage.GetSaveSlotVirtualPath(0, engine.Options.UseSaveFolder);
        storage.WriteAllBytes(relPath, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));

        Assert.Equal(expectedCheckCode, engine.CheckSaveSlot(0, out _));
        Assert.False(engine.LoadFromSlot(0));
        Assert.Equal(777L, engine.FastVariables.GetInt("FLAG", 1));
    }

    [Theory]
    [InlineData(7153L, 900L, 600L, 7153L, 600L)]   // Lower bound inclusive (AllowVersion)
    [InlineData(7153L, 900L, 600L, 7153L, 900L)]   // Exact Version match with AllowVersion
    [InlineData(7153L, 900L, 600L, 7153L, 901L)]   // Above Version accepted when AllowVersion >= 0
    [InlineData(7153L, 900L, -1L, 7153L, 900L)]    // Exact Version match when AllowVersion < 0
    [InlineData(0L, 900L, 600L, 9999L, 800L)]      // GameBase.Code == 0 skips code check
    [InlineData(7153L, 0L, -1L, 7153L, 9999L)]     // GameBase.Version == 0 skips version check
    public void LoadFromSlot_AcceptsValidSaveHeader(
        long gameCode,
        long gameVersion,
        long allowVersion,
        long headerCode,
        long headerVersion)
    {
        var storage = new InMemoryWritableStorage();
        var gameBase = new GameBaseData { Code = gameCode, Title = "HeaderTest", Version = gameVersion, AllowVersion = allowVersion };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", gameBase, storage);
        engine.FastVariables!.SetInt("FLAG", 777L, 1);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(headerCode, headerVersion, "ValidSlot", EraSaveFileType.Normal),
        };
        snap.Variables["FLAG"] = EraSaveValue.FromIntArray([0L, 123L]);
        string relPath = storage.GetSaveSlotVirtualPath(0, engine.Options.UseSaveFolder);
        storage.WriteAllBytes(relPath, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));

        Assert.Equal(0L, engine.CheckSaveSlot(0, out string summary));
        Assert.Equal("ValidSlot", summary);
        Assert.True(engine.LoadFromSlot(0));
        Assert.Equal(123L, engine.FastVariables.GetInt("FLAG", 1));
    }

    [Theory]
    [InlineData(true, 600L, 7153L, 900L, EraSaveFileType.Normal, 4L)]
    [InlineData(true, 600L, 9999L, 900L, EraSaveFileType.Global, 2L)]
    [InlineData(true, 600L, 7153L, 599L, EraSaveFileType.Global, 3L)]
    [InlineData(true, -1L, 7153L, 899L, EraSaveFileType.Global, 3L)]
    [InlineData(true, -1L, 7153L, 901L, EraSaveFileType.Global, 3L)]
    [InlineData(false, 600L, 9999L, 900L, EraSaveFileType.Global, 2L)]
    [InlineData(false, 600L, 7153L, 599L, EraSaveFileType.Global, 3L)]
    [InlineData(false, -1L, 7153L, 899L, EraSaveFileType.Global, 3L)]
    [InlineData(false, -1L, 7153L, 901L, EraSaveFileType.Global, 3L)]
    public void LoadGlobal_RejectsInvalidSaveHeader_ForStorageAndMemoryFallback(
        bool useStorage,
        long allowVersion,
        long headerCode,
        long headerVersion,
        EraSaveFileType headerType,
        long expectedCheckCode)
    {
        var storage = useStorage ? new InMemoryWritableStorage() : null;
        var initialGameBase = new GameBaseData { Code = headerCode, Title = "HeaderTest", Version = headerVersion, AllowVersion = -1L };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", initialGameBase, storage);

        if (useStorage)
        {
            var snap = new EraSaveSnapshot
            {
                Header = new EraSaveHeader(headerCode, headerVersion, string.Empty, headerType),
            };
            snap.Variables["GLOBAL"] = EraSaveValue.FromIntArray([123L]);
            string rel = storage!.GetGlobalSaveVirtualPath(engine.Options.UseSaveFolder);
            storage.WriteAllBytes(rel, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));
        }
        else
        {
            // Save into _memoryGlobalSnapshot under headerCode/headerVersion, then switch GameBase to target version/code.
            engine.FastVariables!.SetInt("GLOBAL", 123L, 0);
            engine.SaveGlobal();
        }

        // Switch engine GameBase to target (Code=7153, Version=900, AllowVersion=allowVersion)
        engine.ApplyGameData(new GameData
        {
            GameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = allowVersion },
            ReplaceConfig = ReplaceConfiguration.Default,
            RenameDictionary = new Dictionary<string, string>(),
            VariableSizes = new Dictionary<string, int[]>(),
            NameTables = new Dictionary<string, CsvNameTable>(),
            ItemPrices = [],
            Characters = new Dictionary<int, CharacterTemplate>(),
            SpCharacters = new Dictionary<int, CharacterTemplate>(),
            ErdDefinitions = [],
            VarExtDefinitions = [],
            Resources = ResourceCatalog.Empty,
        });
        engine.FastVariables!.SetInt("GLOBAL", 555L, 0);

        Assert.Equal(expectedCheckCode, engine.CheckGlobalData(out _));
        Assert.False(engine.LoadGlobal());
        Assert.Equal(555L, engine.FastVariables.GetInt("GLOBAL", 0));
    }

    [Theory]
    [InlineData(true, 600L)]
    [InlineData(true, 901L)]
    [InlineData(false, 600L)]
    [InlineData(false, 901L)]
    public void LoadGlobal_AcceptsVersionAtOrAboveAllowVersion_ForStorageAndMemoryFallback(
        bool useStorage,
        long headerVersion)
    {
        var storage = useStorage ? new InMemoryWritableStorage() : null;
        var initialGameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = headerVersion, AllowVersion = -1L };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", initialGameBase, storage);

        if (useStorage)
        {
            var snap = new EraSaveSnapshot
            {
                Header = new EraSaveHeader(7153L, headerVersion, string.Empty, EraSaveFileType.Global),
            };
            snap.Variables["GLOBAL"] = EraSaveValue.FromIntArray([123L]);
            string rel = storage!.GetGlobalSaveVirtualPath(engine.Options.UseSaveFolder);
            storage.WriteAllBytes(rel, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));
        }
        else
        {
            engine.FastVariables!.SetInt("GLOBAL", 123L, 0);
            engine.SaveGlobal();
        }

        engine.ApplyGameData(new GameData
        {
            GameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = 600L },
            ReplaceConfig = ReplaceConfiguration.Default,
            RenameDictionary = new Dictionary<string, string>(),
            VariableSizes = new Dictionary<string, int[]>(),
            NameTables = new Dictionary<string, CsvNameTable>(),
            ItemPrices = [],
            Characters = new Dictionary<int, CharacterTemplate>(),
            SpCharacters = new Dictionary<int, CharacterTemplate>(),
            ErdDefinitions = [],
            VarExtDefinitions = [],
            Resources = ResourceCatalog.Empty,
        });
        engine.FastVariables!.SetInt("GLOBAL", 555L, 0);

        Assert.Equal(0L, engine.CheckGlobalData(out _));
        Assert.True(engine.LoadGlobal());
        Assert.Equal(123L, engine.FastVariables.GetInt("GLOBAL", 0));
    }

    [Theory]
    [InlineData(600L, 7153L, 900L, EraSaveFileType.Normal, 4L)]
    [InlineData(600L, 9999L, 900L, EraSaveFileType.Var, 2L)]
    [InlineData(600L, 7153L, 599L, EraSaveFileType.Var, 3L)]
    [InlineData(-1L, 7153L, 899L, EraSaveFileType.Var, 3L)]
    [InlineData(-1L, 7153L, 901L, EraSaveFileType.Var, 3L)]
    public void LoadVarData_RejectsInvalidSaveHeader_AndLeavesLiveStateUntouched(
        long allowVersion,
        long headerCode,
        long headerVersion,
        EraSaveFileType headerType,
        long expectedCheckCode)
    {
        var storage = new InMemoryWritableStorage();
        var gameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = allowVersion };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", gameBase, storage, erHeader: "#DIM MYVAR\n");
        Assert.True(engine.FastVariables!.TryResolveSlot("MYVAR", out int myVarSlot));
        engine.FastVariables.SetInt0D(myVarSlot, 444L);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(headerCode, headerVersion, "VarDesc", headerType),
        };
        snap.Variables["MYVAR"] = EraSaveValue.FromInt(999L);
        string rel = storage.GetDatVirtualPath("testvar", isCharaVar: false);
        storage.WriteAllBytes(rel, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));

        Assert.Equal(expectedCheckCode, engine.CheckDatFile("testvar", isCharaVar: false, out _));
        Assert.False(engine.LoadVarData("testvar"));
        Assert.Equal(444L, engine.FastVariables.GetInt0D(myVarSlot));
    }

    [Fact]
    public void LoadVarData_AcceptsVersionAboveGameVersion_WhenAllowVersionConfigured()
    {
        var storage = new InMemoryWritableStorage();
        var gameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = 600L };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", gameBase, storage, erHeader: "#DIM MYVAR\n");
        Assert.True(engine.FastVariables!.TryResolveSlot("MYVAR", out int myVarSlot));
        engine.FastVariables.SetInt0D(myVarSlot, 444L);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(7153L, 901L, "VarDesc", EraSaveFileType.Var),
        };
        snap.Variables["MYVAR"] = EraSaveValue.FromInt(999L);
        string rel = storage.GetDatVirtualPath("testvar", isCharaVar: false);
        storage.WriteAllBytes(rel, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));

        Assert.Equal(0L, engine.CheckDatFile("testvar", isCharaVar: false, out _));
        Assert.True(engine.LoadVarData("testvar"));
        Assert.Equal(999L, engine.FastVariables.GetInt0D(myVarSlot));
    }

    [Theory]
    [InlineData(600L, 7153L, 900L, EraSaveFileType.Var, 4L)]
    [InlineData(600L, 9999L, 900L, EraSaveFileType.CharVar, 2L)]
    [InlineData(600L, 7153L, 599L, EraSaveFileType.CharVar, 3L)]
    [InlineData(-1L, 7153L, 899L, EraSaveFileType.CharVar, 3L)]
    [InlineData(-1L, 7153L, 901L, EraSaveFileType.CharVar, 3L)]
    public void LoadCharaData_RejectsInvalidSaveHeader_AndLeavesLiveStateUntouched(
        long allowVersion,
        long headerCode,
        long headerVersion,
        EraSaveFileType headerType,
        long expectedCheckCode)
    {
        var storage = new InMemoryWritableStorage();
        var gameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = allowVersion };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", gameBase, storage);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(headerCode, headerVersion, "CharaDesc", headerType),
        };
        snap.Characters.Add(new EraCharacterSaveData { No = 42, Name = "Alice" });
        string rel = storage.GetDatVirtualPath("testchara", isCharaVar: true);
        storage.WriteAllBytes(rel, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));

        Assert.Equal(expectedCheckCode, engine.CheckDatFile("testchara", isCharaVar: true, out _));
        Assert.False(engine.LoadCharaData("testchara"));
        Assert.Equal(0, engine.FastCharacters!.Count);
    }

    [Fact]
    public void LoadCharaData_AcceptsVersionAboveGameVersion_WhenAllowVersionConfigured()
    {
        var storage = new InMemoryWritableStorage();
        var gameBase = new GameBaseData { Code = 7153L, Title = "HeaderTest", Version = 900L, AllowVersion = 600L };
        using EmueraEngine engine = CompileAndCreateEngineWithGameBase("@MAIN\nRETURN\n", gameBase, storage);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(7153L, 901L, "CharaDesc", EraSaveFileType.CharVar),
        };
        snap.Characters.Add(new EraCharacterSaveData { No = 42, Name = "Alice" });
        string rel = storage.GetDatVirtualPath("testchara", isCharaVar: true);
        storage.WriteAllBytes(rel, EraSaveSerializer.Save(snap, EraSaveFormat.Binary));

        Assert.Equal(0L, engine.CheckDatFile("testchara", isCharaVar: true, out _));
        Assert.True(engine.LoadCharaData("testchara"));
        Assert.Equal(1, engine.FastCharacters!.Count);
    }

    [Fact]
    public void LoadGlobal_ResetsGlobalVarExt_AndPreservesStaticVarExtAndUnsavedGlobals()
    {
        using var kit = new LinkerTestKit();
        PluginPackage plugin = kit.Plugin(
            "plug.global",
            "@TOUCH\nSAVED_PG = 11\nTRANSIENT_PG = 22\n",
            ["TOUCH()=TOUCH"],
            "#DIM GLOBAL SAVEDATA SAVED_PG\n#DIM GLOBAL TRANSIENT_PG\n");

        const string Header =
            "#HPR_INSTR TOUCH()\n" +
            "#DIM GLOBAL G_INT\n" +
            "#DIMS GLOBAL G_STR\n" +
            "#DIM GLOBAL SAVEDATA G_INIT = 5\n";
        const string Script =
            "@MAIN\n" +
            "SAVEGLOBAL\n" +
            "GLOBAL:0 = 77\n" +
            "G_INT = 88\n" +
            "G_STR '= \"dirty\"\n" +
            "G_INIT = 99\n" +
            "TOUCH\n" +
            "RETURN\n";

        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = LinkerTestKit.Game(Script, Header, [plugin]);
        host.Engine.ConfigureWritableStorage(storage);
        VariableStore vars = host.Engine.FastVariables!;
        vars.Maps.RegisterVarExt("G_MAP", isSavedata: false, isGlobal: true);
        vars.Maps.RegisterVarExt("ST_MAP", isSavedata: false, isGlobal: false, isStatic: true);
        vars.Xmls.RegisterVarExt("G_XML", isSavedata: false, isGlobal: true);
        vars.Xmls.RegisterVarExt("ST_XML", isSavedata: false, isGlobal: false, isStatic: true);
        vars.DataTables.RegisterVarExt("G_DT", isSavedata: false, isGlobal: true);
        vars.DataTables.RegisterVarExt("ST_DT", isSavedata: false, isGlobal: false, isStatic: true);

        // Run @MAIN: SAVEGLOBAL while zero-default game globals & global VarExt are empty, then mutate everything.
        LinkerTestKit.Run(host);

        // Mutate global and static VarExt containers after SAVEGLOBAL.
        vars.Maps.Create("G_MAP");
        vars.Maps.Set("G_MAP", "k", "dirty_global");
        vars.Maps.Create("ST_MAP");
        vars.Maps.Set("ST_MAP", "k", "keep_static");
        vars.Xmls.CreateDocument("G_XML", "<g/>");
        vars.Xmls.CreateDocument("ST_XML", "<s/>");
        vars.DataTables.Create("G_DT");
        vars.DataTables.Create("ST_DT");

        // LOADGLOBAL resets global VarExt containers (RemoveEMGlobalData parity), preserves STATIC_* VarExt,
        // restores only variables present in global.sav (G_INIT and plugin SAVED_PG), leaves globals absent from
        // the file and non-saved plugin globals untouched, and keeps UnlinkedGlobalsDropped == false.
        Assert.True(host.Engine.LoadGlobal());
        Assert.False(vars.UnlinkedGlobalsDropped);

        Assert.Equal(77L, vars.GetInt("GLOBAL", 0));
        Assert.True(vars.TryResolveSlot("G_INT", out int gIntSlot));
        Assert.True(vars.TryResolveSlot("G_STR", out int gStrSlot));
        Assert.True(vars.TryResolveSlot("G_INIT", out int gInitSlot));
        Assert.True(vars.TryResolveSlot("plug.global!SAVED_PG", out int savedPgSlot));
        Assert.True(vars.TryResolveSlot("plug.global!TRANSIENT_PG", out int transientPgSlot));

        Assert.Equal(88L, vars.GetInt0D(gIntSlot));
        Assert.Equal("dirty", vars.GetStr0D(gStrSlot));
        Assert.Equal(5L, vars.GetInt0D(gInitSlot));
        Assert.Equal(0L, vars.GetInt0D(savedPgSlot));
        Assert.Equal(22L, vars.GetInt0D(transientPgSlot));

        Assert.Equal(0L, vars.Maps.Exists("G_MAP"));
        Assert.Equal(1L, vars.Maps.Exists("ST_MAP"));
        Assert.Equal("keep_static", vars.Maps.Get("ST_MAP", "k"));
        Assert.Equal(0L, vars.Xmls.Exists("G_XML"));
        Assert.Equal(1L, vars.Xmls.Exists("ST_XML"));
        Assert.Equal(0L, vars.DataTables.Exists("G_DT"));
        Assert.Equal(1L, vars.DataTables.Exists("ST_DT"));
    }
}
