using Hypera.Persistence;
using Hypera.Localization;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;

using Hypera.Plugins;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    // -------------------------------------------------------------------------
    // IVariableStore Implementation
    // -------------------------------------------------------------------------

    public bool TryResolveExistingSlot(string name, out int slotId)
    {
        if (string.IsNullOrEmpty(name))
        {
            slotId = -1;
            return false;
        }

        if (_localNameToSlot.TryGetValue(name, out slotId))
        {
            return true;
        }

        if (_module is not null && _module.TryResolveStaticSlotId(name, out slotId))
        {
            return true;
        }

        slotId = -1;
        return false;
    }

    internal bool TryResolveLocalSlot(string name, out int slotId)
    {
        if (string.IsNullOrEmpty(name))
        {
            slotId = -1;
            return false;
        }

        return _localNameToSlot.TryGetValue(name, out slotId);
    }

    internal bool TryMatchDefaultFunctionStatic(string name, out VariableValueKind valueKind, out int defaultSize)
    {
        valueKind = default;
        defaultSize = 0;

        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        int atIdx = name.IndexOf('@');
        if (atIdx <= 0 || atIdx + 1 >= name.Length)
        {
            return false;
        }

        ReadOnlySpan<char> prefix = name.AsSpan(0, atIdx);
        int number = prefix.IndexOf('~');
        if (number > 0)
        {
            prefix = prefix[..number];
        }

        StringComparison prefixCmp = _compilerOptions.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        PluginUnit? owner = _module?.Linked?.OwnerOfFunctionStatic(name);
        FunctionStaticDefaultSizes defaults = owner?.Package.Module.DefaultFunctionStaticSizes
            ?? _module?.DefaultFunctionStaticSizes
            ?? FunctionStaticDefaultSizes.Default;

        if (prefix.Equals("LOCAL", prefixCmp))
        {
            valueKind = VariableValueKind.Int;
            defaultSize = defaults.Local;
        }
        else if (prefix.Equals("ARG", prefixCmp))
        {
            valueKind = VariableValueKind.Int;
            defaultSize = defaults.Arg;
        }
        else if (prefix.Equals("LOCALS", prefixCmp))
        {
            valueKind = VariableValueKind.Str;
            defaultSize = defaults.Locals;
        }
        else if (prefix.Equals("ARGS", prefixCmp))
        {
            valueKind = VariableValueKind.Str;
            defaultSize = defaults.Args;
        }
        else if (_compilerOptions.SkiaRealNumericProfile && prefix.Equals("LOCALF", prefixCmp))
        {
            valueKind = VariableValueKind.Real;
            defaultSize = defaults.Localf;
        }
        else if (_compilerOptions.SkiaRealNumericProfile && prefix.Equals("ARGF", prefixCmp))
        {
            valueKind = VariableValueKind.Real;
            defaultSize = defaults.Argf;
        }
        else
        {
            return false;
        }

        if (defaultSize <= 0)
        {
            return false;
        }

        if (_module is not null && owner is null)
        {
            string funcName = name[(atIdx + 1)..];
            if (!_module.FunctionExists(funcName))
            {
                return false;
            }
        }

        return true;
    }

    public bool TryResolveSlot(string name, out int slotId)
    {
        if (string.IsNullOrEmpty(name))
        {
            slotId = -1;
            return false;
        }

        if (TryResolveExistingSlot(name, out slotId))
        {
            return true;
        }

        // Dynamic LOCAL@FUNC / LOCALS@FUNC / ARG@FUNC / ARGS@FUNC (/ LOCALF@FUNC / ARGF@FUNC) auto-provisioning
        if (TryMatchDefaultFunctionStatic(name, out VariableValueKind kind, out int defaultSize))
        {
            slotId = RegisterDynamicFunctionStaticSlot(name, kind, defaultSize);
            return true;
        }

        slotId = -1;
        return false;
    }

    internal bool TryGetSlotValueKind(int slotId, out VariableValueKind valueKind)
    {
        if (TryGetMaterializedSlot(slotId) is { } existing)
        {
            valueKind = existing.ValueKind;
            return true;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } desc)
        {
            valueKind = desc.ValueKind;
            return true;
        }

        valueKind = default;
        return false;
    }

    internal bool TryGetSlotShape(
        int slotId,
        out bool isCharaData,
        out int rank,
        out int dim0,
        out int dim1,
        out int dim2)
    {
        if (TryGetMaterializedSlot(slotId) is { } existing)
        {
            isCharaData = existing.IsCharaData;
            rank = existing.Rank;
            dim0 = existing.Dim0;
            dim1 = existing.Dim1;
            dim2 = existing.Dim2;
            return true;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } desc)
        {
            isCharaData = desc.IsCharaData || desc.Scope == VariableScopeKind.CharacterDim;
            rank = desc.Dimensions.Length;
            dim0 = rank >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
            dim1 = rank >= 2 ? Math.Max(1, desc.Dimensions[1]) : 1;
            dim2 = rank >= 3 ? Math.Max(1, desc.Dimensions[2]) : 1;
            return true;
        }

        isCharaData = false;
        rank = 0;
        dim0 = 0;
        dim1 = 0;
        dim2 = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public VariableSlotStorage? TryGetMaterializedSlot(int slotId)
    {
        if ((uint)slotId < HotSlotCapacity)
        {
            return _hotSlots[slotId];
        }

        return _coldSlots.TryGetValue(slotId, out VariableSlotStorage? slot) ? slot : null;
    }

    public VariableSlotStorage? TryGetSlot(int slotId)
    {
        if (TryGetMaterializedSlot(slotId) is { } existing)
        {
            return existing;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } desc)
        {
            return MaterializeDescriptorSlot(desc);
        }

        return null;
    }

    public VariableSlotStorage GetSlotOrThrow(int slotId) =>
        TryGetSlot(slotId)
        ?? throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable_slot", slotId));

    internal int GetSlotDimension0(int slotId)
    {
        if (TryGetMaterializedSlot(slotId) is { } existing)
        {
            return existing.Dim0;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } desc)
        {
            return desc.Dimensions.Length >= 1 ? Math.Max(1, desc.Dimensions[0]) : 1;
        }

        return 0;
    }

    internal void ClearSlot(int slotId)
    {
        if (slotId >= 0 && TryGetMaterializedSlot(slotId) is { } slot)
        {
            slot.ClearToZeroOrEmpty();
        }
    }

    internal void TryClearMaterializedSlotByName(string name)
    {
        if (TryResolveExistingSlot(name, out int slotId) && TryGetMaterializedSlot(slotId) is { } slot)
        {
            slot.ClearToZeroOrEmpty();
        }
    }

    internal IEnumerable<VariableSlotStorage> EnumerateMaterializedSlots()
    {
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            if (_hotSlots[i] is { } slot)
            {
                yield return slot;
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            yield return slot;
        }
    }

    /// <summary>The floors with the numbers of this game: what it declares and can therefore save.</summary>
    internal SaveArrayLimits MeasureArrays(SaveArrayLimits floors)
    {
        long largest = 0;
        long globals = 0;
        long character = 0;
        void Global(long length)
        {
            largest = Math.Max(largest, length);
            globals += length;
        }

        foreach (VariableSlotStorage slot in EnumerateMaterializedSlots())
        {
            if (!slot.IsCharaData)
            {
                Global(slot.TotalLength);
            }
        }

        // A variable that no code has touched has no storage yet.
        foreach (VariableSlotDescriptor declared in _module?.StaticVariables ?? [])
        {
            if (!declared.IsCharaData && declared.Scope != VariableScopeKind.CharacterDim
                && TryGetMaterializedSlot(declared.SlotId) is not { IsCharaData: false })
            {
                long length = 1;
                foreach (int dimension in declared.Dimensions)
                {
                    length *= Math.Max(1, dimension);
                }

                Global(length);
            }
        }

        foreach (CharacterSlotSchema schema in Characters.IntSlotSchemas.Concat(Characters.StrSlotSchemas))
        {
            largest = Math.Max(largest, schema.TotalLength);
            character += schema.TotalLength;
        }

        return floors with { LargestArray = largest, GlobalElements = globals, CharacterElements = character };
    }

    /// <summary>Whether SAVEGLOBAL writes the variable and LOADGLOBAL sets it.</summary>
    internal bool IsSavedGlobal(VariableSlotStorage slot) =>
        slot.IsGlobal && (slot.IsSavedata || slot.SlotId < Plugins.LinkedPlugins.FirstPluginSlot);

    internal IEnumerable<VariableSlotStorage> EnumerateSaveableSlots(bool wantGlobal)
    {
        // A plugin's variable that no code has touched has no storage yet and is part of global.sav all the same.
        if (wantGlobal && _module is { } module)
        {
            foreach (VariableSlotDescriptor declared in module.StaticVariables)
            {
                if (declared.SlotId >= Plugins.LinkedPlugins.FirstPluginSlot && declared.IsGlobal && declared.IsSavedata)
                {
                    TryGetSlot(declared.SlotId);
                }
            }
        }

        foreach (VariableSlotStorage slot in EnumerateMaterializedSlots())
        {
            if (slot.IsConst || slot.IsCharaData || slot.CalcKind != BuiltinCalcKind.None)
            {
                continue;
            }

            bool include = wantGlobal ? IsSavedGlobal(slot) : (!slot.IsGlobal && slot.IsSavedata);
            if (!include)
            {
                continue;
            }

            // Always persist slots that have non-zero data OR non-zero system/initial defaults
            // (e.g. TARGET=1, ASSI=-1, PBAND, EJAC) so explicitly zeroed values survive save/load.
            // LOADGLOBAL changes only what the file holds, so a plugin's zeros are written to it too.
            if ((wantGlobal && slot.SlotId >= Plugins.LinkedPlugins.FirstPluginSlot) ||
                slot.FindLastNonDefaultIndex() >= 0 ||
                slot.InitialIntValues is { Length: > 0 } ||
                slot.InitialStrValues is { Length: > 0 } ||
                slot.SlotId == TargetSlotId ||
                slot.SlotId == AssiSlotId ||
                slot.SlotId == MasterSlotId ||
                slot.SlotId == PlayerSlotId ||
                slot.SlotId == NextComSlotId ||
                slot.SlotId == PrevComSlotId ||
                slot.SlotId == PbandSlotId ||
                slot.SlotId == EjacSlotId ||
                slot.SlotId == PalamLvSlotId ||
                slot.SlotId == ExpLvSlotId)
            {
                yield return slot;
            }
        }
    }

    public long GetInt(int slotId, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedInt(slotId, indices);
        }

        if (slot.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_numeric_variable", slot.Name));
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcInt(slot.CalcKind, indices);
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            return _characters.GetInt(charaIdx, slotId, subIndices);
        }

        int flat = slot.ComputeFlatIndex(indices);
        return slot.ReadIntFlat(flat);
    }

    public void SetInt(int slotId, long value, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedInt(slotId, value, indices);
            return;
        }

        if (slot.ValueKind == VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_numeric_variable", slot.Name));
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.read_only_variable", slot.Name));
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return;
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            _characters.SetInt(charaIdx, slotId, value, subIndices);
            return;
        }

        int flat = slot.ComputeFlatIndex(indices);
        slot.WriteIntFlat(flat, value);
    }

    public string GetStr(int slotId, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            return ReadUnmaterializedStr(slotId, indices);
        }

        if (slot.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_string_variable", slot.Name));
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return EvaluateCalcStr(slot.CalcKind);
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            return _characters.GetStr(charaIdx, slotId, subIndices);
        }

        int flat = slot.ComputeFlatIndex(indices);
        return slot.ReadStrFlat(flat);
    }

    public void SetStr(int slotId, string value, ReadOnlySpan<long> indices = default)
    {
        VariableSlotStorage? slot = TryGetMaterializedSlot(slotId);
        if (slot is null)
        {
            WriteUnmaterializedStr(slotId, value, indices);
            return;
        }

        if (slot.ValueKind != VariableValueKind.Str)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.not_string_variable", slot.Name));
        }

        if (slot.CalcKind == BuiltinCalcKind.WindowTitle)
        {
            WindowTitle = value ?? string.Empty;
            return;
        }

        if (slot.IsConst || slot.IsReadOnly)
        {
            throw new InvalidOperationException(EngineText.Of("diag.runtime.read_only_variable", slot.Name));
        }

        if (slot.CalcKind != BuiltinCalcKind.None)
        {
            return;
        }

        if (slot.IsCharaData)
        {
            ResolveImplicitOrExplicitCharaIndices(slot, indices, out int charaIdx, out ReadOnlySpan<long> subIndices);
            _characters.SetStr(charaIdx, slotId, value ?? string.Empty, subIndices);
            return;
        }

        int flat = slot.ComputeFlatIndex(indices);
        slot.WriteStrFlat(flat, value);
    }

    public long GetInt(string name, params ReadOnlySpan<long> indices) =>
        TryResolveSlot(name, out int slotId)
            ? GetInt(slotId, indices)
            : throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", name));

    public void SetInt(string name, long value, params ReadOnlySpan<long> indices)
    {
        if (!TryResolveSlot(name, out int slotId))
        {
            throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", name));
        }

        SetInt(slotId, value, indices);
    }

    public string GetStr(string name, params ReadOnlySpan<long> indices) =>
        TryResolveSlot(name, out int slotId)
            ? GetStr(slotId, indices)
            : throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", name));

    public void SetStr(string name, string value, params ReadOnlySpan<long> indices)
    {
        if (!TryResolveSlot(name, out int slotId))
        {
            throw new KeyNotFoundException(EngineText.Of("diag.runtime.unknown_variable", name));
        }

        SetStr(slotId, value, indices);
    }
}
