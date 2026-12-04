using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class UndoDiffOptimizationTests
{
    private static EmueraEngine CompileAndCreateEngine(
        string erbSource,
        CompilerOptions? compilerOptions = null,
        RuntimeOptions? runtimeOptions = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erbSource);
        CompilerOptions opts = compilerOptions ?? CompilerOptions.Default;
        var compiler = new ErbProjectCompiler(opts);
        CompilationResult res = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(res.Module, vfs, runtimeOptions ?? RuntimeOptions.Default);
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        return engine;
    }

    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 40 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    [Fact]
    public void Undo_UnmodifiedSlots_IncurZeroDeltaRecording_AndPreserveBackingIdentity()
    {
        const string erb = """
#DIM DENSE_TOUCHED, 64
#DIM DENSE_UNTOUCHED, 64
#DIM PAGED_UNTOUCHED, 8192
#DIMS STR_UNTOUCHED, 64
#DIMS PAGED_STR_UNTOUCHED, 8192
#DIM UNALLOC_SLOT, 64

@MAIN
DENSE_TOUCHED:3 = 100
DENSE_UNTOUCHED:5 = 200
PAGED_UNTOUCHED:5000 = 300
STR_UNTOUCHED:2 '= "keep-dense"
PAGED_STR_UNTOUCHED:6000 '= "keep-paged"
FLAG:10 = 400
TFLAG:7 = 500
INPUT
; Mutate only DENSE_TOUCHED; execute no-op writes on untouched/unallocated slots
DENSE_TOUCHED:3 = 999
DENSE_UNTOUCHED:5 = 200
PAGED_UNTOUCHED:5000 = 300
STR_UNTOUCHED:2 '= "keep-dense"
PAGED_STR_UNTOUCHED:6000 '= "keep-paged"
UNALLOC_SLOT:1 = 0
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        VariableStore vars = engine.FastVariables!;
        Assert.True(vars.TryResolveSlot("DENSE_TOUCHED", out int touchedId));
        Assert.True(vars.TryResolveSlot("DENSE_UNTOUCHED", out int denseUntouchedId));
        Assert.True(vars.TryResolveSlot("PAGED_UNTOUCHED", out int pagedUntouchedId));
        Assert.True(vars.TryResolveSlot("STR_UNTOUCHED", out int strUntouchedId));
        Assert.True(vars.TryResolveSlot("PAGED_STR_UNTOUCHED", out int pagedStrUntouchedId));
        Assert.True(vars.TryResolveSlot("UNALLOC_SLOT", out int unallocId));

        VariableSlotStorage denseUntouchedSlot = vars.GetSlotOrThrow(denseUntouchedId);
        VariableSlotStorage pagedUntouchedSlot = vars.GetSlotOrThrow(pagedUntouchedId);
        VariableSlotStorage strUntouchedSlot = vars.GetSlotOrThrow(strUntouchedId);
        VariableSlotStorage pagedStrUntouchedSlot = vars.GetSlotOrThrow(pagedStrUntouchedId);

        long[]? denseIntBefore = denseUntouchedSlot.RawDenseInt;
        long[]?[]? pagedIntBefore = pagedUntouchedSlot.RawIntPages;
        string?[]? denseStrBefore = strUntouchedSlot.RawDenseStr;
        string?[]?[]? pagedStrBefore = pagedStrUntouchedSlot.RawStrPages;

        Assert.NotNull(denseIntBefore);
        Assert.NotNull(pagedIntBefore);
        Assert.NotNull(denseStrBefore);
        Assert.NotNull(pagedStrBefore);

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableUndoDelta delta = engine.TopUndoCheckpoint!.Variables!.Delta;
        Assert.True(delta.OriginalSlots.ContainsKey(touchedId));
        Assert.False(delta.OriginalSlots.ContainsKey(denseUntouchedId));
        Assert.False(delta.OriginalSlots.ContainsKey(pagedUntouchedId));
        Assert.False(delta.OriginalSlots.ContainsKey(strUntouchedId));
        Assert.False(delta.OriginalSlots.ContainsKey(pagedStrUntouchedId));
        Assert.False(delta.OriginalSlots.ContainsKey(unallocId));
        Assert.False(delta.OriginalSlots.ContainsKey(vars.FlagSlotId));
        Assert.False(delta.OriginalSlots.ContainsKey(vars.TFlagSlotId));
        Assert.True(delta.DirtySlotCount <= 3, $"Expected only mutated slots (DENSE_TOUCHED + RESULT), got {delta.DirtySlotCount}.");

        // Backing arrays of untouched slots were never cloned or swapped
        Assert.Same(denseIntBefore, denseUntouchedSlot.RawDenseInt);
        Assert.Same(pagedIntBefore, pagedUntouchedSlot.RawIntPages);
        Assert.Same(denseStrBefore, strUntouchedSlot.RawDenseStr);
        Assert.Same(pagedStrBefore, pagedStrUntouchedSlot.RawStrPages);

        Assert.True(engine.TryUndo());
        Assert.Equal(100L, vars.GetInt("DENSE_TOUCHED", 3));
        Assert.Equal(200L, vars.GetInt("DENSE_UNTOUCHED", 5));
        Assert.Equal(300L, vars.GetInt("PAGED_UNTOUCHED", 5000));
        Assert.Equal("keep-dense", vars.GetStr("STR_UNTOUCHED", 2));
        Assert.Equal("keep-paged", vars.GetStr("PAGED_STR_UNTOUCHED", 6000));
        Assert.Same(denseIntBefore, denseUntouchedSlot.RawDenseInt);
        Assert.Same(pagedIntBefore, pagedUntouchedSlot.RawIntPages);
        Assert.Same(denseStrBefore, strUntouchedSlot.RawDenseStr);
        Assert.Same(pagedStrBefore, pagedStrUntouchedSlot.RawStrPages);
        Assert.Null(vars.ActiveUndoDelta);
    }

    [Fact]
    public void Undo_MultiStep_OverlappingDisjointArraysStringsCharaAndContainers_RestoresExactState()
    {
        const string erb = """
#DIM ARR_A, 16
#DIM ARR_B, 16
#DIM PAGED_ARR, 8192
#DIM INIT_ARR, 4 = 11, 22, 33, 44
#DIMS STR_ARR, 16
#DIM NEW_SLOT, 16

@MAIN
ADDVOIDCHARA
ARR_A:0 = 1
ARR_B:0 = 10
PAGED_ARR:5000 = 100
STR_ARR:0 '= "s0"
CFLAG:0:1 = 1000
DT_CREATE "T1"
DT_COLUMN_ADD "T1", "V", "int64"
DT_ROW_ADD "T1", "V", 10
MAP_CREATE "M1"
MAP_SET "M1", "k", "v0"
XML_DOCUMENT 1, "<root><a>v0</a></root>"

INPUT
; Turn 1: mutate ARR_A, STR_ARR, CFLAG, DT, MAP, XML
ARR_A:0 = 2
STR_ARR:0 '= "s1"
CFLAG:0:1 = 2000
DT_ROW_ADD "T1", "V", 20
MAP_SET "M1", "k", "v1"
XML_SET 1, "/root/a", "v1"

INPUT
; Turn 2: mutate overlapping ARR_A + disjoint ARR_B + newly allocate NEW_SLOT + clear INIT_ARR to 0 via VARSET
ARR_A:0 = 3
ARR_B:0 = 20
NEW_SLOT:4 = 777
VARSET INIT_ARR, 0
STR_ARR:1 '= "s2"
DT_ROW_ADD "T1", "V", 30
MAP_SET "M1", "k2", "v2"
XML_SET 1, "/root/a", "v2"

INPUT
; Turn 3: mutate paged array + ARRAYSHIFT ARR_B + VARSETEX STR_ARR + character roster
PAGED_ARR:5000 = 999
PAGED_ARR:7000 = 888
ARRAYSHIFT ARR_B, 1, 55
VARSETEX "STR_ARR", "filled", 0, 2, 4
ADDVOIDCHARA
CFLAG:1:1 = 3000
MAP_RELEASE "M1"
DT_RELEASE "T1"
XML_RELEASE 1
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 5;
        StepUntilNotRunning(engine);

        VariableStore vars = engine.FastVariables!;
        Assert.True(vars.TryResolveSlot("NEW_SLOT", out int newSlotId));
        Assert.True(vars.TryResolveSlot("INIT_ARR", out int initArrId));

        for (int turn = 1; turn <= 3; turn++)
        {
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: turn));
            StepUntilNotRunning(engine);
        }

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(3, engine.UndoCount);
        Assert.Equal(999L, vars.GetInt("PAGED_ARR", 5000));
        Assert.Equal(888L, vars.GetInt("PAGED_ARR", 7000));
        Assert.Equal(55L, vars.GetInt("ARR_B", 0));
        Assert.Equal(20L, vars.GetInt("ARR_B", 1));
        Assert.Equal("filled", vars.GetStr("STR_ARR", 2));
        Assert.Equal(2, engine.Characters!.Count);
        Assert.Equal(0, vars.DataTables.Count);
        Assert.Equal(0, vars.Maps.Count);
        Assert.Equal(0, vars.Xmls.Count);

        // Undo Turn 3 -> state right before Input #3
        Assert.True(engine.TryUndo());
        Assert.Equal(2, engine.UndoCount);
        Assert.Equal(3L, vars.GetInt("ARR_A", 0));
        Assert.Equal(20L, vars.GetInt("ARR_B", 0));
        Assert.Equal(0L, vars.GetInt("ARR_B", 1));
        Assert.Equal(100L, vars.GetInt("PAGED_ARR", 5000));
        Assert.Equal(0L, vars.GetInt("PAGED_ARR", 7000));
        Assert.Equal(777L, vars.GetInt("NEW_SLOT", 4));
        Assert.Equal(0L, vars.GetInt("INIT_ARR", 0));
        Assert.Equal(0L, vars.GetInt("INIT_ARR", 1));
        Assert.Equal("s1", vars.GetStr("STR_ARR", 0));
        Assert.Equal("s2", vars.GetStr("STR_ARR", 1));
        Assert.Equal(string.Empty, vars.GetStr("STR_ARR", 2));
        Assert.Equal(1, engine.Characters.Count);
        Assert.Equal(2000L, vars.GetInt("CFLAG", 0, 1));
        Assert.Equal(3L, vars.DataTables.RowLength("T1"));
        Assert.Equal("v1", vars.Maps.Get("M1", "k"));
        Assert.Equal("v2", vars.Maps.Get("M1", "k2"));
        Assert.Contains("v2", vars.Xmls.ToStr(1));

        // Undo Turn 2 -> state right before Input #2 (NEW_SLOT unallocated, INIT_ARR back to initial values!)
        Assert.True(engine.TryUndo());
        Assert.Equal(1, engine.UndoCount);
        Assert.Equal(2L, vars.GetInt("ARR_A", 0));
        Assert.Equal(10L, vars.GetInt("ARR_B", 0));
        Assert.Equal(0L, vars.GetInt("NEW_SLOT", 4));
        Assert.False(vars.GetSlotOrThrow(newSlotId).HasAllocatedStorage);
        Assert.Equal(11L, vars.GetInt("INIT_ARR", 0));
        Assert.Equal(22L, vars.GetInt("INIT_ARR", 1));
        Assert.Equal(33L, vars.GetInt("INIT_ARR", 2));
        Assert.Equal(44L, vars.GetInt("INIT_ARR", 3));
        Assert.False(vars.GetSlotOrThrow(initArrId).BackingInitialized);
        Assert.Equal("s1", vars.GetStr("STR_ARR", 0));
        Assert.Equal(string.Empty, vars.GetStr("STR_ARR", 1));
        Assert.Equal(2L, vars.DataTables.RowLength("T1"));
        Assert.Equal("v1", vars.Maps.Get("M1", "k"));
        Assert.Equal(0L, vars.Maps.Has("M1", "k2"));
        Assert.Contains("v1", vars.Xmls.ToStr(1));

        // Undo Turn 1 -> state right before Input #1
        Assert.True(engine.TryUndo());
        Assert.Equal(0, engine.UndoCount);
        Assert.Equal(1L, vars.GetInt("ARR_A", 0));
        Assert.Equal(10L, vars.GetInt("ARR_B", 0));
        Assert.Equal(100L, vars.GetInt("PAGED_ARR", 5000));
        Assert.Equal("s0", vars.GetStr("STR_ARR", 0));
        Assert.Equal(1000L, vars.GetInt("CFLAG", 0, 1));
        Assert.Equal(1L, vars.DataTables.RowLength("T1"));
        Assert.Equal("v0", vars.Maps.Get("M1", "k"));
        Assert.Contains("v0", vars.Xmls.ToStr(1));
        Assert.False(engine.TryUndo());
    }

    [Fact]
    public void Undo_MaxUndoStepsTrimming_DoesNotCorruptRemainingCheckpoints()
    {
        const string erb = """
#DIM EARLY_ONLY, 8
#DIM SHARED_VAL, 8
#DIM LATE_PAGED, 8192
#DIMS STEP_LOG, 8

@MAIN
EARLY_ONLY:0 = 1
SHARED_VAL:0 = 100
LATE_PAGED:5000 = 10
STEP_LOG:0 '= "init"

INPUT
EARLY_ONLY:0 = 2
SHARED_VAL:0 = 101
STEP_LOG:0 '= "t1"

INPUT
EARLY_ONLY:0 = 3
SHARED_VAL:0 = 102
STEP_LOG:0 '= "t2"

INPUT
SHARED_VAL:0 = 103
LATE_PAGED:5000 = 20
STEP_LOG:0 '= "t3"

INPUT
SHARED_VAL:0 = 104
LATE_PAGED:5000 = 30
STEP_LOG:0 '= "t4"

INPUT
SHARED_VAL:0 = 105
LATE_PAGED:5000 = 40
STEP_LOG:0 '= "t5"

INPUT
SHARED_VAL:0 = 106
LATE_PAGED:5000 = 50
STEP_LOG:0 '= "t6"
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 3;
        StepUntilNotRunning(engine);

        for (int i = 1; i <= 6; i++)
        {
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: i));
            StepUntilNotRunning(engine);
        }

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(3, engine.UndoCount);
        Assert.Equal(3L, vars.GetInt("EARLY_ONLY", 0));
        Assert.Equal(106L, vars.GetInt("SHARED_VAL", 0));
        Assert.Equal(50L, vars.GetInt("LATE_PAGED", 5000));

        // Undo 6 -> before input 6 (after t5)
        Assert.True(engine.TryUndo());
        Assert.Equal(3L, vars.GetInt("EARLY_ONLY", 0));
        Assert.Equal(105L, vars.GetInt("SHARED_VAL", 0));
        Assert.Equal(40L, vars.GetInt("LATE_PAGED", 5000));
        Assert.Equal("t5", vars.GetStr("STEP_LOG", 0));

        // Dynamically shrink MaxUndoSteps from 3 to 1 while 2 checkpoints remain
        engine.MaxUndoSteps = 1;
        Assert.Equal(1, engine.UndoCount);

        // Remaining checkpoint is before input 5 (after t4)
        Assert.True(engine.TryUndo());
        Assert.Equal(3L, vars.GetInt("EARLY_ONLY", 0));
        Assert.Equal(104L, vars.GetInt("SHARED_VAL", 0));
        Assert.Equal(30L, vars.GetInt("LATE_PAGED", 5000));
        Assert.Equal("t4", vars.GetStr("STEP_LOG", 0));
        Assert.False(engine.TryUndo());
    }

    [Fact]
    public void Undo_BoundRef_MultiStep_GlobalIntGlobalStrAliasedRefsLocalAndChara_RollsBackCleanly()
    {
        const string erb = """
#DIM G_ARR, 16
#DIMS GS_ARR, 16

@MAIN
#DIM DYNAMIC L_ARR, 8
ADDVOIDCHARA
TARGET = 0
G_ARR:2 = 10
G_ARR:3 = 20
GS_ARR:1 '= "alpha"
L_ARR:1 = 30
CFLAG:0:2 = 40
CALL REF_LOOP, G_ARR, GS_ARR, L_ARR
RETURN

@REF_LOOP(R1, RS, RL)
#DIM REF R1, 0
#DIM REF R2, 0
#DIMS REF RS, 0
#DIM REF RL, 0
#DIM REF RC, 0
REF R2, R1
REF RC, CFLAG:0

INPUT
IF RESULT == 1
    R1:2 = 110
    R2:3 = 120
    RS:1 '= "beta"
    RL:1 = 130
    RC:2 = 140
ELSE
    R1:2 += 5
    R2:3 += 6
    RS:1 '= "alt1"
    RL:1 += 7
    RC:2 += 8
    FLAG:0 = RL:1
    RETURN
ENDIF

INPUT
IF RESULT == 1
    R2:2 = 210
    G_ARR:3 = 220
    RS:1 '= "gamma"
    RL:1 = 230
    RC:2 = 240
ELSE
    R1:2 += 1
    R2:3 += 2
    RS:1 '= "alt2"
    RL:1 += 3
    RC:2 += 4
    FLAG:0 = RL:1
    RETURN
ENDIF

INPUT
R1:2 = 310
GS_ARR:1 '= "delta"
RL:1 = 330
RC:2 = 340
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 3;
        StepUntilNotRunning(engine);
        Assert.Null(engine.FaultException);

        VariableStore vars = engine.FastVariables!;
        for (int step = 0; step < 3; step++)
        {
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
            StepUntilNotRunning(engine);
        }

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(310L, vars.GetInt("G_ARR", 2));
        Assert.Equal(220L, vars.GetInt("G_ARR", 3));
        Assert.Equal("delta", vars.GetStr("GS_ARR", 1));
        Assert.Equal(340L, vars.GetInt("CFLAG", 0, 2));

        // Undo step 3 -> before Input #3 (values from step 2)
        Assert.True(engine.TryUndo());
        Assert.Equal(210L, vars.GetInt("G_ARR", 2));
        Assert.Equal(220L, vars.GetInt("G_ARR", 3));
        Assert.Equal("gamma", vars.GetStr("GS_ARR", 1));
        Assert.Equal(240L, vars.GetInt("CFLAG", 0, 2));

        // Undo step 2 -> before Input #2 (values from step 1)
        Assert.True(engine.TryUndo());
        Assert.Equal(110L, vars.GetInt("G_ARR", 2));
        Assert.Equal(120L, vars.GetInt("G_ARR", 3));
        Assert.Equal("beta", vars.GetStr("GS_ARR", 1));
        Assert.Equal(140L, vars.GetInt("CFLAG", 0, 2));

        // Take alternate branch at Input #2 -> verifies restored R1/R2/RS/RL/RC still alias live targets!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 2));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(111L, vars.GetInt("G_ARR", 2));
        Assert.Equal(122L, vars.GetInt("G_ARR", 3));
        Assert.Equal("alt2", vars.GetStr("GS_ARR", 1));
        Assert.Equal(133L, vars.GetInt("FLAG", 0));
        Assert.Equal(144L, vars.GetInt("CFLAG", 0, 2));

        // Undo alt2 -> back to before Input #2, then Undo step 1 -> back to before Input #1 (initial values!)
        Assert.True(engine.TryUndo());
        Assert.True(engine.TryUndo());
        Assert.Equal(10L, vars.GetInt("G_ARR", 2));
        Assert.Equal(20L, vars.GetInt("G_ARR", 3));
        Assert.Equal("alpha", vars.GetStr("GS_ARR", 1));
        Assert.Equal(40L, vars.GetInt("CFLAG", 0, 2));

        // Take alternate branch at Input #1 -> verifies initial restored refs still alias live targets!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 2));
        StepUntilNotRunning(engine);
        Assert.Equal(15L, vars.GetInt("G_ARR", 2));
        Assert.Equal(26L, vars.GetInt("G_ARR", 3));
        Assert.Equal("alt1", vars.GetStr("GS_ARR", 1));
        Assert.Equal(37L, vars.GetInt("FLAG", 0));
        Assert.Equal(48L, vars.GetInt("CFLAG", 0, 2));
    }

    [Fact]
    public void Undo_CaptureUndoCheckpointForExternalStateTransition_RollsBackExternalLoadAndSaveStateHelpersStayReusable()
    {
        const string erb = """
#DIM STATE_A, 16
#DIM STATE_B, 8192
#DIMS STATE_S, 8

@MAIN
ADDVOIDCHARA
STATE_A:1 = 111
STATE_B:5000 = 222
STATE_S:0 '= "before-load"
CFLAG:0:3 = 333
DT_CREATE "D"
DT_COLUMN_ADD "D", "X", "int64"
DT_ROW_ADD "D", "X", 1
MAP_CREATE "M"
MAP_SET "M", "a", "old"
XML_DOCUMENT 1, "<r>old</r>"
INPUT
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        VariableStore vars = engine.FastVariables!;
        Assert.True(vars.TryResolveSlot("STATE_A", out int slotAId));
        Assert.True(vars.TryResolveSlot("STATE_B", out int slotBId));
        Assert.True(vars.TryResolveSlot("STATE_S", out int slotSId));
        VariableSlotStorage slotA = vars.GetSlotOrThrow(slotAId);
        VariableSlotStorage slotB = vars.GetSlotOrThrow(slotBId);
        VariableSlotStorage slotS = vars.GetSlotOrThrow(slotSId);

        // MaxUndoSteps == 0: external state transition must NOT push a checkpoint.
        engine.MaxUndoSteps = 0;
        engine.CaptureUndoCheckpointForExternalStateTransition();
        Assert.Equal(0, engine.UndoCount);
        Assert.Null(vars.ActiveUndoDelta);

        // Capture immutable SaveState snapshots via VariableSlotStorage helpers.
        VariableSlotStorage.SlotUndoSnapshot savedA = slotA.CaptureSaveStateSnapshot();
        VariableSlotStorage.SlotUndoSnapshot savedB = slotB.CaptureSaveStateSnapshot();

        // Enable undo and push pre-load checkpoint (simulating F4 Load State).
        engine.MaxUndoSteps = 2;
        engine.CaptureUndoCheckpointForExternalStateTransition();
        Assert.Equal(1, engine.UndoCount);

        // Simulate external load overwriting STATE_A via RestoreFromRawBacking, resetting STATE_B, mutating STATE_S/chara/containers.
        slotA.RestoreFromRawBacking(
            slotA.Rank,
            slotA.Dim0,
            slotA.Dim1,
            slotA.Dim2,
            slotA.TotalLength,
            backingInitialized: true,
            denseInt: [0, 999],
            intPages: null,
            denseStr: null,
            strPages: null);
        slotB.ResetToUnallocatedForStateRestore();
        vars.SetStr("STATE_S", "after-load", 0);
        vars.SetInt("FLAG", 777, 9);
        vars.SetInt("CFLAG", 888, 0, 3);
        vars.DataTables.Release("D");
        vars.Maps.Set("M", "a", "new");
        vars.Xmls.Release(1);

        Assert.Equal(999L, vars.GetInt("STATE_A", 1));
        Assert.Equal(0L, vars.GetInt("STATE_B", 5000));
        Assert.Equal("after-load", vars.GetStr("STATE_S", 0));
        Assert.Equal(777L, vars.GetInt("FLAG", 9));

        // Undo accidental F4 Load State -> exact pre-load state restored!
        Assert.True(engine.TryUndo());
        Assert.Equal(0, engine.UndoCount);
        Assert.Equal(111L, vars.GetInt("STATE_A", 1));
        Assert.Equal(222L, vars.GetInt("STATE_B", 5000));
        Assert.Equal("before-load", vars.GetStr("STATE_S", 0));
        Assert.Equal(0L, vars.GetInt("FLAG", 9));
        Assert.Equal(333L, vars.GetInt("CFLAG", 0, 3));
        Assert.Equal(1L, vars.DataTables.RowLength("D"));
        Assert.Equal("old", vars.Maps.Get("M", "a"));
        Assert.Contains("old", vars.Xmls.ToStr(1));

        // Verify RestoreSaveStateSnapshot is reusable across multiple restores without mutating the snapshot.
        vars.SetInt("STATE_A", 555, 1);
        slotA.RestoreSaveStateSnapshot(savedA);
        Assert.Equal(111L, vars.GetInt("STATE_A", 1));
        vars.SetInt("STATE_A", 666, 1);
        slotA.RestoreSaveStateSnapshot(savedA);
        Assert.Equal(111L, vars.GetInt("STATE_A", 1));

        vars.SetInt("STATE_B", 444, 5000);
        slotB.RestoreSaveStateSnapshot(savedB);
        Assert.Equal(222L, vars.GetInt("STATE_B", 5000));
        vars.SetInt("STATE_B", 333, 5000);
        slotB.RestoreSaveStateSnapshot(savedB);
        Assert.Equal(222L, vars.GetInt("STATE_B", 5000));
    }

    [Fact]
    public void Undo_ReattachedDeltaAfterPartialUndo_InvalidBinput_Resize_AndResetData_AllRollbackAccurately()
    {
        const string erb = """
#DIM RESIZE_ME, 8
#DIM KEEP_ME, 8

@MAIN
RESIZE_ME:2 = 42
KEEP_ME:1 = 7
PRINTL [1] Go
INPUT
KEEP_ME:1 = 77
PRINTL [10] ValidOnly
BINPUT
TINPUT 100, 99, 0
KEEP_ME:1 = 777
RESETDATA
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 3;
        StepUntilNotRunning(engine);

        VariableStore vars = engine.FastVariables!;
        Assert.True(vars.TryResolveSlot("RESIZE_ME", out int resizeId));
        VariableSlotStorage resizeSlot = vars.GetSlotOrThrow(resizeId);

        // Turn 1: submit 1 -> pauses at BINPUT
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(1, engine.UndoCount);
        Assert.Equal(77L, vars.GetInt("KEEP_ME", 1));

        // Invalid BINPUT 999 -> rejected, must re-attach Turn 1's delta cleanly!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 999));
        Assert.Equal(1, engine.UndoCount);
        Assert.NotNull(vars.ActiveUndoDelta);

        // Resize RESIZE_ME while Turn 1's re-attached delta is active
        resizeSlot.ResizeAndClear([2, 3]);
        Assert.Equal(2, resizeSlot.Rank);
        Assert.Equal(6, resizeSlot.TotalLength);
        Assert.Equal(0L, resizeSlot.ReadIntFlat(2));

        // Accept BINPUT 10 -> pushes checkpoint #2, pauses at TINPUT
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 10));
        StepUntilNotRunning(engine);
        Assert.Equal(2, engine.UndoCount);

        // Submit TINPUT timeout (does NOT push checkpoint #3) -> executes KEEP_ME:1 = 777 and RESETDATA!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IsTimeout: true));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(2, engine.UndoCount);
        Assert.Equal(0L, vars.GetInt("KEEP_ME", 1)); // RESETDATA cleared it

        // Undo checkpoint #2 -> reverts RESETDATA + post-timeout KEEP_ME:1=777 back to before BINPUT 10!
        Assert.True(engine.TryUndo());
        Assert.Equal(1, engine.UndoCount);
        Assert.Equal(77L, vars.GetInt("KEEP_ME", 1));
        Assert.Equal(2, resizeSlot.Rank);
        Assert.NotNull(vars.ActiveUndoDelta);

        // Undo checkpoint #1 -> reverts resize + KEEP_ME:1=77 back to original Rank=1, TotalLength=8, RESIZE_ME:2=42, KEEP_ME:1=7!
        Assert.True(engine.TryUndo());
        Assert.Equal(0, engine.UndoCount);
        Assert.Equal(1, resizeSlot.Rank);
        Assert.Equal(8, resizeSlot.TotalLength);
        Assert.Equal(42L, vars.GetInt("RESIZE_ME", 2));
        Assert.Equal(7L, vars.GetInt("KEEP_ME", 1));
        Assert.Null(vars.ActiveUndoDelta);
    }

    [Fact]
    public void Undo_BoundRefCreatedAfterCheckpoint1_AndExternalLoadWithActiveRef_BothRollbackCleanly()
    {
        const string erb = """
#DIM LATE_G, 8

@MAIN
LATE_G:1 = 50
INPUT
CALL LATE_REF_SUB, LATE_G
RETURN

@LATE_REF_SUB(R)
#DIM REF R, 0
TINPUT 100, 1, 0
R:1 = 500
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 3;
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        VariableStore vars = engine.FastVariables!;

        // Input #1 -> enters LATE_REF_SUB, binds R to LATE_G AFTER checkpoint #1 was captured, pauses at TINPUT
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Null(engine.FaultException);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(1, engine.UndoCount);

        // Simulate external state transition while R is actively bound to LATE_G
        engine.CaptureUndoCheckpointForExternalStateTransition();
        Assert.Equal(2, engine.UndoCount);
        vars.SetInt("LATE_G", 9999, 1);
        Assert.Equal(9999L, vars.GetInt("LATE_G", 1));

        // Undo external transition -> restores LATE_G:1 == 50 and restores R's alias to live LATE_G
        Assert.True(engine.TryUndo());
        Assert.Equal(1, engine.UndoCount);
        Assert.Equal(50L, vars.GetInt("LATE_G", 1));

        // TINPUT timeout mutates R:1 = 500 WITHOUT pushing a new checkpoint!
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IsTimeout: true));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(500L, vars.GetInt("LATE_G", 1));

        // Undo checkpoint #1 -> reverts R:1 = 500 back to original 50!
        Assert.True(engine.TryUndo());
        Assert.Equal(0, engine.UndoCount);
        Assert.Equal(50L, vars.GetInt("LATE_G", 1));
    }

    [Fact]
    public void Undo_BgmChannel_RestoresSilentAndPreviousTrackAcrossInputAndExternalStateTransition()
    {
        const string erb = """
@MAIN
INPUT
RETURN
""";

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        engine.MaxUndoSteps = 3;
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        // Initially silent (default volume 100)
        Assert.False(engine.Audio.GetBgmChannel().IsPlaying);

        // External state transition from silent -> starts sound/a.ogg
        engine.CaptureUndoCheckpointForExternalStateTransition();
        engine.Audio.PlayBgm("sound/a.ogg", volume: 75, loop: true);
        Assert.True(engine.Audio.GetBgmChannel().IsPlaying);
        Assert.Equal("sound/a.ogg", engine.Audio.GetBgmChannel().VirtualPath);
        Assert.Equal(75, engine.Audio.GetBgmChannel().Volume);

        // Second external transition from sound/a.ogg -> switches to sound/b.ogg
        engine.CaptureUndoCheckpointForExternalStateTransition();
        engine.Audio.PlayBgm("sound/b.ogg", volume: 40, loop: false);
        Assert.Equal("sound/b.ogg", engine.Audio.GetBgmChannel().VirtualPath);
        Assert.Equal(40, engine.Audio.GetBgmChannel().Volume);
        Assert.False(engine.Audio.GetBgmChannel().IsLooping);

        // Undo #1 -> restores sound/a.ogg (vol 75, loop true)
        Assert.True(engine.TryUndo());
        Assert.True(engine.Audio.GetBgmChannel().IsPlaying);
        Assert.Equal("sound/a.ogg", engine.Audio.GetBgmChannel().VirtualPath);
        Assert.Equal(75, engine.Audio.GetBgmChannel().Volume);
        Assert.True(engine.Audio.GetBgmChannel().IsLooping);

        // Undo #2 -> stops BGM and restores silent state (vol 100)
        Assert.True(engine.TryUndo());
        Assert.False(engine.Audio.GetBgmChannel().IsPlaying);
        Assert.Null(engine.Audio.GetBgmChannel().VirtualPath);
        Assert.Equal(100, engine.Audio.GetBgmChannel().Volume);
    }
}
