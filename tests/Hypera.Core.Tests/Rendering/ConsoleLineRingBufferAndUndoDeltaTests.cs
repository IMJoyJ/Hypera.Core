using System.Runtime.CompilerServices;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Rendering;

public sealed class ConsoleLineRingBufferAndUndoDeltaTests
{
    private static ConsoleLine MakeLine(long id, string text, bool isLogical = true) =>
        new(
            LogicalLineId: id,
            IsLogicalLine: isLogical,
            Alignment: TextAlignment.Left,
            NoWrap: false,
            RawHtml: text,
            PlainText: text,
            ContentWidth: 0f,
            LineHeight: 20,
            Parts: []);

    private static VirtualConsoleBuffer CreateBuffer(
        GlyphMeasurer measurer,
        int maxLogLines = 5000,
        int logicalWidth = 800) =>
        new(
            new LogicalViewport(logicalWidth, 600, 18, 20),
            measurer,
            maxLogLines: maxLogLines);

    [Fact]
    public void RingBuffer_WrapAround_HeadAndTailOps_AndGrowth_PreserveExactOrder()
    {
        var ring = new ConsoleLineRingBuffer();
        Assert.Empty(ring);
        Assert.Empty(ring.ToArray());

        // Push 4 lines (fills initial capacity 4), pop 2 from head, push 2 more (wraps around).
        for (int i = 0; i < 4; i++)
        {
            ring.AddLast(MakeLine(i + 1, $"L{i}"));
        }

        Assert.Equal("L0", ring.RemoveFirst().PlainText);
        Assert.Equal("L1", ring.RemoveFirst().PlainText);
        ring.AddLast(MakeLine(5, "L4"));
        ring.AddLast(MakeLine(6, "L5"));
        Assert.Equal(["L2", "L3", "L4", "L5"], ring.Select(static l => l.PlainText).ToArray());

        // AddFirst across wrap boundary triggers growth from 4 -> 8 while preserving order.
        ring.AddFirst(MakeLine(0, "PAD0", isLogical: false));
        ring.AddFirst(MakeLine(0, "PAD1", isLogical: false));
        Assert.Equal(["PAD1", "PAD0", "L2", "L3", "L4", "L5"], ring.Select(static l => l.PlainText).ToArray());
        Assert.Equal("PAD1", ring[0].PlainText);
        Assert.Equal("L5", ring[^1].PlainText);

        // RemoveLast and verify ToArray and ReplaceAll.
        Assert.Equal("L5", ring.RemoveLast().PlainText);
        ConsoleLine[] snapshot = ring.ToArray();
        Assert.Equal(["PAD1", "PAD0", "L2", "L3", "L4"], snapshot.Select(static l => l.PlainText).ToArray());

        ring.Clear();
        Assert.Empty(ring);

        ring.ReplaceAll(snapshot);
        Assert.Equal(["PAD1", "PAD0", "L2", "L3", "L4"], ring.Select(static l => l.PlainText).ToArray());
    }

    [Fact]
    public void RingBuffer_EvictedAndClearedSlots_ReleaseReferencesForGC()
    {
        var ring = new ConsoleLineRingBuffer();

        [MethodImpl(MethodImplOptions.NoInlining)]
        (WeakReference firstRef, WeakReference lastRef, WeakReference clearRef) PopulateAndEvict()
        {
            ConsoleLine a = MakeLine(1, "evict-first");
            ConsoleLine b = MakeLine(2, "keep-until-clear");
            ConsoleLine c = MakeLine(3, "evict-last");
            var rA = new WeakReference(a);
            var rB = new WeakReference(b);
            var rC = new WeakReference(c);

            ring.AddLast(a);
            ring.AddLast(b);
            ring.AddLast(c);

            _ = ring.RemoveFirst();
            _ = ring.RemoveLast();
            ring.Clear();
            return (rA, rB, rC);
        }

        (WeakReference firstRef, WeakReference lastRef, WeakReference clearRef) = PopulateAndEvict();
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(firstRef.IsAlive);
        Assert.False(lastRef.IsAlive);
        Assert.False(clearRef.IsAlive);
        GC.KeepAlive(ring);
    }

    [Fact]
    public void SaturatedBuffer_PrintLine_GrowLine_And_ClearLine_PreserveOrderPaddingAndGetDisplayLineIndexing()
    {
        using var fontRegistry = new FontRegistry();
        using var measurer = new GlyphMeasurer(fontRegistry);
        VirtualConsoleBuffer buffer = CreateBuffer(measurer, maxLogLines: 6, logicalWidth: 160);

        // Print 10 lines into a maxLogLines=6 buffer -> retains lines 4..9.
        for (int i = 0; i < 10; i++)
        {
            buffer.PrintLine($"L{i}");
        }

        Assert.Equal(10, buffer.LineCount);
        Assert.Equal(6, buffer.PhysicalLineCount);
        Assert.Equal(["L4", "L5", "L6", "L7", "L8", "L9"], buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.Equal("L4", buffer.GetDisplayLineTopIndexed(0));
        Assert.Equal("L9", buffer.GetDisplayLineTopIndexed(5));
        Assert.Equal("L9", buffer.GetDisplayLinePlainText(0));
        Assert.Equal("L4", buffer.GetDisplayLinePlainText(5));

        // ClearLine(1) on saturated buffer removes L9 and leaves 5 lines (maxLogLines - 1),
        // then ClearLine(1) again removes L8 and inserts a blank padding line at index 0 to stay anchored at maxLogLines - 1.
        Assert.Equal(1, buffer.ClearLine(1));
        Assert.Equal(5, buffer.PhysicalLineCount);
        Assert.Equal(["L4", "L5", "L6", "L7", "L8"], buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());

        Assert.Equal(1, buffer.ClearLine(1));
        Assert.Equal(5, buffer.PhysicalLineCount);
        Assert.Equal(["", "L4", "L5", "L6", "L7"], buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.False(buffer.PhysicalLines[0].IsLogicalLine);
        Assert.Equal(0, buffer.PhysicalLines[0].LogicalLineId);
        Assert.Equal("", buffer.GetDisplayLineTopIndexed(0));
        Assert.Equal("L7", buffer.GetDisplayLineTopIndexed(4));
        Assert.Equal(8, buffer.LineCount);

        // Stream text onto the saturated buffer (GrowLine) and wrap across multiple physical rows,
        // forcing head eviction through TrimLogIfNeeded while preserving exact order and GETDISPLAYLINE indexing.
        Assert.False(buffer.AppendToStream("stream-alpha "));
        Assert.True(buffer.AppendToStream("stream-beta "));
        Assert.True(buffer.AppendToStream("stream-gamma-delta-epsilon-zeta"));
        buffer.EndStream();

        Assert.Equal(6, buffer.PhysicalLineCount);
        string combinedStreamTail = string.Concat(
            buffer.PhysicalLines
                .Where(l => l.LogicalLineId == buffer.PhysicalLines[^1].LogicalLineId)
                .Select(static l => l.PlainText));
        Assert.Equal("stream-alpha stream-beta stream-gamma-delta-epsilon-zeta", combinedStreamTail);

        for (int i = 0; i < buffer.PhysicalLineCount; i++)
        {
            Assert.Equal(buffer.PhysicalLines[i].PlainText, buffer.GetDisplayLineTopIndexed(i));
        }

        // CaptureScene should read ring-buffered lines without error.
        ConsoleScene scene = buffer.CaptureScene();
        Assert.Equal(buffer.PhysicalLineCount, scene.VisibleLines.Count);
        Assert.Equal(
            buffer.PhysicalLines.Select(static l => l.PlainText).ToArray(),
            scene.VisibleLines.Select(static l => l.PlainText).ToArray());
    }

    [Fact]
    public void MultiStepUndo_AcrossPrintLine_ClearLine_GrowLine_And_ClearAll_RestoresExactState()
    {
        using var fontRegistry = new FontRegistry();
        using var measurer = new GlyphMeasurer(fontRegistry);
        VirtualConsoleBuffer buffer = CreateBuffer(measurer, maxLogLines: 5, logicalWidth: 160);

        for (int i = 0; i < 6; i++)
        {
            buffer.PrintLine($"Init{i}");
        }

        string[] state0 = buffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        int lineCount0 = buffer.LineCount;
        Assert.Equal(["Init1", "Init2", "Init3", "Init4", "Init5"], state0);

        // Step 1: PrintLine past saturation (head eviction + tail append).
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot snap1 = buffer.CaptureUndoSnapshot();
        buffer.PrintLine("Turn1A");
        buffer.PrintLine("Turn1B");
        string[] state1 = buffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        int lineCount1 = buffer.LineCount;
        Assert.Equal(["Init3", "Init4", "Init5", "Turn1A", "Turn1B"], state1);

        // Step 2: ClearLine(2) (tail removal + head blank padding insertion).
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot snap2 = buffer.CaptureUndoSnapshot();
        buffer.ClearLine(2);
        string[] state2 = buffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        int lineCount2 = buffer.LineCount;
        Assert.Equal(["", "Init3", "Init4", "Init5"], state2);

        // Step 3: Stream / GrowLine (tail replace + wrap + head eviction).
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot snap3 = buffer.CaptureUndoSnapshot();
        buffer.AppendToStream("StreamChunk1 ");
        buffer.AppendToStream("StreamChunk2-wrapping-text-for-multiple-rows");
        buffer.EndStream();
        string[] state3 = buffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        int lineCount3 = buffer.LineCount;

        // Step 4: Partial mutation followed by ClearAll() and new prints (tests full-reset fallback reconstruction).
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot snap4 = buffer.CaptureUndoSnapshot();
        buffer.PrintLine("BeforeClear");
        buffer.ClearAll();
        buffer.PrintLine("AfterClear");
        Assert.True(snap4.LineDelta!.HasFullSnapshot);
        Assert.Equal(["AfterClear"], buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());

        // Rollback Step 4 -> State 3
        buffer.RestoreUndoSnapshot(snap4, nextActiveDelta: snap3.LineDelta);
        Assert.Equal(state3, buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.Equal(lineCount3, buffer.LineCount);

        // Rollback Step 3 -> State 2
        buffer.RestoreUndoSnapshot(snap3, nextActiveDelta: snap2.LineDelta);
        Assert.Equal(state2, buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.Equal(lineCount2, buffer.LineCount);

        // Rollback Step 2 -> State 1
        buffer.RestoreUndoSnapshot(snap2, nextActiveDelta: snap1.LineDelta);
        Assert.Equal(state1, buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.Equal(lineCount1, buffer.LineCount);

        // Rollback Step 1 -> State 0
        buffer.RestoreUndoSnapshot(snap1, nextActiveDelta: null);
        Assert.Equal(state0, buffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.Equal(lineCount0, buffer.LineCount);
    }

    [Fact]
    public void EngineMultiStepUndo_AndSaveStateMultiRestore_PreserveExactConsoleLines()
    {
        const string erb = """
@MAIN
FOR LOCAL, 0, 8
    PRINTFORML BASE_{LOCAL}
NEXT
INPUT
PRINTL TURN_1_A
PRINTL TURN_1_B
INPUT
CLEARLINE 2
PRINTL TURN_2_REPLACED
INPUT
CLEARLINE 1
PRINTL TURN_3_BEFORE_CLEAR
RETURN
""";

        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true);
        var runtimeOpts = RuntimeOptions.Default with { MaxLog = 6 };
        using var engine = new EmueraEngine(compiled.Module, vfs, runtimeOpts) { MaxUndoSteps = 3 };
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));

        void RunToPause()
        {
            for (int i = 0; i < 40 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
            {
                engine.Step(500_000);
            }
        }

        RunToPause();
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        string[] prompt0Lines = engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        Assert.Equal(["BASE_2", "BASE_3", "BASE_4", "BASE_5", "BASE_6", "BASE_7"], prompt0Lines);

        // Capture a save-state snapshot before Turn 1 to verify reusable multi-restore and undo-after-load.
        using EngineSaveState savedAtPrompt0 = engine.CaptureSaveState();

        // Turn 1
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        RunToPause();
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        string[] prompt1Lines = engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        Assert.Equal(["BASE_4", "BASE_5", "BASE_6", "BASE_7", "TURN_1_A", "TURN_1_B"], prompt1Lines);

        // Turn 2
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 2));
        RunToPause();
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        string[] prompt2Lines = engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        Assert.Equal(["", "BASE_4", "BASE_5", "BASE_6", "BASE_7", "TURN_2_REPLACED"], prompt2Lines);

        // Turn 3
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 3));
        RunToPause();
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        string[] finalLines = engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        Assert.Equal(["", "BASE_4", "BASE_5", "BASE_6", "BASE_7", "TURN_3_BEFORE_CLEAR"], finalLines);

        // Undo Turn 3 -> Prompt 2
        Assert.True(engine.TryUndo());
        Assert.Equal(prompt2Lines, engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray());

        // Undo Turn 2 -> Prompt 1
        Assert.True(engine.TryUndo());
        Assert.Equal(prompt1Lines, engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray());

        // Undo Turn 1 -> Prompt 0
        Assert.True(engine.TryUndo());
        Assert.Equal(prompt0Lines, engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
        Assert.False(engine.CanUndo);

        // Restore saved state twice (reusable multi-restore) and verify undo reverts accidental load.
        engine.ConsoleBuffer.PrintLine("EXTRA_BEFORE_LOAD");
        string[] beforeLoadLines = engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray();
        SaveStateRestoreResult restore1 = engine.RestoreSaveState(savedAtPrompt0, new SaveStateRestoreOptions { PushUndoCheckpoint = true });
        Assert.True(restore1.Succeeded);
        Assert.Equal(prompt0Lines, engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray());

        Assert.True(engine.TryUndo());
        Assert.Equal(beforeLoadLines, engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray());

        SaveStateRestoreResult restore2 = engine.RestoreSaveState(savedAtPrompt0, new SaveStateRestoreOptions { PushUndoCheckpoint = false });
        Assert.True(restore2.Succeeded);
        Assert.Equal(prompt0Lines, engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText).ToArray());
    }

    [Fact]
    public void CaptureUndoSnapshot_OnSaturatedBuffer_DoesNotCopyAllPhysicalLines()
    {
        const int maxLogLines = 10_000;
        using var fontRegistry = new FontRegistry();
        using var measurer = new GlyphMeasurer(fontRegistry);
        VirtualConsoleBuffer buffer = CreateBuffer(measurer, maxLogLines: maxLogLines);

        for (int i = 0; i < maxLogLines; i++)
        {
            buffer.PrintLine($"Line {i}");
        }

        // Warmup once
        _ = buffer.CaptureUndoSnapshot();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot undoSnap = buffer.CaptureUndoSnapshot();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Empty(undoSnap.PhysicalLines);
        Assert.NotNull(undoSnap.LineDelta);
        // Copying 10,000 ConsoleLine references would allocate >= 80,000 bytes; delta capture must stay tiny.
        Assert.True(allocAfter - allocBefore < 4096, $"Expected < 4096 bytes allocated for undo delta capture, got {allocAfter - allocBefore} bytes.");

        // Meanwhile, save-state snapshot must still return a full immutable 10,000-line array.
        VirtualConsoleBuffer.ConsoleBufferUndoSnapshot saveSnap = buffer.CaptureSaveStateSnapshot();
        Assert.Equal(maxLogLines, saveSnap.PhysicalLines.Length);
        Assert.Null(saveSnap.LineDelta);
    }
}
