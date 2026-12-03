using Hypera.Rendering;
using Hypera.Runtime;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed partial class StandaloneHostTests
{
    [Fact]
    public void PrintStyled_AutoWrapsInlineBracketButtonsAndRespectsPrintPlain()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_inline_btn_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                PRINTL [0] Start Game   [1] Load Game
                PRINTPLAIN [9] Plain Not Button
                PRINTL
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Step());
            ConsoleScene scene = host.Engine.ConsoleBuffer.CaptureScene();
            float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);

            // First printed line has two clickable buttons: 0 and 1
            ConsoleLine btnLine = scene.VisibleLines[0];
            List<ConsoleRenderPart> buttonParts = btnLine.Parts.Where(static p => p.Button is { IsButton: true }).ToList();
            Assert.Equal(2, buttonParts.Count);
            Assert.Equal(0L, buttonParts[0].Button!.IntValue);
            Assert.Equal(1L, buttonParts[1].Button!.IntValue);

            // Hit-testing directly over the second button resolves IntValue == 1
            ConsoleRenderPart secondPart = buttonParts[1];
            float hitX = secondPart.X + (secondPart.Width * 0.5f);
            float hitY = lineTops[0] + (secondPart.Height * 0.5f);
            ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(scene, hitX, hitY, host.Engine.Graphics, host.Engine.Sprites);
            Assert.True(hit.HasActiveButton);
            Assert.Equal(1L, hit.ActiveButton!.IntValue);

            // Second printed line (PRINTPLAINL) has NO clickable buttons
            ConsoleLine plainLine = scene.VisibleLines[1];
            Assert.DoesNotContain(plainLine.Parts, static p => p.Button is { IsButton: true });
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void HtmlPrintNoNewLineAndCustomDrawLine_ClearLineCountAndFullViewportWidthAreAccurate()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_html_drawline_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "emuera.config"),
                "ウィンドウ幅:1230\nウィンドウ高さ:950\nフォント名:ＭＳ ゴシック\nフォントサイズ:16\n一行の高さ:16\n");

            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                CUSTOMDRAWLINE —
                FOR LOCAL, 0, 5
                    HTML_PRINT "<p align='center'>FRAME_TAG</p>", 1
                    PRINTL
                    PRINTL Spacer
                    CLEARLINE 2
                NEXT
                HTML_PRINT "<p align='center'>FINAL_FRAME</p>", 1
                PRINTL
                PRINTL Done
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Step());
            ConsoleScene scene = host.Engine.ConsoleBuffer.CaptureScene();

            // 1. CUSTOMDRAWLINE — must span >= 95% of 1230px logical width without wrapping
            ConsoleLine divider = scene.VisibleLines[0];
            Assert.True(divider.ContentWidth >= 1230f * 0.95f && divider.ContentWidth <= 1230.5f,
                $"Expected divider ContentWidth near 1230px, got {divider.ContentWidth}px.");

            // 2. HTML_PRINT ..., 1 + PRINTL + PRINTL Spacer = 2 logical lines -> CLEARLINE 2 removes ALL 5 fade frames!
            Assert.Equal(3, scene.VisibleLines.Count); // divider + FINAL_FRAME + Done
            Assert.DoesNotContain(scene.VisibleLines, static l => l.PlainText.Contains("FRAME_TAG", StringComparison.Ordinal));
            Assert.Contains("FINAL_FRAME", scene.VisibleLines[1].PlainText, StringComparison.Ordinal);
            Assert.Equal("Done", scene.VisibleLines[2].PlainText);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void FontRegistry_ExtractsTrueTypeLegacyFamilyNameWhenSubfamilyIsCustom()
    {
        // Build a minimal valid TrueType sfnt with a 'name' table where nameID=1 is "xonFont"
        // (matching custom TTF fonts whose DirectWrite FamilyName combines legacy family + custom subfamily).
        byte[] ttfBytes = BuildMinimalTtfWithNameTable(
            (platformId: 3, encodingId: 1, langId: 0x0409, nameId: 1, text: "xonFont"),
            (platformId: 3, encodingId: 1, langId: 0x0409, nameId: 2, text: "xonng_angreed328"),
            (platformId: 3, encodingId: 1, langId: 0x0409, nameId: 16, text: "xonFont Typo"));

        IReadOnlyList<string> extracted = FontRegistry.ExtractTrueTypeFamilyNames(ttfBytes);
        Assert.Contains("xonFont", extracted);
        Assert.Contains("xonFont Typo", extracted);
        Assert.DoesNotContain("xonng_angreed328", extracted);
    }

    [Fact]
    public void ResetColorAndResetFont_AreNotSwallowedByDebugOnlyFlag()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_resetcolor_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "emuera.config"),
                "文字色:192,192,192\n選択中文字色:255,255,0\nフォント名:MS Gothic\n");

            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                SETCOLOR 0x00FF00
                PRINTL GreenLine
                RESETCOLOR
                PRINTL SilverLine
                SETCOLOR 0xFFFF00
                FONTBOLD
                SETFONT "Arial"
                PRINTL StyledLine
                RESETCOLOR
                FONTREGULAR
                SETFONT
                PRINTL RestoredLine
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Step());
            ConsoleScene scene = host.Engine.ConsoleBuffer.CaptureScene();
            Assert.Equal(4, scene.VisibleLines.Count);

            ConsoleRenderPart greenPart = scene.VisibleLines[0].Parts[0];
            ConsoleRenderPart silverPart = scene.VisibleLines[1].Parts[0];
            ConsoleRenderPart styledPart = scene.VisibleLines[2].Parts[0];
            ConsoleRenderPart restoredPart = scene.VisibleLines[3].Parts[0];

            Assert.Equal(0x00FF00FFu, greenPart.ColorRgba);
            Assert.Equal(0xC0C0C0FFu, silverPart.ColorRgba);
            Assert.Equal(0xFFFF00FFu, styledPart.ColorRgba);
            Assert.True((styledPart.FontStyle & FontStyleFlags.Bold) != 0);
            Assert.Equal("Arial", styledPart.FontFamily);

            Assert.Equal(0xC0C0C0FFu, restoredPart.ColorRgba);
            Assert.Equal(FontStyleFlags.Regular, restoredPart.FontStyle);
            Assert.Equal("MS Gothic", restoredPart.FontFamily);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void LineCount_ClearLine_And_GetDisplayLine_StayAlignedPastMaxLogLikeCardTextCache()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_maxlog_cache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "emuera.config"),
                "履歴ログの行数:100\n");

            // Mirrors large cache scripts: once MaxLog (100) is exceeded, LINECOUNT must still advance
            // monotonically so CLEARLINE deletes every printed card line, and GETDISPLAYLINE(100..100-N)
            // reads every card's lines cleanly across repeated print+clear iterations.
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                #DIM DYNAMIC LSTART
                #DIM DYNAMIC LEND
                #DIM DYNAMIC USED
                #DIM DYNAMIC I
                #DIM DYNAMIC J
                FOR I, 0, 120
                    PRINTFORML PREFILL_{I}
                NEXT
                REDRAW 0
                FOR I, 0, 5
                    LSTART = LINECOUNT
                    PRINTFORML CARD_{I}_ALPHA
                    PRINTFORML CARD_{I}_BETA
                    PRINTFORML CARD_{I}_GAMMA
                    LEND = LINECOUNT
                    USED = LEND - LSTART
                    LOCALS:I =
                    FOR J, 100, (100 - (USED + 1)), -1
                        LOCALS:I += GETDISPLAYLINE(J) + " "
                    NEXT
                    CLEARLINE USED
                NEXT
                REDRAW 1
                RESULTS:0 = %LOCALS:0%
                RESULTS:1 = %LOCALS:4%
                PRINTL FINAL_VISIBLE_MARKER
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Step());
            VariableStore vars = host.Engine.FastVariables!;
            Assert.Contains("CARD_0_ALPHA", vars.ResultsSpan[0]);
            Assert.Contains("CARD_0_BETA", vars.ResultsSpan[0]);
            Assert.Contains("CARD_0_GAMMA", vars.ResultsSpan[0]);
            Assert.Contains("CARD_4_ALPHA", vars.ResultsSpan[1]);
            Assert.Contains("CARD_4_BETA", vars.ResultsSpan[1]);
            Assert.Contains("CARD_4_GAMMA", vars.ResultsSpan[1]);

            IReadOnlyList<string> lines = host.Engine.ConsoleBuffer.GetAllPlainTextLines();
            Assert.DoesNotContain(lines, static l => l.Contains("CARD_", StringComparison.Ordinal));
            Assert.Equal("FINAL_VISIBLE_MARKER", lines[^1]);
            Assert.Equal(121, host.Engine.ConsoleBuffer.LineCount);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void RedrawZeroAndAwait_TrackRedrawFlushSequenceAndPreservePendingButtonIdentity()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_redraw_hover_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                REDRAW 0
                PRINTL Progress 50%
                AWAIT 1
                CLEARLINE 1
                REDRAW 1
                PRINTFORM %"移動[400]",25,RIGHT%
                PRINTFORM %"外出する[460]",25,RIGHT%
                PRINTL
                PRINTC オプション[810]
                PRINTC 決闘者辞典[456]
                PRINTL
                PRINTBUTTON "[PendingBtn]", 999
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            // 1. First yield is AWAIT 1 while REDRAW 0 is active -> RedrawFlushSequence increments so host presents banner!
            long initialFlush = host.Engine.RedrawFlushSequence;
            EngineStepStatus st1 = host.Engine.Step();
            Assert.Equal(EngineStepStatus.Yielded, st1);
            Assert.Equal(0, host.Engine.CurrentRedrawMode);
            Assert.True(host.Engine.RedrawFlushSequence > initialFlush);

            // 2. Continue to INPUT -> REDRAW 1 restored, progress line cleared, full suffix buttons & pending button work!
            EngineStepStatus st2 = host.Engine.Step();
            Assert.Equal(EngineStepStatus.WaitingInput, st2);
            Assert.Equal(1, host.Engine.CurrentRedrawMode);

            ConsoleScene scene1 = host.Engine.ConsoleBuffer.CaptureScene();
            ConsoleScene scene2 = host.Engine.ConsoleBuffer.CaptureScene();

            Assert.DoesNotContain(scene1.VisibleLines, static l => l.PlainText.Contains("Progress 50%", StringComparison.Ordinal));

            // Suffix bracket buttons ("移動[400]", "外出する[460]") and PRINTC ("オプション[810]") must cover full label!
            // Matches Emuera.NET ButtonStringCreator: suffix-mode buttons on a shared line include their leading padding.
            List<ConsoleRenderPart> line0Btns = scene1.VisibleLines[0].Parts.Where(static p => p.Button is { IsButton: true }).ToList();
            Assert.Equal(2, line0Btns.Count);
            Assert.Equal("移動[400]", line0Btns[0].Text?.Trim());
            Assert.Equal(400L, line0Btns[0].Button!.IntValue);
            Assert.Equal("外出する[460]", line0Btns[1].Text?.Trim());
            Assert.Equal(460L, line0Btns[1].Button!.IntValue);

            List<ConsoleRenderPart> line1Btns = scene1.VisibleLines[1].Parts.Where(static p => p.Button is { IsButton: true }).ToList();
            Assert.Equal(2, line1Btns.Count);
            Assert.Equal("オプション[810]", line1Btns[0].Text);
            Assert.Equal(810L, line1Btns[0].Button!.IntValue);
            Assert.Equal("決闘者辞典[456]", line1Btns[1].Text);
            Assert.Equal(456L, line1Btns[1].Button!.IntValue);

            // Pending uncommitted line button must preserve ReferenceEquals across repeated CaptureScene() calls!
            ConsoleRenderPart pendingBtn1 = scene1.VisibleLines[2].Parts.Single(static p => p.Button is { IsButton: true });
            ConsoleRenderPart pendingBtn2 = scene2.VisibleLines[2].Parts.Single(static p => p.Button is { IsButton: true });
            Assert.True(ReferenceEquals(pendingBtn1.Button, pendingBtn2.Button),
                "Pending line HtmlButtonContext should keep reference identity across repaints so hover never drops.");
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void PrintStringBuffer_FullLineAutoButtonAcrossMultiplePrintFormsStylesAndMixedHtml()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_emuera_btn_creator_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                ; Line 0: Multi-part colored list pattern (multiple PRINTFORM calls + SETCOLOR -> single full-line button 0)
                PRINTFORM %"山札",6,RIGHT%
                PRINTFORM [{0,4}] 
                SETCOLOR 0xFFCC66
                PRINTFORM Live☆Twin キスキル
                SETCOLOR 0xFF4444
                PRINTFORM  / (★ 2) / (攻:   500/守:     0)
                RESETCOLOR
                PRINTL
                ; Line 1: Abbreviated mode (PRINTFORM run flushed before HTML_PRINT ...,1 explicit button)
                PRINTFORM %"山札",6,RIGHT%
                PRINTFORM [{5,4}] 
                HTML_PRINT "<button value='5' title='CardTooltip'>Live☆Twin リィラ</button>", 1
                PRINTL
                ; Line 2: Mixed mode with 2+ spaces separating buttons
                PRINTFORML Label [10] First  Label [20] Second
                ; Line 3: Nested/unmatched brackets stay plain text (exact Emuera ButtonStringCreator.lex rule)
                PRINTFORML Broken [[30]] and ][40]
                ; Line 4: Unflushed pending line with [99] before BINPUT must still register button 99
                PRINTFORM Pending [99] Choice
                BINPUT
                A:0 = RESULT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });

            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Step());
            ConsoleScene scene = host.Engine.ConsoleBuffer.CaptureScene();
            float[] lineTops = ConsoleHitTester.ComputeVisibleLineTops(scene);

            // Line 0: EVERY styled part on the entire row shares ONE HtmlButtonContext with IntValue == 0!
            ConsoleLine row0 = scene.VisibleLines[0];
            Assert.True(row0.Parts.Count >= 3, $"Expected multiple styled parts on row 0, got {row0.Parts.Count}");
            HtmlButtonContext? sharedBtn = row0.Parts[0].Button;
            Assert.NotNull(sharedBtn);
            Assert.True(sharedBtn!.IsButton);
            Assert.Equal(0L, sharedBtn.IntValue);
            foreach (ConsoleRenderPart part in row0.Parts)
            {
                Assert.True(ReferenceEquals(sharedBtn, part.Button),
                    $"Part '{part.Text}' should share the exact same full-line HtmlButtonContext.");
            }

            // Hit-testing far right on the ATK/DEF text hits button 0!
            ConsoleRenderPart lastPart = row0.Parts[^1];
            ConsoleHitTestResult hitRight = ConsoleHitTester.HitTestLogicalPoint(
                scene,
                lastPart.X + (lastPart.Width * 0.5f),
                lineTops[0] + (lastPart.Height * 0.5f),
                host.Engine.Graphics,
                host.Engine.Sprites);
            Assert.True(hitRight.HasActiveButton);
            Assert.Equal(0L, hitRight.ActiveButton!.IntValue);
            Assert.True(ReferenceEquals(sharedBtn, hitRight.ActiveButton));

            // Line 1: Prefix run ("  山札[   5] ") flushed as button 5, followed by HTML button 5 with CardTooltip!
            ConsoleLine row1 = scene.VisibleLines[1];
            List<ConsoleRenderPart> row1Btns = row1.Parts.Where(static p => p.Button is { IsButton: true }).ToList();
            Assert.Equal(2, row1Btns.Count);
            Assert.Equal(5L, row1Btns[0].Button!.IntValue);
            Assert.Contains("山札", row1Btns[0].Text, StringComparison.Ordinal);
            Assert.Equal(5L, row1Btns[1].Button!.IntValue);
            Assert.Equal("CardTooltip", row1Btns[1].Button!.Title);

            // Line 2: Mixed mode splits on 2+ spaces into two separate buttons 10 and 20
            ConsoleLine row2 = scene.VisibleLines[2];
            List<ConsoleRenderPart> row2Btns = row2.Parts.Where(static p => p.Button is { IsButton: true }).ToList();
            Assert.Equal(2, row2Btns.Count);
            Assert.Equal(10L, row2Btns[0].Button!.IntValue);
            Assert.Equal(20L, row2Btns[1].Button!.IntValue);

            // Line 3: Nested/unmatched brackets produce zero buttons
            ConsoleLine row3 = scene.VisibleLines[3];
            Assert.DoesNotContain(row3.Parts, static p => p.Button is { IsButton: true });

            // Line 4: Pending unflushed "[99]" button is accepted by BINPUT!
            host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 99));
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());
            Assert.Equal(99L, host.Engine.FastVariables!.GetInt("A", 0));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void TooltipAndGlyphFallback_DefaultFontAndMissingGlyphFallback_RenderNonAsciiWithoutTofu()
    {
        using var fonts = new FontRegistry();
        using var measurer = new GlyphMeasurer(fonts);
        using var compositor = new SkiaFrameCompositor(fonts, measurer);

        var viewport = new LogicalViewport(640, 240, 18, 19);
        var console = new VirtualConsoleBuffer(viewport, measurer, defaultFontFamily: "MS Gothic");

        // 1. Default tooltip inherits the console's configured CJK-capable font family (never null Segoe UI)
        Assert.Equal("MS Gothic", console.Tooltip.FontFamily);

        // 2. Per-glyph fallback resolves real non-zero glyphs for Kana, Kanji, and ☆ even if primary font is Latin-only
        int[] sampleCodePoints = ['ア', 'ド', 'ラ', '魔', 0x2606 /* ☆ */];
        foreach (int cp in sampleCodePoints)
        {
            SKTypeface? fb = fonts.ResolveCharacterFallback(cp);
            Assert.NotNull(fb);
            using var fbFont = new SKFont(fb!, 16f);
            Assert.NotEqual((ushort)0, fbFont.GetGlyph(cp));
        }

        // Deduplication: repeated lookups return the exact same cached SKTypeface instance
        SKTypeface? kana1 = fonts.ResolveCharacterFallback('ア');
        SKTypeface? kana2 = fonts.ResolveCharacterFallback('ド');
        Assert.NotNull(kana1);
        Assert.Same(kana1, kana2);

        // 3. Tooltip rendering works cleanly both with DefaultFontFamily fallback AND when Tooltip.FontFamily is Latin-only
        const string tooltipText = "E.R.ARG☆ S-アドラ";
        console.Tooltip = console.Tooltip with
        {
            ActiveText = tooltipText,
            AnchorX = 20f,
            AnchorY = 20f,
            FontFamily = "Segoe UI", // deliberately Latin-only to exercise missing-glyph fallback
            FontSize = 14,
        };

        ConsoleScene scene = console.CaptureScene();
        Assert.Equal("MS Gothic", scene.DefaultFontFamily);
        Assert.True(measurer.MeasureTextWidth(tooltipText, 14f, "Segoe UI") > 60f);

        using var bitmap = new SKBitmap(640, 240, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            compositor.RenderScene(canvas, 640, 240, scene);
        }

        // Verify dark text pixels were drawn inside the cream tooltip box (anchor +12,+18 => x=32, y=38)
        int creamPixels = 0;
        int inkPixels = 0;
        for (int y = 40; y < 60; y++)
        {
            for (int x = 34; x < 180; x++)
            {
                SKColor px = bitmap.GetPixel(x, y);
                if (px.Red > 240 && px.Green > 240 && px.Blue > 200) creamPixels++;
                else if (px.Red < 80 && px.Green < 80 && px.Blue < 80) inkPixels++;
            }
        }

        Assert.True(creamPixels > 200, $"Expected tooltip background fill pixels, found {creamPixels}.");
        Assert.True(inkPixels > 80, $"Expected rendered non-ASCII tooltip glyph ink pixels, found {inkPixels}.");
    }

    private static byte[] BuildMinimalTtfWithNameTable(params (ushort platformId, ushort encodingId, ushort langId, ushort nameId, string text)[] records)
    {
        using var strMs = new MemoryStream();
        var encoded = new List<(ushort plat, ushort enc, ushort lang, ushort id, ushort off, ushort len)>();
        foreach (var r in records)
        {
            byte[] bytes = r.platformId is 3 or 0
                ? System.Text.Encoding.BigEndianUnicode.GetBytes(r.text)
                : System.Text.Encoding.Latin1.GetBytes(r.text);
            ushort off = (ushort)strMs.Position;
            strMs.Write(bytes, 0, bytes.Length);
            encoded.Add((r.platformId, r.encodingId, r.langId, r.nameId, off, (ushort)bytes.Length));
        }

        byte[] strBytes = strMs.ToArray();
        int nameHeaderLen = 6 + (encoded.Count * 12);
        int nameTableLen = nameHeaderLen + strBytes.Length;
        int nameTableOffset = 12 + 16; // sfnt header (12) + 1 table dir record (16)

        byte[] buf = new byte[nameTableOffset + nameTableLen];
        // sfntVersion = 0x00010000, numTables = 1
        buf[1] = 1;
        buf[5] = 1;
        // Table record: 'name'
        buf[12] = (byte)'n'; buf[13] = (byte)'a'; buf[14] = (byte)'m'; buf[15] = (byte)'e';
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), (uint)nameTableOffset);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(24, 4), (uint)nameTableLen);

        // name table header
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nameTableOffset + 2, 2), (ushort)encoded.Count);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nameTableOffset + 4, 2), (ushort)nameHeaderLen);

        for (int i = 0; i < encoded.Count; i++)
        {
            int nr = nameTableOffset + 6 + (i * 12);
            var rec = encoded[i];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nr, 2), rec.plat);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nr + 2, 2), rec.enc);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nr + 4, 2), rec.lang);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nr + 6, 2), rec.id);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nr + 8, 2), rec.len);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(nr + 10, 2), rec.off);
        }

        strBytes.CopyTo(buf, nameTableOffset + nameHeaderLen);
        return buf;
    }
}
