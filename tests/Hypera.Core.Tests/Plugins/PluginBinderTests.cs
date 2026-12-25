using System.Collections.Immutable;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;
using Xunit;
using static Hypera.Tests.Plugins.BindingTestData;

namespace Hypera.Tests.Plugins;

public sealed class PluginBinderTests
{
    private static readonly string[] Cultures = ["en", "ja", "zh-CN"];

    private readonly HyperaLocalizer _localizer = new();

    [Fact]
    public void TheFirstPluginInThePlayersOrderRunsAnInstruction()
    {
        BindingReport report = PluginBinder.Bind([Used("fade")], [Plugin("a", Offers("FADE")), Plugin("b", Offers("Fade"))]);

        InstructionBinding fade = Assert.Single(report.Instructions);
        Assert.Equal(("a", "H_FADE"), (fade.ProviderId, fade.Handler));
        Assert.Empty(fade.Notes);
        Assert.Equal([PluginBindingState.Linked, PluginBindingState.NotNeeded], report.Plugins.Select(p => p.State));
    }

    [Fact]
    public void WhatTheGameUsesIsDecidedBeforeWhatItOnlyDeclares()
    {
        BindingReport report = PluginBinder.Bind(
            [Declared("X"), Used("Y")],
            [Plugin("a", Offers("X", group: "g"), Offers("Z", group: "g")), Plugin("b", Offers("Y", group: "g"), Offers("Z", group: "g"))]);

        // b takes Z for the used Y first, which leaves a without its group.
        Assert.Equal([null, "b"], report.Instructions.Select(i => i.ProviderId));
        Assert.Equal(["Y", "Z"], report.Plugins[1].Serves.AsEnumerable());
    }

    [Fact]
    public void WhatAJoinedPluginUsesComesBeforeWhatTheGameOnlyDeclares()
    {
        BindingReport report = PluginBinder.Bind(
            [Declared("X", "INT a"), Used("Y")],
            [
                Plugin("a", Offers("Y")).Importing(Used("Z", "STR s")),
                Plugin("b", Offers("Z", "STR s", "g"), Offers("X", "STR s", "g")),
            ]);

        InstructionBinding x = report.Instructions[0];
        Assert.Null(x.ProviderId);
        Check(x.Notes, "HPX2006", "#HPR_INSTR X(INT a)", "#HPR_INSTR X(STR s)", "'b'");
        Assert.Equal(["b"], report.Instructions.Where(i => i.ImporterId == "a").Select(i => i.ProviderId));
    }

    [Theory]
    [InlineData("a", "p", "a", "Y Z", "X")]
    [InlineData("p", null, null, "", "")]
    public void APatch_TakesOneInstructionOutOfAGroupOfItsState(string state, string? x, string? y, string ofBase, string ofPatch)
    {
        BindingCandidate patch = Plugin("p", Offers("X")) with { State = state };
        BindingCandidate whole = Plugin("a", Offers("X", group: "g"), Offers("Y", group: "g"), Offers("Z", group: "g"));

        BindingReport both = PluginBinder.Bind([Used("Y"), Used("X")], [patch, whole]);
        BindingReport lateX = PluginBinder.Bind([Used("Y"), Declared("X")], [patch, whole]);

        Assert.Equal([y, x ?? "p"], both.Instructions.Select(i => i.ProviderId));
        Assert.Equal([ofPatch.Length == 0 ? "X" : ofPatch, ofBase], both.Plugins.Select(p => string.Join(" ", p.Serves)));
        Assert.Equal(["a", state == "a" ? "p" : "a"], lateX.Instructions.Select(i => i.ProviderId));
    }

    [Fact]
    public void APatchThatDoesNotFit_LeavesTheInstructionToItsBase()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("Y"), Used("X", "INT a")],
            [Plugin("p", Offers("X", "STR s")) with { State = "a" }, Plugin("a", Offers("X", "INT a", "g"), Offers("Y", group: "g"))]);

        Assert.Equal(["a", "a"], report.Instructions.Select(i => i.ProviderId));
        Check(report.Instructions[1].Notes, "HPX2002", "'p'");
    }

    [Fact]
    public void NoPluginOffersIt()
    {
        BindingReport report = PluginBinder.Bind([Used("SCREEN_FADE")], [Plugin("a", Offers("OTHER"))]);

        Check(report.Instructions[0].Notes, "HPX2001", "SCREEN_FADE");
    }

    [Fact]
    public void ParametersDoNotFit_ShowsBothDeclarations()
    {
        BindingReport report = PluginBinder.Bind([Used("FADE", "INT color, INT ms?")], [Plugin("a", Offers("FADE", "INT color"))]);

        Check(report.Instructions[0].Notes, "HPX2002", "'a'", "#HPR_INSTR FADE(INT color, INT ms?)", "#HPR_INSTR FADE(INT color)");
        Check(report.Plugins[0].Notes, "HPX2002", "FADE");
        Assert.Equal(PluginBindingState.NotNeeded, report.Plugins[0].State);
    }

    [Fact]
    public void ParametersDoNotFit_NamesThePluginThatWroteTheDeclaration()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("A")],
            [Plugin("first", Offers("A")).Importing(Used("B", "INT n")), Plugin("second", Offers("B", "STR s"))]);

        Check(report.Instructions[1].Notes, "HPX2002", "'first'", "#HPR_INSTR B(INT n)", "#HPR_INSTR B(STR s)");
    }

    [Fact]
    public void GroupBlockedByAnEarlierPlugin_SaysToMoveThisOneBeforeIt()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("FADE"), Used("ALPHA")],
            [Plugin("first", Offers("FADE")), Plugin("second", Offers("FADE", group: "s"), Offers("ALPHA", group: "s"))]);

        Assert.Equal(["first", null], report.Instructions.Select(i => i.ProviderId));
        Check(report.Instructions[1].Notes, "HPX2003", "ALPHA", "FADE", "Move 'second' before 'first'");
        Check(report.Plugins[1].Notes, "HPX2003", "'second'", "'first'");

        // Following the advice works.
        BindingReport moved = PluginBinder.Bind(
            [Used("FADE"), Used("ALPHA")],
            [Plugin("second", Offers("FADE", group: "s"), Offers("ALPHA", group: "s")), Plugin("first", Offers("FADE"))]);
        Assert.Equal(["second", "second"], moved.Instructions.Select(i => i.ProviderId));
    }

    [Fact]
    public void GroupBlockedByALaterPlugin_DoesNotSayToMove()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("X"), Declared("Z")],
            [
                Plugin("first", Offers("Y", group: "a"), Offers("Z", group: "a")),
                Plugin("second", Offers("X", group: "b"), Offers("Y", group: "b")),
            ]);

        Check(report.Instructions[1].Notes, "HPX2004", "'first'", "switch 'second' off");
        Assert.DoesNotContain("Move", report.Instructions[1].Notes[0].FormatMessage(_localizer, "en"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupPassedOverForAnotherInstructionThatDoesNotFit(bool writtenByAPlugin)
    {
        ImmutableArray<Bytecode.ExtensionImport> game = writtenByAPlugin ? [Used("A")] : [Used("FADE"), Declared("ALPHA", "INT n")];
        BindingCandidate second = Plugin("second", Offers("FADE", group: "s"), Offers("ALPHA", group: "s"));
        BindingCandidate[] plugins = writtenByAPlugin
            ? [Plugin("first", Offers("A")).Importing(Used("FADE"), Used("ALPHA", "INT n")), second]
            : [second];

        BindingReport report = PluginBinder.Bind(game, plugins);

        InstructionBinding fade = report.Instructions.Single(i => i.Import.Signature.Name == "FADE");
        Assert.Null(fade.ProviderId);
        Check(fade.Notes, "HPX2005", "'second'", "FADE", "#HPR_INSTR ALPHA(INT n)", "#HPR_INSTR ALPHA()", writtenByAPlugin ? "'first'" : "game");
        Check(report.Plugins[^1].Notes, "HPX2005", "'second'");
    }

    [Fact]
    public void OwnedInstructionThatDoesNotFitOneImporter_OnlyThatOneGoesWithout()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("LOG", "STR s"), Used("A")],
            [Plugin("log", Offers("LOG", "STR s")), Plugin("a", Offers("A")).Importing(Used("LOG", "INT n"))]);

        Assert.Equal(["log", "a", null], report.Instructions.Select(i => i.ProviderId));
        Check(report.Instructions[2].Notes, "HPX2006", "'log'", "'a'", "#HPR_INSTR LOG(INT n)", "#HPR_INSTR LOG(STR s)");
    }

    [Fact]
    public void AnEarlierPluginThatFitsButCameTooLateIsExplained()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("M"), Declared("N")],
            [Plugin("q", Offers("N")), Plugin("r", Offers("M", group: "g"), Offers("N", group: "g"))]);

        Assert.Equal("r", report.Instructions[1].ProviderId);
        Check(report.Instructions[1].Notes, "HPX2007", "'q'", "'r'", "N");
        Assert.Equal(DiagnosticSeverity.Info, report.Instructions[1].Notes[0].Severity);
    }

    [Fact]
    public void WhatGotInTheWayAfterTheDecisionIsNotGivenAsItsReason()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("K"), Used("K2")],
            [
                Plugin("q", Offers("N", group: "g"), Offers("M", group: "g")),
                Plugin("x", Offers("K", group: "g"), Offers("N", group: "g")),
                Plugin("w", Offers("K2")).Importing(Used("N"), Used("M", "INT a")),
            ]);

        // x has N before anything looks at what w writes for M.
        InstructionBinding n = report.Instructions.Single(i => i.ImporterId == "w" && i.Import.Signature.Name == "N");
        Assert.Equal("x", n.ProviderId);
        Check(n.Notes, "HPX2007", "'q'", "'x'");
    }

    [Fact]
    public void APluginWithAnObstacleServesNothingAndSaysWhy()
    {
        var obstacle = new Diagnostic("HPX1133", DiagnosticSeverity.Warning, "Old plugin.", default, null, null, ["FADE"]);

        BindingReport report = PluginBinder.Bind(
            [Used("FADE")], [Plugin("old", Offers("FADE")) with { Obstacle = obstacle }]);

        Assert.Null(report.Instructions[0].ProviderId);
        Check(report.Instructions[0].Notes, "HPX2008", "'old'", "FADE");
        Assert.Equal(PluginBindingState.LeftOut, report.Plugins[0].State);
        Assert.Equal(obstacle, Assert.Single(report.Plugins[0].Notes));
        Assert.Contains("- old: 'FADE' is built into this engine", report.ToText(_localizer, "en"));
    }

    [Fact]
    public void APluginNeverServesItself()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("A")], [Plugin("a", Offers("A"), Offers("B")).Importing(Used("B"))]);

        Assert.Null(report.Instructions[1].ProviderId);
        Check(report.Instructions[1].Notes, "HPX2009", "'a'", "B");
    }

    [Fact]
    public void ToText_ListsInstructionsPluginsAndEachNoteOnce()
    {
        BindingReport report = PluginBinder.Bind(
            [Used("FADE"), Used("ALPHA")],
            [Plugin("first", Offers("FADE")), Plugin("second", Offers("FADE", group: "s"), Offers("ALPHA", group: "s"))]);

        Assert.Equal(
            """
            Instructions
              FADE   first
              ALPHA  (nobody)

            Plugins
              first   used
              second  not needed

            Notes
            - 'second' can only run 'ALPHA' together with 'FADE', but 'first' already runs 'FADE'. Move 'second' before 'first'. If that does not help, switch 'first' off.

            """.ReplaceLineEndings("\n"),
            report.ToText(_localizer, "en"));
    }

    [Fact]
    public void ToText_IsTranslated()
    {
        BindingReport report = PluginBinder.Bind([Used("A")], [Plugin("p", Offers("A")).Importing(Used("B"))]);

        Assert.Contains("B（p 用）", report.ToText(_localizer, "ja"));
        Assert.Contains("（无人承接）", report.ToText(_localizer, "zh-CN"));
        Assert.DoesNotContain("diag.report", report.ToText(_localizer, "ja"));
        Assert.Contains("(none)", PluginBinder.Bind([], []).ToText(_localizer, "en"));
    }

    /// <summary>One note with this code, translated into all three languages with the names filled in.</summary>
    private void Check(ImmutableArray<Diagnostic> notes, string code, params string[] english)
    {
        Diagnostic note = Assert.Single(notes);
        Assert.Equal(code, note.Code);
        foreach (string expected in english)
        {
            Assert.Contains(expected, note.FormatMessage(_localizer, "en"));
        }

        Assert.Equal(note.Message, note.FormatMessage(_localizer, "en"));
        string key = note.MessageKey ?? "diag." + code;
        foreach (string culture in Cultures)
        {
            Assert.True(_localizer.TryGetExactTemplate(key, culture, out _), $"{key} is missing in {culture}");
            string text = note.FormatMessage(_localizer, culture);
            Assert.DoesNotContain("{", text);
            Assert.All(note.Arguments, argument => Assert.Contains(argument, text));
        }
    }
}
