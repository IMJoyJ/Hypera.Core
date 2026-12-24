using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Diagnostics;

namespace Hypera.Compiler;

/// <summary>
/// Module-wide constant pool and flat instruction stream builder shared across all compiled functions.
/// </summary>
internal sealed class ModuleEmitBuilder
{
    private readonly List<Instruction> _instructions = new(1024);
    private readonly List<long> _intConstants = [];
    private readonly Dictionary<long, int> _intPool = [];
    private readonly List<string> _stringConstants = [];
    private readonly Dictionary<string, int> _strPool = new(StringComparer.Ordinal);
    private readonly List<DenseIntJumpTable> _denseJumpTables = [];
    private readonly List<SparseIntJumpTable> _sparseJumpTables = [];
    private readonly List<StringJumpTable> _stringJumpTables = [];
    private readonly SourceMapBuilder _sourceMap = new();
    private readonly List<SourceMapRun> _pendingFunctionRuns = [];

    private int _adceElidedBoundsCheckSites;
    private int _adceElidedBoundsCheckFunctions;
    private DiagnosticBag? _adceDiagnostics;
    private bool _adceSummaryReported;

    public ModuleEmitBuilder(SymbolTable symbols)
    {
        Symbols = symbols;

        int targetSlot = -1;
        int masterSlot = -1;
        int playerSlot = -1;
        int assiSlot = -1;
        int noCharaSlot = -1;

        IReadOnlyList<ResolvedVariable> statics = symbols.StaticVariables;
        for (int i = 0; i < statics.Count; i++)
        {
            ResolvedVariable rv = statics[i];
            if (rv.Scope != VariableScopeKind.BuiltinStatic || rv.OwnerFunctionName is not null || rv.IsCalc || rv.IsByRef)
            {
                continue;
            }

            if (!rv.IsCharaData
                && rv.ValueKind == VariableValueKind.Int
                && rv.ArrayRank <= 1
                && (rv.ArrayRank == 0 || (!rv.Dimensions.IsDefault && rv.Dimensions.Length >= 1 && rv.Dimensions[0] >= 1)))
            {
                if (rv.Name.Equals("TARGET", StringComparison.Ordinal))
                {
                    targetSlot = rv.SlotId;
                }
                else if (rv.Name.Equals("MASTER", StringComparison.Ordinal))
                {
                    masterSlot = rv.SlotId;
                }
                else if (rv.Name.Equals("PLAYER", StringComparison.Ordinal))
                {
                    playerSlot = rv.SlotId;
                }
                else if (rv.Name.Equals("ASSI", StringComparison.Ordinal))
                {
                    assiSlot = rv.SlotId;
                }
            }
            else if (rv.IsCharaData
                && rv.ValueKind == VariableValueKind.Int
                && rv.ArrayRank == 0
                && rv.Name.Equals("NO", StringComparison.Ordinal))
            {
                noCharaSlot = rv.SlotId;
            }
        }

        TargetSlotId = targetSlot;
        MasterSlotId = masterSlot;
        PlayerSlotId = playerSlot;
        AssiSlotId = assiSlot;
        NoCharaSlotId = noCharaSlot;
    }

    public SymbolTable Symbols { get; }
    public SourceMapBuilder SourceMap => _sourceMap;
    private readonly HashSet<int> _usedExtensions = [];

    /// <summary>Import indexes of the extension instructions that the emitted code uses.</summary>
    public IReadOnlySet<int> UsedExtensions => _usedExtensions;

    public void UseExtension(int importIndex) => _usedExtensions.Add(importIndex);

    public int CurrentPc => _instructions.Count;

    public int TargetSlotId { get; }
    public int MasterSlotId { get; }
    public int PlayerSlotId { get; }
    public int AssiSlotId { get; }
    public int NoCharaSlotId { get; }

    internal List<Instruction> InstructionsBuffer => _instructions;
    internal List<long> IntConstantsBuffer => _intConstants;
    internal List<DenseIntJumpTable> DenseJumpTablesBuffer => _denseJumpTables;
    internal List<SparseIntJumpTable> SparseJumpTablesBuffer => _sparseJumpTables;
    internal List<StringJumpTable> StringJumpTablesBuffer => _stringJumpTables;
    internal int StringConstantCount => _stringConstants.Count;
    internal IReadOnlyList<SourceMapRun> PendingSourceMapRuns => _pendingFunctionRuns;
    internal BytecodeCfgOptimizer.OptimizerScratch CfgScratch { get; } = new();

    public int InternInt(long value)
    {
        if (!_intPool.TryGetValue(value, out int index))
        {
            index = _intConstants.Count;
            _intConstants.Add(value);
            _intPool[value] = index;
        }

        return index;
    }

    public int InternString(string value)
    {
        value ??= string.Empty;
        if (!_strPool.TryGetValue(value, out int index))
        {
            index = _stringConstants.Count;
            _stringConstants.Add(value);
            _strPool[value] = index;
        }

        return index;
    }

    public void MarkSourceLocation(int fileId, int lineNo)
    {
        if (fileId < 0 || lineNo <= 0)
        {
            return;
        }

        int pcOffset = _instructions.Count;
        if (_pendingFunctionRuns.Count > 0)
        {
            SourceMapRun last = _pendingFunctionRuns[^1];
            if (last.FileId == fileId && last.LineNo == lineNo && pcOffset >= last.StartPc)
            {
                return;
            }

            if (last.StartPc == pcOffset)
            {
                _pendingFunctionRuns[^1] = new SourceMapRun(pcOffset, fileId, lineNo);
                return;
            }
        }

        _pendingFunctionRuns.Add(new SourceMapRun(pcOffset, fileId, lineNo));
    }

    public void FlushPendingSourceMapRuns()
    {
        for (int i = 0; i < _pendingFunctionRuns.Count; i++)
        {
            SourceMapRun run = _pendingFunctionRuns[i];
            if (run.StartPc <= _instructions.Count)
            {
                _sourceMap.AddMapping(run.StartPc, run.FileId, run.LineNo);
            }
        }

        _pendingFunctionRuns.Clear();
    }

    public void CommitFunctionSourceMap(int fnStart, ReadOnlySpan<int> srcFiles, ReadOnlySpan<int> srcLines, int count)
    {
        _pendingFunctionRuns.Clear();
        for (int i = 0; i < count; i++)
        {
            int fileId = srcFiles[i];
            int lineNo = srcLines[i];
            if (fileId >= 0 && lineNo > 0)
            {
                _sourceMap.AddMapping(fnStart + i, fileId, lineNo);
            }
        }
    }

    public int Emit(Instruction instruction)
    {
        int pc = _instructions.Count;
        _instructions.Add(instruction);
        return pc;
    }

    public void PatchImmediate(int instructionIndex, int newImmediate)
    {
        Instruction old = _instructions[instructionIndex];
        _instructions[instructionIndex] = old with { Immediate = newImmediate };
    }

    public void SetInstruction(int instructionIndex, Instruction newInstruction)
    {
        _instructions[instructionIndex] = newInstruction;
    }

    public void TruncateInstructions(int pc)
    {
        if (pc >= 0 && pc < _instructions.Count)
        {
            _instructions.RemoveRange(pc, _instructions.Count - pc);
        }

        while (_pendingFunctionRuns.Count > 0 && _pendingFunctionRuns[^1].StartPc > pc)
        {
            _pendingFunctionRuns.RemoveAt(_pendingFunctionRuns.Count - 1);
        }
    }

    public void ReplaceFunctionInstructions(int fnStart, ReadOnlySpan<Instruction> newInstructions)
    {
        int oldCount = _instructions.Count - fnStart;
        int newCount = newInstructions.Length;
        int copyCount = Math.Min(oldCount, newCount);
        for (int i = 0; i < copyCount; i++)
        {
            _instructions[fnStart + i] = newInstructions[i];
        }

        if (newCount < oldCount)
        {
            _instructions.RemoveRange(fnStart + newCount, oldCount - newCount);
        }
        else if (newCount > oldCount)
        {
            for (int i = oldCount; i < newCount; i++)
            {
                _instructions.Add(newInstructions[i]);
            }
        }
    }

    public int AddDenseIntJumpTable(DenseIntJumpTable table)
    {
        int index = _denseJumpTables.Count;
        _denseJumpTables.Add(table);
        return index;
    }

    public void ReplaceDenseIntJumpTable(int index, DenseIntJumpTable table)
    {
        _denseJumpTables[index] = table;
    }

    public int AddSparseIntJumpTable(SparseIntJumpTable table)
    {
        int index = _sparseJumpTables.Count;
        _sparseJumpTables.Add(table);
        return index;
    }

    public void ReplaceSparseIntJumpTable(int index, SparseIntJumpTable table)
    {
        _sparseJumpTables[index] = table;
    }

    public int AddStringJumpTable(StringJumpTable table)
    {
        int index = _stringJumpTables.Count;
        _stringJumpTables.Add(table);
        return index;
    }

    public void ReplaceStringJumpTable(int index, StringJumpTable table)
    {
        _stringJumpTables[index] = table;
    }

    public void RecordAdceElidedBoundsChecks(int siteCount, DiagnosticBag diagnostics)
    {
        if (siteCount <= 0)
        {
            return;
        }

        _adceElidedBoundsCheckSites += siteCount;
        _adceElidedBoundsCheckFunctions++;
        _adceDiagnostics ??= diagnostics;
    }

    public void FlushDeferredDiagnostics()
    {
        if (_adceSummaryReported || _adceElidedBoundsCheckSites <= 0 || _adceDiagnostics is null)
        {
            return;
        }

        _adceSummaryReported = true;
        _adceDiagnostics.ReportInfo(
            "ERA1901",
            $"Aggressive dead-code elimination (AdceElideBoundsChecks) elided {_adceElidedBoundsCheckSites} potential bounds check(s) across {_adceElidedBoundsCheckFunctions} function(s).",
            default,
            filePath: null,
            rawLineText: null,
            arguments:
            [
                _adceElidedBoundsCheckSites.ToString(CultureInfo.InvariantCulture),
                _adceElidedBoundsCheckFunctions.ToString(CultureInfo.InvariantCulture),
            ],
            messageKey: "diag.opt.ERA1901");
    }

    public Instruction GetInstruction(int index) => _instructions[index];

    public ImmutableArray<Instruction> ToInstructionArray()
    {
        FlushPendingSourceMapRuns();
        FlushDeferredDiagnostics();
        return [.. _instructions];
    }

    public ImmutableArray<long> ToIntConstantArray() => [.. _intConstants];
    public ImmutableArray<string> ToStringConstantArray() => [.. _stringConstants];
    public ImmutableArray<DenseIntJumpTable> ToDenseIntJumpTableArray() => [.. _denseJumpTables];
    public ImmutableArray<SparseIntJumpTable> ToSparseIntJumpTableArray() => [.. _sparseJumpTables];
    public ImmutableArray<StringJumpTable> ToStringJumpTableArray() => [.. _stringJumpTables];
}
