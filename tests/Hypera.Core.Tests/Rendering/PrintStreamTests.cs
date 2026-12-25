using System.Text;
using Hypera.Configuration;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Plugins;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Rendering;

public sealed class PrintStreamTests
{
    private static string Played(string body, RuntimeOptions? runtime = null)
    {
        using HyperaGameHost host = Game("@MAIN\n" + body, runtime: runtime);
        string output = Run(host);
        string lines = string.Concat(host.Engine.ConsoleBuffer.GetAllPlainTextLines().Select(static l => l + "\n"));
        Assert.Equal(lines, output);
        return output;
    }

    [Theory]
    [InlineData("HPR_PRINT_STREAM \"one \"\nHPR_PRINT_STREAM \"two\"\nHPR_PRINT_STREAM_END\nPRINTL next\n", "one two\nnext\n")]
    [InlineData("HPR_PRINT_STREAM \"one\"\nPRINTL next\nHPR_PRINT_STREAM \"two\"\n", "one\nnext\ntwo\n")]
    [InlineData("HPR_PRINT_STREAM \"one\"\nHPR_PRINT_STREAM_END\nHPR_PRINT_STREAM \"two\"\n", "one\ntwo\n")]
    [InlineData("HPR_PRINT_STREAM @\"one%UNICODE(10)%\"\nHPR_PRINT_STREAM \"two\"\n", "one\ntwo\n")]
    [InlineData("HPR_PRINT_STREAM @\"one%UNICODE(10)%%UNICODE(10)%two\"\nHPR_PRINT_STREAM \"!\"\n", "one\n\ntwo!\n")]
    [InlineData("HPR_PRINT_STREAM @\"one%UNICODE(13)%\"\nHPR_PRINT_STREAM @\"%UNICODE(10)%two\"\n", "one\ntwo\n")]
    [InlineData("HPR_PRINT_STREAM UNICODE(10)\nPRINTL next\n", "\nnext\n")]
    [InlineData("HPR_PRINT_STREAM \"\"\nHPR_PRINT_STREAM_END\nPRINTL next\n", "next\n")]
    [InlineData("PRINT Alice: \nHPR_PRINT_STREAM \"one\"\nHPR_PRINT_STREAM \" two\"\nPRINTL next\n", "Alice: one two\nnext\n")]
    [InlineData("HPR_PRINT_STREAM \"one\"\nPRINT Bob: \nHPR_PRINT_STREAM \"two\"\n", "one\nBob: two\n")]
    [InlineData("HPR_PRINT_STREAM \"<b>&amp;'\"\nHPR_PRINT_STREAM \"</font></b>\"\n", "<b>&amp;'</font></b>\n")]
    [InlineData("SKIPDISP 1\nHPR_PRINT_STREAM \"one\"\nHPR_PRINT_STREAM_END\nSKIPDISP 0\nPRINTL next\n", "next\n")]
    [InlineData("HPR_PRINT_STREAM \"one\"\nPRINTFORML {LINECOUNT}\n", "one\n1\n")]
    public void Pieces_GrowOneLine_UntilItEndsOrSomethingElseIsPrinted(string body, string expected) => Assert.Equal(expected, Played(body));

    [Fact]
    public void LineCommands_SeeTheWholeLine()
    {
        const string body = """
            PRINTL first
            HPR_PRINT_STREAM "a "
            HPR_PRINT_STREAM "b"
            LOCALS = %GETDISPLAYLINE(LINECOUNT - 1)%
            LOCAL = LINECOUNT
            HPR_PRINT_STREAM " c"
            LOCALS:1 = %GETDISPLAYLINE(LINECOUNT - 1)%
            LOCAL:1 = LINECOUNT
            CLEARLINE 1
            HPR_PRINT_STREAM "new"
            PRINTFORML /%LOCALS%/%LOCALS:1%/{LOCAL}/{LOCAL:1}/{LINECOUNT}

            """;
        using HyperaGameHost host = Game("@MAIN\n" + body);
        Run(host);
        Assert.Equal(["first", "new", "/a b/a b c/2/2/2"], host.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    private static string Layout(EmueraEngine engine) => string.Join('\n', engine.ConsoleBuffer.PhysicalLines.Select(static line =>
        $"{line.LogicalLineId} {line.IsLogicalLine} {line.PlainText} {line.ContentWidth} {line.LineHeight} "
        + string.Join('|', line.Parts.Select(static p => p with { Button = null }))));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void HoweverATextIsCut_ItIsWrappedAsInOnePiece(int seed)
    {
        var random = new Random(seed);
        string[] words = ["the ", "quick", " \u65E5\u672C\u8A9E\u306E\u6587\u7AE0", "\u3002", "[1] x ", "\uD83D\uDE00", "fi", "ffl", "<&>", "'", "\n", "\uFF76\uFF9E", "e\u0301", "\t", "\u3000"];
        var text = new StringBuilder();
        while (text.Length < 700)
        {
            text.Append(words[random.Next(words.Length)]);
        }

        string all = text.ToString();
        string Shown(IEnumerable<string> pieces, bool bold)
        {
            using HyperaGameHost host = Game("@MAIN\nPRINTL start\n");
            Run(host);
            host.Engine.CurrentFontStyle = bold ? 1 : 0;
            foreach (string piece in pieces)
            {
                host.Engine.PrintStream(piece);
            }

            return Layout(host.Engine);
        }

        IEnumerable<string> Cut()
        {
            for (int at = 0; at < all.Length;)
            {
                int length = Math.Min(all.Length - at, random.Next(1, 9));
                length -= char.IsHighSurrogate(all[at + length - 1]) && at + length < all.Length ? length > 1 ? 1 : -1 : 0;
                yield return all.Substring(at, length);
                at += length;
            }
        }

        foreach (bool bold in new[] { false, true })
        {
            string whole = Shown([all], bold);
            Assert.Contains(" False ", whole, StringComparison.Ordinal);
            Assert.Equal(whole, Shown(Cut(), bold));
        }
    }

    [Fact]
    public void EveryStyle_AndEveryCharacter_ComesOutAsItWentIn()
    {
        using HyperaGameHost host = Game("@MAIN\nPRINTL start\n");
        Run(host);
        EmueraEngine engine = host.Engine;
        var random = new Random(9);
        var expected = new StringBuilder();
        for (int i = 0; i < 400; i++)
        {
            engine.CurrentFontStyle = random.Next(16);
            engine.ConsoleBuffer.CurrentForeColorRgba = random.Next(2) == 0 ? 0xFF0000FF : 0x00FF00FF;
            engine.ConsoleBuffer.SetTextOutline(0xFF0000, random.Next(3));
            engine.ConsoleBuffer.SetTextBackground(0x112233, (byte)(random.Next(2) * 255));
            string piece = new([.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => (char)random.Next(0x21, 0x7F))]);
            engine.PrintStream(piece);
            expected.Append(piece);
        }

        Assert.Equal(expected.ToString(), string.Concat(engine.ConsoleBuffer.PhysicalLines.Skip(1).Select(static l => l.PlainText)));
    }

    [Fact]
    public void AButtonBeforeTheText_KeepsWorking_AndTheTextNeverBecomesOne()
    {
        const string body = """
            PRINT [7] stop 
            LOCAL:1 = 1
            HPR_PRINT_STREAM "say [1] or "
            HPR_PRINT_STREAM "[2] or a long text that goes on until the line has to be wrapped somewhere near the end of the window, and on"
            INPUT
            PRINTFORML got {RESULT}

            """;
        using HyperaGameHost host = Game("@MAIN\n" + body);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(host));
        IReadOnlyList<ConsoleLine> lines = host.Engine.ConsoleBuffer.PhysicalLines;
        Assert.True(lines.Count > 1);
        HtmlButtonContext button = Assert.Single(lines.SelectMany(static l => l.Parts).Select(static p => p.Button).OfType<HtmlButtonContext>().Distinct());
        Assert.Equal((7L, host.Engine.ConsoleBuffer.ButtonGeneration), (button.IntValue, button.GenerationId));
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: button.IntValue));
        host.Engine.Step();
        Assert.EndsWith("got 7", string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines()), StringComparison.Ordinal);
    }

    [Fact]
    public void AStyleChange_InTheMiddle_ColorsOnlyWhatFollows()
    {
        using HyperaGameHost host = Game(
            "@MAIN\nHPR_PRINT_STREAM \"red\"\nSETCOLOR 0x0000FF\nHPR_PRINT_STREAM \"blue\"\nHPR_PRINT_STREAM \"blue\"\nFONTBOLD\nHPR_PRINT_STREAM \"bold\"\n");
        Run(host);
        string html = Assert.Single(host.Engine.ConsoleBuffer.PhysicalLines).RawHtml;
        Assert.Equal(3, html.Split("<font").Length - 1);
        Assert.Contains(">blueblue<", html, StringComparison.Ordinal);
        Assert.EndsWith("bold</font></b>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOutlineOfANameTag_StaysWhenTextFollowsIt_AlsoAfterUndoAndLoading()
    {
        const string script = """
            @MAIN
            INPUT
            HPR_TEXT_OUTLINE 0xFF0000, 2
            HTML_PRINT "<b>Alice</b>: ", 1
            HPR_TEXT_OUTLINE 0, 0
            HPR_PRINT_STREAM "one"
            WAIT
            HPR_PRINT_STREAM " two"
            INPUT

            """;
        static string Outlined(HyperaGameHost host) => string.Join('|', host.Engine.ConsoleBuffer.PhysicalLines
            .SelectMany(static l => l.Parts).Select(static p => p.Text + ":" + p.OutlineWidth));
        using HyperaGameHost host = Game(script);
        Start(host);
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 1));
        host.Engine.Step();
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
        byte[] saved = host.Engine.ExportSaveState();
        void GoOn(HyperaGameHost at)
        {
            at.Engine.SubmitInput(new InputResponse(at.Engine.PendingInputRequest!.GenerationId));
            at.Engine.Step();
        }

        GoOn(host);
        string expected = Outlined(host);
        Assert.Contains("Alice:2", expected, StringComparison.Ordinal);
        Assert.Contains("one two:0", expected, StringComparison.Ordinal);

        using HyperaGameHost other = Game(script);
        Assert.True(other.Engine.ImportSaveState(saved).Succeeded);
        GoOn(other);
        Assert.Equal(expected, Outlined(other));

        Assert.True(other.Engine.TryUndo());
        Assert.DoesNotContain(" two", Outlined(other), StringComparison.Ordinal);
    }

    [Fact]
    public void AnEndlessLine_IsContinuedOnANewOne_SoThatEachPieceStaysCheap()
    {
        using HyperaGameHost host = Game("@MAIN\nPRINTL start\n");
        Run(host);
        for (int i = 0; i < 3000; i++)
        {
            host.Engine.PrintStream("0123456789");
        }

        IReadOnlyList<ConsoleLine> lines = host.Engine.ConsoleBuffer.PhysicalLines;
        Assert.InRange(lines.Count(static l => l.IsLogicalLine), 4, 6);
        Assert.All(lines, static l => Assert.True(l.RawHtml.Length < 9 * 1024));
    }

    [Fact]
    public void AFullLog_DropsItsOldestLines_WhileTheStreamGoesOn()
    {
        using HyperaGameHost host = Game("@MAIN\nPRINTL start\n", runtime: RuntimeOptions.Default with { MaxLog = 50 });
        Run(host);
        for (int i = 0; i < 500; i++)
        {
            host.Engine.PrintStream($"line {i} ");
            host.Engine.PrintStream(i % 3 == 0 ? "end\n" : "more ");
        }

        IReadOnlyList<ConsoleLine> lines = host.Engine.ConsoleBuffer.PhysicalLines;
        Assert.InRange(lines.Count, 10, 120);
        Assert.EndsWith("line 499 more ", string.Concat(lines.Select(static l => l.PlainText)), StringComparison.Ordinal);
    }

    [Fact]
    public void AGameThatStreams_AsksForTheFeature_AndAnotherDoesNot()
    {
        using HyperaGameHost streams = Game("@MAIN\nHPR_PRINT_STREAM \"a\"\n");
        using HyperaGameHost prints = Game("@MAIN\nPRINTL a\n");
        Assert.Contains("print-stream", streams.Engine.Module.RequiredFeatures);
        Assert.DoesNotContain("print-stream", prints.Engine.Module.RequiredFeatures);
    }
}
