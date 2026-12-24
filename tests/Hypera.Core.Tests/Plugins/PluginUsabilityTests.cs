using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;
using Xunit;
using static Hypera.Tests.Plugins.PluginTestDirectory;

namespace Hypera.Tests.Plugins;

/// <summary>What somebody who writes a plugin without knowing the engine gets to read.</summary>
public sealed class PluginUsabilityTests : IDisposable
{
    private static readonly string[] Languages = ["en", "ja", "zh-CN"];

    private readonly PluginTestDirectory _dir = new();
    private readonly LinkerTestKit _kit = new();
    private int _folders;

    public void Dispose()
    {
        _dir.Dispose();
        _kit.Dispose();
    }

    private PluginLoadResult Open(string script, string? manifest = null, string? header = null)
    {
        string root = PluginTestDirectory.Plugin(
            _dir.Root,
            (++_folders).ToString(System.Globalization.CultureInfo.InvariantCulture),
            manifest ?? Manifest("a.b"),
            script);
        if (header is not null)
        {
            File.WriteAllText(Path.Combine(root, "ERB", "main.ERH"), header);
        }

        return PluginPackage.Open(root);
    }

    private static string Text(Diagnostic diagnostic, string language) =>
        diagnostic.FormatMessage(HyperaLocalizer.Default, language);

    [Theory]
    [InlineData("RESULT = MONEYX + ARG", "MONEYX")]
    [InlineData("MONEYX = 5", "MONEYX")]
    [InlineData("MONEYX:1 += 5", "MONEYX")]
    [InlineData("PRINTFORML {MONEYX}", "MONEYX")]
    [InlineData("IF MONEYX > 1\nENDIF", "MONEYX")]
    [InlineData("RESULT = CFLAG:MONEYX:1", "MONEYX")]
    public void UnknownNameInPluginCode_IsAnErrorThatNamesGetVarAndSetVar(string line, string name)
    {
        PluginLoadResult result = Open($"@FADE_MAIN(ARG, ARG:1)\n{line}\n");

        Assert.Null(result.Package);
        Diagnostic error = Assert.Single(result.Problems, p => p.Severity == DiagnosticSeverity.Error);
        Assert.EndsWith("main.ERB", error.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, error.Span.StartLine);
        foreach (string language in Languages)
        {
            string text = Text(error, language);
            Assert.Contains($"GETVAR(\"{name}\")", text, StringComparison.Ordinal);
            Assert.Contains("SETVAR", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GameVariable_CanBeReadAndWrittenTheWayTheMessageSays()
    {
        PluginPackage plugin = _kit.Plugin(
            "a.b",
            "@ADD_MAIN\nSETVAR \"WALLET\", GETVAR(\"WALLET\") + 1\n",
            ["ADD()=ADD_MAIN"]);
        var host = LinkerTestKit.Game(
            "@MAIN\nWALLET = 41\nADD\nPRINTFORML {WALLET}\nPRINTFORML {UNKNOWN_IN_UNUSED}\n@UNUSED\n",
            header: "#DIM WALLET\n#DIM UNKNOWN_IN_UNUSED\n#HPR_INSTR ADD()\n",
            plugins: [plugin]);

        Assert.StartsWith("42\n", LinkerTestKit.Run(host).Replace("\r", ""), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#HPR_INSTR DO()", "Instruction", "instruction", "命令", "指令")]
    [InlineData("#HPR_FUNC ABS(INT a)", "Function", "function", "関数", "函数")]
    [InlineData("#HPR_INSTR NAME()", "Variable", "variable", "変数", "变量")]
    [InlineData("#HPR_INSTR TO()", "Keyword", "word of the language", "予約語", "关键字")]
    public void DeclaringABuiltinName_SaysWhatTheNameAlreadyIs(string declaration, string kind, string en, string ja, string zh)
    {
        PluginLoadResult result = Open(Script, header: declaration + "\n");

        Diagnostic error = Assert.Single(result.Problems, p => p.Code == "ERA1917");
        Assert.EndsWith(kind, error.MessageKey, StringComparison.Ordinal);
        Assert.Contains(en, Text(error, "en"), StringComparison.Ordinal);
        Assert.Contains(ja, Text(error, "ja"), StringComparison.Ordinal);
        Assert.Contains(zh, Text(error, "zh-CN"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("INT v...", "INT... v")]
    [InlineData("STR ...text", "STR... text")]
    [InlineData("int v ...", "INT... v")]
    public void DotsAfterTheName_SuggestTheRightWriting(string written, string meant)
    {
        PluginLoadResult manifest = Open(Script, Manifest("a.b", instructions: $$"""{"name":"FADE","params":["{{written}}"],"handler":"FADE_MAIN"}"""));
        PluginLoadResult header = Open(Script, header: $"#HPR_INSTR OTHER({written})\n");

        foreach (Diagnostic error in new[] { Assert.Single(manifest.Problems, p => p.Code == "HPX1014"), Assert.Single(header.Problems, p => p.Code == "ERA1913") })
        {
            Assert.Contains(meant, error.Message, StringComparison.Ordinal);
            Assert.All(Languages, language => Assert.Contains(meant, Text(error, language), StringComparison.Ordinal));
        }
    }

    [Fact]
    public void NoParameterReason_ShowsTheNameItHasInTheCode()
    {
        foreach (string written in (string[])["", "LONG a", "INT", "INT 1a", "INT a b", "REF... a", "INT... a?", "INT... a, INT b", "FORM a, INT b", "INT a?, INT b"])
        {
            PluginLoadResult header = Open(Script, header: $"#HPR_INSTR OTHER({(written.Length == 0 ? "INT a," : written)})\n");

            Diagnostic error = Assert.Single(header.Problems, p => p.Code == "ERA1913");
            foreach (string text in Languages.Select(l => Text(error, l)).Append(error.Message))
            {
                Assert.All(Enum.GetNames<Hypera.Bytecode.ExtensionParameterError>(), name => Assert.DoesNotContain(name, text, StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void AskingForAMisspeltInstruction_WarnsAtThatPlace()
    {
        PluginLoadResult result = Open(
            Script + "RESULT = HPR_HASINSTR(\"PRINTLL\")\nRESULT = HPR_HASINSTR(\"PRINTL\") + HPR_HASINSTR(\"STRLENS\") + HPR_HASINSTR(\"other\")\nRESULT = HPR_HASINSTR(RESULTS)\n",
            header: "#HPR_INSTR OTHER()\n");

        Diagnostic warning = Assert.Single(result.Problems, p => p.Code == "ERA1937");
        Assert.NotNull(result.Package);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(3, warning.Span.StartLine);
        Assert.All(Languages, language => Assert.Contains("HPR_HASINSTR(\"PRINTLL\")", Text(warning, language), StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyTheManifestAndErbBelongToThePlugin()
    {
        string root = PluginTestDirectory.Plugin(_dir.Root, "p", Manifest("a.b"));
        foreach (string folder in (string[])["include", "ERH", "docs"])
        {
            Directory.CreateDirectory(Path.Combine(root, folder));
            File.WriteAllText(Path.Combine(root, folder, "for-games.ERH"), "#HPR_INSTR FADE(INT color, INT ms?)\n");
        }

        File.WriteAllText(Path.Combine(root, "notes.ERB"), "not a script at all(");

        PluginLoadResult clean = PluginPackage.Open(root);
        Assert.Empty(clean.Problems);
        string hpx = Path.Combine(_dir.Root, "p.hpx");
        Assert.NotNull(PluginPackageWriter.Pack(root, hpx).Package);
        Assert.Equal(clean.Package!.Fingerprint, PluginPackage.Open(hpx).Package!.Fingerprint);

        File.Copy(Path.Combine(root, "include", "for-games.ERH"), Path.Combine(root, "ERB", "for-games.ERH"));

        Diagnostic error = Assert.Single(PluginPackage.Open(root).Problems, p => p.Code == "HPX1130");
        Assert.All(Languages, language => Assert.Contains("include/", Text(error, language), StringComparison.Ordinal));
    }

    [Fact]
    public void PluginThatAnEarlierOneLeavesNothing_IsToldWhoServesAndWhatToDo()
    {
        PluginPackage first = _kit.Plugin("a.first", "@F\nPRINTFORML first\n", ["FADE()=F"]);
        PluginPackage second = _kit.Plugin("b.second", "@F\nPRINTFORML second\n", ["FADE()=F"]);
        var host = LinkerTestKit.Game("@MAIN\nFADE\n", header: "#HPR_INSTR FADE()\n", plugins: [first, second]);

        BindingReport report = PluginLinker.Link(host.Engine.Module, [first, second]).Binding;

        PluginBinding passed = report.Plugins[1];
        Assert.Equal(PluginBindingState.NotNeeded, passed.State);
        Diagnostic note = Assert.Single(passed.Notes);
        Assert.Equal("HPX2010", note.Code);
        foreach (string language in Languages)
        {
            string text = report.ToText(HyperaLocalizer.Default, language);
            Assert.Contains(Text(note, language), text, StringComparison.Ordinal);
            Assert.Contains("'a.first'", Text(note, language), StringComparison.Ordinal);
            Assert.Contains("'b.second'", Text(note, language), StringComparison.Ordinal);
        }

        Assert.StartsWith("first", LinkerTestKit.Run(host), StringComparison.Ordinal);
    }

    [Fact]
    public void GameFunctionWithoutABody_DoesNotExistForAPlugin()
    {
        PluginPackage plugin = _kit.Plugin(
            "a.b",
            """
            @PROBE_MAIN
            TRYCALL SECRET
            PRINTFORML trycall-passed {EXISTFUNCTION("SECRET")} {EXISTFUNCTION("OPEN")}
            TRYCALLFORM SEC%"RET"%
            TRYCCALL SECRET
                PRINTL reached
            CATCH
                PRINTL caught
            ENDCATCH
            CALL OPEN
            @CALL_MAIN
            CALL SECRET
            """,
            ["PROBE()=PROBE_MAIN", "NEEDY()=CALL_MAIN"]);
        var host = LinkerTestKit.Game(
            "@MAIN\n#HPR_EXPORT\nPROBE\nPRINTFORML {EXISTFUNCTION(\"SECRET\")}\nNEEDY\n@SECRET\nPRINTL never\n@OPEN\n#HPR_EXPORT\nPRINTL open\n",
            header: "#HPR_INSTR PROBE()\n#HPR_INSTR NEEDY()\n",
            plugins: [plugin],
            options: Hypera.Configuration.CompilerOptions.Default with { IgnoreUncalledFunction = true });

        Assert.Equal(Hypera.Runtime.EngineStepStatus.Faulted, LinkerTestKit.Start(host));

        Assert.Equal("trycall-passed 0 1\ncaught\nopen\n1\n", LinkerTestKit.Output(host.Engine).Replace("\r", ""));
        Assert.Contains("'@SECRET'", host.Engine.FaultException!.Message, StringComparison.Ordinal);
        Assert.Contains("#HPR_EXPORT", host.Engine.FaultException.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "Integer division by zero.", "(plugin 'a.b' 1.0.0, ERB/main.ERB line 3)")]
    [InlineData("ja", "整数をゼロで割りました。", "(プラグイン 'a.b' 1.0.0、ERB/main.ERB の 3 行目)")]
    [InlineData("zh-CN", "整数除以了零。", "（插件 'a.b' 1.0.0，ERB/main.ERB 第 3 行）")]
    public void FaultInPluginCode_NamesThePluginItsFileAndItsLine(string language, string what, string where)
    {
        PluginPackage plugin = _kit.Plugin("a.b", "@CRASH_MAIN\n#DIM ZERO\nRESULT = 1 / ZERO\n", ["CRASH()=CRASH_MAIN"]);
        var host = LinkerTestKit.Game("@MAIN\nCRASH\n", header: "#HPR_INSTR CRASH()\n", plugins: [plugin]);
        host.Engine.Language = language;

        Assert.Equal(Hypera.Runtime.EngineStepStatus.Faulted, LinkerTestKit.Start(host));

        var fault = Assert.IsType<Hypera.Runtime.PluginFaultException>(host.Engine.FaultException);
        Assert.IsType<DivideByZeroException>(fault.InnerException);
        Assert.StartsWith(what, fault.Message, StringComparison.Ordinal);
        Assert.Contains(where.Replace("ERB/main.ERB", fault.File, StringComparison.Ordinal), fault.Message, StringComparison.Ordinal);
        Assert.EndsWith("main.ERB", fault.File, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, fault.Line);
        Assert.Contains(host.Engine.TraceLog, log => log.Message.Contains(fault.Message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en", "Target function '@NOWHERE' was not found.")]
    [InlineData("ja", "呼び出し先の関数 '@NOWHERE' が見つかりません。")]
    [InlineData("zh-CN", "找不到目标函数 '@NOWHERE'。")]
    public void FaultInGameCode_IsInTheLanguageOfTheEngineAndKeepsItsType(string language, string text)
    {
        var host = LinkerTestKit.Game("@MAIN\n#DIMS NAME = \"NOWHERE\"\nPRINTL before\nCALLFORM %NAME%\n");
        host.Engine.Language = language;

        Assert.Equal(Hypera.Runtime.EngineStepStatus.Faulted, LinkerTestKit.Start(host));

        Assert.IsType<KeyNotFoundException>(host.Engine.FaultException);
        Assert.Equal(text, host.Engine.FaultException!.Message);
        Assert.Equal("before\n", LinkerTestKit.Output(host.Engine).Replace("\r", ""));
    }

    [Theory]
    [InlineData("en", "The game did not open '@SECRET' to plugins.")]
    [InlineData("ja", "#HPR_EXPORT")]
    [InlineData("zh-CN", "#HPR_EXPORT")]
    public void CallOfAGameFunctionThatIsNotOpen_IsToldInEveryLanguage(string language, string text)
    {
        PluginPackage plugin = _kit.Plugin("a.b", "@NEEDY_MAIN\nCALL SECRET\n", ["NEEDY()=NEEDY_MAIN"]);
        var host = LinkerTestKit.Game(
            "@MAIN\n#HPR_EXPORT\nNEEDY\n@SECRET\nPRINTL never\n",
            header: "#HPR_INSTR NEEDY()\n",
            plugins: [plugin],
            options: Hypera.Configuration.CompilerOptions.Default with { IgnoreUncalledFunction = true });
        host.Engine.Language = language;

        Assert.Equal(Hypera.Runtime.EngineStepStatus.Faulted, LinkerTestKit.Start(host));

        string message = host.Engine.FaultException!.Message;
        Assert.Contains(text, message, StringComparison.Ordinal);
        Assert.Contains("@SECRET", message, StringComparison.Ordinal);
        Assert.Contains("'a.b' 1.0.0", message, StringComparison.Ordinal);
        Assert.Equal(language != "en", message.Any(c => c > 0x3000));
    }

    [Fact]
    public void Script_CannotTellTheLanguageOfTheUser()
    {
        var printed = new List<string>();
        foreach (string language in Languages)
        {
            var host = LinkerTestKit.Game(
                "@MAIN\n#DIMS NAME = \"NOWHERE\"\n#DIM CODE\nTRYCCALLFORM %NAME%\nCATCH\nPRINTL caught\nENDCATCH\nCODE = CHKDATA(3)\nPRINTFORML {CODE} %RESULTS%\n");
            var storage = new Hypera.VirtualFs.InMemoryWritableStorage();
            storage.WriteAllBytes(storage.GetSaveSlotVirtualPath(3, host.Engine.Options.UseSaveFolder), "999\n1\nsummary\n__EMUERA_STRAT__\n"u8);
            host.Engine.ConfigureWritableStorage(storage);
            host.Engine.Language = language;

            printed.Add(LinkerTestKit.Run(host).Replace("\r", ""));
        }

        Assert.StartsWith("caught\n4 Save data type mismatch", printed[0], StringComparison.Ordinal);
        Assert.All(printed, text => Assert.Equal(printed[0], text));
    }

    [Fact]
    public void TwoEnginesOnOneThread_EachSpeakTheirOwnLanguage()
    {
        const string script = "@MAIN\n#DIMS NAME = \"NOWHERE\"\nINPUT\nCALLFORM %NAME%\n";
        var english = LinkerTestKit.Game(script).Engine;
        var japanese = LinkerTestKit.Game(script).Engine;
        english.Language = "en";
        japanese.Language = "ja";
        foreach (var engine in new[] { english, japanese })
        {
            engine.PushEntryFrame(engine.Module.Functions.First(f => f.Name == "MAIN"));
            Assert.Equal(Hypera.Runtime.EngineStepStatus.WaitingInput, engine.Step(1000));
        }

        foreach (var engine in new[] { english, japanese })
        {
            engine.SubmitInput(new Hypera.Runtime.InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 0));
            Assert.Equal(Hypera.Runtime.EngineStepStatus.Faulted, engine.Step(1000));
        }

        Assert.Equal("Target function '@NOWHERE' was not found.", english.FaultException!.Message);
        Assert.Equal("呼び出し先の関数 '@NOWHERE' が見つかりません。", japanese.FaultException!.Message);
    }
}
