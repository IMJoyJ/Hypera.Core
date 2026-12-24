using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class ByRefTargetOpCodeTests
{
    // The unused LOCAL/ARG slots of the earlier functions are pruned, so the statics declared later move.
    private const string Erb = """
        @UNUSED
        RETURN

        @BUMP(TARGET_VAR)
        #DIM REF TARGET_VAR
        TARGET_VAR:0 += 1
        RETURN

        @NINE(A, B, C, D, E, F, G, H, LAST)
        #DIM A
        #DIM B
        #DIM C
        #DIM D
        #DIM E
        #DIM F
        #DIM G
        #DIM H
        #DIM REF LAST
        LAST:0 += A + H
        RETURN

        @MAIN
        #DIM SCALAR
        #DIM FIXED, 3
        #DIM DYN, 3
        #DIM FORM_CALL
        #DIM MANY
        #DIM FILL, 3
        #DIM INDEX
        #DIM DYNAMIC FRAME
        CALL BUMP(SCALAR)
        CALL NINE(1, 2, 3, 4, 5, 6, 7, 8, MANY)
        CALLFORM BU%"MP"%(FORM_CALL)
        CALL BUMP(FRAME)
        CALL BUMP(FIXED)
        INDEX = 2
        CALL NINE(10, 0, 0, 0, 0, 0, 0, 0, DYN)
        VARSET FILL, 5
        RESULTS = {SCALAR},{MANY},{FORM_CALL},{FRAME},{FIXED:0},{DYN:0},{FILL:INDEX}
        RETURN
        """;

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void StaticSlotsInByRefTargets_AreNamedByTheOpCodeAndFollowSlotRenumbering(BytecodeOptimizationProfile profile)
    {
        var options = new CompilerOptions { IgnoreUncalledFunction = false, OptimizationProfile = profile };
        CompilationResult compiled = CompilerTestHarness.CompileSingleErb(Erb, options: options);
        BytecodeModule module = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(compiled.Module));
        BytecodeVerifier.Verify(module);

        string[] targets = module.Instructions
            .Where(i => i.Op == OpCode.LoadByRefTarget)
            .Select(i => BytecodeAbi.UnpackByRefTarget(i.WideImmediate))
            .Where(t => t.Origin == VariableSlotOrigin.ModuleStatic)
            .Select(t => module.StaticVariables[t.SlotId].Name.Split('@')[0])
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["DYN", "FILL", "FIXED", "FORM_CALL", "MANY", "SCALAR"], targets);
        if (profile != BytecodeOptimizationProfile.DebugUnoptimized)
        {
            Assert.True(module.ModuleFlags.HasFlag(BytecodeModuleFlags.PrunedDefaultFunctionStatics));
        }

        var engine = new EmueraEngine(module, new CompilerMemoryVfs());
        engine.PushEntryFrame(module.Functions.First(f => f.Name == "MAIN"));
        EngineStepStatus status = engine.Step(100_000);

        Assert.True(status == EngineStepStatus.Completed, $"{status}: {engine.FaultException}");
        var vars = (VariableStore)engine.Variables!;
        Assert.True(vars.TryResolveSlot("RESULTS", out int results));
        Assert.Equal("1,9,1,1,1,10,5", vars.GetStr(results, [0]));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void ByRefWithConstantSubscript_KeepsItWhenItsSlotIsRenumbered(BytecodeOptimizationProfile profile)
    {
        // The unused LOCAL of the first function is pruned, so P moves and its by-reference target is rewritten.
        const string erb = """
            @UNUSED
            LOCAL = 1
            @MAIN
            #DIM PAD, 9
            #DIM P, 6
            #DIMS PARTS, 6
            SPLIT "1;2;3", ";", PARTS, P:3
            RESULTS = {P:0} {P:3} %PARTS:2%
            RETURN
            """;
        var options = new CompilerOptions { IgnoreUncalledFunction = false, OptimizationProfile = profile };
        BytecodeModule module = CompilerTestHarness.CompileSingleErb(erb, options: options).Module;
        var engine = new EmueraEngine(module, new CompilerMemoryVfs());
        engine.PushEntryFrame(module.Functions.First(f => f.Name == "MAIN"));

        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        var vars = (VariableStore)engine.Variables!;
        Assert.True(vars.TryResolveSlot("RESULTS", out int result));
        Assert.Equal("0 3 3", vars.GetStr(result, [0]));
    }

    [Theory]
    [InlineData(VariableSlotOrigin.FrameLocal)]
    [InlineData(VariableSlotOrigin.RefPassthrough)]
    public void Verify_RejectsByRefTargetNamingAMissingFrameLocalSlot(VariableSlotOrigin origin)
    {
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            Instructions =
            [
                Instruction.FromWideImmediate(OpCode.LoadByRefTarget, 0, BytecodeAbi.PackByRefTarget(9999, origin)),
                Instruction.Simple(OpCode.ReturnVoid),
            ],
            Functions = [new FunctionDescriptor(0, "SYSTEM_TITLE", 0, 2, 1, 1, false, null, EventDirectiveFlags.None, [], [])],
        };

        Assert.False(BytecodeVerifier.TryVerify(module, null, out string? error));
        Assert.Contains("9999", error);
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void ByRefWithRuntimeSubscript_LoadsItsSlotThroughTheSameOpCode(BytecodeOptimizationProfile profile)
    {
        const string erb = """
            @MAIN
            #DIM INDEX
            #DIM PICK, 3
            INDEX = 1
            VARSET PICK:INDEX, 4
            RESULTS = {PICK:2}
            RETURN
            """;
        var options = new CompilerOptions { IgnoreUncalledFunction = false, OptimizationProfile = profile };
        BytecodeModule module = CompilerTestHarness.CompileSingleErb(erb, options: options).Module;

        Assert.Contains(module.Instructions, i =>
            i.Op == OpCode.LoadByRefTarget
            && module.StaticVariables[BytecodeAbi.UnpackByRefTarget(i.WideImmediate).SlotId].Name.StartsWith("PICK", StringComparison.Ordinal));
        var engine = new EmueraEngine(module, new CompilerMemoryVfs());
        engine.PushEntryFrame(module.Functions.First(f => f.Name == "MAIN"));

        Assert.Equal(EngineStepStatus.Completed, engine.Step(100_000));
        var vars = (VariableStore)engine.Variables!;
        Assert.True(vars.TryResolveSlot("RESULTS", out int result));
        Assert.Equal("4", vars.GetStr(result, [0]));
    }
}
