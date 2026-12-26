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

    [Theory]
    [InlineData(InputHitTestSlots.MouseButtonLeft, true, 1)]
    [InlineData(InputHitTestSlots.MouseButtonRight, true, 2)]
    [InlineData(InputHitTestSlots.MouseButtonMiddle, true, 3)]
    [InlineData(1, true, 1)]
    [InlineData(2, true, 2)]
    [InlineData(3, true, 3)]
    [InlineData(4, true, 3)]
    [InlineData(0, true, 1)]
    [InlineData(0, false, 0)]
    [InlineData(InputHitTestSlots.MouseButtonX1, true, 0)]
    [InlineData(InputHitTestSlots.MouseButtonX2, true, 0)]
    [InlineData(InputHitTestSlots.MouseButtonX1, false, 0)]
    [InlineData(InputHitTestSlots.MouseButtonX2, false, 0)]
    public void ToMouseExtendedButtonCode_MapsLeftRightMiddleAndRejectsXButtons(
        int raw,
        bool defaultToLeft,
        int expected)
    {
        Assert.Equal(expected, InputHitTestSlots.ToMouseExtendedButtonCode(raw, defaultToLeft));
    }

    [Fact]
    public void InputMouseKey_WritesEmuEraResult0To6Slots_ForCbgHitOpaqueBlackHitMissKeyboardAndTimeout()
    {
        const string erb = """
            @MAIN
            INPUTMOUSEKEY
            FLAG:0 = RESULT:0
            FLAG:1 = RESULT:1
            FLAG:2 = RESULT:2
            FLAG:3 = RESULT:3
            FLAG:4 = RESULT:4
            FLAG:5 = RESULT:5
            FLAG:6 = RESULT:6
            FLAG:7 = MOUSEX()
            FLAG:8 = MOUSEY()

            INPUTMOUSEKEY
            FLAG:10 = RESULT:0
            FLAG:11 = RESULT:1
            FLAG:12 = RESULT:2
            FLAG:13 = RESULT:3
            FLAG:14 = RESULT:4
            FLAG:15 = RESULT:5
            FLAG:16 = RESULT:6

            INPUTMOUSEKEY
            FLAG:20 = RESULT:0
            FLAG:21 = RESULT:1
            FLAG:22 = RESULT:4

            INPUTMOUSEKEY
            FLAG:30 = RESULT:0
            FLAG:31 = RESULT:1
            SAVESTR:0 = %RESULTS%

            INPUTMOUSEKEY 1000
            FLAG:40 = RESULT:0
            RETURN
            """;

        using EmueraEngine engine = CompileAndCreateEngine(
            erb,
            RuntimeOptions.Default with { WindowY = 600 });

        // 1. Right-click with CBG button-map color, clicked int button, and HTML srcm color
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Equal(InputRequestKind.MouseClick, engine.PendingInputRequest!.Kind);

        var hitCbg = new InputHitTestSlots(
            HasHitColor: true,
            Result3PrimaryColor: 0x123456,
            Result4SecondaryColor: 0x654321, // CBGSETBMAPG
            Result6HoverOrAuxColor: 0x123456, // HTML <img srcm>
            LogicalX: 250,
            LogicalY: 180,
            MouseButton: InputHitTestSlots.MouseButtonRight);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId, IntValue: 42, HitTest: hitCbg));

        // 2. XButton1 click with CBG miss (HasHitColor: false) -> RESULT:4 must be -1
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        var missHit = new InputHitTestSlots(
            HasHitColor: false,
            Result3PrimaryColor: -1,
            Result4SecondaryColor: -1,
            Result6HoverOrAuxColor: 0,
            LogicalX: 100,
            LogicalY: 550,
            MouseButton: InputHitTestSlots.MouseButtonX1);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, HitTest: missHit));

        // 3. XButton2 click with opaque black CBG hit (0x000000) -> RESULT:4 must preserve 0 (not -1)
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        var blackCbgHit = new InputHitTestSlots(
            HasHitColor: true,
            Result3PrimaryColor: -1,
            Result4SecondaryColor: 0x000000,
            Result6HoverOrAuxColor: 0,
            LogicalX: 12,
            LogicalY: 34,
            MouseButton: InputHitTestSlots.MouseButtonX2);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, HitTest: blackCbgHit));

        // 4. Keyboard press (RESULT:0 == 3)
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 65, StringValue: "A"));

        // 5. Timeout (RESULT:0 == 4)
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IsTimeout: true));

        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore vars = engine.FastVariables!;
        // 1. CBG hit assertions
        Assert.Equal(1L, vars.GetInt("FLAG", 0));
        Assert.Equal(InputHitTestSlots.MouseButtonRight, vars.GetInt("FLAG", 1));
        Assert.Equal(250L, vars.GetInt("FLAG", 2));      // RESULT:2 == LogicalX
        Assert.Equal(-420L, vars.GetInt("FLAG", 3));     // RESULT:3 == LogicalY - LogicalHeight (180 - 600)
        Assert.Equal(0x654321L, vars.GetInt("FLAG", 4)); // RESULT:4 == CBG button-map color
        Assert.Equal(42L, vars.GetInt("FLAG", 5));       // RESULT:5 == clicked int button value
        Assert.Equal(0x123456L, vars.GetInt("FLAG", 6)); // RESULT:6 == HTML <img srcm> color
        Assert.Equal(250L, vars.GetInt("FLAG", 7));      // MOUSEX()
        Assert.Equal(-420L, vars.GetInt("FLAG", 8));     // MOUSEY() == 180 - 600

        // 2. CBG miss + XButton1 assertions
        Assert.Equal(1L, vars.GetInt("FLAG", 10));
        Assert.Equal(InputHitTestSlots.MouseButtonX1, vars.GetInt("FLAG", 11));
        Assert.Equal(100L, vars.GetInt("FLAG", 12));     // RESULT:2 == LogicalX
        Assert.Equal(-50L, vars.GetInt("FLAG", 13));     // RESULT:3 == 550 - 600
        Assert.Equal(-1L, vars.GetInt("FLAG", 14));      // RESULT:4 == -1 on CBG miss
        Assert.Equal(0L, vars.GetInt("FLAG", 15));       // RESULT:5 == 0 when no button clicked
        Assert.Equal(0L, vars.GetInt("FLAG", 16));       // RESULT:6 == 0

        // 3. Opaque black CBG hit + XButton2 assertions
        Assert.Equal(1L, vars.GetInt("FLAG", 20));
        Assert.Equal(InputHitTestSlots.MouseButtonX2, vars.GetInt("FLAG", 21));
        Assert.Equal(0L, vars.GetInt("FLAG", 22));       // RESULT:4 == 0x000000 preserved

        // 4. Keyboard assertions
        Assert.Equal(3L, vars.GetInt("FLAG", 30));
        Assert.Equal(65L, vars.GetInt("FLAG", 31));
        Assert.Equal("A", vars.GetStr("SAVESTR", 0));

        // 5. Timeout assertion
        Assert.Equal(4L, vars.GetInt("FLAG", 40));
    }

    [Theory]
    [InlineData(InputHitTestSlots.MouseButtonLeft)]
    [InlineData(InputHitTestSlots.MouseButtonRight)]
    [InlineData(InputHitTestSlots.MouseButtonMiddle)]
    [InlineData(InputHitTestSlots.MouseButtonX1)]
    [InlineData(InputHitTestSlots.MouseButtonX2)]
    public void InputMouseKey_PreservesAllFiveWinFormsBitflags(int mouseButton)
    {
        const string erb = """
            @MAIN
            INPUTMOUSEKEY
            FLAG:0 = RESULT:0
            FLAG:1 = RESULT:1
            RETURN
            """;

        using EmueraEngine engine = CompileAndCreateEngine(erb);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        var hit = new InputHitTestSlots(false, -1, -1, 0, 10, 20, MouseButton: mouseButton);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, HitTest: hit));
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(1L, engine.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal(mouseButton, engine.FastVariables.GetInt("FLAG", 1));
    }

    [Fact]
    public void MouseExtended_TInputAndBInput_WriteSmallCodes123ForWinFormsBitflags_AndRejectXButtons()
    {
        const string erb = """
            @MAIN
            TINPUT 5000, 99, 0, "", 1
            FLAG:0 = RESULT:0
            FLAG:1 = RESULT:1

            TINPUT 5000, 88, 0, "", 1
            FLAG:2 = RESULT:0
            FLAG:3 = RESULT:1

            PRINTBUTTON "[10] Confirm", 10
            PRINTL
            BINPUT 0, 1
            FLAG:4 = RESULT:0
            FLAG:5 = RESULT:1
            RETURN
            """;

        using EmueraEngine engine = CompileAndCreateEngine(erb);

        // 1. TINPUT MouseExtended: XButton1 and XButton2 must be rejected (engine stays WaitingInput)
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        long gen1 = engine.PendingInputRequest!.GenerationId;

        engine.SubmitInput(new InputResponse(
            gen1,
            IntValue: 10,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: InputHitTestSlots.MouseButtonX1)));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        engine.SubmitInput(new InputResponse(
            gen1,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: InputHitTestSlots.MouseButtonX2)));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        // Left WinForms bitflag -> RESULT:1 == 1
        engine.SubmitInput(new InputResponse(
            gen1,
            IntValue: 42,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: InputHitTestSlots.MouseButtonLeft)));

        // 2. TINPUT MouseExtended: Right WinForms bitflag on empty area -> RESULT:0 == 88, RESULT:1 == 2
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(
            engine.PendingInputRequest!.GenerationId,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: InputHitTestSlots.MouseButtonRight)));

        // 3. BINPUT MouseExtended: XButton1 rejected, Middle WinForms bitflag on active button [10] -> RESULT:1 == 3
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        long gen3 = engine.PendingInputRequest!.GenerationId;

        engine.SubmitInput(new InputResponse(
            gen3,
            IntValue: 10,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: InputHitTestSlots.MouseButtonX1)));
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        engine.SubmitInput(new InputResponse(
            gen3,
            IntValue: 10,
            HitTest: new InputHitTestSlots(false, -1, -1, -1, 10, 10, MouseButton: InputHitTestSlots.MouseButtonMiddle)));

        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(42L, vars.GetInt("FLAG", 0));
        Assert.Equal(1L, vars.GetInt("FLAG", 1));
        Assert.Equal(88L, vars.GetInt("FLAG", 2));
        Assert.Equal(2L, vars.GetInt("FLAG", 3));
        Assert.Equal(10L, vars.GetInt("FLAG", 4));
        Assert.Equal(3L, vars.GetInt("FLAG", 5));
    }
}
