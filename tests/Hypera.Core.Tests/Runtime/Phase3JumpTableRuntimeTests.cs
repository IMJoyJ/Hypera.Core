using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class Phase3JumpTableRuntimeTests
{
    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 40 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    private static long RunIntSwitch(BytecodeModule module, int functionIndex, long subject)
    {
        using var engine = new EmueraEngine(module, new MemoryTestVfs(), RuntimeOptions.Default);
        engine.PushEntryFrame(module.Functions[functionIndex]);
        engine.InternalCallStack[^1].IntRegisters[0] = subject;
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        return engine.FastVariables!.Result;
    }

    private static long RunStrSwitch(BytecodeModule module, int functionIndex, string? subject)
    {
        using var engine = new EmueraEngine(module, new MemoryTestVfs(), RuntimeOptions.Default);
        engine.PushEntryFrame(module.Functions[functionIndex]);
        engine.InternalCallStack[^1].StrRegisters[0] = subject!;
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        return engine.FastVariables!.Result;
    }

    [Fact]
    public void OpCodeValues_JumpTableAndJumpTableStr_MatchFrozenPhase3Contract()
    {
        Assert.Equal((ushort)0x0086, (ushort)OpCode.JumpTableStr);
        Assert.Equal((ushort)0x0093, (ushort)OpCode.JumpTable);
    }

    [Fact]
    public void DenseIntJumpTable_HitsBoundsMissesInt64ExtremesAndNegativeRelPc()
    {
        // Function 0: MinKey = -5, range [-5..5] (11 entries), includes backward negative relPc and fall-through relPc = 1
        // PC 0: Jump -> PC 2 (so PC 1 is a backward target reached via relPc = -1)
        // PC 1: ReturnInt -50 (aux=1) [target for key == -5]
        // PC 2: JumpTable r0, table=0 (aux=0)
        // PC 3: ReturnInt 999 (aux=1) [default / fall-through relPc = 1]
        // PC 4: ReturnInt 0 (aux=1)   [target for key == 0, relPc = +2]
        // PC 5: ReturnInt 50 (aux=1)  [target for key == 5, relPc = +3]
        var denseSigned = new DenseIntJumpTable(
            minKey: -5L,
            defaultRelPc: 1,
            relTargets: [-1, 1, 1, 1, 1, 2, 1, 1, 1, 1, 3]);

        // Function 1 (entry PC 6): MinKey = long.MinValue, 3 entries
        // PC 6: JumpTable r0, table=1 (aux=0)
        // PC 7: ReturnInt -1 (default, rel=1)
        // PC 8: ReturnInt 100 (MinValue, rel=2)
        // PC 9: ReturnInt 101 (MinValue+1, rel=3)
        // PC 10: ReturnInt 102 (MinValue+2, rel=4)
        var denseMin = new DenseIntJumpTable(
            minKey: long.MinValue,
            defaultRelPc: 1,
            relTargets: [2, 3, 4]);

        // Function 2 (entry PC 11): MinKey = long.MaxValue - 2, 3 entries
        var denseMax = new DenseIntJumpTable(
            minKey: long.MaxValue - 2,
            defaultRelPc: 1,
            relTargets: [2, 3, 4]);

        // Function 3 (entry PC 16): MinKey = long.MaxValue, 1 entry (tests long.MinValue miss without 64-bit wrap)
        var denseSingleMax = new DenseIntJumpTable(
            minKey: long.MaxValue,
            defaultRelPc: 1,
            relTargets: [2]);

        ImmutableArray<Instruction> insns =
        [
            // F0 (0..5)
            Instruction.Simple(OpCode.Jump, immediate: 2),
            Instruction.Simple(OpCode.ReturnInt, immediate: -50, aux: 1),
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 0, aux: 0),
            Instruction.Simple(OpCode.ReturnInt, immediate: 999, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 0, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 50, aux: 1),

            // F1 (6..10)
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 1, aux: 0),
            Instruction.Simple(OpCode.ReturnInt, immediate: -1, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 100, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 101, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 102, aux: 1),

            // F2 (11..15)
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 2, aux: 0),
            Instruction.Simple(OpCode.ReturnInt, immediate: -1, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 200, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 201, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 202, aux: 1),

            // F3 (16..18)
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 3, aux: 0),
            Instruction.Simple(OpCode.ReturnInt, immediate: -1, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 300, aux: 1),
        ];

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 4, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            Instructions = insns,
            DenseIntJumpTables = [denseSigned, denseMin, denseMax, denseSingleMax],
            Functions =
            [
                new(0, "F_SIGNED", 0, 6, 2, 1, false, null, EventDirectiveFlags.None, [], []),
                new(1, "F_MIN", 6, 5, 2, 1, false, null, EventDirectiveFlags.None, [], []),
                new(2, "F_MAX", 11, 5, 2, 1, false, null, EventDirectiveFlags.None, [], []),
                new(3, "F_SINGLE_MAX", 16, 3, 2, 1, false, null, EventDirectiveFlags.None, [], []),
            ],
        };

        // Signed range [-5..5]
        Assert.Equal(-50L, RunIntSwitch(module, 0, -5L));
        Assert.Equal(0L, RunIntSwitch(module, 0, 0L));
        Assert.Equal(50L, RunIntSwitch(module, 0, 5L));
        Assert.Equal(999L, RunIntSwitch(module, 0, -4L));
        Assert.Equal(999L, RunIntSwitch(module, 0, -6L));
        Assert.Equal(999L, RunIntSwitch(module, 0, 6L));
        Assert.Equal(999L, RunIntSwitch(module, 0, long.MinValue));
        Assert.Equal(999L, RunIntSwitch(module, 0, long.MaxValue));

        // long.MinValue cluster
        Assert.Equal(100L, RunIntSwitch(module, 1, long.MinValue));
        Assert.Equal(101L, RunIntSwitch(module, 1, long.MinValue + 1));
        Assert.Equal(102L, RunIntSwitch(module, 1, long.MinValue + 2));
        Assert.Equal(-1L, RunIntSwitch(module, 1, long.MinValue + 3));
        Assert.Equal(-1L, RunIntSwitch(module, 1, 0L));
        Assert.Equal(-1L, RunIntSwitch(module, 1, long.MaxValue));

        // long.MaxValue - 2 cluster
        Assert.Equal(200L, RunIntSwitch(module, 2, long.MaxValue - 2));
        Assert.Equal(201L, RunIntSwitch(module, 2, long.MaxValue - 1));
        Assert.Equal(202L, RunIntSwitch(module, 2, long.MaxValue));
        Assert.Equal(-1L, RunIntSwitch(module, 2, long.MaxValue - 3));
        Assert.Equal(-1L, RunIntSwitch(module, 2, 0L));
        Assert.Equal(-1L, RunIntSwitch(module, 2, long.MinValue));

        // Single long.MaxValue entry
        Assert.Equal(300L, RunIntSwitch(module, 3, long.MaxValue));
        Assert.Equal(-1L, RunIntSwitch(module, 3, long.MaxValue - 1));
        Assert.Equal(-1L, RunIntSwitch(module, 3, long.MinValue));
    }

    [Fact]
    public void DenseIntJumpTable_SupportsTargetPcBeyondUInt16Max()
    {
        const int nopPadding = 70_000;
        var builder = ImmutableArray.CreateBuilder<Instruction>(nopPadding + 4);
        builder.Add(Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 0, aux: 0)); // PC 0
        for (int i = 0; i < nopPadding; i++)
        {
            builder.Add(Instruction.Simple(OpCode.Nop));
        }

        int hit0Pc = builder.Count;     // 70_001 (> 65_535)
        builder.Add(Instruction.Simple(OpCode.ReturnInt, immediate: 1111, aux: 1));
        int hit1Pc = builder.Count;     // 70_002 (> 65_535)
        builder.Add(Instruction.Simple(OpCode.ReturnInt, immediate: 2222, aux: 1));
        int defaultPc = builder.Count;  // 70_003 (> 65_535)
        builder.Add(Instruction.Simple(OpCode.ReturnInt, immediate: -999, aux: 1));

        ImmutableArray<Instruction> insns = builder.MoveToImmutable();
        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 1, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            Instructions = insns,
            DenseIntJumpTables = [new DenseIntJumpTable(minKey: 10L, defaultRelPc: defaultPc, relTargets: [hit0Pc, hit1Pc])],
            Functions = [new(0, "BIG_SWITCH", 0, insns.Length, 2, 1, false, null, EventDirectiveFlags.None, [], [])],
        };

        Assert.Equal(1111L, RunIntSwitch(module, 0, 10L));
        Assert.Equal(2222L, RunIntSwitch(module, 0, 11L));
        Assert.Equal(-999L, RunIntSwitch(module, 0, 12L));
        Assert.Equal(-999L, RunIntSwitch(module, 0, 9L));
    }

    [Fact]
    public void SparseIntJumpTable_HitsFirstMidLastMissesAndInt64Extremes()
    {
        ImmutableArray<long> keys =
        [
            long.MinValue,
            -1_000_000_000_000L,
            -1L,
            0L,
            42L,
            44_949L,
            9_000_000_000_000L,
            long.MaxValue,
        ];

        // PC 0: Jump -> PC 2 (PC 1 is backward target for keys[0] = long.MinValue, relPc = -1)
        // PC 1: ReturnInt 10
        // PC 2: JumpTable r0, table=0, aux=1 (Sparse)
        // PC 3: ReturnInt -77 (default, rel=1)
        // PC 4..10: ReturnInt 20..80 (rel=2..8)
        var sparse = new SparseIntJumpTable(
            defaultRelPc: 1,
            keys: keys,
            relTargets: [-1, 2, 3, 4, 5, 6, 7, 8]);

        // Empty sparse table always takes DefaultRelPc
        var emptySparse = new SparseIntJumpTable(defaultRelPc: 1, keys: [], relTargets: []);

        ImmutableArray<Instruction> insns =
        [
            Instruction.Simple(OpCode.Jump, immediate: 2),
            Instruction.Simple(OpCode.ReturnInt, immediate: 10, aux: 1),
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 0, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: -77, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 20, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 30, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 40, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 50, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 60, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 70, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: 80, aux: 1),

            // Function 1 (entry PC 11): empty sparse table
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 1, aux: 1),
            Instruction.Simple(OpCode.ReturnInt, immediate: -55, aux: 1),
        ];

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 2, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            Instructions = insns,
            SparseIntJumpTables = [sparse, emptySparse],
            Functions =
            [
                new(0, "SPARSE", 0, 11, 2, 1, false, null, EventDirectiveFlags.None, [], []),
                new(1, "SPARSE_EMPTY", 11, 2, 2, 1, false, null, EventDirectiveFlags.None, [], []),
            ],
        };

        for (int i = 0; i < keys.Length; i++)
        {
            Assert.Equal((i + 1) * 10L, RunIntSwitch(module, 0, keys[i]));
        }

        foreach (long miss in new[]
                 {
                     long.MinValue + 1,
                     -1_000_000_000_001L,
                     -999_999_999_999L,
                     -2L,
                     1L,
                     41L,
                     43L,
                     44_948L,
                     44_950L,
                     8_999_999_999_999L,
                     long.MaxValue - 1,
                 })
        {
            Assert.Equal(-77L, RunIntSwitch(module, 0, miss));
        }

        Assert.Equal(-55L, RunIntSwitch(module, 1, 0L));
    }

    [Fact]
    public void JumpTableStr_HitsMissesEmptyNullOrdinalCaseAndCjk()
    {
        ImmutableArray<string> strConsts =
        [
            string.Empty,
            "abc",
            "ABC",
            "日本語",
            "简体中文",
            "alpha_1",
            "beta_2",
            "gamma_3",
        ];

        // Function 0: includes "" empty key (with backward relPc = -1)
        var tableWithEmpty = new StringJumpTable(
            defaultRelPc: 1,
            stringConstantIndices: [0, 1, 2, 3, 4, 5, 6, 7],
            relTargets: [-1, 2, 3, 4, 5, 6, 7, 8]);

        // Function 1: does NOT include "" empty key (verifies null/"" cleanly miss to DefaultRelPc)
        var tableWithoutEmpty = new StringJumpTable(
            defaultRelPc: 1,
            stringConstantIndices: [1, 2, 3, 4, 5, 6],
            relTargets: [2, 2, 2, 2, 2, 2]);

        ImmutableArray<Instruction> insns =
        [
            // F0 (0..10)
            Instruction.Simple(OpCode.Jump, immediate: 2),
            Instruction.Simple(OpCode.ReturnInt, immediate: 100, aux: 1), // ""
            Instruction.Reg1(OpCode.JumpTableStr, a: 0, immediate: 0, aux: 0),
            Instruction.Simple(OpCode.ReturnInt, immediate: -1, aux: 1),  // default (rel=1)
            Instruction.Simple(OpCode.ReturnInt, immediate: 101, aux: 1), // "abc"
            Instruction.Simple(OpCode.ReturnInt, immediate: 102, aux: 1), // "ABC"
            Instruction.Simple(OpCode.ReturnInt, immediate: 103, aux: 1), // "日本語"
            Instruction.Simple(OpCode.ReturnInt, immediate: 104, aux: 1), // "简体中文"
            Instruction.Simple(OpCode.ReturnInt, immediate: 105, aux: 1), // "alpha_1"
            Instruction.Simple(OpCode.ReturnInt, immediate: 106, aux: 1), // "beta_2"
            Instruction.Simple(OpCode.ReturnInt, immediate: 107, aux: 1), // "gamma_3"

            // F1 (11..13)
            Instruction.Reg1(OpCode.JumpTableStr, a: 0, immediate: 1, aux: 0),
            Instruction.Simple(OpCode.ReturnInt, immediate: -2, aux: 1),  // default
            Instruction.Simple(OpCode.ReturnInt, immediate: 200, aux: 1), // any hit
        ];

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 2, 0, (uint)strConsts.Length, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            Instructions = insns,
            StringConstants = strConsts,
            StringJumpTables = [tableWithEmpty, tableWithoutEmpty],
            Functions =
            [
                new(0, "STR_SW_WITH_EMPTY", 0, 11, 2, 2, false, null, EventDirectiveFlags.None, [], []),
                new(1, "STR_SW_NO_EMPTY", 11, 3, 2, 2, false, null, EventDirectiveFlags.None, [], []),
            ],
        };

        for (int i = 0; i < strConsts.Length; i++)
        {
            Assert.Equal(100L + i, RunStrSwitch(module, 0, strConsts[i]));
        }

        // null string register is coerced to ""
        Assert.Equal(100L, RunStrSwitch(module, 0, null));

        // Strict Ordinal mismatch checks
        Assert.Equal(-1L, RunStrSwitch(module, 0, "Abc"));
        Assert.Equal(-1L, RunStrSwitch(module, 0, "aBC"));
        Assert.Equal(-1L, RunStrSwitch(module, 0, " "));
        Assert.Equal(-1L, RunStrSwitch(module, 0, "日本語!"));
        Assert.Equal(-1L, RunStrSwitch(module, 0, "missing"));

        // Table without empty key misses cleanly for both "" and null
        Assert.Equal(-2L, RunStrSwitch(module, 1, string.Empty));
        Assert.Equal(-2L, RunStrSwitch(module, 1, null));
        Assert.Equal(200L, RunStrSwitch(module, 1, "abc"));
    }

    [Fact]
    public async Task JumpTableStr_SharedModuleConcurrentAccessAcross8Threads_IsThreadSafeAndDeterministic()
    {
        const int keyCount = 64;
        var strBuilder = ImmutableArray.CreateBuilder<string>(keyCount);
        var idxBuilder = ImmutableArray.CreateBuilder<int>(keyCount);
        var relBuilder = ImmutableArray.CreateBuilder<int>(keyCount);
        var insnBuilder = ImmutableArray.CreateBuilder<Instruction>(keyCount + 2);

        insnBuilder.Add(Instruction.Reg1(OpCode.JumpTableStr, a: 0, immediate: 0, aux: 0)); // PC 0
        insnBuilder.Add(Instruction.Simple(OpCode.ReturnInt, immediate: -1, aux: 1));      // PC 1 (default)

        for (int i = 0; i < keyCount; i++)
        {
            string key = i switch
            {
                0 => string.Empty,
                1 => "CaseKey",
                2 => "casekey",
                3 => "テスト項目_3",
                4 => "测试条目_4",
                _ => $"key_{i:D3}",
            };
            strBuilder.Add(key);
            idxBuilder.Add(i);
            relBuilder.Add(i + 2);
            insnBuilder.Add(Instruction.Simple(OpCode.ReturnInt, immediate: i, aux: 1));
        }

        ImmutableArray<string> strConsts = strBuilder.MoveToImmutable();
        ImmutableArray<Instruction> insns = insnBuilder.MoveToImmutable();
        var sharedModule = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 1, 0, (uint)strConsts.Length, 0),
            ModuleFlags = BytecodeModuleFlags.HasJumpTablesSection,
            Instructions = insns,
            StringConstants = strConsts,
            StringJumpTables = [new StringJumpTable(defaultRelPc: 1, idxBuilder.MoveToImmutable(), relBuilder.MoveToImmutable())],
            Functions = [new(0, "CONCURRENT_SW", 0, insns.Length, 2, 2, false, null, EventDirectiveFlags.None, [], [])],
        };

        const int threadCount = 8;
        using var startBarrier = new Barrier(threadCount);
        var tasks = new Task[threadCount];

        for (int t = 0; t < threadCount; t++)
        {
            int workerId = t;
            tasks[t] = Task.Run(() =>
            {
                using var engine = new EmueraEngine(sharedModule, new MemoryTestVfs(), RuntimeOptions.Default);
                FunctionDescriptor fn = sharedModule.Functions[0];
                startBarrier.SignalAndWait();

                for (int round = 0; round < 3; round++)
                {
                    for (int k = 0; k < keyCount; k++)
                    {
                        int probe = (k + (workerId * 7) + (round * 13)) % keyCount;
                        engine.PushEntryFrame(fn);
                        engine.InternalCallStack[^1].StrRegisters[0] = probe == 0 && (workerId & 1) == 1
                            ? null!
                            : strConsts[probe];
                        StepUntilNotRunning(engine);
                        Assert.Equal(EngineStepStatus.Completed, engine.Status);
                        Assert.Equal((long)probe, engine.FastVariables!.Result);
                    }

                    engine.PushEntryFrame(fn);
                    engine.InternalCallStack[^1].StrRegisters[0] = $"unknown_{workerId}_{round}";
                    StepUntilNotRunning(engine);
                    Assert.Equal(EngineStepStatus.Completed, engine.Status);
                    Assert.Equal(-1L, engine.FastVariables!.Result);
                }
            });
        }

        await Task.WhenAll(tasks);
    }

    [Fact]
    public void JumpTable_InvalidModeOrOutOfRangeIndex_FaultsCleanly()
    {
        ImmutableArray<Instruction> insns =
        [
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 0, aux: 2),    // F0: invalid mode
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 99, aux: 0),   // F1: dense OOB
            Instruction.Reg1(OpCode.JumpTable, a: 0, immediate: 99, aux: 1),   // F2: sparse OOB
            Instruction.Reg1(OpCode.JumpTableStr, a: 0, immediate: 99, aux: 0),// F3: string OOB
        ];

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 4, 0, 0, 0),
            Instructions = insns,
            Functions =
            [
                new(0, "BAD_MODE", 0, 1, 1, 1, false, null, EventDirectiveFlags.None, [], []),
                new(1, "BAD_DENSE", 1, 1, 1, 1, false, null, EventDirectiveFlags.None, [], []),
                new(2, "BAD_SPARSE", 2, 1, 1, 1, false, null, EventDirectiveFlags.None, [], []),
                new(3, "BAD_STR", 3, 1, 1, 1, false, null, EventDirectiveFlags.None, [], []),
            ],
        };

        void AssertFault<TException>(int fnIndex) where TException : Exception
        {
            using var engine = new EmueraEngine(module, new MemoryTestVfs(), RuntimeOptions.Default);
            engine.PushEntryFrame(module.Functions[fnIndex]);
            Assert.Equal(EngineStepStatus.Faulted, engine.Step(100));
            Assert.IsType<TException>(engine.FaultException);
        }

        AssertFault<InvalidOperationException>(0);
        AssertFault<IndexOutOfRangeException>(1);
        AssertFault<IndexOutOfRangeException>(2);
        AssertFault<IndexOutOfRangeException>(3);
    }
}
