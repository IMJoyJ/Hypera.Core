using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class Phase2SuperinstructionRuntimeTests
{
    private static void StepUntilNotRunning(EmueraEngine engine)
    {
        for (int i = 0; i < 40 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            engine.Step(500_000);
        }
    }

    private static Instruction MakeStatic1DImm(OpCode op, ushort regA, int idx0, int slotId, VariableSlotOrigin origin = VariableSlotOrigin.ModuleStatic)
    {
        BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
        return Instruction.Reg4(op, a: regA, b: 0, c: lo, d: hi, immediate: slotId, aux: (ushort)origin);
    }

    private static Instruction MakeAddStore1DImm(
        ushort dstReg,
        short delta,
        int idx0,
        int slotId,
        VariableSlotOrigin origin,
        bool isPrefix,
        bool discardDst)
    {
        BytecodeAbi.PackInt32ToRegs(idx0, out ushort lo, out ushort hi);
        ushort aux = BytecodeAbi.PackAddStoreAux(origin, isPrefix, discardDst);
        return Instruction.Reg4(
            OpCode.AddStoreStaticInt1DImm,
            a: dstReg,
            b: unchecked((ushort)delta),
            c: lo,
            d: hi,
            immediate: slotId,
            aux: aux);
    }

    private static Instruction MakeJumpIfCmpImm(CmpPredicate pred, ushort lhsReg, int imm, int targetPc)
    {
        BytecodeAbi.PackInt32ToRegs(imm, out ushort lo, out ushort hi);
        return Instruction.Reg3(OpCode.JumpIfCmpImm, a: lhsReg, b: lo, c: hi, immediate: targetPc, aux: (ushort)pred);
    }

    [Fact]
    public void BytecodeAbi_OpcodeValuesAndPackHelpers_MatchFrozenContract()
    {
        string[] opcodeNames = Enum.GetNames<OpCode>();
        Assert.DoesNotContain("UnsignedShiftRight", opcodeNames);
        Assert.DoesNotContain("LogicalOr", opcodeNames);
        Assert.DoesNotContain("SelectInt", opcodeNames);
        Assert.DoesNotContain("SelectStr", opcodeNames);
        Assert.DoesNotContain("DataTableOp", opcodeNames);
        Assert.DoesNotContain("XmlOp", opcodeNames);
        Assert.DoesNotContain("MapOp", opcodeNames);

        Assert.Equal((ushort)0x0050, (ushort)OpCode.AddIntImm);
        Assert.Equal((ushort)0x0051, (ushort)OpCode.SubIntImm);
        Assert.Equal((ushort)0x0052, (ushort)OpCode.MulIntImm);
        Assert.Equal((ushort)0x0053, (ushort)OpCode.CmpIntImm);
        Assert.Equal((ushort)0x0054, (ushort)OpCode.LoadCharaInt1DImm);
        Assert.Equal((ushort)0x0055, (ushort)OpCode.StoreCharaInt1DImm);
        Assert.Equal((ushort)0x0056, (ushort)OpCode.LoadCharaStr1DImm);
        Assert.Equal((ushort)0x0057, (ushort)OpCode.StoreCharaStr1DImm);
        Assert.Equal((ushort)0x0058, (ushort)OpCode.FormatStr1);
        Assert.Equal((ushort)0x0059, (ushort)OpCode.AddStoreStaticInt1DImm);
        Assert.Equal((ushort)0x005A, (ushort)OpCode.StoreCharaInt1DImmVal);
        Assert.Equal((ushort)0x007B, (ushort)OpCode.LoadStaticInt1DImm);
        Assert.Equal((ushort)0x007C, (ushort)OpCode.StoreStaticInt1DImm);
        Assert.Equal((ushort)0x007D, (ushort)OpCode.LoadStaticStr1DImm);
        Assert.Equal((ushort)0x007E, (ushort)OpCode.StoreStaticStr1DImm);
        Assert.Equal((ushort)0x0084, (ushort)OpCode.JumpIfCmpInt);
        Assert.Equal((ushort)0x0085, (ushort)OpCode.JumpIfCmpImm);

        Assert.Equal(1 << 12, (int)PrintModifierFlags.ConstString);
        Assert.Equal(1 << 13, (int)PrintModifierFlags.FromStrForm);
        Assert.Equal(1 << 14, BytecodeAbi.StrFormImplicitBeginBit);

        for (ushort rank = 0; rank <= 3; rank++)
        {
            foreach (ImplicitCharaKind kind in Enum.GetValues<ImplicitCharaKind>())
            {
                ushort packed = BytecodeAbi.PackCharaAux(rank, kind);
                Assert.Equal(rank, BytecodeAbi.UnpackCharaRank(packed));
                Assert.Equal(kind, BytecodeAbi.UnpackImplicitChara(packed));
            }
        }

        foreach (FormatStr1ValueKind vk in Enum.GetValues<FormatStr1ValueKind>())
        {
            foreach (bool dp in new[] { false, true })
            {
                foreach (FormatStr1PrintKind pk in Enum.GetValues<FormatStr1PrintKind>())
                {
                    ushort packed = BytecodeAbi.PackFormatStr1Aux(vk, dp, pk);
                    BytecodeAbi.UnpackFormatStr1Aux(packed, out FormatStr1ValueKind uvk, out bool udp, out FormatStr1PrintKind upk);
                    Assert.Equal(vk, uvk);
                    Assert.Equal(dp, udp);
                    Assert.Equal(pk, upk);
                }
            }
        }

        foreach (VariableSlotOrigin origin in new[] { VariableSlotOrigin.ModuleStatic, VariableSlotOrigin.FrameLocal })
        {
            foreach (bool isPrefix in new[] { false, true })
            {
                foreach (bool discard in new[] { false, true })
                {
                    ushort packed = BytecodeAbi.PackAddStoreAux(origin, isPrefix, discard);
                    BytecodeAbi.UnpackAddStoreAux(packed, out VariableSlotOrigin uo, out bool up, out bool ud);
                    Assert.Equal(origin, uo);
                    Assert.Equal(isPrefix, up);
                    Assert.Equal(discard, ud);
                }
            }
        }

        foreach (int sample in new[] { 0, 1, -1, 65535, 65536, 70000, -123456789, int.MaxValue, int.MinValue })
        {
            BytecodeAbi.PackInt32ToRegs(sample, out ushort lo, out ushort hi);
            Assert.Equal(sample, BytecodeAbi.UnpackInt32FromRegs(lo, hi));
        }
    }

    [Fact]
    public void ImmediateAluAndCompareBranches_ExecuteExactSignedSemantics()
    {
        var mb = new TestModuleBuilder();
        int outSlot = mb.AddStaticVar(1000, "ALU_OUT", VariableValueKind.Int, VariableScopeKind.GlobalDim, 32);

        mb.AddFunction("ALU_AND_BRANCH", b =>
        {
            // AddIntImm including negative immediate and unchecked 64-bit wrap
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 100L));
            b.Emit(Instruction.Reg2(OpCode.AddIntImm, a: 1, b: 0, immediate: -42));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 0, slotId: outSlot)); // 58

            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: long.MaxValue));
            b.Emit(Instruction.Reg2(OpCode.AddIntImm, a: 1, b: 0, immediate: 1));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 1, slotId: outSlot)); // long.MinValue

            // SubIntImm Aux=0 (lhs - imm) and Aux=1 (imm - lhs)
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 25L));
            b.Emit(Instruction.Reg2(OpCode.SubIntImm, a: 1, b: 0, immediate: 40, aux: 0));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 2, slotId: outSlot)); // -15
            b.Emit(Instruction.Reg2(OpCode.SubIntImm, a: 1, b: 0, immediate: 40, aux: 1));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 3, slotId: outSlot)); // +15
            b.Emit(Instruction.Reg2(OpCode.SubIntImm, a: 1, b: 0, immediate: -10, aux: 1));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 4, slotId: outSlot)); // -35

            // MulIntImm including negative & 64-bit product exceeding Int32
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 1_000_000L));
            b.Emit(Instruction.Reg2(OpCode.MulIntImm, a: 1, b: 0, immediate: -3000));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 5, slotId: outSlot)); // -3_000_000_000

            // CmpIntImm across all 6 predicates with lhs = -10 vs imm = -10 and imm = -5
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: -10L));
            for (int p = 0; p < 6; p++)
            {
                b.Emit(Instruction.Reg2(OpCode.CmpIntImm, a: 1, b: 0, immediate: -10, aux: (ushort)p));
                b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 6 + p, slotId: outSlot));
                b.Emit(Instruction.Reg2(OpCode.CmpIntImm, a: 1, b: 0, immediate: -5, aux: (ushort)p));
                b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 1, idx0: 12 + p, slotId: outSlot));
            }

            // JumpIfCmpInt: taken (Lt: -10 < 5) and not-taken (Gt: -10 > 5)
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 2, wideImmediate: 5L));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 3, wideImmediate: 0L));
            int jmp1 = b.Emit(default);
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 3, wideImmediate: 999L)); // skipped
            int after1 = b.CurrentPc;
            b.Patch(jmp1, Instruction.Reg2(OpCode.JumpIfCmpInt, a: 0, b: 2, immediate: after1, aux: (ushort)CmpPredicate.Lt));
            int jmp2 = b.Emit(default);
            b.Emit(Instruction.Reg2(OpCode.AddIntImm, a: 3, b: 3, immediate: 11)); // executed
            int after2 = b.CurrentPc;
            b.Patch(jmp2, Instruction.Reg2(OpCode.JumpIfCmpInt, a: 0, b: 2, immediate: after2, aux: (ushort)CmpPredicate.Gt));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 3, idx0: 18, slotId: outSlot)); // 11

            // JumpIfCmpImm with negative i32 (-500_000) and int.MinValue
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 4, wideImmediate: -500_000L));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 5, wideImmediate: 0L));
            int jmp3 = b.Emit(default);
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 5, wideImmediate: 777L)); // skipped
            int after3 = b.CurrentPc;
            b.Patch(jmp3, MakeJumpIfCmpImm(CmpPredicate.Eq, lhsReg: 4, imm: -500_000, targetPc: after3));
            int jmp4 = b.Emit(default);
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 5, wideImmediate: 888L)); // skipped (-500000 > int.MinValue)
            int after4 = b.CurrentPc;
            b.Patch(jmp4, MakeJumpIfCmpImm(CmpPredicate.Gt, lhsReg: 4, imm: int.MinValue, targetPc: after4));
            int jmp5 = b.Emit(default);
            b.Emit(Instruction.Reg2(OpCode.AddIntImm, a: 5, b: 5, immediate: 22)); // executed (-500000 < int.MaxValue, so Ge is false)
            int after5 = b.CurrentPc;
            b.Patch(jmp5, MakeJumpIfCmpImm(CmpPredicate.Ge, lhsReg: 4, imm: int.MaxValue, targetPc: after5));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, regA: 5, idx0: 19, slotId: outSlot)); // 22

            b.Emit(Instruction.Simple(OpCode.ReturnVoid));
        });

        using EmueraEngine engine = mb.BuildEngine();
        engine.PushEntryFrame(engine.Module.Functions[0]);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore vars = engine.FastVariables!;
        Assert.Equal(58L, vars.GetInt1D(outSlot, 0));
        Assert.Equal(long.MinValue, vars.GetInt1D(outSlot, 1));
        Assert.Equal(-15L, vars.GetInt1D(outSlot, 2));
        Assert.Equal(15L, vars.GetInt1D(outSlot, 3));
        Assert.Equal(-35L, vars.GetInt1D(outSlot, 4));
        Assert.Equal(-3_000_000_000L, vars.GetInt1D(outSlot, 5));

        // -10 vs -10: Eq=1, Ne=0, Lt=0, Le=1, Gt=0, Ge=1
        long[] expectedEqual = [1L, 0L, 0L, 1L, 0L, 1L];
        long[] expectedLess = [0L, 1L, 1L, 1L, 0L, 0L];
        Assert.Equal(expectedEqual, Enumerable.Range(6, 6).Select(i => vars.GetInt1D(outSlot, i)).ToArray());
        // -10 vs -5: Eq=0, Ne=1, Lt=1, Le=1, Gt=0, Ge=0
        Assert.Equal(expectedLess, Enumerable.Range(12, 6).Select(i => vars.GetInt1D(outSlot, i)).ToArray());

        Assert.Equal(11L, vars.GetInt1D(outSlot, 18));
        Assert.Equal(22L, vars.GetInt1D(outSlot, 19));
    }

    [Fact]
    public void Static1DImm_LoadStore_HandlesDensePagedFrameLocalConstOobAndUndo()
    {
        const int denseIntSlot = 1000;
        const int pagedIntSlot = 1001;
        const int denseStrSlot = 1002;
        const int pagedStrSlot = 1003;
        const int constIntSlot = 1004;
        const int constStrSlot = 1005;
        const int outIntSlot = 1006;
        const int outStrSlot = 1007;
        const int largeIdx = 70_000; // exceeds ushort.MaxValue to validate C+D 32-bit packing

        ImmutableArray<VariableSlotDescriptor> statics =
        [
            new(denseIntSlot, "D_INT", VariableValueKind.Int, VariableScopeKind.GlobalDim, [16]),
            new(pagedIntSlot, "P_INT", VariableValueKind.Int, VariableScopeKind.GlobalDim, [75_000]),
            new(denseStrSlot, "D_STR", VariableValueKind.Str, VariableScopeKind.GlobalDim, [16]),
            new(pagedStrSlot, "P_STR", VariableValueKind.Str, VariableScopeKind.GlobalDim, [75_000]),
            new(constIntSlot, "C_INT", VariableValueKind.Int, VariableScopeKind.Constant, [4], IsConst: true, DefaultIntValues: [11L, 22L, 33L, 44L]),
            new(constStrSlot, "C_STR", VariableValueKind.Str, VariableScopeKind.Constant, [2], IsConst: true, DefaultStrValues: ["locked", "keep"]),
            new(outIntSlot, "OUT_I", VariableValueKind.Int, VariableScopeKind.GlobalDim, [8]),
            new(outStrSlot, "OUT_S", VariableValueKind.Str, VariableScopeKind.GlobalDim, [8]),
        ];

        ImmutableArray<VariableSlotDescriptor> locals =
        [
            new(0, "LOC_I", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [8]),
            new(1, "LOC_S", VariableValueKind.Str, VariableScopeKind.FunctionDynamic, [8]),
        ];

        var insns = new List<Instruction>();
        int Emit(Instruction i) { insns.Add(i); return insns.Count - 1; }

        // Function 0: main + undo + frame locals
        int f0Entry = insns.Count;
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 101L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 0, 5, denseIntSlot));
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 202L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 0, largeIdx, pagedIntSlot));
        Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: 0)); // "before"
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 0, 3, denseStrSlot));
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 0, largeIdx, pagedStrSlot));
        Emit(Instruction.Simple(OpCode.WaitInput, aux: (ushort)InputRequestKind.IntValue));

        // After checkpoint: mutate dense & paged, test FrameLocal 1DImm & empty-string normalization
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 909L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 5, denseIntSlot));
        Emit(MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 2, 5, denseIntSlot));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 2, 0, outIntSlot)); // 909

        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 808L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, largeIdx, pagedIntSlot));
        Emit(MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 2, largeIdx, pagedIntSlot));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 2, 1, outIntSlot)); // 808

        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 314L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 6, 0, VariableSlotOrigin.FrameLocal));
        Emit(MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 2, 6, 0, VariableSlotOrigin.FrameLocal));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 2, 2, outIntSlot)); // 314

        Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 1, immediate: 1)); // "after"
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 1, 3, denseStrSlot));
        Emit(MakeStatic1DImm(OpCode.LoadStaticStr1DImm, 2, 3, denseStrSlot));
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 0, outStrSlot)); // "after"

        Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 1, immediate: 2)); // ""
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 1, largeIdx, pagedStrSlot));
        Emit(MakeStatic1DImm(OpCode.LoadStaticStr1DImm, 2, largeIdx, pagedStrSlot));
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 1, outStrSlot)); // ""

        Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 1, immediate: 1)); // "after"
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 1, 4, 1, VariableSlotOrigin.FrameLocal));
        Emit(MakeStatic1DImm(OpCode.LoadStaticStr1DImm, 2, 4, 1, VariableSlotOrigin.FrameLocal));
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 2, outStrSlot)); // "after"
        Emit(Instruction.Simple(OpCode.ReturnVoid));
        int f0Count = insns.Count - f0Entry;

        // Function 1: const int write faults
        int f1Entry = insns.Count;
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 7L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 0, 1, constIntSlot));
        Emit(Instruction.Simple(OpCode.ReturnVoid));

        // Function 2: const str write faults
        int f2Entry = insns.Count;
        Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: 1));
        Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 0, 0, constStrSlot));
        Emit(Instruction.Simple(OpCode.ReturnVoid));

        // Function 3: OOB int load faults
        int f3Entry = insns.Count;
        Emit(MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 0, 16, denseIntSlot));
        Emit(Instruction.Simple(OpCode.ReturnVoid));

        // Function 4: OOB str load faults
        int f4Entry = insns.Count;
        Emit(MakeStatic1DImm(OpCode.LoadStaticStr1DImm, 0, 99, denseStrSlot));
        Emit(Instruction.Simple(OpCode.ReturnVoid));

        var fnMain = new FunctionDescriptor(0, "MAIN", f0Entry, f0Count, 4, 4, false, null, EventDirectiveFlags.None, [], locals);
        var fnConstI = new FunctionDescriptor(1, "CONST_I", f1Entry, 3, 2, 1, false, null, EventDirectiveFlags.None, [], []);
        var fnConstS = new FunctionDescriptor(2, "CONST_S", f2Entry, 3, 1, 2, false, null, EventDirectiveFlags.None, [], []);
        var fnOobI = new FunctionDescriptor(3, "OOB_I", f3Entry, 2, 2, 1, false, null, EventDirectiveFlags.None, [], []);
        var fnOobS = new FunctionDescriptor(4, "OOB_S", f4Entry, 2, 1, 2, false, null, EventDirectiveFlags.None, [], []);

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Count, 5, 0, 3, (uint)statics.Length),
            Instructions = [.. insns],
            StringConstants = ["before", "after", string.Empty],
            Functions = [fnMain, fnConstI, fnConstS, fnOobI, fnOobS],
            StaticVariables = statics,
        };

        var vfs = new CompilerMemoryVfs();
        using var engine = new EmueraEngine(module, vfs, RuntimeOptions.Default) { MaxUndoSteps = 4 };
        engine.PushEntryFrame(fnMain);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore fv = engine.FastVariables!;
        Assert.Equal(909L, fv.GetInt1D(outIntSlot, 0));
        Assert.Equal(808L, fv.GetInt1D(outIntSlot, 1));
        Assert.Equal(314L, fv.GetInt1D(outIntSlot, 2));
        Assert.Equal("after", fv.GetStr1D(outStrSlot, 0));
        Assert.Equal(string.Empty, fv.GetStr1D(outStrSlot, 1));
        Assert.Equal("after", fv.GetStr1D(outStrSlot, 2));

        Assert.True(engine.TryUndo());
        Assert.Equal(101L, fv.GetInt1D(denseIntSlot, 5));
        Assert.Equal(202L, fv.GetInt1D(pagedIntSlot, largeIdx));
        Assert.Equal("before", fv.GetStr1D(denseStrSlot, 3));
        Assert.Equal("before", fv.GetStr1D(pagedStrSlot, largeIdx));

        using var e1 = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        e1.PushEntryFrame(fnConstI);
        Assert.Equal(EngineStepStatus.Faulted, e1.Step(100));
        Assert.IsType<InvalidOperationException>(e1.FaultException);
        Assert.Equal(22L, e1.FastVariables!.GetInt1D(constIntSlot, 1));

        using var e2 = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        e2.PushEntryFrame(fnConstS);
        Assert.Equal(EngineStepStatus.Faulted, e2.Step(100));
        Assert.IsType<InvalidOperationException>(e2.FaultException);
        Assert.Equal("locked", e2.FastVariables!.GetStr1D(constStrSlot, 0));

        using var e3 = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        e3.PushEntryFrame(fnOobI);
        Assert.Equal(EngineStepStatus.Faulted, e3.Step(100));
        Assert.IsType<IndexOutOfRangeException>(e3.FaultException);

        using var e4 = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        e4.PushEntryFrame(fnOobS);
        Assert.Equal(EngineStepStatus.Faulted, e4.Step(100));
        Assert.IsType<IndexOutOfRangeException>(e4.FaultException);
    }

    [Fact]
    public void AddStoreStaticInt1DImm_HandlesPrefixPostfixDiscardNegativeUndoConstOobAndFrameLocal()
    {
        const int denseSlot = 1000;
        const int pagedSlot = 1001;
        const int unmatSlot = 1002;
        const int constSlot = 1003;
        const int outSlot = 1004;
        const int pagedIdx = 70_000;

        ImmutableArray<VariableSlotDescriptor> statics =
        [
            new(denseSlot, "AD_DENSE", VariableValueKind.Int, VariableScopeKind.GlobalDim, [8]),
            new(pagedSlot, "AD_PAGED", VariableValueKind.Int, VariableScopeKind.GlobalDim, [72_000]),
            new(unmatSlot, "AD_UNMAT", VariableValueKind.Int, VariableScopeKind.GlobalDim, [4], DefaultIntValues: [50L, 60L, 70L, 80L]),
            new(constSlot, "AD_CONST", VariableValueKind.Int, VariableScopeKind.Constant, [4], IsConst: true, DefaultIntValues: [10L, 20L, 30L, 40L]),
            new(outSlot, "AD_OUT", VariableValueKind.Int, VariableScopeKind.GlobalDim, [16]),
        ];

        ImmutableArray<VariableSlotDescriptor> locals =
        [
            new(0, "LOC_CNT", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [4]),
        ];

        var insns = new List<Instruction>();
        void Emit(Instruction i) => insns.Add(i);

        int f0Entry = insns.Count;
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 10L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 0, 2, denseSlot));
        Emit(Instruction.Simple(OpCode.WaitInput, aux: (ushort)InputRequestKind.IntValue));

        // Postfix: dense[2] += 5 -> r1=10 (old), dense[2]=15
        Emit(MakeAddStore1DImm(1, 5, 2, denseSlot, VariableSlotOrigin.ModuleStatic, isPrefix: false, discardDst: false));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 0, outSlot));

        // Prefix: dense[2] += -32768 -> r1=-32753 (new), dense[2]=-32753
        Emit(MakeAddStore1DImm(1, short.MinValue, 2, denseSlot, VariableSlotOrigin.ModuleStatic, isPrefix: true, discardDst: false));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 1, outSlot));

        // Discard: r2 stays 777 while dense[2] += 32767 -> dense[2]=14
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 2, wideImmediate: 777L));
        Emit(MakeAddStore1DImm(2, short.MaxValue, 2, denseSlot, VariableSlotOrigin.ModuleStatic, isPrefix: true, discardDst: true));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 2, 2, outSlot)); // 777

        // Paged slow path: paged[70000] += 123 (prefix) -> 123
        Emit(MakeAddStore1DImm(3, 123, pagedIdx, pagedSlot, VariableSlotOrigin.ModuleStatic, isPrefix: true, discardDst: false));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 3, 3, outSlot));

        // Unmaterialized slot slow path with default value 60: postfix += -15 -> r4=60, slot[1]=45
        Emit(MakeAddStore1DImm(4, -15, 1, unmatSlot, VariableSlotOrigin.ModuleStatic, isPrefix: false, discardDst: false));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 4, 4, outSlot));

        // FrameLocal fast path: postfix, prefix, discard
        Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 5, wideImmediate: 100L));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 5, 1, 0, VariableSlotOrigin.FrameLocal));
        Emit(MakeAddStore1DImm(6, 7, 1, 0, VariableSlotOrigin.FrameLocal, isPrefix: false, discardDst: false)); // r6=100, loc=107
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 6, 5, outSlot));
        Emit(MakeAddStore1DImm(6, -3, 1, 0, VariableSlotOrigin.FrameLocal, isPrefix: true, discardDst: false)); // r6=104, loc=104
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 6, 6, outSlot));
        Emit(MakeAddStore1DImm(6, 10, 1, 0, VariableSlotOrigin.FrameLocal, isPrefix: true, discardDst: true)); // r6 stays 104, loc=114
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 6, 7, outSlot));
        Emit(MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 7, 1, 0, VariableSlotOrigin.FrameLocal));
        Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 7, 8, outSlot)); // 114
        Emit(Instruction.Simple(OpCode.ReturnVoid));
        int f0Count = insns.Count - f0Entry;

        // Function 1: const slot with delta=0 MUST still throw InvalidOperationException
        int f1Entry = insns.Count;
        Emit(MakeAddStore1DImm(0, 0, 0, constSlot, VariableSlotOrigin.ModuleStatic, isPrefix: true, discardDst: true));
        Emit(Instruction.Simple(OpCode.ReturnVoid));

        // Function 2: OOB index throws IndexOutOfRangeException
        int f2Entry = insns.Count;
        Emit(MakeAddStore1DImm(0, 1, 99, denseSlot, VariableSlotOrigin.ModuleStatic, isPrefix: true, discardDst: true));
        Emit(Instruction.Simple(OpCode.ReturnVoid));

        var fnMain = new FunctionDescriptor(0, "MAIN", f0Entry, f0Count, 8, 1, false, null, EventDirectiveFlags.None, [], locals);
        var fnConst = new FunctionDescriptor(1, "CONST_ZERO_DELTA", f1Entry, 2, 1, 1, false, null, EventDirectiveFlags.None, [], []);
        var fnOob = new FunctionDescriptor(2, "OOB", f2Entry, 2, 1, 1, false, null, EventDirectiveFlags.None, [], []);

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Count, 3, 0, 0, (uint)statics.Length),
            Instructions = [.. insns],
            Functions = [fnMain, fnConst, fnOob],
            StaticVariables = statics,
        };

        var vfs = new CompilerMemoryVfs();
        using var engine = new EmueraEngine(module, vfs, RuntimeOptions.Default) { MaxUndoSteps = 4 };
        engine.PushEntryFrame(fnMain);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        Assert.Null(engine.FastVariables!.TryGetMaterializedSlot(unmatSlot));

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 1));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        VariableStore fv = engine.FastVariables;
        Assert.Equal(10L, fv.GetInt1D(outSlot, 0));
        Assert.Equal(-32753L, fv.GetInt1D(outSlot, 1));
        Assert.Equal(777L, fv.GetInt1D(outSlot, 2));
        Assert.Equal(14L, fv.GetInt1D(denseSlot, 2));
        Assert.Equal(123L, fv.GetInt1D(outSlot, 3));
        Assert.Equal(123L, fv.GetInt1D(pagedSlot, pagedIdx));
        Assert.Equal(60L, fv.GetInt1D(outSlot, 4));
        Assert.Equal(45L, fv.GetInt1D(unmatSlot, 1));
        Assert.Equal(100L, fv.GetInt1D(outSlot, 5));
        Assert.Equal(104L, fv.GetInt1D(outSlot, 6));
        Assert.Equal(104L, fv.GetInt1D(outSlot, 7));
        Assert.Equal(114L, fv.GetInt1D(outSlot, 8));

        Assert.True(engine.TryUndo());
        Assert.Equal(10L, fv.GetInt1D(denseSlot, 2));
        Assert.Equal(0L, fv.GetInt1D(pagedSlot, pagedIdx));

        using var eConst = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        eConst.PushEntryFrame(fnConst);
        Assert.Equal(EngineStepStatus.Faulted, eConst.Step(100));
        Assert.IsType<InvalidOperationException>(eConst.FaultException);
        Assert.Equal(10L, eConst.FastVariables!.GetInt1D(constSlot, 0));

        using var eOob = new EmueraEngine(module, vfs, RuntimeOptions.Default);
        eOob.PushEntryFrame(fnOob);
        Assert.Equal(EngineStepStatus.Faulted, eOob.Step(100));
        Assert.IsType<IndexOutOfRangeException>(eOob.FaultException);
    }

    [Fact]
    public void CharacterOpsAndImmSuperinstructions_SupportImplicitCharaAndMaskRankBits()
    {
        int cflagSlot = TestModuleBuilder.BuiltinSlot("CFLAG");
        int cstrSlot = TestModuleBuilder.BuiltinSlot("CSTR");
        int nameSlot = TestModuleBuilder.BuiltinSlot("NAME");
        var mb = new TestModuleBuilder();
        int charaInt2DSlot = mb.AddStaticVar(1200, "CD_I2", VariableValueKind.Int, VariableScopeKind.CharacterDim, 4, 4);
        int charaStr2DSlot = mb.AddStaticVar(1201, "CD_S2", VariableValueKind.Str, VariableScopeKind.CharacterDim, 4, 4);
        int outIntSlot = mb.AddStaticVar(1202, "CH_OUT_I", VariableValueKind.Int, VariableScopeKind.GlobalDim, 16);
        int outStrSlot = mb.AddStaticVar(1203, "CH_OUT_S", VariableValueKind.Str, VariableScopeKind.GlobalDim, 16);

        int sTarget = mb.AddStrConst("target-val");
        int sMaster = mb.AddStrConst("master-val");
        int sPlayer = mb.AddStrConst("player-val");
        int sAssi = mb.AddStrConst("assi-name");
        int sGrid = mb.AddStrConst("cell-2-3");

        mb.AddFunction("CHARA_OPS", b =>
        {
            // Implicit TARGET=1, MASTER=0, PLAYER=2, ASSI=3
            // 1. StoreCharaInt1DImm / LoadCharaInt1DImm (Target, Master, Player, Reg)
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 500L));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaInt1DImm, a: 0, b: 0, c: 5, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Target)));
            b.Emit(Instruction.Reg3(OpCode.LoadCharaInt1DImm, a: 1, b: 0, c: 5, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Target)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 0, outIntSlot)); // 500

            // 2. StoreCharaInt1DImmVal with negative/positive shorts & implicit vs explicit reg (A=charaReg!)
            b.Emit(Instruction.Reg3(OpCode.StoreCharaInt1DImmVal, a: 0, b: unchecked((ushort)(short)-32768), c: 7, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Master)));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaInt1DImmVal, a: 0, b: unchecked((ushort)(short)32767), c: 7, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Player)));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 6, wideImmediate: 3L));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaInt1DImmVal, a: 6, b: unchecked((ushort)(short)-42), c: 7, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Reg)));

            b.Emit(Instruction.Reg3(OpCode.LoadCharaInt1DImm, a: 1, b: 0, c: 7, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Master)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 1, outIntSlot)); // -32768
            b.Emit(Instruction.Reg3(OpCode.LoadCharaInt1DImm, a: 1, b: 0, c: 7, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Player)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 2, outIntSlot)); // 32767
            b.Emit(Instruction.Reg3(OpCode.LoadCharaInt1DImm, a: 1, b: 0, c: 7, immediate: cflagSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Assi)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 1, 3, outIntSlot)); // -42

            // 3. StoreCharaStr1DImm / LoadCharaStr1DImm (1D CSTR + scalar 0D NAME with rankBits=1 + Assi)
            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: sTarget));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaStr1DImm, a: 0, b: 0, c: 2, immediate: cstrSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Target)));
            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: sMaster));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaStr1DImm, a: 0, b: 0, c: 2, immediate: cstrSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Master)));
            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: sAssi));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaStr1DImm, a: 0, b: 0, c: 0, immediate: nameSlot,
                aux: BytecodeAbi.PackCharaAux(1, ImplicitCharaKind.Assi)));

            b.Emit(Instruction.Reg3(OpCode.LoadCharaStr1DImm, a: 1, b: 0, c: 2, immediate: cstrSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Target)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 1, 0, outStrSlot));
            b.Emit(Instruction.Reg3(OpCode.LoadCharaStr1DImm, a: 1, b: 0, c: 2, immediate: cstrSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Master)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 1, 1, outStrSlot));
            b.Emit(Instruction.Reg3(OpCode.LoadCharaStr1DImm, a: 1, b: 0, c: 0, immediate: nameSlot,
                aux: BytecodeAbi.PackCharaAux(1, ImplicitCharaKind.Assi)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 1, 2, outStrSlot));

            // 4. Existing 1D/2D chara opcodes with non-zero implicitChara AND rankBits=2 (verifies Aux & 0x3 masking!)
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 2, wideImmediate: 2L));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 3, wideImmediate: 3L));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 4, wideImmediate: 4242L));
            b.Emit(Instruction.Reg4(OpCode.StoreCharaInt2D, a: 4, b: 0, c: 2, d: 3, immediate: charaInt2DSlot,
                aux: BytecodeAbi.PackCharaAux(2, ImplicitCharaKind.Player)));
            b.Emit(Instruction.Reg4(OpCode.LoadCharaInt2D, a: 5, b: 0, c: 2, d: 3, immediate: charaInt2DSlot,
                aux: BytecodeAbi.PackCharaAux(2, ImplicitCharaKind.Player)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 5, 4, outIntSlot)); // 4242

            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 2, immediate: sGrid));
            b.Emit(Instruction.Reg4(OpCode.StoreCharaStr1D, a: 2, b: 0, c: 2, d: 3, immediate: charaStr2DSlot,
                aux: BytecodeAbi.PackCharaAux(2, ImplicitCharaKind.Target)));
            b.Emit(Instruction.Reg4(OpCode.LoadCharaStr1D, a: 3, b: 0, c: 2, d: 3, immediate: charaStr2DSlot,
                aux: BytecodeAbi.PackCharaAux(2, ImplicitCharaKind.Target)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 3, 3, outStrSlot)); // "cell-2-3"

            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 2, immediate: sPlayer));
            b.Emit(Instruction.Reg3(OpCode.StoreCharaStr1D, a: 2, b: 0, c: 3, immediate: cstrSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Player)));
            b.Emit(Instruction.Reg3(OpCode.LoadCharaStr1D, a: 3, b: 0, c: 3, immediate: cstrSlot,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Player)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 3, 4, outStrSlot)); // "player-val"

            b.Emit(Instruction.Simple(OpCode.ReturnVoid));
        });

        using EmueraEngine engine = mb.BuildEngine();
        CharacterStore chars = engine.FastCharacters!;
        for (int i = 0; i < 4; i++)
        {
            chars.AddVoidCharacter();
        }

        VariableStore vars = engine.FastVariables!;
        vars.SetInt("MASTER", 0, 0);
        vars.SetInt("TARGET", 1, 0);
        vars.SetInt("PLAYER", 2, 0);
        vars.SetInt("ASSI", 3, 0);

        engine.PushEntryFrame(engine.Module.Functions[0]);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        Assert.Equal(500L, vars.GetInt1D(outIntSlot, 0));
        Assert.Equal(-32768L, vars.GetInt1D(outIntSlot, 1));
        Assert.Equal(32767L, vars.GetInt1D(outIntSlot, 2));
        Assert.Equal(-42L, vars.GetInt1D(outIntSlot, 3));
        Assert.Equal(4242L, vars.GetInt1D(outIntSlot, 4));
        Assert.Equal(500L, chars.GetInt1D(1, cflagSlot, 5));
        Assert.Equal(-32768L, chars.GetInt1D(0, cflagSlot, 7));
        Assert.Equal(32767L, chars.GetInt1D(2, cflagSlot, 7));
        Assert.Equal(-42L, chars.GetInt1D(3, cflagSlot, 7));
        Assert.Equal(4242L, chars.GetInt2D(2, charaInt2DSlot, 2, 3));

        Assert.Equal("target-val", vars.GetStr1D(outStrSlot, 0));
        Assert.Equal("master-val", vars.GetStr1D(outStrSlot, 1));
        Assert.Equal("assi-name", vars.GetStr1D(outStrSlot, 2));
        Assert.Equal("cell-2-3", vars.GetStr1D(outStrSlot, 3));
        Assert.Equal("player-val", vars.GetStr1D(outStrSlot, 4));
        Assert.Equal("cell-2-3", chars.GetStr2D(1, charaStr2DSlot, 2, 3));
    }

    [Fact]
    public void FormatStr1_BuildAndDirectPrint_HandlesStrIntRealWaitDebugAndSkipDisplay()
    {
        var mb = new TestModuleBuilder();
        int outStrSlot = mb.AddStaticVar(1210, "FMT_OUT", VariableValueKind.Str, VariableScopeKind.GlobalDim, 8);
        int cWrap = mb.AddStrConst("HP=[]");      // prefix "HP=[" (4), suffix "]" (1)
        int cEmpty = mb.AddStrConst(string.Empty);
        int cValStr = mb.AddStrConst("hero");
        int cRealWrap = mb.AddStrConst("R=;");    // prefix "R=" (2), suffix ";" (1)
        int cHtmlWrap = mb.AddStrConst("<b></b>");// prefix "<b>" (3), suffix "</b>" (4)
        int cDbgWrap = mb.AddStrConst("DBG:");    // prefix "DBG:" (4), suffix "" (0)

        mb.AddFunction("FMT_TEST", b =>
        {
            // Build mode: Str, empty-combined Str, Int, Real
            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 1, immediate: cValStr));
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 2, b: 1, c: 4, d: 0, immediate: cWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, directPrint: false, FormatStr1PrintKind.Print)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 0, outStrSlot)); // "HP=[hero]"

            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 2, b: 1, c: 0, d: 0, immediate: cEmpty,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, directPrint: false, FormatStr1PrintKind.Print)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 1, outStrSlot)); // "hero"

            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: -9876543210L));
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 2, b: 1, c: 4, d: 0, immediate: cWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Int, directPrint: false, FormatStr1PrintKind.Print)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 2, outStrSlot)); // "HP=[-9876543210]"

            long realBits = BitConverter.DoubleToInt64Bits(12.5);
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 2, wideImmediate: realBits));
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 3, b: 2, c: 2, d: 0, immediate: cRealWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Real, directPrint: false, FormatStr1PrintKind.Print)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 3, 3, outStrSlot)); // "R=12.5;"

            // Direct PrintLine, HtmlPrint, DebugOnly PrintLine, PrintWait (suspends!)
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 0, b: 1, c: 4, d: (ushort)PrintModifierFlags.PlainText, immediate: cWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Int, directPrint: true, FormatStr1PrintKind.PrintLine)));
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 0, b: 1, c: 3, d: 0, immediate: cHtmlWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, directPrint: true, FormatStr1PrintKind.HtmlPrint)));
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 0, b: 1, c: 4, d: (ushort)PrintModifierFlags.DebugOnly, immediate: cDbgWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, directPrint: true, FormatStr1PrintKind.PrintLine)));
            b.Emit(Instruction.Reg4(OpCode.FormatStr1, a: 0, b: 2, c: 2, d: 0, immediate: cRealWrap,
                aux: BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Real, directPrint: true, FormatStr1PrintKind.PrintWait)));
            b.Emit(Instruction.Simple(OpCode.ReturnVoid));
        });

        using EmueraEngine engine = mb.BuildEngine();
        engine.AlwaysCaptureDebugPrint = true;
        engine.PushEntryFrame(engine.Module.Functions[0]);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        VariableStore fv = engine.FastVariables!;
        Assert.Equal("HP=[hero]", fv.GetStr1D(outStrSlot, 0));
        Assert.Equal("hero", fv.GetStr1D(outStrSlot, 1));
        Assert.Equal("HP=[-9876543210]", fv.GetStr1D(outStrSlot, 2));
        Assert.Equal("R=12.5;", fv.GetStr1D(outStrSlot, 3));
        Assert.Equal(["HP=[-9876543210]", "hero", "R=12.5;"], engine.ConsoleBuffer.GetAllPlainTextLines());
        Assert.Contains("DBG:hero", engine.DebugLog);

        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId));
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.Completed, engine.Status);

        // IsSkipDisplay suppresses direct prints cleanly
        using EmueraEngine skipEngine = mb.BuildEngine();
        skipEngine.IsSkipDisplay = true;
        skipEngine.PushEntryFrame(skipEngine.Module.Functions[0]);
        StepUntilNotRunning(skipEngine);
        Assert.Equal(EngineStepStatus.Completed, skipEngine.Status);
        Assert.Empty(skipEngine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void ConsoleModifiersAndStrFormImplicitBegin_HandlesConstFromStrFormNestedAndSentinel()
    {
        var mb = new TestModuleBuilder();
        int outStrSlot = mb.AddStaticVar(1220, "SF_OUT", VariableValueKind.Str, VariableScopeKind.GlobalDim, 8);
        int cLitConst = mb.AddStrConst("const-line");
        int cOuterStart = mb.AddStrConst("OUTER[");
        int cOuterEnd = mb.AddStrConst("]");
        int cInner = mb.AddStrConst("INNER_SKIPPED");
        int cIslandHtml = mb.AddStrConst("<span>island</span>");
        int cSep = mb.AddStrConst("|");
        int cWord = mb.AddStrConst("ok");
        int cDbg = mb.AddStrConst("dbg-const");

        mb.AddFunction("CONSOLE_AND_STRFORM", b =>
        {
            // ConstString direct print
            b.Emit(Instruction.Simple(OpCode.PrintLine, immediate: cLitConst, aux: (ushort)PrintModifierFlags.ConstString));

            // DebugOnly + ConstString logs to DebugLog without adding to ConsoleBuffer
            b.Emit(Instruction.Simple(OpCode.PrintLine, immediate: cDbg,
                aux: (ushort)(PrintModifierFlags.DebugOnly | PrintModifierFlags.ConstString)));

            // HtmlIsland literal depth ignores ConstString so Immediate=77 stays depth (would throw OOB if treated as StringConstants[77]!)
            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 0, immediate: cIslandHtml));
            b.Emit(Instruction.Reg1(OpCode.HtmlPrint, a: 0, immediate: 77,
                aux: (ushort)(PrintModifierFlags.HtmlIsland | PrintModifierFlags.ConstString)));

            // StrFormImplicitBeginBit across all 5 append ops + legacy 0xFFFE sentinel check (must NOT call BeginStrForm!)
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 1, wideImmediate: 42L));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 2, wideImmediate: 99L));
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 3, wideImmediate: 4L)); // width=4
            b.Emit(Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 4, wideImmediate: BitConverter.DoubleToInt64Bits(3.5)));
            b.Emit(Instruction.Reg1(OpCode.LoadStrConst, a: 1, immediate: cWord));

            // Sequence 1: begin via StrFormAppendInt, append sentinel 0xFFFE reading B=r2 (99), finish via PrintLine(FromStrForm)
            b.Emit(Instruction.Reg1(OpCode.StrFormAppendInt, a: 1, aux: BytecodeAbi.StrFormImplicitBeginBit));
            b.Emit(Instruction.Simple(OpCode.StrFormAppendLiteral, immediate: cSep));
            b.Emit(Instruction.Reg2(OpCode.StrFormAppendInt, a: 0, b: 2, aux: 0xFFFE));
            b.Emit(Instruction.Simple(OpCode.PrintLine, aux: (ushort)PrintModifierFlags.FromStrForm));

            // Sequence 2: begin via StrFormAppendFormatted (LeftAlign | IsString | StrFormImplicitBeginBit)
            b.Emit(Instruction.Reg2(OpCode.StrFormAppendFormatted, a: 1, b: 3,
                aux: (ushort)((ushort)(StrFormFormatFlags.IsString | StrFormFormatFlags.LeftAlign) | BytecodeAbi.StrFormImplicitBeginBit)));
            b.Emit(Instruction.Simple(OpCode.StrFormAppendLiteral, immediate: cSep));
            b.Emit(Instruction.Reg1(OpCode.StrFormBuild, a: 2));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 0, outStrSlot)); // "ok  |"

            // Sequence 3: begin via StrFormAppendReal
            b.Emit(Instruction.Reg1(OpCode.StrFormAppendReal, a: 4, aux: BytecodeAbi.StrFormImplicitBeginBit));
            b.Emit(Instruction.Reg1(OpCode.StrFormBuild, a: 2));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 1, outStrSlot)); // "3.5"

            // Sequence 4: begin via StrFormAppendStr
            b.Emit(Instruction.Reg1(OpCode.StrFormAppendStr, a: 1, aux: BytecodeAbi.StrFormImplicitBeginBit));
            b.Emit(Instruction.Reg1(OpCode.StrFormBuild, a: 2));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 2, outStrSlot)); // "ok"

            // Sequence 5: Nested StrForm where inner PrintLine(FromStrForm) is suppressed by DebugOnly -> MUST still pop inner builder!
            b.Emit(Instruction.Simple(OpCode.StrFormAppendLiteral, immediate: cOuterStart, aux: BytecodeAbi.StrFormImplicitBeginBit));
            b.Emit(Instruction.Simple(OpCode.StrFormAppendLiteral, immediate: cInner, aux: BytecodeAbi.StrFormImplicitBeginBit));
            b.Emit(Instruction.Simple(OpCode.PrintSingle, aux: (ushort)(PrintModifierFlags.DebugOnly | PrintModifierFlags.FromStrForm)));
            b.Emit(Instruction.Simple(OpCode.StrFormAppendLiteral, immediate: cOuterEnd));
            b.Emit(Instruction.Reg1(OpCode.StrFormBuild, a: 3));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 3, 3, outStrSlot)); // "OUTER[]"

            b.Emit(Instruction.Simple(OpCode.ReturnVoid));
        });

        using EmueraEngine engine = mb.BuildEngine();
        engine.AlwaysCaptureDebugPrint = true;
        engine.PushEntryFrame(engine.Module.Functions[0]);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.Equal(["const-line", "42|99"], engine.ConsoleBuffer.GetAllPlainTextLines());
        Assert.Contains("dbg-const", engine.DebugLog);

        VariableStore fv = engine.FastVariables!;
        Assert.Equal("ok  |", fv.GetStr1D(outStrSlot, 0));
        Assert.Equal("3.5", fv.GetStr1D(outStrSlot, 1));
        Assert.Equal("ok", fv.GetStr1D(outStrSlot, 2));
        Assert.Equal("OUTER[]", fv.GetStr1D(outStrSlot, 3));

        // Nested StrForm pop also holds under IsSkipDisplay = true
        using EmueraEngine skipEngine = mb.BuildEngine();
        skipEngine.IsSkipDisplay = true;
        skipEngine.PushEntryFrame(skipEngine.Module.Functions[0]);
        StepUntilNotRunning(skipEngine);
        Assert.Equal(EngineStepStatus.Completed, skipEngine.Status);
        Assert.Equal("OUTER[]", skipEngine.FastVariables!.GetStr1D(outStrSlot, 3));
    }

    [Fact]
    public void ReturnImmediate_ReturnsIntAndStrConstantsForNormalAndMethodFunctions()
    {
        var mb = new TestModuleBuilder();
        int resultSlot = TestModuleBuilder.BuiltinSlot("RESULT");
        int outInt = mb.AddStaticVar(1230, "RET_I", VariableValueKind.Int, VariableScopeKind.GlobalDim, 4);
        int outStr = mb.AddStaticVar(1231, "RET_S", VariableValueKind.Str, VariableScopeKind.GlobalDim, 4);
        int cAlpha = mb.AddStrConst("alpha-ret");
        int cBeta = mb.AddStrConst("beta-method");

        int fnNormInt = mb.AddFunction("NORM_INT", b =>
            b.Emit(Instruction.Simple(OpCode.ReturnInt, immediate: -123456, aux: 1)));
        int fnNormStr = mb.AddFunction("NORM_STR", b =>
            b.Emit(Instruction.Simple(OpCode.ReturnStr, immediate: cAlpha, aux: 1)));
        int fnMethInt = mb.AddFunction("METH_INT", b =>
            b.Emit(Instruction.Simple(OpCode.ReturnInt, immediate: 98765, aux: 1)),
            isMethod: true, returnKind: VariableValueKind.Int);
        int fnMethStr = mb.AddFunction("METH_STR", b =>
            b.Emit(Instruction.Simple(OpCode.ReturnStr, immediate: cBeta, aux: 1)),
            isMethod: true, returnKind: VariableValueKind.Str);

        int fnMain = mb.AddFunction("MAIN", b =>
        {
            b.Emit(Instruction.Reg4(OpCode.Call, a: 0, b: 0, c: 0, d: 0, immediate: fnNormInt,
                aux: BytecodeAbi.PackUserCallAux([], expectsStringReturn: false, isMethodCall: false)));
            b.Emit(Instruction.Reg4(OpCode.Call, a: 0, b: 0, c: 0, d: 0, immediate: fnNormStr,
                aux: BytecodeAbi.PackUserCallAux([], expectsStringReturn: true, isMethodCall: false)));
            b.Emit(Instruction.Reg4(OpCode.Call, a: 2, b: 0, c: 0, d: 0, immediate: fnMethInt,
                aux: BytecodeAbi.PackUserCallAux([], expectsStringReturn: false, isMethodCall: true)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 2, 0, outInt));
            b.Emit(Instruction.Reg4(OpCode.Call, a: 2, b: 0, c: 0, d: 0, immediate: fnMethStr,
                aux: BytecodeAbi.PackUserCallAux([], expectsStringReturn: true, isMethodCall: true)));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticStr1DImm, 2, 0, outStr));
            // Snapshot RESULT:0 before MAIN's ReturnVoid resets RESULT:0 to 0
            b.Emit(MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 3, 0, resultSlot));
            b.Emit(MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 3, 1, outInt));
            b.Emit(Instruction.Simple(OpCode.ReturnVoid));
        });

        using EmueraEngine engine = mb.BuildEngine();
        engine.PushEntryFrame(engine.Module.Functions[fnMain]);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        VariableStore fv = engine.FastVariables!;
        // Method calls do NOT overwrite RESULT/RESULTS from normal calls (and ReturnVoid resets RESULT to 0 on MAIN exit)
        Assert.Equal(-123456L, fv.GetInt1D(outInt, 1));
        Assert.Equal(0L, fv.Result);
        Assert.Equal("alpha-ret", fv.GetStr("RESULTS", 0));
        Assert.Equal(98765L, fv.GetInt1D(outInt, 0));
        Assert.Equal("beta-method", fv.GetStr1D(outStr, 0));
    }

    [Fact]
    public void FrameBinding_DiscardParamAndPreResolvedArgSlots_SuppressesMirroringAndAvoidsNameIndexBuild()
    {
        const int liveArgSlot = 1240;
        const int outSlot = 1241;

        ImmutableArray<VariableSlotDescriptor> statics =
        [
            new(liveArgSlot, "ARG@LIVE_CALLEE", VariableValueKind.Int, VariableScopeKind.FunctionStatic, [10]),
            new(outSlot, "FB_OUT", VariableValueKind.Int, VariableScopeKind.GlobalDim, [4]),
        ];

        ImmutableArray<Instruction> insns =
        [
            // Function 0: CALLER
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 999L),
            Instruction.Reg4(OpCode.Call, a: 0, b: 0, c: 0, d: 1, immediate: 1,
                aux: BytecodeAbi.PackUserCallAux([CallArgTag.Int], expectsStringReturn: false, isMethodCall: false)),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 0, wideImmediate: 321L),
            Instruction.Reg4(OpCode.Call, a: 0, b: 0, c: 0, d: 1, immediate: 2,
                aux: BytecodeAbi.PackUserCallAux([CallArgTag.Int], expectsStringReturn: false, isMethodCall: false)),
            Instruction.Simple(OpCode.ReturnVoid),

            // Function 1: DISCARD_CALLEE (dead ARG:0 parameter with RegisterOrSlotIndex == -1, ARG slot pruned)
            Instruction.Simple(OpCode.ReturnVoid),

            // Function 2: LIVE_CALLEE (pre-resolved ArgSlotId avoids module name index lookup, mirrors positional arg)
            MakeStatic1DImm(OpCode.LoadStaticInt1DImm, 0, 0, liveArgSlot),
            MakeStatic1DImm(OpCode.StoreStaticInt1DImm, 0, 0, outSlot),
            Instruction.Simple(OpCode.ReturnVoid),
        ];

        var fnCaller = new FunctionDescriptor(0, "CALLER", 0, 5, 4, 1, false, null, EventDirectiveFlags.None, [], []);
        var fnDiscard = new FunctionDescriptor(
            1,
            "DISCARD_CALLEE",
            5,
            1,
            1,
            1,
            false,
            null,
            EventDirectiveFlags.None,
            [new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, IsByRef: false, RegisterOrSlotIndex: -1)],
            [])
        {
            ArgSlotId = -1,
            ArgsSlotId = -1,
            ArgfSlotId = -1,
        };
        var fnLive = new FunctionDescriptor(2, "LIVE_CALLEE", 6, 3, 2, 1, false, null, EventDirectiveFlags.None, [], [])
        {
            ArgSlotId = liveArgSlot,
        };

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 3, 0, 0, (uint)statics.Length),
            ModuleFlags = BytecodeModuleFlags.PrunedDefaultFunctionStatics | BytecodeModuleFlags.IsReleaseBuild,
            Instructions = insns,
            Functions = [fnCaller, fnDiscard, fnLive],
            StaticVariables = statics,
        };

        using var engine = new EmueraEngine(module, new CompilerMemoryVfs(), RuntimeOptions.Default);
        engine.PushEntryFrame(fnCaller);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.Completed, engine.Status);
        Assert.False(module.HasStaticNameIndex);
        Assert.False(engine.FastVariables!.TryResolveLocalSlot("ARG@DISCARD_CALLEE", out _));
        Assert.Equal(321L, engine.FastVariables.GetInt1D(outSlot, 0));
    }

    [Fact]
    public void SourceLocation_ReleaseHeaderFallback_PopulatesFileLineAndStackTrace()
    {
        var sourceMap = new SourceMap(
            [
                new SourceFileEntry(0, "ERB/ALPHA.ERB", "ALPHA.ERB"),
                new SourceFileEntry(1, "ERB/BETA.ERB", "BETA.ERB"),
            ],
            []);

        ImmutableArray<Instruction> insns =
        [
            // Function 0: ALPHA calls BETA
            Instruction.Reg4(OpCode.Call, a: 0, b: 0, c: 0, d: 0, immediate: 1,
                aux: BytecodeAbi.PackUserCallAux([], expectsStringReturn: false, isMethodCall: false)),
            Instruction.Simple(OpCode.ReturnVoid),

            // Function 1: BETA suspends on WaitInput
            Instruction.Simple(OpCode.WaitInput, aux: (ushort)InputRequestKind.IntValue),
            Instruction.Simple(OpCode.ReturnVoid),
        ];

        var fnAlpha = new FunctionDescriptor(0, "ALPHA", 0, 2, 2, 1, false, null, EventDirectiveFlags.None, [], [])
        {
            HeaderFileId = 0,
            HeaderLineNo = 12,
        };
        var fnBeta = new FunctionDescriptor(1, "BETA", 2, 2, 2, 1, false, null, EventDirectiveFlags.None, [], [])
        {
            HeaderFileId = 1,
            HeaderLineNo = 47,
        };

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, 2, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.IsReleaseBuild,
            Instructions = insns,
            Functions = [fnAlpha, fnBeta],
            SourceMap = sourceMap,
        };

        using var engine = new EmueraEngine(module, new CompilerMemoryVfs(), RuntimeOptions.Default);
        engine.DynamicEvaluator = new RuntimeDynamicCompiler(module);
        engine.PushEntryFrame(fnAlpha);
        StepUntilNotRunning(engine);

        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
        IReadOnlyList<SourceLocation> trace = engine.GetSourceStackTrace();
        Assert.Equal(2, trace.Count);
        Assert.Equal("BETA.ERB", trace[0].DisplayName);
        Assert.Equal(47, trace[0].LineNo);
        Assert.Equal("ALPHA.ERB", trace[1].DisplayName);
        Assert.Equal(12, trace[1].LineNo);

        CallFrame active = engine.InternalCallStack[^1];
        Assert.Equal("BETA.ERB", engine.ActiveDynamicEvaluator.GetVariableStr(engine, active, "__FILE__"));
        Assert.Equal(47L, engine.ActiveDynamicEvaluator.GetVariableInt(engine, active, "__LINE__"));
    }

    [Fact]
    public void SymbolHydration_VirtualPrunedFunctionStatics_SupportsLazyReadWriteCellExistsAndByRef()
    {
        const string erb = """
@WORK
WAIT
RETURN
""";
        CompilationResult compiled = new ErbProjectCompiler(CompilerOptions.Default)
            .CompileProject(new CompilerMemoryVfs().AddFile("ERB/WORK.ERB", erb), throwOnError: true);
        BytecodeModule raw = compiled.Module;

        ImmutableArray<VariableSlotDescriptor> prunedStatics =
        [
            .. raw.StaticVariables.Where(static v =>
                !v.Name.EndsWith("@WORK", StringComparison.OrdinalIgnoreCase)),
        ];

        var prunedModule = new BytecodeModule
        {
            Header = raw.Header with { StaticVariableCount = (uint)prunedStatics.Length },
            ModuleFlags = BytecodeModuleFlags.PrunedDefaultFunctionStatics,
            DefaultFunctionStaticSizes = new FunctionStaticDefaultSizes(100, 20, 50, 10, 10, 10),
            CompilerOptions = raw.CompilerOptions,
            ReplaceConfig = raw.ReplaceConfig,
            Instructions = raw.Instructions,
            IntConstants = raw.IntConstants,
            StringConstants = raw.StringConstants,
            Functions = raw.Functions,
            EventGroups = raw.EventGroups,
            StaticVariables = prunedStatics,
            DefinedMacros = raw.DefinedMacros,
            SourceMap = raw.SourceMap,
        };

        using var engine = new EmueraEngine(prunedModule, new CompilerMemoryVfs(), RuntimeOptions.Default);
        var rdc = new RuntimeDynamicCompiler(prunedModule);
        engine.DynamicEvaluator = rdc;

        FunctionDescriptor fnWork = prunedModule.Functions.Single(static f => f.Name == "WORK");
        engine.PushEntryFrame(fnWork);
        StepUntilNotRunning(engine);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        CallFrame active = engine.InternalCallStack[^1];
        VariableStore fv = engine.FastVariables!;

        // 1. Read-only dynamic StrForm & VariableCellExists do NOT materialize/allocate pruned slots
        Assert.Equal("0|", rdc.EvaluateStrForm(engine, active, "{LOCAL:3}|%ARGS:2%"));
        Assert.Equal(1L, rdc.VariableCellExists(engine, active, "LOCAL:99", 1L));
        Assert.Equal(0L, rdc.VariableCellExists(engine, active, "LOCAL:100", 1L));
        Assert.Equal(1L, rdc.VariableCellExists(engine, active, "ARGS:9", 1L));
        Assert.Equal(0L, rdc.VariableCellExists(engine, active, "ARGS:10", 1L));
        Assert.False(fv.TryResolveExistingSlot("LOCAL@WORK", out _));
        Assert.False(fv.TryResolveExistingSlot("ARGS@WORK", out _));

        // 2. Out-of-bounds read and write throw without provisioning slots
        Assert.Throws<IndexOutOfRangeException>(() => rdc.EvaluateIntExpression(engine, active, "LOCAL:100"));
        Assert.Throws<IndexOutOfRangeException>(() => rdc.SetVariableStr(engine, active, "LOCALS:20", "bad"));
        Assert.False(fv.TryResolveExistingSlot("LOCAL@WORK", out _));
        Assert.False(fv.TryResolveExistingSlot("LOCALS@WORK", out _));

        // 3. Writes lazily provision slots and subsequent reads observe written values
        rdc.SetVariableInt(engine, active, "LOCAL:3", 42L);
        rdc.SetVariableStr(engine, active, "ARGS:2", "hi");
        Assert.True(fv.TryResolveExistingSlot("LOCAL@WORK", out _));
        Assert.True(fv.TryResolveExistingSlot("ARGS@WORK", out _));
        Assert.Equal("42|hi", rdc.EvaluateStrForm(engine, active, "{LOCAL:3}|%ARGS:2%"));

        // 4. ByRef call on still-pruned ARG lazily provisions via EncodeRuntimeByRef instead of packing SlotId=-1
        Assert.False(fv.TryResolveExistingSlot("ARG@WORK", out _));
        Assert.Equal(0L, rdc.EvaluateIntExpression(engine, active, "FINDELEMENT(ARG, 0)"));
        Assert.True(fv.TryResolveExistingSlot("ARG@WORK", out _));

        // 5. DefaultFunctionStaticSizes.Local == 0 suppresses virtual LOCAL synthesis
        var zeroLocalModule = new BytecodeModule
        {
            Header = prunedModule.Header,
            ModuleFlags = BytecodeModuleFlags.PrunedDefaultFunctionStatics,
            DefaultFunctionStaticSizes = new FunctionStaticDefaultSizes(0, 20, 50, 10, 10, 10),
            CompilerOptions = prunedModule.CompilerOptions,
            ReplaceConfig = prunedModule.ReplaceConfig,
            Instructions = prunedModule.Instructions,
            IntConstants = prunedModule.IntConstants,
            StringConstants = prunedModule.StringConstants,
            Functions = prunedModule.Functions,
            EventGroups = prunedModule.EventGroups,
            StaticVariables = prunedModule.StaticVariables,
            DefinedMacros = prunedModule.DefinedMacros,
            SourceMap = prunedModule.SourceMap,
        };
        using var zeroEngine = new EmueraEngine(zeroLocalModule, new CompilerMemoryVfs(), RuntimeOptions.Default);
        var zeroRdc = new RuntimeDynamicCompiler(zeroLocalModule);
        zeroEngine.PushEntryFrame(zeroLocalModule.Functions.Single(static f => f.Name == "WORK"));
        StepUntilNotRunning(zeroEngine);
        Assert.Equal(0L, zeroRdc.VariableCellExists(zeroEngine, zeroEngine.InternalCallStack[^1], "LOCAL:0", 1L));
    }

    [Fact]
    public void OptimizerLocales_PreserveDynamicSyntaxKeys_AndProvideDisambiguatedOptKeys()
    {
        HyperaLocalizer localizer = HyperaLocalizer.Default;
        foreach (string locale in new[] { "en", "ja", "zh-CN" })
        {
            Assert.True(localizer.TryGetTemplate("diag.ERA1901", locale, out string dynInt));
            Assert.True(localizer.TryGetTemplate("diag.ERA1902", locale, out string dynStr));
            Assert.Contains("{0}", dynInt);
            Assert.Contains("{0}", dynStr);
            Assert.DoesNotContain("AdceElideBoundsChecks", dynInt);
            Assert.DoesNotContain("ForceDiscardDeadArgParams", dynStr);

            string optAdce = localizer.Format("diag.opt.ERA1901", locale, fallbackTemplate: null, "7", "3");
            Assert.Contains("7", optAdce);
            Assert.Contains("3", optAdce);
            Assert.Contains("AdceElideBoundsChecks", optAdce);

            string optSkip = localizer.Format("diag.opt.ERA1902", locale, fallbackTemplate: null, "2", "MY_FUNC");
            Assert.Contains("2", optSkip);
            Assert.Contains("MY_FUNC", optSkip);
            Assert.Contains("ForceDiscardDeadArgParams", optSkip);

            string optPin = localizer.Format("diag.opt.ERA1902.pinned", locale, fallbackTemplate: null, "4", "TARGET_FN");
            Assert.Contains("4", optPin);
            Assert.Contains("TARGET_FN", optPin);
        }
    }
}
