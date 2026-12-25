using System.Collections.Frozen;
using System.Collections.Immutable;
using Hypera.Bytecode;

namespace Hypera.Compiler;

/// <summary>
/// Names the engine feature behind every instruction, function and opcode that came after the v6.0 baseline,
/// so that <see cref="BytecodeModule.RequiredFeatures"/> follows from what a module actually uses.
/// </summary>
internal sealed record FeatureTable(
    FrozenDictionary<BuiltinInstructionKind, string> Instructions,
    FrozenDictionary<BuiltinMethodKind, string> Methods,
    FrozenDictionary<OpCode, string> OpCodes)
{
    public static FeatureTable Current { get; } = new(
        new Dictionary<BuiltinInstructionKind, string>
        {
            [BuiltinInstructionKind.HPR_CALL_BASE] = BytecodeFeatures.PluginWraps,
            [BuiltinInstructionKind.HPR_CALL_BASE_AS] = BytecodeFeatures.PluginWraps,
        }.ToFrozenDictionary(),
        FrozenDictionary<BuiltinMethodKind, string>.Empty,
        new Dictionary<OpCode, string> { [OpCode.CallBase] = BytecodeFeatures.PluginWraps }.ToFrozenDictionary());

    public ImmutableArray<string> Derive(ImmutableArray<Instruction> code)
    {
        var features = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Instruction insn in code)
        {
            if (OpCodes.TryGetValue(insn.Op, out string? feature))
            {
                features.Add(feature);
            }

            if (insn.Op == OpCode.BuiltinInstruction && Instructions.TryGetValue((BuiltinInstructionKind)insn.Immediate, out feature))
            {
                features.Add(feature);
            }
            else if (insn.Op is OpCode.BuiltinCallInt or OpCode.BuiltinCallStr && Methods.TryGetValue((BuiltinMethodKind)insn.Immediate, out feature))
            {
                features.Add(feature);
            }
        }

        return [.. features];
    }
}
