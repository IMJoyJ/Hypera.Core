using Hypera.Configuration;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Tests.Persistence;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginStateTests : IDisposable
{
    private const string Two = "#HPR_INSTR GO()\n#HPR_INSTR SHOW()\n";

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private static HyperaGameHost Stored(string script, InMemoryWritableStorage storage, bool binary, params PluginPackage[] plugins)
    {
        HyperaGameHost host = Game(
            script, Two, plugins, runtime: RuntimeOptions.Default with { SystemSaveInBinary = binary, ZipSaveData = false });
        host.Engine.ConfigureWritableStorage(storage);
        return host;
    }

    private static string Reasons(HyperaGameHost host, string id) => string.Join(
        "\n", host.Binding.Plugins.Single(p => p.Id == id).Notes.Select(n => $"{n.Code} {n.FormatMessage(HyperaLocalizer.Default, "en")}"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReplacement_TakesOverWhatThePluginSaved_AndTheOriginalFindsItAgain(bool binary)
    {
        const string script = "@MAIN\nGO\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n@LOAD\nSHOW\nGO\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n";
        PluginPackage original = _kit.Plugin(
            "old.dialog",
            "@GO\nGOLD += 5\nEVER += 7\nONLY_OLD += 9\nSAVETEXT @\"text %TOSTR(GOLD)%\", 3\n@SHOW\nPRINTFORML {GOLD} {EVER} {ONLY_OLD} %LOADTEXT(3)%\n",
            ["GO()=GO", "SHOW()=SHOW"],
            "#DIM SAVEDATA GOLD\n#DIM GLOBAL SAVEDATA EVER\n#DIM SAVEDATA ONLY_OLD\n");
        PluginPackage replacement = _kit.Plugin(
            "new.dialog",
            "@GO\nGOLD += 100\nEVER += 100\n@SHOW\nPRINTFORML {GOLD} {EVER} %LOADTEXT(3)%\n",
            ["GO()=GO", "SHOW()=SHOW"],
            "#DIM SAVEDATA GOLD\n#DIM GLOBAL SAVEDATA EVER\n",
            fields: "\"replaces\":{\"old.dialog\":\"1.0\"}");
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost first = Stored(script, storage, binary, original))
        {
            Run(first);
        }

        string Loaded(PluginPackage plugin)
        {
            using HyperaGameHost host = Stored(script, storage, binary, plugin);
            Assert.True(host.Engine.LoadGlobal());
            Assert.True(host.Engine.LoadFromSlot(1));
            Start(host, "LOAD");
            Assert.Null(host.Engine.FaultException);
            return Output(host.Engine);
        }

        Assert.Equal("5 7 text 5\n", Loaded(replacement));
        Assert.Equal("105 107 9 text 5\n", Loaded(original));
        Assert.Equal("110 114 text 110\n", Loaded(replacement));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConstantOfThePluginAbove_LeavesASharedVariableItsNameInTheFile(bool binary)
    {
        const string script = "@MAIN\nGO\nSAVEDATA 1, \"x\"\n";
        PluginPackage patch = _kit.Plugin(
            "zoe.sub", "@GO\nFOO += 5\nPRINTFORML sub {FOO}\n", ["GO()=GO"], "#DIM SAVEDATA FOO\n", fields: "\"state\":\"alice.base\"");
        PluginPackage owner = _kit.Plugin(
            "alice.base", "@ON_GO\nPRINTFORML base {FOO}\nHPR_CALL_BASE\n", header: "#DIM CONST FOO = 77\n", wraps: ["GO=ON_GO"], fields: "\"after\":[\"zoe.sub\"]");
        var storage = new InMemoryWritableStorage();
        string Played(bool loads, params PluginPackage[] plugins)
        {
            using HyperaGameHost host = Stored(script, storage, binary, plugins);
            Assert.True(!loads || host.Engine.LoadFromSlot(1));
            return Run(host);
        }

        Assert.Equal("sub 5\n", Played(loads: false, patch));
        Assert.Equal("base 77\nsub 10\n", Played(loads: true, owner, patch));
        Assert.Equal("sub 15\n", Played(loads: true, patch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUpdateThatMovesToAnotherState_LeavesTheOldValuesInTheFile(bool binary)
    {
        const string script = "@MAIN\nGO\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n@LOAD\nSHOW\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n";
        PluginPackage Version(string version, string? fields) => _kit.Plugin(
            "a.one", "@GO\nGOLD += 5\nEVER += 7\n@SHOW\nPRINTFORML {GOLD} {EVER}\n", ["GO()=GO", "SHOW()=SHOW"],
            "#DIM SAVEDATA GOLD\n#DIM GLOBAL SAVEDATA EVER\n", version: version, fields: fields);
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost first = Stored(script, storage, binary, Version("1.0.0", null)))
        {
            Run(first);
        }

        string Loaded(PluginPackage plugin)
        {
            using HyperaGameHost host = Stored(script, storage, binary, plugin);
            Assert.True(host.Engine.LoadGlobal());
            Assert.True(host.Engine.LoadFromSlot(1));
            Start(host, "LOAD");
            return Output(host.Engine);
        }

        Assert.Equal("0 0\n", Loaded(Version("1.1.0", "\"state\":\"z.data\"")));
        Assert.Equal("5 7\n", Loaded(Version("1.0.0", null)));
    }

    [Fact]
    public void AReplacementOfAPluginWithAnotherState_IsToldWhereTheDataIs()
    {
        PluginPackage Third(string? state) => _kit.Plugin(
            "c.three", "@GO\nPRINTL three\n", ["GO()=GO"], fields: "\"replaces\":{\"b.two\":\"1.0\"}" + (state is null ? "" : $",\"state\":\"{state}\""));
        PluginPackage second = _kit.Plugin("b.two", "@GO\nPRINTL two\n", ["GO()=GO"], fields: "\"replaces\":{\"a.one\":\"1.0\"}");
        string Notes(PluginPackage third) => string.Join("\n", PluginSelection.Resolve(
            [new(third, false), new(second, false)], new PluginSettings([new("c.three", true), new("b.two", false)]))
            .Notes.Select(n => $"{n.Code} {n.FormatMessage(HyperaLocalizer.Default, "en")}"));

        Assert.Equal(
            "HPX1210 'c.three' replaces 'b.two', which keeps its data under 'a.one'. To go on with that data, 'c.three' needs \"state\": \"a.one\" in plugin.json.",
            Notes(Third(null)));
        Assert.Equal("", Notes(Third("a.one")));
        Assert.Equal("", Notes(Third("c.three")));
    }

    [Fact]
    public void AReplacementThatDeclaresAnotherKind_StartsAnew_AndKeepsTheRest()
    {
        const string script = "@MAIN\nGO\nSAVEDATA 1, \"x\"\n@LOAD\nSHOW\n";
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost first = Stored(script, storage, false, _kit.Plugin(
            "old.dialog", "@GO\nGOLD = 5\nLIST:2 = 6\nSAME = 7\n", ["GO()=GO"], "#DIM SAVEDATA GOLD\n#DIM SAVEDATA LIST, 4\n#DIM SAVEDATA SAME\n")))
        {
            Run(first);
        }

        using HyperaGameHost host = Stored(script, storage, false, _kit.Plugin(
            "new.dialog",
            "@SHOW\nPRINTFORML %GOLD% {LIST:0:0} {SAME}\n",
            ["SHOW()=SHOW"],
            "#DIMS SAVEDATA GOLD = \"none\"\n#DIM SAVEDATA LIST, 2, 2\n#DIM SAVEDATA SAME\n",
            fields: "\"replaces\":{\"old.dialog\":\"1.0\"}"));
        Assert.True(host.Engine.LoadFromSlot(1));
        Start(host, "LOAD");

        Assert.Null(host.Engine.FaultException);
        Assert.Equal("none 0 7\n", Output(host.Engine));
        Assert.Equal(
            ["'old.dialog!GOLD'", "'old.dialog!LIST'"],
            host.Engine.TraceLog.Where(d => d.Message.Contains("keeps its declared values", StringComparison.Ordinal)).Select(d => d.Message.Split(' ')[0]).Order());
    }

    [Theory]
    [InlineData("base first")]
    [InlineData("patch first")]
    public void APatch_WorksOnTheVariablesOfItsBase(string order)
    {
        PluginPackage lower = _kit.Plugin(
            "a.base",
            "@GO\nGOLD += 1\n@SHOW\n#DIM TALLY = 3\nPRINTFORML base {GOLD} {LIST:2} %WORD% {TALLY} {LOCAL} {CAP}\nLOCAL = 8\n",
            ["GO()=GO", "SHOW()=SHOW"],
            "#DIM GOLD = 10\n#DIM LIST, 3 = 1, 2, 3\n#DIMS WORD = \"hers\"\n#DIM CONST CAP = 50\n");
        PluginPackage patch = _kit.Plugin(
            "b.patch",
            "@GO\n#DIM TALLY = 4\nGOLD += 100\nLIST:2 *= 2\nWORD = theirs\nPRINTFORML patch {GOLD} {TALLY} {LOCAL} {CAP}\nLOCAL = 9\n",
            ["GO()=GO"],
            "#DIM GOLD\n#DIM LIST, 3\n#DIMS WORD\n#DIM CONST CAP = 60\n",
            fields: "\"state\":\"a.base\"");

        using HyperaGameHost host = Game(
            "@MAIN\nSHOW\nGO\nSHOW\nGO\n", Two, order == "base first" ? [lower, patch] : [patch, lower]);

        Assert.Equal("base 10 3 hers 3 0 50\npatch 110 4 0 60\nbase 110 6 theirs 3 8 50\npatch 210 4 9 60\n", Run(host));
        CrossStateAccess access = Assert.Single(host.Binding.CrossStateAccess);
        Assert.Equal(("b.patch", "a.base", "GOLD LIST WORD"), (access.PluginId, access.State, string.Join(" ", access.Variables)));
        Assert.Contains("Shared data\n  b.patch  a.base: GOLD, LIST, WORD\n", host.Binding.ToText(HyperaLocalizer.Default, "en"), StringComparison.Ordinal);
        Assert.True(Assert.Single(host.Binding.Conflicts).IsDeclared);
        Assert.Equal("", Reasons(host, "b.patch"));
    }

    [Theory]
    [InlineData("#DIMS GOLD", "#DIMS GOLD, 1", "#DIM SAVEDATA GOLD, 1")]
    [InlineData("#DIM SAVEDATA GOLD, 2", "#DIM SAVEDATA GOLD, 2", "#DIM SAVEDATA GOLD, 1")]
    [InlineData("#DIM GOLD", "#DIM GOLD, 1", "#DIM SAVEDATA GOLD, 1")]
    [InlineData("#DIM GLOBAL SAVEDATA GOLD", "#DIM GLOBAL SAVEDATA GOLD, 1", "#DIM SAVEDATA GOLD, 1")]
    [InlineData("#DIM CAP", "#DIM CAP, 1", "#DIM CONST CAP, 1")]
    public void APatchThatDeclaresAVariableDifferently_IsLeftOut(string declaration, string shown, string expected)
    {
        PluginPackage lower = _kit.Plugin(
            "a.base", "@GO\nPRINTFORML base {GOLD}\n", ["GO()=GO"], "#DIM SAVEDATA GOLD = 10\n#DIM CONST CAP = 50\n");
        PluginPackage patch = _kit.Plugin("b.patch", "@GO\nPRINTL patch\n", ["GO()=GO"], declaration + "\n", fields: "\"state\":\"a.base\"");

        using HyperaGameHost host = Game("@MAIN\nGO\n", Two, [patch, lower]);

        Assert.Equal("base 10\n", Run(host));
        Assert.Equal(
            $"HPX2115 'b.patch' cannot be used, because it declares '{shown}' and 'a.base' declares '{expected}'. Both keep their data as 'a.base'.",
            Reasons(host, "b.patch"));
        Assert.Empty(host.Binding.CrossStateAccess);
    }

    [Fact]
    public void AStateThatItsPluginDoesNotUse_IsRefused()
    {
        PluginPackage[] plugins =
        [
            _kit.Plugin("c.patch", "@SHOW\nPRINTL c\n", ["SHOW()=SHOW"], fields: "\"state\":\"b.second\""),
            _kit.Plugin("b.second", "@GO\nPRINTL b\n", ["GO()=GO"], fields: "\"replaces\":{\"a.first\":\"1.0\"}"),
        ];

        using HyperaGameHost host = Game("@MAIN\nGO\n", Two, plugins);

        Assert.Equal("b\n", Run(host));
        Assert.Equal(
            "HPX2116 'c.patch' cannot be used, because it keeps its data as 'b.second', but 'b.second' keeps its own data as 'a.first'.",
            Reasons(host, "c.patch"));
    }

    [Theory]
    [InlineData("\"state\":\"a.base\"", "HPX2117")]
    [InlineData("\"state\":\"a.base\",\"after\":[\"b.patch\"]", "")]
    public void TwoPatchesThatShareAVariableByAccident_AreNamed(string fields, string code)
    {
        PluginPackage[] plugins =
        [
            _kit.Plugin("c.patch", "@SHOW\nTALLY = 1\n", ["SHOW()=SHOW"], "#DIM TALLY\n#DIM GOLD\n", fields: fields),
            _kit.Plugin("b.patch", "@GO\nTALLY = 2\n", ["GO()=GO"], "#DIM TALLY\n#DIM GOLD\n", fields: "\"state\":\"a.base\""),
            _kit.Plugin("a.base", "@GO\nGOLD = 1\n", ["GO()=GO", "OTHER()=GO"], "#DIM GOLD\n"),
        ];

        using HyperaGameHost host = Game("@MAIN\nGO\nSHOW\nOTHER\n", Two + "#HPR_INSTR OTHER()\n", plugins);

        Run(host);
        Assert.Equal(
            code.Length == 0 ? "" : code + " 'c.patch' and 'b.patch' share the variable 'TALLY', which 'a.base' does not declare."
                + " If they do not mean the same, one of them has to rename it.",
            Reasons(host, "c.patch"));
        Assert.Equal("", Reasons(host, "b.patch"));
    }

    private const string Objects = """
        @MAKE(ME)
        #DIM ME
        LOCAL = GCREATE(1, 2 + ME, 2) + GCLEAR(1, 0xFF000000 + ME) + SPRITECREATE("icon", 1) + MAP_CREATE("cache")
        LOCAL = MAP_SET("cache", "who", TOSTR(ME)) + XML_DOCUMENT(0, @"<a>%TOSTR(ME)%</a>") + DT_CREATE("t")
        @LOOK
        PRINTFORML {GCREATED(1)} {GWIDTH(1)} {SPRITECREATED("icon")} [%MAP_GET("cache", "who")%] [%XML_TOSTR(0)%] {DT_EXIST("t")}
        @DROP
        LOCAL = GDISPOSE(1) + SPRITEDISPOSE("icon") + MAP_RELEASE("cache") + XML_RELEASE(0) + DT_RELEASE("t")

        """;

    private const string Seen = "1 5 1 [3] [<a>3</a>] 1\n";
    private const string Nothing = "0 0 0 [] [] 0\n";

    [Fact]
    public void PluginsOfOneState_HaveTheSameObjects_AndOthersDoNot()
    {
        PluginPackage lower = _kit.Plugin("a.base", "@GO\nCALL MAKE, 3\n@SHOW\nCALL LOOK\n" + Objects, ["GO()=GO", "SHOW()=SHOW"]);
        PluginPackage patch = _kit.Plugin(
            "b.patch", "@SHOW\nCALL LOOK\nHPR_CALL_BASE\nCALL DROP\nHPR_CALL_BASE\nCALL MAKE, 3\nHPR_CALL_BASE\n" + Objects,
            fields: "\"state\":\"a.base\"", wraps: ["SHOW=SHOW"]);
        PluginPackage other = _kit.Plugin("c.other", "@LOOKING\nCALL LOOK\n" + Objects, ["PEEK()=LOOKING"]);

        using HyperaGameHost host = Game(
            "@MAIN\nGO\nSHOW\nPEEK\nCALL LOOK\n" + Objects, Two + "#HPR_INSTR PEEK()\n", [patch, lower, other]);

        Assert.Equal(Seen + Seen + Nothing + Seen + Nothing + Nothing, Run(host));
    }

    [Theory]
    [InlineData("a.first", "b.second")]
    [InlineData("b.second", "a.first")]
    [InlineData("b.second", "b.second")]
    [InlineData("a.first", "c.other")]
    public void ASaveState_BelongsToTheState(string made, string loaded)
    {
        PluginPackage Of(string id) => _kit.Plugin(
            id, "@GO\nGOLD = 6\nCALL MAKE, 3\n@SHOW\nPRINTFORM {GOLD} \nCALL LOOK\n" + Objects, ["GO()=GO", "SHOW()=SHOW"], "#DIM GOLD\n",
            fields: id == "b.second" ? "\"replaces\":{\"a.first\":\"1.0\"}" : null);

        PluginPackage[] First(string id) => id == "c.other" ? [Of(id)] : [Of("z.first"), Of(id)];

        const string script = "@MAIN\nGO\nINPUT\nSHOW\n";
        const string Header = Two;
        using HyperaGameHost first = Game(script, Header, [.. First(made).Reverse()]);
        Start(first);
        byte[] saved = first.Engine.ExportSaveState();

        using HyperaGameHost second = Game(script, Header, [.. First(loaded).Reverse()]);
        SaveStateRestoreResult result = second.Engine.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);
        second.Engine.SubmitInput(new InputResponse(second.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
        second.Engine.Step(100_000);

        Assert.Null(second.Engine.FaultException);
        Assert.EndsWith(loaded == "c.other" ? "0 " + Nothing : "6 " + Seen, Output(second.Engine));
    }

    [Fact]
    public void APatch_LoadsWhatItsBaseWroteToAFile_ButNotTheFunctionsOwnVariables()
    {
        PluginPackage lower = _kit.Plugin(
            "a.base", "@GO\nGOLD = 6\nSILVER = 7\nSAVEVAR \"v\", \"x\", GOLD, SILVER\nGOLD = 0\nSILVER = 0\n@SHOW\nPRINTFORML {GOLD} {SILVER}\n",
            ["GO()=GO", "SHOW()=SHOW"], "#DIM GOLD\n#DIM SILVER\n");
        PluginPackage patch = _kit.Plugin(
            "b.patch", "@SHOW\nLOADVAR \"v\"\nPRINTFORML {RESULT} {GOLD}\nHPR_CALL_BASE\n", header: "#DIM GOLD\n",
            fields: "\"state\":\"a.base\"", wraps: ["SHOW=SHOW"]);

        using HyperaGameHost host = Game("@MAIN\nGO\nSHOW\n", Two, [patch, lower]);

        Assert.Equal("1 6\n6 7\n", Run(host));
    }

    [Fact]
    public void AMessage_NamesAVariableAsTheScriptDoes()
    {
        PluginPackage replacement = _kit.Plugin(
            "b.second", "@GO\nLIST:LOCAL = 1\nLIST:(LOCAL + 7) = 1\n", ["GO()=GO"], "#DIM LIST, 3\n", fields: "\"replaces\":{\"a.first\":\"1.0\"}");
        using HyperaGameHost host = Game("@MAIN\nGO\n", Two, [replacement]);
        host.Engine.Language = "en";

        Start(host);

        PluginFaultException fault = Assert.IsType<PluginFaultException>(host.Engine.FaultException);
        Assert.Equal("b.second", fault.PluginId);
        Assert.Contains("LIST", fault.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("a.first", fault.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("!", fault.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheState_IsPartOfTheFingerprint_WhenItIsNotTheId()
    {
        string Fingerprint(string? fields) => _kit.Plugin("a.one", "@GO\n", ["GO()=GO"], fields: fields).Fingerprint;

        Assert.Equal(Fingerprint(null), Fingerprint("\"state\":\"a.one\""));
        Assert.NotEqual(Fingerprint(null), Fingerprint("\"state\":\"a.two\""));
        Assert.Equal(Fingerprint("\"state\":\"a.two\""), Fingerprint("\"replaces\":{\"a.two\":\"1.0\"}"));
    }
}
