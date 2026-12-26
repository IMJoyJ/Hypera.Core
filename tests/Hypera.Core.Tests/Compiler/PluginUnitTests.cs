using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

/// <summary>Code compiled without its game must leave everything the game decides to run time.</summary>
public sealed class PluginUnitTests
{
    private static readonly CompilerOptions Unoptimized = new() { OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized };
    private static readonly CompilerOptions Optimized = new();
    private static readonly CompilerOptions Release = new()
    {
        IgnoreUncalledFunction = true,
        OptimizationProfile = BytecodeOptimizationProfile.Release,
        AdceElideBoundsChecks = true,
        CompactInstructions = true,
    };

    private static CompilerOptions Profile(string name) => name switch
    {
        "unoptimized" => Unoptimized,
        "release" => Release,
        _ => Optimized,
    };

    private const string Probe = """
        @MAIN
        ADDVOIDCHARA
        ADDVOIDCHARA
        TARGET = 1
        FLAG:金 = 11
        FLAG:金 += 1
        CFLAG:好感度 = 22
        CFLAG:0:好感度 = 23
        ABL:0:技巧 = 33
        ABL:技巧 += 1
        CDFLAG:0:衣:色 = 44
        CVARSET CFLAG, "信頼", 5
        PRINTFORML {FLAG:金} {CFLAG:好感度} {CFLAG:1:好感度} {CFLAG:0:好感度} {ABL:0:技巧} {ABL:1:技巧} {CFLAG:0:信頼}
        PRINTFORML {FLAG:2} {CFLAG:1:5} {ABL:0:3} {CDFLAG:0:1:2} {CDFLAG:0:2:1}
        PRINTFORML {GETNUM(CDFLAG, "衣")} {GETNUM(CDFLAG, "色", 2)} {GETNUM(CFLAG, "好感度")}
        LOCALS = 技巧
        PRINTFORML {ABL:0:(LOCALS)} {GETNUM(ABL, "技巧")} {GETNUM(ABL, LOCALS)} {GETNUM(ABL, "無い")} {GETNUMB("FLAG", "金")}
        CALL BUMP(FLAG:金)
        PRINTFORML {FLAG:金}
        PRINTFORML {VARSIZE("FLAG")} {VARSIZE("CFLAG")} {VARSIZE("ABL")} {VARSIZE("ITEM")}
        PRINTFORML %ABLNAME:技巧% %ABLNAME:1% {ITEMPRICE:1}
        PRINTFORML %GAMEBASE_TITLE% %GAMEBASE_AUTHOR% {GAMEBASE_VERSION} {GAMEBASE_GAMECODE} %MONEYLABEL%

        @BUMP(VALUE)
        #DIM REF VALUE
        VALUE += 100
        """;

    private static CompilerMemoryVfs Game(int flag, int ability, int favor, int flagSize, int ablSize, string title, string money) =>
        new CompilerMemoryVfs()
            .AddFile("csv/FLAG.csv", $"{flag},金")
            .AddFile("csv/CFLAG.csv", $"{favor},好感度\n{favor + 1},信頼")
            .AddFile("csv/ABL.csv", $"{ability},技巧\n1,感覚")
            .AddFile("csv/Item.csv", $"1,薬,{flag * 10}")
            .AddFile("csv/CDFLAG1.csv", $"{flag},衣")
            .AddFile("csv/CDFLAG2.csv", $"{ability},色")
            .AddFile("csv/VariableSize.csv", $"FLAG,{flagSize}\nABL,{ablSize}\nCFLAG,{flagSize}\nCDFLAG,20,20")
            .AddFile("csv/GameBase.csv", $"タイトル,{title}\n作者,{title}の人\nバージョン,{flagSize}\nコード,{ablSize}")
            .AddFile("csv/_Replace.csv", $"お金の単位,{money}");

    private static CompilerMemoryVfs FirstGame() => Game(flag: 3, ability: 4, favor: 5, flagSize: 2000, ablSize: 150, "一", "円");

    private static CompilerMemoryVfs SecondGame() => Game(flag: 7, ability: 9, favor: 12, flagSize: 40, ablSize: 60, "二", "G");

    private static CompilationResult CompilePlugin(
        string erb, CompilerOptions? options = null, CompilerExternalContext? external = null, string erh = "")
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/PLUGIN.ERB", erb);
        if (erh.Length > 0)
        {
            vfs.AddFile("ERB/PLUGIN.ERH", erh);
        }

        external = (external ?? CompilerExternalContext.Empty) with { IsPluginUnit = true };
        return new ErbProjectCompiler(options ?? Optimized, external).CompileProject(vfs, throwOnError: false);
    }

    private static CompilationResult CompilePluginClean(string erb, CompilerOptions? options = null, string erh = "")
    {
        CompilationResult result = CompilePlugin(erb, options, erh: erh);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        return result;
    }

    private static (EmueraEngine Engine, EngineStepStatus Status) Run(
        CompilationResult compiled, CompilerMemoryVfs game, CompilerOptions options)
    {
        var engine = new EmueraEngine(compiled.Module, game);
        engine.ApplyGameData(CsvGameDataLoader.Default.Load(game, options));
        compiled.ApplyStaticInitializers(engine.FastVariables!);
        new RuntimeDynamicCompiler(compiled.Module).AttachTo(engine);
        engine.PushEntryFrame(compiled.Module.Functions.First(f => f.Name == "MAIN"));
        return (engine, engine.Step(100_000));
    }

    private static string Output((EmueraEngine Engine, EngineStepStatus Status) run)
    {
        Assert.True(run.Status == EngineStepStatus.Completed, run.Engine.FaultException?.ToString());
        return string.Join("\n", run.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Theory]
    [InlineData("unoptimized")]
    [InlineData("optimized")]
    [InlineData("release")]
    public void OnePlugin_BehavesInEachGameAsIfCompiledForIt(string profile)
    {
        CompilerOptions options = Profile(profile);
        CompilationResult plugin = CompilePluginClean(Probe, options);
        var outputs = new List<string>();
        foreach (CompilerMemoryVfs game in new[] { FirstGame(), SecondGame() })
        {
            game.AddFile("ERB/GAME.ERB", Probe);
            CompilationResult own = new ErbProjectCompiler(options).CompileProject(game, throwOnError: false);
            Assert.DoesNotContain(own.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

            string expected = Output(Run(own, game, options));
            Assert.Equal(expected, Output(Run(plugin, game, options)));
            outputs.Add(expected);
        }

        Assert.NotEqual(outputs[0], outputs[1]);
        Assert.Contains("12 22 22 23 33 1 5", outputs[0]);
        Assert.Contains("2000 2000 150", outputs[0]);
        Assert.Contains("40 40 60", outputs[1]);
        Assert.Contains("二 二の人 40 60 G", outputs[1]);
    }

    [Theory]
    [InlineData("optimized")]
    [InlineData("release")]
    public void DataOfAGame_HandedToTheCompiler_ChangesNothing(string profile)
    {
        CompilerOptions options = Profile(profile);
        byte[] alone = BytecodeSerializer.Serialize(CompilePluginClean(Probe, options).Module);
        foreach (CompilerMemoryVfs game in new[] { FirstGame(), SecondGame() })
        {
            CompilerExternalContext external = CompilerExternalContext.FromGameData(CsvGameDataLoader.Default.Load(game, options));
            Assert.Equal(alone, BytecodeSerializer.Serialize(CompilePlugin(Probe, options, external).Module));
        }
    }

    [Fact]
    public void TwoDimensionalAndErdNames_AndCharacterNames_AreLookedUpInTheGame()
    {
        const string Erb = """
            @MAIN
            ADDVOIDCHARA
            DA:弐:参 = 7
            PRINTFORML {DA:2:3} {DA:弐:参}
            RELATION:0:花子 = 8
            PRINTFORML {RELATION:0:6}
            PRINTFORML {GETNUM(DA, "弐")} {GETNUM(DA, "参", 2)} {GETNUM(DA, "参")}
            """;
        var game = new CompilerMemoryVfs()
            .AddFile("csv/Chara06.csv", "番号,6\n名前,花子\n呼び名,花")
            .AddFile("ERB/DA@1.erd", "2,弐")
            .AddFile("ERB/DA@2.erd", "3,参");
        var options = new CompilerOptions { UseERD = true };

        Assert.Equal("7 7\n8\n2 3 -1", Output(Run(CompilePluginClean(Erb, options), game, options)).Trim());
    }

    [Theory]
    [InlineData("FLAG:無い = 1", "FLAG", "無い")]
    [InlineData("PRINTFORML {CFLAG:0:無い}", "CFLAG", "無い")]
    [InlineData("CVARSET CFLAG, \"無い\", 1", "CFLAG", "無い")]
    public void ANameTheGameLacks_FaultsWithVariableAndName(string statement, string variable, string name)
    {
        CompilationResult plugin = CompilePluginClean($"@MAIN\nADDVOIDCHARA\n{statement}");

        (EmueraEngine engine, EngineStepStatus status) = Run(plugin, FirstGame(), Optimized);

        Assert.Equal(EngineStepStatus.Faulted, status);
        Assert.Contains(variable, engine.FaultException!.Message);
        Assert.Contains(name, engine.FaultException.Message);
    }

    [Theory]
    [InlineData("LOCAL:無い = 1", "")]
    [InlineData("OWN:無い = 1", "#DIM OWN, 10")]
    [InlineData("PRINTFORML {CFLAG:無い:0}", "")]
    public void ANameWhereNoGameCanHaveOne_IsStillACompileError(string statement, string erh)
    {
        CompilationResult result = CompilePlugin($"@MAIN\n{statement}", erh: erh);

        Assert.Contains(result.Diagnostics, d => d.Code == "ERA1426");
    }

    [Theory]
    [InlineData("unoptimized")]
    [InlineData("release")]
    public void TheSizeOfABuiltinIsTheGames_NotTheDefault(string profile)
    {
        // Constant subscripts, one past the default size of FLAG and one inside it but past a small game's.
        const string Erb = """
            @MAIN
            LOCAL = FLAG:500
            PRINTL read
            """;
        const string Write = """
            @MAIN
            FLAG:15000 = 3
            PRINTFORML {FLAG:15000}
            """;
        CompilerOptions options = Profile(profile);
        var small = new CompilerMemoryVfs().AddFile("csv/VariableSize.csv", "FLAG,100");
        var large = new CompilerMemoryVfs().AddFile("csv/VariableSize.csv", "FLAG,20000");

        (EmueraEngine smallEngine, EngineStepStatus read) = Run(CompilePluginClean(Erb, options), small, options);
        string written = Output(Run(CompilePluginClean(Write, options), large, options));

        const string ReadCharacter = """
            @MAIN
            ADDVOIDCHARA
            LOCAL = CFLAG:0:500
            PRINTL read
            """;
        var smallCharacter = new CompilerMemoryVfs().AddFile("csv/VariableSize.csv", "CFLAG,100");
        (EmueraEngine characterEngine, EngineStepStatus characterRead) = Run(CompilePluginClean(ReadCharacter, options), smallCharacter, options);

        Assert.Equal(EngineStepStatus.Faulted, read);
        Assert.Equal(EngineStepStatus.Faulted, characterRead);
        Assert.Contains("FLAG", smallEngine.FaultException!.Message);
        Assert.Contains("CFLAG", characterEngine.FaultException!.Message);
        Assert.Equal("3", written.Trim());
    }

    [Theory]
    [InlineData("#DIM MY, VARSIZE(\"ABL\")", "ERA1930")]
    [InlineData("#DIM MY, VARSIZE(\"GAMES_OWN\")", "ERA1930")]
    [InlineData("#DIM CONST MY = GETNUM(ABL, \"技巧\")", "ERA1931")]
    [InlineData("#DIM CONST MY = GETNUMB(\"ABL\", \"技巧\")", "ERA1931")]
    [InlineData("#DIMS CONST MY = ABLNAME:1", "ERA1931")]
    [InlineData("#DIM CONST MY = ITEMPRICE:1", "ERA1931")]
    [InlineData("#DIM CONST MY = EXISTCSV(1)", "ERA1931")]
    [InlineData("#DIM CONST MY = CSVBASE(1, 0)", "ERA1931")]
    [InlineData("#DIM CONST MY = FINDELEMENT(ABLNAME, \"a\")", "ERA1931")]
    [InlineData("#DIM MY, GAMEBASE_VERSION", "ERA1932")]
    [InlineData("#DIMS CONST MY = GAMEBASE_TITLE", "ERA1932")]
    [InlineData("#DIMS CONST MY = MONEYLABEL", "ERA1933")]
    [InlineData("#DIMS CONST MY = DRAWLINESTR", "ERA1933")]
    [InlineData("#DIM CONST MY = GETCONFIG(\"ウィンドウ幅\")", "ERA1933")]
    [InlineData("#DIMS CONST MY = GETCONFIGS(\"フォント名\")", "ERA1933")]
    [InlineData("#DIM CONST MY = PRINTCPERLINE()", "ERA1933")]
    [InlineData("#DIMS CONST MY = MONEYSTR(1)", "ERA1933")]
    [InlineData("#DIM CONST MY = STRLENS(\"技\")", "ERA1933")]
    [InlineData("#DIMS CONST MY = @\"%\"技\",4%\"", "ERA1933")]
    [InlineData("#DIM CONST MY = ISDEFINED(\"GAMES_MACRO\")", "ERA1934")]
    [InlineData("#DIM CONST MY = EXISTVAR(\"GAMES_OWN\")", "ERA1934")]
    public void AValueOfTheGame_InAHeaderConstant_IsAnErrorThatSaysWhy(string declaration, string code)
    {
        CompilationResult result = CompilePlugin("@MAIN", erh: declaration);

        Assert.Equal(code, Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error).Code);
    }

    [Theory]
    [InlineData("@F\n#LOCALSIZE VARSIZE(\"ABL\")")]
    [InlineData("@F(ARG = GAMEBASE_VERSION)")]
    [InlineData("@F(ARGS = GAMEBASE_TITLE)")]
    [InlineData("@F\n#DIM MY, VARSIZE(\"ABL\")")]
    [InlineData("@F\nVARI MY, VARSIZE(\"ABL\")")]
    [InlineData("@F(FLAG:金)")]
    public void AValueOfTheGame_InAFunctionConstant_IsAnError(string function)
    {
        CompilationResult result = CompilePlugin(function, new CompilerOptions { UseScopedVariableInstruction = true });

        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code.StartsWith("ERA193", StringComparison.Ordinal));
    }

    [Fact]
    public void WhatThePluginItselfDecides_CanStillBeAConstant()
    {
        const string Erh = """
            #DEFINE MINE 1
            #DIM CONST SIZE = 4
            #DIM OWN, SIZE
            #DIM OUTER, VARSIZE("OWN")
            #DIM CONST HAS_MACRO = ISDEFINED("MINE")
            #DIM CONST HAS_FLAG = EXISTVAR("FLAG")
            """;
        CompilationResult plugin = CompilePluginClean("@MAIN\nPRINTFORML {VARSIZE(\"OUTER\")} {HAS_MACRO} {HAS_FLAG} {VARSIZE(\"LOCAL\")}", erh: Erh);

        Assert.Equal("4 1 1 1000", Output(Run(plugin, SecondGame(), Optimized)).Trim());
    }

    [Theory]
    [InlineData("unoptimized")]
    [InlineData("release")]
    public void CallsToFunctionsOnlyTheGameHas_AreLookedUpByName(string profile)
    {
        const string Erb = """
            @MAIN
            TRYCALL ABSENT_TRY
            TRYJUMP ABSENT_JUMP
            TRYCALL EVENTABSENT
            CALLEVENT EVENTABSENT
            TRYCCALL ABSENT_C(FLAG)
                PRINTL wrong
            CATCH
                PRINTL caught
            ENDCATCH
            TRYCJUMP ABSENT_CJ
            CATCH
                PRINTL caught
            ENDCATCH
            TRYCCALL MINE
                PRINTL mine ran
            CATCH
                PRINTL wrong
            ENDCATCH
            RESULT = 9
            TRYCALLF ABSENT_METHOD(1)
            PRINTFORML {RESULT}
            CALL ABSENT_CALL

            @MINE
            """;
        CompilationResult plugin = CompilePluginClean(Erb, Profile(profile));
        BytecodeModule module = plugin.Module;

        Assert.DoesNotContain(plugin.Diagnostics, d => d.Code is "ERA1612" or "ERA1616" or "ERA1436");
        Assert.Equal(7, module.Instructions.Count(i => i.Op is OpCode.CallDynamic or OpCode.JumpFuncDynamic));
        foreach (string name in (string[])["ABSENT_TRY", "ABSENT_JUMP", "EVENTABSENT", "ABSENT_METHOD", "ABSENT_C", "ABSENT_CJ", "ABSENT_CALL"])
        {
            Assert.Contains(name, module.StringConstants);
        }

        (EmueraEngine engine, EngineStepStatus status) = Run(plugin, FirstGame(), Profile(profile));

        Assert.Equal(EngineStepStatus.Faulted, status);
        Assert.Contains("ABSENT_CALL", engine.FaultException!.Message);
        Assert.Equal("caught\ncaught\nmine ran\n9", string.Join("\n", engine.ConsoleBuffer.GetAllPlainTextLines()).Trim());
    }

    [Fact]
    public void AnExpressionCallToAFunctionOnlyTheGameHas_Compiles()
    {
        CompilationResult plugin = CompilePluginClean("@MAIN\nLOCAL = GAME_METHOD(2)\nPRINTFORML %GAME_TEXT()%");

        Assert.DoesNotContain(plugin.Diagnostics, d => d.Code == "ERA1436");
        (EmueraEngine engine, EngineStepStatus status) = Run(plugin, FirstGame(), Optimized);
        Assert.Equal(EngineStepStatus.Faulted, status);
        Assert.Contains("GAME_METHOD", engine.FaultException!.Message);
    }

    [Fact]
    public void StoresNobodyInThePluginReads_Survive()
    {
        const string Erb = """
            @MAIN
            FLAG:5 = 1
            RESULT:3 = 2
            KEPT = 3
            """;
        CompilationResult plugin = CompilePluginClean(Erb, Release, erh: "#DIM KEPT");

        (EmueraEngine engine, EngineStepStatus status) = Run(plugin, FirstGame(), Release);

        Assert.Equal(EngineStepStatus.Completed, status);
        Assert.Equal(1, engine.FastVariables!.GetInt("FLAG", 5));
        Assert.Equal(2, engine.FastVariables!.GetInt("RESULT", 3));
        Assert.Equal(3, engine.FastVariables!.GetInt("KEPT", 0));
    }

    [Theory]
    [InlineData("unoptimized")]
    [InlineData("release")]
    public void ATryCallfWhoseTargetExistsAtRunTime_RunsWithoutOverwritingResult(string profile)
    {
        const string Erb = """
            @MAIN
            RESULT = 77
            TRYCALLF STAND_IN(4)
            PRINTFORML {FLAG:0} {RESULT}

            @REAL_METHOD(ARG)
            #FUNCTION
            FLAG:0 = ARG * 2
            RETURNF ARG * 2
            """;
        CompilationResult plugin = CompilePluginClean(Erb, Profile(profile));

        // Stand in for the linker: point the by-name call at a function that exists.
        string[] strings = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(plugin.Module.StringConstants)!;
        strings[Array.IndexOf(strings, "STAND_IN")] = "REAL_METHOD";

        Assert.Equal("8 77", Output(Run(plugin, FirstGame(), Profile(profile))).Trim());
    }

    private const string GameLookups = """
        @MAIN
        CALL GAME_FN
        TRYCALL GAME_FN
        CALLFORM GAME_OTHER
        CALLF GAME_METHOD()
        X = GAME_VALUE() + GAME_VALUE()
        CFLAG:好感度 = 1
        CFLAG:0:好感度 = 2
        CVARSET CFLAG, "信頼", 5
        X = GETNUM(ABL, "技巧")
        CALL OWN
        @OWN
        CFLAG:好感度 = 3
        """;

    [Fact]
    public void WhatIsLookedUpInTheGame_IsListedOnceForEachName()
    {
        Diagnostic[] listed = [.. CompilePlugin(GameLookups).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Info)];

        Assert.Equal(
            [("ERA1935", 2), ("ERA1935", 4), ("ERA1935", 5), ("ERA1935", 6), ("ERA1936", 7), ("ERA1936", 9), ("ERA1936", 10)],
            listed.OrderBy(d => d.Span.StartLine).Select(d => (d.Code, d.Span.StartLine)));
        Assert.All(listed, d => Assert.EndsWith("PLUGIN.ERB", d.FilePath, StringComparison.OrdinalIgnoreCase));
        Assert.All(listed, d => Assert.True(d.Span.StartColumn > 0));
    }

    [Fact]
    public void AnOrdinaryGame_HasNoSuchList()
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/GAME.ERB", "@MAIN\nCALL NOWHERE\nX = NOVALUE()\nRETURN\n");

        CompilationResult result = new ErbProjectCompiler().CompileProject(vfs, throwOnError: false);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code is "ERA1935" or "ERA1936");
    }

    [Fact]
    public void EveryFunctionKeepsItsBodyAndArguments()
    {
        // Nothing in the plugin calls HANDLER; the linker will.
        const string Erb = """
            @HANDLER(ARG, ARGS)

            @VARIADIC
            """;

        CompilationResult plugin = CompilePluginClean(Erb, Release);

        Assert.DoesNotContain(plugin.Diagnostics, d => d.Code == "ERA1707");
        Assert.All(plugin.Module.Functions, f => Assert.Equal(FunctionAttributes.None, f.Attributes & FunctionAttributes.BodyOmitted));
        FunctionDescriptor handler = plugin.Module.Functions.Single(f => f.Name == "HANDLER");
        Assert.Equal(2, handler.Parameters.Length);
        Assert.Contains(plugin.Module.StaticVariables, v => v.SlotId == handler.ArgSlotId && v.Name == "ARG@HANDLER");
        Assert.Contains(plugin.Module.StaticVariables, v => v.SlotId == handler.ArgsSlotId && v.Name == "ARGS@HANDLER");
    }
}
