using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class SideConsoleExecutionTests
{
    private static HyperaGameHost CreateSuspendedHost()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,SideConsoleTest\nコード,12345\nバージョン,1000\n");
        vfs.AddFile("csv/Chara0.csv", "番号,0\n名前,Heroine\n呼び名,Heroine\n基礎,0,1000\n");
        vfs.AddFile("csv/Chara1.csv", "番号,1\n名前,Partner\n呼び名,Partner\n基礎,0,1200\n");
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            #DIM DYNAMIC FRAME_VAL = 55
            MONEY = 100
            ADDCHARA 0
            ADDCHARA 1
            BASE:0:0 = 200
            BASE:1:0 = 300
            PRINTL Waiting for choice
            INPUT
            IF 0
                CALL BOOST_MONEY(0)
            ENDIF
            PRINTFORML Selected={RESULT}, Money={MONEY}
            QUIT

            @BOOST_MONEY(AMOUNT)
            #DIM AMOUNT
            MONEY += AMOUNT
            PRINTFORML Boosted by {AMOUNT}
            RETURN MONEY
            """);

        HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = true,
            RandomSeed = 7,
        });
        host.Engine.MaxUndoSteps = 5;
        host.Engine.Step(100_000);
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
        return host;
    }

    [Fact]
    public void SingleLineExpressionsAndAssignments_WorkWithActiveFrameLocalsAndUndo()
    {
        using HyperaGameHost host = CreateSuspendedHost();
        EmueraEngine engine = host.Engine;

        // Read expression & active-frame dynamic local
        SideConsoleExecutionResult r1 = host.DynamicCompiler.ExecuteSideConsole(engine, null, "MONEY + FRAME_VAL");
        Assert.True(r1.Success);
        Assert.False(r1.ExecutedAsBlock);
        Assert.Equal("155", r1.OutputText);

        // Single-line assignment captures undo checkpoint
        SideConsoleExecutionResult r2 = host.DynamicCompiler.ExecuteSideConsole(engine, null, "MONEY += 500");
        Assert.True(r2.Success);
        Assert.True(r2.UndoCheckpointCaptured);
        Assert.Equal(600L, engine.FastVariables!.GetInt0D(engine.FastVariables.MoneySlotId));

        Assert.True(engine.TryUndo());
        Assert.Equal(100L, engine.FastVariables.GetInt0D(engine.FastVariables.MoneySlotId));
    }

    [Fact]
    public void MultiLineErbBlock_ExecutesLoopsConditionalsLocalsAndCallsHostFunctions()
    {
        using HyperaGameHost host = CreateSuspendedHost();
        EmueraEngine engine = host.Engine;
        long pendingGenBefore = engine.PendingInputRequest!.GenerationId;
        int moduleInsnCountBefore = engine.Module.Instructions.Length;

        const string script = """
            #DIM TOTAL = 0
            FOR LOCAL, 0, CHARANUM
                BASE:LOCAL:0 = MAXBASE:LOCAL:0
                TOTAL += BASE:LOCAL:0
                PRINTFORML Healed %CALLNAME:LOCAL% -> {BASE:LOCAL:0}
            NEXT
            IF TOTAL > 1500
                CALL BOOST_MONEY(TOTAL)
            ENDIF
            PRINTFORML FinalTotal={TOTAL}
            """;

        SideConsoleExecutionResult res = host.DynamicCompiler.ExecuteSideConsole(engine, null, script);
        Assert.True(res.Success, res.ErrorMessage);
        Assert.True(res.ExecutedAsBlock);
        Assert.True(res.UndoCheckpointCaptured);
        Assert.False(res.InterruptedByInteractiveOrFlow);

        // Host BytecodeModule remains completely immutable & unpolluted
        Assert.Equal(moduleInsnCountBefore, engine.Module.Instructions.Length);

        // Side effects applied accurately
        Assert.Equal(1000L, engine.FastCharacters!.GetInt1D(0, engine.FastCharacters.BaseSlotId, 0));
        Assert.Equal(1200L, engine.FastCharacters.GetInt1D(1, engine.FastCharacters.BaseSlotId, 0));
        Assert.Equal(2300L, engine.FastVariables!.GetInt0D(engine.FastVariables.MoneySlotId));
        Assert.Contains("Healed Heroine -> 1000", res.OutputText);
        Assert.Contains("Boosted by 2200", res.OutputText);
        Assert.Contains("FinalTotal=2200", res.OutputText);

        // Main game remains cleanly suspended at its original INPUT prompt and can resume seamlessly!
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(pendingGenBefore, engine.PendingInputRequest!.GenerationId);

        engine.SubmitInput(new InputResponse(pendingGenBefore, IntValue: 9));
        engine.Step(100_000);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Contains(engine.ConsoleBuffer.GetAllPlainTextLines(), l => l.Contains("Selected=9, Money=2300"));
    }

    [Fact]
    public void FaultsInfiniteLoopsAndInteractiveWaits_AreSafelyContainedWithoutBreakingMainGame()
    {
        using HyperaGameHost host = CreateSuspendedHost();
        EmueraEngine engine = host.Engine; engine.Language = "en";
        long pendingGenBefore = engine.PendingInputRequest!.GenerationId;

        // 1. Infinite loop aborted cleanly by instruction budget
        SideConsoleExecutionResult loopRes = host.DynamicCompiler.ExecuteSideConsole(
            engine,
            null,
            "WHILE 1\nMONEY += 1\nWEND",
            maxInstructions: 5_000);
        Assert.False(loopRes.Success);
        Assert.Contains("exceeding", loopRes.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Null(engine.FaultException);
        Assert.Equal(pendingGenBefore, engine.PendingInputRequest!.GenerationId);

        // Rollback loop mutations cleanly via the captured Undo checkpoint
        Assert.True(engine.TryUndo());
        Assert.Equal(100L, engine.FastVariables!.GetInt0D(engine.FastVariables.MoneySlotId));

        // 2. Runtime exception (divide by zero) does not fault the outer game
        SideConsoleExecutionResult divZero = host.DynamicCompiler.ExecuteSideConsole(
            engine,
            null,
            "LOCAL = 0\nMONEY = 10 / LOCAL");
        Assert.False(divZero.Success);
        Assert.Contains("DivideByZero", divZero.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Null(engine.FaultException);

        // 3. Interactive INPUT inside side console safely aborts and restores outer prompt
        SideConsoleExecutionResult waitRes = host.DynamicCompiler.ExecuteSideConsole(
            engine,
            null,
            "PRINTL Ask\nINPUT\nMONEY = 99999");
        Assert.False(waitRes.Success);
        Assert.True(waitRes.InterruptedByInteractiveOrFlow);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(pendingGenBefore, engine.PendingInputRequest!.GenerationId);
        Assert.Equal(100L, engine.FastVariables.GetInt0D(engine.FastVariables.MoneySlotId));

        // 4. Compile syntax error returns diagnostics cleanly
        SideConsoleExecutionResult syntaxRes = host.DynamicCompiler.ExecuteSideConsole(
            engine,
            null,
            "IF 1\nPRINTL unclosed");
        Assert.False(syntaxRes.Success);
        Assert.NotEmpty(syntaxRes.Diagnostics);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        // Main game still resumes normally after all 4 hostile snippets!
        engine.SubmitInput(new InputResponse(pendingGenBefore, IntValue: 3));
        engine.Step(100_000);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Contains(engine.ConsoleBuffer.GetAllPlainTextLines(), l => l.Contains("Selected=3, Money=100"));
    }
}
