using Hypera.Audio;
using Hypera.Compiler;
using Hypera.Rendering;
using Hypera.Runtime;

namespace Hypera.Persistence;

public static partial class SaveStateCodec
{
    private static ReadOnlySpan<byte> FlowTag => "FLOW"u8;
    private static ReadOnlySpan<byte> EngineTag => "ENGN"u8;

    private static void WriteSystemFlowSection(PayloadWriter w, SystemFlowSaveStateSnapshot flow)
    {
        WriteTag(w, FlowTag);

        w.Write((byte)flow.State);
        w.Write((byte)flow.CurrentPhase);
        w.Write(flow.IsAwaitingSystemInput);

        w.Write(flow.ComAbleMap.Length);
        for (int i = 0; i < flow.ComAbleMap.Length; i++) w.Write(flow.ComAbleMap[i]);

        w.Write(flow.LastCheckedComCode);
        w.Write(flow.LastAddedDisplayCom);
        w.Write(flow.PrintedComColumns);
        w.Write(flow.DoTrainCom);
        w.Write(flow.NeedWaitAfterEventComEnd);

        w.Write(flow.CallTrainCommands.Length);
        for (int i = 0; i < flow.CallTrainCommands.Length; i++) w.Write(flow.CallTrainCommands[i]);

        w.Write(flow.IsCallTrainActive);

        w.Write(flow.SuspendedModalState is not null);
        if (flow.SuspendedModalState is { } modal)
        {
            w.Write((byte)modal.FlowState);
            w.Write((byte)modal.CurrentPhase);
            WriteCallFrames(w, modal.SavedCallStack);
            WriteEventCursors(w, modal.SavedEventStack);
        }

        w.Write(flow.SaveDialogPage);
        w.Write(flow.PendingSaveTargetSlot);
        w.Write(flow.SlotAvailableFlags.Length);
        for (int i = 0; i < flow.SlotAvailableFlags.Length; i++) w.Write(flow.SlotAvailableFlags[i]);
    }

    private static SystemFlowSaveStateSnapshot ReadSystemFlowSection(PayloadReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, FlowTag, "SystemFlow");

        var state = (SystemFlowState)r.ReadByte();
        var phase = (SystemPhaseKind)r.ReadByte();
        bool awaitingInput = r.ReadBoolean();

        int comAbleLen = ReadBoundedCount(r, opts.MaxCollectionCount, "ComAbleMap length");
        var comAbleMap = new int[comAbleLen];
        for (int i = 0; i < comAbleLen; i++) comAbleMap[i] = r.ReadInt32();

        int lastCheckedCom = r.ReadInt32();
        int lastAddedCom = r.ReadInt32();
        int printedCols = r.ReadInt32();
        long doTrainCom = r.ReadInt64();
        bool needWaitAfter = r.ReadBoolean();

        int callTrainLen = ReadBoundedCount(r, opts.MaxCollectionCount, "CallTrainCommands length");
        var callTrainCommands = new long[callTrainLen];
        for (int i = 0; i < callTrainLen; i++) callTrainCommands[i] = r.ReadInt64();

        bool isCallTrainActive = r.ReadBoolean();

        SuspendedModalSaveState? modal = null;
        if (r.ReadBoolean())
        {
            var mState = (SystemFlowState)r.ReadByte();
            var mPhase = (SystemPhaseKind)r.ReadByte();
            CallFrameSaveState[] mFrames = ReadCallFrames(r, opts);
            EventDispatchCursorSaveState[] mEvents = ReadEventCursors(r, opts);
            modal = new SuspendedModalSaveState(mState, mPhase, mFrames, mEvents);
        }

        int saveDialogPage = r.ReadInt32();
        int pendingSaveSlot = r.ReadInt32();
        int slotFlagsLen = ReadBoundedCount(r, opts.MaxCollectionCount, "SlotAvailableFlags length");
        var slotFlags = new bool[slotFlagsLen];
        for (int i = 0; i < slotFlagsLen; i++) slotFlags[i] = r.ReadBoolean();

        return new SystemFlowSaveStateSnapshot(
            State: state,
            CurrentPhase: phase,
            IsAwaitingSystemInput: awaitingInput,
            ComAbleMap: comAbleMap,
            LastCheckedComCode: lastCheckedCom,
            LastAddedDisplayCom: lastAddedCom,
            PrintedComColumns: printedCols,
            DoTrainCom: doTrainCom,
            NeedWaitAfterEventComEnd: needWaitAfter,
            CallTrainCommands: callTrainCommands,
            IsCallTrainActive: isCallTrainActive,
            SuspendedModalState: modal,
            SaveDialogPage: saveDialogPage,
            PendingSaveTargetSlot: pendingSaveSlot,
            SlotAvailableFlags: slotFlags);
    }

    private static void WriteEngineRuntimeSection(PayloadWriter w, EngineRuntimeSaveStateSnapshot eng)
    {
        WriteTag(w, EngineTag);

        w.Write((byte)eng.Status);

        // PendingInputRequest
        w.Write(eng.PendingInputRequest is not null);
        if (eng.PendingInputRequest is { } req)
        {
            w.Write(req.GenerationId);
            w.Write((byte)req.Kind);
            w.Write(req.TimeoutMilliseconds.HasValue);
            if (req.TimeoutMilliseconds.HasValue) w.Write(req.TimeoutMilliseconds.Value);
            WriteNullableString(w, req.TimeoutMessage);
            w.Write(req.AllowMouseHitTest);
            w.Write(req.CanSkipWithMessageSkip);
            w.Write(req.DisplayTime);
            w.Write(req.NoFocus);
            w.Write(req.MouseExtended);
            w.Write(req.SkipWithDefault);

            IReadOnlyList<ButtonDescriptor>? btns = req.ActiveButtons;
            w.Write(btns is not null);
            if (btns is not null)
            {
                w.Write(btns.Count);
                for (int i = 0; i < btns.Count; i++) WriteButtonDescriptor(w, btns[i]);
            }
        }

        // PendingScriptInputMeta
        w.Write(eng.PendingScriptInputMeta is not null);
        if (eng.PendingScriptInputMeta is { } meta)
        {
            w.Write((byte)meta.Kind);
            w.Write((ushort)meta.Flags);
            w.Write(meta.HasDefault);
            w.Write(meta.DefaultInt);
            WriteString(w, meta.DefaultStr);
            w.Write(meta.TargetRegister.HasValue);
            if (meta.TargetRegister.HasValue) w.Write(meta.TargetRegister.Value);
            WriteNullableString(w, meta.TimeoutMessage);
            w.Write(meta.DisplayTime);
            w.Write(meta.NoFocus);
            w.Write(meta.MouseExtended);
            w.Write(meta.SkipWithDefault);
        }

        // CurrentCycleButtons
        w.Write(eng.CurrentCycleButtons.Length);
        for (int i = 0; i < eng.CurrentCycleButtons.Length; i++)
        {
            WriteButtonDescriptor(w, eng.CurrentCycleButtons[i]);
        }

        w.Write(eng.InputGeneration);
        w.Write(eng.ButtonGeneration);
        w.Write(eng.LastAwaitMilliseconds);
        w.Write(eng.IsSkipDisplay);
        w.Write(eng.CurrentRedrawMode);
        w.Write(eng.CurrentForeColorRgba);
        w.Write(eng.CurrentBackColorRgba);
        w.Write(eng.CurrentFontStyle);
        WriteString(w, eng.CurrentFontName);
        WriteString(w, eng.CurrentAlignmentName);
        WriteString(w, eng.TextBoxText);
        w.Write(eng.TextBoxBounds.HasValue);
        if (eng.TextBoxBounds is { } tb)
        {
            w.Write(tb.X);
            w.Write(tb.Y);
            w.Write(tb.Width);
        }

        w.Write(eng.AnimeTimerIntervalMs);
        w.Write(eng.ElapsedAnimationMs);
        w.Write(eng.BitmapCacheEnabledForNextLine);
        w.Write(eng.ForceKanaMode);
        w.Write(eng.SkipLogEnabled);
        w.Write(eng.FlowInputEnabled);
        w.Write(eng.FlowInputDefaultInt);
        w.Write(eng.FlowInputCanSkip);
        w.Write(eng.FlowInputForceSkip);
        w.Write(eng.FlowInputStringEnabled);
        WriteString(w, eng.FlowInputDefaultStr);
        WriteString(w, eng.LastOutputLog);

        // BGM channel snapshot
        w.Write(eng.BgmChannel.IsPlaying);
        WriteNullableString(w, eng.BgmChannel.VirtualPath);
        w.Write(eng.BgmChannel.Volume);
        w.Write(eng.BgmChannel.IsLooping);

        // Viewport
        w.Write(eng.Viewport.LogicalWidth);
        w.Write(eng.Viewport.LogicalHeight);
        w.Write(eng.Viewport.FontSize);
        w.Write(eng.Viewport.LineHeight);
    }

    private static EngineRuntimeSaveStateSnapshot ReadEngineRuntimeSection(PayloadReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, EngineTag, "EngineRuntime");

        var status = (EngineStepStatus)r.ReadByte();

        InputRequest? pendingReq = null;
        if (r.ReadBoolean())
        {
            long genId = r.ReadInt64();
            var kind = (InputRequestKind)r.ReadByte();
            long? timeoutMs = r.ReadBoolean() ? r.ReadInt64() : null;
            string? timeoutMsg = ReadNullableString(r, opts);
            bool allowMouse = r.ReadBoolean();
            bool canSkip = r.ReadBoolean();
            bool displayTime = r.ReadBoolean();
            bool noFocus = r.ReadBoolean();
            bool mouseExtended = r.ReadBoolean();
            bool skipWithDefault = r.ReadBoolean();

            ButtonDescriptor[]? activeButtons = null;
            if (r.ReadBoolean())
            {
                int btnCount = ReadBoundedCount(r, opts.MaxCollectionCount, "ActiveButtons count");
                activeButtons = new ButtonDescriptor[btnCount];
                for (int i = 0; i < btnCount; i++) activeButtons[i] = ReadButtonDescriptor(r, opts);
            }

            pendingReq = new InputRequest(
                GenerationId: genId,
                Kind: kind,
                TimeoutMilliseconds: timeoutMs,
                TimeoutMessage: timeoutMsg,
                AllowMouseHitTest: allowMouse,
                ActiveButtons: activeButtons,
                CanSkipWithMessageSkip: canSkip,
                DisplayTime: displayTime,
                NoFocus: noFocus,
                MouseExtended: mouseExtended,
                SkipWithDefault: skipWithDefault);
        }

        PendingScriptInputMeta? pendingMeta = null;
        if (r.ReadBoolean())
        {
            var kind = (InputRequestKind)r.ReadByte();
            var flags = (WaitInputFlags)r.ReadUInt16();
            bool hasDef = r.ReadBoolean();
            long defInt = r.ReadInt64();
            string defStr = ReadString(r, opts);
            int? targetReg = r.ReadBoolean() ? r.ReadInt32() : null;
            string? timeoutMsg = ReadNullableString(r, opts);
            bool displayTime = r.ReadBoolean();
            bool noFocus = r.ReadBoolean();
            bool mouseExtended = r.ReadBoolean();
            bool skipWithDefault = r.ReadBoolean();
            pendingMeta = new PendingScriptInputMeta(kind, flags, hasDef, defInt, defStr, targetReg, timeoutMsg, displayTime, noFocus, mouseExtended, skipWithDefault);
        }

        if (pendingReq is not null && pendingMeta is not null && (pendingMeta.Flags & WaitInputFlags.ButtonInventoryOnly) != 0)
        {
            pendingReq = pendingReq with { IsButtonOnly = true };
        }

        int cycleBtnCount = ReadBoundedCount(r, opts.MaxCollectionCount, "CurrentCycleButtons count");
        var cycleButtons = new ButtonDescriptor[cycleBtnCount];
        for (int i = 0; i < cycleBtnCount; i++) cycleButtons[i] = ReadButtonDescriptor(r, opts);

        long inputGen = r.ReadInt64();
        long buttonGen = r.ReadInt64();
        long lastAwaitMs = r.ReadInt64();
        bool isSkipDisplay = r.ReadBoolean();
        int redrawMode = r.ReadInt32();
        uint foreRgba = r.ReadUInt32();
        uint backRgba = r.ReadUInt32();
        int fontStyle = r.ReadInt32();
        string fontName = ReadString(r, opts);
        string alignName = ReadString(r, opts);
        string textBoxText = ReadString(r, opts);
        (int X, int Y, int Width)? textBoxBounds = r.ReadBoolean()
            ? (r.ReadInt32(), r.ReadInt32(), r.ReadInt32())
            : null;
        int animeInterval = r.ReadInt32();
        long elapsedAnimMs = r.ReadInt64();
        bool bitmapCacheNext = r.ReadBoolean();
        int forceKana = r.ReadInt32();
        bool skipLog = r.ReadBoolean();
        bool flowEnabled = r.ReadBoolean();
        long flowDefInt = r.ReadInt64();
        bool flowCanSkip = r.ReadBoolean();
        bool flowForceSkip = r.ReadBoolean();
        bool flowStrEnabled = r.ReadBoolean();
        string flowDefStr = ReadString(r, opts);
        string lastOutLog = ReadString(r, opts);

        var bgm = new AudioChannelSnapshot(
            IsPlaying: r.ReadBoolean(),
            VirtualPath: ReadNullableString(r, opts),
            Volume: r.ReadInt32(),
            IsLooping: r.ReadBoolean());

        var viewport = new LogicalViewport(
            LogicalWidth: r.ReadInt32(),
            LogicalHeight: r.ReadInt32(),
            FontSize: r.ReadInt32(),
            LineHeight: r.ReadInt32());

        return new EngineRuntimeSaveStateSnapshot(
            Status: status,
            PendingInputRequest: pendingReq,
            PendingScriptInputMeta: pendingMeta,
            CurrentCycleButtons: cycleButtons,
            InputGeneration: inputGen,
            ButtonGeneration: buttonGen,
            LastAwaitMilliseconds: lastAwaitMs,
            IsSkipDisplay: isSkipDisplay,
            CurrentRedrawMode: redrawMode,
            CurrentForeColorRgba: foreRgba,
            CurrentBackColorRgba: backRgba,
            CurrentFontStyle: fontStyle,
            CurrentFontName: fontName,
            CurrentAlignmentName: alignName,
            TextBoxText: textBoxText,
            TextBoxBounds: textBoxBounds,
            AnimeTimerIntervalMs: animeInterval,
            ElapsedAnimationMs: elapsedAnimMs,
            BitmapCacheEnabledForNextLine: bitmapCacheNext,
            ForceKanaMode: forceKana,
            SkipLogEnabled: skipLog,
            FlowInputEnabled: flowEnabled,
            FlowInputDefaultInt: flowDefInt,
            FlowInputCanSkip: flowCanSkip,
            FlowInputForceSkip: flowForceSkip,
            FlowInputStringEnabled: flowStrEnabled,
            FlowInputDefaultStr: flowDefStr,
            LastOutputLog: lastOutLog,
            BgmChannel: bgm,
            Viewport: viewport);
    }

    private static void WriteButtonDescriptor(PayloadWriter w, ButtonDescriptor b)
    {
        w.Write(b.GenerationId);
        WriteString(w, b.Text);
        w.Write(b.IsIntegerButton);
        w.Write(b.IntValue);
        WriteNullableString(w, b.StringValue);
        w.Write(b.Bounds.X);
        w.Write(b.Bounds.Y);
        w.Write(b.Bounds.Width);
        w.Write(b.Bounds.Height);
        w.Write(b.FocusColorRgba.HasValue);
        if (b.FocusColorRgba.HasValue) w.Write(b.FocusColorRgba.Value);
    }

    private static ButtonDescriptor ReadButtonDescriptor(PayloadReader r, SaveStateReadOptions opts)
    {
        long genId = r.ReadInt64();
        string text = ReadString(r, opts);
        bool isInt = r.ReadBoolean();
        long intVal = r.ReadInt64();
        string? strVal = ReadNullableString(r, opts);
        var bounds = new LogicalRect(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        uint? focusRgba = r.ReadBoolean() ? r.ReadUInt32() : null;
        return new ButtonDescriptor(genId, text, isInt, intVal, strVal, bounds, focusRgba);
    }
}
