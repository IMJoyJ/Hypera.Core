using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginWrapStateTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Asking = """
        @MAIN
        #DIM K
        #DIM VALUES, 2
        VALUES:1 = 5
        K = 7
        TRYCCALLFORM ASK_{K}, 11, "text", VALUES
        CATCH
            PRINTL caught
        ENDCATCH
        PRINTFORML result {RESULT} %RESULTS% {VALUES:1}
        CALL TWICE, 4
        PRINTFORML twice {RESULT}

        @ASK_7(N, S, VALUES)
        #DIM N
        #DIMS S
        #DIM REF VALUES, 0
        PRINTFORML ask {N} %S%
        INPUT
        VALUES:1 = RESULT
        RESULTS = kept
        RETURN N + RESULT

        @TWICE(N)
        #DIM N
        RETURN N * 2
        """;

    private PluginPackage Layer(string id) => _kit.Plugin(
        id,
        $$"""
        @ON_TRY(NAME)
        #DIMS NAME
        #DIM CALLS
        CALLS ++
        PRINTFORML {{id}} before %NAME%
        HPR_CALL_BASE
        PRINTFORML {{id}} after {RESULT} {CALLS}
        RESULT = 0

        @ON_TWICE(N)
        #DIM N
        HPR_CALL_BASE N + 1
        """,
        wraps: ["TRYCCALLFORM=ON_TRY", "@TWICE=ON_TWICE"]);

    private static string Rest(int answer, params string[] ids)
    {
        string text = string.Empty;
        foreach (string id in ids)
        {
            text += $"{id} after {11 + answer} 1\n";
        }

        return text + $"result {11 + answer} kept {answer}\ntwice {(4 + ids.Length) * 2}\n";
    }

    private static string After(HyperaGameHost host, Action act)
    {
        string before = Output(host.Engine);
        act();
        string all = Output(host.Engine);
        Assert.StartsWith(before, all);
        return all[before.Length..];
    }

    private static void Reply(EmueraEngine engine, long value)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: value));
        engine.Step(100_000);
        Assert.Null(engine.FaultException);
    }

    [Fact]
    public void AGameThatWaitsInsideTwoLayers_CanBeSaved_Loaded_AndUndone()
    {
        PluginPackage[] plugins = [Layer("alice"), Layer("bob")];
        using HyperaGameHost host = Game(Asking, plugins: plugins);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(host));
        Assert.EndsWith("alice before ASK_7\nbob before ASK_7\nask 11 text\n", Output(host.Engine));

        byte[] saved = host.Engine.ExportSaveState();
        Assert.Equal(Rest(3, "bob", "alice"), After(host, () => Reply(host.Engine, 3)));

        Assert.True(host.Engine.TryUndo());
        Assert.Equal(Rest(4, "bob", "alice"), After(host, () => Reply(host.Engine, 4)));

        Assert.True(host.Engine.ImportSaveState(saved).Succeeded);
        Assert.Equal(Rest(5, "bob", "alice"), After(host, () => Reply(host.Engine, 5)));

        using HyperaGameHost later = Game(Asking, plugins: plugins);
        Assert.True(later.Engine.ImportSaveState(saved).Succeeded);
        byte[] again = later.Engine.ExportSaveState();
        Assert.Equal(Rest(6, "bob", "alice"), After(later, () => Reply(later.Engine, 6)));
        Assert.True(later.Engine.ImportSaveState(again).Succeeded);
        Assert.Equal(Rest(7, "bob", "alice"), After(later, () => Reply(later.Engine, 7)));
    }

    [Fact]
    public void ALayerThatIsGone_RefusesTheState_AndANewOneTakesOverFromThere()
    {
        PluginPackage alice = Layer("alice");
        using HyperaGameHost wrapped = Game(Asking, plugins: [alice]);
        Start(wrapped);
        using HyperaGameHost plain = Game(Asking);
        Start(plain);

        SaveStateRestoreResult refused = plain.Engine.ImportSaveState(wrapped.Engine.ExportSaveState());
        Assert.Equal(SaveStateRestoreFailureReason.PluginMismatch, refused.FailureReason);
        Assert.Contains("alice", refused.ErrorMessage);
        Assert.Equal("result 13 kept 2\ntwice 8\n", After(plain, () => Reply(plain.Engine, 2)));

        Assert.True(plain.Engine.TryUndo());
        Assert.True(wrapped.Engine.ImportSaveState(plain.Engine.ExportSaveState()).Succeeded);
        Assert.Equal("result 13 kept 2\ntwice 10\n", After(wrapped, () => Reply(wrapped.Engine, 2)));
    }

    [Fact]
    public void AKeyWait_InsideTheRealInstruction_ComesBackToTheWrapper()
    {
        PluginPackage alice = _kit.Plugin("alice", "@ON\nPRINTL before\nHPR_CALL_BASE\nPRINTL after\n", wraps: ["PRINTW=ON"]);
        using HyperaGameHost host = Game("@MAIN\n#DIM N\nPRINTW wait\nPRINTFORMW wait {N}\nPRINTL end\n", plugins: [alice]);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(host));
        Assert.Equal("before\nwait\n", Output(host.Engine));

        byte[] saved = host.Engine.ExportSaveState();
        Reply(host.Engine, 0);
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
        Reply(host.Engine, 0);
        Assert.Equal("before\nwait\nafter\nbefore\nwait 0\nafter\nend\n", Output(host.Engine));

        using HyperaGameHost later = Game("@MAIN\n#DIM N\nPRINTW wait\nPRINTFORMW wait {N}\nPRINTL end\n", plugins: [alice]);
        Assert.True(later.Engine.ImportSaveState(saved).Succeeded);
        Reply(later.Engine, 0);
        Reply(later.Engine, 0);
        Assert.Equal("after\nbefore\nwait 0\nafter\nend\n", Output(later.Engine));
    }

    [Theory]
    [InlineData(WrapFrame.Origin, 99)]
    [InlineData(WrapFrame.Origin, -1)]
    [InlineData(WrapFrame.OriginPc, 1_000_000)]
    [InlineData(WrapFrame.OriginPc, 0)]
    [InlineData(WrapFrame.SourcePc, 0)]
    [InlineData(WrapFrame.Entry, 0)]
    [InlineData(WrapFrame.Entry, 2)]
    [InlineData(WrapFrame.Depth, 0)]
    [InlineData(WrapFrame.Depth, 1L << 40)]
    [InlineData(WrapFrame.Source, 1)]
    [InlineData(WrapFrame.SourcePc, -1)]
    [InlineData(WrapFrame.Flags, WrapFrame.Nested)]
    public void ADamagedLayer_IsRefused(int register, long value)
    {
        PluginPackage alice = Layer("alice");
        using HyperaGameHost host = Game(Asking, plugins: [alice]);
        Start(host);
        EngineSaveState state = host.Engine.CaptureSaveState();
        CallFrameSaveState layer = state.RequirePayload().CallStack.First(static f => f.IsWrapLayer);
        Assert.True(host.Engine.RestoreSaveState(state).Succeeded);
        layer.IntRegisters[register] = value;

        Assert.Equal(SaveStateRestoreFailureReason.InvalidState, host.Engine.RestoreSaveState(state).FailureReason);
        Assert.Equal(Rest(3, "alice"), After(host, () => Reply(host.Engine, 3)));
    }

    [Fact]
    public void ANameThatAnUpperWrapperGave_KeepsItsMeaningInASaveState()
    {
        const string script = "@MAIN\nTRYCALLFORM T_{X}\nPRINTL end\n@OTHER\nPRINTL of the game\n";
        PluginPackage[] plugins =
        [
            _kit.Plugin("a.names", "@ON\nHPR_CALL_BASE_AS \"OTHER\"\n@OTHER\nPRINTL of a.names\n", wraps: ["TRYCALLFORM=ON"]),
            _kit.Plugin("b.asks", "@ON(NAME)\n#DIMS NAME\nINPUT\nPRINTFORML {RESULT} %NAME%\nHPR_CALL_BASE\n@OTHER\nPRINTL of b.asks\n", wraps: ["TRYCALLFORM=ON"]),
        ];
        using HyperaGameHost host = Game(script, plugins: plugins);
        Start(host);
        byte[] saved = host.Engine.ExportSaveState();
        Assert.Equal("5 OTHER\nof a.names\nend\n", After(host, () => Reply(host.Engine, 5)));

        using HyperaGameHost later = Game(script, plugins: plugins);
        Assert.True(later.Engine.ImportSaveState(saved).Succeeded);
        Assert.Equal("6 OTHER\nof a.names\nend\n", After(later, () => Reply(later.Engine, 6)));
    }

    [Fact]
    public void AStateTakenBetweenTwoSteps_GoesOnTheSameWay()
    {
        PluginPackage[] plugins = [Layer("alice"), Layer("bob")];
        using HyperaGameHost reference = Game(Asking, plugins: plugins);
        Start(reference);
        Reply(reference.Engine, 3);
        string expected = Shown(reference.Engine);

        using HyperaGameHost host = Game(Asking, plugins: plugins);
        EmueraEngine engine = host.Engine;
        engine.PushEntryFrame(engine.Module.Functions.First(static f => f.Name == "MAIN"));
        int steps = 0;
        while (engine.Status != EngineStepStatus.Completed && steps++ < 1000)
        {
            engine.Step(1);
            Assert.Null(engine.FaultException);
            if (engine.Status == EngineStepStatus.WaitingInput)
            {
                engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 3));
            }

            if (engine.Status == EngineStepStatus.Running)
            {
                Assert.True(engine.ImportSaveState(engine.ExportSaveState()).Succeeded, $"step {steps}");
            }
        }

        Assert.Equal(expected, Shown(engine));
    }

    private static string Shown(EmueraEngine engine) =>
        string.Join("\n", engine.ConsoleBuffer.PhysicalLines.Select(static l => l.PlainText));
}
