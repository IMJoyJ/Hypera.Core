using Hypera.Rendering;
using Xunit;

namespace Hypera.Tests.Rendering;

/// <summary>Effects on a line that HTML_PRINT builds in several parts never change its markup or its text.</summary>
public sealed class PendingEffectTests
{
    private static readonly FontRegistry Fonts = new();
    private static readonly GlyphMeasurer Measurer = new(Fonts);

    private static VirtualConsoleBuffer Print(IReadOnlyList<(string Html, bool Outline, bool Background)> parts)
    {
        var console = new VirtualConsoleBuffer(new LogicalViewport(320, 200, 16, 16), Measurer);
        foreach ((string html, bool outline, bool background) in parts)
        {
            console.SetTextOutline(0xFF0000, outline ? 2 : 0);
            console.SetTextBackground(0x00FF00, background ? (byte)128 : (byte)0);
            console.HtmlPrint(html, noNewLine: true);
        }

        return console;
    }

    [Theory]
    [InlineData("<button value='4' title='HP<50'>abc", "</button>")]
    [InlineData("a&am", "p;b")]
    [InlineData("<font col", "or='#00ff00'>x</font>")]
    [InlineData("<\u0001 hproutline='#FF0000'>", "text")]
    public void PartsReadBackAsWritten(string first, string second)
    {
        VirtualConsoleBuffer plain = Print([(first, false, false), (second, false, false)]);
        VirtualConsoleBuffer styled = Print([(first, true, true), (second, true, true)]);
        Assert.Equal(first + second, styled.HtmlPopPrintingStr());
        Assert.Equal(first + second, plain.HtmlPopPrintingStr());

        plain = Print([(first, false, false), (second, false, false)]);
        styled = Print([(first, true, true), (second, true, true)]);
        plain.NewLine();
        styled.NewLine();
        Assert.Equal(Describe(plain), Describe(styled));
    }

    [Fact]
    public void EachPartKeepsItsOwnEffects()
    {
        VirtualConsoleBuffer console = Print([("ab", false, false), ("cd", true, false), ("<div width='100px' height='18px'>in</div>", true, false), ("ef", false, false)]);
        console.NewLine();
        ConsoleRenderPart[] parts = [.. console.CaptureScene().VisibleLines[^1].Parts.Where(p => p.Kind == ConsolePartKind.Text)];
        Assert.Equal(["ab", "cd", "ef"], parts.Select(p => p.Text));
        Assert.Equal([0, 2, 0], parts.Select(p => p.OutlineWidth));
        ConsoleRenderPart inner = console.CaptureScene().VisibleLines[^1].Parts
            .Where(p => p.Div is not null).SelectMany(p => p.Div!.Children).SelectMany(l => l.Parts).Single(p => p.Text == "in");
        Assert.Equal(2, inner.OutlineWidth);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnEffectThatEndsInsideACharacter_LeavesItWhole(bool first, bool second)
    {
        VirtualConsoleBuffer console = Print([("x\uD83D", first, false), ("\uDE00y&am", second, false), ("p;z", first, false)]);
        console.NewLine();
        string[] texts = [.. console.CaptureScene().VisibleLines[^1].Parts.Select(p => p.Text!)];

        Assert.Equal("x\uD83D\uDE00y&z", string.Concat(texts));
        Assert.All(texts, text => Assert.False(char.IsHighSurrogate(text[^1]) || char.IsLowSurrogate(text[0])));
    }

    [Fact]
    public void RandomPartsAreUnchangedOnceTheEffectsAreTakenAway()
    {
        string[] pieces =
        [
            "a", "bc ", " ", "漢字", "😀", "&am", "p;", "&lt;", "&", ";", "<", ">", "\u0001", "<\u0001", "'", "=", "<b>", "</b>", "<fo",
            "nt color='#00ff00'>", "</font>", "<button value='1' title='HP<50'>", "</button>", "<div width='90px' height='40px'>", "</div>",
            "<br>", "<!--", "-->", "<p align='right'>", "</p>", "<nobr>", "<shape type='space' param='50'>",
        ];
        var random = new Random(1234);
        for (int run = 0; run < 3000; run++)
        {
            var parts = Enumerable.Range(0, random.Next(1, 6))
                .Select(_ => (Html: string.Concat(Enumerable.Range(0, random.Next(1, 5)).Select(_ => pieces[random.Next(pieces.Length)])),
                    Outline: random.Next(2) == 0, Background: random.Next(2) == 0))
                .ToArray();
            VirtualConsoleBuffer plain = Print([.. parts.Select(p => (p.Html, false, false))]);
            VirtualConsoleBuffer styled = Print([.. parts.Select(p => (p.Html, p.Outline, p.Background))]);
            plain.NewLine();
            styled.NewLine();
            string source = string.Join("|", parts.Select(p => $"{p.Html} ({p.Outline},{p.Background})"));
            Assert.True(Describe(plain) == Describe(styled), $"{source}\n{Describe(plain)}\n{Describe(styled)}");
        }
    }

    // Lines, markup, text, and where every piece of text lies. Neighbours that differ only in their effects are joined.
    private static string Describe(VirtualConsoleBuffer console) =>
        string.Join("\n", console.CaptureScene().VisibleLines.Select(l => $"{l.RawHtml}§{l.PlainText}§{Describe(l.Parts)}"));

    private static string Describe(IReadOnlyList<ConsoleRenderPart> parts)
    {
        var joined = new List<ConsoleRenderPart>();
        foreach (ConsoleRenderPart part in parts)
        {
            ConsoleRenderPart p = part with { OutlineColorRgba = 0, OutlineWidth = 0, BackgroundRgba = 0 };
            if (joined.Count > 0 && joined[^1] is { Kind: ConsolePartKind.Text } last && p.Kind == ConsolePartKind.Text &&
                last with { X = p.X, Width = p.Width, Text = p.Text } == p && p.Div is null && Math.Abs(last.X + last.Width - p.X) < 0.01f)
            {
                joined[^1] = last with { Width = last.Width + p.Width, Text = last.Text + p.Text };
            }
            else
            {
                joined.Add(p);
            }
        }

        return string.Join(",", joined.Select(p =>
            $"{p.Kind}@{p.X:0.#}+{p.Width:0.#}:{p.Text}:{p.ColorRgba:X}" +
            (p.Div is null ? "" : "[" + string.Join("/", p.Div.Children.Select(l => Describe(l.Parts))) + "]")));
    }
}
