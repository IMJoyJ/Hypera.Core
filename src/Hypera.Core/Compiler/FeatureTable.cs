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
        Range(BuiltinInstructionKind.HPR_CALL_BASE, BuiltinInstructionKind.HPR_CALL_BASE_AS, BytecodeFeatures.PluginWraps)
            .Concat(Range(BuiltinInstructionKind.HPR_TASK_WAIT, BuiltinInstructionKind.HPR_STORE_LIST, BytecodeFeatures.PluginTasks))
            .Concat(Range(BuiltinInstructionKind.HPR_PRINT_STREAM, BuiltinInstructionKind.HPR_PRINT_STREAM_END, BytecodeFeatures.PrintStream))
            .Append(new(BuiltinInstructionKind.HPR_AUDIO_PLAY, BytecodeFeatures.AudioData))
            .ToFrozenDictionary(),
        Range(BuiltinMethodKind.HPR_CFG_GET, BuiltinMethodKind.HPR_CFG_GETS, BytecodeFeatures.PluginConfig)
            .Concat(Range(BuiltinMethodKind.HPR_HTTP, BuiltinMethodKind.HPR_TASK_ERROR, BytecodeFeatures.PluginTasks))
            .Concat(Range(BuiltinMethodKind.HPR_JSON_GET, BuiltinMethodKind.HPR_HMAC, BytecodeFeatures.TextLibrary))
            .ToFrozenDictionary(),
        new Dictionary<OpCode, string> { [OpCode.CallBase] = BytecodeFeatures.PluginWraps }.ToFrozenDictionary());

    private static readonly FrozenSet<string> PluginOnly =
        new[] { BytecodeFeatures.PluginWraps, BytecodeFeatures.PluginTasks, BytecodeFeatures.PluginConfig }.ToFrozenSet(StringComparer.Ordinal);

    public bool IsPluginOnly(BuiltinInstructionKind kind) => Instructions.TryGetValue(kind, out string? feature) && PluginOnly.Contains(feature);

    public bool IsPluginOnly(BuiltinMethodKind kind) => Methods.TryGetValue(kind, out string? feature) && PluginOnly.Contains(feature);

    private static IEnumerable<KeyValuePair<TKind, string>> Range<TKind>(TKind first, TKind last, string feature)
        where TKind : struct, Enum =>
        Enum.GetValues<TKind>()
            .Where(kind => Comparer<TKind>.Default.Compare(kind, first) >= 0 && Comparer<TKind>.Default.Compare(kind, last) <= 0)
            .Select(kind => KeyValuePair.Create(kind, feature));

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
