using System;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests;

public sealed class UnimplementedOpCodeTests
{
    [Fact]
    public void Run_CallExtension_FaultsWithNotSupported()
    {
        const OpCode op = OpCode.CallExtension;
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            ExtensionImports = [new ExtensionImport(new ExtensionSignature("FADE", ExtensionValueKind.None, [], false), true)],
            Instructions = [Instruction.Simple(op), Instruction.Simple(OpCode.ReturnVoid)],
            Functions = [new FunctionDescriptor(0, "SYSTEM_TITLE", 0, 2, 1, 1, false, null, EventDirectiveFlags.None, [], [])],
        };
        BytecodeVerifier.Verify(module);
        using var engine = new EmueraEngine(module, new CompilerMemoryVfs());

        engine.PushEntryFrame(module.Functions[0]);
        EngineStepStatus status = engine.Step(10);

        Assert.Equal(EngineStepStatus.Faulted, status);
        NotSupportedException fault = Assert.IsType<NotSupportedException>(engine.FaultException);
        Assert.Contains(op.ToString(), fault.Message);
    }

    [Theory]
    [InlineData(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.HPR_OVERLAY)]
    [InlineData(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.HPR_TEXT_OUTLINE)]
    [InlineData(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.HPR_TEXT_BGCOLOR)]
    [InlineData(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.HPR_LAYER_TRANSFORM)]
    [InlineData(OpCode.BuiltinInstruction, (int)BuiltinInstructionKind.HPR_AUDIO_FADE)]
    [InlineData(OpCode.BuiltinCallInt, (int)BuiltinMethodKind.HPR_HASINSTR)]
    [InlineData(OpCode.BuiltinCallInt, (int)BuiltinMethodKind.HPR_AUDIO_STATE)]
    public void Run_ReservedBuiltin_FaultsWithNotSupported(OpCode op, int kind)
    {
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            Instructions = [Instruction.Reg4(op, 0, 0, 0, 0, kind), Instruction.Simple(OpCode.ReturnVoid)],
            Functions = [new FunctionDescriptor(0, "SYSTEM_TITLE", 0, 2, 1, 1, false, null, EventDirectiveFlags.None, [], [])],
        };
        BytecodeVerifier.Verify(module);
        using var engine = new EmueraEngine(module, new CompilerMemoryVfs());

        engine.PushEntryFrame(module.Functions[0]);

        Assert.Equal(EngineStepStatus.Faulted, engine.Step(10));
        Assert.Contains("is not implemented yet", Assert.IsType<NotSupportedException>(engine.FaultException).Message);
    }
}
