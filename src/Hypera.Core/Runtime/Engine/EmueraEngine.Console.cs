using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    // -------------------------------------------------------------------------
    // Console Output & Display Helpers
    // -------------------------------------------------------------------------

    public void RegisterButtonDescriptor(string text, bool isInt, long intValue, string? strValue = null, LogicalRect bounds = default)
    {
        _currentCycleButtons.Add(new ButtonDescriptor(
            _buttonGeneration,
            text,
            isInt,
            intValue,
            strValue,
            bounds,
            Options.FocusColorRgba));
    }

    internal void PrintStyled(string text, PrintModifierFlags flags)
    {
        uint color = (flags & PrintModifierFlags.DefaultColor) != 0 ? Options.ForeColorRgba : CurrentForeColorRgba;
        string projected = (flags & PrintModifierFlags.ForceKana) != 0
            ? ForceKanaMode switch
            {
                1 => EastAsianStringOps.ToKatakana(text),
                2 => EastAsianStringOps.ToHiragana(text, widenHalfwidth: false),
                3 => EastAsianStringOps.ToHalf(EastAsianStringOps.ToKatakana(text)),
                _ => text,
            }
            : text;

        bool isSingleLine = (flags & PrintModifierFlags.SingleLine) != 0;
        if (isSingleLine)
        {
            // Match EmueraConsole.PrintSingleLine: empty string is a no-op; non-empty flushes pending line first.
            if (string.IsNullOrEmpty(projected))
            {
                return;
            }

            FlushPendingLine();
        }

        bool useDefaultColor = (flags & PrintModifierFlags.DefaultColor) != 0;
        bool isPlainText = (flags & PrintModifierFlags.PlainText) != 0;

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            projected,
            color,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);

        if (isPlainText)
        {
            ConsoleBuffer.PrintPlain(projected, useDefaultColor: useDefaultColor);
        }
        else
        {
            ConsoleBuffer.Print(projected, useDefaultColor: useDefaultColor);
        }

        if (isSingleLine)
        {
            PrintNewLine(noWrap: true);
        }
        else if ((flags & PrintModifierFlags.NewLine) != 0)
        {
            PrintNewLine();
        }
    }

    internal void PrintColumnCell(string text, bool rightAlign, PrintModifierFlags flags)
    {
        // Match EmueraConsole.CreateTypeCString: PRINTC right-pads to PrintCLength, PRINTLC left-pads to PrintCLength + 1.
        int widthCols = rightAlign
            ? Math.Max(1, Options.PrintCLength)
            : Math.Max(1, Options.PrintCLength) + 1;
        int textBytes = EastAsianStringOps.GetStrlenS(text, Options.LanguageCodePage);
        int pad = Math.Max(0, widthCols - textBytes);
        bool useDefaultColor = (flags & PrintModifierFlags.DefaultColor) != 0;
        bool isPlainText = (flags & PrintModifierFlags.PlainText) != 0;
        string projected = (flags & PrintModifierFlags.ForceKana) != 0
            ? ForceKanaMode switch
            {
                1 => EastAsianStringOps.ToKatakana(text),
                2 => EastAsianStringOps.ToHiragana(text, widenHalfwidth: false),
                3 => EastAsianStringOps.ToHalf(EastAsianStringOps.ToKatakana(text)),
                _ => text,
            }
            : text;

        if (isPlainText)
        {
            string padded = rightAlign ? new string(' ', pad) + projected : projected + new string(' ', pad);
            PrintStyled(padded, flags);
            return;
        }

        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        if (rightAlign && pad > 0)
        {
            ConsoleBuffer.PrintPlain(new string(' ', pad), useDefaultColor: useDefaultColor);
        }

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            projected,
            useDefaultColor ? Options.ForeColorRgba : CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.PrintAutoButtonCell(projected, useDefaultColor: useDefaultColor);

        if (!rightAlign && pad > 0)
        {
            ConsoleBuffer.PrintPlain(new string(' ', pad), useDefaultColor: useDefaultColor);
        }

        if ((flags & PrintModifierFlags.NewLine) != 0)
        {
            PrintNewLine();
        }
    }

    internal void PrintButtonSpan(string label, bool isInt, long intVal, string? strVal)
    {
        RegisterButtonDescriptor(label, isInt, intVal, strVal);
        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintButtonSpan,
            default,
            label,
            CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize,
            ButtonGeneration: _buttonGeneration,
            ButtonIntValue: isInt ? intVal : null,
            ButtonStrValue: isInt ? null : (strVal ?? string.Empty)));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        ConsoleBuffer.PrintButton(label, isInt ? intVal.ToString(CultureInfo.InvariantCulture) : (strVal ?? string.Empty));
    }

    internal void PrintButtonLine(string label, long intVal)
    {
        PrintButtonSpan(label, isInt: true, intVal, null);
        PrintNewLine();
    }

    internal void PrintButtonColumn(string label, long intVal, bool rightAlign) =>
        PrintButtonColumn(label, isInt: true, intVal, strVal: null, rightAlign);

    internal void PrintButtonColumn(string label, bool isInt, long intVal, string? strVal, bool rightAlign)
    {
        int widthCols = Math.Max(1, Options.PrintCLength);
        int textBytes = EastAsianStringOps.GetStrlenS(label, Options.LanguageCodePage);
        int pad = Math.Max(0, widthCols - textBytes);
        if (rightAlign && pad > 0)
        {
            PrintStyled(new string(' ', pad), PrintModifierFlags.PlainText);
        }

        PrintButtonSpan(label, isInt, intVal, strVal);
        if (!rightAlign && pad > 0)
        {
            PrintStyled(new string(' ', pad), PrintModifierFlags.PlainText);
        }
    }

    internal void PrintTextLine(string text) => PrintStyled(text, PrintModifierFlags.NewLine);

    internal void PrintStream(string text)
    {
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        string[] lines = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            bool isEnded = i < lines.Length - 1;
            if (lines[i].Length > 0 || isEnded)
            {
                PrintStreamPiece(lines[i]);
            }

            if (isEnded)
            {
                ConsoleBuffer.EndStream();
            }
        }

        SyncLineCount();
    }

    private void PrintStreamPiece(string text)
    {
        if (ConsoleBuffer.AppendToStream(text) && _displayOperations is [.., { Kind: DisplayOperationKind.NewLine }])
        {
            _displayOperations.RemoveAt(_displayOperations.Count - 1);
        }

        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan, default, text, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
    }

    internal void PrintSingleLine(string text, bool isTemporary = false)
    {
        FlushPendingLine();

        if (!string.IsNullOrEmpty(text))
        {
            RecordDisplayOperation(new DisplayOperation(
                DisplayOperationKind.PrintTextSpan,
                default,
                text,
                Options.ForeColorRgba,
                CurrentFontName,
                Options.FontSize));
            ConsoleBuffer.CurrentFontFamily = CurrentFontName;
            ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
            ConsoleBuffer.PrintPlain(text, useDefaultColor: true);
        }

        PrintNewLine(noWrap: true, isTemporary: isTemporary);
    }

    internal void PrintNewLine(bool noWrap = false, bool isTemporary = false)
    {
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
        ConsoleBuffer.NewLine(noWrap, isTemporary);
        SyncLineCount();
    }

    /// <summary>
    /// Mirrors Emuera's <c>EmueraConsole.PrintFlush(false)</c>: commits the current pending line if non-empty,
    /// and does nothing when the pending buffer is already empty.
    /// </summary>
    internal void FlushPendingLine()
    {
        if (ConsoleBuffer.HasPendingLine)
        {
            PrintNewLine();
        }
    }

    internal string BuildLineString(string? customPattern = null, string? fontName = null)
    {
        string unit = string.IsNullOrEmpty(customPattern) ? (FastVariables?.ReplaceConfig.DrawLineString ?? "-") : customPattern;
        if (string.IsNullOrEmpty(unit))
        {
            unit = "-";
        }

        float unitPx = Glyphs.MeasureTextWidth(
            unit,
            Options.FontSize,
            fontName ?? CurrentFontName,
            FontStyleFlags.Regular);

        int repeatCount;
        if (unitPx > 0.5f)
        {
            repeatCount = Math.Max(1, (int)MathF.Floor(Viewport.LogicalWidth / unitPx));
        }
        else
        {
            int cols = Math.Max(1, Viewport.LogicalWidth / Math.Max(1, Options.FontSize / 2));
            int unitWidth = Math.Max(1, EastAsianStringOps.GetStrlenS(unit, Options.LanguageCodePage));
            repeatCount = Math.Max(1, cols / unitWidth);
        }

        var sb = new StringBuilder(repeatCount * unit.Length);
        for (int i = 0; i < repeatCount; i++)
        {
            sb.Append(unit);
        }

        return sb.ToString();
    }

    internal void PrintDrawLine(string? customPattern = null)
    {
        FlushPendingLine();
        string line = BuildLineString(customPattern);
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.DrawLineRule, default, line, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        FontStyleFlags prevStyle = ConsoleBuffer.FontStyle;
        string prevFont = ConsoleBuffer.CurrentFontFamily;
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = FontStyleFlags.Regular;
        ConsoleBuffer.PrintPlain(line);
        ConsoleBuffer.NewLine(noWrap: true);
        ConsoleBuffer.FontStyle = prevStyle;
        ConsoleBuffer.CurrentFontFamily = prevFont;
        SyncLineCount();
    }

    internal void ClearLines(int logicalCount)
    {
        if (logicalCount <= 0)
        {
            return;
        }

        ConsoleBuffer.ClearLine(logicalCount);
        SyncLineCount();
    }

    internal void ReuseLastLine(string replacement)
    {
        // Match Emuera REUSELASTLINE -> PrintTemporaryLine -> PrintSingleLine(str, temporary: true).
        if (string.IsNullOrEmpty(replacement))
        {
            return;
        }

        FlushPendingLine();
        RecordDisplayOperation(new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            default,
            replacement,
            CurrentForeColorRgba,
            CurrentFontName,
            Options.FontSize));
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        ConsoleBuffer.Print(replacement, useDefaultColor: false);
        PrintNewLine(noWrap: true, isTemporary: true);
    }

    internal void PrintHtml(string html, bool isIsland, bool noNewLine, int islandDepth = 0)
    {
        ConsoleBuffer.CurrentFontFamily = CurrentFontName;
        ConsoleBuffer.FontStyle = (FontStyleFlags)(CurrentFontStyle & 0xF);
        html = ShownHtml(html);
        string plainText;
        if (isIsland)
        {
            ConsoleBuffer.HtmlPrintIsland(html, islandDepth);
            plainText = HtmlPrintEngine.ToPlainText(html);
        }
        else if (noNewLine)
        {
            ConsoleBuffer.HtmlPrint(html, noWrap: false, noNewLine: true);
            plainText = HtmlPrintEngine.ToPlainText(html);
        }
        else
        {
            FlushPendingLine();
            ConsoleBuffer.HtmlPrint(html, noWrap: false, noNewLine: false);
            SyncLineCount();
            plainText = ConsoleBuffer.LastCommittedPlainText;
        }

        // Also register any <button value='...'> elements parsed from HTML into current button generation!
        ExtractHtmlButtons(html);
        RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.PrintTextSpan, default, plainText, CurrentForeColorRgba, CurrentFontName, Options.FontSize));
        if (!noNewLine && !isIsland)
        {
            RecordDisplayOperation(new DisplayOperation(DisplayOperationKind.NewLine, default));
        }
    }

    internal void PrintImg(
        string src,
        string? srcb = null,
        string? srcm = null,
        MixedNum? height = null,
        MixedNum? width = null,
        MixedNum? ypos = null)
    {
        string shownSrc = ShownSprite(src ?? string.Empty);
        string? shownSrcb = !string.IsNullOrEmpty(srcb) ? ShownSprite(srcb) : null;
        string? shownSrcm = !string.IsNullOrEmpty(srcm) ? ShownSprite(srcm) : null;
        ConsoleBuffer.PrintImg(shownSrc, shownSrcb, shownSrcm, height, width, ypos);
        int opW = width.HasValue ? (int)width.Value.Value : Options.FontSize;
        int opH = height.HasValue ? (int)height.Value.Value : Options.FontSize;
        int opY = ypos.HasValue ? (int)ypos.Value.Value : 0;
        AppendDisplayOperation(new DisplayOperation(DisplayOperationKind.DrawSprite, new LogicalRect(0, opY, opW, opH), ResourceKey: shownSrc));
    }

    internal void PrintRect(MixedNum x, MixedNum y, MixedNum width, MixedNum height)
    {
        ConsoleBuffer.PrintRect(x, y, width, height);
        AppendDisplayOperation(new DisplayOperation(
            DisplayOperationKind.DrawShape,
            new LogicalRect((int)x.Value, (int)y.Value, (int)width.Value, (int)height.Value),
            ColorRgba: CurrentForeColorRgba));
    }

    internal void PrintSpace(MixedNum width)
    {
        ConsoleBuffer.PrintSpace(width);
        AppendDisplayOperation(new DisplayOperation(
            DisplayOperationKind.DrawShape,
            new LogicalRect(0, 0, (int)width.Value, 0),
            ColorRgba: CurrentForeColorRgba));
    }

    internal void SetForeColorRgb24(long rgb)
    {
        CurrentForeColorRgba = (((uint)(rgb & 0xFF_FFFF)) << 8) | 0xFFu;
        ConsoleBuffer.CurrentForeColorRgba = CurrentForeColorRgba;
    }

    internal void ResetForeColor()
    {
        CurrentForeColorRgba = Options.ForeColorRgba;
        ConsoleBuffer.CurrentForeColorRgba = CurrentForeColorRgba;
    }

    internal void SetBackColorRgb24(long rgb)
    {
        CurrentBackColorRgba = (((uint)(rgb & 0xFF_FFFF)) << 8) | 0xFFu;
        ConsoleBuffer.CurrentBackColorRgba = CurrentBackColorRgba;
    }

    internal void ResetBackColor()
    {
        CurrentBackColorRgba = Options.BackColorRgba;
        ConsoleBuffer.CurrentBackColorRgba = CurrentBackColorRgba;
    }

    internal void SetTextAlignment(string align)
    {
        switch (align.Trim().ToUpperInvariant())
        {
            case "CENTER":
                CurrentAlignmentName = "CENTER";
                ConsoleBuffer.Alignment = TextAlignment.Center;
                break;
            case "RIGHT":
                CurrentAlignmentName = "RIGHT";
                ConsoleBuffer.Alignment = TextAlignment.Right;
                break;
            default:
                CurrentAlignmentName = "LEFT";
                ConsoleBuffer.Alignment = TextAlignment.Left;
                break;
        }
    }

    internal bool CheckSoundExists(string relativeSoundPath)
    {
        if (string.IsNullOrWhiteSpace(relativeSoundPath)) return false;
        string normalized = VfsPathNormalizer.Normalize(relativeSoundPath);
        return FileSystem.FileExists(normalized) || FileSystem.FileExists("sound/" + normalized);
    }

    private void ExtractHtmlButtons(string html)
    {
        foreach ((bool isInt, long intBtn, string valStr) in HtmlPrintEngine.EnumerateActiveButtons(html))
        {
            RegisterButtonDescriptor(valStr, isInt: isInt, intBtn, valStr);
        }
    }

    private void SyncLineCount()
    {
        if (FastVariables is not null)
        {
            FastVariables.ContextLineCount = ConsoleBuffer.LineCount;
        }
    }
}
