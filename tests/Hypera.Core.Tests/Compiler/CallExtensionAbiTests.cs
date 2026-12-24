using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class CallExtensionAbiTests
{
    private static readonly ExtensionImport Fade =
        new(new ExtensionSignature("FADE", ExtensionValueKind.None, [new(ExtensionValueKind.Int, false)], false), true);

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized, 2)]
    [InlineData(BytecodeOptimizationProfile.Release, 2)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized, 9)]
    [InlineData(BytecodeOptimizationProfile.Release, 9)]
    public void Optimizer_KeepsTheArgumentWindowOfCallExtensionLikeThatOfCall(BytecodeOptimizationProfile profile, int argCount)
    {
        Instruction[] call = Optimize(OpCode.Call, profile, argCount);
        Instruction[] extension = Optimize(OpCode.CallExtension, profile, argCount);

        Assert.Equal(call.Select(i => i.Op == OpCode.Call ? i with { Op = OpCode.CallExtension } : i), extension);
        // The IF around an argument load stays, the IF around a register that is not passed goes.
        Assert.Contains(extension, i => i.Op == OpCode.LoadStrConst);
        Assert.DoesNotContain(extension, i => i.Op == OpCode.LoadIntImm && i.Immediate == UnusedMarker);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(2, 1, true)]
    [InlineData(1, 1, false)]
    [InlineData(1, -1, false)]
    public void Verify_ChecksTheImportIndexAndNotAFunctionId(int importCount, int importIndex, bool valid)
    {
        // The module has one function, so reading the index as a function id gives other answers.
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            ExtensionImports = [.. Enumerable.Repeat(Fade, importCount)],
            Instructions = [Instruction.Reg4(OpCode.CallExtension, 0, 0, 0, 0, importIndex), Instruction.Simple(OpCode.ReturnVoid)],
            Functions = [new FunctionDescriptor(0, "SYSTEM_TITLE", 0, 2, 1, 1, false, null, EventDirectiveFlags.None, [], [])],
        };

        Assert.Equal(valid, BytecodeVerifier.TryVerify(module, null, out _));
    }

    [Fact]
    public void Verify_ChecksTheArgumentRegistersOfCallExtension()
    {
        ushort aux = BytecodeAbi.PackUserCallAux([CallArgTag.Int, CallArgTag.Int], false, false);
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            ExtensionImports = [Fade],
            Instructions = [Instruction.Reg4(OpCode.CallExtension, 0, 0, 0, 2, 0, aux), Instruction.Simple(OpCode.ReturnVoid)],
            Functions = [new FunctionDescriptor(0, "SYSTEM_TITLE", 0, 2, 1, 1, false, null, EventDirectiveFlags.None, [], [])],
        };

        Assert.False(BytecodeVerifier.TryVerify(module, null, out _));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugUnoptimized)]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void PostLink_CarriesImportsFeaturesAndFunctionAttributes(BytecodeOptimizationProfile profile)
    {
        var raw = new CompilerOptions { IgnoreUncalledFunction = false, OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized };
        CompilationResult compiled = CompilerTestHarness.CompileSingleErb("@MAIN\n#DIM A\nA = 1\nRETURN\n@OTHER\nRETURN\n", options: raw);
        BytecodeModule source = compiled.Module;
        ExtensionImport unused = Fade with { IsUsed = false };

        BytecodeModule module = BytecodePostLinkOptimizer.BuildOptimizedModule(
            raw with { OptimizationProfile = profile },
            CompilerExternalContext.Empty,
            compiled.Symbols,
            new DiagnosticBag(),
            source.Instructions,
            source.IntConstants,
            source.StringConstants,
            [.. source.Functions.Select(f => f with { Attributes = FunctionAttributes.Exported })],
            source.EventGroups,
            source.StaticVariables,
            source.DefinedMacros,
            source.SourceMap,
            extensionImports: [unused, Fade],
            requiredFeatures: ["plugin.test"]);

        Assert.Equal(new[] { unused, Fade }, module.ExtensionImports.AsEnumerable());
        Assert.Equal(new[] { "plugin.test" }, module.RequiredFeatures.AsEnumerable());
        Assert.All(module.Functions, f => Assert.Equal(FunctionAttributes.Exported, f.Attributes));
    }

    [Theory]
    [InlineData(BytecodeOptimizationProfile.DebugOptimized)]
    [InlineData(BytecodeOptimizationProfile.Release)]
    public void PostLink_KeepsTheArgumentArraysOfFunctionsAPluginCouldCall(BytecodeOptimizationProfile profile)
    {
        var raw = new CompilerOptions { IgnoreUncalledFunction = false, OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized };

        Assert.DoesNotContain("ARG@OTHER", StaticNames(OpCode.Call));
        Assert.Contains("ARG@OTHER", StaticNames(OpCode.CallExtension));

        // Compiles a game, removes OTHER's read of ARG as an optimization might, so that only callers keep the
        // array alive, and links it with the only call replaced by the given operation.
        string[] StaticNames(OpCode op)
        {
            CompilationResult compiled = CompilerTestHarness.CompileSingleErb("@MAIN\nCALL OTHER, 5\nRETURN\n@OTHER\nLOCAL = ARG\nRETURN\n", options: raw);
            BytecodeModule source = compiled.Module;
            FunctionDescriptor other = source.Functions.First(f => f.Name == "OTHER");
            Instruction[] code = [.. source.Instructions];
            for (int pc = other.EntryPc; pc < other.EntryPc + other.InstructionCount; pc++)
            {
                code[pc] = code[pc].Op == OpCode.ReturnVoid ? code[pc] : Instruction.Simple(OpCode.Nop);
            }

            return [.. BytecodePostLinkOptimizer.BuildOptimizedModule(
                raw with { OptimizationProfile = profile },
                CompilerExternalContext.Empty,
                compiled.Symbols,
                new DiagnosticBag(),
                [.. code.Select(i => i.Op == OpCode.Call && op != OpCode.Call ? i with { Op = op, Immediate = 0 } : i)],
                source.IntConstants,
                source.StringConstants,
                source.Functions,
                source.EventGroups,
                source.StaticVariables,
                source.DefinedMacros,
                source.SourceMap,
                extensionImports: [Fade]).StaticVariables.Select(v => v.Name)];
        }
    }

    private const int UnusedMarker = 9999;

    // Loads the arguments (the last one a string), calls, and returns. Above seven arguments the tags are spilled.
    // The string load and a load of an unused register each sit alone in an IF, which dead code removal
    // drops only when the register is not read later.
    private static Instruction[] Optimize(OpCode op, BytecodeOptimizationProfile profile, int argCount)
    {
        var symbols = new SymbolTable(new CompilerOptions { OptimizationProfile = profile });
        var module = new ModuleEmitBuilder(symbols);
        var tags = new CallArgTag[argCount];
        for (int i = 0; i < argCount; i++)
        {
            bool isStr = i == argCount - 1;
            tags[i] = isStr ? CallArgTag.Str : CallArgTag.Int;
            if (isStr)
            {
                EmitInIf(module, Instruction.Reg1(OpCode.LoadStrConst, (ushort)i, module.InternString("x")), condition: (ushort)(argCount * 2));
                EmitInIf(module, Instruction.Reg1(OpCode.LoadIntImm, (ushort)((argCount * 2) + 1), UnusedMarker), condition: (ushort)(argCount * 2));
            }
            else
            {
                module.Emit(Instruction.Reg1(OpCode.LoadIntImm, (ushort)i, 100 + i));
            }
            if (argCount > BytecodeAbi.MaxInlineUserCallArgs)
            {
                module.Emit(Instruction.Reg1(OpCode.LoadIntImm, (ushort)(argCount + i), (int)tags[i]));
            }
        }

        ushort aux = BytecodeAbi.PackUserCallAux(tags, expectsStringReturn: false, isMethodCall: false);
        module.Emit(Instruction.Reg4(op, 0, 0, 0, (ushort)argCount, 0, aux));
        module.Emit(Instruction.Simple(OpCode.ReturnVoid));
        var fn = new UserFunctionSymbol
        {
            FunctionId = 0,
            Name = "MAIN",
            HeaderSpan = default,
            FilePath = "",
            DefinitionOrder = 0,
            IsEvent = false,
            IsSystem = false,
            DollarLabels = [],
        };

        BytecodeCfgOptimizer.OptimizeFunction(module, fn, [], [], (ushort)((argCount * 2) + 2), (ushort)argCount);
        return [.. module.ToInstructionArray()];
    }

    private static void EmitInIf(ModuleEmitBuilder module, Instruction body, ushort condition)
    {
        module.Emit(Instruction.Reg1(OpCode.JumpIfFalse, condition, module.CurrentPc + 2));
        module.Emit(body);
    }
}
