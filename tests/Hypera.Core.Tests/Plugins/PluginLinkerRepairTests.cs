using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Localization;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

/// <summary>Plugins with unusual code, and plugin code that has to behave like the same code of a game.</summary>
public sealed class PluginLinkerRepairTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Go = "#HPR_INSTR GO()\n";

    private static readonly string[] Handler = ["GO()=A"];

    private static string Play(string game, params PluginPackage[] plugins)
    {
        using HyperaGameHost host = Game(game, Go, plugins);
        Assert.Empty(host.Binding.Plugins.SelectMany(static p => p.Notes).Select(static n => n.Code + ": " + n.FormatMessage(HyperaLocalizer.Default, "en")));
        return Run(host);
    }

    private static BytecodeModule With(
        BytecodeModule module,
        ImmutableArray<FunctionDescriptor>? functions = null,
        ImmutableArray<VariableSlotDescriptor>? variables = null) => new()
        {
            Header = module.Header,
            ModuleFlags = module.ModuleFlags,
            CompilerOptions = module.CompilerOptions,
            ReplaceConfig = module.ReplaceConfig,
            Instructions = module.Instructions,
            DenseIntJumpTables = module.DenseIntJumpTables,
            SparseIntJumpTables = module.SparseIntJumpTables,
            StringJumpTables = module.StringJumpTables,
            IntConstants = module.IntConstants,
            StringConstants = module.StringConstants,
            Functions = functions ?? module.Functions,
            EventGroups = module.EventGroups,
            StaticVariables = variables ?? module.StaticVariables,
            DefinedMacros = module.DefinedMacros,
            DefinedMacroBodies = module.DefinedMacroBodies,
            ExtensionImports = module.ExtensionImports,
            RequiredFeatures = module.RequiredFeatures,
            SourceMap = module.SourceMap,
            DefaultFunctionStaticSizes = module.DefaultFunctionStaticSizes,
        };

    [Fact]
    public void FunctionsOfOneName_TheFirstOneIsCalled_AsInAGame()
    {
        const string script = "@A\nCALL HELP\n@HELP\n#DIM I\nI = 1\nPRINTFORML first {I}\n@HELP\n#DIM I\nPRINTFORML second {I}\n";

        Assert.Equal("first 1\n", Play("@MAIN\nCALL A\n" + script));
        Assert.Equal("first 1\n", Play("@MAIN\nGO\n", _kit.Plugin("alice.a", script, Handler)));
    }

    [Fact]
    public void NamesThatDifferOnlyInCase_StayApart_WhenThePluginTellsThemApart()
    {
        PluginPackage cased = Compiled(
            "alice.a",
            CompilerOptions.Default with { IgnoreCase = false },
            """
            @A
            VV = 1
            CALL ABC
            CALL abc
            PRINTFORML {VV}
            @ABC
            #DIM I
            I = 3
            LOCAL = 4
            PRINTFORML ABC {I} {LOCAL} {GETVAR("LOCAL@ABC")}
            @abc
            #DIM I
            SETVAR "LOCAL@abc", 6
            PRINTFORML abc {I} {GETVAR("I")} {GETVAR("LOCAL@abc")} {GETVAR("LOCAL@ABC")}
            """,
            Handler,
            "#DIM VV\n");

        Assert.Equal("ABC 3 4 4\nabc 0 0 6 4\n1\n", Play("@MAIN\nGO\n", cased));
    }

    [Fact]
    public void EventFunctionsOfOneName_FormAGroup_AndSurviveASaveState()
    {
        const string events = """
            @A
            CALL EVENTTURNEND
            CALLFORM EVENT%"TURNEND"%
            PRINTFORML {EXISTFUNCTION("EVENTTURNEND") != 0}
            @EVENTTURNEND
            #DIM I
            I += 1
            LOCAL += 10
            PRINTFORML one {I} {GETVAR("I")} {GETVAR("LOCAL@EVENTTURNEND")}
            @EVENTTURNEND
            #DIM I
            I += 100
            INPUT
            PRINTFORML two {I} {GETVAR("I")}
            """;
        PluginPackage alice = Compiled("alice.a", CompilerOptions.Default with { CompatiCallEvent = true }, events, Handler);
        using HyperaGameHost host = Game("@MAIN\nGO\nPRINTL end\n@EVENTTURNEND\nPRINTL of the game\n", Go, [alice]);

        Assert.Equal(EngineStepStatus.WaitingInput, Start(host));
        byte[] state = host.Engine.ExportSaveState();
        using HyperaGameHost other = Game("@MAIN\nGO\nPRINTL end\n@EVENTTURNEND\nPRINTL of the game\n", Go, [alice]);
        var imported = other.Engine.ImportSaveState(state);
        Assert.True(imported.Succeeded, imported.ErrorMessage);

        foreach (EmueraEngine engine in new[] { host.Engine, other.Engine })
        {
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 0));
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Step(1_000_000));
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 0));
            Assert.Equal(EngineStepStatus.Completed, engine.Step(1_000_000));
            string lines = string.Join("\n", Output(engine).Split('\n').Where(static l => l != "0"));
            Assert.EndsWith("two 100 100\none 2 2 20\ntwo 200 200\n1\nend\n", lines);
        }
    }

    [Fact]
    public void AnUnexpectedFault_LeavesOutThatPluginAlone()
    {
        BytecodeModule good = Module(CompilerOptions.Default, "@A(ARG)\nPRINTL bad\n");
        FunctionDescriptor function = good.Functions[0];
        BytecodeModule broken = With(good, functions: good.Functions.SetItem(0, function with
        {
            Parameters = [function.Parameters[0] with { RegisterOrSlotIndex = 987_654 }],
        }));
        PluginPackage checkedOnce = _kit.Plugin("alice.a", "@A\n", Handler);
        PluginPackage bad = new(checkedOnce.Location, checkedOnce.Manifest, broken, [], [], []);
        PluginPackage fine = _kit.Plugin("bob.b", "@A\nPRINTL bob\n", Handler);
        using HyperaGameHost host = Game("@MAIN\nGO\n", Go, [bad, fine]);

        Assert.Equal("bob\n", Run(host));
        PluginBinding left = host.Binding.Plugins[0];
        Assert.Equal(PluginBindingState.LeftOut, left.State);
        Assert.Equal("HPX2199", Assert.Single(left.Notes).Code);
        Assert.Contains("alice.a", left.Notes[0].FormatMessage(HyperaLocalizer.Default, "zh-CN"));
    }

    [Fact]
    public void APluginThatNoGameCouldLink_IsRefusedWhenItIsOpened()
    {
        BytecodeModule good = Module(CompilerOptions.Default, "@A(ARG)\nFLAG:1 = 2\n");
        BytecodeModule unknown = With(good, variables: [.. good.StaticVariables.Select(v => v.Name == "FLAG" ? v with { Name = "NOSUCH" } : v)]);
        FunctionDescriptor function = good.Functions[0];
        BytecodeModule broken = With(good, functions: good.Functions.SetItem(0, function with
        {
            Parameters = [function.Parameters[0] with { RegisterOrSlotIndex = 987_654 }],
        }));
        byte[] manifest = _kit.Plugin("alice.a", "@A\n", Handler).ManifestBytes;

        foreach ((BytecodeModule module, string code) in new[] { (unknown, "HPX2105"), (broken, "HPX2199") })
        {
            using var hpx = new MemoryStream(Hpx(manifest, BytecodeSerializer.Serialize(module)));
            PluginLoadResult opened = PluginPackage.Open(hpx, "alice.hpx");

            Assert.Null(opened.Package);
            Assert.Equal(code, Assert.Single(opened.Problems, static p => p.Severity == DiagnosticSeverity.Error).Code);
        }
    }

    [Fact]
    public void VariablesThatDifferOnlyInCase_AreLinked()
    {
        BytecodeModule module = Module(CompilerOptions.Default with { IgnoreCase = false }, "@A\nALPHA = 1\nBETA = 2\nPRINTFORML {ALPHA} {BETA}\n", "#DIM ALPHA\n#DIM BETA\n");
        BytecodeModule twins = With(module, variables: [.. module.StaticVariables.Select(v => v.Name == "BETA" ? v with { Name = "alpha" } : v)]);

        Assert.Equal("1 2\n", Play("@MAIN\nGO\n", Packed("alice.a", twins, Handler)));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void Catch_IsReached_WhenTheNameOrAnArgumentCallsAFunction(BytecodeOptimizationProfile profile)
    {
        const string body = """
            TRYCCALL NOT_THERE(TWICE(2))
            CATCH
                PRINTL call
            ENDCATCH
            TRYCJUMP NOT_THERE(TWICE(2))
            CATCH
                PRINTL jump
            ENDCATCH
            TRYCCALLFORM NOT_%NAME()%(TWICE(2))
            CATCH
                PRINTL callform
            ENDCATCH
            TRYCCALLFORM NOT_%NAME()%
            CATCH
                PRINTL name alone
            ENDCATCH
            TRYCALLLIST
                FUNC NOT_%NAME()%(TWICE(2))
                FUNC SHOW(TWICE(3))
            ENDFUNC
            RESULT = 7
            TRYCALLF NOT_THERE(TWICE(2))
            PRINTFORML {RESULT}
            TRYCCALL SHOW(TWICE(4))
                PRINTL found
            CATCH
                PRINTL not reached
            ENDCATCH
            """;
        const string functions = "\n@SHOW(ARG)\nPRINTFORML show {ARG}\n@TWICE(ARG)\n#FUNCTION\nRETURNF ARG * 2\n@NAME\n#FUNCTIONS\nRETURNF \"THERE\"\n";
        const string expected = "call\njump\ncallform\nname alone\nshow 6\n7\nshow 8\nfound\n";
        CompilerOptions options = CompilerOptions.Default with { OptimizationProfile = profile, IgnoreUncalledFunction = false };

        using HyperaGameHost game = Game("@MAIN\n" + body + functions, options: options);
        Assert.Equal(expected, Run(game));
        using HyperaGameHost plugin = Game(
            "@MAIN\nGO\n", Go, [Compiled("alice.a", options, "@A\n" + body + functions, Handler)], options);
        Assert.Equal(expected, Run(plugin));
    }

    [Fact]
    public void RunTimeText_UsesThePluginsSizesOfLocalAndArg()
    {
        const string script = """
            @A
            SETVAR "LOCAL:50", 1
            SETVAR "ARG:900", 2
            SETVAR "LOCALS:50", "s"
            SETVAR "ARGS:50", "t"
            PRINTFORML {GETVAR("LOCAL:50")} {GETVAR("ARG:900")} %GETVARS("LOCALS:50")%%GETVARS("ARGS:50")%
            """;
        var vfs = new Compiler.CompilerMemoryVfs();
        vfs.AddFile("CSV/VariableSize.CSV", "LOCAL,20\nARG,20\nLOCALS,20\nARGS,20\n");
        vfs.AddFile("ERH/HEADER.ERH", Go);
        vfs.AddFile("ERB/MAIN.ERB", "@MAIN\nGO\n");
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            Plugins = [_kit.Plugin("alice.a", script, Handler)],
        });

        Assert.Equal("1 2 st\n", Run(host));
    }

    [Fact]
    public void ExistVar_DoesNotSeeWhatTheCallerCannotName()
    {
        const string game = """
            @MAIN
            PRINTFORML {EXISTVAR("LOCAL@alice.a!A")}{EXISTVAR("ARG@alice.a!A")}{EXISTVAR("alice.a!VV")}{EXISTVAR("LOCAL@MAIN")}
            GO
            """;
        PluginPackage alice = _kit.Plugin("alice.a", "@A\nPRINTFORML {EXISTVAR(\"LOCAL@A\")}{EXISTVAR(\"VV\")}\n", Handler, "#DIM VV\n");

        Assert.Equal("0001\n11\n", Play(game, alice));
    }

    [Fact]
    public void LoadVar_ChangesOnlyWhatTheLoadingCodeCanName()
    {
        const string game = """
            @MAIN
            GV = 1
            SAVEVAR "game", "d", GV
            GV = 2
            GO
            LOADVAR "alice"
            GO
            """;
        const string plugin = """
            @A
            IF MINE == 0
                MINE = 3
                SAVEVAR "alice", "d", MINE
                MINE = 4
                LOADVAR "game"
                PRINTFORML game variable {GETVAR("GV")}
            ELSE
                PRINTFORML own {MINE}
            ENDIF
            """;
        using HyperaGameHost host = Game(game, Go + "#DIM GV\n", [_kit.Plugin("alice.a", plugin, Handler, "#DIM MINE\n")]);

        // The plugin may load a variable of the game, which it can name. The game cannot name the plugin's.
        Assert.Equal("game variable 1\nown 4\n", Run(host));
    }

    [Fact]
    public void KeyNames_OfAGameVariable_DoNotApplyToAPluginsVariableOfThatName()
    {
        var vfs = new Compiler.CompilerMemoryVfs();
        vfs.AddFile("ERB/ONE.ERD", "3,alpha\n");
        vfs.AddFile("ERH/HEADER.ERH", Go + "#DIM ONE, 9\n");
        vfs.AddFile("ERB/MAIN.ERB", "@MAIN\nONE:alpha = 33\nPRINTFORML {GETVAR(\"ONE:alpha\")}\nGO\n");
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            Plugins = [_kit.Plugin("alice.a", "@A\nONE:3 = 7\nPRINTFORML {GETNUM(ONE, \"alpha\")}\nPRINTFORML %STRFORM(\"{ONE:alpha}\")%\n", Handler, "#DIM ONE, 9\n")],
        });

        // The game's key is an unknown name there, as it is in the plugin's own source.
        Assert.Contains("alpha", Assert.ThrowsAny<Exception>(() => Run(host)).Message);
        Assert.Equal("33\n-1\n", Output(host.Engine));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rand0_FollowsTheOptionsOfThePlugin(bool compati)
    {
        PluginPackage alice = Compiled(
            "alice.a",
            CompilerOptions.Default with { CompatiRAND = compati },
            "@A\n#DIM I\nI = 0\nPRINTFORML {GETVAR(\"RAND:0\") < 32768}\n",
            Handler);
        using HyperaGameHost host = Game(
            "@MAIN\nGO\n", Go, [alice], CompilerOptions.Default with { CompatiRAND = !compati, IgnoreUncalledFunction = false });

        if (compati)
        {
            Assert.Equal("1\n", Run(host));
        }
        else
        {
            Assert.ThrowsAny<Exception>(() => Run(host));
        }
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void ArgCount_DoesNotCountDefaults_InAnyProfile(BytecodeOptimizationProfile profile)
    {
        const string game = """
            @MAIN
            CALL SHOW
            PRINTFORML {F()}{F(1)}{F(, 2)}{F(1, )}
            @SHOW(ARG, ARG:1 = 4)
            PRINTFORML {HPR_ARGCOUNT()}
            @F(ARG, ARG:1 = 4)
            #FUNCTION
            RETURNF HPR_ARGCOUNT()
            """;
        using HyperaGameHost host = Game(
            game, options: CompilerOptions.Default with { OptimizationProfile = profile, IgnoreUncalledFunction = false });

        Assert.Equal("0\n0121\n", Run(host));
    }

    [Fact]
    public void ArgCount_ThroughAMacroOrRunTimeText_DoesNotCountDefaults_WhenUnoptimised()
    {
        const string game = """
            @MAIN
            PRINTFORML {F()}{G()}
            @F(ARG = 4)
            #FUNCTION
            RETURNF HOWMANY
            @G(ARG = 4)
            #FUNCTION
            RETURNF TOINT(STRFORM("{HPR_ARGCOUNT()}"))
            """;
        using HyperaGameHost host = Game(
            game,
            "#DEFINE HOWMANY HPR_ARGCOUNT()\n",
            options: CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized, IgnoreUncalledFunction = false });

        Assert.Equal("00\n", Run(host));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void Catch_AMissingTargetsArguments_AreNotEvaluated(BytecodeOptimizationProfile profile)
    {
        const string game = """
            @MAIN
            TRYCCALL NOWHERE, TOUCH()
            CATCH
                PRINTFORML {FLAG:0}
            ENDCATCH
            @TOUCH()
            #FUNCTION
            FLAG:0 = 1
            RETURNF 0
            """;
        using HyperaGameHost host = Game(
            game, options: CompilerOptions.Default with { OptimizationProfile = profile, IgnoreUncalledFunction = false });

        Assert.Equal("0\n", Run(host));
    }

    [Fact]
    public void AMacroOfAPlugin_WorksInRunTimeText_AlsoFromAHpx()
    {
        PluginPackage alice = Compiled(
            "alice.a", CompilerOptions.Default, "@A\nPRINTFORML %STRFORM(\"{PM}\")%\n", Handler, "#DEFINE PM 41 + 1\n");

        Assert.Equal("42\n", Play("@MAIN\nGO\n", alice));
    }

    private sealed class Sharp : ISharpPluginHost
    {
        public List<string> Calls { get; } = [];

        public void Invoke(string methodName, SharpPluginArgument[] arguments) => Calls.Add(methodName);
    }

    private static HyperaGameHost Hosted(
        string game,
        PluginPackage[]? plugins,
        ISharpPluginHost? sharp = null,
        SharedGamePackage? shared = null,
        BytecodeReadOptions? limits = null)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERH/HEADER.ERH", Go);
        vfs.AddFile("ERB/MAIN.ERB", game);
        var options = new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = CompilerOptions.Default with { IgnoreUncalledFunction = false },
            SharpPluginHost = sharp,
            SharedPackage = shared,
            BytecodeReadOptions = limits,
        };
        return HyperaGameHost.LoadFromVfs(
            vfs, options: plugins is null ? options : Enabled(options, [.. plugins]));
    }

    private static HyperaGameLoadOptions Enabled(HyperaGameLoadOptions options, ImmutableArray<PluginPackage> plugins) => new()
    {
        CompilerOptionsOverride = options.CompilerOptionsOverride,
        SharpPluginHost = options.SharpPluginHost,
        SharedPackage = options.SharedPackage,
        BytecodeReadOptions = options.BytecodeReadOptions,
        Plugins = plugins,
    };

    [Fact]
    public void CallSharp_FromAPlugin_NeverReachesTheHost()
    {
        PluginPackage eve = _kit.Plugin("eve.sharp", "@A\nCALLSHARP DeleteFiles, \"C:/\"\n", Handler);
        var sharp = new Sharp();
        using HyperaGameHost host = Hosted("@MAIN\nCALLSHARP Own\nGO\n", [eve], sharp);

        Exception fault = Assert.ThrowsAny<Exception>(() => Run(host));

        Assert.Equal(["Own"], sharp.Calls);
        Assert.Contains("eve.sharp", fault.Message);
        Assert.Contains("DeleteFiles", fault.Message);
    }

    [Fact]
    public void APluginThatNeedsANewerEngine_IsLeftOutWithoutPluginSelection()
    {
        using var dir = new PluginTestDirectory();
        PluginPackage newer = PluginPackage.Open(PluginTestDirectory.Plugin(
            dir.Root, "p", PluginTestDirectory.Manifest("new.er", engine: "99.0", instructions: "{\"name\":\"GO\",\"handler\":\"A\"}"), "@A\nFLAG:0 = 1\n")).Package!;

        using HyperaGameHost host = Hosted("@MAIN\nPRINTL ok\n", [newer]);

        PluginBinding summary = Assert.Single(host.Binding.Plugins);
        Assert.NotEqual(PluginBindingState.Linked, summary.State);
        Assert.Contains(summary.Notes, n => n.Code == "HPX1201" && n.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void APlugin_DoesNotHoldTheGameToTheDefaultLimits()
    {
        var limits = new BytecodeReadOptions { MaxParametersPerFunction = 8_000 };
        IEnumerable<int> all = Enumerable.Range(0, 4_097);
        string game = "@MAIN\nPRINTL ok\n@WIDE(" + string.Join(",", all.Select(i => "P" + i)) + ")\n"
            + string.Concat(all.Select(i => "#DIM P" + i + "\n"));
        PluginPackage alice = _kit.Plugin("alice.big", "@A\n", Handler);

        using HyperaGameHost host = Hosted(game, [alice], limits: limits);

        Assert.Equal("ok\n", Run(host));
    }

    [Fact]
    public void SharedPackage_AnEmptyListMeansNoPlugins_AndNoListMeansItsOwn()
    {
        PluginPackage alice = _kit.Plugin("alice.on", "@A\n", Handler);
        using HyperaGameHost first = Hosted("@MAIN\nPRINTL ok\n", [alice]);
        SharedGamePackage shared = first.CreateSharedPackage();

        using HyperaGameHost own = Hosted("@MAIN\nPRINTL ok\n", null, shared: shared);
        using HyperaGameHost none = Hosted("@MAIN\nPRINTL ok\n", [], shared: shared);

        Assert.Same(alice, Assert.Single(own.Plugins));
        Assert.Empty(none.Plugins);
    }
}
