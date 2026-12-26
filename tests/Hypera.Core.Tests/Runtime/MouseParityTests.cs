using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class MouseParityTests
{
    private static EmueraEngine CompileAndCreateEngine(string erbSource, RuntimeOptions? options = null)
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("ERB/MAIN.ERB", erbSource);
        CompilationResult res = CompilerTestHarness.Compile(
            vfs,
            CompilerOptions.Default with { IgnoreUncalledFunction = false },
            throwOnError: true);

        var engine = new EmueraEngine(res.Module, vfs, options ?? RuntimeOptions.Default);
        res.ApplyStaticInitializers(engine.FastVariables!);
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        return engine;
    }

    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 64 && engine.Status == EngineStepStatus.Running; i++)
        {
            engine.Step(100_000);
        }
    }

    [Theory]
    [InlineData(0, 600, -600)]
    [InlineData(240, 600, -360)]
    [InlineData(599, 600, -1)]
    [InlineData(600, 600, 0)]
    [InlineData(100, 720, -620)]
    public void MouseY_ReturnsBottomOriginCoordinateWhileKeepingInternalMouseYTopOrigin(
        int logicalY,
        int windowHeight,
        int expectedMouseY)
    {
        const string erb = """
            @MAIN
            FLAG:0 = MOUSEX()
            FLAG:1 = MOUSEY()
            RETURN
            """;

        using EmueraEngine engine = CompileAndCreateEngine(
            erb,
            RuntimeOptions.Default with { WindowY = windowHeight });
        engine.MouseX = 123;
        engine.MouseY = logicalY;

        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(123, engine.MouseX);
        Assert.Equal(logicalY, engine.MouseY);
        Assert.Equal(123L, engine.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal(expectedMouseY, engine.FastVariables.GetInt("FLAG", 1));
    }

    [Theory]
    [InlineData(InputHitTestSlots.MouseButtonLeft, InputHitTestSlots.MouseButtonLeft)]
    [InlineData(InputHitTestSlots.MouseButtonRight, InputHitTestSlots.MouseButtonRight)]
    [InlineData(InputHitTestSlots.MouseButtonMiddle, InputHitTestSlots.MouseButtonMiddle)]
    [InlineData(InputHitTestSlots.MouseButtonX1, InputHitTestSlots.MouseButtonX1)]
    [InlineData(InputHitTestSlots.MouseButtonX2, InputHitTestSlots.MouseButtonX2)]
    [InlineData(0, InputHitTestSlots.MouseButtonLeft)]
    [InlineData(1, InputHitTestSlots.MouseButtonLeft)]
    [InlineData(2, InputHitTestSlots.MouseButtonRight)]
    [InlineData(3, InputHitTestSlots.MouseButtonMiddle)]
    [InlineData(4, InputHitTestSlots.MouseButtonMiddle)]
    public void NormalizeMouseButton_ConvertsLegacyCodesAndPreservesWinFormsBitflags(int raw, int expected)
    {
        Assert.Equal(expected, InputHitTestSlots.NormalizeMouseButton(raw, defaultToLeft: true));
    }

    [Fact]
    public void InputMouseKey_WritesBitflagAndCbgSrcmColorSlots_AndPreservesKeyboardAndTimeout()
    {
        const string erb = """
            @MAIN
            INPUTMOUSEKEY
            FLAG:0 = RESULT:0
            FLAG:1 = RESULT:1
            FLAG:2 = RESULT:2
            FLAG:3 = RESULT:3
            FLAG:4 = MOUSEX()
            FLAG:5 = MOUSEY()

            INPUTMOUSEKEY
            FLAG:10 = RESULT:0
            FLAG:11 = RESULT:1
            SAVESTR:0 = %RESULTS%

            INPUTMOUSEKEY 1000
            FLAG:20 = RESULT:0
            RETURN
            """;

        using EmueraEngine engine = CompileAndCreateEngine(
            erb,
            RuntimeOptions.Default with { WindowY = 600 });

        // 1. Right-click with both CBG button-map color and HTML srcm color
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(InputRequestKind.MouseClick, engine.PendingInputRequest!.Kind);

        var hit = new InputHitTestSlots(
            HasHitColor: true,
            Result3PrimaryColor: 0x123456,   // HTML <img srcm>
            Result4SecondaryColor: 0x654321, // CBGSETBMAPG
            Result6HoverOrAuxColor: 0x123456,
            LogicalX: 250,
            LogicalY: 180,
            MouseButton: InputHitTestSlots.MouseButtonRight);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId, HitTest: hit));

        // 2. Keyboard press (RESULT:0 == 3)
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 65, StringValue: "A"));

        // 3. Timeout (RESULT:0 == 4)
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IsTimeout: true));

        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore vars = engine.FastVariables!;
        // Mouse click assertions
        Assert.Equal(1L, vars.GetInt("FLAG", 0));
        Assert.Equal(InputHitTestSlots.MouseButtonRight, vars.GetInt("FLAG", 1));
        Assert.Equal(0x654321L, vars.GetInt("FLAG", 2)); // RESULT:2 == CBG button-map color
        Assert.Equal(0x123456L, vars.GetInt("FLAG", 3)); // RESULT:3 == HTML srcm color
        Assert.Equal(250L, vars.GetInt("FLAG", 4));      // MOUSEX()
        Assert.Equal(-420L, vars.GetInt("FLAG", 5));     // MOUSEY() == 180 - 600

        // Keyboard assertions
        Assert.Equal(3L, vars.GetInt("FLAG", 10));
        Assert.Equal(65L, vars.GetInt("FLAG", 11));
        Assert.Equal("A", vars.GetStr("SAVESTR", 0));

        // Timeout assertion
        Assert.Equal(4L, vars.GetInt("FLAG", 20));
    }
}
