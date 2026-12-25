using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Hypera.Bytecode;
using Hypera.Runtime;

namespace Hypera.Plugins;

internal sealed class WaysIn
{
    private const int Caller = -1;

    private readonly Dictionary<int, (int First, int Last)> _sources = [];

    public WaysIn(CodeSegment code, ImmutableArray<FunctionDescriptor> functions)
    {
        foreach (FunctionDescriptor function in functions)
        {
            Add(function.EntryPc, Caller);
        }

        for (int pc = 0; pc < code.Instructions.Length; pc++)
        {
            Instruction insn = code.Instructions[pc];
            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                Add(insn.Immediate, pc);
            }
            else if (OpCodeTraits.IsJumpTable(insn.Op))
            {
                (int otherwise, ImmutableArray<int> targets) = TableOf(code, insn);
                Add(pc + otherwise, pc);
                foreach (int target in targets)
                {
                    Add(pc + target, pc);
                }
            }
        }
    }

    public bool LeadInto(int first, int last)
    {
        for (int pc = first; pc <= last; pc++)
        {
            if (_sources.TryGetValue(pc, out (int First, int Last) from) && (from.First < first || from.Last > last))
            {
                return true;
            }
        }

        return false;
    }

    private void Add(int target, int source)
    {
        ref (int First, int Last) from = ref CollectionsMarshal.GetValueRefOrAddDefault(_sources, target, out bool isKnown);
        from = isKnown ? (Math.Min(from.First, source), Math.Max(from.Last, source)) : (source, source);
    }

    private static (int Otherwise, ImmutableArray<int> Targets) TableOf(CodeSegment code, Instruction insn)
    {
        if (insn.Op == OpCode.JumpTableStr)
        {
            StringJumpTable texts = code.StringJumpTables[insn.Immediate];
            return (texts.DefaultRelPc, texts.RelTargets);
        }

        if (insn.Aux == 0)
        {
            DenseIntJumpTable dense = code.DenseIntJumpTables[insn.Immediate];
            return (dense.DefaultRelPc, dense.RelTargets);
        }

        SparseIntJumpTable sparse = code.SparseIntJumpTables[insn.Immediate];
        return (sparse.DefaultRelPc, sparse.RelTargets);
    }
}
