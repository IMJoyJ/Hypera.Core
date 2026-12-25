using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Runtime;

namespace Hypera.Compiler;

/// <summary>
/// Per-function post-emit CFG optimizer and 3-tier aggressive dead-code eliminator (ADCE).
/// Operates strictly within a single function's <c>[fn.EntryPc .. fn.EntryPc + count)</c> window
/// immediately after label patching and epilogue emission so cross-function PCs never collide.
/// <para>
/// Passes (all skipped when <see cref="BytecodeOptimizationProfile.DebugUnoptimized"/>):
/// <list type="bullet">
///   <item><description>Pass A — Local peepholes: <c>JumpIf*(pc+2); Jump target</c> inversion and dead integer <c>LogicalNot + JumpIf*</c> flipping (never <see cref="OpCode.LogicalNotReal"/>).</description></item>
///   <item><description>Pass B — Jump-chain compression with canonical cycle detection (never chasing <see cref="OpCode.BeginDebugGuard"/>!) and redundant <c>Jump(pc+1)</c> removal.</description></item>
///   <item><description>Pass C — 3-tier empty pure <c>IF</c>/<c>SELECTCASE</c> ADCE (Tier 1 throw-free in <c>DebugOptimized</c>+<c>Release</c>; Tier 2 4-bit <c>validCharaMask</c> + canonical <c>NO</c> guard in <c>Release</c>; Tier 3 opt-in <see cref="CompilerOptions.AdceElideBoundsChecks"/>).</description></item>
///   <item><description>Pass D — Unreachable code and dead trailing epilogue <c>Return*</c> removal.</description></item>
/// </list>
/// </para>
/// </summary>
internal static class BytecodeCfgOptimizer
{
    private const int MaxIterations = 8;
    private const int MaxJumpHops = 1024;

    private const byte TargetCharaBit = 1 << 0;
    private const byte MasterCharaBit = 1 << 1;
    private const byte PlayerCharaBit = 1 << 2;
    private const byte AssiCharaBit = 1 << 3;
    private const byte AllCharaBits = TargetCharaBit | MasterCharaBit | PlayerCharaBit | AssiCharaBit;
    private const byte UnvisitedMask = 0xFF;

    internal enum RegValueTag : byte
    {
        Unknown = 0,
        ConstInt = 1,
        CharaVarZero = 2,
    }

    internal enum JumpTableKind : byte
    {
        Dense = 0,
        Sparse = 1,
        Str = 2,
    }

    internal sealed class CfgJumpTable
    {
        public JumpTableKind Kind;
        public int TableIdx;
        public long MinKey;
        public ImmutableArray<long> SparseKeys;
        public ImmutableArray<int> StrIndices;
        public int DefaultRelToFn;
        public int[] TargetsRelToFn = [];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long MakeJumpTableKey(JumpTableKind kind, int tableIdx) =>
        ((long)(byte)kind << 32) | (uint)tableIdx;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long MakeJumpTableKey(in Instruction insn)
    {
        JumpTableKind kind = insn.Op == OpCode.JumpTableStr
            ? JumpTableKind.Str
            : (insn.Aux == 1 ? JumpTableKind.Sparse : JumpTableKind.Dense);
        return MakeJumpTableKey(kind, insn.Immediate);
    }

    private enum OpRemovability : byte
    {
        Never = 0,
        Tier1PureInt = 1,
        Tier1PureStr = 2,
        CharaLoadInt = 3,
        CharaLoadStr = 4,
        UncheckedStaticLoadInt = 5,
        UncheckedStaticLoadStr = 6,
    }

    /// <summary>
    /// Reusable per-compilation scratch buffers stored on <see cref="ModuleEmitBuilder"/>
    /// to avoid repeated array allocations across large function counts.
    /// </summary>
    internal sealed class OptimizerScratch
    {
        public Instruction[] Code = [];
        public int[] SrcFile = [];
        public int[] SrcLine = [];
        public bool[] Removed = [];
        public bool[] IsTarget = [];
        public bool[] Leader = [];
        public bool[] Reachable = [];
        public int[] OldToNew = [];
        public int[] NextAlive = [];
        public int[] PcToBlock = [];
        public int[] BlockStart = [];
        public int[] BlockEnd = [];
        public int[] WorkQueue = [];
        public bool[] InWorklist = [];

        public ulong[] LiveIn = [];
        public ulong[] ScratchLive = [];
        public ulong[] BlockCatchIn = [];

        public RegValueTag[] RegTag = [];
        public long[] RegConst = [];
        public byte[] RegCharaBit = [];

        public byte[] ValidMaskBefore = [];
        public byte[] InsnCharaBit = [];
        public bool[] InsnInBounds = [];
        public bool[] InsnLoadZero = [];
        public byte[] BlockKeep = [];
        public byte[] BlockGen = [];
        public byte[] BlockMinKeep = [];
        public byte[] BlockMaskIn = [];

        public readonly List<int> CatchTargets = [];
        public readonly List<(int GuardPc, int EndPc)> PassiveGuards = [];
        public readonly List<CfgJumpTable> JumpTableOrder = [];
        public readonly List<string> DollarLabelKeys = [];
        public readonly List<string> ResolvedLabelKeys = [];
        public int[] DollarLabelRel = [];
        public int[] ResolvedLabelRel = [];

        public void EnsureInstructionCapacity(int count)
        {
            int cap = Math.Max(count + 1, 64);
            if (Code.Length < count) Code = new Instruction[cap];
            if (SrcFile.Length < count) SrcFile = new int[cap];
            if (SrcLine.Length < count) SrcLine = new int[cap];
            if (Removed.Length < count) Removed = new bool[cap];
            if (IsTarget.Length < count) IsTarget = new bool[cap];
            if (Leader.Length < count) Leader = new bool[cap];
            if (Reachable.Length < count) Reachable = new bool[cap];
            if (OldToNew.Length < count + 1) OldToNew = new int[cap];
            if (NextAlive.Length < count + 1) NextAlive = new int[cap];
            if (PcToBlock.Length < count) PcToBlock = new int[cap];
            if (BlockStart.Length < count) BlockStart = new int[cap];
            if (BlockEnd.Length < count) BlockEnd = new int[cap];
            if (WorkQueue.Length < count) WorkQueue = new int[cap];
            if (InWorklist.Length < count) InWorklist = new bool[cap];
            if (ValidMaskBefore.Length < count) ValidMaskBefore = new byte[cap];
            if (InsnCharaBit.Length < count) InsnCharaBit = new byte[cap];
            if (InsnInBounds.Length < count) InsnInBounds = new bool[cap];
            if (InsnLoadZero.Length < count) InsnLoadZero = new bool[cap];
            if (BlockKeep.Length < count) BlockKeep = new byte[cap];
            if (BlockGen.Length < count) BlockGen = new byte[cap];
            if (BlockMinKeep.Length < count) BlockMinKeep = new byte[cap];
            if (BlockMaskIn.Length < count) BlockMaskIn = new byte[cap];
            if (BlockCatchIn.Length < count) BlockCatchIn = new ulong[cap];
        }

        public void EnsureRegCapacity(int intRegCount)
        {
            if (RegTag.Length < intRegCount)
            {
                int cap = Math.Max(intRegCount, 32);
                RegTag = new RegValueTag[cap];
                RegConst = new long[cap];
                RegCharaBit = new byte[cap];
            }
        }

        public void EnsureLivenessCapacity(int blockCount, int totalWords)
        {
            long required = (long)blockCount * totalWords;
            if (LiveIn.Length < required)
            {
                LiveIn = new ulong[Math.Max((int)required, 64)];
            }

            if (ScratchLive.Length < totalWords)
            {
                ScratchLive = new ulong[Math.Max(totalWords, 8)];
            }
        }
    }

    /// <summary>
    /// Optimizes the just-emitted function occupying <c>[fn.EntryPc .. module.CurrentPc)</c> in place
    /// and commits its remapped, coalesced source-map runs into <paramref name="module"/>.
    /// Returns the number of potential bounds checks elided under Tier 3 (<see cref="CompilerOptions.AdceElideBoundsChecks"/>).
    /// </summary>
    public static int OptimizeFunction(
        ModuleEmitBuilder module,
        UserFunctionSymbol fn,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors,
        Dictionary<string, int> resolvedLabelPcs,
        ushort intRegCount,
        ushort strRegCount)
    {
        CompilerOptions options = module.Symbols.Options;
        if (options.OptimizationProfile == BytecodeOptimizationProfile.DebugUnoptimized)
        {
            module.FlushPendingSourceMapRuns();
            return 0;
        }

        List<Instruction> modInsns = module.InstructionsBuffer;
        List<DenseIntJumpTable> modDenseTables = module.DenseJumpTablesBuffer;
        List<SparseIntJumpTable> modSparseTables = module.SparseJumpTablesBuffer;
        List<StringJumpTable> modStrTables = module.StringJumpTablesBuffer;
        int fnStart = fn.EntryPc;
        int fnEnd = modInsns.Count;
        int count = fnEnd - fnStart;
        if (count <= 1)
        {
            module.FlushPendingSourceMapRuns();
            return 0;
        }

        // Pre-flight validation: skip optimization safely if any jump target is unpatched or out of range
        // (for example, malformed code compiled with throwOnError: false).
        bool hasAnyJumpTable = false;
        for (int i = 0; i < count; i++)
        {
            Instruction insn = modInsns[fnStart + i];
            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                if (insn.Immediate < fnStart || insn.Immediate >= fnEnd)
                {
                    module.FlushPendingSourceMapRuns();
                    return 0;
                }
            }
            else if (OpCodeTraits.IsJumpTable(insn.Op))
            {
                hasAnyJumpTable = true;
                int insnAbsPc = fnStart + i;
                int tableIdx = insn.Immediate;
                if (insn.Op == OpCode.JumpTable)
                {
                    if (insn.Aux == 0)
                    {
                        if ((uint)tableIdx >= (uint)modDenseTables.Count)
                        {
                            module.FlushPendingSourceMapRuns();
                            return 0;
                        }

                        DenseIntJumpTable tbl = modDenseTables[tableIdx];
                        long defAbs = (long)insnAbsPc + tbl.DefaultRelPc;
                        if (defAbs < fnStart || defAbs >= fnEnd)
                        {
                            module.FlushPendingSourceMapRuns();
                            return 0;
                        }

                        for (int k = 0; k < tbl.RelTargets.Length; k++)
                        {
                            long tAbs = (long)insnAbsPc + tbl.RelTargets[k];
                            if (tAbs < fnStart || tAbs >= fnEnd)
                            {
                                module.FlushPendingSourceMapRuns();
                                return 0;
                            }
                        }
                    }
                    else if (insn.Aux == 1)
                    {
                        if ((uint)tableIdx >= (uint)modSparseTables.Count)
                        {
                            module.FlushPendingSourceMapRuns();
                            return 0;
                        }

                        SparseIntJumpTable tbl = modSparseTables[tableIdx];
                        long defAbs = (long)insnAbsPc + tbl.DefaultRelPc;
                        if (defAbs < fnStart || defAbs >= fnEnd)
                        {
                            module.FlushPendingSourceMapRuns();
                            return 0;
                        }

                        for (int k = 0; k < tbl.RelTargets.Length; k++)
                        {
                            long tAbs = (long)insnAbsPc + tbl.RelTargets[k];
                            if (tAbs < fnStart || tAbs >= fnEnd)
                            {
                                module.FlushPendingSourceMapRuns();
                                return 0;
                            }
                        }
                    }
                    else
                    {
                        module.FlushPendingSourceMapRuns();
                        return 0;
                    }
                }
                else
                {
                    if ((uint)tableIdx >= (uint)modStrTables.Count)
                    {
                        module.FlushPendingSourceMapRuns();
                        return 0;
                    }

                    StringJumpTable tbl = modStrTables[tableIdx];
                    long defAbs = (long)insnAbsPc + tbl.DefaultRelPc;
                    if (defAbs < fnStart || defAbs >= fnEnd)
                    {
                        module.FlushPendingSourceMapRuns();
                        return 0;
                    }

                    for (int k = 0; k < tbl.RelTargets.Length; k++)
                    {
                        long tAbs = (long)insnAbsPc + tbl.RelTargets[k];
                        if (tAbs < fnStart || tAbs >= fnEnd)
                        {
                            module.FlushPendingSourceMapRuns();
                            return 0;
                        }
                    }
                }
            }
        }

        OptimizerScratch s = module.CfgScratch;
        s.JumpTableOrder.Clear();
        Dictionary<long, CfgJumpTable>? jumpTables = null;
        bool clonedSharedTable = false;

        s.EnsureInstructionCapacity(count);
        Instruction[] code = s.Code;
        int[] srcFile = s.SrcFile;
        int[] srcLine = s.SrcLine;
        bool[] removed = s.Removed;

        for (int i = 0; i < count; i++)
        {
            Instruction insn = modInsns[fnStart + i];
            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                insn = insn with { Immediate = insn.Immediate - fnStart };
            }
            else if (hasAnyJumpTable && OpCodeTraits.IsJumpTable(insn.Op))
            {
                jumpTables ??= [];
                JumpTableKind kind = insn.Op == OpCode.JumpTableStr
                    ? JumpTableKind.Str
                    : (insn.Aux == 1 ? JumpTableKind.Sparse : JumpTableKind.Dense);
                int tableIdx = insn.Immediate;
                long key = MakeJumpTableKey(kind, tableIdx);
                if (jumpTables.ContainsKey(key))
                {
                    // Clone shared table index so every instruction in this function owns its own relative PCs.
                    tableIdx = kind switch
                    {
                        JumpTableKind.Dense => module.AddDenseIntJumpTable(modDenseTables[tableIdx]),
                        JumpTableKind.Sparse => module.AddSparseIntJumpTable(modSparseTables[tableIdx]),
                        _ => module.AddStringJumpTable(modStrTables[tableIdx]),
                    };
                    insn = insn with { Immediate = tableIdx };
                    key = MakeJumpTableKey(kind, tableIdx);
                    clonedSharedTable = true;
                }

                CfgJumpTable entry;
                if (kind == JumpTableKind.Dense)
                {
                    DenseIntJumpTable src = modDenseTables[tableIdx];
                    var targets = new int[src.RelTargets.Length];
                    for (int k = 0; k < targets.Length; k++)
                    {
                        targets[k] = i + src.RelTargets[k];
                    }

                    entry = new CfgJumpTable
                    {
                        Kind = JumpTableKind.Dense,
                        TableIdx = tableIdx,
                        MinKey = src.MinKey,
                        DefaultRelToFn = i + src.DefaultRelPc,
                        TargetsRelToFn = targets,
                    };
                }
                else if (kind == JumpTableKind.Sparse)
                {
                    SparseIntJumpTable src = modSparseTables[tableIdx];
                    var targets = new int[src.RelTargets.Length];
                    for (int k = 0; k < targets.Length; k++)
                    {
                        targets[k] = i + src.RelTargets[k];
                    }

                    entry = new CfgJumpTable
                    {
                        Kind = JumpTableKind.Sparse,
                        TableIdx = tableIdx,
                        SparseKeys = src.Keys,
                        DefaultRelToFn = i + src.DefaultRelPc,
                        TargetsRelToFn = targets,
                    };
                }
                else
                {
                    StringJumpTable src = modStrTables[tableIdx];
                    var targets = new int[src.RelTargets.Length];
                    for (int k = 0; k < targets.Length; k++)
                    {
                        targets[k] = i + src.RelTargets[k];
                    }

                    entry = new CfgJumpTable
                    {
                        Kind = JumpTableKind.Str,
                        TableIdx = tableIdx,
                        StrIndices = src.StringConstantIndices,
                        DefaultRelToFn = i + src.DefaultRelPc,
                        TargetsRelToFn = targets,
                    };
                }

                jumpTables[key] = entry;
                s.JumpTableOrder.Add(entry);
            }

            code[i] = insn;
            removed[i] = false;
        }

        // Expand pending source-map runs into per-instruction (FileId, LineNo) attribution.
        IReadOnlyList<SourceMapRun> pendingRuns = module.PendingSourceMapRuns;
        int runIdx = 0;
        int curFile = -1;
        int curLine = -1;
        for (int i = 0; i < count; i++)
        {
            int absPc = fnStart + i;
            while (runIdx < pendingRuns.Count && pendingRuns[runIdx].StartPc <= absPc)
            {
                curFile = pendingRuns[runIdx].FileId;
                curLine = pendingRuns[runIdx].LineNo;
                runIdx++;
            }

            srcFile[i] = curFile;
            srcLine[i] = curLine;
        }

        bool hasRestartPc = fn.RestartBodyPc >= fnStart && fn.RestartBodyPc < fnEnd;
        int restartRelPc = hasRestartPc ? fn.RestartBodyPc - fnStart : -1;

        // Snapshot function-local label relative PCs so they remain accurate after compaction.
        s.DollarLabelKeys.Clear();
        if (fn.DollarLabels.Count > 0)
        {
            if (s.DollarLabelRel.Length < fn.DollarLabels.Count)
            {
                s.DollarLabelRel = new int[fn.DollarLabels.Count];
            }

            foreach ((string key, int absPc) in fn.DollarLabels)
            {
                if (absPc >= fnStart && absPc <= fnEnd)
                {
                    int idx = s.DollarLabelKeys.Count;
                    s.DollarLabelKeys.Add(key);
                    s.DollarLabelRel[idx] = absPc - fnStart;
                }
            }
        }

        s.ResolvedLabelKeys.Clear();
        if (resolvedLabelPcs.Count > 0)
        {
            if (s.ResolvedLabelRel.Length < resolvedLabelPcs.Count)
            {
                s.ResolvedLabelRel = new int[resolvedLabelPcs.Count];
            }

            foreach ((string key, int absPc) in resolvedLabelPcs)
            {
                if (absPc >= fnStart && absPc <= fnEnd)
                {
                    int idx = s.ResolvedLabelKeys.Count;
                    s.ResolvedLabelKeys.Add(key);
                    s.ResolvedLabelRel[idx] = absPc - fnStart;
                }
            }
        }

        bool enableTier2Mask = options.OptimizationProfile == BytecodeOptimizationProfile.Release;
        bool enableTier3 = options.AdceElideBoundsChecks;
        int strConstCount = module.StringConstantCount;
        IReadOnlyList<ResolvedVariable> staticVars = module.Symbols.StaticVariables;

        bool everModified = clonedSharedTable;
        int elidedBoundsChecks = 0;

        for (int iter = 0; iter < MaxIterations; iter++)
        {
            bool iterChanged = false;

            // Pass D: Unreachable code & dead epilogue cleanup first so dead blocks do not
            // keep stale branch target flags or pollute forward validCharaMask merges.
            if (RunPassD_UnreachableCleanup(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
            {
                iterChanged = true;
                everModified = true;
            }

            // Pass B: Jump-chain compression (cycle-guarded; NEVER chasing BeginDebugGuard!) + Jump(pc+1) removal.
            if (RunPassB_JumpChainCompression(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
            {
                iterChanged = true;
                everModified = true;
            }

            // Pass A: Local peepholes (branch inversion, dead LogicalNot/Cmp+JumpIf fusion, StrForm implicit begin, print/return immediates).
            if (RunPassA_LocalPeepholes(
                s,
                ref count,
                fnStart,
                jumpTables,
                hasRestartPc,
                ref restartRelPc,
                intRegCount,
                strRegCount,
                strConstCount,
                fn.MethodReturnKind == VariableValueKind.Real,
                localDescriptors))
            {
                iterChanged = true;
                everModified = true;
            }

            // Pass C: 3-tier empty pure IF / SELECTCASE ADCE with backward liveness & forward validCharaMask.
            int iterElided = 0;
            if (RunPassC_Adce(
                module,
                s,
                ref count,
                fnStart,
                jumpTables,
                hasRestartPc,
                ref restartRelPc,
                intRegCount,
                strRegCount,
                strConstCount,
                staticVars,
                localDescriptors,
                enableTier2Mask,
                enableTier3,
                ref iterElided))
            {
                elidedBoundsChecks += iterElided;
                iterChanged = true;
                everModified = true;
            }

            if (!iterChanged)
            {
                break;
            }

            // On the final allowed iteration, run one trailing Pass D so no newly-unreachable code remains.
            if (iter == MaxIterations - 1 &&
                RunPassD_UnreachableCleanup(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
            {
                everModified = true;
            }
        }

        if (!everModified)
        {
            module.FlushPendingSourceMapRuns();
            return elidedBoundsChecks;
        }

        // Convert surviving PC-immediate operands back to absolute module PCs and write back once.
        for (int i = 0; i < count; i++)
        {
            Instruction insn = code[i];
            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                code[i] = insn with { Immediate = fnStart + insn.Immediate };
            }
        }

        module.ReplaceFunctionInstructions(fnStart, code.AsSpan(0, count));

        // Write back position-independent relative PCs (targetRelToFn - newInsnRelPc) for surviving jump tables.
        if (jumpTables is not null)
        {
            for (int i = 0; i < count; i++)
            {
                Instruction insn = code[i];
                if (!OpCodeTraits.IsJumpTable(insn.Op))
                {
                    continue;
                }

                CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in insn)];
                int newDefaultRel = tbl.DefaultRelToFn - i;
                var newRelTargets = new int[tbl.TargetsRelToFn.Length];
                for (int k = 0; k < newRelTargets.Length; k++)
                {
                    newRelTargets[k] = tbl.TargetsRelToFn[k] - i;
                }

                switch (tbl.Kind)
                {
                    case JumpTableKind.Dense:
                        module.ReplaceDenseIntJumpTable(
                            tbl.TableIdx,
                            new DenseIntJumpTable(tbl.MinKey, newDefaultRel, [.. newRelTargets]));
                        break;

                    case JumpTableKind.Sparse:
                        module.ReplaceSparseIntJumpTable(
                            tbl.TableIdx,
                            new SparseIntJumpTable(newDefaultRel, tbl.SparseKeys, [.. newRelTargets]));
                        break;

                    case JumpTableKind.Str:
                        module.ReplaceStringJumpTable(
                            tbl.TableIdx,
                            new StringJumpTable(newDefaultRel, tbl.StrIndices, [.. newRelTargets]));
                        break;
                }
            }
        }

        if (hasRestartPc)
        {
            fn.RestartBodyPc = fnStart + restartRelPc;
        }

        for (int i = 0; i < s.DollarLabelKeys.Count; i++)
        {
            fn.DollarLabels[s.DollarLabelKeys[i]] = fnStart + s.DollarLabelRel[i];
        }

        for (int i = 0; i < s.ResolvedLabelKeys.Count; i++)
        {
            resolvedLabelPcs[s.ResolvedLabelKeys[i]] = fnStart + s.ResolvedLabelRel[i];
        }

        module.CommitFunctionSourceMap(fnStart, srcFile.AsSpan(0, count), srcLine.AsSpan(0, count), count);
        return elidedBoundsChecks;
    }

    // -------------------------------------------------------------------------
    // Pass A — Local Peepholes
    // -------------------------------------------------------------------------

    private static bool RunPassA_LocalPeepholes(
        OptimizerScratch s,
        ref int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        ref int restartRelPc,
        ushort intRegCount,
        ushort strRegCount,
        int strConstCount,
        bool isRealMethod,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        if (count < 2)
        {
            return false;
        }

        bool anyChanged = false;
        Instruction[] code = s.Code;
        bool[] isTarget = s.IsTarget;
        bool[] removed = s.Removed;

        // Sub-pass A1: ConditionalBranch (pc + 2); Jump target -> InvertedBranch target
        // AND StrFormBegin; StrFormAppend* -> StrFormAppend*(Aux | StrFormImplicitBeginBit)
        // ONLY when pc + 1 is NOT a branch/table/catch/debug-guard/restart target.
        BuildTargetFlags(code, count, fnStart, jumpTables, hasRestartPc, restartRelPc, isTarget);
        bool a1Removed = false;
        for (int pc = 0; pc < count - 1; pc++)
        {
            if (isTarget[pc + 1])
            {
                continue;
            }

            Instruction insn = code[pc];
            Instruction next = code[pc + 1];

            if (insn.Op == OpCode.StrFormBegin && IsStrFormAppendOp(next.Op))
            {
                if (next.Aux != 0xFFFE
                    && (next.Aux & BytecodeAbi.StrFormImplicitBeginBit) == 0
                    && (next.Aux | BytecodeAbi.StrFormImplicitBeginBit) != 0xFFFE)
                {
                    code[pc + 1] = next with { Aux = (ushort)(next.Aux | BytecodeAbi.StrFormImplicitBeginBit) };
                    removed[pc] = true;
                    a1Removed = true;
                    pc++;
                }

                continue;
            }

            if (insn.Immediate != pc + 2 || next.Op != OpCode.Jump)
            {
                continue;
            }

            if (insn.Op is OpCode.JumpIfTrue or OpCode.JumpIfFalse)
            {
                OpCode flipped = insn.Op == OpCode.JumpIfTrue ? OpCode.JumpIfFalse : OpCode.JumpIfTrue;
                code[pc] = insn with { Op = flipped, Immediate = next.Immediate };
                removed[pc + 1] = true;
                a1Removed = true;
                pc++;
            }
            else if (insn.Op is OpCode.JumpIfCmpInt or OpCode.JumpIfCmpImm && insn.Aux <= (ushort)CmpPredicate.Ge)
            {
                CmpPredicate flippedPred = InvertCmpPredicate((CmpPredicate)insn.Aux);
                code[pc] = insn with { Aux = (ushort)flippedPred, Immediate = next.Immediate };
                removed[pc + 1] = true;
                a1Removed = true;
                pc++;
            }
        }

        if (a1Removed && Compact(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
        {
            anyChanged = true;
            if (count < 2)
            {
                return anyChanged;
            }

            BuildTargetFlags(code, count, fnStart, jumpTables, hasRestartPc, restartRelPc, isTarget);
        }

        // Sub-pass A2: Liveness-verified adjacent instruction fusions:
        //  - LogicalNot + JumpIfTrue/False (NEVER LogicalNotReal!)
        //  - Cmp*Int + JumpIfTrue/False -> JumpIfCmpInt (NEVER Cmp*Real!)
        //  - CmpIntImm + JumpIfTrue/False -> JumpIfCmpImm
        //  - LoadStrConst + Print*/ReuseLastLine/HtmlPrint -> ConstString
        //  - StrFormBuild + Print*/ReuseLastLine/HtmlPrint -> FromStrForm
        //  - FormatStr1(!direct) + Print*/ReuseLastLine/HtmlPrint(!island) -> FormatStr1(direct)
        //  - LoadIntImm(i32) + ReturnInt(aux:0) -> ReturnInt(aux:1) (skipped for Real methods)
        //  - LoadStrConst + ReturnStr(aux:0) -> ReturnStr(aux:1)
        bool hasFusionCandidate = false;
        for (int pc = 0; pc < count - 1; pc++)
        {
            if (!isTarget[pc + 1] && IsPotentialFusionPair(in code[pc], in code[pc + 1], strConstCount, isRealMethod))
            {
                hasFusionCandidate = true;
                break;
            }
        }

        if (!hasFusionCandidate)
        {
            return anyChanged;
        }

        int blockCount = BuildBasicBlocks(
            s,
            count,
            fnStart,
            jumpTables,
            hasRestartPc,
            restartRelPc,
            out bool hasAnyCatchEnter,
            out bool allCatchActive);

        ComputeBackwardLiveness(
            s,
            count,
            blockCount,
            fnStart,
            jumpTables,
            hasAnyCatchEnter,
            allCatchActive,
            intRegCount,
            strRegCount,
            strConstCount,
            localDescriptors,
            out int intWords,
            out int totalWords);

        ulong[] liveIn = s.LiveIn;
        ulong[] scratchLive = s.ScratchLive;
        int[] blockStart = s.BlockStart;
        int[] blockEnd = s.BlockEnd;
        bool hasPassiveGuards = s.PassiveGuards.Count > 0;

        bool a2Removed = false;
        for (int b = blockCount - 1; b >= 0; b--)
        {
            int bStart = blockStart[b];
            int bEnd = blockEnd[b];
            Instruction last = code[bEnd - 1];

            BuildBlockLiveOut(
                s,
                b,
                bEnd,
                in last,
                count,
                fnStart,
                jumpTables,
                hasAnyCatchEnter,
                allCatchActive,
                liveIn,
                scratchLive,
                totalWords);

            if (hasPassiveGuards)
            {
                UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
            }

            for (int i = bEnd - 1; i >= bStart; i--)
            {
                Instruction cur = code[i];
                if (i > bStart
                    && !isTarget[i]
                    && TryFusePair(
                        in code[i - 1],
                        in cur,
                        scratchLive,
                        intRegCount,
                        strRegCount,
                        intWords,
                        strConstCount,
                        isRealMethod,
                        out Instruction fused))
                {
                    code[i] = fused;
                    removed[i - 1] = true;
                    a2Removed = true;
                    ApplyBackwardDefUse(in fused, scratchLive, intRegCount, strRegCount, intWords, strConstCount, localDescriptors);
                    if (hasPassiveGuards)
                    {
                        UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                    }

                    i--;
                    continue;
                }

                ApplyBackwardDefUse(in cur, scratchLive, intRegCount, strRegCount, intWords, strConstCount, localDescriptors);
                if (hasPassiveGuards)
                {
                    UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                }
            }
        }

        if (a2Removed && Compact(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
        {
            anyChanged = true;
        }

        return anyChanged;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStrFormAppendOp(OpCode op) =>
        op is OpCode.StrFormAppendLiteral
            or OpCode.StrFormAppendInt
            or OpCode.StrFormAppendStr
            or OpCode.StrFormAppendFormatted
            or OpCode.StrFormAppendReal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CmpPredicate InvertCmpPredicate(CmpPredicate pred) =>
        pred switch
        {
            CmpPredicate.Eq => CmpPredicate.Ne,
            CmpPredicate.Ne => CmpPredicate.Eq,
            CmpPredicate.Lt => CmpPredicate.Ge,
            CmpPredicate.Le => CmpPredicate.Gt,
            CmpPredicate.Gt => CmpPredicate.Le,
            CmpPredicate.Ge => CmpPredicate.Lt,
            _ => pred,
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetIntCmpPredicate(OpCode op, out CmpPredicate pred)
    {
        switch (op)
        {
            case OpCode.CmpEqInt: pred = CmpPredicate.Eq; return true;
            case OpCode.CmpNeInt: pred = CmpPredicate.Ne; return true;
            case OpCode.CmpLtInt: pred = CmpPredicate.Lt; return true;
            case OpCode.CmpLeInt: pred = CmpPredicate.Le; return true;
            case OpCode.CmpGtInt: pred = CmpPredicate.Gt; return true;
            case OpCode.CmpGeInt: pred = CmpPredicate.Ge; return true;
            default: pred = default; return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetFormatStr1PrintKind(OpCode op, out FormatStr1PrintKind kind)
    {
        switch (op)
        {
            case OpCode.Print: kind = FormatStr1PrintKind.Print; return true;
            case OpCode.PrintLine: kind = FormatStr1PrintKind.PrintLine; return true;
            case OpCode.PrintWait: kind = FormatStr1PrintKind.PrintWait; return true;
            case OpCode.PrintSingle: kind = FormatStr1PrintKind.PrintSingle; return true;
            case OpCode.PrintColumn: kind = FormatStr1PrintKind.PrintColumn; return true;
            case OpCode.ReuseLastLine: kind = FormatStr1PrintKind.ReuseLastLine; return true;
            case OpCode.HtmlPrint: kind = FormatStr1PrintKind.HtmlPrint; return true;
            default: kind = default; return false;
        }
    }

    private static bool IsPotentialFusionPair(in Instruction prev, in Instruction cur, int strConstCount, bool isRealMethod)
    {
        if (cur.Op is OpCode.JumpIfTrue or OpCode.JumpIfFalse)
        {
            return cur.A == prev.A && prev.Op is OpCode.LogicalNot
                or OpCode.CmpEqInt or OpCode.CmpNeInt
                or OpCode.CmpLtInt or OpCode.CmpLeInt
                or OpCode.CmpGtInt or OpCode.CmpGeInt
                or OpCode.CmpIntImm;
        }

        if (cur.Op == OpCode.ReturnInt)
        {
            return !isRealMethod
                && cur.Aux == 0
                && prev.Op == OpCode.LoadIntImm
                && prev.A == cur.A
                && prev.WideImmediate is >= int.MinValue and <= int.MaxValue;
        }

        if (cur.Op == OpCode.ReturnStr)
        {
            return cur.Aux == 0
                && prev.Op == OpCode.LoadStrConst
                && prev.A == cur.A
                && (uint)prev.Immediate < (uint)strConstCount;
        }

        if (TryGetFormatStr1PrintKind(cur.Op, out _)
            && cur.A == prev.A
            && ((PrintModifierFlags)cur.Aux & (PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm)) == 0)
        {
            return prev.Op is OpCode.LoadStrConst or OpCode.StrFormBuild or OpCode.FormatStr1;
        }

        return false;
    }

    private static bool TryFusePair(
        in Instruction prev,
        in Instruction cur,
        ulong[] liveAfterCur,
        ushort intRegCount,
        ushort strRegCount,
        int intWords,
        int strConstCount,
        bool isRealMethod,
        out Instruction fused)
    {
        if (cur.Op is OpCode.JumpIfTrue or OpCode.JumpIfFalse && cur.A == prev.A)
        {
            if (prev.Op == OpCode.LogicalNot && !IsIntLive(liveAfterCur, prev.A, intRegCount))
            {
                OpCode flipped = cur.Op == OpCode.JumpIfTrue ? OpCode.JumpIfFalse : OpCode.JumpIfTrue;
                fused = cur with { Op = flipped, A = prev.B };
                return true;
            }

            if (TryGetIntCmpPredicate(prev.Op, out CmpPredicate cmpPred)
                && !IsIntLive(liveAfterCur, prev.A, intRegCount))
            {
                CmpPredicate finalPred = cur.Op == OpCode.JumpIfFalse ? InvertCmpPredicate(cmpPred) : cmpPred;
                fused = Instruction.Reg2(OpCode.JumpIfCmpInt, prev.B, prev.C, cur.Immediate, (ushort)finalPred);
                return true;
            }

            if (prev.Op == OpCode.CmpIntImm
                && prev.Aux <= (ushort)CmpPredicate.Ge
                && !IsIntLive(liveAfterCur, prev.A, intRegCount))
            {
                CmpPredicate basePred = (CmpPredicate)prev.Aux;
                CmpPredicate finalPred = cur.Op == OpCode.JumpIfFalse ? InvertCmpPredicate(basePred) : basePred;
                BytecodeAbi.PackInt32ToRegs(prev.Immediate, out ushort lo, out ushort hi);
                fused = Instruction.Reg3(OpCode.JumpIfCmpImm, prev.B, lo, hi, cur.Immediate, (ushort)finalPred);
                return true;
            }

            fused = default;
            return false;
        }

        if (cur.Op == OpCode.ReturnInt
            && !isRealMethod
            && cur.Aux == 0
            && prev.Op == OpCode.LoadIntImm
            && prev.A == cur.A
            && prev.WideImmediate is >= int.MinValue and <= int.MaxValue
            && !IsIntLive(liveAfterCur, prev.A, intRegCount))
        {
            fused = Instruction.Simple(OpCode.ReturnInt, (int)prev.WideImmediate, aux: 1);
            return true;
        }

        if (cur.Op == OpCode.ReturnStr
            && cur.Aux == 0
            && prev.Op == OpCode.LoadStrConst
            && prev.A == cur.A
            && (uint)prev.Immediate < (uint)strConstCount
            && !IsStrLive(liveAfterCur, prev.A, intWords, strRegCount))
        {
            fused = Instruction.Simple(OpCode.ReturnStr, prev.Immediate, aux: 1);
            return true;
        }

        if (TryGetFormatStr1PrintKind(cur.Op, out FormatStr1PrintKind printKind) && cur.A == prev.A)
        {
            var flags = (PrintModifierFlags)cur.Aux;
            if ((flags & (PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm)) == 0
                && !IsStrLive(liveAfterCur, prev.A, intWords, strRegCount))
            {
                bool isIsland = cur.Op == OpCode.HtmlPrint && (flags & PrintModifierFlags.HtmlIsland) != 0;
                bool hasDepthReg = (flags & PrintModifierFlags.HtmlIslandDepthReg) != 0;

                if (prev.Op == OpCode.LoadStrConst
                    && (uint)prev.Immediate < (uint)strConstCount
                    && (!isIsland || hasDepthReg))
                {
                    fused = cur with
                    {
                        A = 0,
                        Aux = (ushort)(flags | PrintModifierFlags.ConstString),
                        Immediate = prev.Immediate,
                    };
                    return true;
                }

                if (prev.Op == OpCode.StrFormBuild)
                {
                    fused = cur with
                    {
                        A = 0,
                        Aux = (ushort)(flags | PrintModifierFlags.FromStrForm),
                    };
                    return true;
                }

                if (prev.Op == OpCode.FormatStr1 && !isIsland)
                {
                    BytecodeAbi.UnpackFormatStr1Aux(prev.Aux, out FormatStr1ValueKind valKind, out bool alreadyDirect, out _);
                    if (!alreadyDirect)
                    {
                        fused = Instruction.Reg4(
                            OpCode.FormatStr1,
                            0,
                            prev.B,
                            prev.C,
                            cur.Aux,
                            prev.Immediate,
                            BytecodeAbi.PackFormatStr1Aux(valKind, directPrint: true, printKind));
                        return true;
                    }
                }
            }
        }

        fused = default;
        return false;
    }

    // -------------------------------------------------------------------------
    // Pass B — Jump-Chain Compression (Cycle-Guarded) & Jump(pc + 1) Removal
    // -------------------------------------------------------------------------

    private static bool RunPassB_JumpChainCompression(
        OptimizerScratch s,
        ref int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        ref int restartRelPc)
    {
        Instruction[] code = s.Code;
        bool[] removed = s.Removed;
        bool anyChanged = false;

        for (int i = 0; i < count; i++)
        {
            Instruction insn = code[i];
            if (OpCodeTraits.CanChaseJumpTarget(insn.Op))
            {
                int startNode = insn.Op == OpCode.Jump ? i : -1;
                int chased = ChaseJumpTarget(code, count, insn.Immediate, startNode);
                if (chased != insn.Immediate)
                {
                    code[i] = insn with { Immediate = chased };
                    anyChanged = true;
                }
            }
            else if (OpCodeTraits.IsJumpTable(insn.Op) && jumpTables is not null)
            {
                CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in insn)];
                int[] targets = tbl.TargetsRelToFn;
                for (int k = 0; k < targets.Length; k++)
                {
                    int chased = ChaseJumpTarget(code, count, targets[k], startJumpPc: -1);
                    if (chased != targets[k])
                    {
                        targets[k] = chased;
                        anyChanged = true;
                    }
                }

                int chasedDef = ChaseJumpTarget(code, count, tbl.DefaultRelToFn, startJumpPc: -1);
                if (chasedDef != tbl.DefaultRelToFn)
                {
                    tbl.DefaultRelToFn = chasedDef;
                    anyChanged = true;
                }
            }
        }

        // Remove redundant fall-through Jump(pc + 1) instructions.
        bool anyRemoved = false;
        for (int pc = 0; pc < count - 1; pc++)
        {
            if (code[pc].Op == OpCode.Jump && code[pc].Immediate == pc + 1)
            {
                removed[pc] = true;
                anyRemoved = true;
            }
        }

        if (anyRemoved && Compact(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
        {
            anyChanged = true;
        }

        return anyChanged;
    }

    /// <summary>
    /// Chases a target through pure <see cref="OpCode.Jump"/> instructions with cycle detection.
    /// If a static cycle is encountered (e.g. <c>$A: GOTO $B / $B: GOTO $A</c>), returns the
    /// minimum PC within the cycle so every entry and member collapses deterministically to a
    /// single self-jump without ping-ponging across iterations, preserving VM step-budget ticks.
    /// </summary>
    private static int ChaseJumpTarget(Instruction[] code, int count, int target, int startJumpPc)
    {
        if ((uint)target >= (uint)count || code[target].Op != OpCode.Jump)
        {
            return target;
        }

        Span<int> smallPath = stackalloc int[16];
        int pathLen = 0;
        List<int>? overflowPath = null;
        Dictionary<int, int>? overflowIndex = null;

        if (startJumpPc >= 0)
        {
            smallPath[pathLen++] = startJumpPc;
        }

        int cur = target;
        int hops = 0;
        while ((uint)cur < (uint)count && code[cur].Op == OpCode.Jump)
        {
            // Every jump of a long run is chased, so an unbounded chase takes quadratic time. Leave such a run alone.
            if (++hops > MaxJumpHops)
            {
                return target;
            }

            int next = code[cur].Immediate;
            if (next == cur)
            {
                return cur;
            }

            if (overflowPath is null)
            {
                int seenIdx = -1;
                for (int p = 0; p < pathLen; p++)
                {
                    if (smallPath[p] == cur)
                    {
                        seenIdx = p;
                        break;
                    }
                }

                if (seenIdx >= 0)
                {
                    int minPc = smallPath[seenIdx];
                    for (int p = seenIdx + 1; p < pathLen; p++)
                    {
                        if (smallPath[p] < minPc) minPc = smallPath[p];
                    }

                    return minPc;
                }

                if (pathLen < smallPath.Length)
                {
                    smallPath[pathLen++] = cur;
                }
                else
                {
                    overflowPath = new List<int>(32);
                    overflowIndex = new Dictionary<int, int>(32);
                    for (int p = 0; p < pathLen; p++)
                    {
                        overflowIndex[smallPath[p]] = p;
                        overflowPath.Add(smallPath[p]);
                    }

                    overflowIndex[cur] = overflowPath.Count;
                    overflowPath.Add(cur);
                }
            }
            else
            {
                if (overflowIndex!.TryGetValue(cur, out int seenIdx))
                {
                    int minPc = overflowPath[seenIdx];
                    for (int p = seenIdx + 1; p < overflowPath.Count; p++)
                    {
                        if (overflowPath[p] < minPc) minPc = overflowPath[p];
                    }

                    return minPc;
                }

                overflowIndex[cur] = overflowPath.Count;
                overflowPath.Add(cur);
            }

            cur = next;
        }

        return cur;
    }

    // -------------------------------------------------------------------------
    // Pass C — 3-Tier Empty Pure IF / SELECTCASE ADCE
    // -------------------------------------------------------------------------

    private static bool RunPassC_Adce(
        ModuleEmitBuilder module,
        OptimizerScratch s,
        ref int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        ref int restartRelPc,
        ushort intRegCount,
        ushort strRegCount,
        int strConstCount,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors,
        bool enableTier2Mask,
        bool enableTier3,
        ref int elidedBoundsChecks)
    {
        if (count <= 1)
        {
            return false;
        }

        int blockCount = BuildBasicBlocks(
            s,
            count,
            fnStart,
            jumpTables,
            hasRestartPc,
            restartRelPc,
            out bool hasAnyCatchEnter,
            out bool allCatchActive);

        // Forward analysis: intra-block constant / chara-index tracking + inter-block 4-bit validCharaMask (Tier 2).
        AnalyzeForwardForAdce(
            module,
            s,
            count,
            blockCount,
            fnStart,
            jumpTables,
            hasRestartPc,
            restartRelPc,
            hasAnyCatchEnter,
            allCatchActive,
            intRegCount,
            staticVars,
            localDescriptors,
            enableTier2Mask);

        // Full converged backward register liveness across the function CFG.
        ComputeBackwardLiveness(
            s,
            count,
            blockCount,
            fnStart,
            jumpTables,
            hasAnyCatchEnter,
            allCatchActive,
            intRegCount,
            strRegCount,
            strConstCount,
            localDescriptors,
            out int intWords,
            out int totalWords);

        Instruction[] code = s.Code;
        bool[] removed = s.Removed;
        int[] nextAlive = s.NextAlive;
        for (int i = 0; i <= count; i++)
        {
            nextAlive[i] = i;
        }

        ulong[] liveIn = s.LiveIn;
        ulong[] scratchLive = s.ScratchLive;
        int[] blockStart = s.BlockStart;
        int[] blockEnd = s.BlockEnd;
        byte[] validMaskBefore = s.ValidMaskBefore;
        byte[] insnCharaBit = s.InsnCharaBit;
        bool[] insnInBounds = s.InsnInBounds;
        int noSlotId = module.NoCharaSlotId;
        bool hasPassiveGuards = s.PassiveGuards.Count > 0;

        bool anyRemoved = false;
        bool anyRewritten = false;

        // Reverse block sweep: collapses arbitrarily deep empty IF/ELSEIF/SELECTCASE chains in one pass.
        for (int b = blockCount - 1; b >= 0; b--)
        {
            int bStart = blockStart[b];
            int bEnd = blockEnd[b];
            Instruction last = code[bEnd - 1];

            BuildBlockLiveOut(
                s,
                b,
                bEnd,
                in last,
                count,
                fnStart,
                jumpTables,
                hasAnyCatchEnter,
                allCatchActive,
                liveIn,
                scratchLive,
                totalWords);

            if (hasPassiveGuards)
            {
                UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
            }

            for (int i = bEnd - 1; i >= bStart; i--)
            {
                Instruction insn = code[i];

                if (insn.Op == OpCode.Nop)
                {
                    removed[i] = true;
                    nextAlive[i] = i + 1;
                    anyRemoved = true;
                    continue;
                }

                if (insn.Op == OpCode.Jump)
                {
                    int fallTarget = FindNextAlive(nextAlive, i + 1);
                    if (fallTarget < count && FindNextAlive(nextAlive, insn.Immediate) == fallTarget)
                    {
                        removed[i] = true;
                        nextAlive[i] = i + 1;
                        anyRemoved = true;
                        continue;
                    }

                    // Kept Jump: no defs/uses.
                    continue;
                }

                if (insn.Op is OpCode.JumpIfTrue or OpCode.JumpIfFalse or OpCode.JumpIfCmpInt or OpCode.JumpIfCmpImm)
                {
                    int fallTarget = FindNextAlive(nextAlive, i + 1);
                    if (fallTarget < count && FindNextAlive(nextAlive, insn.Immediate) == fallTarget)
                    {
                        removed[i] = true;
                        nextAlive[i] = i + 1;
                        anyRemoved = true;
                        continue;
                    }

                    MarkIntLive(scratchLive, insn.A, intRegCount);
                    if (insn.Op == OpCode.JumpIfCmpInt)
                    {
                        MarkIntLive(scratchLive, insn.B, intRegCount);
                    }

                    if (hasPassiveGuards)
                    {
                        UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                    }

                    continue;
                }

                if (insn.Op == OpCode.AddStoreStaticInt1DImm)
                {
                    BytecodeAbi.UnpackAddStoreAux(insn.Aux, out VariableSlotOrigin addOrigin, out bool isPrefix, out bool discardDst);
                    if (!discardDst && !IsIntLive(scratchLive, insn.A, intRegCount))
                    {
                        ushort newAux = BytecodeAbi.PackAddStoreAux(addOrigin, isPrefix, discardDst: true);
                        insn = insn with { A = 0, Aux = newAux };
                        code[i] = insn;
                        anyRewritten = true;
                    }
                }

                if (OpCodeTraits.IsJumpTable(insn.Op) && jumpTables is not null)
                {
                    int fallTarget = FindNextAlive(nextAlive, i + 1);
                    if (fallTarget < count && IsDeadJumpTable(jumpTables[MakeJumpTableKey(in insn)], nextAlive, fallTarget))
                    {
                        removed[i] = true;
                        nextAlive[i] = i + 1;
                        anyRemoved = true;
                        continue;
                    }

                    if (insn.Op == OpCode.JumpTableStr)
                    {
                        MarkStrLive(scratchLive, insn.A, intWords, strRegCount);
                    }
                    else
                    {
                        MarkIntLive(scratchLive, insn.A, intRegCount);
                    }

                    if (hasPassiveGuards)
                    {
                        UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                    }

                    continue;
                }

                OpRemovability kind = ClassifyRemovability(in insn, insnInBounds[i], staticVars, localDescriptors);
                switch (kind)
                {
                    case OpRemovability.Tier1PureInt:
                        if (!IsIntLive(scratchLive, insn.A, intRegCount))
                        {
                            removed[i] = true;
                            nextAlive[i] = i + 1;
                            anyRemoved = true;
                            continue;
                        }

                        break;

                    case OpRemovability.Tier1PureStr:
                        if (!IsStrLive(scratchLive, insn.A, intWords, strRegCount))
                        {
                            removed[i] = true;
                            nextAlive[i] = i + 1;
                            anyRemoved = true;
                            continue;
                        }

                        break;

                    case OpRemovability.CharaLoadInt:
                    case OpRemovability.CharaLoadStr:
                    {
                        bool isDead = kind == OpRemovability.CharaLoadInt
                            ? !IsIntLive(scratchLive, insn.A, intRegCount)
                            : !IsStrLive(scratchLive, insn.A, intWords, strRegCount);
                        if (isDead)
                        {
                            byte cBit = insnCharaBit[i];
                            bool alreadyValidated = enableTier2Mask
                                && cBit != 0
                                && insnInBounds[i]
                                && (validMaskBefore[i] & cBit) != 0;

                            if (alreadyValidated)
                            {
                                removed[i] = true;
                                nextAlive[i] = i + 1;
                                anyRemoved = true;
                                continue;
                            }

                            if (enableTier3)
                            {
                                removed[i] = true;
                                nextAlive[i] = i + 1;
                                elidedBoundsChecks++;
                                anyRemoved = true;
                                continue;
                            }

                            if (enableTier2Mask && cBit != 0 && insnInBounds[i] && noSlotId >= 0)
                            {
                                ImplicitCharaKind implicitChara = ImplicitCharaForBit(cBit);
                                int tmp = FindLowestDeadIntReg(scratchLive, intRegCount);
                                if (implicitChara != ImplicitCharaKind.Reg && tmp >= 0)
                                {
                                    // Canonical 1-instruction bounds-check guard using implicit chara on scalar NO.
                                    // Any preceding LoadStaticInt for the chara slot becomes dead and is eliminated.
                                    ushort tmpReg = (ushort)tmp;
                                    Instruction newGuard = Instruction.Reg3(
                                        OpCode.LoadCharaInt1DImm,
                                        tmpReg,
                                        0,
                                        0,
                                        noSlotId,
                                        BytecodeAbi.PackCharaAux(1, implicitChara));
                                    if (code[i] != newGuard)
                                    {
                                        code[i] = newGuard;
                                        insn = newGuard;
                                        anyRewritten = true;
                                    }
                                }
                            }
                        }

                        break;
                    }

                    case OpRemovability.UncheckedStaticLoadInt:
                        if (enableTier3 && !IsIntLive(scratchLive, insn.A, intRegCount))
                        {
                            removed[i] = true;
                            nextAlive[i] = i + 1;
                            elidedBoundsChecks++;
                            anyRemoved = true;
                            continue;
                        }

                        break;

                    case OpRemovability.UncheckedStaticLoadStr:
                        if (enableTier3 && !IsStrLive(scratchLive, insn.A, intWords, strRegCount))
                        {
                            removed[i] = true;
                            nextAlive[i] = i + 1;
                            elidedBoundsChecks++;
                            anyRemoved = true;
                            continue;
                        }

                        break;
                }

                ApplyBackwardDefUse(in insn, scratchLive, intRegCount, strRegCount, intWords, strConstCount, localDescriptors);
                if (hasPassiveGuards)
                {
                    UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                }
            }

            scratchLive.AsSpan(0, totalWords).CopyTo(liveIn.AsSpan(b * totalWords, totalWords));
        }

        if (anyRemoved && Compact(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc))
        {
            return true;
        }

        return anyRewritten;
    }

    private static bool IsDeadJumpTable(
        CfgJumpTable table,
        int[] nextAlive,
        int fallTarget)
    {
        if (FindNextAlive(nextAlive, table.DefaultRelToFn) != fallTarget)
        {
            return false;
        }

        int[] targets = table.TargetsRelToFn;
        for (int k = 0; k < targets.Length; k++)
        {
            if (FindNextAlive(nextAlive, targets[k]) != fallTarget)
            {
                return false;
            }
        }

        return true;
    }

    private static int FindNextAlive(int[] nextAlive, int idx)
    {
        int cur = idx;
        while (nextAlive[cur] != cur)
        {
            cur = nextAlive[cur];
        }

        while (idx != cur)
        {
            int step = nextAlive[idx];
            nextAlive[idx] = cur;
            idx = step;
        }

        return cur;
    }

    private static void AnalyzeForwardForAdce(
        ModuleEmitBuilder module,
        OptimizerScratch s,
        int count,
        int blockCount,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        int restartRelPc,
        bool hasAnyCatchEnter,
        bool allCatchActive,
        ushort intRegCount,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors,
        bool enableTier2Mask)
    {
        s.EnsureRegCapacity(intRegCount);
        RegValueTag[] regTag = s.RegTag;
        long[] regConst = s.RegConst;
        byte[] regCharaBit = s.RegCharaBit;

        Instruction[] code = s.Code;
        List<long> intConsts = module.IntConstantsBuffer;
        byte[] insnCharaBit = s.InsnCharaBit;
        bool[] insnInBounds = s.InsnInBounds;
        bool[] insnLoadZero = s.InsnLoadZero;
        byte[] validMaskBefore = s.ValidMaskBefore;
        byte[] blockKeep = s.BlockKeep;
        byte[] blockGen = s.BlockGen;
        byte[] blockMinKeep = s.BlockMinKeep;
        int[] blockStart = s.BlockStart;
        int[] blockEnd = s.BlockEnd;

        int targetSlot = module.TargetSlotId;
        int masterSlot = module.MasterSlotId;
        int playerSlot = module.PlayerSlotId;
        int assiSlot = module.AssiSlotId;

        for (int b = 0; b < blockCount; b++)
        {
            regTag.AsSpan(0, intRegCount).Clear();
            byte keep = AllCharaBits;
            byte gen = 0;
            byte minKeep = AllCharaBits;

            int bStart = blockStart[b];
            int bEnd = blockEnd[b];
            for (int i = bStart; i < bEnd; i++)
            {
                Instruction insn = code[i];
                insnCharaBit[i] = 0;
                insnInBounds[i] = false;
                insnLoadZero[i] = false;

                switch (insn.Op)
                {
                    case OpCode.LoadIntImm:
                        if (insn.A < intRegCount)
                        {
                            regTag[insn.A] = RegValueTag.ConstInt;
                            regConst[insn.A] = insn.WideImmediate;
                        }

                        break;

                    case OpCode.LoadIntConst:
                        if (insn.A < intRegCount && (uint)insn.Immediate < (uint)intConsts.Count)
                        {
                            regTag[insn.A] = RegValueTag.ConstInt;
                            regConst[insn.A] = intConsts[insn.Immediate];
                        }
                        else
                        {
                            ClearRegTag(regTag, insn.A, intRegCount);
                        }

                        break;

                    case OpCode.MoveInt:
                        if (insn.A < intRegCount)
                        {
                            if (insn.B < intRegCount)
                            {
                                regTag[insn.A] = regTag[insn.B];
                                regConst[insn.A] = regConst[insn.B];
                                regCharaBit[insn.A] = regCharaBit[insn.B];
                            }
                            else
                            {
                                regTag[insn.A] = RegValueTag.Unknown;
                            }
                        }

                        break;

                    case OpCode.LoadStaticInt:
                        if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic)
                        {
                            byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                            if (bit != 0 && insn.A < intRegCount)
                            {
                                regTag[insn.A] = RegValueTag.CharaVarZero;
                                regCharaBit[insn.A] = bit;
                            }
                            else
                            {
                                ClearRegTag(regTag, insn.A, intRegCount);
                            }
                        }
                        else
                        {
                            ClearRegTag(regTag, insn.A, intRegCount);
                        }

                        break;

                    case OpCode.LoadStaticInt1D:
                    {
                        bool hasConst0 = TryGetConst(regTag, regConst, insn.B, intRegCount, out long idx0);
                        if (hasConst0)
                        {
                            insnInBounds[i] = IsStaticLoadInBounds1D(
                                (VariableSlotOrigin)insn.Aux,
                                insn.Immediate,
                                isStr: false,
                                idx0,
                                staticVars,
                                localDescriptors);
                        }

                        if (hasConst0 && idx0 == 0L && insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic)
                        {
                            byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                            if (bit != 0)
                            {
                                insnLoadZero[i] = true;
                                if (insn.A < intRegCount)
                                {
                                    regTag[insn.A] = RegValueTag.CharaVarZero;
                                    regCharaBit[insn.A] = bit;
                                    break;
                                }
                            }
                        }

                        ClearRegTag(regTag, insn.A, intRegCount);
                        break;
                    }

                    case OpCode.LoadStaticStr1D:
                        if (TryGetConst(regTag, regConst, insn.B, intRegCount, out long sIdx0))
                        {
                            insnInBounds[i] = IsStaticLoadInBounds1D(
                                (VariableSlotOrigin)insn.Aux,
                                insn.Immediate,
                                isStr: true,
                                sIdx0,
                                staticVars,
                                localDescriptors);
                        }

                        break;

                    case OpCode.LoadStaticInt1DImm:
                    {
                        int idx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                        insnInBounds[i] = IsStaticLoadInBounds1D(
                            (VariableSlotOrigin)insn.Aux,
                            insn.Immediate,
                            isStr: false,
                            idx0,
                            staticVars,
                            localDescriptors);

                        if (idx0 == 0 && insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic)
                        {
                            byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                            if (bit != 0)
                            {
                                insnLoadZero[i] = true;
                                if (insn.A < intRegCount)
                                {
                                    regTag[insn.A] = RegValueTag.CharaVarZero;
                                    regCharaBit[insn.A] = bit;
                                    break;
                                }
                            }
                        }

                        ClearRegTag(regTag, insn.A, intRegCount);
                        break;
                    }

                    case OpCode.LoadStaticStr1DImm:
                    {
                        int strIdx0 = BytecodeAbi.UnpackInt32FromRegs(insn.C, insn.D);
                        insnInBounds[i] = IsStaticLoadInBounds1D(
                            (VariableSlotOrigin)insn.Aux,
                            insn.Immediate,
                            isStr: true,
                            strIdx0,
                            staticVars,
                            localDescriptors);
                        break;
                    }

                    case OpCode.LoadStaticInt2D:
                    case OpCode.LoadStaticStr2D:
                        if (TryGetConst(regTag, regConst, insn.B, intRegCount, out long i2_0)
                            && TryGetConst(regTag, regConst, insn.C, intRegCount, out long i2_1))
                        {
                            insnInBounds[i] = IsStaticLoadInBounds2D(
                                (VariableSlotOrigin)insn.Aux,
                                insn.Immediate,
                                isStr: insn.Op == OpCode.LoadStaticStr2D,
                                i2_0,
                                i2_1,
                                staticVars,
                                localDescriptors);
                        }

                        if (insn.Op == OpCode.LoadStaticInt2D)
                        {
                            ClearRegTag(regTag, insn.A, intRegCount);
                        }

                        break;

                    case OpCode.LoadStaticInt3D:
                    case OpCode.LoadStaticStr3D:
                        if (TryGetConst(regTag, regConst, insn.B, intRegCount, out long i3_0)
                            && TryGetConst(regTag, regConst, insn.C, intRegCount, out long i3_1)
                            && TryGetConst(regTag, regConst, insn.D, intRegCount, out long i3_2))
                        {
                            insnInBounds[i] = IsStaticLoadInBounds3D(
                                (VariableSlotOrigin)insn.Aux,
                                insn.Immediate,
                                isStr: insn.Op == OpCode.LoadStaticStr3D,
                                i3_0,
                                i3_1,
                                i3_2,
                                staticVars,
                                localDescriptors);
                        }

                        if (insn.Op == OpCode.LoadStaticInt3D)
                        {
                            ClearRegTag(regTag, insn.A, intRegCount);
                        }

                        break;

                    case OpCode.LoadCharaInt1D:
                    case OpCode.LoadCharaInt1DImm:
                    case OpCode.LoadCharaInt2D:
                    {
                        byte cBit = ResolveCharaBit(insn.Aux, insn.B, regTag, regCharaBit, intRegCount);
                        insnCharaBit[i] = cBit;
                        insnInBounds[i] = IsCharaLoadInBounds(in insn, regTag, regConst, intRegCount, staticVars);
                        if (cBit != 0)
                        {
                            gen |= cBit;
                        }

                        ClearRegTag(regTag, insn.A, intRegCount);
                        break;
                    }

                    case OpCode.LoadCharaStr1D:
                    case OpCode.LoadCharaStr1DImm:
                    {
                        byte cBit = ResolveCharaBit(insn.Aux, insn.B, regTag, regCharaBit, intRegCount);
                        insnCharaBit[i] = cBit;
                        insnInBounds[i] = IsCharaLoadInBounds(in insn, regTag, regConst, intRegCount, staticVars);
                        if (cBit != 0)
                        {
                            gen |= cBit;
                        }

                        break;
                    }

                    case OpCode.StoreCharaInt1D:
                    case OpCode.StoreCharaInt1DImm:
                    case OpCode.StoreCharaInt2D:
                    case OpCode.StoreCharaStr1D:
                    case OpCode.StoreCharaStr1DImm:
                    {
                        byte cBit = ResolveCharaBit(insn.Aux, insn.B, regTag, regCharaBit, intRegCount);
                        insnCharaBit[i] = cBit;
                        if (cBit != 0)
                        {
                            gen |= cBit;
                        }

                        break;
                    }

                    case OpCode.StoreCharaInt1DImmVal:
                    {
                        // ABI: A = charaReg (0 if implicit != Reg), B = i16 val, C = u16 elem.
                        byte cBit = ResolveCharaBit(insn.Aux, insn.A, regTag, regCharaBit, intRegCount);
                        insnCharaBit[i] = cBit;
                        if (cBit != 0)
                        {
                            gen |= cBit;
                        }

                        break;
                    }

                    case OpCode.StoreStaticInt:
                    case OpCode.StoreStaticInt1D:
                    case OpCode.StoreStaticInt1DImm:
                    case OpCode.StoreStaticInt2D:
                    case OpCode.StoreStaticInt3D:
                        if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic)
                        {
                            byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                            if (bit != 0)
                            {
                                byte surv = (byte)(AllCharaBits & ~bit);
                                keep &= surv;
                                gen &= surv;
                                minKeep &= surv;
                                InvalidateCharaRegTags(regTag, regCharaBit, intRegCount, bit);
                            }
                        }

                        break;

                    case OpCode.AddStoreStaticInt1DImm:
                    {
                        BytecodeAbi.UnpackAddStoreAux(insn.Aux, out VariableSlotOrigin addOrigin, out _, out bool discardDst);
                        if (addOrigin == VariableSlotOrigin.ModuleStatic)
                        {
                            byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                            if (bit != 0)
                            {
                                byte surv = (byte)(AllCharaBits & ~bit);
                                keep &= surv;
                                gen &= surv;
                                minKeep &= surv;
                                InvalidateCharaRegTags(regTag, regCharaBit, intRegCount, bit);
                            }
                        }

                        if (!discardDst)
                        {
                            ClearRegTag(regTag, insn.A, intRegCount);
                        }

                        break;
                    }

                    default:
                    {
                        if (ClearsAllValidCharaBits(insn.Op))
                        {
                            keep = 0;
                            gen = 0;
                            minKeep = 0;
                            InvalidateAllCharaRegTags(regTag, intRegCount);
                        }

                        InvalidatePotentialIntDef(in insn, regTag, intRegCount);
                        break;
                    }
                }
            }

            blockKeep[b] = keep;
            blockGen[b] = gen;
            blockMinKeep[b] = minKeep;
        }

        if (!enableTier2Mask)
        {
            validMaskBefore.AsSpan(0, count).Clear();
            return;
        }

        // Inter-block forward dataflow for 4-bit validCharaMask (entry = 0, merge = bitwise &).
        byte[] blockMaskIn = s.BlockMaskIn;
        int[] workQueue = s.WorkQueue;
        bool[] inWorklist = s.InWorklist;
        int[] pcToBlock = s.PcToBlock;

        blockMaskIn.AsSpan(0, blockCount).Fill(UnvisitedMask);
        inWorklist.AsSpan(0, blockCount).Clear();

        int qHead = 0;
        int qTail = 0;
        int qCount = 0;

        void Enqueue(int blk)
        {
            if (!inWorklist[blk])
            {
                inWorklist[blk] = true;
                workQueue[qTail] = blk;
                qTail++;
                if (qTail == blockCount)
                {
                    qTail = 0;
                }

                qCount++;
            }
        }

        void MergeInto(int succ, byte incoming)
        {
            byte prev = blockMaskIn[succ];
            if (prev == UnvisitedMask)
            {
                blockMaskIn[succ] = incoming;
                Enqueue(succ);
            }
            else
            {
                byte merged = (byte)(prev & incoming);
                if (merged != prev)
                {
                    blockMaskIn[succ] = merged;
                    Enqueue(succ);
                }
            }
        }

        blockMaskIn[0] = 0;
        Enqueue(0);
        if (hasRestartPc && (uint)restartRelPc < (uint)count)
        {
            int restartBlk = pcToBlock[restartRelPc];
            blockMaskIn[restartBlk] = 0;
            Enqueue(restartBlk);
        }

        bool hasPassiveGuards = s.PassiveGuards.Count > 0;
        while (qCount > 0)
        {
            int b = workQueue[qHead];
            qHead++;
            if (qHead == blockCount)
            {
                qHead = 0;
            }

            qCount--;
            inWorklist[b] = false;

            byte inM = blockMaskIn[b];
            byte outM = (byte)((inM & blockKeep[b]) | blockGen[b]);
            int bEnd = blockEnd[b];
            Instruction last = code[bEnd - 1];

            if (bEnd < count && !OpCodeTraits.IsUnconditionalTerminator(in last) && !OpCodeTraits.IsJumpTable(last.Op))
            {
                MergeInto(b + 1, outM);
            }

            if (OpCodeTraits.HasPcImmediate(last.Op))
            {
                // CatchEnter targets are only entered after a missing Try* call (which clears all bits).
                byte edgeMask = last.Op == OpCode.CatchEnter ? (byte)0 : outM;
                MergeInto(pcToBlock[last.Immediate], edgeMask);
            }
            else if (OpCodeTraits.IsJumpTable(last.Op) && jumpTables is not null)
            {
                CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in last)];
                int[] targets = tbl.TargetsRelToFn;
                for (int k = 0; k < targets.Length; k++)
                {
                    MergeInto(pcToBlock[targets[k]], outM);
                }

                MergeInto(pcToBlock[tbl.DefaultRelToFn], outM);
            }

            if (hasAnyCatchEnter && IsCatchableCall(last.Op))
            {
                if (allCatchActive)
                {
                    for (int c = 0; c < s.CatchTargets.Count; c++)
                    {
                        MergeInto(pcToBlock[s.CatchTargets[c]], 0);
                    }
                }
                else
                {
                    ulong cMask = s.BlockCatchIn[b];
                    for (int c = 0; c < s.CatchTargets.Count; c++)
                    {
                        if ((cMask & (1UL << c)) != 0)
                        {
                            MergeInto(pcToBlock[s.CatchTargets[c]], 0);
                        }
                    }
                }
            }

            if (hasPassiveGuards)
            {
                byte excMask = (byte)(inM & blockMinKeep[b]);
                int bStart = blockStart[b];
                for (int g = 0; g < s.PassiveGuards.Count; g++)
                {
                    (int guardPc, int endPc) = s.PassiveGuards[g];
                    if (bStart > guardPc && bEnd <= endPc)
                    {
                        MergeInto(pcToBlock[endPc], excMask);
                    }
                }
            }
        }

        // Materialize validMaskBefore[i] for every instruction in each block.
        for (int b = 0; b < blockCount; b++)
        {
            int bStart = blockStart[b];
            int bEnd = blockEnd[b];
            byte cur = blockMaskIn[b];
            if (cur == UnvisitedMask)
            {
                validMaskBefore.AsSpan(bStart, bEnd - bStart).Clear();
                continue;
            }

            for (int i = bStart; i < bEnd; i++)
            {
                validMaskBefore[i] = cur;
                Instruction insn = code[i];
                if (insn.Op is OpCode.LoadCharaInt1D or OpCode.LoadCharaInt1DImm or OpCode.LoadCharaInt2D
                    or OpCode.LoadCharaStr1D or OpCode.LoadCharaStr1DImm
                    or OpCode.StoreCharaInt1D or OpCode.StoreCharaInt1DImm or OpCode.StoreCharaInt2D
                    or OpCode.StoreCharaStr1D or OpCode.StoreCharaStr1DImm
                    or OpCode.StoreCharaInt1DImmVal)
                {
                    cur |= insnCharaBit[i];
                }
                else if (insn.Op is OpCode.StoreStaticInt or OpCode.StoreStaticInt1D or OpCode.StoreStaticInt1DImm
                    or OpCode.StoreStaticInt2D or OpCode.StoreStaticInt3D)
                {
                    if (insn.Aux == (ushort)VariableSlotOrigin.ModuleStatic)
                    {
                        byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                        if (bit != 0)
                        {
                            cur &= (byte)(AllCharaBits & ~bit);
                        }
                    }
                }
                else if (insn.Op == OpCode.AddStoreStaticInt1DImm)
                {
                    BytecodeAbi.UnpackAddStoreAux(insn.Aux, out VariableSlotOrigin addOrigin, out _, out _);
                    if (addOrigin == VariableSlotOrigin.ModuleStatic)
                    {
                        byte bit = CharaBitForSlot(insn.Immediate, targetSlot, masterSlot, playerSlot, assiSlot);
                        if (bit != 0)
                        {
                            cur &= (byte)(AllCharaBits & ~bit);
                        }
                    }
                }
                else if (ClearsAllValidCharaBits(insn.Op))
                {
                    cur = 0;
                }
            }
        }
    }

    private static bool ClearsAllValidCharaBits(OpCode op) =>
        op is OpCode.StoreRefInt
            or OpCode.Call
            or OpCode.TryCall
            or OpCode.CallDynamic
            or OpCode.CallBase
            or OpCode.CallEventGroup
            or OpCode.CallSharpPlugin
            or OpCode.CallExtension
            or OpCode.JumpFunc
            or OpCode.TryJumpFunc
            or OpCode.JumpFuncDynamic
            or OpCode.BuiltinCallInt
            or OpCode.BuiltinCallStr
            or OpCode.BuiltinInstruction
            or OpCode.DynamicEvalExprInt
            or OpCode.DynamicEvalExprStr
            or OpCode.DynamicEvalStrForm
            or OpCode.DynamicGetVarInt
            or OpCode.DynamicGetVarStr
            or OpCode.DynamicSetVarInt
            or OpCode.DynamicSetVarStr
            or OpCode.DynamicExistVar
            or OpCode.DynamicExistVarCell
            or OpCode.WaitInput
            or OpCode.YieldFrame
            or OpCode.AwaitMillis
            or OpCode.BeginSystemPhase
            or OpCode.ReturnVoid
            or OpCode.ReturnInt
            or OpCode.ReturnStr
            or OpCode.Halt;

    private static void InvalidatePotentialIntDef(in Instruction insn, RegValueTag[] regTag, ushort intRegCount)
    {
        switch (insn.Op)
        {
            case OpCode.AddInt:
            case OpCode.SubInt:
            case OpCode.MulInt:
            case OpCode.AddIntImm:
            case OpCode.SubIntImm:
            case OpCode.MulIntImm:
            case OpCode.CmpIntImm:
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
            case OpCode.LoadRefInt:
            case OpCode.ForStep:
            case OpCode.Call:
            case OpCode.CallExtension:
            case OpCode.TryCall:
            case OpCode.CallDynamic:
            case OpCode.CallBase:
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
            case OpCode.LoadByRefTarget:
                ClearRegTag(regTag, insn.A, intRegCount);
                break;

            case OpCode.AddStoreStaticInt1DImm:
            {
                BytecodeAbi.UnpackAddStoreAux(insn.Aux, out _, out _, out bool discardDst);
                if (!discardDst)
                {
                    ClearRegTag(regTag, insn.A, intRegCount);
                }

                break;
            }

            case OpCode.ForInit:
                if ((insn.Aux & 1) != 0)
                {
                    ClearRegTag(regTag, insn.A, intRegCount);
                }

                break;

            case OpCode.GraphicsDrawSprite:
            case OpCode.GraphicsDrawText:
            case OpCode.GraphicsDrawRect:
            case OpCode.GraphicsCompose:
            case OpCode.SpriteCreate:
                regTag.AsSpan(0, intRegCount).Clear();
                break;
        }
    }

    private static OpRemovability ClassifyRemovability(
        in Instruction insn,
        bool isProvenInBounds,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        switch (insn.Op)
        {
            // 100% throw-free integer/real constants, moves, ALU, bitwise, shifts, comparisons, logical ops
            case OpCode.LoadIntImm:
            case OpCode.LoadIntConst:
            case OpCode.MoveInt:
            case OpCode.AddInt:
            case OpCode.SubInt:
            case OpCode.MulInt:
            case OpCode.AddIntImm:
            case OpCode.SubIntImm:
            case OpCode.MulIntImm:
            case OpCode.CmpIntImm:
            case OpCode.NegInt:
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
            case OpCode.IntToReal:
            case OpCode.RealToInt:
            case OpCode.NegReal:
            case OpCode.AddReal:
            case OpCode.SubReal:
            case OpCode.MulReal:
            case OpCode.CmpEqReal:
            case OpCode.CmpNeReal:
            case OpCode.CmpLtReal:
            case OpCode.CmpLeReal:
            case OpCode.CmpGtReal:
            case OpCode.CmpGeReal:
            case OpCode.LogicalNotReal:
                return OpRemovability.Tier1PureInt;

            // 100% throw-free string constants, moves, concat
            case OpCode.LoadStrConst:
            case OpCode.MoveStr:
            case OpCode.ConcatStr:
                return OpRemovability.Tier1PureStr;

            // FormatStr1 is throw-free when writing to a register (not direct-printing).
            case OpCode.FormatStr1:
            {
                BytecodeAbi.UnpackFormatStr1Aux(insn.Aux, out _, out bool directPrint, out _);
                return directPrint ? OpRemovability.Never : OpRemovability.Tier1PureStr;
            }

            // ToStr / RealToStr are throw-free ONLY when Aux == 0 (custom format strings can throw FormatException).
            case OpCode.ToStr:
            case OpCode.RealToStr:
                return insn.Aux == 0 ? OpRemovability.Tier1PureStr : OpRemovability.Never;

            // 0D static / frame-local loads
            case OpCode.LoadStaticInt:
                return IsSafeNonCalcStatic0D((VariableSlotOrigin)insn.Aux, insn.Immediate, isStr: false, staticVars, localDescriptors)
                    ? OpRemovability.Tier1PureInt
                    : OpRemovability.Never;

            case OpCode.LoadStaticStr:
                return IsSafeNonCalcStatic0D((VariableSlotOrigin)insn.Aux, insn.Immediate, isStr: true, staticVars, localDescriptors)
                    ? OpRemovability.Tier1PureStr
                    : OpRemovability.Never;

            // 1D / 2D / 3D static / frame-local loads
            case OpCode.LoadStaticInt1D:
            case OpCode.LoadStaticInt1DImm:
            case OpCode.LoadStaticInt2D:
            case OpCode.LoadStaticInt3D:
                if (isProvenInBounds)
                {
                    return OpRemovability.Tier1PureInt;
                }

                return IsNonCalcNonRefStaticSlot((VariableSlotOrigin)insn.Aux, insn.Immediate, isStr: false, staticVars, localDescriptors)
                    ? OpRemovability.UncheckedStaticLoadInt
                    : OpRemovability.Never;

            case OpCode.LoadStaticStr1D:
            case OpCode.LoadStaticStr1DImm:
            case OpCode.LoadStaticStr2D:
            case OpCode.LoadStaticStr3D:
                if (isProvenInBounds)
                {
                    return OpRemovability.Tier1PureStr;
                }

                return IsNonCalcNonRefStaticSlot((VariableSlotOrigin)insn.Aux, insn.Immediate, isStr: true, staticVars, localDescriptors)
                    ? OpRemovability.UncheckedStaticLoadStr
                    : OpRemovability.Never;

            // Character loads (never Tier 1; handled by Tier 2 validCharaMask / canonical guard or Tier 3)
            case OpCode.LoadCharaInt1D:
            case OpCode.LoadCharaInt1DImm:
            case OpCode.LoadCharaInt2D:
                return TryGetStaticVar(staticVars, insn.Immediate) is { IsCharaData: true, IsCalc: false, IsByRef: false } ci
                    && ci.ValueKind != VariableValueKind.Str
                    ? OpRemovability.CharaLoadInt
                    : OpRemovability.Never;

            case OpCode.LoadCharaStr1D:
            case OpCode.LoadCharaStr1DImm:
                return TryGetStaticVar(staticVars, insn.Immediate) is { IsCharaData: true, IsCalc: false, IsByRef: false, ValueKind: VariableValueKind.Str }
                    ? OpRemovability.CharaLoadStr
                    : OpRemovability.Never;

            default:
                return OpRemovability.Never;
        }
    }

    private static bool IsSafeNonCalcStatic0D(
        VariableSlotOrigin origin,
        int slotId,
        bool isStr,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        if (origin == VariableSlotOrigin.FrameLocal)
        {
            VariableSlotDescriptor? local = TryGetLocalDescriptor(localDescriptors, slotId);
            if (local is null || local.Scope != VariableScopeKind.FunctionDynamic)
            {
                return false;
            }

            if (isStr ? local.ValueKind != VariableValueKind.Str : local.ValueKind == VariableValueKind.Str)
            {
                return false;
            }

            int rank = local.Dimensions.IsDefault ? 0 : local.Dimensions.Length;
            return rank == 0 || (rank == 1 && local.Dimensions[0] >= 1);
        }

        if (origin == VariableSlotOrigin.ModuleStatic)
        {
            ResolvedVariable? rv = TryGetStaticVar(staticVars, slotId);
            if (rv is null || rv.IsCalc || rv.IsCharaData || rv.IsByRef)
            {
                return false;
            }

            if (isStr ? rv.ValueKind != VariableValueKind.Str : rv.ValueKind == VariableValueKind.Str)
            {
                return false;
            }

            if (rv.ArrayRank == 0)
            {
                return true;
            }

            return rv.ArrayRank == 1 && !rv.Dimensions.IsDefault && rv.Dimensions.Length >= 1 && rv.Dimensions[0] >= 1;
        }

        return false;
    }

    private static bool IsNonCalcNonRefStaticSlot(
        VariableSlotOrigin origin,
        int slotId,
        bool isStr,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        if (origin == VariableSlotOrigin.FrameLocal)
        {
            VariableSlotDescriptor? local = TryGetLocalDescriptor(localDescriptors, slotId);
            return local is not null
                && local.Scope == VariableScopeKind.FunctionDynamic
                && (isStr ? local.ValueKind == VariableValueKind.Str : local.ValueKind != VariableValueKind.Str);
        }

        if (origin == VariableSlotOrigin.ModuleStatic)
        {
            ResolvedVariable? rv = TryGetStaticVar(staticVars, slotId);
            return rv is not null
                && !rv.IsCalc
                && !rv.IsCharaData
                && !rv.IsByRef
                && (isStr ? rv.ValueKind == VariableValueKind.Str : rv.ValueKind != VariableValueKind.Str);
        }

        return false;
    }

    private static bool IsStaticLoadInBounds1D(
        VariableSlotOrigin origin,
        int slotId,
        bool isStr,
        long idx0,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        if (idx0 < 0)
        {
            return false;
        }

        if (origin == VariableSlotOrigin.FrameLocal)
        {
            VariableSlotDescriptor? local = TryGetLocalDescriptor(localDescriptors, slotId);
            return local is not null
                && local.Scope == VariableScopeKind.FunctionDynamic
                && (isStr ? local.ValueKind == VariableValueKind.Str : local.ValueKind != VariableValueKind.Str)
                && !local.Dimensions.IsDefault
                && local.Dimensions.Length == 1
                && (ulong)idx0 < (ulong)local.Dimensions[0];
        }

        if (origin == VariableSlotOrigin.ModuleStatic)
        {
            ResolvedVariable? rv = TryGetStaticVar(staticVars, slotId);
            return rv is not null
                && !rv.IsSetByGame && !rv.IsCalc
                && !rv.IsCharaData
                && !rv.IsByRef
                && (isStr ? rv.ValueKind == VariableValueKind.Str : rv.ValueKind != VariableValueKind.Str)
                && rv.ArrayRank == 1
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length == 1
                && (ulong)idx0 < (ulong)rv.Dimensions[0];
        }

        return false;
    }

    private static bool IsStaticLoadInBounds2D(
        VariableSlotOrigin origin,
        int slotId,
        bool isStr,
        long idx0,
        long idx1,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        if (idx0 < 0 || idx1 < 0)
        {
            return false;
        }

        if (origin == VariableSlotOrigin.FrameLocal)
        {
            VariableSlotDescriptor? local = TryGetLocalDescriptor(localDescriptors, slotId);
            return local is not null
                && local.Scope == VariableScopeKind.FunctionDynamic
                && (isStr ? local.ValueKind == VariableValueKind.Str : local.ValueKind != VariableValueKind.Str)
                && !local.Dimensions.IsDefault
                && local.Dimensions.Length == 2
                && (ulong)idx0 < (ulong)local.Dimensions[0]
                && (ulong)idx1 < (ulong)local.Dimensions[1];
        }

        if (origin == VariableSlotOrigin.ModuleStatic)
        {
            ResolvedVariable? rv = TryGetStaticVar(staticVars, slotId);
            return rv is not null
                && !rv.IsSetByGame && !rv.IsCalc
                && !rv.IsCharaData
                && !rv.IsByRef
                && (isStr ? rv.ValueKind == VariableValueKind.Str : rv.ValueKind != VariableValueKind.Str)
                && rv.ArrayRank == 2
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length == 2
                && (ulong)idx0 < (ulong)rv.Dimensions[0]
                && (ulong)idx1 < (ulong)rv.Dimensions[1];
        }

        return false;
    }

    private static bool IsStaticLoadInBounds3D(
        VariableSlotOrigin origin,
        int slotId,
        bool isStr,
        long idx0,
        long idx1,
        long idx2,
        IReadOnlyList<ResolvedVariable> staticVars,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        if (idx0 < 0 || idx1 < 0 || idx2 < 0)
        {
            return false;
        }

        if (origin == VariableSlotOrigin.FrameLocal)
        {
            VariableSlotDescriptor? local = TryGetLocalDescriptor(localDescriptors, slotId);
            return local is not null
                && local.Scope == VariableScopeKind.FunctionDynamic
                && (isStr ? local.ValueKind == VariableValueKind.Str : local.ValueKind != VariableValueKind.Str)
                && !local.Dimensions.IsDefault
                && local.Dimensions.Length == 3
                && (ulong)idx0 < (ulong)local.Dimensions[0]
                && (ulong)idx1 < (ulong)local.Dimensions[1]
                && (ulong)idx2 < (ulong)local.Dimensions[2];
        }

        if (origin == VariableSlotOrigin.ModuleStatic)
        {
            ResolvedVariable? rv = TryGetStaticVar(staticVars, slotId);
            return rv is not null
                && !rv.IsSetByGame && !rv.IsCalc
                && !rv.IsCharaData
                && !rv.IsByRef
                && (isStr ? rv.ValueKind == VariableValueKind.Str : rv.ValueKind != VariableValueKind.Str)
                && rv.ArrayRank == 3
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length == 3
                && (ulong)idx0 < (ulong)rv.Dimensions[0]
                && (ulong)idx1 < (ulong)rv.Dimensions[1]
                && (ulong)idx2 < (ulong)rv.Dimensions[2];
        }

        return false;
    }

    private static bool IsCharaLoadInBounds(
        in Instruction insn,
        RegValueTag[] regTag,
        long[] regConst,
        ushort intRegCount,
        IReadOnlyList<ResolvedVariable> staticVars)
    {
        ResolvedVariable? rv = TryGetStaticVar(staticVars, insn.Immediate);
        if (rv is null || !rv.IsCharaData || rv.IsSetByGame || rv.IsCalc || rv.IsByRef)
        {
            return false;
        }

        int subKind = BytecodeAbi.UnpackCharaRank(insn.Aux);
        if (insn.Op == OpCode.LoadCharaInt1DImm)
        {
            if (rv.ValueKind == VariableValueKind.Str)
            {
                return false;
            }

            if (subKind == 1)
            {
                return rv.ArrayRank == 0;
            }

            return subKind == 0
                && rv.ArrayRank == 1
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length >= 1
                && rv.Dimensions[0] > 0
                && (ulong)insn.C < (ulong)rv.Dimensions[0];
        }

        if (insn.Op == OpCode.LoadCharaStr1DImm)
        {
            if (rv.ValueKind != VariableValueKind.Str)
            {
                return false;
            }

            if (subKind == 1)
            {
                return rv.ArrayRank == 0;
            }

            return subKind == 0
                && rv.ArrayRank == 1
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length >= 1
                && rv.Dimensions[0] > 0
                && (ulong)insn.C < (ulong)rv.Dimensions[0];
        }

        if (insn.Op == OpCode.LoadCharaInt1D)
        {
            if (rv.ValueKind == VariableValueKind.Str)
            {
                return false;
            }

            if (subKind == 1)
            {
                return rv.ArrayRank == 0;
            }

            return subKind == 0
                && rv.ArrayRank == 1
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length >= 1
                && TryGetConst(regTag, regConst, insn.C, intRegCount, out long e0)
                && e0 >= 0
                && (ulong)e0 < (ulong)rv.Dimensions[0];
        }

        if (insn.Op == OpCode.LoadCharaStr1D)
        {
            if (rv.ValueKind != VariableValueKind.Str)
            {
                return false;
            }

            if (subKind == 1)
            {
                return rv.ArrayRank == 0;
            }

            if (subKind == 0)
            {
                return rv.ArrayRank == 1
                    && !rv.Dimensions.IsDefault
                    && rv.Dimensions.Length >= 1
                    && TryGetConst(regTag, regConst, insn.C, intRegCount, out long e0)
                    && e0 >= 0
                    && (ulong)e0 < (ulong)rv.Dimensions[0];
            }

            if (subKind == 2)
            {
                return rv.ArrayRank == 2
                    && !rv.Dimensions.IsDefault
                    && rv.Dimensions.Length >= 2
                    && TryGetConst(regTag, regConst, insn.C, intRegCount, out long e0)
                    && TryGetConst(regTag, regConst, insn.D, intRegCount, out long e1)
                    && e0 >= 0
                    && e1 >= 0
                    && (ulong)e0 < (ulong)rv.Dimensions[0]
                    && (ulong)e1 < (ulong)rv.Dimensions[1];
            }

            return false;
        }

        if (insn.Op == OpCode.LoadCharaInt2D)
        {
            return rv.ValueKind != VariableValueKind.Str
                && rv.ArrayRank == 2
                && !rv.Dimensions.IsDefault
                && rv.Dimensions.Length >= 2
                && TryGetConst(regTag, regConst, insn.C, intRegCount, out long e0)
                && TryGetConst(regTag, regConst, insn.D, intRegCount, out long e1)
                && e0 >= 0
                && e1 >= 0
                && (ulong)e0 < (ulong)rv.Dimensions[0]
                && (ulong)e1 < (ulong)rv.Dimensions[1];
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Pass D — Unreachable Code & Dead Epilogue Cleanup
    // -------------------------------------------------------------------------

    private static bool RunPassD_UnreachableCleanup(
        OptimizerScratch s,
        ref int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        ref int restartRelPc)
    {
        if (count <= 1)
        {
            return false;
        }

        Instruction[] code = s.Code;
        bool[] reachable = s.Reachable;
        int[] work = s.WorkQueue;
        bool[] removed = s.Removed;

        reachable.AsSpan(0, count).Clear();
        int top = 0;

        reachable[0] = true;
        work[top++] = 0;

        if (hasRestartPc && (uint)restartRelPc < (uint)count && !reachable[restartRelPc])
        {
            reachable[restartRelPc] = true;
            work[top++] = restartRelPc;
        }

        while (top > 0)
        {
            int pc = work[--top];
            Instruction insn = code[pc];

            if (pc + 1 < count
                && !OpCodeTraits.IsUnconditionalTerminator(in insn)
                && !OpCodeTraits.IsJumpTable(insn.Op)
                && !reachable[pc + 1])
            {
                reachable[pc + 1] = true;
                work[top++] = pc + 1;
            }

            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                int target = insn.Immediate;
                if ((uint)target < (uint)count && !reachable[target])
                {
                    reachable[target] = true;
                    work[top++] = target;
                }
            }
            else if (OpCodeTraits.IsJumpTable(insn.Op) && jumpTables is not null)
            {
                CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in insn)];
                int[] targets = tbl.TargetsRelToFn;
                for (int k = 0; k < targets.Length; k++)
                {
                    int target = targets[k];
                    if ((uint)target < (uint)count && !reachable[target])
                    {
                        reachable[target] = true;
                        work[top++] = target;
                    }
                }

                int defTarget = tbl.DefaultRelToFn;
                if ((uint)defTarget < (uint)count && !reachable[defTarget])
                {
                    reachable[defTarget] = true;
                    work[top++] = defTarget;
                }
            }
        }

        bool anyRemoved = false;
        for (int i = 0; i < count; i++)
        {
            if (!reachable[i])
            {
                removed[i] = true;
                anyRemoved = true;
            }
        }

        if (anyRemoved)
        {
            return Compact(s, ref count, fnStart, jumpTables, hasRestartPc, ref restartRelPc);
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Basic Block Builder & Backward Register Liveness
    // -------------------------------------------------------------------------

    private static void BuildTargetFlags(
        Instruction[] code,
        int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        int restartRelPc,
        bool[] isTarget)
    {
        isTarget.AsSpan(0, count).Clear();
        isTarget[0] = true;
        if (hasRestartPc && (uint)restartRelPc < (uint)count)
        {
            isTarget[restartRelPc] = true;
        }

        for (int i = 0; i < count; i++)
        {
            Instruction insn = code[i];
            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                isTarget[insn.Immediate] = true;
            }
            else if (OpCodeTraits.IsJumpTable(insn.Op) && jumpTables is not null)
            {
                CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in insn)];
                int[] targets = tbl.TargetsRelToFn;
                for (int k = 0; k < targets.Length; k++)
                {
                    isTarget[targets[k]] = true;
                }

                isTarget[tbl.DefaultRelToFn] = true;
            }
        }
    }

    private static int BuildBasicBlocks(
        OptimizerScratch s,
        int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        int restartRelPc,
        out bool hasAnyCatchEnter,
        out bool allCatchActive)
    {
        Instruction[] code = s.Code;
        bool[] isTarget = s.IsTarget;
        bool[] leader = s.Leader;
        int[] pcToBlock = s.PcToBlock;
        int[] blockStart = s.BlockStart;
        int[] blockEnd = s.BlockEnd;

        BuildTargetFlags(code, count, fnStart, jumpTables, hasRestartPc, restartRelPc, isTarget);

        s.CatchTargets.Clear();
        s.PassiveGuards.Clear();
        Dictionary<int, int>? catchTargetIndex = null;

        for (int i = 0; i < count; i++)
        {
            Instruction insn = code[i];
            if (insn.Op == OpCode.CatchEnter)
            {
                catchTargetIndex ??= [];
                if (!catchTargetIndex.ContainsKey(insn.Immediate))
                {
                    catchTargetIndex[insn.Immediate] = s.CatchTargets.Count;
                    s.CatchTargets.Add(insn.Immediate);
                }
            }
            else if (insn.Op == OpCode.BeginDebugGuard && insn.Aux == 0)
            {
                s.PassiveGuards.Add((i, insn.Immediate));
            }
        }

        hasAnyCatchEnter = s.CatchTargets.Count > 0;
        allCatchActive = s.CatchTargets.Count > 64;

        leader.AsSpan(0, count).Clear();
        leader[0] = true;
        if (hasRestartPc && (uint)restartRelPc < (uint)count)
        {
            leader[restartRelPc] = true;
        }

        for (int i = 0; i < count; i++)
        {
            if (isTarget[i])
            {
                leader[i] = true;
            }

            if (i + 1 < count)
            {
                Instruction insn = code[i];
                if (OpCodeTraits.HasPcImmediate(insn.Op)
                    || OpCodeTraits.IsJumpTable(insn.Op)
                    || OpCodeTraits.IsUnconditionalTerminator(in insn)
                    || insn.Op == OpCode.CatchLeave
                    || (hasAnyCatchEnter && IsCatchableCall(insn.Op)))
                {
                    leader[i + 1] = true;
                }
            }
        }

        int blockCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (leader[i])
            {
                if (blockCount > 0)
                {
                    blockEnd[blockCount - 1] = i;
                }

                blockStart[blockCount++] = i;
            }

            pcToBlock[i] = blockCount - 1;
        }

        blockEnd[blockCount - 1] = count;

        // Forward may-analysis for active CatchEnter targets when CatchEnter is present (<= 64 distinct targets).
        if (hasAnyCatchEnter && !allCatchActive)
        {
            ulong[] blockCatchIn = s.BlockCatchIn;
            blockCatchIn.AsSpan(0, blockCount).Clear();

            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int b = 0; b < blockCount; b++)
                {
                    ulong inC = blockCatchIn[b];
                    int bEnd = blockEnd[b];
                    Instruction last = code[bEnd - 1];
                    ulong outC = last.Op switch
                    {
                        OpCode.CatchEnter => 1UL << catchTargetIndex![last.Immediate],
                        OpCode.CatchLeave => 0UL,
                        OpCode.Call or OpCode.CallExtension or OpCode.TryCall or OpCode.CallDynamic or OpCode.CallBase => 0UL,
                        _ => inC,
                    };

                    if (outC == 0UL)
                    {
                        continue;
                    }

                    if (bEnd < count && !OpCodeTraits.IsUnconditionalTerminator(in last) && !OpCodeTraits.IsJumpTable(last.Op))
                    {
                        if ((blockCatchIn[b + 1] & outC) != outC)
                        {
                            blockCatchIn[b + 1] |= outC;
                            changed = true;
                        }
                    }

                    if (OpCodeTraits.HasPcImmediate(last.Op) && last.Op != OpCode.CatchEnter)
                    {
                        int succ = pcToBlock[last.Immediate];
                        if ((blockCatchIn[succ] & outC) != outC)
                        {
                            blockCatchIn[succ] |= outC;
                            changed = true;
                        }
                    }
                    else if (OpCodeTraits.IsJumpTable(last.Op) && jumpTables is not null)
                    {
                        CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in last)];
                        int[] targets = tbl.TargetsRelToFn;
                        for (int k = 0; k < targets.Length; k++)
                        {
                            int succ = pcToBlock[targets[k]];
                            if ((blockCatchIn[succ] & outC) != outC)
                            {
                                blockCatchIn[succ] |= outC;
                                changed = true;
                            }
                        }

                        int defSucc = pcToBlock[tbl.DefaultRelToFn];
                        if ((blockCatchIn[defSucc] & outC) != outC)
                        {
                            blockCatchIn[defSucc] |= outC;
                            changed = true;
                        }
                    }
                }
            }
        }

        return blockCount;
    }

    private static void ComputeBackwardLiveness(
        OptimizerScratch s,
        int count,
        int blockCount,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasAnyCatchEnter,
        bool allCatchActive,
        ushort intRegCount,
        ushort strRegCount,
        int strConstCount,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors,
        out int intWords,
        out int totalWords)
    {
        intWords = Math.Max(1, (intRegCount + 63) >> 6);
        int strWords = Math.Max(1, (strRegCount + 63) >> 6);
        totalWords = intWords + strWords;
        s.EnsureLivenessCapacity(blockCount, totalWords);

        ulong[] liveIn = s.LiveIn;
        ulong[] scratchLive = s.ScratchLive;
        liveIn.AsSpan(0, blockCount * totalWords).Clear();

        Instruction[] code = s.Code;
        int[] blockStart = s.BlockStart;
        int[] blockEnd = s.BlockEnd;
        bool hasPassiveGuards = s.PassiveGuards.Count > 0;

        bool anyChanged = true;
        while (anyChanged)
        {
            anyChanged = false;
            for (int b = blockCount - 1; b >= 0; b--)
            {
                int bStart = blockStart[b];
                int bEnd = blockEnd[b];
                Instruction last = code[bEnd - 1];

                BuildBlockLiveOut(
                    s,
                    b,
                    bEnd,
                    in last,
                    count,
                    fnStart,
                    jumpTables,
                    hasAnyCatchEnter,
                    allCatchActive,
                    liveIn,
                    scratchLive,
                    totalWords);

                if (hasPassiveGuards)
                {
                    UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                }

                for (int i = bEnd - 1; i >= bStart; i--)
                {
                    ApplyBackwardDefUse(in code[i], scratchLive, intRegCount, strRegCount, intWords, strConstCount, localDescriptors);
                    if (hasPassiveGuards)
                    {
                        UnionEnclosingPassiveGuards(s, b, scratchLive, liveIn, totalWords);
                    }
                }

                int offset = b * totalWords;
                bool blockChanged = false;
                for (int w = 0; w < totalWords; w++)
                {
                    if (liveIn[offset + w] != scratchLive[w])
                    {
                        liveIn[offset + w] = scratchLive[w];
                        blockChanged = true;
                    }
                }

                if (blockChanged)
                {
                    anyChanged = true;
                }
            }
        }
    }

    private static void BuildBlockLiveOut(
        OptimizerScratch s,
        int b,
        int bEnd,
        in Instruction last,
        int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasAnyCatchEnter,
        bool allCatchActive,
        ulong[] liveIn,
        ulong[] dest,
        int totalWords)
    {
        dest.AsSpan(0, totalWords).Clear();
        int[] pcToBlock = s.PcToBlock;

        if (bEnd < count && !OpCodeTraits.IsUnconditionalTerminator(in last) && !OpCodeTraits.IsJumpTable(last.Op))
        {
            UnionBlockLiveIn(dest, liveIn, b + 1, totalWords);
        }

        if (OpCodeTraits.HasPcImmediate(last.Op))
        {
            UnionBlockLiveIn(dest, liveIn, pcToBlock[last.Immediate], totalWords);
        }
        else if (OpCodeTraits.IsJumpTable(last.Op) && jumpTables is not null)
        {
            CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in last)];
            int[] targets = tbl.TargetsRelToFn;
            for (int k = 0; k < targets.Length; k++)
            {
                UnionBlockLiveIn(dest, liveIn, pcToBlock[targets[k]], totalWords);
            }

            UnionBlockLiveIn(dest, liveIn, pcToBlock[tbl.DefaultRelToFn], totalWords);
        }

        if (hasAnyCatchEnter && IsCatchableCall(last.Op))
        {
            if (allCatchActive)
            {
                for (int c = 0; c < s.CatchTargets.Count; c++)
                {
                    UnionBlockLiveIn(dest, liveIn, pcToBlock[s.CatchTargets[c]], totalWords);
                }
            }
            else
            {
                ulong cMask = s.BlockCatchIn[b];
                for (int c = 0; c < s.CatchTargets.Count; c++)
                {
                    if ((cMask & (1UL << c)) != 0)
                    {
                        UnionBlockLiveIn(dest, liveIn, pcToBlock[s.CatchTargets[c]], totalWords);
                    }
                }
            }
        }
    }

    private static void UnionEnclosingPassiveGuards(
        OptimizerScratch s,
        int b,
        ulong[] dest,
        ulong[] liveIn,
        int totalWords)
    {
        int bStart = s.BlockStart[b];
        int bEnd = s.BlockEnd[b];
        int[] pcToBlock = s.PcToBlock;
        for (int g = 0; g < s.PassiveGuards.Count; g++)
        {
            (int guardPc, int endPc) = s.PassiveGuards[g];
            if (bStart > guardPc && bEnd <= endPc)
            {
                UnionBlockLiveIn(dest, liveIn, pcToBlock[endPc], totalWords);
            }
        }
    }

    private static void ApplyBackwardDefUse(
        in Instruction insn,
        ulong[] live,
        ushort intRegCount,
        ushort strRegCount,
        int intWords,
        int strConstCount,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        switch (insn.Op)
        {
            case OpCode.Nop:
            case OpCode.Halt:
            case OpCode.StrFormBegin:
            case OpCode.Jump:
            case OpCode.CatchEnter:
            case OpCode.CatchLeave:
            case OpCode.ReturnVoid:
            case OpCode.BeginSystemPhase:
            case OpCode.YieldFrame:
            case OpCode.BeginDebugGuard:
                break;

            case OpCode.LoadIntImm:
            case OpCode.LoadByRefTarget:
            case OpCode.LoadIntConst:
            case OpCode.LoadStaticInt:
            case OpCode.LoadStaticInt1DImm:
                KillInt(live, insn.A, intRegCount);
                break;

            case OpCode.LoadStrConst:
            case OpCode.StrFormBuild:
            case OpCode.LoadStaticStr:
            case OpCode.LoadStaticStr1DImm:
                KillStr(live, insn.A, intWords, strRegCount);
                break;

            case OpCode.MoveInt:
            case OpCode.AddIntImm:
            case OpCode.SubIntImm:
            case OpCode.MulIntImm:
            case OpCode.CmpIntImm:
            case OpCode.NegInt:
            case OpCode.BitNot:
            case OpCode.LogicalNot:
            case OpCode.LoadStaticInt1D:
            case OpCode.GraphicsDispose:
            case OpCode.CbgSetButtonMap:
            case OpCode.IntToReal:
            case OpCode.RealToInt:
            case OpCode.NegReal:
            case OpCode.LogicalNotReal:
                KillInt(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                break;

            case OpCode.MoveStr:
            case OpCode.DynamicEvalExprStr:
            case OpCode.DynamicEvalStrForm:
            case OpCode.DynamicGetVarStr:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                break;

            case OpCode.LoadStaticStr1D:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                break;

            case OpCode.ToInt:
            case OpCode.SpriteDispose:
            case OpCode.DynamicEvalExprInt:
            case OpCode.DynamicGetVarInt:
            case OpCode.DynamicExistVar:
                KillInt(live, insn.A, intRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                break;

            case OpCode.AddInt:
            case OpCode.SubInt:
            case OpCode.MulInt:
            case OpCode.DivInt:
            case OpCode.ModInt:
            case OpCode.PowerInt:
            case OpCode.BitAnd:
            case OpCode.BitOr:
            case OpCode.BitXor:
            case OpCode.ShiftLeft:
            case OpCode.ShiftRight:
            case OpCode.LogicalAnd:
            case OpCode.CmpEqInt:
            case OpCode.CmpNeInt:
            case OpCode.CmpLtInt:
            case OpCode.CmpLeInt:
            case OpCode.CmpGtInt:
            case OpCode.CmpGeInt:
            case OpCode.LoadStaticInt2D:
            case OpCode.GraphicsClear:
            case OpCode.AddReal:
            case OpCode.SubReal:
            case OpCode.MulReal:
            case OpCode.DivReal:
            case OpCode.ModReal:
            case OpCode.PowerReal:
            case OpCode.CmpEqReal:
            case OpCode.CmpNeReal:
            case OpCode.CmpLtReal:
            case OpCode.CmpLeReal:
            case OpCode.CmpGtReal:
            case OpCode.CmpGeReal:
                KillInt(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                break;

            case OpCode.TimesFloat:
                KillInt(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                if (insn.Aux == 1)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                }

                break;

            case OpCode.LoadStaticInt3D:
            case OpCode.GraphicsCreate:
            case OpCode.CbgSetGraphics:
                KillInt(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.LoadCharaInt2D:
                KillInt(live, insn.A, intRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.ConcatStr:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                MarkStrLive(live, insn.C, intWords, strRegCount);
                break;

            case OpCode.FormatStr1:
            {
                BytecodeAbi.UnpackFormatStr1Aux(insn.Aux, out FormatStr1ValueKind valKind, out bool directPrint, out _);
                if (!directPrint)
                {
                    KillStr(live, insn.A, intWords, strRegCount);
                }

                if (valKind == FormatStr1ValueKind.Str)
                {
                    MarkStrLive(live, insn.B, intWords, strRegCount);
                }
                else
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;
            }

            case OpCode.AddStoreStaticInt1DImm:
            {
                BytecodeAbi.UnpackAddStoreAux(insn.Aux, out _, out _, out bool discardDst);
                if (!discardDst)
                {
                    KillInt(live, insn.A, intRegCount);
                }

                break;
            }

            case OpCode.CmpEqStr:
            case OpCode.CmpNeStr:
            case OpCode.CmpLtStr:
            case OpCode.CmpLeStr:
            case OpCode.CmpGtStr:
            case OpCode.CmpGeStr:
                KillInt(live, insn.A, intRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                MarkStrLive(live, insn.C, intWords, strRegCount);
                break;

            case OpCode.ToStr:
            case OpCode.RealToStr:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                if (insn.Aux != 0)
                {
                    MarkStrLive(live, insn.C, intWords, strRegCount);
                }

                break;

            case OpCode.StrFormAppendLiteral:
                if ((uint)insn.Immediate >= (uint)strConstCount)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                break;

            case OpCode.StrFormAppendInt:
            case OpCode.StrFormAppendReal:
                MarkIntLive(live, insn.Aux == 0xFFFE ? insn.B : insn.A, intRegCount);
                break;

            case OpCode.StrFormAppendStr:
                MarkStrLive(live, insn.Aux == 0xFFFE ? insn.B : insn.A, intWords, strRegCount);
                break;

            case OpCode.StrFormAppendFormatted:
            {
                var fmtFlags = (StrFormFormatFlags)(insn.Aux & 0xFF);
                if ((fmtFlags & StrFormFormatFlags.IsString) != 0)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }
                else
                {
                    MarkIntLive(live, insn.A, intRegCount);
                }

                MarkIntLive(live, insn.B, intRegCount);
                break;
            }

            case OpCode.StoreStaticInt:
            case OpCode.StoreStaticInt1DImm:
            case OpCode.RepeatInit:
            case OpCode.JumpIfTrue:
            case OpCode.JumpIfFalse:
            case OpCode.JumpIfCmpImm:
            case OpCode.JumpTable:
            case OpCode.ClearLine:
                MarkIntLive(live, insn.A, intRegCount);
                break;

            case OpCode.JumpIfCmpInt:
                MarkIntLive(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                break;

            case OpCode.ReturnInt:
                if (insn.Aux == 0)
                {
                    MarkIntLive(live, insn.A, intRegCount);
                }

                break;

            case OpCode.ReturnStr:
                if (insn.Aux == 0)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                break;

            case OpCode.StoreStaticStr:
            case OpCode.StoreStaticStr1DImm:
            case OpCode.JumpTableStr:
            case OpCode.SetAlignment:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                break;

            case OpCode.Print:
            case OpCode.PrintLine:
            case OpCode.PrintWait:
            case OpCode.PrintSingle:
            case OpCode.PrintColumn:
            case OpCode.ReuseLastLine:
                if (((PrintModifierFlags)insn.Aux & (PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm)) == 0)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                break;

            case OpCode.StoreStaticInt1D:
                MarkIntLive(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                break;

            case OpCode.StoreStaticInt2D:
            case OpCode.PrintBar:
                MarkIntLive(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                break;

            case OpCode.StoreStaticInt3D:
            case OpCode.PrintShape:
                MarkIntLive(live, insn.A, intRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.StoreCharaInt2D:
                MarkIntLive(live, insn.A, intRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.StoreStaticStr1D:
            case OpCode.DynamicSetVarInt:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                break;

            case OpCode.LoadStaticStr2D:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                break;

            case OpCode.StoreStaticStr2D:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                break;

            case OpCode.LoadStaticStr3D:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.StoreStaticStr3D:
            case OpCode.PrintImg:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                MarkIntLive(live, insn.B, intRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.LoadCharaInt1D:
                KillInt(live, insn.A, intRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                if (BytecodeAbi.UnpackCharaRank(insn.Aux) != 1)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                }

                break;

            case OpCode.LoadCharaInt1DImm:
                KillInt(live, insn.A, intRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;

            case OpCode.StoreCharaInt1D:
                MarkIntLive(live, insn.A, intRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                if (BytecodeAbi.UnpackCharaRank(insn.Aux) != 1)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                }

                break;

            case OpCode.StoreCharaInt1DImm:
                MarkIntLive(live, insn.A, intRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;

            case OpCode.StoreCharaInt1DImmVal:
                // ABI: A = charaReg (0 if implicit != Reg), B = i16 val, C = u16 elem.
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.A, intRegCount);
                }

                break;

            case OpCode.LoadCharaStr1D:
                KillStr(live, insn.A, intWords, strRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                if (BytecodeAbi.UnpackCharaRank(insn.Aux) != 1)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                }

                if (BytecodeAbi.UnpackCharaRank(insn.Aux) == 2)
                {
                    MarkIntLive(live, insn.D, intRegCount);
                }

                break;

            case OpCode.LoadCharaStr1DImm:
                KillStr(live, insn.A, intWords, strRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;

            case OpCode.StoreCharaStr1D:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                if (BytecodeAbi.UnpackCharaRank(insn.Aux) != 1)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                }

                if (BytecodeAbi.UnpackCharaRank(insn.Aux) == 2)
                {
                    MarkIntLive(live, insn.D, intRegCount);
                }

                break;

            case OpCode.StoreCharaStr1DImm:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                if (BytecodeAbi.UnpackImplicitChara(insn.Aux) == ImplicitCharaKind.Reg)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;

            case OpCode.BindRefSlot:
            {
                var origin = (VariableSlotOrigin)(insn.Aux & 0xFF);
                bool hasCharaIdx = (insn.Aux & 0x100) != 0;
                if (origin == VariableSlotOrigin.DynamicByName)
                {
                    MarkStrLive(live, insn.B, intWords, strRegCount);
                    if (hasCharaIdx)
                    {
                        MarkIntLive(live, insn.C, intRegCount);
                    }
                }
                else if (origin is not (VariableSlotOrigin.FrameLocal or VariableSlotOrigin.RefPassthrough) && hasCharaIdx)
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;
            }

            case OpCode.LoadRefInt:
            {
                KillInt(live, insn.A, intRegCount);
                MarkRefSubscriptsLive(in insn, live, intRegCount, localDescriptors);
                break;
            }

            case OpCode.StoreRefInt:
                MarkIntLive(live, insn.A, intRegCount);
                MarkRefSubscriptsLive(in insn, live, intRegCount, localDescriptors);
                break;

            case OpCode.LoadRefStr:
            {
                KillStr(live, insn.A, intWords, strRegCount);
                MarkRefSubscriptsLive(in insn, live, intRegCount, localDescriptors);
                break;
            }

            case OpCode.StoreRefStr:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                MarkRefSubscriptsLive(in insn, live, intRegCount, localDescriptors);
                break;

            case OpCode.ForInit:
                if ((insn.Aux & 1) != 0)
                {
                    KillInt(live, insn.A, intRegCount);
                    MarkIntLive(live, insn.B, intRegCount);
                    MarkIntLive(live, insn.C, intRegCount);
                    MarkIntLive(live, insn.D, intRegCount);
                }
                else
                {
                    MarkIntLive(live, insn.A, intRegCount);
                    MarkIntLive(live, insn.B, intRegCount);
                    MarkIntLive(live, insn.C, intRegCount);
                }

                break;

            case OpCode.ForStep:
                MarkIntLive(live, insn.A, intRegCount);
                if ((insn.Aux & 1) != 0)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                    MarkIntLive(live, insn.D, intRegCount);
                }
                else
                {
                    MarkIntLive(live, insn.B, intRegCount);
                    MarkIntLive(live, insn.C, intRegCount);
                }

                break;

            case OpCode.RepeatStep:
                if ((insn.Aux & 1) != 0)
                {
                    MarkIntLive(live, insn.A, intRegCount);
                }

                break;

            case OpCode.Call:
            case OpCode.CallExtension:
            case OpCode.TryCall:
            case OpCode.JumpFunc:
            case OpCode.TryJumpFunc:
                // Conservatively do not kill insn.A because ReturnVoid / missing TRYCALL leaves caller register intact.
                MarkUserCallWindowLive(in insn, live, intRegCount, strRegCount, intWords);
                break;

            case OpCode.CallDynamic:
            case OpCode.CallBase:
            case OpCode.JumpFuncDynamic:
                MarkStrLive(live, (ushort)(insn.Immediate & 0xFFFF), intWords, strRegCount);
                MarkUserCallWindowLive(in insn, live, intRegCount, strRegCount, intWords);
                break;

            case OpCode.CallEventGroup:
                if ((uint)insn.Immediate >= (uint)strConstCount)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                break;

            case OpCode.CallSharpPlugin:
                if ((uint)insn.Immediate >= (uint)strConstCount)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                MarkBuiltinCallWindowLive(in insn, live, intRegCount, strRegCount, intWords);
                break;

            case OpCode.WaitInput:
            {
                var reqKind = (InputRequestKind)(insn.Aux & 0xFF);
                var flags = (WaitInputFlags)(insn.Aux & 0xFF00);
                if ((flags & WaitInputFlags.HasDefault) != 0)
                {
                    if (reqKind is InputRequestKind.IntValue or InputRequestKind.OneInt)
                    {
                        MarkIntLive(live, insn.B, intRegCount);
                    }
                    else if (reqKind is InputRequestKind.StringValue or InputRequestKind.OneString)
                    {
                        MarkStrLive(live, insn.B, intWords, strRegCount);
                    }
                }

                if ((flags & WaitInputFlags.HasTimeout) != 0)
                {
                    MarkIntLive(live, insn.C, intRegCount);
                }

                if ((flags & WaitInputFlags.HasTimeoutMessage) != 0)
                {
                    MarkStrLive(live, insn.D, intWords, strRegCount);
                }

                break;
            }

            case OpCode.AwaitMillis:
                if ((insn.Aux & 1) != 0 || insn.Immediate == 0)
                {
                    MarkIntLive(live, insn.A, intRegCount);
                }

                break;

            case OpCode.PrintButton:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                if ((insn.Aux & 0x8000) != 0)
                {
                    MarkStrLive(live, insn.B, intWords, strRegCount);
                }
                else
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;

            case OpCode.DrawLine:
                if (insn.Aux != 0)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                break;

            case OpCode.HtmlPrint:
            {
                var htmlFlags = (PrintModifierFlags)insn.Aux;
                if ((htmlFlags & (PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm)) == 0)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                if ((htmlFlags & (PrintModifierFlags.HtmlIsland | PrintModifierFlags.HtmlIslandDepthReg))
                    == (PrintModifierFlags.HtmlIsland | PrintModifierFlags.HtmlIslandDepthReg))
                {
                    MarkIntLive(live, insn.B, intRegCount);
                }

                break;
            }

            case OpCode.SetColor:
            case OpCode.SetBgColor:
            case OpCode.SetStyle:
                if (insn.Aux != 0xFFFF)
                {
                    MarkIntLive(live, insn.A, intRegCount);
                }

                break;

            case OpCode.SetFont:
                if (insn.Aux != 0xFFFF)
                {
                    MarkStrLive(live, insn.A, intWords, strRegCount);
                }

                break;

            case OpCode.CbgSetSprite:
                KillInt(live, insn.A, intRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                MarkIntLive(live, insn.D, intRegCount);
                break;

            case OpCode.CbgClear:
                KillInt(live, insn.A, intRegCount);
                break;

            case OpCode.AudioOp:
            case OpCode.BuiltinInstruction:
                MarkBuiltinCallWindowLive(in insn, live, intRegCount, strRegCount, intWords);
                break;

            case OpCode.BuiltinCallInt:
                KillInt(live, insn.A, intRegCount);
                MarkBuiltinCallWindowLive(in insn, live, intRegCount, strRegCount, intWords);
                break;

            case OpCode.BuiltinCallStr:
                KillStr(live, insn.A, intWords, strRegCount);
                MarkBuiltinCallWindowLive(in insn, live, intRegCount, strRegCount, intWords);
                break;

            case OpCode.DynamicSetVarStr:
                MarkStrLive(live, insn.A, intWords, strRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                break;

            case OpCode.DynamicExistVarCell:
                KillInt(live, insn.A, intRegCount);
                MarkStrLive(live, insn.B, intWords, strRegCount);
                MarkIntLive(live, insn.C, intRegCount);
                break;

            default:
                // Conservative fallback for unused/future opcodes (e.g. legacy GraphicsDraw*): mark all registers live.
                MarkAllRegsLive(live, intRegCount, strRegCount, intWords);
                break;
        }
    }

    private static void MarkRefSubscriptsLive(
        in Instruction insn,
        ulong[] live,
        ushort intRegCount,
        IReadOnlyList<VariableSlotDescriptor> localDescriptors)
    {
        int dims;
        if (insn.Aux > 0)
        {
            dims = insn.Aux;
        }
        else
        {
            VariableSlotDescriptor? local = TryGetLocalDescriptor(localDescriptors, insn.Immediate);
            dims = local is not null && !local.Dimensions.IsDefault ? local.Dimensions.Length : 3;
        }

        if (dims >= 1) MarkIntLive(live, insn.B, intRegCount);
        if (dims >= 2) MarkIntLive(live, insn.C, intRegCount);
        if (dims >= 3) MarkIntLive(live, insn.D, intRegCount);
    }

    private static void MarkUserCallWindowLive(
        in Instruction insn,
        ulong[] live,
        ushort intRegCount,
        ushort strRegCount,
        int intWords)
    {
        int argCount = insn.D;
        if (argCount <= 0)
        {
            return;
        }

        int intBase = insn.B;
        int strBase = insn.C;
        if (argCount <= BytecodeAbi.MaxInlineUserCallArgs)
        {
            for (int i = 0; i < argCount; i++)
            {
                CallArgTag tag = BytecodeAbi.UnpackUserCallArgTag(insn.Aux, i);
                if (tag is CallArgTag.Int or CallArgTag.ByRef)
                {
                    MarkIntLive(live, intBase + i, intRegCount);
                }
                else if (tag == CallArgTag.Str)
                {
                    MarkStrLive(live, strBase + i, intWords, strRegCount);
                }
            }
        }
        else
        {
            // Spilled tags reside in IntRegisters[intBase + argCount + i].
            for (int i = 0; i < argCount; i++)
            {
                MarkIntLive(live, intBase + i, intRegCount);
                MarkStrLive(live, strBase + i, intWords, strRegCount);
                MarkIntLive(live, intBase + argCount + i, intRegCount);
            }
        }

        if (BytecodeAbi.HasRefWindow(in insn))
        {
            int refBase = BytecodeAbi.GetDynamicCallRefWindowBase(insn.B, argCount);
            for (int i = 0; i < argCount; i++)
            {
                MarkIntLive(live, refBase + i, intRegCount);
            }
        }
    }

    private static void MarkBuiltinCallWindowLive(
        in Instruction insn,
        ulong[] live,
        ushort intRegCount,
        ushort strRegCount,
        int intWords)
    {
        int argCount = insn.D;
        if (argCount <= 0)
        {
            return;
        }

        int intBase = insn.B;
        int strBase = insn.C;
        if (argCount <= BytecodeAbi.MaxInlineBuiltinArgs)
        {
            for (int i = 0; i < argCount; i++)
            {
                CallArgTag tag = BytecodeAbi.UnpackBuiltinArgTag(insn.Aux, i);
                if (tag is CallArgTag.Int or CallArgTag.ByRef)
                {
                    MarkIntLive(live, intBase + i, intRegCount);
                }
                else if (tag == CallArgTag.Str)
                {
                    MarkStrLive(live, strBase + i, intWords, strRegCount);
                }
            }
        }
        else
        {
            // Spilled tags reside in IntRegisters[intBase + argCount + i].
            for (int i = 0; i < argCount; i++)
            {
                MarkIntLive(live, intBase + i, intRegCount);
                MarkStrLive(live, strBase + i, intWords, strRegCount);
                MarkIntLive(live, intBase + argCount + i, intRegCount);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Instruction Compaction & PC / JumpTable / Label / SourceMap Remapping
    // -------------------------------------------------------------------------

    private static bool Compact(
        OptimizerScratch s,
        ref int count,
        int fnStart,
        Dictionary<long, CfgJumpTable>? jumpTables,
        bool hasRestartPc,
        ref int restartRelPc)
    {
        Instruction[] code = s.Code;
        int[] srcFile = s.SrcFile;
        int[] srcLine = s.SrcLine;
        bool[] removed = s.Removed;
        int[] oldToNew = s.OldToNew;

        int oldCount = count;
        int surviving;

        while (true)
        {
            surviving = 0;
            for (int i = 0; i < oldCount; i++)
            {
                oldToNew[i] = surviving;
                if (!removed[i])
                {
                    surviving++;
                }
            }

            oldToNew[oldCount] = surviving;

            if (surviving == 0)
            {
                removed[0] = false;
                code[0] = Instruction.Simple(OpCode.ReturnVoid);
                continue;
            }

            bool restoredAny = false;

            // Keep every surviving PC target (including BeginDebugGuard upper bounds!) strictly inside [0 .. surviving).
            for (int i = 0; i < oldCount; i++)
            {
                if (removed[i])
                {
                    continue;
                }

                Instruction insn = code[i];
                if (OpCodeTraits.HasPcImmediate(insn.Op))
                {
                    int t = insn.Immediate;
                    if (oldToNew[t] >= surviving)
                    {
                        removed[t] = false;
                        restoredAny = true;
                    }
                }
                else if (OpCodeTraits.IsJumpTable(insn.Op) && jumpTables is not null)
                {
                    CfgJumpTable tbl = jumpTables[MakeJumpTableKey(in insn)];
                    int[] targets = tbl.TargetsRelToFn;
                    for (int k = 0; k < targets.Length; k++)
                    {
                        int t = targets[k];
                        if (oldToNew[t] >= surviving)
                        {
                            removed[t] = false;
                            restoredAny = true;
                        }
                    }

                    int defRel = tbl.DefaultRelToFn;
                    if (oldToNew[defRel] >= surviving)
                    {
                        removed[defRel] = false;
                        restoredAny = true;
                    }
                }
            }

            if (!restoredAny)
            {
                break;
            }
        }

        if (surviving == oldCount)
        {
            removed.AsSpan(0, oldCount).Clear();
            return false;
        }

        int dst = 0;
        for (int i = 0; i < oldCount; i++)
        {
            if (removed[i])
            {
                continue;
            }

            Instruction insn = code[i];
            if (OpCodeTraits.HasPcImmediate(insn.Op))
            {
                insn = insn with { Immediate = oldToNew[insn.Immediate] };
            }

            code[dst] = insn;
            srcFile[dst] = srcFile[i];
            srcLine[dst] = srcLine[i];
            dst++;
        }

        if (jumpTables is not null)
        {
            // Remap each owned JumpTable strictly once in deterministic encounter order.
            for (int t = 0; t < s.JumpTableOrder.Count; t++)
            {
                CfgJumpTable tbl = s.JumpTableOrder[t];
                int[] targets = tbl.TargetsRelToFn;
                for (int k = 0; k < targets.Length; k++)
                {
                    int mapped = oldToNew[targets[k]];
                    targets[k] = mapped < surviving ? mapped : surviving - 1;
                }

                int mappedDef = oldToNew[tbl.DefaultRelToFn];
                tbl.DefaultRelToFn = mappedDef < surviving ? mappedDef : surviving - 1;
            }
        }

        if (hasRestartPc)
        {
            int mapped = oldToNew[Math.Clamp(restartRelPc, 0, oldCount)];
            restartRelPc = mapped < surviving ? mapped : surviving - 1;
        }

        for (int i = 0; i < s.DollarLabelKeys.Count; i++)
        {
            int mapped = oldToNew[Math.Clamp(s.DollarLabelRel[i], 0, oldCount)];
            s.DollarLabelRel[i] = mapped < surviving ? mapped : surviving - 1;
        }

        for (int i = 0; i < s.ResolvedLabelKeys.Count; i++)
        {
            int mapped = oldToNew[Math.Clamp(s.ResolvedLabelRel[i], 0, oldCount)];
            s.ResolvedLabelRel[i] = mapped < surviving ? mapped : surviving - 1;
        }

        removed.AsSpan(0, oldCount).Clear();
        count = surviving;
        return true;
    }

    // -------------------------------------------------------------------------
    // Small Inlined Utilities
    // -------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCatchableCall(OpCode op) =>
        op is OpCode.TryCall or OpCode.TryJumpFunc or OpCode.CallDynamic or OpCode.JumpFuncDynamic;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ResolvedVariable? TryGetStaticVar(IReadOnlyList<ResolvedVariable> staticVars, int slotId) =>
        (uint)slotId < (uint)staticVars.Count && staticVars[slotId].SlotId == slotId
            ? staticVars[slotId]
            : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static VariableSlotDescriptor? TryGetLocalDescriptor(IReadOnlyList<VariableSlotDescriptor> locals, int slotId) =>
        (uint)slotId < (uint)locals.Count && locals[slotId].SlotId == slotId
            ? locals[slotId]
            : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte CharaBitForSlot(int slotId, int targetSlot, int masterSlot, int playerSlot, int assiSlot)
    {
        if (slotId == targetSlot && targetSlot >= 0) return TargetCharaBit;
        if (slotId == masterSlot && masterSlot >= 0) return MasterCharaBit;
        if (slotId == playerSlot && playerSlot >= 0) return PlayerCharaBit;
        if (slotId == assiSlot && assiSlot >= 0) return AssiCharaBit;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ImplicitCharaKind ImplicitCharaForBit(byte cBit) =>
        cBit switch
        {
            TargetCharaBit => ImplicitCharaKind.Target,
            MasterCharaBit => ImplicitCharaKind.Master,
            PlayerCharaBit => ImplicitCharaKind.Player,
            AssiCharaBit => ImplicitCharaKind.Assi,
            _ => ImplicitCharaKind.Reg,
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte CharaBitForImplicitKind(ImplicitCharaKind kind) =>
        kind switch
        {
            ImplicitCharaKind.Target => TargetCharaBit,
            ImplicitCharaKind.Master => MasterCharaBit,
            ImplicitCharaKind.Player => PlayerCharaBit,
            ImplicitCharaKind.Assi => AssiCharaBit,
            _ => 0,
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ResolveCharaBit(
        ushort aux,
        ushort charaReg,
        RegValueTag[] regTag,
        byte[] regCharaBit,
        ushort intRegCount)
    {
        ImplicitCharaKind implicitKind = BytecodeAbi.UnpackImplicitChara(aux);
        return implicitKind != ImplicitCharaKind.Reg
            ? CharaBitForImplicitKind(implicitKind)
            : TryGetCharaBit(regTag, regCharaBit, charaReg, intRegCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearRegTag(RegValueTag[] regTag, ushort reg, ushort intRegCount)
    {
        if (reg < intRegCount)
        {
            regTag[reg] = RegValueTag.Unknown;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetConst(RegValueTag[] regTag, long[] regConst, ushort reg, ushort intRegCount, out long value)
    {
        if (reg < intRegCount && regTag[reg] == RegValueTag.ConstInt)
        {
            value = regConst[reg];
            return true;
        }

        value = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte TryGetCharaBit(RegValueTag[] regTag, byte[] regCharaBit, ushort reg, ushort intRegCount) =>
        reg < intRegCount && regTag[reg] == RegValueTag.CharaVarZero ? regCharaBit[reg] : (byte)0;

    private static void InvalidateCharaRegTags(RegValueTag[] regTag, byte[] regCharaBit, ushort intRegCount, byte bit)
    {
        for (int r = 0; r < intRegCount; r++)
        {
            if (regTag[r] == RegValueTag.CharaVarZero && regCharaBit[r] == bit)
            {
                regTag[r] = RegValueTag.Unknown;
            }
        }
    }

    private static void InvalidateAllCharaRegTags(RegValueTag[] regTag, ushort intRegCount)
    {
        for (int r = 0; r < intRegCount; r++)
        {
            if (regTag[r] == RegValueTag.CharaVarZero)
            {
                regTag[r] = RegValueTag.Unknown;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnionBlockLiveIn(ulong[] dest, ulong[] liveIn, int blockIdx, int totalWords)
    {
        int offset = blockIdx * totalWords;
        for (int w = 0; w < totalWords; w++)
        {
            dest[w] |= liveIn[offset + w];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkIntLive(ulong[] live, int reg, ushort intRegCount)
    {
        if ((uint)reg < (uint)intRegCount)
        {
            live[reg >> 6] |= 1UL << (reg & 63);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void KillInt(ulong[] live, int reg, ushort intRegCount)
    {
        if ((uint)reg < (uint)intRegCount)
        {
            live[reg >> 6] &= ~(1UL << (reg & 63));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIntLive(ulong[] live, int reg, ushort intRegCount) =>
        (uint)reg < (uint)intRegCount && (live[reg >> 6] & (1UL << (reg & 63))) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkStrLive(ulong[] live, int reg, int intWords, ushort strRegCount)
    {
        if ((uint)reg < (uint)strRegCount)
        {
            live[intWords + (reg >> 6)] |= 1UL << (reg & 63);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void KillStr(ulong[] live, int reg, int intWords, ushort strRegCount)
    {
        if ((uint)reg < (uint)strRegCount)
        {
            live[intWords + (reg >> 6)] &= ~(1UL << (reg & 63));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStrLive(ulong[] live, int reg, int intWords, ushort strRegCount) =>
        (uint)reg < (uint)strRegCount && (live[intWords + (reg >> 6)] & (1UL << (reg & 63))) != 0;

    private static void MarkAllRegsLive(ulong[] live, ushort intRegCount, ushort strRegCount, int intWords)
    {
        for (int r = 0; r < intRegCount; r++)
        {
            live[r >> 6] |= 1UL << (r & 63);
        }

        for (int r = 0; r < strRegCount; r++)
        {
            live[intWords + (r >> 6)] |= 1UL << (r & 63);
        }
    }

    private static int FindLowestDeadIntReg(ulong[] live, ushort intRegCount)
    {
        int fullWords = intRegCount >> 6;
        for (int w = 0; w < fullWords; w++)
        {
            ulong inverted = ~live[w];
            if (inverted != 0)
            {
                return (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(inverted);
            }
        }

        int rem = intRegCount & 63;
        if (rem > 0)
        {
            ulong mask = (1UL << rem) - 1UL;
            ulong inverted = (~live[fullWords]) & mask;
            if (inverted != 0)
            {
                return (fullWords << 6) + System.Numerics.BitOperations.TrailingZeroCount(inverted);
            }
        }

        return -1;
    }
}
