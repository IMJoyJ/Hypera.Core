using System.Collections.Immutable;

namespace Hypera.Bytecode;

/// <summary>
/// Static bytecode verifier for <see cref="BytecodeModule"/> (<c>.heb</c> v3).
/// Validates function PC ranges, branch/jump targets, constant pool indices, register bounds,
/// static &amp; frame-local slot IDs, event handler targets, and variable array dimensions
/// (rejecting negative/zero dimensions and integer/element-budget overflows).
/// </summary>
public static partial class BytecodeVerifier
{
    /// <summary>
    /// Statically verifies <paramref name="module"/> against <paramref name="options"/>,
    /// throwing <see cref="InvalidDataException"/> on the first violation detected.
    /// </summary>
    public static void Verify(BytecodeModule module, BytecodeReadOptions? options = null)
    {
        if (!TryVerify(module, options, out string? error))
        {
            throw new InvalidDataException(error);
        }
    }

    /// <summary>
    /// Non-throwing static verification of <paramref name="module"/> against <paramref name="options"/>.
    /// </summary>
    public static bool TryVerify(BytecodeModule module, BytecodeReadOptions? options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(module);
        BytecodeReadOptions opts = options ?? BytecodeReadOptions.Default;
        error = null;

        int insnCount = module.Instructions.IsDefault ? 0 : module.Instructions.Length;
        int funcCount = module.Functions.IsDefault ? 0 : module.Functions.Length;
        int intConstCount = module.IntConstants.IsDefault ? 0 : module.IntConstants.Length;
        int strConstCount = module.StringConstants.IsDefault ? 0 : module.StringConstants.Length;
        int staticVarCount = module.StaticVariables.IsDefault ? 0 : module.StaticVariables.Length;
        int eventGroupCount = module.EventGroups.IsDefault ? 0 : module.EventGroups.Length;
        int macroCount = module.DefinedMacros.IsDefault ? 0 : module.DefinedMacros.Length;

        if (insnCount > opts.MaxInstructionCount)
        {
            error = $"Instruction count {insnCount} exceeds MaxInstructionCount ({opts.MaxInstructionCount}).";
            return false;
        }

        if (funcCount > opts.MaxFunctionCount)
        {
            error = $"Function count {funcCount} exceeds MaxFunctionCount ({opts.MaxFunctionCount}).";
            return false;
        }

        if (intConstCount > opts.MaxConstantCount || strConstCount > opts.MaxConstantCount)
        {
            error = $"Constant pool count (int={intConstCount}, str={strConstCount}) exceeds MaxConstantCount ({opts.MaxConstantCount}).";
            return false;
        }

        if (staticVarCount > opts.MaxStaticVariableCount)
        {
            error = $"Static variable count {staticVarCount} exceeds MaxStaticVariableCount ({opts.MaxStaticVariableCount}).";
            return false;
        }

        if (eventGroupCount > opts.MaxEventGroupCount)
        {
            error = $"Event group count {eventGroupCount} exceeds MaxEventGroupCount ({opts.MaxEventGroupCount}).";
            return false;
        }

        if (macroCount > opts.MaxDefinedMacroCount)
        {
            error = $"Defined macro count {macroCount} exceeds MaxDefinedMacroCount ({opts.MaxDefinedMacroCount}).";
            return false;
        }

        // 1. Validate StaticVariables (slot IDs, enums, dimensions, checked total elements).
        var staticSlotIds = new HashSet<int>(staticVarCount);
        for (int i = 0; i < staticVarCount; i++)
        {
            VariableSlotDescriptor slot = module.StaticVariables[i];
            if (slot is null)
            {
                error = $"StaticVariables[{i}] is null.";
                return false;
            }

            if (slot.SlotId < 0)
            {
                error = $"StaticVariables[{i}] ('{slot.Name}') has negative SlotId {slot.SlotId}.";
                return false;
            }

            if (!staticSlotIds.Add(slot.SlotId))
            {
                error = $"Duplicate static variable SlotId {slot.SlotId} ('{slot.Name}').";
                return false;
            }

            if (!ValidateVariableSlot(slot, opts, $"StaticVariables[{i}] ('{slot.Name}')", out error))
            {
                return false;
            }
        }

        // 2. Validate EventGroups -> FunctionId bounds.
        for (int i = 0; i < eventGroupCount; i++)
        {
            EventFunctionGroup group = module.EventGroups[i];
            if (group is null)
            {
                error = $"EventGroups[{i}] is null.";
                return false;
            }

            int handlerCount = group.OrderedHandlers.IsDefault ? 0 : group.OrderedHandlers.Length;
            if (handlerCount > opts.MaxEventHandlersPerGroup)
            {
                error = $"EventGroup '{group.EventName}' handler count {handlerCount} exceeds MaxEventHandlersPerGroup ({opts.MaxEventHandlersPerGroup}).";
                return false;
            }

            for (int h = 0; h < handlerCount; h++)
            {
                int fnId = group.OrderedHandlers[h].FunctionId;
                if ((uint)fnId >= (uint)funcCount)
                {
                    error = $"EventGroup '{group.EventName}' handler[{h}] references out-of-range FunctionId {fnId} (Functions.Length={funcCount}).";
                    return false;
                }
            }
        }

        // 3. Validate each FunctionDescriptor, its LocalVariables, Parameters, and Instruction slice.
        ImmutableArray<Instruction> insns = module.Instructions;
        ImmutableArray<long> intConsts = module.IntConstants;

        for (int f = 0; f < funcCount; f++)
        {
            FunctionDescriptor fn = module.Functions[f];
            if (fn is null)
            {
                error = $"Functions[{f}] is null.";
                return false;
            }

            if (fn.EntryPc < 0 || fn.InstructionCount < 0)
            {
                error = $"Function '{fn.Name}' (#{f}) has negative EntryPc ({fn.EntryPc}) or InstructionCount ({fn.InstructionCount}).";
                return false;
            }

            if (fn.EntryPc > insnCount || fn.InstructionCount > insnCount - fn.EntryPc)
            {
                error = $"Function '{fn.Name}' (#{f}) instruction range [{fn.EntryPc}..+{fn.InstructionCount}) exceeds module Instructions.Length ({insnCount}).";
                return false;
            }

            if (fn.IntRegisterCount > opts.MaxRegisterCount || fn.StrRegisterCount > opts.MaxRegisterCount)
            {
                error = $"Function '{fn.Name}' (#{f}) register count (int={fn.IntRegisterCount}, str={fn.StrRegisterCount}) exceeds MaxRegisterCount ({opts.MaxRegisterCount}).";
                return false;
            }

            int paramCount = fn.Parameters.IsDefault ? 0 : fn.Parameters.Length;
            if (paramCount > opts.MaxParametersPerFunction)
            {
                error = $"Function '{fn.Name}' (#{f}) parameter count {paramCount} exceeds MaxParametersPerFunction ({opts.MaxParametersPerFunction}).";
                return false;
            }

            int localCount = fn.LocalVariables.IsDefault ? 0 : fn.LocalVariables.Length;
            if (localCount > opts.MaxLocalVariablesPerFunction)
            {
                error = $"Function '{fn.Name}' (#{f}) local variable count {localCount} exceeds MaxLocalVariablesPerFunction ({opts.MaxLocalVariablesPerFunction}).";
                return false;
            }

            var frameLocalSlots = new Dictionary<int, VariableSlotDescriptor>(localCount);
            for (int l = 0; l < localCount; l++)
            {
                VariableSlotDescriptor lv = fn.LocalVariables[l];
                if (lv is null)
                {
                    error = $"Function '{fn.Name}' LocalVariables[{l}] is null.";
                    return false;
                }

                if (lv.SlotId < 0)
                {
                    error = $"Function '{fn.Name}' LocalVariables[{l}] ('{lv.Name}') has negative SlotId {lv.SlotId}.";
                    return false;
                }

                if (!ValidateVariableSlot(lv, opts, $"Function '{fn.Name}' LocalVariables[{l}] ('{lv.Name}')", out error))
                {
                    return false;
                }

                if (lv.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference)
                {
                    if (lv.SlotId >= opts.MaxLocalVariablesPerFunction)
                    {
                        error = $"Function '{fn.Name}' frame-local SlotId {lv.SlotId} ('{lv.Name}') exceeds MaxLocalVariablesPerFunction ({opts.MaxLocalVariablesPerFunction}).";
                        return false;
                    }

                    if (!frameLocalSlots.TryAdd(lv.SlotId, lv))
                    {
                        error = $"Function '{fn.Name}' has duplicate frame-local SlotId {lv.SlotId} ('{lv.Name}').";
                        return false;
                    }
                }
            }

            for (int p = 0; p < paramCount; p++)
            {
                FunctionParameterDescriptor param = fn.Parameters[p];
                if (param is null)
                {
                    error = $"Function '{fn.Name}' Parameters[{p}] is null.";
                    return false;
                }

                if (!Enum.IsDefined(param.ValueKind))
                {
                    error = $"Function '{fn.Name}' Parameter '{param.Name}' has invalid ValueKind {(byte)param.ValueKind}.";
                    return false;
                }

                if (param.RegisterOrSlotIndex < 0)
                {
                    error = $"Function '{fn.Name}' Parameter '{param.Name}' has negative RegisterOrSlotIndex {param.RegisterOrSlotIndex}.";
                    return false;
                }

                if (param.IsByRef && !frameLocalSlots.ContainsKey(param.RegisterOrSlotIndex))
                {
                    error = $"Function '{fn.Name}' ByRef parameter '{param.Name}' references missing frame-local SlotId {param.RegisterOrSlotIndex}.";
                    return false;
                }
            }

            int fnStart = fn.EntryPc;
            int fnEnd = fnStart + fn.InstructionCount;
            for (int pc = fnStart; pc < fnEnd; pc++)
            {
                Instruction insn = insns[pc];
                if (!VerifyInstruction(
                    fn,
                    pc,
                    fnStart,
                    fnEnd,
                    insn,
                    funcCount,
                    intConsts,
                    strConstCount,
                    staticSlotIds,
                    frameLocalSlots,
                    out error))
                {
                    return false;
                }
            }
        }

        // 4. Validate SourceMap bounds (when present).
        if (module.SourceMap is not null)
        {
            if (module.SourceMap.Files.Count > opts.MaxSourceFileCount)
            {
                error = $"SourceMap file count {module.SourceMap.Files.Count} exceeds MaxSourceFileCount ({opts.MaxSourceFileCount}).";
                return false;
            }

            if (module.SourceMap.Runs.Count > opts.MaxSourceMapRunCount)
            {
                error = $"SourceMap run count {module.SourceMap.Runs.Count} exceeds MaxSourceMapRunCount ({opts.MaxSourceMapRunCount}).";
                return false;
            }

            for (int i = 0; i < module.SourceMap.Runs.Count; i++)
            {
                int startPc = module.SourceMap.Runs[i].StartPc;
                if (startPc < 0 || startPc > insnCount)
                {
                    error = $"SourceMap.Runs[{i}] has out-of-range StartPc {startPc} (Instructions.Length={insnCount}).";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool ValidateVariableSlot(
        VariableSlotDescriptor slot,
        BytecodeReadOptions opts,
        string context,
        out string? error)
    {
        error = null;

        if (!Enum.IsDefined(slot.ValueKind))
        {
            error = $"{context} has invalid ValueKind {(byte)slot.ValueKind}.";
            return false;
        }

        if (!Enum.IsDefined(slot.Scope))
        {
            error = $"{context} has invalid Scope {(byte)slot.Scope}.";
            return false;
        }

        int dimCount = slot.Dimensions.IsDefault ? 0 : slot.Dimensions.Length;
        if (dimCount > opts.MaxArrayDimensions)
        {
            error = $"{context} has {dimCount} array dimensions, exceeding MaxArrayDimensions ({opts.MaxArrayDimensions}).";
            return false;
        }

        if (slot.Scope == VariableScopeKind.Reference)
        {
            for (int d = 0; d < dimCount; d++)
            {
                if (slot.Dimensions[d] < 0)
                {
                    error = $"{context} reference variable has negative dimension[{d}]={slot.Dimensions[d]}.";
                    return false;
                }
            }
        }
        else
        {
            long totalElements = 1L;
            for (int d = 0; d < dimCount; d++)
            {
                int dim = slot.Dimensions[d];
                if (dim <= 0)
                {
                    error = $"{context} has non-positive dimension[{d}]={dim}.";
                    return false;
                }

                if (dim > opts.MaxVariableTotalElements / totalElements)
                {
                    error = $"{context} total array element product exceeds MaxVariableTotalElements ({opts.MaxVariableTotalElements}).";
                    return false;
                }

                totalElements *= dim;
            }
        }

        int defIntCount = slot.DefaultIntValues.IsDefault ? 0 : slot.DefaultIntValues.Length;
        int defStrCount = slot.DefaultStrValues.IsDefault ? 0 : slot.DefaultStrValues.Length;
        if (defIntCount > opts.MaxDefaultValueCount || defStrCount > opts.MaxDefaultValueCount)
        {
            error = $"{context} default value array exceeds MaxDefaultValueCount ({opts.MaxDefaultValueCount}).";
            return false;
        }

        return true;
    }
}
