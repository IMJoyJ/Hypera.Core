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
    /// <summary>Everything in v6.0 is baseline, so the tables are empty.</summary>
    public static FeatureTable Current { get; } = new(
        FrozenDictionary<BuiltinInstructionKind, string>.Empty,
        FrozenDictionary<BuiltinMethodKind, string>.Empty,
        FrozenDictionary<OpCode, string>.Empty);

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
