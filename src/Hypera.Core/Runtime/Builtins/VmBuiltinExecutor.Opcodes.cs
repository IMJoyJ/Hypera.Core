using Hypera.Localization;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private const PrintModifierFlags TextSourceModifierMask =
        PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string ResolveConsolePrintText(
        EmueraEngine engine,
        CallFrame frame,
        Instruction insn,
        PrintModifierFlags flags,
        bool allowConstString = true)
    {
        if ((flags & PrintModifierFlags.FromStrForm) != 0)
        {
            return frame.FinishStrForm();
        }

        if (allowConstString && (flags & PrintModifierFlags.ConstString) != 0)
        {
            var strConsts = engine.CodeOf(frame).StringConstants;
            return strConsts[insn.Immediate];
        }

        string[] strRegs = frame.StrRegisters;
        return insn.A < strRegs.Length ? (strRegs[insn.A] ?? string.Empty) : string.Empty;
    }

    // -------------------------------------------------------------------------
    // Console & Rich Layout Opcodes (0x00C0..0x00D1)
    // -------------------------------------------------------------------------

    public static bool ExecuteConsoleOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var flags = (PrintModifierFlags)insn.Aux;
        PrintModifierFlags styleFlags = flags & ~TextSourceModifierMask;
        bool isPrintOpcode = insn.Op is OpCode.Print or OpCode.PrintLine or OpCode.PrintWait or OpCode.PrintSingle or OpCode.PrintColumn;
        bool isTextPrintOpcode = isPrintOpcode || insn.Op is OpCode.ReuseLastLine or OpCode.HtmlPrint;

        if (isPrintOpcode && (styleFlags & PrintModifierFlags.DebugOnly) != 0)
        {
            frame.PassiveDebugGuardEndPc = -1;
            if ((engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint) &&
                insn.Op is OpCode.Print or OpCode.PrintLine)
            {
                string dbgText = ResolveConsolePrintText(engine, frame, insn, flags);
                bool dbgNewLine = insn.Op == OpCode.PrintLine || (styleFlags & PrintModifierFlags.NewLine) != 0;
                engine.AppendDebugLog(dbgText, dbgNewLine);
            }
            else if ((flags & PrintModifierFlags.FromStrForm) != 0)
            {
                _ = frame.FinishStrForm();
            }

            return false;
        }

        if (engine.IsSkipDisplay && insn.Op is not (OpCode.SetColor or OpCode.SetBgColor or OpCode.SetStyle or OpCode.SetAlignment or OpCode.SetFont))
        {
            if (isTextPrintOpcode && (flags & PrintModifierFlags.FromStrForm) != 0)
            {
                _ = frame.FinishStrForm();
            }

            return false;
        }

        string[] strRegs = frame.StrRegisters;
        long[] intRegs = frame.IntRegisters;

        switch (insn.Op)
        {
            case OpCode.Print:
            {
                string text = ResolveConsolePrintText(engine, frame, insn, flags);
                engine.PrintStyled(text, styleFlags);
                bool noNewLineWait = (styleFlags & PrintModifierFlags.NoNewLineWait) != 0;
                return (styleFlags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0
                    && engine.IssueAnyKeyWait(canSkipWithMessageSkip: true, flushPendingLine: !noNewLineWait);
            }

            case OpCode.PrintLine:
            {
                string text = ResolveConsolePrintText(engine, frame, insn, flags);
                engine.PrintStyled(text, styleFlags | PrintModifierFlags.NewLine);
                return false;
            }

            case OpCode.PrintWait:
            {
                string text = ResolveConsolePrintText(engine, frame, insn, flags);
                bool noNewLineWait = (styleFlags & PrintModifierFlags.NoNewLineWait) != 0;
                PrintModifierFlags eff = noNewLineWait
                    ? (styleFlags | PrintModifierFlags.WaitInput)
                    : (styleFlags | PrintModifierFlags.NewLine | PrintModifierFlags.WaitInput);
                engine.PrintStyled(text, eff);
                return engine.IssueAnyKeyWait(canSkipWithMessageSkip: true, flushPendingLine: !noNewLineWait);
            }

            case OpCode.PrintSingle:
            {
                string text = ResolveConsolePrintText(engine, frame, insn, flags);
                engine.PrintStyled(text, styleFlags | PrintModifierFlags.SingleLine | PrintModifierFlags.NewLine);
                return false;
            }

            case OpCode.PrintColumn:
            {
                string text = ResolveConsolePrintText(engine, frame, insn, flags);
                bool rightAlign = (styleFlags & PrintModifierFlags.LeftAlignColumn) == 0;
                engine.PrintColumnCell(text, rightAlign, styleFlags);
                return false;
            }

            case OpCode.PrintButton:
            {
                string label = (strRegs[insn.A] ?? string.Empty).Replace("\n", string.Empty, StringComparison.Ordinal);
                bool isStrButton = (insn.Aux & 0x8000) != 0;
                bool rightAlign = (styleFlags & PrintModifierFlags.RightAlignColumn) != 0;
                bool leftAlign = (styleFlags & PrintModifierFlags.LeftAlignColumn) != 0;
                if (rightAlign || leftAlign)
                {
                    if (isStrButton)
                    {
                        engine.PrintButtonColumn(label, isInt: false, intVal: 0L, strVal: strRegs[insn.B] ?? string.Empty, rightAlign: rightAlign);
                    }
                    else
                    {
                        engine.PrintButtonColumn(label, isInt: true, intVal: intRegs[insn.B], strVal: null, rightAlign: rightAlign);
                    }
                }
                else if (isStrButton)
                {
                    engine.PrintButtonSpan(label, isInt: false, intVal: 0L, strVal: strRegs[insn.B] ?? string.Empty);
                }
                else
                {
                    engine.PrintButtonSpan(label, isInt: true, intVal: intRegs[insn.B], strVal: null);
                }

                return false;
            }

            case OpCode.PrintBar:
            {
                VariableStore vars = engine.RequireVariableStore();
                string bar = EastAsianStringOps.BarStr(
                    intRegs[insn.A],
                    intRegs[insn.B],
                    intRegs[insn.C],
                    vars.ReplaceConfig.BarChar1,
                    vars.ReplaceConfig.BarChar2);
                engine.PrintStyled(bar, styleFlags);
                return false;
            }

            case OpCode.DrawLine:
            {
                string? custom = insn.Aux != 0 && insn.A < strRegs.Length ? strRegs[insn.A] : null;
                engine.PrintDrawLine(custom);
                return false;
            }

            case OpCode.ClearLine:
                engine.ClearLines(insn.A < intRegs.Length ? (int)Math.Max(0, intRegs[insn.A]) : Math.Max(0, insn.Immediate));
                return false;

            case OpCode.ReuseLastLine:
            {
                string text = ResolveConsolePrintText(engine, frame, insn, flags);
                engine.ReuseLastLine(text);
                return false;
            }

            case OpCode.HtmlPrint:
            {
                bool isIsland = (styleFlags & PrintModifierFlags.HtmlIsland) != 0;
                bool noNewLine = (styleFlags & PrintModifierFlags.HtmlNoNewLine) != 0;
                bool allowConst = !isIsland || (styleFlags & PrintModifierFlags.HtmlIslandDepthReg) != 0;
                string html = ResolveConsolePrintText(engine, frame, insn, flags, allowConstString: allowConst);
                int islandDepth = 0;
                if (isIsland)
                {
                    islandDepth = (styleFlags & PrintModifierFlags.HtmlIslandDepthReg) != 0 && insn.B < intRegs.Length
                        ? (int)Math.Clamp(intRegs[insn.B], int.MinValue, int.MaxValue)
                        : insn.Immediate;
                }

                engine.PrintHtml(html, isIsland, noNewLine, islandDepth);
                return false;
            }

            case OpCode.PrintImg:
            {
                string resName = strRegs[insn.A] ?? string.Empty;
                int w = insn.B < intRegs.Length ? (int)intRegs[insn.B] : engine.Options.FontSize;
                int h = insn.C < intRegs.Length ? (int)intRegs[insn.C] : engine.Options.FontSize;
                int y = insn.D < intRegs.Length ? (int)intRegs[insn.D] : 0;
                engine.PrintImg(
                    resName,
                    height: new MixedNum(h, IsPixel: true),
                    width: new MixedNum(w, IsPixel: true),
                    ypos: new MixedNum(y, IsPixel: true));
                return false;
            }

            case OpCode.PrintShape:
            {
                int x = insn.A < intRegs.Length ? (int)intRegs[insn.A] : 0;
                int y = insn.B < intRegs.Length ? (int)intRegs[insn.B] : 0;
                int w = insn.C < intRegs.Length ? (int)intRegs[insn.C] : 0;
                int h = insn.D < intRegs.Length ? (int)intRegs[insn.D] : 0;
                if (insn.Aux == 1)
                {
                    engine.PrintSpace(new MixedNum(w, IsPixel: false));
                }
                else
                {
                    engine.PrintRect(
                        new MixedNum(x, IsPixel: false),
                        new MixedNum(y, IsPixel: false),
                        new MixedNum(w, IsPixel: false),
                        new MixedNum(h, IsPixel: false));
                }

                return false;
            }

            case OpCode.SetColor:
                if (insn.Aux == 0xFFFF)
                {
                    engine.ResetForeColor();
                }
                else
                {
                    engine.SetForeColorRgb24(intRegs[insn.A]);
                }

                return false;

            case OpCode.SetBgColor:
                if (insn.Aux == 0xFFFF)
                {
                    engine.ResetBackColor();
                }
                else
                {
                    engine.SetBackColorRgb24(intRegs[insn.A]);
                }

                return false;

            case OpCode.SetStyle:
                engine.CurrentFontStyle = insn.Aux == 0xFFFF ? 0 : (int)intRegs[insn.A];
                return false;

            case OpCode.SetAlignment:
            {
                string align = insn.A < strRegs.Length ? (strRegs[insn.A] ?? "LEFT") : "LEFT";
                engine.SetTextAlignment(align);
                return false;
            }

            case OpCode.SetFont:
            {
                string fontName = insn.Aux == 0xFFFF || insn.A >= strRegs.Length || string.IsNullOrEmpty(strRegs[insn.A])
                    ? engine.Options.FontName
                    : strRegs[insn.A];
                if (!string.IsNullOrWhiteSpace(fontName) && !engine.Fonts.HasFont(fontName))
                {
                    engine.RecordDiagnostic(
                        "FONT",
                        EngineText.Of("diag.runtime.setfont_unregistered", fontName, string.Join(", ", engine.Fonts.CustomFamilyNames)),
                        dedupeKey: $"SETFONT:{fontName.Trim()}");
                }

                engine.CurrentFontName = fontName;
                return false;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool ExecuteFormatStr1DirectPrint(
        EmueraEngine engine,
        CallFrame frame,
        FormatStr1PrintKind printKind,
        PrintModifierFlags flags,
        string text)
    {
        PrintModifierFlags styleFlags = flags & ~TextSourceModifierMask;
        bool isPrintKind = printKind is FormatStr1PrintKind.Print
            or FormatStr1PrintKind.PrintLine
            or FormatStr1PrintKind.PrintWait
            or FormatStr1PrintKind.PrintSingle
            or FormatStr1PrintKind.PrintColumn;

        if (isPrintKind && (styleFlags & PrintModifierFlags.DebugOnly) != 0)
        {
            frame.PassiveDebugGuardEndPc = -1;
            if ((engine.Options.UseDebugCommand || engine.AlwaysCaptureDebugPrint)
                && printKind is FormatStr1PrintKind.Print or FormatStr1PrintKind.PrintLine)
            {
                bool dbgNewLine = printKind == FormatStr1PrintKind.PrintLine
                    || (styleFlags & PrintModifierFlags.NewLine) != 0;
                engine.AppendDebugLog(text, dbgNewLine);
            }

            return false;
        }

        if (engine.IsSkipDisplay)
        {
            return false;
        }

        switch (printKind)
        {
            case FormatStr1PrintKind.Print:
            {
                engine.PrintStyled(text, styleFlags);
                bool noNewLineWait = (styleFlags & PrintModifierFlags.NoNewLineWait) != 0;
                return (styleFlags & (PrintModifierFlags.WaitInput | PrintModifierFlags.NoNewLineWait)) != 0
                    && engine.IssueAnyKeyWait(canSkipWithMessageSkip: true, flushPendingLine: !noNewLineWait);
            }

            case FormatStr1PrintKind.PrintLine:
                engine.PrintStyled(text, styleFlags | PrintModifierFlags.NewLine);
                return false;

            case FormatStr1PrintKind.PrintWait:
            {
                bool noNewLineWait = (styleFlags & PrintModifierFlags.NoNewLineWait) != 0;
                PrintModifierFlags eff = noNewLineWait
                    ? (styleFlags | PrintModifierFlags.WaitInput)
                    : (styleFlags | PrintModifierFlags.NewLine | PrintModifierFlags.WaitInput);
                engine.PrintStyled(text, eff);
                return engine.IssueAnyKeyWait(canSkipWithMessageSkip: true, flushPendingLine: !noNewLineWait);
            }

            case FormatStr1PrintKind.PrintSingle:
                engine.PrintStyled(text, styleFlags | PrintModifierFlags.SingleLine | PrintModifierFlags.NewLine);
                return false;

            case FormatStr1PrintKind.PrintColumn:
            {
                bool rightAlign = (styleFlags & PrintModifierFlags.LeftAlignColumn) == 0;
                engine.PrintColumnCell(text, rightAlign, styleFlags);
                return false;
            }

            case FormatStr1PrintKind.ReuseLastLine:
                engine.ReuseLastLine(text);
                return false;

            case FormatStr1PrintKind.HtmlPrint:
            {
                bool isIsland = (styleFlags & PrintModifierFlags.HtmlIsland) != 0;
                bool noNewLine = (styleFlags & PrintModifierFlags.HtmlNoNewLine) != 0;
                engine.PrintHtml(text, isIsland, noNewLine, 0);
                return false;
            }

            default:
                throw new InvalidOperationException(EngineText.Of("diag.runtime.invalid_print_kind", (ushort)printKind));
        }
    }

    // -------------------------------------------------------------------------
    // Dedicated Graphics / Sprite / CBG Opcodes (0x00E0..0x00EC)
    // -------------------------------------------------------------------------

    public static void ExecuteGraphicsOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        long[] ir = frame.IntRegisters;
        string[] sr = frame.StrRegisters;

        switch (insn.Op)
        {
            case OpCode.GraphicsCreate:
                ir[insn.A] = engine.Graphics.Create(engine.CreateCanvasId(ir[insn.B]), (int)ir[insn.C], (int)ir[insn.D]) ? 1L : 0L;
                break;

            case OpCode.GraphicsDispose:
                ir[insn.A] = engine.Graphics.DisposeSurface(engine.OwnCanvasId(ir[insn.B])) ? 1L : 0L;
                break;

            case OpCode.GraphicsClear:
                ir[insn.A] = engine.Graphics.Clear(engine.CanvasId(ir[insn.B]), (uint)ir[insn.C]) ? 1L : 0L;
                break;

            case OpCode.SpriteDispose:
                ir[insn.A] = engine.Sprites.DisposeSprite(engine.OwnSprite(sr[insn.B] ?? string.Empty)) ? 1L : 0L;
                break;

            case OpCode.CbgSetGraphics:
            {
                bool ok = engine.ConsoleBuffer.CbgSetGraphics(engine.ShownCanvasId(ir[insn.B]), (int)ir[insn.C], (int)ir[insn.D], insn.Immediate);
                if (insn.A < ir.Length) ir[insn.A] = ok ? 1L : 0L;
                break;
            }

            case OpCode.CbgSetButtonMap:
            {
                bool ok = engine.ConsoleBuffer.CbgSetButtonMap(engine.ShownCanvasId(ir[insn.B]));
                if (insn.A < ir.Length) ir[insn.A] = ok ? 1L : 0L;
                break;
            }

            case OpCode.CbgSetSprite:
            {
                bool ok = engine.ConsoleBuffer.CbgSetSprite(engine.ShownSprite(sr[insn.B] ?? string.Empty), (int)ir[insn.C], (int)ir[insn.D], insn.Immediate);
                if (insn.A < ir.Length) ir[insn.A] = ok ? 1L : 0L;
                break;
            }

            case OpCode.CbgClear:
                engine.ConsoleBuffer.CbgClear();
                if (insn.A < ir.Length) ir[insn.A] = 1L;
                break;
        }
    }

    // -------------------------------------------------------------------------
    // Extended Subsystem Opcodes: AudioOp
    // -------------------------------------------------------------------------

    public static void ExecuteAudioOp(EmueraEngine engine, CallFrame frame, Instruction insn)
    {
        var subOp = (AudioSubOp)(insn.Immediate != 0 ? insn.Immediate : insn.Aux);
        var w = new CallWindow(engine, frame, insn);
        switch (subOp)
        {
            case AudioSubOp.PlaySound:
            {
                string path = w.GetStr(0);
                int repeatCount = w.HasArg(1) ? (int)w.GetInt(1, 1) : 1;
                int ch = w.HasArg(2) ? Math.Clamp((int)w.GetInt(2), 0, 9) : 0;
                engine.Audio.PlaySoundEffect(ch, path, loop: repeatCount <= 0 || repeatCount > 1);
                break;
            }
            case AudioSubOp.StopSound:
                if (w.HasArg(0))
                {
                    int ch = (int)w.GetInt(0);
                    if (ch >= 0 && ch < 10) engine.Audio.StopSoundEffect(ch);
                    else engine.Audio.StopAllSoundEffects();
                }
                else
                {
                    engine.Audio.StopAllSoundEffects();
                }

                break;
            case AudioSubOp.PlayBgm:
                engine.Audio.PlayBgm(w.GetStr(0), loop: true);
                break;
            case AudioSubOp.StopBgm:
                engine.Audio.StopBgm();
                break;
            case AudioSubOp.SetSoundVolume:
            {
                int vol = (int)w.GetInt(0);
                for (int ch = 0; ch < 10; ch++)
                {
                    engine.Audio.SetSoundEffectVolume(ch, vol);
                }

                break;
            }
            case AudioSubOp.SetBgmVolume:
                engine.Audio.SetBgmVolume((int)w.GetInt(0));
                break;
        }
    }
}
