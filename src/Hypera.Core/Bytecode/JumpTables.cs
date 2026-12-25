using System.Collections.Immutable;
using System.Numerics;

namespace Hypera.Bytecode;

/// <summary>
/// Dense contiguous integer jump table for <see cref="OpCode.JumpTable"/> (<c>Aux == 0</c>).
/// All target offsets (<see cref="DefaultRelPc"/> and <see cref="RelTargets"/>) are signed offsets
/// relative to the <see cref="OpCode.JumpTable"/> instruction PC itself (<c>targetPc = insnPc + relPc</c>).
/// </summary>
public sealed class DenseIntJumpTable(long minKey, int defaultRelPc, ImmutableArray<int> relTargets)
{
    public long MinKey { get; } = minKey;
    public int DefaultRelPc { get; } = defaultRelPc;
    public ImmutableArray<int> RelTargets { get; } = relTargets.IsDefault ? ImmutableArray<int>.Empty : relTargets;
    public int Count => RelTargets.Length;
    internal (int Min, int Max) TargetBounds { get; } = RelPcBounds.Of(relTargets);
}

/// <summary>
/// Sorted sparse integer jump table for <see cref="OpCode.JumpTable"/> (<c>Aux == 1</c>),
/// resolved via binary search over strictly ascending <see cref="Keys"/>.
/// All target offsets are relative to the <see cref="OpCode.JumpTable"/> instruction PC.
/// </summary>
public sealed class SparseIntJumpTable(int defaultRelPc, ImmutableArray<long> keys, ImmutableArray<int> relTargets)
{
    public int DefaultRelPc { get; } = defaultRelPc;
    public ImmutableArray<long> Keys { get; } = keys.IsDefault ? ImmutableArray<long>.Empty : keys;
    public ImmutableArray<int> RelTargets { get; } = relTargets.IsDefault ? ImmutableArray<int>.Empty : relTargets;
    public int Count => Keys.Length;
    internal (int Min, int Max) TargetBounds { get; } = RelPcBounds.Of(relTargets);
}

/// <summary>
/// Ordinal string jump table for <see cref="OpCode.JumpTableStr"/>.
/// Maintains a thread-safe lazy immutable open-addressing <see cref="StringComparison.Ordinal"/> hash table
/// published via <c>Volatile.Read</c> and <c>Interlocked.CompareExchange</c> so concurrent engine instances sharing a
/// <see cref="BytecodeModule"/> incur zero per-engine duplication and zero load-time build cost.
/// Hash codes are never serialized, preserving deterministic SHA-256 module fingerprints.
/// </summary>
public sealed class StringJumpTable(int defaultRelPc, ImmutableArray<int> stringConstantIndices, ImmutableArray<int> relTargets)
{
    private OrdinalHashTable? _hashTable;

    public int DefaultRelPc { get; } = defaultRelPc;
    public ImmutableArray<int> StringConstantIndices { get; } = stringConstantIndices.IsDefault
        ? ImmutableArray<int>.Empty
        : stringConstantIndices;
    public ImmutableArray<int> RelTargets { get; } = relTargets.IsDefault
        ? ImmutableArray<int>.Empty
        : relTargets;
    public int Count => StringConstantIndices.Length;
    internal (int Min, int Max) TargetBounds { get; } = RelPcBounds.Of(relTargets);

    /// <summary>
    /// Resolves <paramref name="key"/> using exact <see cref="StringComparison.Ordinal"/> equality,
    /// returning the matching relative PC offset or <see cref="DefaultRelPc"/> if absent.
    /// Empty string (<c>""</c>) is supported as a first-class key; empty hash slots use <see langword="null"/>.
    /// </summary>
    internal int LookupRelPc(string key, ImmutableArray<string> stringConstants)
    {
        key ??= string.Empty;

        OrdinalHashTable? table = Volatile.Read(ref _hashTable);
        if (table is null)
        {
            if (Count == 0 || RelTargets.IsEmpty)
            {
                return DefaultRelPc;
            }

            OrdinalHashTable created = BuildHashTable(stringConstants);
            table = Interlocked.CompareExchange(ref _hashTable, created, null) ?? created;
        }

        int hash = string.GetHashCode(key, StringComparison.Ordinal);
        Slot[] slots = table.Slots;
        int mask = table.Mask;
        int idx = hash & mask;

        while (true)
        {
            ref readonly Slot slot = ref slots[idx];
            string? slotKey = slot.Key;
            if (slotKey is null)
            {
                return DefaultRelPc;
            }

            if (slot.HashCode == hash && string.Equals(slotKey, key, StringComparison.Ordinal))
            {
                return slot.RelPc;
            }

            idx = (idx + 1) & mask;
        }
    }

    private OrdinalHashTable BuildHashTable(ImmutableArray<string> stringConstants)
    {
        int entryCount = Math.Min(StringConstantIndices.Length, RelTargets.Length);
        uint minSlots = checked((uint)entryCount * 2u);
        if (minSlots < 4u)
        {
            minSlots = 4u;
        }

        uint rounded = BitOperations.RoundUpToPowerOf2(minSlots);
        if (rounded == 0u || rounded > (uint)Array.MaxLength)
        {
            throw new InvalidDataException($"StringJumpTable capacity overflow for {entryCount} entries.");
        }

        int capacity = (int)rounded;
        var slots = new Slot[capacity];
        int mask = capacity - 1;
        int strConstCount = stringConstants.IsDefault ? 0 : stringConstants.Length;

        for (int i = 0; i < entryCount; i++)
        {
            int strIdx = StringConstantIndices[i];
            if ((uint)strIdx >= (uint)strConstCount)
            {
                continue;
            }

            string entryKey = stringConstants[strIdx] ?? string.Empty;
            int hash = string.GetHashCode(entryKey, StringComparison.Ordinal);
            int idx = hash & mask;
            bool duplicate = false;

            while (slots[idx].Key is not null)
            {
                if (slots[idx].HashCode == hash && string.Equals(slots[idx].Key, entryKey, StringComparison.Ordinal))
                {
                    duplicate = true;
                    break;
                }

                idx = (idx + 1) & mask;
            }

            if (!duplicate)
            {
                slots[idx] = new Slot(entryKey, hash, RelTargets[i]);
            }
        }

        return new OrdinalHashTable(slots);
    }

    private readonly record struct Slot(string? Key, int HashCode, int RelPc);

    private sealed class OrdinalHashTable(Slot[] slots)
    {
        public readonly Slot[] Slots = slots;
        public readonly int Mask = slots.Length - 1;
    }
}

internal static class RelPcBounds
{
    public static (int Min, int Max) Of(ImmutableArray<int> targets)
    {
        if (targets.IsDefaultOrEmpty)
        {
            return default;
        }

        int min = targets[0];
        int max = targets[0];
        foreach (int target in targets)
        {
            min = Math.Min(min, target);
            max = Math.Max(max, target);
        }

        return (min, max);
    }
}
