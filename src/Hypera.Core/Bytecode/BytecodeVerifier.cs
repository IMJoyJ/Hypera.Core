using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Hypera.Bytecode;

/// <summary>
/// Static bytecode verifier for <see cref="BytecodeModule"/> (<c>.heb</c> v4).
/// Validates module flags, function PC ranges, header locations, inline arg slots, branch/jump targets,
/// constant pool indices, register bounds, static &amp; frame-local slot IDs, event handler targets,
/// and variable array dimensions (rejecting negative/zero dimensions and integer/element-budget overflows).
/// Supports ICF shared-body verification caching and optional parallel verification across function slices.
/// </summary>
public static partial class BytecodeVerifier
{
    private const int ParallelVerifyFunctionThreshold = 4_096;
    private const int ParallelVerifyChunkSize = 512;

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
    public static bool TryVerify(BytecodeModule module, BytecodeReadOptions? options, out string? error) =>
        TryVerifyInternal(module, options, out error, out _);

    /// <summary>
    /// Internal verification entrypoint that also reports the number of ICF shared-body cache hits.
    /// </summary>
    internal static bool TryVerifyInternal(
        BytecodeModule module,
        BytecodeReadOptions? options,
        out string? error,
        out int sharedBodyCacheHits)
    {
        ArgumentNullException.ThrowIfNull(module);
        BytecodeReadOptions opts = options ?? BytecodeReadOptions.Default;
        error = null;
        sharedBodyCacheHits = 0;
        if (module.Linked is not null)
        {
            error = "A linked module cannot be verified; verify the game and each plugin before linking.";
            return false;
        }

        // 0. Hard-reject unknown reserved ModuleFlags / Header.Flags bits (8..15).
        ushort combinedFlags = (ushort)((ushort)module.ModuleFlags | module.Header.Flags);
        if ((combinedFlags & ~(ushort)BytecodeModuleFlags.KnownMask) != 0)
        {
            error = $"Unsupported .heb module flags 0x{combinedFlags:X4}: reserved bits 8..15 must be zero.";
            return false;
        }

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

            if (!ValidateVariableSlot(slot, opts, null, i, out error))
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

        // 3. Validate SourceMap bounds (before functions so FunctionDescriptor.HeaderFileId can be checked safely).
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

        // 3b. Validate JumpTables (Dense/Sparse Int + Ordinal String) once per module before scanning functions.
        ImmutableArray<string> strConsts = module.StringConstants.IsDefault ? [] : module.StringConstants;
        ImmutableArray<DenseIntJumpTable> denseJumpTables = module.DenseIntJumpTables.IsDefault
            ? ImmutableArray<DenseIntJumpTable>.Empty
            : module.DenseIntJumpTables;
        ImmutableArray<SparseIntJumpTable> sparseJumpTables = module.SparseIntJumpTables.IsDefault
            ? ImmutableArray<SparseIntJumpTable>.Empty
            : module.SparseIntJumpTables;
        ImmutableArray<StringJumpTable> strJumpTables = module.StringJumpTables.IsDefault
            ? ImmutableArray<StringJumpTable>.Empty
            : module.StringJumpTables;

        if (!ValidateJumpTables(denseJumpTables, sparseJumpTables, strJumpTables, strConsts, opts, out error))
        {
            return false;
        }

        // 4. Validate each FunctionDescriptor, its LocalVariables, Parameters, and Instruction slice
        //    with ICF shared-body verification caching and optional bounded parallelism.
        ImmutableArray<Instruction> insns = module.Instructions.IsDefault ? [] : module.Instructions;
        ImmutableArray<long> intConsts = module.IntConstants.IsDefault ? [] : module.IntConstants;
        int parallelism = opts.ResolveDecodeParallelism();

        var bodySignatures = new Dictionary<BodyCacheKey, FrameLocalSignature>();
        for (int f = 0; f < funcCount; f++)
        {
            if (module.Functions[f] is { InstructionCount: > 0 } shared)
            {
                bodySignatures.TryAdd(
                    new BodyCacheKey(shared.EntryPc, shared.InstructionCount),
                    FrameLocalSignature.Of(shared.LocalVariables));
            }
        }

        if (parallelism > 1 && funcCount >= ParallelVerifyFunctionThreshold)
        {
            var concurrentCache = new ConcurrentDictionary<BodyCacheKey, VerifiedBodySummary>();
            var errorSync = new object();
            int firstFailedIndex = int.MaxValue;
            string? firstError = null;
            int totalHits = 0;

            OrderablePartitioner<Tuple<int, int>> partitioner = Partitioner.Create(0, funcCount, ParallelVerifyChunkSize);
            Parallel.ForEach(
                partitioner,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                (range, loopState) =>
                {
                    int localHits = 0;
                    for (int f = range.Item1; f < range.Item2; f++)
                    {
                        if (f >= Volatile.Read(ref firstFailedIndex))
                        {
                            break;
                        }

                        if (!VerifyFunction(
                            module,
                            f,
                            funcCount,
                            insnCount,
                            insns,
                            intConsts,
                            strConsts,
                            staticSlotIds,
                            opts,
                            bodySignatures,
                            sequentialCache: null,
                            concurrentCache,
                            ref localHits,
                            out string? fnError))
                        {
                            lock (errorSync)
                            {
                                if (f < firstFailedIndex)
                                {
                                    firstFailedIndex = f;
                                    firstError = fnError;
                                }
                            }

                            loopState.Stop();
                            break;
                        }
                    }

                    if (localHits > 0)
                    {
                        Interlocked.Add(ref totalHits, localHits);
                    }
                });

            sharedBodyCacheHits = totalHits;
            if (firstError is not null)
            {
                error = firstError;
                return false;
            }

            return true;
        }

        var seqCache = new Dictionary<BodyCacheKey, VerifiedBodySummary>();
        int hits = 0;
        for (int f = 0; f < funcCount; f++)
        {
            if (!VerifyFunction(
                module,
                f,
                funcCount,
                insnCount,
                insns,
                intConsts,
                strConsts,
                staticSlotIds,
                opts,
                bodySignatures,
                seqCache,
                concurrentCache: null,
                ref hits,
                out error))
            {
                sharedBodyCacheHits = hits;
                return false;
            }
        }

        sharedBodyCacheHits = hits;
        return true;
    }

    private static bool VerifyFunction(
        BytecodeModule module,
        int f,
        int funcCount,
        int insnCount,
        ImmutableArray<Instruction> insns,
        ImmutableArray<long> intConsts,
        ImmutableArray<string> strConsts,
        HashSet<int> staticSlotIds,
        BytecodeReadOptions opts,
        Dictionary<BodyCacheKey, FrameLocalSignature> bodySignatures,
        Dictionary<BodyCacheKey, VerifiedBodySummary>? sequentialCache,
        ConcurrentDictionary<BodyCacheKey, VerifiedBodySummary>? concurrentCache,
        ref int cacheHits,
        out string? error)
    {
        error = null;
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

        // Validate HEB v4 function header source location metadata.
        if (fn.HeaderFileId < -1)
        {
            error = $"Function '{fn.Name}' (#{f}) has invalid HeaderFileId {fn.HeaderFileId}.";
            return false;
        }

        if (fn.HeaderFileId >= 0 && (module.SourceMap is null || !module.SourceMap.TryGetFile(fn.HeaderFileId, out _)))
        {
            error = $"Function '{fn.Name}' (#{f}) references missing SourceMap HeaderFileId {fn.HeaderFileId}.";
            return false;
        }

        if (fn.HeaderLineNo < 0)
        {
            error = $"Function '{fn.Name}' (#{f}) has negative HeaderLineNo {fn.HeaderLineNo}.";
            return false;
        }

        // Validate HEB v4 inline ARG/ARGS/ARGF static slot IDs (-1 = none/pruned).
        if (!ValidateOptionalStaticSlot(fn, f, fn.ArgSlotId, "ArgSlotId", staticSlotIds, out error)
            || !ValidateOptionalStaticSlot(fn, f, fn.ArgsSlotId, "ArgsSlotId", staticSlotIds, out error)
            || !ValidateOptionalStaticSlot(fn, f, fn.ArgfSlotId, "ArgfSlotId", staticSlotIds, out error))
        {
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

        Dictionary<int, VariableSlotDescriptor>? frameLocalSlots = null;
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

            if (!ValidateVariableSlot(lv, opts, fn.Name, l, out error))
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

                frameLocalSlots ??= new Dictionary<int, VariableSlotDescriptor>(localCount);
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

            // Release ParamBindKind.Discard encodes non-ByRef dead argument slots with RegisterOrSlotIndex == -1.
            if (param.IsByRef)
            {
                if (param.RegisterOrSlotIndex < 0)
                {
                    error = $"Function '{fn.Name}' ByRef parameter '{param.Name}' has negative RegisterOrSlotIndex {param.RegisterOrSlotIndex}.";
                    return false;
                }

                if (frameLocalSlots is null || !frameLocalSlots.ContainsKey(param.RegisterOrSlotIndex))
                {
                    error = $"Function '{fn.Name}' ByRef parameter '{param.Name}' references missing frame-local SlotId {param.RegisterOrSlotIndex}.";
                    return false;
                }
            }
            else if (param.RegisterOrSlotIndex < -1)
            {
                error = $"Function '{fn.Name}' Parameter '{param.Name}' has invalid RegisterOrSlotIndex {param.RegisterOrSlotIndex} (must be >= -1).";
                return false;
            }
        }

        if (fn.InstructionCount == 0)
        {
            return true;
        }

        // ICF shared-body verification cache keyed by (EntryPc, InstructionCount).
        var cacheKey = new BodyCacheKey(fn.EntryPc, fn.InstructionCount);
        if (!bodySignatures[cacheKey].Equals(FrameLocalSignature.Create(frameLocalSlots)))
        {
            error = $"Function '{fn.Name}' (#{f}) shares body [{fn.EntryPc}..+{fn.InstructionCount}) with a function that has other frame-local variables.";
            return false;
        }

        bool hit = sequentialCache is not null
            ? sequentialCache.TryGetValue(cacheKey, out VerifiedBodySummary cached)
            : concurrentCache!.TryGetValue(cacheKey, out cached);

        if (hit)
        {
            cacheHits++;
            if (cached.RequiredIntRegs > fn.IntRegisterCount)
            {
                error = $"Function '{fn.Name}' (#{f}) shares body [{fn.EntryPc}..+{fn.InstructionCount}) requiring at least {cached.RequiredIntRegs} int register(s), but IntRegisterCount={fn.IntRegisterCount}.";
                return false;
            }

            if (cached.RequiredStrRegs > fn.StrRegisterCount)
            {
                error = $"Function '{fn.Name}' (#{f}) shares body [{fn.EntryPc}..+{fn.InstructionCount}) requiring at least {cached.RequiredStrRegs} str register(s), but StrRegisterCount={fn.StrRegisterCount}.";
                return false;
            }

            return true;
        }

        int fnStart = fn.EntryPc;
        int fnEnd = fnStart + fn.InstructionCount;
        int requiredIntRegs = 0;
        int requiredStrRegs = 0;

        ImmutableArray<DenseIntJumpTable> denseJumpTables = module.DenseIntJumpTables.IsDefault
            ? ImmutableArray<DenseIntJumpTable>.Empty
            : module.DenseIntJumpTables;
        ImmutableArray<SparseIntJumpTable> sparseJumpTables = module.SparseIntJumpTables.IsDefault
            ? ImmutableArray<SparseIntJumpTable>.Empty
            : module.SparseIntJumpTables;
        ImmutableArray<StringJumpTable> strJumpTables = module.StringJumpTables.IsDefault
            ? ImmutableArray<StringJumpTable>.Empty
            : module.StringJumpTables;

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
                module.ExtensionImports.IsDefault ? 0 : module.ExtensionImports.Length,
                intConsts,
                strConsts,
                denseJumpTables,
                sparseJumpTables,
                strJumpTables,
                staticSlotIds,
                frameLocalSlots,
                ref requiredIntRegs,
                ref requiredStrRegs,
                out error))
            {
                return false;
            }
        }

        var summary = new VerifiedBodySummary(requiredIntRegs, requiredStrRegs);
        if (sequentialCache is not null)
        {
            sequentialCache[cacheKey] = summary;
        }
        else
        {
            concurrentCache!.TryAdd(cacheKey, summary);
        }

        return true;
    }

    private static bool ValidateJumpTables(
        ImmutableArray<DenseIntJumpTable> denseTables,
        ImmutableArray<SparseIntJumpTable> sparseTables,
        ImmutableArray<StringJumpTable> stringTables,
        ImmutableArray<string> strConsts,
        BytecodeReadOptions opts,
        out string? error)
    {
        error = null;
        long totalTables = (long)denseTables.Length + sparseTables.Length + stringTables.Length;
        if (totalTables > opts.MaxJumpTableCount)
        {
            error = $"JumpTable count {totalTables} exceeds MaxJumpTableCount ({opts.MaxJumpTableCount}).";
            return false;
        }

        long totalEntries = 0L;
        for (int i = 0; i < denseTables.Length; i++)
        {
            DenseIntJumpTable tbl = denseTables[i];
            if (tbl is null)
            {
                error = $"DenseIntJumpTables[{i}] is null.";
                return false;
            }

            int count = tbl.RelTargets.Length;
            if (count <= 0)
            {
                error = $"DenseIntJumpTables[{i}] must have at least 1 entry (got {count}).";
                return false;
            }

            if (count > opts.MaxJumpTableEntryCount - totalEntries)
            {
                error = $"Total jump table entry count exceeds MaxJumpTableEntryCount ({opts.MaxJumpTableEntryCount}).";
                return false;
            }

            totalEntries += count;
            ulong maxSpanMinusOne = unchecked((ulong)long.MaxValue - (ulong)tbl.MinKey);
            if ((ulong)(count - 1) > maxSpanMinusOne)
            {
                error = $"DenseIntJumpTables[{i}] key range (MinKey={tbl.MinKey}, Count={count}) overflows Int64.MaxValue.";
                return false;
            }
        }

        for (int i = 0; i < sparseTables.Length; i++)
        {
            SparseIntJumpTable tbl = sparseTables[i];
            if (tbl is null)
            {
                error = $"SparseIntJumpTables[{i}] is null.";
                return false;
            }

            int count = tbl.Keys.Length;
            if (count != tbl.RelTargets.Length)
            {
                error = $"SparseIntJumpTables[{i}] Keys.Length ({count}) does not match RelTargets.Length ({tbl.RelTargets.Length}).";
                return false;
            }

            if (count > opts.MaxJumpTableEntryCount - totalEntries)
            {
                error = $"Total jump table entry count exceeds MaxJumpTableEntryCount ({opts.MaxJumpTableEntryCount}).";
                return false;
            }

            totalEntries += count;
            for (int k = 1; k < count; k++)
            {
                if (tbl.Keys[k] <= tbl.Keys[k - 1])
                {
                    error = $"SparseIntJumpTables[{i}] keys must be strictly ascending (Keys[{k}]={tbl.Keys[k]} <= Keys[{k - 1}]={tbl.Keys[k - 1]}).";
                    return false;
                }
            }
        }

        int strConstCount = strConsts.Length;
        for (int i = 0; i < stringTables.Length; i++)
        {
            StringJumpTable tbl = stringTables[i];
            if (tbl is null)
            {
                error = $"StringJumpTables[{i}] is null.";
                return false;
            }

            int count = tbl.StringConstantIndices.Length;
            if (count != tbl.RelTargets.Length)
            {
                error = $"StringJumpTables[{i}] StringConstantIndices.Length ({count}) does not match RelTargets.Length ({tbl.RelTargets.Length}).";
                return false;
            }

            if (count > opts.MaxJumpTableEntryCount - totalEntries)
            {
                error = $"Total jump table entry count exceeds MaxJumpTableEntryCount ({opts.MaxJumpTableEntryCount}).";
                return false;
            }

            totalEntries += count;
            HashSet<string>? seenKeys = count > 1 ? new HashSet<string>(count, StringComparer.Ordinal) : null;
            for (int k = 0; k < count; k++)
            {
                int strIdx = tbl.StringConstantIndices[k];
                if ((uint)strIdx >= (uint)strConstCount)
                {
                    error = $"StringJumpTables[{i}] entry[{k}] references out-of-range StringConstants index {strIdx} (Length={strConstCount}).";
                    return false;
                }

                if (seenKeys is not null)
                {
                    string key = strConsts[strIdx] ?? string.Empty;
                    if (!seenKeys.Add(key))
                    {
                        error = $"StringJumpTables[{i}] contains duplicate Ordinal key '{key}' at entry[{k}].";
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool ValidateOptionalStaticSlot(
        FunctionDescriptor fn,
        int funcIndex,
        int slotId,
        string fieldName,
        HashSet<int> staticSlotIds,
        out string? error)
    {
        if (slotId == -1 || (slotId >= 0 && staticSlotIds.Contains(slotId)))
        {
            error = null;
            return true;
        }

        error = $"Function '{fn.Name}' (#{funcIndex}) has invalid {fieldName} {slotId}.";
        return false;
    }

    private static bool ValidateVariableSlot(
        VariableSlotDescriptor slot,
        BytecodeReadOptions opts,
        string? function,
        int index,
        out string? error)
    {
        error = null;

        // Built only for a refusal: a file can name one long string for very many variables.
        string Context() => function is null
            ? $"StaticVariables[{index}] ('{slot.Name}')"
            : $"Function '{function}' LocalVariables[{index}] ('{slot.Name}')";

        if (!Enum.IsDefined(slot.ValueKind))
        {
            error = $"{Context()} has invalid ValueKind {(byte)slot.ValueKind}.";
            return false;
        }

        if (!Enum.IsDefined(slot.Scope))
        {
            error = $"{Context()} has invalid Scope {(byte)slot.Scope}.";
            return false;
        }

        int dimCount = slot.Dimensions.IsDefault ? 0 : slot.Dimensions.Length;
        if (dimCount > opts.MaxArrayDimensions)
        {
            error = $"{Context()} has {dimCount} array dimensions, exceeding MaxArrayDimensions ({opts.MaxArrayDimensions}).";
            return false;
        }

        if (slot.Scope == VariableScopeKind.Reference)
        {
            for (int d = 0; d < dimCount; d++)
            {
                if (slot.Dimensions[d] < 0)
                {
                    error = $"{Context()} reference variable has negative dimension[{d}]={slot.Dimensions[d]}.";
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
                    error = $"{Context()} has non-positive dimension[{d}]={dim}.";
                    return false;
                }

                if (dim > opts.MaxVariableTotalElements / totalElements)
                {
                    error = $"{Context()} total array element product exceeds MaxVariableTotalElements ({opts.MaxVariableTotalElements}).";
                    return false;
                }

                totalElements *= dim;
            }
        }

        int defIntCount = slot.DefaultIntValues.IsDefault ? 0 : slot.DefaultIntValues.Length;
        int defStrCount = slot.DefaultStrValues.IsDefault ? 0 : slot.DefaultStrValues.Length;
        if (defIntCount > opts.MaxDefaultValueCount || defStrCount > opts.MaxDefaultValueCount)
        {
            error = $"{Context()} default value array exceeds MaxDefaultValueCount ({opts.MaxDefaultValueCount}).";
            return false;
        }

        return true;
    }

    private readonly record struct VerifiedBodySummary(int RequiredIntRegs, int RequiredStrRegs);

    private readonly record struct BodyCacheKey(int EntryPc, int InstructionCount);

    /// <summary>
    /// Canonical value-equality signature of a function's frame-local slots (<c>(SlotId, DimRank)</c> sorted by <c>SlotId</c>).
    /// Captures all frame-local metadata inspected by <see cref="VerifyInstruction"/> so ICF cache hits remain 100% sound.
    /// </summary>
    private sealed class FrameLocalSignature : IEquatable<FrameLocalSignature>
    {
        private readonly long[] _entries; // packed ((long)slotId << 32) | (uint)dimRank
        private readonly int _hashCode;

        public static FrameLocalSignature Empty { get; } = new([], 0);

        private FrameLocalSignature(long[] entries, int hashCode)
        {
            _entries = entries;
            _hashCode = hashCode;
        }

        public static FrameLocalSignature Of(ImmutableArray<VariableSlotDescriptor> locals)
        {
            Dictionary<int, VariableSlotDescriptor>? slots = null;
            foreach (VariableSlotDescriptor local in locals.IsDefault ? [] : locals)
            {
                if (local is { Scope: VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference })
                {
                    (slots ??= [])[local.SlotId] = local;
                }
            }

            return Create(slots);
        }

        public static FrameLocalSignature Create(Dictionary<int, VariableSlotDescriptor>? frameLocalSlots)
        {
            if (frameLocalSlots is null || frameLocalSlots.Count == 0)
            {
                return Empty;
            }

            var entries = new long[frameLocalSlots.Count];
            int idx = 0;
            foreach ((int slotId, VariableSlotDescriptor desc) in frameLocalSlots)
            {
                int rank = desc.Dimensions.IsDefault ? 0 : desc.Dimensions.Length;
                entries[idx++] = ((long)slotId << 32) | (uint)rank;
            }

            Array.Sort(entries);
            var hc = new HashCode();
            for (int i = 0; i < entries.Length; i++)
            {
                hc.Add(entries[i]);
            }

            return new FrameLocalSignature(entries, hc.ToHashCode());
        }

        public bool Equals(FrameLocalSignature? other)
        {
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if (other is null || _hashCode != other._hashCode || _entries.Length != other._entries.Length)
            {
                return false;
            }

            return _entries.AsSpan().SequenceEqual(other._entries);
        }

        public override bool Equals(object? obj) => obj is FrameLocalSignature other && Equals(other);

        public override int GetHashCode() => _hashCode;
    }
}
