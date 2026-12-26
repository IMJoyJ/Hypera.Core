using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class PrintButtonColumnTests
{
    private static EmueraEngine CompileAndCreateEngine(
        string erbSource,
        RuntimeOptions? runtimeOptions = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erbSource);
        var compiler = new ErbProjectCompiler(CompilerOptions.Default);
        CompilationResult res = compiler.CompileProject(vfs, throwOnError: true);
        var engine = new EmueraEngine(res.Module, vfs, runtimeOptions ?? RuntimeOptions.Default)
        {
            DynamicEvaluator = new RuntimeDynamicCompiler(res.Module),
        };
        engine.PushEntryFrame(res.Module.Functions.First(f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        return engine;
    }

    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 32 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    [Fact]
    public void PrintButtonC_And_PrintButtonLC_IntValues_PadAsciiLabelsAndKeepSpacesNonClickable()
    {
        const string erb = """
@MAIN
PRINTBUTTONC "[1] A", 1
PRINTBUTTONLC "[2] B", 2
PRINTL
RETURN
""";

        var opts = new RuntimeOptions { PrintCLength = 10 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        // "[1] A" is 5 bytes -> 5 leading spaces; "[2] B" is 5 bytes -> 5 trailing spaces
        Assert.Equal(["     [1] A[2] B     "], engine.ConsoleBuffer.GetAllPlainTextLines());

        var ops = engine.CaptureSnapshot().Operations;
        Assert.Collection(
            ops,
            op =>
            {
                Assert.Equal(DisplayOperationKind.PrintTextSpan, op.Kind);
                Assert.Equal("     ", op.Text);
            },
            op =>
            {
                Assert.Equal(DisplayOperationKind.PrintButtonSpan, op.Kind);
                Assert.Equal("[1] A", op.Text);
                Assert.Equal(1L, op.ButtonIntValue);
                Assert.Null(op.ButtonStrValue);
            },
            op =>
            {
                Assert.Equal(DisplayOperationKind.PrintButtonSpan, op.Kind);
                Assert.Equal("[2] B", op.Text);
                Assert.Equal(2L, op.ButtonIntValue);
                Assert.Null(op.ButtonStrValue);
            },
            op =>
            {
                Assert.Equal(DisplayOperationKind.PrintTextSpan, op.Kind);
                Assert.Equal("     ", op.Text);
            },
            op =>
            {
                Assert.Equal(DisplayOperationKind.PrintTextSpan, op.Kind);
                Assert.Equal(string.Empty, op.Text);
            },
            op => Assert.Equal(DisplayOperationKind.NewLine, op.Kind));
    }

    [Fact]
    public void PrintButtonC_And_PrintButtonLC_StringValues_PadAndEmitStringButtonSpans()
    {
        const string erb = """
@MAIN
PRINTBUTTONC "YES", "yes_val"
PRINTBUTTONLC "NO", "no_val"
PRINTL
RETURN
""";

        var opts = new RuntimeOptions { PrintCLength = 8 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        // "YES" (3 bytes) -> 5 leading spaces; "NO" (2 bytes) -> 6 trailing spaces
        Assert.Equal(["     YESNO      "], engine.ConsoleBuffer.GetAllPlainTextLines());

        var buttonOps = engine.CaptureSnapshot().Operations
            .Where(static o => o.Kind == DisplayOperationKind.PrintButtonSpan)
            .ToList();
        Assert.Equal(2, buttonOps.Count);
        Assert.Equal("YES", buttonOps[0].Text);
        Assert.Null(buttonOps[0].ButtonIntValue);
        Assert.Equal("yes_val", buttonOps[0].ButtonStrValue);
        Assert.Equal("NO", buttonOps[1].Text);
        Assert.Null(buttonOps[1].ButtonIntValue);
        Assert.Equal("no_val", buttonOps[1].ButtonStrValue);
    }

    [Fact]
    public void PlainPrintButton_DoesNotAddColumnPadding()
    {
        const string erb = """
@MAIN
PRINTBUTTON "A", 1
PRINTBUTTON "B", "b"
PRINTL
RETURN
""";

        var opts = new RuntimeOptions { PrintCLength = 12 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(["AB"], engine.ConsoleBuffer.GetAllPlainTextLines());

        var ops = engine.CaptureSnapshot().Operations;
        Assert.DoesNotContain(ops, static o => o.Kind == DisplayOperationKind.PrintTextSpan && !string.IsNullOrEmpty(o.Text));
        Assert.Equal(2, ops.Count(static o => o.Kind == DisplayOperationKind.PrintButtonSpan));
    }

    [Fact]
    public void PrintButtonColumn_PadsFullWidthCjkLabelsUsingShiftJisWidth()
    {
        const string erb = """
@MAIN
PRINTBUTTONC "漢字", 10
PRINTBUTTONLC "かな", 20
PRINTL
RETURN
""";

        // Each CJK char is 2 bytes in Shift-JIS -> "漢字" = 4 bytes, "かな" = 4 bytes
        var opts = new RuntimeOptions { PrintCLength = 10 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(["      漢字かな      "], engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void PrintButtonColumn_ClampsPaddingToZero_WhenLabelEqualsOrExceedsPrintCLength()
    {
        const string erb = """
@MAIN
PRINTBUTTONC "123456", 1
PRINTBUTTONLC "1234567890", 2
PRINTL
RETURN
""";

        var opts = new RuntimeOptions { PrintCLength = 6 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(["1234561234567890"], engine.ConsoleBuffer.GetAllPlainTextLines());

        var ops = engine.CaptureSnapshot().Operations;
        Assert.DoesNotContain(ops, static o => o.Kind == DisplayOperationKind.PrintTextSpan && !string.IsNullOrEmpty(o.Text));
    }

    [Fact]
    public void PrintButtonColumn_StripsNewlinesBeforeMeasuringWidth()
    {
        const string erb = """
@MAIN
LOCALS = %"A" + "\n" + "B"%
PRINTBUTTONC LOCALS, 1
PRINTL
RETURN
""";

        // After stripping '\n', "AB" is 2 bytes -> 4 leading spaces for PrintCLength = 6
        var opts = new RuntimeOptions { PrintCLength = 6 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(["    AB"], engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void PrintButtonColumn_SupportsIntAndStringButtonInputSubmission()
    {
        const string erb = """
@MAIN
PRINTBUTTONC "[42] IntOpt", 42
PRINTBUTTONLC "[99] Other", 99
BINPUT
FLAG:0 = RESULT
PRINTBUTTONC "Alpha", "alpha_cmd"
PRINTBUTTONLC "Beta", "beta_cmd"
BINPUTS
SAVESTR:0 = %RESULTS%
RETURN
""";

        var opts = new RuntimeOptions { PrintCLength = 14 };
        using EmueraEngine engine = CompileAndCreateEngine(erb, opts);

        // First input: integer button from PRINTBUTTONC
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 42));

        // Second input: string button from PRINTBUTTONLC
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, StringValue: "beta_cmd"));

        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(42L, engine.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal("beta_cmd", engine.FastVariables.GetStr("SAVESTR", 0));
    }
}
