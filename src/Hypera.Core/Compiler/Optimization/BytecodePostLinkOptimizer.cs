using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Whole-module post-link bytecode optimization pipeline for HEB v4:
/// <list type="bullet">
///   <item><description>④ Default <c>FunctionStatic</c> slot pruning (<c>LOCAL</c>/<c>LOCALS</c>/<c>ARG</c>/<c>ARGS</c>/<c>LOCALF</c>/<c>ARGF</c>) with exact backward-CFG <c>ByRef</c> tracking and a whole-program dynamic reflection gate for Release <c>ParamBindKind.Discard</c> (<c>ERA1902</c>).</description></item>
///   <item><description>⑤ Release line <see cref="SourceMap"/> run stripping and file table pruning (preserving referenced function header files).</description></item>
///   <item><description>⑥ Release strict identical code folding (ICF) over relative-PC normalized function bodies.</description></item>
///   <item><description>Single-pass constant pool pruning for <c>IntConstants</c> (preserving contiguous <c>JumpTable</c> slices) and <c>StringConstants</c>.</description></item>
/// </list>
/// Skipped completely under <see cref="BytecodeOptimizationProfile.DebugUnoptimized"/> or when compilation produced errors.
/// </summary>
internal static class BytecodePostLinkOptimizer
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private readonly record struct ByRefDefSite(int Pc, bool IsIntConst);

    private readonly record struct PostLinkState(
        ImmutableArray<Instruction> Instructions,
        ImmutableArray<long> IntConstants,
        ImmutableArray<string> StringConstants,
        ImmutableArray<DenseIntJumpTable> DenseIntJumpTables,
        ImmutableArray<SparseIntJumpTable> SparseIntJumpTables,
        ImmutableArray<StringJumpTable> StringJumpTables,
        ImmutableArray<FunctionDescriptor> Functions,
        ImmutableArray<VariableSlotDescriptor> StaticVariables,
        SourceMap SourceMap,
        BytecodeModuleFlags Flags);

    /// <summary>
    /// Resolves effective default 1D array lengths for the six built-in function-static families
    /// using the exact same custom-dimension rule as <see cref="SymbolTable"/>.
    /// </summary>
    public static FunctionStaticDefaultSizes ComputeDefaultFunctionStaticSizes(CompilerExternalContext external)
    {
        IReadOnlyDictionary<string, int[]>? custom = external.VariableSizes;
        return new FunctionStaticDefaultSizes(
            Local: ResolveDefault1D(custom, "LOCAL", 1000),
            Locals: ResolveDefault1D(custom, "LOCALS", 100),
            Arg: ResolveDefault1D(custom, "ARG", 1000),
            Args: ResolveDefault1D(custom, "ARGS", 100),
            Localf: ResolveDefault1D(custom, "LOCALF", 1000),
            Argf: ResolveDefault1D(custom, "ARGF", 1000));
    }

    private static int ResolveDefault1D(IReadOnlyDictionary<string, int[]>? custom, string name, int fallback)
    {
        if (custom is not null
            && custom.TryGetValue(name, out int[]? dims)
            && dims.Length == 1
            && dims[0] > 0)
        {
            return dims[0];
        }

        return fallback;
    }

    /// <summary>
    /// Runs the applicable post-link optimization passes and returns the finalized <see cref="BytecodeModule"/>.
    /// Synchronizes mutated slot IDs / function entry PCs back onto <paramref name="symbols"/> so callers
    /// constructing <see cref="RuntimeDynamicCompiler"/> with <paramref name="symbols"/> observe consistent metadata.
    /// </summary>
    public static BytecodeModule BuildOptimizedModule(
        CompilerOptions options,
        CompilerExternalContext external,
        SymbolTable symbols,
        DiagnosticBag diagnostics,
        ImmutableArray<Instruction> instructions,
        ImmutableArray<long> intConsts,
        ImmutableArray<string> strConsts,
        ImmutableArray<FunctionDescriptor> functions,
        ImmutableArray<EventFunctionGroup> eventGroups,
        ImmutableArray<VariableSlotDescriptor> staticVars,
        ImmutableArray<string> definedMacros,
        SourceMap sourceMap,
        ImmutableArray<DenseIntJumpTable> denseJumpTables = default,
        ImmutableArray<SparseIntJumpTable> sparseJumpTables = default,
        ImmutableArray<StringJumpTable> strJumpTables = default)
    {
        ImmutableArray<DenseIntJumpTable> normDense = denseJumpTables.IsDefault ? [] : denseJumpTables;
        ImmutableArray<SparseIntJumpTable> normSparse = sparseJumpTables.IsDefault ? [] : sparseJumpTables;
        ImmutableArray<StringJumpTable> normStr = strJumpTables.IsDefault ? [] : strJumpTables;

        FunctionStaticDefaultSizes defaultSizes = ComputeDefaultFunctionStaticSizes(external);
        bool isRelease = options.OptimizationProfile == BytecodeOptimizationProfile.Release;
        bool isOptimized = options.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized;

        BytecodeModuleFlags baseFlags = BytecodeModuleFlags.None;
        if (isRelease)
        {
            baseFlags |= BytecodeModuleFlags.IsReleaseBuild;
        }

        if (isOptimized)
        {
            baseFlags |= BytecodeModuleFlags.IsOptimized;
        }

        if (options.EffectiveCompactInstructions)
        {
            baseFlags |= BytecodeModuleFlags.CompactAosInstructions;
        }

        if (options.StripDebugStatements)
        {
            baseFlags |= BytecodeModuleFlags.DebugStatementsStripped;
        }

        if (!isOptimized || diagnostics.HasErrors)
        {
            if (sourceMap.Runs.Count > 0)
            {
                baseFlags |= BytecodeModuleFlags.HasLineSourceMap;
            }

            if (normDense.Length > 0 || normSparse.Length > 0 || normStr.Length > 0)
            {
                baseFlags |= BytecodeModuleFlags.HasJumpTablesSection;
            }

            return CreateModule(
                options,
                external,
                defaultSizes,
                eventGroups,
                definedMacros,
                new PostLinkState(instructions, intConsts, strConsts, normDense, normSparse, normStr, functions, staticVars, sourceMap, baseFlags));
        }

        Instruction[] insnArr = instructions.IsDefaultOrEmpty ? [] : [.. instructions];
        var intConstList = new List<long>(intConsts.IsDefault ? 0 : intConsts.Length);
        if (!intConsts.IsDefaultOrEmpty)
        {
            intConstList.AddRange(intConsts);
        }

        string[] strConstArr = strConsts.IsDefaultOrEmpty ? [] : [.. strConsts];
        DenseIntJumpTable[] denseArr = normDense.IsEmpty ? [] : [.. normDense];
        SparseIntJumpTable[] sparseArr = normSparse.IsEmpty ? [] : [.. normSparse];
        StringJumpTable[] strTableArr = normStr.IsEmpty ? [] : [.. normStr];
        FunctionDescriptor[] fnArr = functions.IsDefaultOrEmpty ? [] : [.. functions];
        VariableSlotDescriptor[] staticArr = staticVars.IsDefaultOrEmpty ? [] : [.. staticVars];
        SourceMap curSourceMap = sourceMap;
        BytecodeModuleFlags flags = baseFlags;

        // Pass ④: Default FunctionStatic pruning (DebugOptimized + Release) + Release ParamBindKind.Discard gate.
        bool prunedAny = RunPass4_PruneDefaultFunctionStatics(
            options,
            symbols,
            diagnostics,
            defaultSizes,
            isRelease,
            insnArr,
            intConstList,
            strConstArr,
            denseArr,
            sparseArr,
            strTableArr,
            fnArr,
            ref staticArr);
        if (prunedAny)
        {
            flags |= BytecodeModuleFlags.PrunedDefaultFunctionStatics;
        }

        // Pass ⑤: Release SourceMap run stripping & header-file table compaction.
        if (isRelease)
        {
            curSourceMap = RunPass5_StripReleaseSourceMap(curSourceMap, fnArr);
        }
        else if (curSourceMap.Runs.Count > 0)
        {
            flags |= BytecodeModuleFlags.HasLineSourceMap;
        }

        // Pass ⑥: Release strict Identical Code Folding (after ④ & ⑤ so canonical guards & remapped slot IDs match).
        if (isRelease)
        {
            bool mergedAny = RunPass6_StrictIcf(symbols, ref insnArr, denseArr, sparseArr, strTableArr, fnArr);
            if (mergedAny)
            {
                flags |= BytecodeModuleFlags.HasMergedFunctions;
            }
        }

        // Constant pool & jump-table pruning + deterministic deduplication — single pass over compacted insnArr.
        RunConstantPoolAndJumpTablePruning(
            insnArr,
            ref intConstList,
            ref strConstArr,
            ref denseArr,
            ref sparseArr,
            ref strTableArr);

        if (denseArr.Length > 0 || sparseArr.Length > 0 || strTableArr.Length > 0)
        {
            flags |= BytecodeModuleFlags.HasJumpTablesSection;
        }

        return CreateModule(
            options,
            external,
            defaultSizes,
            eventGroups,
            definedMacros,
            new PostLinkState(
                [.. insnArr],
                [.. intConstList],
                [.. strConstArr],
                [.. denseArr],
                [.. sparseArr],
                [.. strTableArr],
                [.. fnArr],
                [.. staticArr],
                curSourceMap,
                flags));
    }

    private static BytecodeModule CreateModule(
        CompilerOptions options,
        CompilerExternalContext external,
        FunctionStaticDefaultSizes defaultSizes,
        ImmutableArray<EventFunctionGroup> eventGroups,
        ImmutableArray<string> definedMacros,
        in PostLinkState state)
    {
        return new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(
                (uint)state.Instructions.Length,
                (uint)state.Functions.Length,
                (uint)state.IntConstants.Length,
                (uint)state.StringConstants.Length,
                (uint)state.StaticVariables.Length,
                (ushort)state.Flags),
            ModuleFlags = state.Flags,
            CompilerOptions = options,
            ReplaceConfig = external.ReplaceConfig,
            Instructions = state.Instructions,
            IntConstants = state.IntConstants,
            StringConstants = state.StringConstants,
            DenseIntJumpTables = state.DenseIntJumpTables,
            SparseIntJumpTables = state.SparseIntJumpTables,
            StringJumpTables = state.StringJumpTables,
            Functions = state.Functions,
            EventGroups = eventGroups,
            StaticVariables = state.StaticVariables,
            DefinedMacros = definedMacros,
            SourceMap = state.SourceMap,
            DefaultFunctionStaticSizes = defaultSizes,
        };
    }

    // =========================================================================
    // Pass ④ — Default FunctionStatic Pruning + Whole-Program Reflection Gate
    // =========================================================================

    private static bool RunPass4_PruneDefaultFunctionStatics(
        CompilerOptions options,
        SymbolTable symbols,
        DiagnosticBag diagnostics,
        FunctionStaticDefaultSizes defaultSizes,
        bool isRelease,
        Instruction[] insns,
        List<long> intConsts,
        string[] strConsts,
        DenseIntJumpTable[] denseTables,
        SparseIntJumpTable[] sparseTables,
        StringJumpTable[] strTables,
        FunctionDescriptor[] functions,
        ref VariableSlotDescriptor[] staticVars)
    {
        int slotCount = staticVars.Length;
        IReadOnlyList<ResolvedVariable> symStaticVars = symbols.StaticVariables;
        IReadOnlyList<UserFunctionSymbol> symFunctions = symbols.AllFunctions;
        if (slotCount == 0 || symStaticVars.Count != slotCount || symFunctions.Count != functions.Length)
        {
            return false;
        }

        // Verify slot indices are dense 0..slotCount-1 before compacting.
        for (int s = 0; s < slotCount; s++)
        {
            if (staticVars[s].SlotId != s || symStaticVars[s].SlotId != s)
            {
                return false;
            }
        }

        // Step 1: Identify slots strictly eligible for pruning (only the 6 built-in default-sized families).
        bool[] eligible = new bool[slotCount];
        bool[] disqualifiedByExplicitSize = new bool[slotCount];

        for (int f = 0; f < symFunctions.Count; f++)
        {
            UserFunctionSymbol symFn = symFunctions[f];
            CheckBuiltInFamilySlot(symFn.LocalArray, "LOCAL", VariableValueKind.Int, defaultSizes.Local, symFn.ExplicitLocalSize, eligible, disqualifiedByExplicitSize);
            CheckBuiltInFamilySlot(symFn.LocalsArray, "LOCALS", VariableValueKind.Str, defaultSizes.Locals, symFn.ExplicitLocalsSize, eligible, disqualifiedByExplicitSize);
            CheckBuiltInFamilySlot(symFn.LocalfArray, "LOCALF", VariableValueKind.Real, defaultSizes.Localf, symFn.ExplicitLocalfSize, eligible, disqualifiedByExplicitSize);
            CheckBuiltInFamilySlot(symFn.ArgArray, "ARG", VariableValueKind.Int, defaultSizes.Arg, explicitSize: -1, eligible, disqualifiedByExplicitSize);
            CheckBuiltInFamilySlot(symFn.ArgsArray, "ARGS", VariableValueKind.Str, defaultSizes.Args, explicitSize: -1, eligible, disqualifiedByExplicitSize);
            CheckBuiltInFamilySlot(symFn.ArgfArray, "ARGF", VariableValueKind.Real, defaultSizes.Argf, explicitSize: -1, eligible, disqualifiedByExplicitSize);
        }

        bool anyEligible = false;
        for (int s = 0; s < slotCount; s++)
        {
            if (disqualifiedByExplicitSize[s])
            {
                eligible[s] = false;
            }
            else if (eligible[s])
            {
                anyEligible = true;
            }
        }

        if (!anyEligible)
        {
            return false;
        }

        // Step 2: Scan all functions for direct static references, exact backward-CFG ByRef sites,
        // incoming call-arg presence, and dynamic reflection ops.
        bool[] liveFromCode = new bool[slotCount];
        for (int s = 0; s < slotCount; s++)
        {
            if (!eligible[s])
            {
                liveFromCode[s] = true;
            }
        }

        var byRefSites = new Dictionary<int, ByRefDefSite>();
        bool[] mayReceiveImplicitArg = new bool[functions.Length];
        bool anyDynamicCallWithArgs = false;

        StringComparer funcCmp = (options.IgnoreCase && !options.CompatiFunctionNoIgnoreCase)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var knownFuncNames = new HashSet<string>(functions.Length, funcCmp);
        for (int f = 0; f < functions.Length; f++)
        {
            knownFuncNames.Add(functions[f].Name);
        }

        var explicitPinnedFuncs = new HashSet<string>(funcCmp);
        var selfPinnedFuncIds = new bool[functions.Length];
        string? firstPinnedTargetFunc = null;
        int unconstrainedSites = 0;
        string? firstUnconstrainedEnclosingFunc = null;

        void RecordExplicitPin(string targetName)
        {
            if (explicitPinnedFuncs.Add(targetName) && firstPinnedTargetFunc is null)
            {
                firstPinnedTargetFunc = targetName;
            }
        }

        void RecordUnconstrained(string enclosingFuncName)
        {
            unconstrainedSites++;
            firstUnconstrainedEnclosingFunc ??= enclosingFuncName;
        }

        for (int f = 0; f < functions.Length; f++)
        {
            FunctionDescriptor fn = functions[f];
            int fnStart = fn.EntryPc;
            int fnLen = fn.InstructionCount;
            if (fnLen <= 0 || fnStart < 0 || fnStart + fnLen > insns.Length)
            {
                continue;
            }

            List<int>[]? preds = null;
            List<int>[] GetPreds() => preds ??= BuildFunctionPredecessors(insns, denseTables, sparseTables, strTables, fnStart, fnLen);

            int fnEnd = fnStart + fnLen;
            for (int pc = fnStart; pc < fnEnd; pc++)
            {
                Instruction insn = insns[pc];

                if (TryGetDirectStaticSlot(in insn, out int directSlot) && (uint)directSlot < (uint)slotCount)
                {
                    liveFromCode[directSlot] = true;
                }

                // Track calls (for implicit ARG/ARGS/ARGF liveness & exact ByRef arg sites).
                if (IsUserCallOp(insn.Op))
                {
                    int argCount = insn.D;
                    if (argCount > 0)
                    {
                        if (insn.Op is OpCode.CallDynamic or OpCode.JumpFuncDynamic)
                        {
                            anyDynamicCallWithArgs = true;
                        }
                        else if ((uint)insn.Immediate < (uint)functions.Length)
                        {
                            mayReceiveImplicitArg[insn.Immediate] = true;
                        }

                        if (!CollectCallByRefSites(
                            insns,
                            intConsts,
                            fnStart,
                            fnLen,
                            pc,
                            in insn,
                            isUserCall: true,
                            GetPreds,
                            slotCount,
                            liveFromCode,
                            byRefSites))
                        {
                            // Conservative bailout if an untraceable ByRef argument exists.
                            return false;
                        }
                    }
                }
                else if (IsBuiltinCallOp(insn.Op))
                {
                    int argCount = insn.D;
                    if (argCount > 0)
                    {
                        if (!CollectCallByRefSites(
                            insns,
                            intConsts,
                            fnStart,
                            fnLen,
                            pc,
                            in insn,
                            isUserCall: false,
                            GetPreds,
                            slotCount,
                            liveFromCode,
                            byRefSites))
                        {
                            return false;
                        }
                    }

                    // Dynamic reflection built-ins (ARRAYCOPY, VARSETEX, ARRAYMSORTEX).
                    if (insn.Op == OpCode.BuiltinInstruction
                        && (BuiltinInstructionKind)insn.Immediate == BuiltinInstructionKind.ARRAYCOPY)
                    {
                        if (argCount >= 1 && BytecodeAbi.UnpackBuiltinArgTag(insn.Aux, 0) == CallArgTag.Str)
                        {
                            ClassifyVarNameReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, insn.C, f, fn.Name, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                        }

                        if (argCount >= 2 && BytecodeAbi.UnpackBuiltinArgTag(insn.Aux, 1) == CallArgTag.Str)
                        {
                            ClassifyVarNameReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, (ushort)(insn.C + 1), f, fn.Name, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                        }
                    }
                    else if (insn.Op is OpCode.BuiltinCallInt or OpCode.BuiltinCallStr)
                    {
                        var methodKind = (BuiltinMethodKind)insn.Immediate;
                        if (methodKind == BuiltinMethodKind.VARSETEX
                            && argCount >= 1
                            && BytecodeAbi.UnpackBuiltinArgTag(insn.Aux, 0) == CallArgTag.Str)
                        {
                            ClassifyVarNameReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, insn.C, f, fn.Name, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                        }
                        else if (methodKind == BuiltinMethodKind.ARRAYMSORTEX)
                        {
                            // Takes a ByRef string array of variable names; statically unconstrained.
                            RecordUnconstrained(fn.Name);
                        }
                    }
                }
                else
                {
                    // Dynamic value-reflection opcodes (excluding EXISTVAR / EXISTVARCELL).
                    switch (insn.Op)
                    {
                        case OpCode.DynamicGetVarInt:
                        case OpCode.DynamicGetVarStr:
                            ClassifyVarNameReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, insn.B, f, fn.Name, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                            break;

                        case OpCode.DynamicSetVarInt:
                        case OpCode.DynamicSetVarStr:
                            ClassifyVarNameReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, insn.A, f, fn.Name, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                            break;

                        case OpCode.BindRefSlot
                            when (VariableSlotOrigin)(insn.Aux & 0xFF) == VariableSlotOrigin.DynamicByName:
                            ClassifyVarNameReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, insn.B, f, fn.Name, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                            break;

                        case OpCode.DynamicEvalExprInt:
                        case OpCode.DynamicEvalExprStr:
                        case OpCode.DynamicEvalStrForm:
                            ClassifyExprOrFormReflectionArg(
                                insns, strConsts, fnStart, fnLen, pc, insn.B, f, fn.Name, knownFuncNames, GetPreds,
                                RecordExplicitPin, selfPinnedFuncIds, RecordUnconstrained);
                            break;
                    }
                }
            }
        }

        // Step 3: Apply whole-program reflection gate & emit summary ERA1902 in Release mode.
        bool forceDiscard = options.ForceDiscardDeadArgParams;
        bool globalDiscardBlocked = !forceDiscard && unconstrainedSites > 0;

        if (isRelease && !forceDiscard)
        {
            if (unconstrainedSites > 0 && firstUnconstrainedEnclosingFunc is not null)
            {
                diagnostics.ReportInfo(
                    "ERA1902",
                    $"Skipped whole-program dead ARG parameter discarding due to {unconstrainedSites} unconstrained dynamic variable reflection site(s) (first in '@{firstUnconstrainedEnclosingFunc}'); enable ForceDiscardDeadArgParams to override.",
                    default,
                    filePath: null,
                    rawLineText: null,
                    arguments:
                    [
                        unconstrainedSites.ToString(CultureInfo.InvariantCulture),
                        firstUnconstrainedEnclosingFunc,
                    ],
                    messageKey: "diag.opt.ERA1902");
            }
            else if (explicitPinnedFuncs.Count > 0 && firstPinnedTargetFunc is not null)
            {
                diagnostics.ReportInfo(
                    "ERA1902",
                    $"Pinned dead ARG parameter slot(s) for {explicitPinnedFuncs.Count} function(s) referenced by explicit VAR@FUNC dynamic reflection (first target '@{firstPinnedTargetFunc}').",
                    default,
                    filePath: null,
                    rawLineText: null,
                    arguments:
                    [
                        explicitPinnedFuncs.Count.ToString(CultureInfo.InvariantCulture),
                        firstPinnedTargetFunc,
                    ],
                    messageKey: "diag.opt.ERA1902.pinned");
            }
        }

        // Step 4: Determine which static parameters are kept vs discarded (Release ParamBindKind.Discard)
        // and protect ARG/ARGS/ARGF slots when callers may supply values observable via reflection.
        bool[] live = new bool[slotCount];
        liveFromCode.CopyTo(live, 0);

        for (int f = 0; f < functions.Length; f++)
        {
            FunctionDescriptor fn = functions[f];
            UserFunctionSymbol symFn = symFunctions[f];
            bool explicitlyPinned = !forceDiscard && explicitPinnedFuncs.Contains(fn.Name);
            bool selfPinned = !forceDiscard && selfPinnedFuncIds[f];
            bool allowDiscard = isRelease && !globalDiscardBlocked && !explicitlyPinned && !selfPinned;

            if (explicitlyPinned)
            {
                MarkSlotLive(live, fn.ArgSlotId);
                MarkSlotLive(live, fn.ArgsSlotId);
                MarkSlotLive(live, fn.ArgfSlotId);
            }
            else if ((!allowDiscard) && (anyDynamicCallWithArgs || mayReceiveImplicitArg[f]))
            {
                // Preserve implicit CALL FOO, val targets when reflection could inspect FOO's ARG/ARGS/ARGF.
                if (globalDiscardBlocked || selfPinned)
                {
                    MarkSlotLive(live, fn.ArgSlotId);
                    MarkSlotLive(live, fn.ArgsSlotId);
                    MarkSlotLive(live, fn.ArgfSlotId);
                }
            }

            if (fn.Parameters.Length != symFn.Parameters.Count)
            {
                // Defensive: keep all referenced static param slots.
                for (int p = 0; p < fn.Parameters.Length; p++)
                {
                    if (!fn.Parameters[p].IsByRef)
                    {
                        MarkSlotLive(live, fn.Parameters[p].RegisterOrSlotIndex);
                    }
                }

                continue;
            }

            for (int p = 0; p < fn.Parameters.Length; p++)
            {
                ParsedFunctionParameter symParam = symFn.Parameters[p];
                ResolvedVariable pv = symParam.TargetVariable.Variable;
                if (IsFrameLocalParam(pv))
                {
                    // RegisterOrSlotIndex is a frame-local slot index (0..K-1), NOT a ModuleStatic slot ID!
                    continue;
                }

                int paramSlot = fn.Parameters[p].RegisterOrSlotIndex;
                if ((uint)paramSlot >= (uint)slotCount)
                {
                    continue;
                }

                bool canDiscardThisParam = allowDiscard
                    && eligible[paramSlot]
                    && !liveFromCode[paramSlot]
                    && IsParamSubscriptGuaranteedInBounds(symParam, pv);

                if (!canDiscardThisParam)
                {
                    live[paramSlot] = true;
                }
            }
        }

        // Step 5: Compute dense remap table [0..slotCount) -> [0..newCount) or -1 (pruned).
        int[] remap = new int[slotCount];
        int newSlotCount = 0;
        for (int s = 0; s < slotCount; s++)
        {
            if (live[s])
            {
                remap[s] = newSlotCount++;
            }
            else
            {
                remap[s] = -1;
            }
        }

        if (newSlotCount == slotCount)
        {
            return false;
        }

        // Compact StaticVariables descriptors and sync symbols.StaticVariables[s].SlotId (-1 if pruned).
        var newStaticVars = new VariableSlotDescriptor[newSlotCount];
        for (int s = 0; s < slotCount; s++)
        {
            int dst = remap[s];
            symStaticVars[s].SlotId = dst;
            if (dst >= 0)
            {
                newStaticVars[dst] = staticVars[s] with { SlotId = dst };
            }
        }

        staticVars = newStaticVars;

        // Remap all direct static slot instructions.
        for (int pc = 0; pc < insns.Length; pc++)
        {
            Instruction insn = insns[pc];
            if (TryGetDirectStaticSlot(in insn, out int oldSlot) && (uint)oldSlot < (uint)slotCount)
            {
                int mapped = remap[oldSlot];
                if (mapped != oldSlot)
                {
                    insns[pc] = insn with { Immediate = mapped };
                }
            }
        }

        // Remap ONLY exact backward-CFG-traced PackByRefTarget argument sites (NEVER blind-scan LoadIntImm!).
        // Sort by PC so any LoadIntConst appends are 100% deterministic.
        if (byRefSites.Count > 0)
        {
            int[] sortedByRefPcs = [.. byRefSites.Keys];
            Array.Sort(sortedByRefPcs);
            for (int k = 0; k < sortedByRefPcs.Length; k++)
            {
                ByRefDefSite site = byRefSites[sortedByRefPcs[k]];
                Instruction defInsn = insns[site.Pc];
                if (!site.IsIntConst)
                {
                    (int oldSlot, VariableSlotOrigin origin, int fixedIdx0) = BytecodeAbi.UnpackByRefTarget(defInsn.WideImmediate);
                    if (origin == VariableSlotOrigin.ModuleStatic && (uint)oldSlot < (uint)slotCount)
                    {
                        int mapped = remap[oldSlot];
                        if (mapped != oldSlot)
                        {
                            long repacked = BytecodeAbi.PackByRefTarget(mapped, origin, fixedIdx0);
                            insns[site.Pc] = Instruction.FromWideImmediate(OpCode.LoadIntImm, defInsn.A, repacked, defInsn.Aux);
                        }
                    }
                }
                else if ((uint)defInsn.Immediate < (uint)intConsts.Count)
                {
                    long encoded = intConsts[defInsn.Immediate];
                    (int oldSlot, VariableSlotOrigin origin, int fixedIdx0) = BytecodeAbi.UnpackByRefTarget(encoded);
                    if (origin == VariableSlotOrigin.ModuleStatic && (uint)oldSlot < (uint)slotCount)
                    {
                        int mapped = remap[oldSlot];
                        if (mapped != oldSlot)
                        {
                            // Append a fresh constant entry instead of mutating a possibly shared integer literal slot.
                            long repacked = BytecodeAbi.PackByRefTarget(mapped, origin, fixedIdx0);
                            int newConstIdx = intConsts.Count;
                            intConsts.Add(repacked);
                            insns[site.Pc] = defInsn with { Immediate = newConstIdx };
                        }
                    }
                }
            }
        }

        // Remap FunctionDescriptor metadata (Parameters, LocalVariables, ArgSlotId/ArgsSlotId/ArgfSlotId).
        for (int f = 0; f < functions.Length; f++)
        {
            FunctionDescriptor fn = functions[f];
            UserFunctionSymbol symFn = symFunctions[f];

            ImmutableArray<FunctionParameterDescriptor> newParams = fn.Parameters;
            if (!fn.Parameters.IsDefaultOrEmpty)
            {
                FunctionParameterDescriptor[]? paramBuf = null;
                for (int p = 0; p < fn.Parameters.Length; p++)
                {
                    FunctionParameterDescriptor pd = fn.Parameters[p];
                    bool isFrameLocal = p < symFn.Parameters.Count
                        ? IsFrameLocalParam(symFn.Parameters[p].TargetVariable.Variable)
                        : pd.IsByRef;
                    if (isFrameLocal || (uint)pd.RegisterOrSlotIndex >= (uint)slotCount)
                    {
                        continue;
                    }

                    int mapped = remap[pd.RegisterOrSlotIndex];
                    if (mapped != pd.RegisterOrSlotIndex)
                    {
                        paramBuf ??= [.. fn.Parameters];
                        paramBuf[p] = pd with { RegisterOrSlotIndex = mapped };
                    }
                }

                if (paramBuf is not null)
                {
                    newParams = [.. paramBuf];
                }
            }

            ImmutableArray<VariableSlotDescriptor> newLocals = fn.LocalVariables;
            if (!fn.LocalVariables.IsDefaultOrEmpty)
            {
                bool localsChanged = false;
                for (int l = 0; l < fn.LocalVariables.Length; l++)
                {
                    VariableSlotDescriptor loc = fn.LocalVariables[l];
                    if (loc.Scope is VariableScopeKind.FunctionStatic or VariableScopeKind.Constant
                        && (uint)loc.SlotId < (uint)slotCount
                        && remap[loc.SlotId] != loc.SlotId)
                    {
                        localsChanged = true;
                        break;
                    }
                }

                if (localsChanged)
                {
                    var keptLocals = new List<VariableSlotDescriptor>(fn.LocalVariables.Length);
                    for (int l = 0; l < fn.LocalVariables.Length; l++)
                    {
                        VariableSlotDescriptor loc = fn.LocalVariables[l];
                        if (loc.Scope is VariableScopeKind.FunctionStatic or VariableScopeKind.Constant
                            && (uint)loc.SlotId < (uint)slotCount)
                        {
                            int mapped = remap[loc.SlotId];
                            if (mapped >= 0)
                            {
                                keptLocals.Add(loc with { SlotId = mapped });
                            }

                            // Pruned FunctionStatic descriptors are omitted from LocalVariables.
                        }
                        else
                        {
                            // FunctionDynamic & Reference indices are frame-local 0..K-1; keep verbatim.
                            keptLocals.Add(loc);
                        }
                    }

                    newLocals = [.. keptLocals];
                }
            }

            int newArgSlot = (uint)fn.ArgSlotId < (uint)slotCount ? remap[fn.ArgSlotId] : fn.ArgSlotId;
            int newArgsSlot = (uint)fn.ArgsSlotId < (uint)slotCount ? remap[fn.ArgsSlotId] : fn.ArgsSlotId;
            int newArgfSlot = (uint)fn.ArgfSlotId < (uint)slotCount ? remap[fn.ArgfSlotId] : fn.ArgfSlotId;

            functions[f] = fn with
            {
                Parameters = newParams,
                LocalVariables = newLocals,
                ArgSlotId = newArgSlot,
                ArgsSlotId = newArgsSlot,
                ArgfSlotId = newArgfSlot,
            };
        }

        return true;
    }

    private static void CheckBuiltInFamilySlot(
        ResolvedVariable? rv,
        string expectedName,
        VariableValueKind expectedKind,
        int defaultSize,
        int explicitSize,
        bool[] eligible,
        bool[] disqualified)
    {
        if (rv is null)
        {
            return;
        }

        int slotId = rv.SlotId;
        if ((uint)slotId >= (uint)eligible.Length)
        {
            return;
        }

        if (defaultSize <= 0
            || (explicitSize >= 0 && explicitSize != defaultSize)
            || rv.Scope != VariableScopeKind.FunctionStatic
            || !string.Equals(rv.Name, expectedName, StringComparison.Ordinal)
            || rv.ValueKind != expectedKind
            || string.IsNullOrEmpty(rv.OwnerFunctionName)
            || rv.IsCharaData
            || rv.IsSavedata
            || rv.IsGlobal
            || rv.IsConst
            || rv.IsCalc
            || rv.IsByRef
            || !rv.DefaultIntValues.IsDefaultOrEmpty
            || !rv.DefaultStrValues.IsDefaultOrEmpty
            || rv.Dimensions.IsDefault
            || rv.Dimensions.Length != 1
            || rv.Dimensions[0] != defaultSize)
        {
            disqualified[slotId] = true;
            return;
        }

        eligible[slotId] = true;
    }

    private static void MarkSlotLive(bool[] live, int slotId)
    {
        if ((uint)slotId < (uint)live.Length)
        {
            live[slotId] = true;
        }
    }

    private static bool IsFrameLocalParam(ResolvedVariable v) =>
        v.IsByRef || v.Scope is VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference;

    private static bool IsParamSubscriptGuaranteedInBounds(ParsedFunctionParameter symParam, ResolvedVariable pv)
    {
        if (pv.Dimensions.IsDefaultOrEmpty)
        {
            return symParam.TargetVariable.Subscripts.Length == 0;
        }

        if (symParam.TargetVariable.Subscripts.Length == 0)
        {
            return pv.Dimensions[0] > 0;
        }

        return symParam.TargetVariable.Subscripts is [IntLiteralExpr lit]
            && lit.Value >= 0
            && lit.Value < pv.Dimensions[0];
    }

    private static bool TryGetDirectStaticSlot(in Instruction insn, out int slotId)
    {
        switch (insn.Op)
        {
            case OpCode.LoadStaticInt:
            case OpCode.StoreStaticInt:
            case OpCode.LoadStaticStr:
            case OpCode.StoreStaticStr:
            case OpCode.LoadStaticInt1D:
            case OpCode.StoreStaticInt1D:
            case OpCode.LoadStaticInt1DImm:
            case OpCode.StoreStaticInt1DImm:
            case OpCode.LoadStaticStr1D:
            case OpCode.StoreStaticStr1D:
            case OpCode.LoadStaticStr1DImm:
            case OpCode.StoreStaticStr1DImm:
            case OpCode.LoadStaticInt2D:
            case OpCode.StoreStaticInt2D:
            case OpCode.LoadStaticStr2D:
            case OpCode.StoreStaticStr2D:
            case OpCode.LoadStaticInt3D:
            case OpCode.StoreStaticInt3D:
            case OpCode.LoadStaticStr3D:
            case OpCode.StoreStaticStr3D:
                if ((VariableSlotOrigin)insn.Aux == VariableSlotOrigin.ModuleStatic)
                {
                    slotId = insn.Immediate;
                    return true;
                }

                break;

            case OpCode.AddStoreStaticInt1DImm:
            {
                BytecodeAbi.UnpackAddStoreAux(insn.Aux, out VariableSlotOrigin origin, out _, out _);
                if (origin == VariableSlotOrigin.ModuleStatic)
                {
                    slotId = insn.Immediate;
                    return true;
                }

                break;
            }

            case OpCode.LoadCharaInt1D:
            case OpCode.StoreCharaInt1D:
            case OpCode.LoadCharaInt1DImm:
            case OpCode.StoreCharaInt1DImm:
            case OpCode.StoreCharaInt1DImmVal:
            case OpCode.LoadCharaInt2D:
            case OpCode.StoreCharaInt2D:
            case OpCode.LoadCharaStr1D:
            case OpCode.StoreCharaStr1D:
            case OpCode.LoadCharaStr1DImm:
            case OpCode.StoreCharaStr1DImm:
                slotId = insn.Immediate;
                return true;

            case OpCode.BindRefSlot:
                if ((VariableSlotOrigin)(insn.Aux & 0xFF) == VariableSlotOrigin.ModuleStatic)
                {
                    slotId = insn.Immediate;
                    return true;
                }

                break;
        }

        slotId = -1;
        return false;
    }

    private static bool IsUserCallOp(OpCode op) =>
        op is OpCode.Call or OpCode.TryCall or OpCode.JumpFunc or OpCode.TryJumpFunc
            or OpCode.CallDynamic or OpCode.JumpFuncDynamic;

    private static bool IsBuiltinCallOp(OpCode op) =>
        op is OpCode.BuiltinCallInt or OpCode.BuiltinCallStr or OpCode.BuiltinInstruction or OpCode.CallSharpPlugin;

    private static List<int>[] BuildFunctionPredecessors(
        Instruction[] insns,
        DenseIntJumpTable[] denseTables,
        SparseIntJumpTable[] sparseTables,
        StringJumpTable[] strTables,
        int fnStart,
        int fnLen)
    {
        var preds = new List<int>[fnLen];
        for (int rel = 0; rel < fnLen; rel++)
        {
            preds[rel] = [];
        }

        static void AddRelEdge(List<int>[] p, int fromRel, int offset, int len)
        {
            int targetRel = unchecked(fromRel + offset);
            if ((uint)targetRel < (uint)len)
            {
                p[targetRel].Add(fromRel);
            }
        }

        for (int rel = 0; rel < fnLen; rel++)
        {
            Instruction insn = insns[fnStart + rel];
            if (rel + 1 < fnLen
                && !OpCodeTraits.IsUnconditionalTerminator(in insn)
                && !OpCodeTraits.IsJumpTable(insn.Op))
            {
                preds[rel + 1].Add(rel);
            }

            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                int targetRel = insn.Immediate - fnStart;
                if ((uint)targetRel < (uint)fnLen)
                {
                    preds[targetRel].Add(rel);
                }
            }
            else if (insn.Op == OpCode.JumpTable)
            {
                int idx = insn.Immediate;
                if (insn.Aux == 0 && (uint)idx < (uint)denseTables.Length)
                {
                    DenseIntJumpTable tbl = denseTables[idx];
                    AddRelEdge(preds, rel, tbl.DefaultRelPc, fnLen);
                    for (int k = 0; k < tbl.RelTargets.Length; k++)
                    {
                        AddRelEdge(preds, rel, tbl.RelTargets[k], fnLen);
                    }
                }
                else if (insn.Aux == 1 && (uint)idx < (uint)sparseTables.Length)
                {
                    SparseIntJumpTable tbl = sparseTables[idx];
                    AddRelEdge(preds, rel, tbl.DefaultRelPc, fnLen);
                    for (int k = 0; k < tbl.RelTargets.Length; k++)
                    {
                        AddRelEdge(preds, rel, tbl.RelTargets[k], fnLen);
                    }
                }
            }
            else if (insn.Op == OpCode.JumpTableStr && (uint)insn.Immediate < (uint)strTables.Length)
            {
                StringJumpTable tbl = strTables[insn.Immediate];
                AddRelEdge(preds, rel, tbl.DefaultRelPc, fnLen);
                for (int k = 0; k < tbl.RelTargets.Length; k++)
                {
                    AddRelEdge(preds, rel, tbl.RelTargets[k], fnLen);
                }
            }
        }

        return preds;
    }

    private static bool CollectCallByRefSites(
        Instruction[] insns,
        List<long> intConsts,
        int fnStart,
        int fnLen,
        int callPc,
        in Instruction callInsn,
        bool isUserCall,
        Func<List<int>[]> getPreds,
        int slotCount,
        bool[] liveFromCode,
        Dictionary<int, ByRefDefSite> byRefSites)
    {
        ushort intBase = callInsn.B;
        int argCount = callInsn.D;
        int inlineLimit = isUserCall ? BytecodeAbi.MaxInlineUserCallArgs : BytecodeAbi.MaxInlineBuiltinArgs;

        for (int i = 0; i < argCount; i++)
        {
            CallArgTag tag;
            if (i < inlineLimit)
            {
                tag = isUserCall
                    ? BytecodeAbi.UnpackUserCallArgTag(callInsn.Aux, i)
                    : BytecodeAbi.UnpackBuiltinArgTag(callInsn.Aux, i);
            }
            else
            {
                // Spilled tag lives in IntRegisters[intBase + argCount + i].
                int tagRegIdx = intBase + argCount + i;
                if (tagRegIdx > ushort.MaxValue
                    || !TryResolveSingleIntConst(insns, intConsts, fnStart, fnLen, callPc, (ushort)tagRegIdx, getPreds(), out long tagVal))
                {
                    return false;
                }

                tag = (CallArgTag)tagVal;
            }

            if (tag != CallArgTag.ByRef)
            {
                continue;
            }

            int argRegIdx = intBase + i;
            if (argRegIdx > ushort.MaxValue)
            {
                return false;
            }

            if (!TraceByRefArgDefs(
                insns,
                intConsts,
                fnStart,
                fnLen,
                callPc,
                (ushort)argRegIdx,
                getPreds(),
                slotCount,
                liveFromCode,
                byRefSites,
                allowSentinelNoRef: false))
            {
                return false;
            }
        }

        if (isUserCall && BytecodeAbi.HasDynamicCallRefWindow(in callInsn))
        {
            int refBase = BytecodeAbi.GetDynamicCallRefWindowBase(intBase, argCount);
            for (int i = 0; i < argCount; i++)
            {
                int refRegIdx = refBase + i;
                if (refRegIdx > ushort.MaxValue)
                {
                    return false;
                }

                if (!TraceByRefArgDefs(
                    insns,
                    intConsts,
                    fnStart,
                    fnLen,
                    callPc,
                    (ushort)refRegIdx,
                    getPreds(),
                    slotCount,
                    liveFromCode,
                    byRefSites,
                    allowSentinelNoRef: true))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryResolveSingleIntConst(
        Instruction[] insns,
        List<long> intConsts,
        int fnStart,
        int fnLen,
        int usePc,
        ushort reg,
        List<int>[] preds,
        out long value)
    {
        value = 0;
        bool hasValue = false;
        var visited = new HashSet<(int RelPc, ushort Reg)>();
        var queue = new Queue<(int RelPc, ushort Reg)>();

        int startRel = usePc - fnStart;
        foreach (int p in preds[startRel])
        {
            if (visited.Add((p, reg)))
            {
                queue.Enqueue((p, reg));
            }
        }

        while (queue.Count > 0)
        {
            (int rel, ushort curReg) = queue.Dequeue();
            Instruction insn = insns[fnStart + rel];
            if (DefinesIntReg(in insn, curReg))
            {
                long found;
                if (insn.Op == OpCode.LoadIntImm)
                {
                    found = insn.WideImmediate;
                }
                else if (insn.Op == OpCode.LoadIntConst && (uint)insn.Immediate < (uint)intConsts.Count)
                {
                    found = intConsts[insn.Immediate];
                }
                else if (insn.Op == OpCode.MoveInt)
                {
                    foreach (int p in preds[rel])
                    {
                        if (visited.Add((p, insn.B)))
                        {
                            queue.Enqueue((p, insn.B));
                        }
                    }

                    continue;
                }
                else
                {
                    return false;
                }

                if (!hasValue)
                {
                    value = found;
                    hasValue = true;
                }
                else if (value != found)
                {
                    return false;
                }

                continue;
            }

            if (preds[rel].Count == 0)
            {
                return false;
            }

            foreach (int p in preds[rel])
            {
                if (visited.Add((p, curReg)))
                {
                    queue.Enqueue((p, curReg));
                }
            }
        }

        return hasValue;
    }

    private static bool TraceByRefArgDefs(
        Instruction[] insns,
        List<long> intConsts,
        int fnStart,
        int fnLen,
        int callPc,
        ushort argReg,
        List<int>[] preds,
        int slotCount,
        bool[] liveFromCode,
        Dictionary<int, ByRefDefSite> byRefSites,
        bool allowSentinelNoRef)
    {
        var visited = new HashSet<(int RelPc, ushort Reg)>();
        var queue = new Queue<(int RelPc, ushort Reg)>();
        bool foundAnyDef = false;

        int startRel = callPc - fnStart;
        foreach (int p in preds[startRel])
        {
            if (visited.Add((p, argReg)))
            {
                queue.Enqueue((p, argReg));
            }
        }

        while (queue.Count > 0)
        {
            (int rel, ushort curReg) = queue.Dequeue();
            int absPc = fnStart + rel;
            Instruction insn = insns[absPc];

            if (DefinesIntReg(in insn, curReg))
            {
                if (insn.Op == OpCode.LoadIntImm)
                {
                    foundAnyDef = true;
                    if (allowSentinelNoRef && insn.WideImmediate == BytecodeAbi.NoDynamicByRefTarget)
                    {
                        continue;
                    }

                    (int slotId, VariableSlotOrigin origin, _) = BytecodeAbi.UnpackByRefTarget(insn.WideImmediate);
                    if (origin == VariableSlotOrigin.ModuleStatic)
                    {
                        if ((uint)slotId >= (uint)slotCount)
                        {
                            return false;
                        }

                        liveFromCode[slotId] = true;
                        byRefSites[absPc] = new ByRefDefSite(absPc, IsIntConst: false);
                    }

                    continue;
                }

                if (insn.Op == OpCode.LoadIntConst && (uint)insn.Immediate < (uint)intConsts.Count)
                {
                    foundAnyDef = true;
                    long encoded = intConsts[insn.Immediate];
                    if (allowSentinelNoRef && encoded == BytecodeAbi.NoDynamicByRefTarget)
                    {
                        continue;
                    }

                    (int slotId, VariableSlotOrigin origin, _) = BytecodeAbi.UnpackByRefTarget(encoded);
                    if (origin == VariableSlotOrigin.ModuleStatic)
                    {
                        if ((uint)slotId >= (uint)slotCount)
                        {
                            return false;
                        }

                        liveFromCode[slotId] = true;
                        byRefSites[absPc] = new ByRefDefSite(absPc, IsIntConst: true);
                    }

                    continue;
                }

                if (insn.Op == OpCode.MoveInt)
                {
                    foreach (int p in preds[rel])
                    {
                        if (visited.Add((p, insn.B)))
                        {
                            queue.Enqueue((p, insn.B));
                        }
                    }

                    continue;
                }

                if (insn.Op == OpCode.BitOr)
                {
                    // Dynamic ByRef subscript packing (FunctionBytecodeEmitter.Calls.cs):
                    // `BitOr dstReg, shiftedSubscript, basePackedReg` -> trace insn.C.
                    foreach (int p in preds[rel])
                    {
                        if (visited.Add((p, insn.C)))
                        {
                            queue.Enqueue((p, insn.C));
                        }
                    }

                    continue;
                }

                return false;
            }

            if (preds[rel].Count == 0)
            {
                return false;
            }

            foreach (int p in preds[rel])
            {
                if (visited.Add((p, curReg)))
                {
                    queue.Enqueue((p, curReg));
                }
            }
        }

        return foundAnyDef;
    }

    private static bool DefinesIntReg(in Instruction insn, ushort reg)
    {
        switch (insn.Op)
        {
            case OpCode.LoadIntImm:
            case OpCode.LoadIntConst:
            case OpCode.MoveInt:
            case OpCode.AddInt:
            case OpCode.SubInt:
            case OpCode.MulInt:
            case OpCode.DivInt:
            case OpCode.ModInt:
            case OpCode.NegInt:
            case OpCode.PowerInt:
            case OpCode.TimesFloat:
            case OpCode.BitAnd:
            case OpCode.BitOr:
            case OpCode.BitXor:
            case OpCode.BitNot:
            case OpCode.ShiftLeft:
            case OpCode.ShiftRight:
            case OpCode.LogicalAnd:
            case OpCode.LogicalNot:
            case OpCode.CmpEqInt:
            case OpCode.CmpNeInt:
            case OpCode.CmpLtInt:
            case OpCode.CmpLeInt:
            case OpCode.CmpGtInt:
            case OpCode.CmpGeInt:
            case OpCode.CmpEqStr:
            case OpCode.CmpNeStr:
            case OpCode.CmpLtStr:
            case OpCode.CmpLeStr:
            case OpCode.CmpGtStr:
            case OpCode.CmpGeStr:
            case OpCode.ToInt:
            case OpCode.AddIntImm:
            case OpCode.SubIntImm:
            case OpCode.MulIntImm:
            case OpCode.CmpIntImm:
            case OpCode.LoadCharaInt1DImm:
            case OpCode.LoadStaticInt:
            case OpCode.LoadStaticInt1D:
            case OpCode.LoadStaticInt2D:
            case OpCode.LoadStaticInt3D:
            case OpCode.LoadCharaInt1D:
            case OpCode.LoadCharaInt2D:
            case OpCode.LoadRefInt:
            case OpCode.LoadStaticInt1DImm:
            case OpCode.ForStep:
            case OpCode.WaitInput:
            case OpCode.GraphicsCreate:
            case OpCode.GraphicsDispose:
            case OpCode.GraphicsClear:
            case OpCode.SpriteDispose:
            case OpCode.CbgSetGraphics:
            case OpCode.CbgSetButtonMap:
            case OpCode.CbgSetSprite:
            case OpCode.CbgClear:
            case OpCode.BuiltinCallInt:
            case OpCode.DynamicEvalExprInt:
            case OpCode.DynamicGetVarInt:
            case OpCode.DynamicExistVar:
            case OpCode.DynamicExistVarCell:
            case OpCode.IntToReal:
            case OpCode.RealToInt:
            case OpCode.AddReal:
            case OpCode.SubReal:
            case OpCode.MulReal:
            case OpCode.DivReal:
            case OpCode.ModReal:
            case OpCode.NegReal:
            case OpCode.PowerReal:
            case OpCode.CmpEqReal:
            case OpCode.CmpNeReal:
            case OpCode.CmpLtReal:
            case OpCode.CmpLeReal:
            case OpCode.CmpGtReal:
            case OpCode.CmpGeReal:
            case OpCode.LogicalNotReal:
                return insn.A == reg;

            case OpCode.AddStoreStaticInt1DImm:
            {
                BytecodeAbi.UnpackAddStoreAux(insn.Aux, out _, out _, out bool discardDst);
                return !discardDst && insn.A == reg;
            }

            case OpCode.Call:
            case OpCode.CallDynamic:
            case OpCode.TryCall:
                return (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) == 0 && insn.A == reg;

            case OpCode.ForInit:
                return (insn.Aux & 1) != 0 && insn.A == reg;

            default:
                return false;
        }
    }

    private static bool DefinesStrReg(in Instruction insn, ushort reg)
    {
        switch (insn.Op)
        {
            case OpCode.LoadStrConst:
            case OpCode.MoveStr:
            case OpCode.ConcatStr:
            case OpCode.ToStr:
            case OpCode.RealToStr:
            case OpCode.StrFormBuild:
            case OpCode.LoadCharaStr1DImm:
            case OpCode.LoadStaticStr:
            case OpCode.LoadStaticStr1D:
            case OpCode.LoadStaticStr2D:
            case OpCode.LoadStaticStr3D:
            case OpCode.LoadCharaStr1D:
            case OpCode.LoadRefStr:
            case OpCode.LoadStaticStr1DImm:
            case OpCode.BuiltinCallStr:
            case OpCode.DynamicEvalExprStr:
            case OpCode.DynamicEvalStrForm:
            case OpCode.DynamicGetVarStr:
                return insn.A == reg;

            case OpCode.FormatStr1:
            {
                BytecodeAbi.UnpackFormatStr1Aux(insn.Aux, out _, out bool directPrint, out _);
                return !directPrint && insn.A == reg;
            }

            case OpCode.Call:
            case OpCode.CallDynamic:
            case OpCode.TryCall:
                return (insn.Aux & BytecodeAbi.CallExpectsStringReturnBit) != 0 && insn.A == reg;

            default:
                return false;
        }
    }

    private readonly record struct StrShape(bool IsExact, string? Exact, string? LeadingPrefix);

    private static bool TryCollectStrArgShapes(
        Instruction[] insns,
        string[] strConsts,
        int fnStart,
        int usePc,
        ushort strReg,
        List<int>[] preds,
        List<StrShape> shapes,
        int depth = 0)
    {
        if (depth > 8)
        {
            return false;
        }

        var visited = new HashSet<(int RelPc, ushort Reg)>();
        var queue = new Queue<(int RelPc, ushort Reg)>();
        int startRel = usePc - fnStart;
        foreach (int p in preds[startRel])
        {
            if (visited.Add((p, strReg)))
            {
                queue.Enqueue((p, strReg));
            }
        }

        bool foundAny = false;
        while (queue.Count > 0)
        {
            (int rel, ushort curReg) = queue.Dequeue();
            int absPc = fnStart + rel;
            Instruction insn = insns[absPc];
            if (DefinesStrReg(in insn, curReg))
            {
                foundAny = true;
                if (insn.Op == OpCode.LoadStrConst && (uint)insn.Immediate < (uint)strConsts.Length)
                {
                    shapes.Add(new StrShape(true, strConsts[insn.Immediate], strConsts[insn.Immediate]));
                    continue;
                }

                if (insn.Op == OpCode.MoveStr)
                {
                    foreach (int p in preds[rel])
                    {
                        if (visited.Add((p, insn.B)))
                        {
                            queue.Enqueue((p, insn.B));
                        }
                    }

                    continue;
                }

                if (insn.Op == OpCode.FormatStr1 && (uint)insn.Immediate < (uint)strConsts.Length)
                {
                    string combined = strConsts[insn.Immediate];
                    int prefLen = Math.Min(insn.C, combined.Length);
                    shapes.Add(new StrShape(false, null, combined[..prefLen]));
                    continue;
                }

                if (insn.Op == OpCode.ConcatStr)
                {
                    var leftShapes = new List<StrShape>(2);
                    if (!TryCollectStrArgShapes(insns, strConsts, fnStart, absPc, insn.B, preds, leftShapes, depth + 1))
                    {
                        return false;
                    }

                    foreach (StrShape ls in leftShapes)
                    {
                        shapes.Add(new StrShape(false, null, ls.IsExact ? ls.Exact : ls.LeadingPrefix));
                    }

                    continue;
                }

                if (insn.Op == OpCode.StrFormBuild)
                {
                    string? lead = TryExtractStrFormLeadingLiteral(insns, strConsts, fnStart, rel);
                    if (lead is null)
                    {
                        return false;
                    }

                    shapes.Add(new StrShape(false, null, lead));
                    continue;
                }

                return false;
            }

            if (preds[rel].Count == 0)
            {
                return false;
            }

            foreach (int p in preds[rel])
            {
                if (visited.Add((p, curReg)))
                {
                    queue.Enqueue((p, curReg));
                }
            }
        }

        return foundAny;
    }

    private static string? TryExtractStrFormLeadingLiteral(
        Instruction[] insns,
        string[] strConsts,
        int fnStart,
        int buildRel)
    {
        // Linear backward scan inside the same basic region matching nested StrForm depth.
        int nesting = 0;
        for (int rel = buildRel - 1; rel >= 0; rel--)
        {
            Instruction insn = insns[fnStart + rel];
            if (OpCodeTraits.HasPcImmediate(insn.Op) || OpCodeTraits.IsJumpTable(insn.Op))
            {
                return null;
            }

            if (insn.Op == OpCode.StrFormBuild)
            {
                nesting++;
                continue;
            }

            if (insn.Op == OpCode.StrFormBegin)
            {
                if (nesting > 0)
                {
                    nesting--;
                    continue;
                }

                if (rel + 1 < buildRel)
                {
                    Instruction first = insns[fnStart + rel + 1];
                    if (first.Op == OpCode.StrFormAppendLiteral && (uint)first.Immediate < (uint)strConsts.Length)
                    {
                        return strConsts[first.Immediate];
                    }
                }

                return string.Empty;
            }

            if (insn.Op is OpCode.StrFormAppendLiteral or OpCode.StrFormAppendInt
                or OpCode.StrFormAppendStr or OpCode.StrFormAppendReal or OpCode.StrFormAppendFormatted
                && insn.Aux != 0xFFFE
                && (insn.Aux & BytecodeAbi.StrFormImplicitBeginBit) != 0)
            {
                if (nesting > 0)
                {
                    nesting--;
                    continue;
                }

                return insn.Op == OpCode.StrFormAppendLiteral && (uint)insn.Immediate < (uint)strConsts.Length
                    ? strConsts[insn.Immediate]
                    : string.Empty;
            }
        }

        return null;
    }

    private static void ClassifyVarNameReflectionArg(
        Instruction[] insns,
        string[] strConsts,
        int fnStart,
        int fnLen,
        int pc,
        ushort strReg,
        int enclosingFuncId,
        string enclosingFuncName,
        Func<List<int>[]> getPreds,
        Action<string> recordExplicitPin,
        bool[] selfPinnedFuncIds,
        Action<string> recordUnconstrained)
    {
        _ = fnLen;
        var shapes = new List<StrShape>(2);
        if (!TryCollectStrArgShapes(insns, strConsts, fnStart, pc, strReg, getPreds(), shapes))
        {
            recordUnconstrained(enclosingFuncName);
            return;
        }

        foreach (StrShape shape in shapes)
        {
            if (shape.IsExact && shape.Exact is not null)
            {
                ReadOnlySpan<char> span = shape.Exact.AsSpan().Trim();
                int atIdx = span.IndexOf('@');
                if (atIdx >= 0)
                {
                    ReadOnlySpan<char> afterAt = span[(atIdx + 1)..];
                    int colonIdx = afterAt.IndexOf(':');
                    ReadOnlySpan<char> targetFn = (colonIdx >= 0 ? afterAt[..colonIdx] : afterAt).Trim();
                    if (targetFn.IsEmpty)
                    {
                        recordUnconstrained(enclosingFuncName);
                    }
                    else
                    {
                        recordExplicitPin(targetFn.ToString());
                    }

                    continue;
                }

                int sep = span.IndexOf(':');
                ReadOnlySpan<char> baseName = (sep >= 0 ? span[..sep] : span).Trim();
                if (IsSixFamilyName(baseName))
                {
                    selfPinnedFuncIds[enclosingFuncId] = true;
                }

                continue;
            }

            if (shape.LeadingPrefix is not null)
            {
                ReadOnlySpan<char> pref = shape.LeadingPrefix.AsSpan().TrimStart();
                int atIdx = pref.IndexOf('@');
                if (atIdx >= 0)
                {
                    ReadOnlySpan<char> afterAt = pref[(atIdx + 1)..];
                    int colonIdx = afterAt.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        ReadOnlySpan<char> targetFn = afterAt[..colonIdx].Trim();
                        if (!targetFn.IsEmpty)
                        {
                            recordExplicitPin(targetFn.ToString());
                            continue;
                        }
                    }

                    recordUnconstrained(enclosingFuncName);
                    continue;
                }

                int colonBeforeDyn = pref.IndexOf(':');
                if (colonBeforeDyn > 0)
                {
                    ReadOnlySpan<char> baseName = pref[..colonBeforeDyn].Trim();
                    if (IsSixFamilyName(baseName))
                    {
                        selfPinnedFuncIds[enclosingFuncId] = true;
                    }

                    // Prefix terminates the variable identifier with ':' before any dynamic segment: safe!
                    continue;
                }
            }

            recordUnconstrained(enclosingFuncName);
        }
    }

    private static void ClassifyExprOrFormReflectionArg(
        Instruction[] insns,
        string[] strConsts,
        int fnStart,
        int fnLen,
        int pc,
        ushort strReg,
        int enclosingFuncId,
        string enclosingFuncName,
        HashSet<string> knownFuncNames,
        Func<List<int>[]> getPreds,
        Action<string> recordExplicitPin,
        bool[] selfPinnedFuncIds,
        Action<string> recordUnconstrained)
    {
        _ = fnLen;
        var shapes = new List<StrShape>(2);
        if (!TryCollectStrArgShapes(insns, strConsts, fnStart, pc, strReg, getPreds(), shapes))
        {
            recordUnconstrained(enclosingFuncName);
            return;
        }

        foreach (StrShape shape in shapes)
        {
            if (!shape.IsExact || shape.Exact is null)
            {
                recordUnconstrained(enclosingFuncName);
                return;
            }

            ReadOnlySpan<char> text = shape.Exact.AsSpan();
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '@')
                {
                    int start = i + 1;
                    int end = start;
                    while (end < text.Length && IsIdentPart(text[end]))
                    {
                        end++;
                    }

                    if (end > start)
                    {
                        string candidate = text[start..end].ToString();
                        if (knownFuncNames.Contains(candidate))
                        {
                            recordExplicitPin(candidate);
                        }
                    }

                    i = end - 1;
                }
                else if (IsIdentStart(ch))
                {
                    int start = i;
                    int end = i + 1;
                    while (end < text.Length && IsIdentPart(text[end]))
                    {
                        end++;
                    }

                    if (IsSixFamilyName(text[start..end]) && (end >= text.Length || text[end] != '@'))
                    {
                        selfPinnedFuncIds[enclosingFuncId] = true;
                    }

                    i = end - 1;
                }
            }
        }
    }

    private static bool IsSixFamilyName(ReadOnlySpan<char> name) =>
        name.Equals("LOCAL", StringComparison.OrdinalIgnoreCase)
        || name.Equals("LOCALS", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ARG", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ARGS", StringComparison.OrdinalIgnoreCase)
        || name.Equals("LOCALF", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ARGF", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentStart(char c) =>
        char.IsLetter(c) || c == '_';

    private static bool IsIdentPart(char c) =>
        char.IsLetterOrDigit(c) || c == '_';

    // =========================================================================
    // Pass ⑤ — Release SourceMap Strip & Header-File Compaction
    // =========================================================================

    private static SourceMap RunPass5_StripReleaseSourceMap(SourceMap sourceMap, FunctionDescriptor[] functions)
    {
        if (sourceMap.Files.Count == 0)
        {
            return SourceMap.Empty;
        }

        var usedFileIds = new HashSet<int>();
        for (int f = 0; f < functions.Length; f++)
        {
            if (functions[f].HeaderFileId >= 0)
            {
                usedFileIds.Add(functions[f].HeaderFileId);
            }
        }

        if (usedFileIds.Count == 0)
        {
            return SourceMap.Empty;
        }

        var keptList = new List<SourceFileEntry>(usedFileIds.Count);
        var fileIdRemap = new Dictionary<int, int>(usedFileIds.Count);

        // SourceMap.Files is already sorted by ascending FileId, ensuring 100% deterministic IDs.
        foreach (SourceFileEntry entry in sourceMap.Files)
        {
            if (usedFileIds.Contains(entry.FileId))
            {
                int newId = keptList.Count;
                fileIdRemap[entry.FileId] = newId;
                keptList.Add(new SourceFileEntry(newId, entry.VirtualPath, entry.DisplayName));
            }
        }

        for (int f = 0; f < functions.Length; f++)
        {
            int oldId = functions[f].HeaderFileId;
            if (oldId >= 0 && fileIdRemap.TryGetValue(oldId, out int newId) && newId != oldId)
            {
                functions[f] = functions[f] with { HeaderFileId = newId };
            }
        }

        return SourceMap.CreateFromOwnedArrays([.. keptList], []);
    }

    // =========================================================================
    // Pass ⑥ — Release Strict Identical Code Folding (ICF)
    // =========================================================================

    private static bool RunPass6_StrictIcf(
        SymbolTable symbols,
        ref Instruction[] insns,
        DenseIntJumpTable[] denseTables,
        SparseIntJumpTable[] sparseTables,
        StringJumpTable[] strTables,
        FunctionDescriptor[] functions)
    {
        if (functions.Length <= 1 || insns.Length == 0)
        {
            return false;
        }

        IReadOnlyList<UserFunctionSymbol> symFunctions = symbols.AllFunctions;
        if (symFunctions.Count != functions.Length)
        {
            return false;
        }

        int[] canonicalOf = new int[functions.Length];
        var buckets = new Dictionary<ulong, List<int>>(functions.Length);
        int mergedCount = 0;

        for (int f = 0; f < functions.Length; f++)
        {
            FunctionDescriptor fn = functions[f];
            if (fn.InstructionCount <= 0 || fn.EntryPc < 0 || fn.EntryPc + fn.InstructionCount > insns.Length)
            {
                canonicalOf[f] = f;
                continue;
            }

            ulong hash = ComputeCanonicalBodyHash(in fn, symFunctions[f], insns, denseTables, sparseTables, strTables);
            if (!buckets.TryGetValue(hash, out List<int>? bucket))
            {
                bucket = [f];
                buckets[hash] = bucket;
                canonicalOf[f] = f;
                continue;
            }

            int match = -1;
            for (int k = 0; k < bucket.Count; k++)
            {
                int candidate = bucket[k];
                if (AreBodiesStrictlyIdentical(
                    functions[candidate], symFunctions[candidate],
                    fn, symFunctions[f],
                    insns, denseTables, sparseTables, strTables))
                {
                    match = candidate;
                    break;
                }
            }

            if (match >= 0)
            {
                canonicalOf[f] = match;
                mergedCount++;
            }
            else
            {
                bucket.Add(f);
                canonicalOf[f] = f;
            }
        }

        if (mergedCount == 0)
        {
            return false;
        }

        // Compact canonical bodies deterministically in ascending FunctionDescriptor index order.
        var newInsns = new List<Instruction>(insns.Length);
        int[] canonicalNewEntryPc = new int[functions.Length];
        Array.Fill(canonicalNewEntryPc, -1);

        for (int f = 0; f < functions.Length; f++)
        {
            if (canonicalOf[f] != f)
            {
                continue;
            }

            FunctionDescriptor fn = functions[f];
            int oldEntry = fn.EntryPc;
            int len = fn.InstructionCount;
            int newEntry = newInsns.Count;
            canonicalNewEntryPc[f] = newEntry;

            if (len <= 0 || oldEntry < 0 || oldEntry + len > insns.Length)
            {
                continue;
            }

            int delta = newEntry - oldEntry;
            for (int rel = 0; rel < len; rel++)
            {
                Instruction insn = insns[oldEntry + rel];
                if (OpCodeTraits.HasPcImmediate(insn.Op))
                {
                    insn = insn with { Immediate = insn.Immediate + delta };
                }

                // JumpTable / JumpTableStr store position-independent offsets relative to insnPc; no relocation needed!
                newInsns.Add(insn);
            }
        }

        for (int f = 0; f < functions.Length; f++)
        {
            int canon = canonicalOf[f];
            int newEntry = canonicalNewEntryPc[canon];
            FunctionDescriptor fn = functions[f];
            int oldEntry = fn.EntryPc;

            if (newEntry != oldEntry)
            {
                functions[f] = fn with { EntryPc = newEntry };
            }

            UserFunctionSymbol symFn = symFunctions[f];
            int relRestart = symFn.RestartBodyPc - oldEntry;
            symFn.EntryPc = newEntry;
            symFn.RestartBodyPc = newEntry + relRestart;

            if (symFn.DollarLabels.Count > 0 && newEntry != oldEntry)
            {
                int labelDelta = newEntry - oldEntry;
                string[] keys = [.. symFn.DollarLabels.Keys];
                for (int k = 0; k < keys.Length; k++)
                {
                    symFn.DollarLabels[keys[k]] += labelDelta;
                }
            }
        }

        insns = [.. newInsns];
        return true;
    }

    private static ulong ComputeCanonicalBodyHash(
        in FunctionDescriptor fn,
        UserFunctionSymbol symFn,
        Instruction[] insns,
        DenseIntJumpTable[] denseTables,
        SparseIntJumpTable[] sparseTables,
        StringJumpTable[] strTables)
    {
        ulong h = FnvOffsetBasis;
        h = HashInt(h, fn.InstructionCount);
        h = HashInt(h, fn.IsMethodFunction ? 1 : 0);
        h = HashInt(h, fn.MethodReturnKind.HasValue ? (int)fn.MethodReturnKind.Value : -1);
        h = HashInt(h, symFn.RestartBodyPc - fn.EntryPc);

        // Frame-local & ref slot signature (0..K-1).
        int localSigCount = 0;
        for (int i = 0; i < fn.LocalVariables.Length; i++)
        {
            VariableSlotDescriptor loc = fn.LocalVariables[i];
            if (loc.Scope is not (VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference))
            {
                continue;
            }

            localSigCount++;
            h = HashInt(h, loc.SlotId);
            h = HashInt(h, (int)loc.ValueKind);
            h = HashInt(h, (int)loc.Scope);
            int dLen = loc.Dimensions.IsDefault ? 0 : loc.Dimensions.Length;
            h = HashInt(h, dLen);
            for (int d = 0; d < dLen; d++)
            {
                h = HashInt(h, loc.Dimensions[d]);
            }
        }

        h = HashInt(h, localSigCount);

        int entry = fn.EntryPc;
        int len = fn.InstructionCount;
        for (int rel = 0; rel < len; rel++)
        {
            Instruction insn = insns[entry + rel];
            h = HashInt(h, (int)insn.Op);
            h = HashInt(h, insn.Aux);
            h = HashInt(h, insn.A);
            h = HashInt(h, insn.B);
            h = HashInt(h, insn.C);
            h = HashInt(h, insn.D);

            if (insn.Op == OpCode.JumpTable)
            {
                if (insn.Aux == 0 && (uint)insn.Immediate < (uint)denseTables.Length)
                {
                    h = HashDenseTable(h, denseTables[insn.Immediate]);
                }
                else if (insn.Aux == 1 && (uint)insn.Immediate < (uint)sparseTables.Length)
                {
                    h = HashSparseTable(h, sparseTables[insn.Immediate]);
                }
                else
                {
                    h = HashInt(h, insn.Immediate);
                }
            }
            else if (insn.Op == OpCode.JumpTableStr && (uint)insn.Immediate < (uint)strTables.Length)
            {
                h = HashStringTable(h, strTables[insn.Immediate]);
            }
            else
            {
                int normImm = OpCodeTraits.HasPcImmediate(insn.Op) ? insn.Immediate - entry : insn.Immediate;
                h = HashInt(h, normImm);
            }
        }

        return h;
    }

    private static bool AreBodiesStrictlyIdentical(
        FunctionDescriptor a,
        UserFunctionSymbol symA,
        FunctionDescriptor b,
        UserFunctionSymbol symB,
        Instruction[] insns,
        DenseIntJumpTable[] denseTables,
        SparseIntJumpTable[] sparseTables,
        StringJumpTable[] strTables)
    {
        if (a.InstructionCount != b.InstructionCount
            || a.IsMethodFunction != b.IsMethodFunction
            || a.MethodReturnKind != b.MethodReturnKind
            || (symA.RestartBodyPc - a.EntryPc) != (symB.RestartBodyPc - b.EntryPc))
        {
            return false;
        }

        if (!HaveIdenticalFrameLocalSignatures(a.LocalVariables, b.LocalVariables))
        {
            return false;
        }

        int entryA = a.EntryPc;
        int entryB = b.EntryPc;
        int len = a.InstructionCount;
        for (int rel = 0; rel < len; rel++)
        {
            Instruction ia = insns[entryA + rel];
            Instruction ib = insns[entryB + rel];
            if (ia.Op != ib.Op || ia.Aux != ib.Aux || ia.A != ib.A
                || ia.B != ib.B || ia.C != ib.C || ia.D != ib.D)
            {
                return false;
            }

            if (ia.Op == OpCode.JumpTable)
            {
                if (ia.Aux == 0)
                {
                    if ((uint)ia.Immediate >= (uint)denseTables.Length || (uint)ib.Immediate >= (uint)denseTables.Length)
                    {
                        return false;
                    }

                    if (!AreDenseTablesEqual(denseTables[ia.Immediate], denseTables[ib.Immediate]))
                    {
                        return false;
                    }

                    continue;
                }

                if (ia.Aux == 1)
                {
                    if ((uint)ia.Immediate >= (uint)sparseTables.Length || (uint)ib.Immediate >= (uint)sparseTables.Length)
                    {
                        return false;
                    }

                    if (!AreSparseTablesEqual(sparseTables[ia.Immediate], sparseTables[ib.Immediate]))
                    {
                        return false;
                    }

                    continue;
                }

                return false;
            }

            if (ia.Op == OpCode.JumpTableStr)
            {
                if ((uint)ia.Immediate >= (uint)strTables.Length || (uint)ib.Immediate >= (uint)strTables.Length)
                {
                    return false;
                }

                if (!AreStringTablesEqual(strTables[ia.Immediate], strTables[ib.Immediate]))
                {
                    return false;
                }

                continue;
            }

            int immA = OpCodeTraits.HasPcImmediate(ia.Op) ? ia.Immediate - entryA : ia.Immediate;
            int immB = OpCodeTraits.HasPcImmediate(ib.Op) ? ib.Immediate - entryB : ib.Immediate;
            if (immA != immB)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HaveIdenticalFrameLocalSignatures(
        ImmutableArray<VariableSlotDescriptor> localsA,
        ImmutableArray<VariableSlotDescriptor> localsB)
    {
        int i = 0;
        int j = 0;
        while (true)
        {
            while (i < localsA.Length && localsA[i].Scope is not (VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference))
            {
                i++;
            }

            while (j < localsB.Length && localsB[j].Scope is not (VariableScopeKind.FunctionDynamic or VariableScopeKind.Reference))
            {
                j++;
            }

            bool endA = i >= localsA.Length;
            bool endB = j >= localsB.Length;
            if (endA || endB)
            {
                return endA == endB;
            }

            VariableSlotDescriptor la = localsA[i++];
            VariableSlotDescriptor lb = localsB[j++];
            if (la.SlotId != lb.SlotId || la.ValueKind != lb.ValueKind || la.Scope != lb.Scope)
            {
                return false;
            }

            int lenA = la.Dimensions.IsDefault ? 0 : la.Dimensions.Length;
            int lenB = lb.Dimensions.IsDefault ? 0 : lb.Dimensions.Length;
            if (lenA != lenB)
            {
                return false;
            }

            for (int d = 0; d < lenA; d++)
            {
                if (la.Dimensions[d] != lb.Dimensions[d])
                {
                    return false;
                }
            }
        }
    }

    private static ulong HashInt(ulong h, int value)
    {
        unchecked
        {
            h ^= (uint)value;
            return h * FnvPrime;
        }
    }

    private static ulong HashLong(ulong h, long value)
    {
        unchecked
        {
            ulong u = (ulong)value;
            h = HashInt(h, (int)u);
            return HashInt(h, (int)(u >> 32));
        }
    }

    private static ulong HashDenseTable(ulong h, DenseIntJumpTable t)
    {
        h = HashLong(h, t.MinKey);
        h = HashInt(h, t.DefaultRelPc);
        h = HashInt(h, t.RelTargets.Length);
        for (int i = 0; i < t.RelTargets.Length; i++)
        {
            h = HashInt(h, t.RelTargets[i]);
        }

        return h;
    }

    private static bool AreDenseTablesEqual(DenseIntJumpTable a, DenseIntJumpTable b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.MinKey != b.MinKey || a.DefaultRelPc != b.DefaultRelPc || a.RelTargets.Length != b.RelTargets.Length)
        {
            return false;
        }

        return a.RelTargets.AsSpan().SequenceEqual(b.RelTargets.AsSpan());
    }

    private static ulong HashSparseTable(ulong h, SparseIntJumpTable t)
    {
        h = HashInt(h, t.DefaultRelPc);
        h = HashInt(h, t.Keys.Length);
        for (int i = 0; i < t.Keys.Length; i++)
        {
            h = HashLong(h, t.Keys[i]);
            h = HashInt(h, t.RelTargets[i]);
        }

        return h;
    }

    private static bool AreSparseTablesEqual(SparseIntJumpTable a, SparseIntJumpTable b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.DefaultRelPc != b.DefaultRelPc || a.Keys.Length != b.Keys.Length || a.RelTargets.Length != b.RelTargets.Length)
        {
            return false;
        }

        return a.Keys.AsSpan().SequenceEqual(b.Keys.AsSpan())
            && a.RelTargets.AsSpan().SequenceEqual(b.RelTargets.AsSpan());
    }

    private static ulong HashStringTable(ulong h, StringJumpTable t)
    {
        h = HashInt(h, t.DefaultRelPc);
        h = HashInt(h, t.StringConstantIndices.Length);
        for (int i = 0; i < t.StringConstantIndices.Length; i++)
        {
            h = HashInt(h, t.StringConstantIndices[i]);
            h = HashInt(h, t.RelTargets[i]);
        }

        return h;
    }

    private static bool AreStringTablesEqual(StringJumpTable a, StringJumpTable b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.DefaultRelPc != b.DefaultRelPc
            || a.StringConstantIndices.Length != b.StringConstantIndices.Length
            || a.RelTargets.Length != b.RelTargets.Length)
        {
            return false;
        }

        return a.StringConstantIndices.AsSpan().SequenceEqual(b.StringConstantIndices.AsSpan())
            && a.RelTargets.AsSpan().SequenceEqual(b.RelTargets.AsSpan());
    }

    // =========================================================================
    // Single-Pass Constant Pool & JumpTable Pruning + Deterministic Dedup
    // =========================================================================

    private static void RunConstantPoolAndJumpTablePruning(
        Instruction[] insns,
        ref List<long> intConsts,
        ref string[] strConsts,
        ref DenseIntJumpTable[] denseTables,
        ref SparseIntJumpTable[] sparseTables,
        ref StringJumpTable[] strTables)
    {
        int intCount = intConsts.Count;
        int strCount = strConsts.Length;
        int denseCount = denseTables.Length;
        int sparseCount = sparseTables.Length;
        int strTableCount = strTables.Length;

        bool[] intLive = intCount > 0 ? new bool[intCount] : [];
        bool[] strLive = strCount > 0 ? new bool[strCount] : [];
        bool[] denseLive = denseCount > 0 ? new bool[denseCount] : [];
        bool[] sparseLive = sparseCount > 0 ? new bool[sparseCount] : [];
        bool[] strTableLive = strTableCount > 0 ? new bool[strTableCount] : [];

        // Scan compacted instruction array ONCE (never per FunctionDescriptor!) so ICF-shared bodies are never double-remapped.
        for (int pc = 0; pc < insns.Length; pc++)
        {
            Instruction insn = insns[pc];
            switch (insn.Op)
            {
                case OpCode.LoadIntConst:
                    if ((uint)insn.Immediate < (uint)intCount)
                    {
                        intLive[insn.Immediate] = true;
                    }

                    break;

                case OpCode.TimesFloat:
                    if (insn.Aux != 1 && (uint)insn.Immediate < (uint)intCount)
                    {
                        intLive[insn.Immediate] = true;
                    }

                    break;

                case OpCode.JumpTable:
                    if (insn.Aux == 0 && (uint)insn.Immediate < (uint)denseCount)
                    {
                        denseLive[insn.Immediate] = true;
                    }
                    else if (insn.Aux == 1 && (uint)insn.Immediate < (uint)sparseCount)
                    {
                        sparseLive[insn.Immediate] = true;
                    }

                    break;

                case OpCode.JumpTableStr:
                    if ((uint)insn.Immediate < (uint)strTableCount && !strTableLive[insn.Immediate])
                    {
                        strTableLive[insn.Immediate] = true;
                        ImmutableArray<int> sIndices = strTables[insn.Immediate].StringConstantIndices;
                        for (int k = 0; k < sIndices.Length; k++)
                        {
                            int sIdx = sIndices[k];
                            if ((uint)sIdx < (uint)strCount)
                            {
                                strLive[sIdx] = true;
                            }
                        }
                    }

                    break;

                case OpCode.LoadStrConst:
                case OpCode.FormatStr1:
                case OpCode.StrFormAppendLiteral:
                case OpCode.CallEventGroup:
                case OpCode.CallSharpPlugin:
                    if ((uint)insn.Immediate < (uint)strCount)
                    {
                        strLive[insn.Immediate] = true;
                    }

                    break;

                case OpCode.ReturnStr:
                    if (insn.Aux == 1 && (uint)insn.Immediate < (uint)strCount)
                    {
                        strLive[insn.Immediate] = true;
                    }

                    break;

                case OpCode.Print:
                case OpCode.PrintLine:
                case OpCode.PrintWait:
                case OpCode.PrintSingle:
                case OpCode.PrintColumn:
                case OpCode.ReuseLastLine:
                case OpCode.HtmlPrint:
                    if (((PrintModifierFlags)insn.Aux & PrintModifierFlags.ConstString) != 0
                        && (uint)insn.Immediate < (uint)strCount)
                    {
                        strLive[insn.Immediate] = true;
                    }

                    break;
            }
        }

        int[]? intRemap = null;
        if (intCount > 0)
        {
            int keptInts = 0;
            for (int k = 0; k < intCount; k++)
            {
                if (intLive[k]) keptInts++;
            }

            if (keptInts < intCount)
            {
                intRemap = new int[intCount];
                var compactedInts = new List<long>(keptInts);
                for (int k = 0; k < intCount; k++)
                {
                    if (intLive[k])
                    {
                        intRemap[k] = compactedInts.Count;
                        compactedInts.Add(intConsts[k]);
                    }
                    else
                    {
                        intRemap[k] = -1;
                    }
                }

                intConsts = compactedInts;
            }
        }

        int[]? strRemap = null;
        if (strCount > 0)
        {
            int keptStrs = 0;
            for (int k = 0; k < strCount; k++)
            {
                if (strLive[k]) keptStrs++;
            }

            if (keptStrs < strCount)
            {
                strRemap = new int[strCount];
                var compactedStrs = new string[keptStrs];
                int dst = 0;
                for (int k = 0; k < strCount; k++)
                {
                    if (strLive[k])
                    {
                        strRemap[k] = dst;
                        compactedStrs[dst++] = strConsts[k];
                    }
                    else
                    {
                        strRemap[k] = -1;
                    }
                }

                strConsts = compactedStrs;
            }
        }

        // Remap StringJumpTable StringConstantIndices before deduplication so identical tables hash identically.
        if (strRemap is not null && strTableCount > 0)
        {
            for (int t = 0; t < strTableCount; t++)
            {
                if (!strTableLive[t])
                {
                    continue;
                }

                StringJumpTable oldTbl = strTables[t];
                ImmutableArray<int> oldIdx = oldTbl.StringConstantIndices;
                int[]? remappedIdx = null;
                for (int k = 0; k < oldIdx.Length; k++)
                {
                    int s = oldIdx[k];
                    if ((uint)s < (uint)strRemap.Length)
                    {
                        int mapped = strRemap[s];
                        if (mapped >= 0 && mapped != s)
                        {
                            remappedIdx ??= [.. oldIdx];
                            remappedIdx[k] = mapped;
                        }
                    }
                }

                if (remappedIdx is not null)
                {
                    strTables[t] = new StringJumpTable(oldTbl.DefaultRelPc, [.. remappedIdx], oldTbl.RelTargets);
                }
            }
        }

        int[]? denseRemap = CompactAndDeduplicateTables(ref denseTables, denseLive, HashDenseTable, AreDenseTablesEqual);
        int[]? sparseRemap = CompactAndDeduplicateTables(ref sparseTables, sparseLive, HashSparseTable, AreSparseTablesEqual);
        int[]? strTableRemap = CompactAndDeduplicateTables(ref strTables, strTableLive, HashStringTable, AreStringTablesEqual);

        if (intRemap is null && strRemap is null && denseRemap is null && sparseRemap is null && strTableRemap is null)
        {
            return;
        }

        for (int pc = 0; pc < insns.Length; pc++)
        {
            Instruction insn = insns[pc];
            if (insn.Op == OpCode.JumpTable)
            {
                int[]? tblRemap = insn.Aux == 0 ? denseRemap : (insn.Aux == 1 ? sparseRemap : null);
                if (tblRemap is not null && (uint)insn.Immediate < (uint)tblRemap.Length)
                {
                    int mapped = tblRemap[insn.Immediate];
                    if (mapped >= 0 && mapped != insn.Immediate)
                    {
                        insns[pc] = insn with { Immediate = mapped };
                    }
                }

                continue;
            }

            if (insn.Op == OpCode.JumpTableStr)
            {
                if (strTableRemap is not null && (uint)insn.Immediate < (uint)strTableRemap.Length)
                {
                    int mapped = strTableRemap[insn.Immediate];
                    if (mapped >= 0 && mapped != insn.Immediate)
                    {
                        insns[pc] = insn with { Immediate = mapped };
                    }
                }

                continue;
            }

            if (intRemap is not null
                && (insn.Op == OpCode.LoadIntConst || (insn.Op == OpCode.TimesFloat && insn.Aux != 1)))
            {
                if ((uint)insn.Immediate < (uint)intRemap.Length)
                {
                    int mapped = intRemap[insn.Immediate];
                    if (mapped >= 0 && mapped != insn.Immediate)
                    {
                        insns[pc] = insn with { Immediate = mapped };
                    }
                }

                continue;
            }

            if (strRemap is not null)
            {
                bool usesStrConst = insn.Op is OpCode.LoadStrConst
                    or OpCode.FormatStr1
                    or OpCode.StrFormAppendLiteral
                    or OpCode.CallEventGroup
                    or OpCode.CallSharpPlugin
                    || (insn.Op == OpCode.ReturnStr && insn.Aux == 1)
                    || (insn.Op is OpCode.Print or OpCode.PrintLine or OpCode.PrintWait
                        or OpCode.PrintSingle or OpCode.PrintColumn or OpCode.ReuseLastLine or OpCode.HtmlPrint
                        && ((PrintModifierFlags)insn.Aux & PrintModifierFlags.ConstString) != 0);

                if (usesStrConst && (uint)insn.Immediate < (uint)strRemap.Length)
                {
                    int mapped = strRemap[insn.Immediate];
                    if (mapped >= 0 && mapped != insn.Immediate)
                    {
                        insns[pc] = insn with { Immediate = mapped };
                    }
                }
            }
        }
    }

    private static int[]? CompactAndDeduplicateTables<T>(
        ref T[] tables,
        bool[] live,
        Func<ulong, T, ulong> hasher,
        Func<T, T, bool> equals)
    {
        int count = tables.Length;
        if (count == 0)
        {
            return null;
        }

        var remap = new int[count];
        var kept = new List<T>(count);
        var buckets = new Dictionary<ulong, List<int>>(count);
        bool changed = false;

        for (int i = 0; i < count; i++)
        {
            if (!live[i])
            {
                remap[i] = -1;
                changed = true;
                continue;
            }

            T candidate = tables[i];
            ulong h = hasher(FnvOffsetBasis, candidate);
            int existingIdx = -1;
            if (buckets.TryGetValue(h, out List<int>? bucket))
            {
                for (int b = 0; b < bucket.Count; b++)
                {
                    int idx = bucket[b];
                    if (equals(kept[idx], candidate))
                    {
                        existingIdx = idx;
                        break;
                    }
                }
            }
            else
            {
                bucket = [];
                buckets[h] = bucket;
            }

            if (existingIdx >= 0)
            {
                remap[i] = existingIdx;
                changed = true;
            }
            else
            {
                int newIdx = kept.Count;
                kept.Add(candidate);
                bucket.Add(newIdx);
                remap[i] = newIdx;
                if (newIdx != i)
                {
                    changed = true;
                }
            }
        }

        if (!changed)
        {
            return null;
        }

        tables = [.. kept];
        return remap;
    }
}
