using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginWrapCheckTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    [Theory]
    [InlineData("6.0", """[{"target":"PRINTL","handler":"H"}]""", "HPX1019", "wraps")]
    [InlineData("6.0", "[]", "HPX1019", "wraps")]
    [InlineData("6.1", "{}", "HPX1003", "wraps")]
    [InlineData("6.1", "[3]", "HPX1003", "wraps[0]")]
    [InlineData("6.1", """[{"handler":"H"}]""", "HPX1002", "wraps[0].target")]
    [InlineData("6.1", """[{"target":"PRINTL"}]""", "HPX1002", "wraps[0].handler")]
    [InlineData("6.1", """[{"target":"PRINTL","handler":"H","optional":1}]""", "HPX1003", "wraps[0].optional")]
    [InlineData("6.1", """[{"target":"1X","handler":"H"}]""", "HPX1018", "wraps[0].target")]
    [InlineData("6.1", """[{"target":"@","handler":"H"}]""", "HPX1018", "wraps[0].target")]
    [InlineData("6.1", """[{"target":"@A B","handler":"H"}]""", "HPX1018", "wraps[0].target")]
    [InlineData("6.1", """[{"target":"PRINTL","handler":"H"},{"target":"printl","handler":"H"}]""", "HPX1017", "wraps[1].target")]
    public void Manifest_Errors_NameTheField(string engine, string wraps, string code, string field)
    {
        string json = $$"""{"schema":1,"id":"a","version":"1.0.0","engine":"{{engine}}","wraps":{{wraps}}}""";

        Assert.False(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), null, out _, out var problems));
        Diagnostic problem = Assert.Single(problems);
        Assert.Equal((code, field), (problem.Code, problem.Arguments[0]));
    }

    [Theory]
    [InlineData("PRINTL=MISSING", "HPX1120")]
    [InlineData("PRINTL=EVENTTURNEND", "HPX1122")]
    [InlineData("IF=PLAIN", "HPX1140")]
    [InlineData("GOTO=PLAIN", "HPX1140")]
    [InlineData("RETURN=PLAIN", "HPX1140")]
    [InlineData("JUMPFORM=PLAIN", "HPX1140")]
    [InlineData("CALL=PLAIN", "HPX1140")]
    [InlineData("STRLENS=NUMBER", "HPX1140")]
    [InlineData("GWIDTH=NUMBER", "HPX1140")]
    [InlineData("HPR_CALL_BASE=PLAIN", "HPX1140")]
    [InlineData("PRINTFORML=PLAIN", "HPX1141:PRINTL")]
    [InlineData("PRINTFORMKW=PLAIN", "HPX1141:PRINTW")]
    [InlineData("PRINTSINGLEFORMS=PLAIN", "HPX1141:PRINTSINGLE")]
    [InlineData("PRINTFORMLC=PLAIN", "HPX1141:PRINTLC")]
    [InlineData("PRINTV=PLAIN", "HPX1141:PRINT")]
    [InlineData("BARL=PLAIN", "HPX1141:BAR")]
    [InlineData("FONTBOLD=PLAIN", "HPX1141:FONTSTYLE")]
    [InlineData("TRYCALL=PLAIN", "HPX1141:TRYCALLFORM")]
    [InlineData("PRINTL=NUMBER", "HPX1142.Plain")]
    [InlineData("GCREATE=PLAIN", "HPX1142.Return")]
    [InlineData("GCREATE=TEXT", "HPX1142.Return")]
    [InlineData("PRINTL=TAKES_NUMBER", "HPX1142.Parameter")]
    [InlineData("SETCOLOR=TAKES_TEXT", "HPX1142.Parameter")]
    [InlineData("RESETCOLOR=TAKES_NUMBER", "HPX1142.NoParameter")]
    [InlineData("PRINTL=TAKES_ARRAY", "HPX1142.Parameter")]
    [InlineData("PRINTL=PASSES_NUMBER", "HPX1142.BaseArguments")]
    [InlineData("PRINT_IMG=PASSES_NUMBER", "HPX1142.BaseArguments")]
    [InlineData("BAR=PASSES_NUMBER", "HPX1142.BaseArguments")]
    [InlineData("RESETCOLOR=PASSES_NUMBER", "HPX1142.BaseArguments")]
    [InlineData("TRYCALLFORM=PASSES_TEXT", "HPX1142.CallArguments")]
    [InlineData("PRINTL=RENAMES", "HPX1142.NotACall")]
    [InlineData("OWN=PLAIN", "HPX1144")]
    public void Handlers_AreCheckedBeforeAnyGameIsThere(string wrap, string expected)
    {
        const string script = """
            @PLAIN

            @MISSED

            @EVENTTURNEND

            @NUMBER
            #FUNCTION
            RETURNF 0

            @TEXT
            #FUNCTIONS
            RETURNF ""

            @TAKES_NUMBER(N)
            #DIM N

            @TAKES_TEXT(S)
            #DIMS S

            @TAKES_ARRAY(A)
            #DIMS REF A
            """;
        string body = wrap[(wrap.IndexOf('=') + 1)..] switch
        {
            "PASSES_NUMBER" => "\n\n@PASSES_NUMBER\nHPR_CALL_BASE 5",
            "PASSES_TEXT" => "\n\n@PASSES_TEXT\nHPR_CALL_BASE \"x\"",
            "RENAMES" => "\n\n@RENAMES\nHPR_CALL_BASE_AS \"x\"",
            _ => string.Empty,
        };
        PluginLoadResult loaded = _kit.Open("alice", script + body, ["OWN()=PLAIN"], wraps: [wrap]);

        Assert.Null(loaded.Package);
        Diagnostic problem = Assert.Single(loaded.Problems, static p => p.Severity == DiagnosticSeverity.Error);
        string found = expected.Contains('.') ? problem.MessageKey!["diag.".Length..]
            : expected.Contains(':') ? problem.Code + ":" + problem.Arguments[1]
            : problem.Code;
        Assert.Equal(expected, found);
        Assert.True(problem.Span.StartLine > 0, problem.ToString());
    }

    [Fact]
    public void EveryTarget_CanBeWrapped_ByAHandlerWithoutParameters()
    {
        string[] numbers = [.. WrapTargets.Names.Where(static n => WrapTargets.Find(n)!.Returns == VariableValueKind.Int)];
        PluginPackage plugin = _kit.Plugin(
            "alice",
            "@PLAIN\nHPR_CALL_BASE\n\n@NUMBER\n#FUNCTION\nHPR_CALL_BASE\nRETURNF RESULT\n",
            wraps: [.. WrapTargets.Names.Except(numbers).Select(static n => n + "=PLAIN"), .. numbers.Select(static n => n + "=NUMBER")]);
        using HyperaGameHost host = Game("@MAIN\nPRINTL ok\n", plugins: [plugin]);

        Assert.Equal("ok\n", Run(host));
        Assert.All(WrapTargets.Names, static n => Assert.True(
            BuiltinInstructionCatalog.CaseInsensitive.ContainsKey(n) || BuiltinMethodCatalog.TryGet(n, true, out _), n));
        Assert.DoesNotContain(WrapTargets.Names, static n => WrapTargets.Find(n)!.MaxArguments == BytecodeAbi.MaxInlineBuiltinArgs);
    }

    [Fact]
    public void BaseCalls_OutsideAHandler_AreErrors_WhereTheyStand()
    {
        PluginLoadResult loaded = _kit.Open("alice", "@ON\nCALL HELPER\n\n@HELPER\nHPR_CALL_BASE\n", wraps: ["PRINTL=ON"]);
        Diagnostic problem = Assert.Single(loaded.Problems);
        Assert.Equal(("HPX1143", 5), (problem.Code, problem.Span.StartLine));
        Assert.EndsWith("main.ERB", problem.FilePath);

        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", "@MAIN\nHPR_CALL_BASE\n");
        CompilationResult game = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: false);
        Assert.Contains(game.Diagnostics, static d => d.Code == "ERA1939" && d.Severity == DiagnosticSeverity.Error);
    }

    private const string Game1 = """
        @MAIN
        #DIM GRID, 2, 2
        PRINTL start
        CALL TAKES, GRID, 1

        @TAKES(G, N)
        #DIM REF G, 0, 0
        #DIM N
        PRINTFORML takes {N}

        @GIVES(N)
        #FUNCTION
        #DIM N
        RETURNF N
        """;

    [Theory]
    [InlineData("@NOWHERE=PLAIN", "HPX2110")]
    [InlineData("@TAKES=NUMBER", "HPX1142.Plain")]
    [InlineData("@GIVES=PLAIN", "HPX1142.Return")]
    [InlineData("@GIVES=TEXT", "HPX1142.Return")]
    [InlineData("@TAKES=FLAT", "HPX1142.Parameter")]
    [InlineData("@TAKES=LINE", "HPX1142.Parameter")]
    [InlineData("@TAKES=THREE", "HPX1142.NoParameter")]
    [InlineData("@TAKES=PASSES", "HPX1142.BaseArguments")]
    [InlineData("@EVENTEND=FLAT", "HPX1142.NoParameter")]
    [InlineData("NOBODYS=PLAIN", "HPX2112")]
    public void WhatDoesNotFitTheGame_IsLeftOut_AndTheGameRuns(string wrap, string expected)
    {
        PluginPackage plugin = _kit.Plugin(
            "alice",
            """
            @PLAIN
            HPR_CALL_BASE

            @NUMBER
            #FUNCTION
            RETURNF 1

            @TEXT
            #FUNCTIONS
            RETURNF ""

            @FLAT(G)
            #DIM G

            @LINE(G)
            #DIM REF G, 0

            @THREE(G, N, M)
            #DIM REF G, 0, 0
            #DIM N
            #DIM M
            """ + (wrap.EndsWith("PASSES", StringComparison.Ordinal) ? "\n\n@PASSES(G, N)\n#DIM REF G, 0, 0\n#DIM N\nHPR_CALL_BASE G, N, 3\n" : "\n"),
            wraps: ["PRINTL=PLAIN", wrap]);
        using HyperaGameHost host = Game(Game1, plugins: [plugin]);

        PluginBinding alice = Assert.Single(host.Binding.Plugins);
        Assert.Equal(PluginBindingState.LeftOut, alice.State);
        Diagnostic problem = Assert.Single(alice.Notes);
        Assert.Equal(expected, (problem.MessageKey ?? "diag." + problem.Code)["diag.".Length..]);
        Assert.Empty(host.Binding.Wraps);
        Assert.Equal("start\ntakes 1\n", Run(host));
    }

    [Fact]
    public void OptionalWraps_AndThoseOfUnusedInstructions_AreNoObstacle()
    {
        PluginPackage alice = _kit.Plugin("alice", "@ON\nPRINT >\nHPR_CALL_BASE\n", wraps: ["@NOWHERE=ON?", "NOBODYS=ON?", "SPARE=ON", "PRINTL=ON"]);
        PluginPackage bob = _kit.Plugin("bob", "@MAIN_OF\n", ["SPARE()=MAIN_OF"]);
        using HyperaGameHost host = Game(Game1, plugins: [alice, bob]);

        Assert.Equal(">start\n>takes 1\n", Run(host));
        Assert.Equal([PluginBindingState.Linked, PluginBindingState.NotNeeded], host.Binding.Plugins.Select(static p => p.State));
        Assert.Equal("PRINTL", Assert.Single(host.Binding.Wraps).Target);
    }

    [Fact]
    public void AFunctionTheGameKeepsToItself_CannotBeWrapped()
    {
        const string game = "@SYSTEM_TITLE\nPRINTL a\n\n@HIDDEN\nPRINTL x\n";
        using HyperaGameHost refused = Game(game, plugins: [_kit.Plugin("alice", "@ON\n", wraps: ["@HIDDEN=ON"])], options: CompilerOptions.Default);
        Assert.Equal("HPX2111", Assert.Single(Assert.Single(refused.Binding.Plugins).Notes).Code);
        Assert.Null(refused.Module.Linked);

        using HyperaGameHost optional = Game(game, plugins: [_kit.Plugin("alice", "@ON\n", wraps: ["@HIDDEN=ON?"])], options: CompilerOptions.Default);
        Assert.Equal(PluginBindingState.NotNeeded, Assert.Single(optional.Binding.Plugins).State);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void CallForm_IsWrapped_OnlyWhereTheNameIsMadeWhileTheGameRuns(BytecodeOptimizationProfile profile)
    {
        PluginPackage alice = _kit.Plugin(
            "alice", "@ON(NAME)\n#DIMS NAME\nPRINTFORM <%NAME%>\nHPR_CALL_BASE\n\n@OWN\nCALL WORK2\n", ["GO()=OWN"], wraps: ["CALLFORM=ON"]);
        using HyperaGameHost host = Game(
            """
            @MAIN
            #DIM K
            K = 1
            CALLFORM WORK1
            CALLFORM WORK{K}
            CALLFORM %K == 1 ? "WORK2" # "WORK1"%
            CALL WORK2
            GO

            @WORK1
            PRINTL one

            @WORK2
            PRINTL two
            """,
            "#HPR_INSTR GO()\n",
            [alice],
            CompilerOptions.Default with { IgnoreUncalledFunction = false, OptimizationProfile = profile });

        Assert.Equal("one\n<WORK1>one\n<WORK2>two\ntwo\ntwo\n", Run(host));
    }

    [Theory]
    [InlineData("CALL WORK, K == 1 ? 3 # 4", "worked 3\n")]
    [InlineData("CALL WORK, K == 1 && 1", "worked 1\n")]
    [InlineData("CALL WORK, \\@ K == 1 ? 1 # 2 \\@ == \"1\"", "worked 1\n")]
    [InlineData("SELECTCASE K\nCASE 1\nCALL WORK, 1\nCASE 2\nCALL WORK, 2\nCASE 3\nCALL WORK, 3\nCASEELSE\nCALL WORK, 4\nENDSELECT", "worked 1\n")]
    [InlineData("CALLFORM %K == 1 ? \"WORK\" # \"REST\"%, K == 1 ? 3 # 4", "<WORK>worked 3\n")]
    [InlineData("CALLFORM %K == 1 ? (K == 2 ? \"REST\" # \"WORK\") # \"REST\"%, 5", "<WORK>worked 5\n")]
    [InlineData("SELECTCASE K\nCASE 1\nCALLFORM WORK%K == 1 ? \"\" # \"X\"%, 6\nCASEELSE\nCALL WORK, 7\nENDSELECT", "<WORK>worked 6\n")]
    public void BranchesBesideAFixedName_DoNotMakeItACallForm(string call, string expected)
    {
        PluginPackage alice = _kit.Plugin(
            "alice", $"@ON(NAME)\n#DIMS NAME\nPRINTFORM <%NAME%>\nHPR_CALL_BASE\n@OWN\n#DIM K = 1\n{call}\n", ["GO()=OWN"], wraps: ["CALLFORM=ON"]);
        foreach (BytecodeOptimizationProfile profile in Enum.GetValues<BytecodeOptimizationProfile>())
        {
            using HyperaGameHost host = Game(
                $"@MAIN\n#DIM K = 1\nGO\n{call}\n@WORK(N)\n#DIM N\nPRINTFORML worked {{N}}\n@REST(N)\n#DIM N\nPRINTFORML rest {{N}}\n",
                "#HPR_INSTR GO()\n",
                [alice],
                CompilerOptions.Default with { IgnoreUncalledFunction = false, OptimizationProfile = profile });

            Assert.Equal(expected + expected, Run(host));
        }
    }

    [Theory]
    [InlineData("name A; args; call", false)]
    [InlineData("name A; if 4; args; goto 5; args; call", false)]
    [InlineData("args; name A; call; end; goto 1", false)]
    [InlineData("if 4; name A; args; goto 6; args; name B; call", true)]
    [InlineData("name A; end; entry; goto 5; call; name of a variable; goto 4", true)]
    [InlineData("name A; end; entry; call", true)]
    [InlineData("dense 1 4; name A; args; end; call", true)]
    [InlineData("sparse 1 4; name A; args; end; call", true)]
    [InlineData("texts 1 4; name A; args; end; call", true)]
    [InlineData("dense 4 1; name A; args; end; call", true)]
    [InlineData("name A; dense 2 4; args; goto 5; args; call", false)]
    public void ANameIsFixed_OnlyWhenOneLoadLeadsToTheCall(string code, bool isWrapped)
    {
        string[] steps = code.Split("; ");
        var chain = new WrapChain { Target = "CALLFORM", Kind = WrapKind.Call };
        var table = new WrapTable { Chains = [chain], Sites = new Dictionary<string, int> { ["CALLFORM"] = 0 } };
        int[] Targets(int pc) => [.. steps[pc].Split(' ')[1..].Select(t => int.Parse(t, CultureInfo.InvariantCulture) - pc)];
        CodeSegment segment = new(
            null,
            [.. steps.Select((step, pc) => step.Split(' ')[0] switch
            {
                "name" when step.EndsWith("variable", StringComparison.Ordinal) => Instruction.Reg1(OpCode.LoadStaticStr, 0),
                "name" => Instruction.Reg1(OpCode.LoadStrConst, 0),
                "args" or "entry" => Instruction.Reg1(OpCode.LoadIntImm, 1),
                "call" => Instruction.Simple(OpCode.CallDynamic),
                "end" => Instruction.Simple(OpCode.ReturnVoid),
                "if" => Instruction.Reg1(OpCode.JumpIfFalse, 0, immediate: pc + Targets(pc)[0]),
                "goto" => Instruction.Simple(OpCode.Jump, pc + Targets(pc)[0]),
                "dense" => Instruction.Simple(OpCode.JumpTable),
                "sparse" => Instruction.Simple(OpCode.JumpTable, 0, aux: 1),
                _ => Instruction.Simple(OpCode.JumpTableStr),
            })],
            [],
            [],
            [.. steps.Index().Where(s => s.Item.StartsWith("dense", StringComparison.Ordinal)).Select(s => new DenseIntJumpTable(0, Targets(s.Index)[1], [Targets(s.Index)[0]]))],
            [.. steps.Index().Where(s => s.Item.StartsWith("sparse", StringComparison.Ordinal)).Select(s => new SparseIntJumpTable(Targets(s.Index)[1], [0], [Targets(s.Index)[0]]))],
            [.. steps.Index().Where(s => s.Item.StartsWith("texts", StringComparison.Ordinal)).Select(s => new StringJumpTable(Targets(s.Index)[1], [0], [Targets(s.Index)[0]]))],
            SourceMap.Empty);
        ImmutableArray<FunctionDescriptor> functions =
        [
            .. new[] { 0, Array.IndexOf(steps, "entry") }.Where(static at => at >= 0)
                .Select(static (at, i) => new FunctionDescriptor(i, "F", at, 1, 1, 1, false, null, EventDirectiveFlags.None, [], [])),
        ];

        ImmutableArray<Instruction> woven = table.Weave(segment, functions);

        Assert.All(steps.Index().Where(static s => s.Item == "call"), s => Assert.Equal(isWrapped, woven[s.Index].Op == LinkOpCode.WrapSite));
    }

    [Fact]
    public void Faults_NameTheStatementThatCausedThem()
    {
        PluginPackage passes = _kit.Plugin("alice", "@ON\nHPR_CALL_BASE\n", wraps: ["HPR_OVERLAY=ON"]);
        PluginPackage breaks = _kit.Plugin("bob", "@ON\nPRINTL x\nHPR_CALL_BASE 0x1FFFFFF, 0, 0\n", wraps: ["HPR_OVERLAY=ON"]);

        using HyperaGameHost games = Game("@MAIN\nPRINTL a\nHPR_OVERLAY 0x1FFFFFF, 0, 0\n", plugins: [passes]);
        Start(games);
        Assert.IsNotType<PluginFaultException>(games.Engine.FaultException);
        Assert.NotNull(games.Engine.FaultException);
        Assert.Equal(3, games.Engine.GetSourceStackTrace()[0].LineNo);

        using HyperaGameHost plugins = Game("@MAIN\nPRINTL a\nHPR_OVERLAY 1, 0, 0\n", plugins: [breaks]);
        Start(plugins);
        PluginFaultException fault = Assert.IsType<PluginFaultException>(plugins.Engine.FaultException);
        Assert.Equal(("bob", 3L), (fault.PluginId, fault.Line));
    }
}
