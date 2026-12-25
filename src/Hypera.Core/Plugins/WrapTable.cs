using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Hypera.Bytecode;
using Hypera.Compiler;

namespace Hypera.Plugins;

internal static class LinkOpCode
{
    public const OpCode WrapSite = (OpCode)0xFF00;
    public const OpCode WrapEnter = (OpCode)0xFF01;
    public const OpCode WrapLeave = (OpCode)0xFF02;
}

internal static class WrapFrame
{
    public const int Value = 0;
    public const int BaseValue = 1;

    public const int Origin = 2;
    public const int OriginPc = 3;
    public const int Source = 4;
    public const int SourcePc = 5;
    public const int CatchPc = 6;
    public const int NamedBy = 7;
    public const int Entry = 8;
    public const int Depth = 9;
    public const int Flags = 10;
    public const int Arguments = 11;
    public const int ArgumentCount = 4;
    public const int Extra = Arguments + ArgumentCount;
    public const int Result = Extra + 1;

    public const int Text = 2;
    public const int ExtraText = 3;
    public const int Results = 4;

    public const long Jumped = 1;
    public const long Nested = 2;
    public const long InBase = 4;
    public const long BaseRan = 8;

    public const long NoValue = long.MinValue + 0x5EED;
    public const int EnteredPc = 1;
    public const int InstructionCount = 2;
}

internal sealed class WrapLayer
{
    public required WrapChain Chain { get; init; }

    public required int Index { get; init; }

    public required PluginUnit? Owner { get; init; }

    public required int HandlerId { get; init; }

    public required int FrameFunctionId { get; init; }

    public bool IsBase => Index == 0;
}

internal sealed class WrapChain
{
    public required string Target { get; init; }

    public required WrapKind Kind { get; init; }

    public int FunctionId { get; init; } = -1;

    public VariableValueKind? Returns { get; init; }

    public ImmutableArray<CallArgTag> CapturedTags { get; init; } = [];

    public bool CapturesArguments { get; init; }

    public ImmutableArray<WrapLayer> Layers { get; set; } = [];

    public WrapLayer Top => Layers[^1];

    public bool ReturnsText => Returns == VariableValueKind.Str;
}

internal sealed class WrapTable
{
    public static WrapTable None { get; } = new();

    public ImmutableArray<WrapChain> Chains { get; init; } = [];

    public ImmutableArray<WrapLayer> Layers { get; init; } = [];

    public int FirstFrameFunction { get; init; } = int.MaxValue;

    public IReadOnlyDictionary<string, int>? FunctionsByName { get; init; }

    public IReadOnlyDictionary<int, int> TopByFunction { get; init; } = ImmutableDictionary<int, int>.Empty;

    public IReadOnlyDictionary<string, WrapChain> Events { get; init; } = ImmutableDictionary<string, WrapChain>.Empty;

    public IReadOnlyDictionary<string, int> Sites { get; init; } = ImmutableDictionary<string, int>.Empty;

    public WrapLayer? LayerOf(int functionId)
    {
        int index = functionId - FirstFrameFunction;
        return (uint)index < (uint)Layers.Length ? Layers[index] : null;
    }

    public int TopOf(int functionId) => TopByFunction.TryGetValue(functionId, out int top) ? top : functionId;

    public ImmutableArray<Instruction> Weave(ImmutableArray<Instruction> source)
    {
        if (Chains.IsEmpty)
        {
            return source;
        }

        Instruction[]? woven = null;
        for (int pc = 0; pc < source.Length; pc++)
        {
            Instruction insn = Weave(source[pc], catches: pc > 0 && source[pc - 1].Op == OpCode.CatchEnter);
            if (insn == source[pc]
                || (source[pc].Op == OpCode.CallDynamic
                    && (source[pc].Immediate & BytecodeAbi.DynamicCallTryBit) == 0
                    && CallsAFixedName(source, pc)))
            {
                continue;
            }

            woven ??= source.ToArray();
            woven[pc] = insn;
        }

        return woven is null ? source : ImmutableCollectionsMarshal.AsImmutableArray(woven);
    }

    public Instruction Weave(Instruction insn, bool catches = false)
    {
        if (WrapTargets.TargetOf(in insn, catches) is { } target && Sites.TryGetValue(target, out int chain))
        {
            return Instruction.Simple(LinkOpCode.WrapSite, chain);
        }

        return insn.Op is OpCode.Call or OpCode.TryCall or OpCode.JumpFunc or OpCode.TryJumpFunc
            ? insn with { Immediate = TopOf(insn.Immediate) }
            : insn;
    }

    public bool IsSiteOf(WrapChain chain, ImmutableArray<Instruction> source, int pc) => chain.Kind switch
    {
        WrapKind.Function => source[pc].Op is OpCode.Call or OpCode.CallDynamic or OpCode.TryCall
            or OpCode.JumpFunc or OpCode.JumpFuncDynamic or OpCode.TryJumpFunc,
        WrapKind.Event => true,
        _ => Weave(source[pc], catches: pc > 0 && source[pc - 1].Op == OpCode.CatchEnter) is { Op: LinkOpCode.WrapSite } site
            && Chains[site.Immediate] == chain,
    };

    private static bool CallsAFixedName(ImmutableArray<Instruction> source, int pc)
    {
        ushort register = (ushort)(source[pc].Immediate & 0xFFFF);
        int at = pc - 1;
        while (at >= 0 && !BytecodePostLinkOptimizer.DefinesStrReg(source[at], register))
        {
            at--;
        }

        bool isOneOfSeveral = at > 0
            && OpCodeTraits.HasPcImmediate(source[at - 1].Op)
            && source[at - 1].Immediate > at
            && source[at - 1].Immediate <= pc;
        return at >= 0 && source[at].Op == OpCode.LoadStrConst && !isOneOfSeveral;
    }

    public WrapLayer? Find(string target, int owner)
    {
        foreach (WrapLayer layer in Layers)
        {
            if ((layer.Owner?.Index ?? -1) == owner && string.Equals(layer.Chain.Target, target, StringComparison.Ordinal))
            {
                return layer;
            }
        }

        return null;
    }
}
