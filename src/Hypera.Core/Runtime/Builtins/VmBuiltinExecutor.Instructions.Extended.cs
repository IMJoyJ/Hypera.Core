using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private static EngineStepStatus? ExecuteBuiltinInstructionExtended(
        EmueraEngine engine,
        BuiltinInstructionKind kind,
        CallWindow w,
        VariableStore vars)
    {
        switch (kind)
        {
            // Input & Suspension Statement Forms
            case BuiltinInstructionKind.WAIT:
            case BuiltinInstructionKind.WAITANYKEY:
            case BuiltinInstructionKind.FORCEWAIT:
                return (!engine.IsSkipDisplay || kind == BuiltinInstructionKind.FORCEWAIT) &&
                       engine.IssueAnyKeyWait(canSkipWithMessageSkip: kind != BuiltinInstructionKind.FORCEWAIT)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TWAIT:
                return engine.IssueTimedWait(w.GetInt(0), forceNoSkip: w.GetInt(1) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.AWAIT:
                engine.EmitYieldFrame(Math.Max(1L, w.GetInt(0, 1L)), notifyRedrawFlush: true, DisplayFrameReason.Await);
                return EngineStepStatus.Yielded;

            case BuiltinInstructionKind.INPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.IntValue,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.INPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.StringValue,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEINPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.OneInt,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEINPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.OneString,
                    WaitInputFlags.None,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TINPUT:
            case BuiltinInstructionKind.TINPUTNF:
                return engine.IssueScriptInput(
                    InputRequestKind.IntValue,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defInt: w.GetInt(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TINPUTNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TINPUTS:
            case BuiltinInstructionKind.TINPUTSNF:
                return engine.IssueScriptInput(
                    InputRequestKind.StringValue,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defStr: w.GetStr(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TINPUTSNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TONEINPUT:
            case BuiltinInstructionKind.TONEINPUTNF:
                return engine.IssueScriptInput(
                    InputRequestKind.OneInt,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defInt: w.GetInt(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TONEINPUTNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.TONEINPUTS:
            case BuiltinInstructionKind.TONEINPUTSNF:
                return engine.IssueScriptInput(
                    InputRequestKind.OneString,
                    WaitInputFlags.HasDefault | WaitInputFlags.HasTimeout,
                    hasDef: true,
                    defStr: w.GetStr(1),
                    timeoutMs: Math.Max(0L, w.GetInt(0)),
                    timeoutMsg: w.HasArg(3) ? w.GetStr(3) : vars.ReplaceConfig.TimeupLabel,
                    displayTime: !w.HasArg(2) || w.GetInt(2) != 0,
                    noFocus: kind == BuiltinInstructionKind.TONEINPUTSNF,
                    mouseExtended: w.HasArg(4) && w.GetInt(4) != 0,
                    skipWithDefault: w.HasArg(5) && w.GetInt(5) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.BINPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.IntValue,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.BINPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.StringValue,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEBINPUT:
                return engine.IssueScriptInput(
                    InputRequestKind.OneInt,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defInt: w.GetInt(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.ONEBINPUTS:
                return engine.IssueScriptInput(
                    InputRequestKind.OneString,
                    WaitInputFlags.ButtonInventoryOnly,
                    hasDef: w.HasArg(0),
                    defStr: w.GetStr(0),
                    mouseExtended: w.HasArg(1) && w.GetInt(1) != 0,
                    skipWithDefault: w.HasArg(2) && w.GetInt(2) != 0)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.INPUTMOUSEKEY:
                return engine.IssueScriptInput(
                    InputRequestKind.MouseClick,
                    WaitInputFlags.PrimitiveMouseKey | (w.HasArg(0) && w.GetInt(0) > 0 ? WaitInputFlags.HasTimeout : WaitInputFlags.None),
                    timeoutMs: w.HasArg(0) && w.GetInt(0) > 0 ? w.GetInt(0) : null)
                    ? EngineStepStatus.WaitingInput
                    : null;

            case BuiltinInstructionKind.INPUTANY:
                return engine.IssueScriptInput(InputRequestKind.StringValue, WaitInputFlags.AnyValue)
                    ? EngineStepStatus.WaitingInput
                    : null;

            // Extended Console, HTML, Background Image, Tooltip, Persistence & Legacy Display Instructions
            case BuiltinInstructionKind.DEBUGCLEAR:
                if (engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint)
                {
                    engine.ClearDebugLog();
                }

                return null;

            case BuiltinInstructionKind.HTML_PRINT_ISLAND_CLEAR:
                engine.ConsoleBuffer.HtmlPrintIslandClear();
                return null;

            case BuiltinInstructionKind.HTML_TAGSPLIT:
                ExecuteHtmlTagSplit(vars, w);
                return null;

            case BuiltinInstructionKind.PRINT_IMG:
            {
                if (engine.IsSkipDisplay)
                {
                    return null;
                }

                string src = w.GetStr(0);
                string? srcb = w.HasArg(1) ? w.GetStr(1) : null;
                string? srcm = w.HasArg(2) ? w.GetStr(2) : null;
                int pxMask = w.HasArg(6) ? (int)w.GetInt(6) : 0;
                MixedNum? height = w.HasArg(3) ? new MixedNum(w.GetInt(3), (pxMask & (1 << 0)) != 0) : null;
                MixedNum? width = w.HasArg(4) ? new MixedNum(w.GetInt(4), (pxMask & (1 << 1)) != 0) : null;
                MixedNum? ypos = w.HasArg(5) ? new MixedNum(w.GetInt(5), (pxMask & (1 << 2)) != 0) : null;
                engine.PrintImg(src, srcb, srcm, height, width, ypos);
                return null;
            }

            case BuiltinInstructionKind.PRINT_RECT:
            {
                if (engine.IsSkipDisplay)
                {
                    return null;
                }

                if (w.Count == 1)
                {
                    engine.PrintRect(
                        new MixedNum(0f, false),
                        new MixedNum(0f, false),
                        new MixedNum(w.GetInt(0), false),
                        new MixedNum(100f, false));
                    return null;
                }

                if (w.Count == 2)
                {
                    engine.PrintRect(
                        new MixedNum(0f, false),
                        new MixedNum(0f, false),
                        new MixedNum(w.GetInt(0), false),
                        new MixedNum(w.GetInt(1), false));
                    return null;
                }

                int pxMask = w.HasArg(4) ? (int)w.GetInt(4) : 0;
                engine.PrintRect(
                    new MixedNum(w.GetInt(0), (pxMask & (1 << 0)) != 0),
                    new MixedNum(w.GetInt(1), (pxMask & (1 << 1)) != 0),
                    new MixedNum(w.GetInt(2), (pxMask & (1 << 2)) != 0),
                    new MixedNum(w.GetInt(3), (pxMask & (1 << 3)) != 0));
                return null;
            }

            case BuiltinInstructionKind.PRINT_SPACE:
            {
                if (engine.IsSkipDisplay)
                {
                    return null;
                }

                long width = w.HasArg(0) ? w.GetInt(0) : 0L;
                bool isPx = w.HasArg(1) && w.GetInt(1) != 0;
                engine.PrintSpace(new MixedNum(width, isPx));
                return null;
            }

            case BuiltinInstructionKind.PRINT_ABL:
            case BuiltinInstructionKind.PRINT_TALENT:
            case BuiltinInstructionKind.PRINT_MARK:
            case BuiltinInstructionKind.PRINT_EXP:
            case BuiltinInstructionKind.PRINT_PALAM:
                ExecuteLegacyPrintCharaStat(engine, vars, kind, checked((int)w.GetInt(0)));
                return null;

            case BuiltinInstructionKind.PRINT_ITEM:
                ExecutePrintItem(engine, vars);
                return null;

            case BuiltinInstructionKind.PRINT_SHOPITEM:
                ExecutePrintShopItem(engine, vars);
                return null;

            case BuiltinInstructionKind.UPCHECK:
                ExecuteUpCheck(engine, vars);
                return null;

            case BuiltinInstructionKind.CUPCHECK:
                ExecuteCUpCheck(engine, vars, checked((int)w.GetInt(0)));
                return null;

            case BuiltinInstructionKind.SETBGIMAGE:
                ExecuteSetBgImage(engine, w);
                return null;

            case BuiltinInstructionKind.REMOVEBGIMAGE:
                if (w.HasArg(0))
                {
                    engine.RemoveBackground(w.GetStr(0));
                }

                return null;

            case BuiltinInstructionKind.CLEARBGIMAGE:
                engine.ConsoleBuffer.ClearBackgroundImages();
                return null;

            case BuiltinInstructionKind.SAVEVAR:
                ExecuteSaveVar(engine, w);
                return null;

            case BuiltinInstructionKind.LOADVAR:
                vars.Result = engine.LoadVarData(w.GetStr(0)) ? 1L : 0L;
                return null;

            case BuiltinInstructionKind.SAVECHARA:
                ExecuteSaveChara(engine, w);
                return null;

            case BuiltinInstructionKind.LOADCHARA:
                vars.Result = engine.LoadCharaData(w.GetStr(0)) ? 1L : 0L;
                return null;

            case BuiltinInstructionKind.TOOLTIP_SETCOLOR:
            case BuiltinInstructionKind.TOOLTIP_SETDELAY:
            case BuiltinInstructionKind.TOOLTIP_SETDURATION:
            case BuiltinInstructionKind.TOOLTIP_SETFONT:
            case BuiltinInstructionKind.TOOLTIP_SETFONTSIZE:
            case BuiltinInstructionKind.TOOLTIP_CUSTOM:
            case BuiltinInstructionKind.TOOLTIP_FORMAT:
            case BuiltinInstructionKind.TOOLTIP_IMG:
                ExecuteTooltipInstruction(engine, kind, w);
                return null;

            case BuiltinInstructionKind.CLEARTEXTBOX:
                engine.TextBoxText = string.Empty;
                return null;

            case BuiltinInstructionKind.FORCEKANA:
                engine.ForceKanaMode = (int)w.GetInt(0);
                return null;

            case BuiltinInstructionKind.SKIPLOG:
                engine.SkipLogEnabled = w.GetInt(0) != 0;
                return null;

            case BuiltinInstructionKind.UPDATECHECK:
                vars.Result = engine.ResolveConfigInt("ForbidUpdateCheck") != 0 ? 4L : 3L;
                return null;

            case BuiltinInstructionKind.HPR_OVERLAY:
            case BuiltinInstructionKind.HPR_TEXT_OUTLINE:
            case BuiltinInstructionKind.HPR_TEXT_BGCOLOR:
            case BuiltinInstructionKind.HPR_LAYER_TRANSFORM:
            case BuiltinInstructionKind.HPR_AUDIO_FADE:
            case BuiltinInstructionKind.HPR_AUDIO_PLAY:
                ExecuteEffectInstruction(engine, kind, w);
                return null;

            case BuiltinInstructionKind.HPR_PRINT_STREAM or BuiltinInstructionKind.HPR_PRINT_STREAM_END when engine.IsSkipDisplay:
                return null;

            case BuiltinInstructionKind.HPR_PRINT_STREAM:
                engine.PrintStream(w.GetStr(0));
                return null;

            case BuiltinInstructionKind.HPR_PRINT_STREAM_END:
                engine.ConsoleBuffer.EndStream();
                return null;

            case >= BuiltinInstructionKind.HPR_TASK_WAIT and <= BuiltinInstructionKind.HPR_STORE_LIST:
                return ExecuteTaskInstruction(engine, kind, w, vars);

            default:
                return null;
        }
    }
}
