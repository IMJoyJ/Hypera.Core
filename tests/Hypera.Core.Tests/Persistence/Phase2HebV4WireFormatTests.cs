using System.Buffers.Binary;
using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class Phase2HebV4WireFormatTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RoundTrip_All17NewOpcodes_WideLoadIntImm_PcRelBranches_AndZeroOpcodeExtensions(bool compact)
    {
        BytecodeAbi.PackInt32ToRegs(0, out ushort idx0Lo, out ushort idx0Hi);
        BytecodeAbi.PackInt32ToRegs(70_005, out ushort bigIdxLo, out ushort bigIdxHi);
        BytecodeAbi.PackInt32ToRegs(-123_456, out ushort negImmLo, out ushort negImmHi);

        var insns = new List<Instruction>
        {
            // LoadIntImm edge values (0, small, negative, 64-bit extremes, wide register, non-zero aux)
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 0, 0L),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 1, 1L),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 2, -1L),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 3, -64L),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 4, long.MinValue),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 5, long.MaxValue),
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 300, 0x0123_4567_89AB_CDEFL, aux: 0x0201),

            // 1..4: AddIntImm, SubIntImm (Aux=0 & 1), MulIntImm, CmpIntImm
            Instruction.Reg2(OpCode.AddIntImm, 1, 2, immediate: 42),
            Instruction.Reg2(OpCode.SubIntImm, 2, 1, immediate: -7, aux: 0),
            Instruction.Reg2(OpCode.SubIntImm, 3, 2, immediate: 1000, aux: 1),
            Instruction.Reg2(OpCode.MulIntImm, 4, 3, immediate: 100_000),
            Instruction.Reg2(OpCode.CmpIntImm, 5, 4, immediate: -500, aux: (ushort)CmpPredicate.Le),

            // 5..8: Chara 1D Imm load/store (explicit Reg & implicit Target/Master/Player/Assi)
            Instruction.Reg3(OpCode.LoadCharaInt1DImm, 1, 0, 12, immediate: 2, aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Reg)),
            Instruction.Reg3(OpCode.StoreCharaInt1DImm, 1, 0, 300, immediate: 2, aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Target)),
            Instruction.Reg3(OpCode.LoadCharaStr1DImm, 1, 0, 5, immediate: 3, aux: BytecodeAbi.PackCharaAux(1, ImplicitCharaKind.Master)),
            Instruction.Reg3(OpCode.StoreCharaStr1DImm, 1, 0, 7, immediate: 3, aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Assi)),

            // 9: FormatStr1 (both build-to-register and direct print)
            new Instruction(
                OpCode.FormatStr1,
                BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Int, directPrint: false, FormatStr1PrintKind.Print),
                A: 2,
                B: 1,
                C: 6,
                D: 0,
                Immediate: 0),
            new Instruction(
                OpCode.FormatStr1,
                BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, directPrint: true, FormatStr1PrintKind.PrintLine),
                A: 0,
                B: 2,
                C: 4,
                D: (ushort)(PrintModifierFlags.DefaultColor | PrintModifierFlags.PlainText),
                Immediate: 1),
            new Instruction(
                OpCode.FormatStr1,
                BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Real, directPrint: true, FormatStr1PrintKind.HtmlPrint),
                A: 0,
                B: 3,
                C: 0,
                D: (ushort)PrintModifierFlags.HtmlNoNewLine,
                Immediate: 2),

            // 10: AddStoreStaticInt1DImm (module static with keep + wide index, frame local with discard + negative delta)
            new Instruction(
                OpCode.AddStoreStaticInt1DImm,
                BytecodeAbi.PackAddStoreAux(VariableSlotOrigin.ModuleStatic, isPrefix: true, discardDst: false),
                A: 4,
                B: unchecked((ushort)(short)15),
                C: bigIdxLo,
                D: bigIdxHi,
                Immediate: 0),
            new Instruction(
                OpCode.AddStoreStaticInt1DImm,
                BytecodeAbi.PackAddStoreAux(VariableSlotOrigin.FrameLocal, isPrefix: false, discardDst: true),
                A: 0,
                B: unchecked((ushort)(short)-1),
                C: idx0Lo,
                D: idx0Hi,
                Immediate: 0),

            // 11: StoreCharaInt1DImmVal (explicit chara reg & implicit Player, negative s16 value)
            Instruction.Reg3(
                OpCode.StoreCharaInt1DImmVal,
                0,
                unchecked((ushort)(short)-321),
                44,
                immediate: 2,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Reg)),
            Instruction.Reg3(
                OpCode.StoreCharaInt1DImmVal,
                0,
                unchecked((ushort)(short)999),
                512,
                immediate: 2,
                aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Player)),

            // 12..15: Load/Store Static Int/Str 1DImm
            new Instruction(OpCode.LoadStaticInt1DImm, (ushort)VariableSlotOrigin.ModuleStatic, 1, 0, bigIdxLo, bigIdxHi, 0),
            new Instruction(OpCode.StoreStaticInt1DImm, (ushort)VariableSlotOrigin.FrameLocal, 1, 0, idx0Lo, idx0Hi, 0),
            new Instruction(OpCode.LoadStaticStr1DImm, (ushort)VariableSlotOrigin.ModuleStatic, 1, 0, idx0Lo, idx0Hi, 1),
            new Instruction(OpCode.StoreStaticStr1DImm, (ushort)VariableSlotOrigin.ModuleStatic, 1, 0, idx0Lo, idx0Hi, 1),

            // Zero-opcode Aux extensions: existing chara ops with implicit chara, StrFormImplicitBeginBit, Print ConstString/FromStrForm
            Instruction.Reg3(OpCode.LoadCharaInt1D, 1, 0, 2, immediate: 2, aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Target)),
            Instruction.Reg1(OpCode.StrFormAppendInt, 1, aux: BytecodeAbi.StrFormImplicitBeginBit),
            Instruction.Simple(OpCode.PrintLine, immediate: 0, aux: (ushort)PrintModifierFlags.FromStrForm),
            Instruction.Simple(OpCode.Print, immediate: 2, aux: (ushort)(PrintModifierFlags.ConstString | PrintModifierFlags.DefaultColor)),
            Instruction.Simple(OpCode.HtmlPrint, immediate: 2, aux: (ushort)(PrintModifierFlags.ConstString | PrintModifierFlags.HtmlNoNewLine)),

            // 16..17: JumpIfCmpInt (forward) & JumpIfCmpImm (backward) + Jump + BeginDebugGuard + ReturnInt/Str Aux=1
            Instruction.Reg2(OpCode.JumpIfCmpInt, 1, 2, immediate: 35, aux: (ushort)CmpPredicate.Gt),
            Instruction.Reg3(OpCode.JumpIfCmpImm, 1, negImmLo, negImmHi, immediate: 7, aux: (ushort)CmpPredicate.Ne),
            Instruction.Simple(OpCode.BeginDebugGuard, immediate: 36),
            Instruction.Simple(OpCode.ReturnInt, immediate: -77, aux: 1),
            Instruction.Simple(OpCode.ReturnStr, immediate: 2, aux: 1),
            Instruction.Simple(OpCode.ReturnVoid),
        };

        var smBuilder = new SourceMapBuilder();
        int f0 = smBuilder.GetOrAddFile("erb/Main.erb");
        int f1 = smBuilder.GetOrAddFile("erb/Sub/Helper.erb", "CustomHelperLabel");
        smBuilder.AddMapping(0, f0, 10);
        smBuilder.AddMapping(12, f1, 25);
        smBuilder.AddMapping(24, f0, 15); // negative fileId and lineNo deltas

        var fn = new FunctionDescriptor(
            FunctionId: 0,
            Name: "SUPER_TEST",
            EntryPc: 0,
            InstructionCount: insns.Count,
            IntRegisterCount: 301,
            StrRegisterCount: 4,
            IsMethodFunction: false,
            MethodReturnKind: null,
            EventFlags: EventDirectiveFlags.None,
            Parameters:
            [
                new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, false, 0, true, 123L, null),
                new FunctionParameterDescriptor("ARG:1", VariableValueKind.Int, false, -1), // ParamBindKind.Discard
            ],
            LocalVariables:
            [
                new VariableSlotDescriptor(0, "DYN_I", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [8]),
            ])
        {
            HeaderFileId = f0,
            HeaderLineNo = 1,
            ArgSlotId = 0,
            ArgsSlotId = 1,
            ArgfSlotId = -1,
        };

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Count, 1, 1, 3, 4),
            ModuleFlags = (compact ? BytecodeModuleFlags.CompactAosInstructions : BytecodeModuleFlags.None)
                | BytecodeModuleFlags.HasLineSourceMap
                | BytecodeModuleFlags.IsOptimized,
            CompilerOptions = CompilerOptions.Default with { CompactInstructions = compact },
            Instructions = [.. insns],
            IntConstants = [BitConverter.DoubleToInt64Bits(3.5)],
            StringConstants = ["Value=!", "Tag=[]", "plain"],
            Functions = [fn],
            StaticVariables =
            [
                new VariableSlotDescriptor(0, "ARG@SUPER_TEST", VariableValueKind.Int, VariableScopeKind.FunctionStatic, [100_000]),
                new VariableSlotDescriptor(1, "ARGS@SUPER_TEST", VariableValueKind.Str, VariableScopeKind.FunctionStatic, [100]),
                new VariableSlotDescriptor(2, "BASE", VariableValueKind.Int, VariableScopeKind.CharacterDim, [1000], IsCharaData: true),
                new VariableSlotDescriptor(3, "CSTR", VariableValueKind.Str, VariableScopeKind.CharacterDim, [100], IsCharaData: true),
            ],
            SourceMap = smBuilder.Build(),
            DefaultFunctionStaticSizes = new FunctionStaticDefaultSizes(500, 50, 200, 20, 0, 10),
        };

        Assert.Equal(5, BytecodeModuleHeader.CurrentVersion);
        byte[] raw = BytecodeSerializer.Serialize(module);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(raw, BytecodeReadOptions.Default, verify: true);

        Assert.Equal((ushort)5, loaded.Header.Version);
        Assert.Equal(compact, loaded.ModuleFlags.HasFlag(BytecodeModuleFlags.CompactAosInstructions));
        Assert.Equal(module.ModuleFlags, loaded.ModuleFlags);
        Assert.Equal((ushort)module.ModuleFlags, loaded.Header.Flags);
        Assert.Equal(module.DefaultFunctionStaticSizes, loaded.DefaultFunctionStaticSizes);
        Assert.Equal<Instruction>(module.Instructions, loaded.Instructions);
        Assert.Equal<long>(module.IntConstants, loaded.IntConstants);
        Assert.Equal<string>(module.StringConstants, loaded.StringConstants);
        Assert.Equal(fn.HeaderFileId, loaded.Functions[0].HeaderFileId);
        Assert.Equal(fn.HeaderLineNo, loaded.Functions[0].HeaderLineNo);
        Assert.Equal(fn.ArgSlotId, loaded.Functions[0].ArgSlotId);
        Assert.Equal(fn.ArgsSlotId, loaded.Functions[0].ArgsSlotId);
        Assert.Equal(fn.ArgfSlotId, loaded.Functions[0].ArgfSlotId);
        Assert.Equal(-1, loaded.Functions[0].Parameters[1].RegisterOrSlotIndex);

        // SourceMap files (derived vs custom DisplayName) & SoA delta+ZigZag runs
        Assert.Equal("Main.erb", loaded.SourceMap.Files[0].DisplayName);
        Assert.Equal("CustomHelperLabel", loaded.SourceMap.Files[1].DisplayName);
        Assert.Equal(3, loaded.SourceMap.Runs.Count);
        Assert.Equal(new SourceMapRun(0, f0, 10), loaded.SourceMap.Runs[0]);
        Assert.Equal(new SourceMapRun(12, f1, 25), loaded.SourceMap.Runs[1]);
        Assert.Equal(new SourceMapRun(24, f0, 15), loaded.SourceMap.Runs[2]);

        // Canonical re-serialization is byte-identical
        byte[] reserialized = BytecodeSerializer.Serialize(loaded);
        Assert.Equal(raw, reserialized);
    }

    [Fact]
    public void MetaV4NoDup_PreservesIcfSharedBodies_PrivateDimConst_EventSharedSlots_SymbolInterning_AndReleaseSourceMap()
    {
        var smBuilder = new SourceMapBuilder();
        int f0 = smBuilder.GetOrAddFile("erb/EventsA.erb");
        int f1 = smBuilder.GetOrAddFile("erb/EventsB.erb");
        int f2 = smBuilder.GetOrAddFile("erb/Common.erb");
        smBuilder.AddMapping(0, f0, 10);
        smBuilder.AddMapping(2, f2, 40);

        var sharedEventLocal = new VariableSlotDescriptor(0, "LOCAL@EVENTFIRST", VariableValueKind.Int, VariableScopeKind.FunctionStatic, [1000]);
        var privStatic = new VariableSlotDescriptor(1, "CACHE@COMMON_A", VariableValueKind.Int, VariableScopeKind.FunctionStatic, [16], DefaultIntValues: [7L, 9L]);
        var literalAtVar = new VariableSlotDescriptor(2, "ORPHAN@NO_SUCH_FUNC", VariableValueKind.Str, VariableScopeKind.GlobalDim, [4], DefaultStrValues: ["abc"]);
        var privConstInt = new VariableSlotDescriptor(3, "MY_CONST", VariableValueKind.Int, VariableScopeKind.Constant, [1], IsConst: true, DefaultIntValues: [42L]);
        var privConstStr = new VariableSlotDescriptor(4, "MY_SCONST", VariableValueKind.Str, VariableScopeKind.Constant, [2], IsConst: true, DefaultStrValues: ["x", "y"]);

        var event1 = new FunctionDescriptor(
            0, "EVENTFIRST", EntryPc: 0, InstructionCount: 2, IntRegisterCount: 2, StrRegisterCount: 1,
            IsMethodFunction: false, MethodReturnKind: null, EventFlags: EventDirectiveFlags.Pri,
            Parameters: [new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, false, -1)],
            LocalVariables: [sharedEventLocal])
        {
            HeaderFileId = f0,
            HeaderLineNo = 5,
        };

        var event2 = new FunctionDescriptor(
            1, "EVENTFIRST", EntryPc: 0, InstructionCount: 2, IntRegisterCount: 3, StrRegisterCount: 1,
            IsMethodFunction: false, MethodReturnKind: null, EventFlags: EventDirectiveFlags.Later,
            Parameters: [new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, false, -1)],
            LocalVariables: [sharedEventLocal with { Name = "LOCAL" }]) // short-name form matching shared static slot
        {
            HeaderFileId = f1,
            HeaderLineNo = 18,
        };

        var commonA = new FunctionDescriptor(
            2, "COMMON_A", EntryPc: 2, InstructionCount: 2, IntRegisterCount: 4, StrRegisterCount: 2,
            IsMethodFunction: true, MethodReturnKind: VariableValueKind.Int, EventFlags: EventDirectiveFlags.None,
            Parameters: [new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, false, 0, HasDefaultValue: true, DefaultIntValue: 0L)],
            LocalVariables:
            [
                new VariableSlotDescriptor(0, "TMP", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [1]),
                privStatic with { Name = "CACHE" },
                privStatic with { Name = "CACHE" }, // intentional duplicate to verify deduplication
                privConstInt,
                privConstStr,
            ])
        {
            HeaderFileId = f2,
            HeaderLineNo = 30,
        };

        // ICF alias of COMMON_A with distinct HeaderLineNo
        var commonB = new FunctionDescriptor(
            3, "COMMON_B", EntryPc: 2, InstructionCount: 2, IntRegisterCount: 4, StrRegisterCount: 2,
            IsMethodFunction: true, MethodReturnKind: VariableValueKind.Int, EventFlags: EventDirectiveFlags.None,
            Parameters: [new FunctionParameterDescriptor("ARG:0", VariableValueKind.Int, false, 0)],
            LocalVariables:
            [
                new VariableSlotDescriptor(0, "TMP", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [1]),
            ])
        {
            HeaderFileId = f2,
            HeaderLineNo = 99,
        };

        var module = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(4, 4, 0, 0, 3),
            ModuleFlags = BytecodeModuleFlags.IsReleaseBuild
                | BytecodeModuleFlags.CompactAosInstructions
                | BytecodeModuleFlags.HasMergedFunctions
                | BytecodeModuleFlags.PrunedDefaultFunctionStatics
                | BytecodeModuleFlags.IsOptimized,
            CompilerOptions = CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.Release },
            Instructions =
            [
                Instruction.FromWideImmediate(OpCode.LoadIntImm, 0, 1L),
                Instruction.Simple(OpCode.ReturnVoid),
                Instruction.FromWideImmediate(OpCode.LoadIntImm, 0, 99L),
                Instruction.Reg1(OpCode.ReturnInt, 0),
            ],
            Functions = [event1, event2, commonA, commonB],
            StaticVariables = [sharedEventLocal, privStatic, literalAtVar],
            EventGroups =
            [
                new EventFunctionGroup("EVENTFIRST",
                [
                    new EventHandlerEntry(0, EventDirectiveFlags.Pri, 0),
                    new EventHandlerEntry(1, EventDirectiveFlags.Later, 1),
                ]),
            ],
            DefinedMacros = ["MACRO_B", "MACRO_A"],
            DefinedMacroBodies = ["2", "1"],
            SourceMap = smBuilder.Build(),
            DefaultFunctionStaticSizes = new FunctionStaticDefaultSizes(1000, 100, 1000, 100, 0, 0),
        };

        byte[] raw = BytecodeSerializer.Serialize(module);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(raw, BytecodeReadOptions.Default, verify: true);

        // Release mode omits SourceMap.Runs while retaining Files & per-function HeaderFileId/HeaderLineNo
        Assert.False(loaded.ModuleFlags.HasFlag(BytecodeModuleFlags.HasLineSourceMap));
        Assert.Empty(loaded.SourceMap.Runs);
        Assert.Equal(3, loaded.SourceMap.Files.Count);
        Assert.Equal((f0, 5), (loaded.Functions[0].HeaderFileId, loaded.Functions[0].HeaderLineNo));
        Assert.Equal((f1, 18), (loaded.Functions[1].HeaderFileId, loaded.Functions[1].HeaderLineNo));
        Assert.Equal((f2, 30), (loaded.Functions[2].HeaderFileId, loaded.Functions[2].HeaderLineNo));
        Assert.Equal((f2, 99), (loaded.Functions[3].HeaderFileId, loaded.Functions[3].HeaderLineNo));

        // ICF shared EntryPc & InstructionCount preserved
        Assert.Equal(0, loaded.Functions[1].EntryPc);
        Assert.Equal(2, loaded.Functions[1].InstructionCount);
        Assert.Equal(2, loaded.Functions[3].EntryPc);
        Assert.Equal(2, loaded.Functions[3].InstructionCount);

        // Short symbol table interning shares identical string reference for repeated "ARG:0"
        Assert.Same(loaded.Functions[0].Parameters[0].Name, loaded.Functions[1].Parameters[0].Name);
        Assert.Same(loaded.Functions[0].Parameters[0].Name, loaded.Functions[2].Parameters[0].Name);
        Assert.Same(loaded.Functions[0].Parameters[0].Name, loaded.Functions[3].Parameters[0].Name);

        // PREFIX@FUNCNAME splitting and literal fallback preserve exact static names
        Assert.Equal("LOCAL@EVENTFIRST", loaded.StaticVariables[0].Name);
        Assert.Equal("CACHE@COMMON_A", loaded.StaticVariables[1].Name);
        Assert.Equal("ORPHAN@NO_SUCH_FUNC", loaded.StaticVariables[2].Name);
        Assert.Equal<string>(["abc"], loaded.StaticVariables[2].DefaultStrValues);

        // Multi-FunctionId #EVENT handlers both retain shared LOCAL@EVENTFIRST visibility
        Assert.Single(loaded.Functions[0].LocalVariables);
        Assert.Same(loaded.StaticVariables[0], loaded.Functions[0].LocalVariables[0]);
        Assert.Single(loaded.Functions[1].LocalVariables);
        Assert.Equal(0, loaded.Functions[1].LocalVariables[0].SlotId);
        Assert.Equal("LOCAL", loaded.Functions[1].LocalVariables[0].Name);

        // Private #DIM CONST preserved & duplicate private FunctionStatic deduplicated (4 entries: TMP, MY_CONST, MY_SCONST, CACHE)
        ImmutableArray<VariableSlotDescriptor> commonLocals = loaded.Functions[2].LocalVariables;
        Assert.Equal(4, commonLocals.Length);
        Assert.Contains(commonLocals, static v => v.Name == "MY_CONST" && v.Scope == VariableScopeKind.Constant && v.IsConst && v.DefaultIntValues is [42L]);
        Assert.Contains(commonLocals, static v => v.Name == "MY_SCONST" && v.Scope == VariableScopeKind.Constant && v.IsConst && v.DefaultStrValues is ["x", "y"]);
        Assert.Equal(1, commonLocals.Count(static v => v.Name == "CACHE" && v.Scope == VariableScopeKind.FunctionStatic && v.SlotId == 1));

        // Deterministic macro order and identical SHA-256 fingerprint before/after round-trip
        Assert.Equal<string>(["MACRO_B", "MACRO_A"], loaded.DefinedMacros);
        Assert.Equal(
            SaveStateGameIdentity.ComputeModuleFingerprint(module),
            SaveStateGameIdentity.ComputeModuleFingerprint(loaded));
    }

    [Fact]
    public void MalformedHeaders_V3FriendlyError_UnknownFlags_InvalidDenseOp_Truncation_TrailingGarbage_AndBombsRejected()
    {
        int callbackCount = 0;
        var approvingOpts = new BytecodeReadOptions
        {
            SoftLimitApprovalCallback = _ => { callbackCount++; return true; },
        };

        // 1. Friendly error on a legacy header
        byte[] v3 = BytecodeSerializer.Serialize(BytecodeModule.Empty);
        BinaryPrimitives.WriteUInt16LittleEndian(v3.AsSpan(4, 2), 3);
        var v3Ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(v3, approvingOpts));
        Assert.Contains("3", v3Ex.Message, StringComparison.Ordinal);
        Assert.Contains("5", v3Ex.Message, StringComparison.Ordinal);
        Assert.Contains("repackage", v3Ex.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Hard reject unknown Flags bits 8..15 in TryRead, Deserialize, Serialize, and Verify
        foreach (ushort badBit in new ushort[] { 0x0100, 0x0800, 0x8000, 0xFF00 })
        {
            byte[] badFlags = BytecodeSerializer.Serialize(BytecodeModule.Empty);
            BinaryPrimitives.WriteUInt16LittleEndian(badFlags.AsSpan(6, 2), badBit);
            Assert.False(BytecodeModuleHeader.TryRead(badFlags, out _));
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(badFlags, approvingOpts));

            var badModule = new BytecodeModule
            {
                Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0, flags: badBit),
            };
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(badModule));
            Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badModule));
        }

        // Build a compact 2-instruction module and locate the AoS-Compact section offset directly.
        var sample = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, 1, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.CompactAosInstructions,
            Instructions =
            [
                Instruction.FromWideImmediate(OpCode.LoadIntImm, 0, 7L),
                Instruction.Simple(OpCode.ReturnVoid),
            ],
            Functions = [MakeFunc(0, "F", 0, 2, 1, 0)],
        };
        byte[] sampleBytes = BytecodeSerializer.Serialize(sample);
        int compactHeaderOffset = FindCompactHeaderOffset(sampleBytes, expectedDenseCount: 2, (ushort)OpCode.LoadIntImm, (ushort)OpCode.ReturnVoid);

        // 3. Invalid denseToOp entry (removed dead OpCode 0x002E UnsignedShiftRight and unknown 0xDEAD)
        foreach (ushort invalidOp in new ushort[] { 0x002E, 0x0100, 0xDEAD })
        {
            byte[] mutated = [.. sampleBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(mutated.AsSpan(compactHeaderOffset + 1, 2), invalidOp);
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(mutated, approvingOpts));
        }

        // 4. Bomb sectionByteLength (< InstructionCount * 2)
        int secLenOffset = compactHeaderOffset + 1 + 2 * 2;
        byte originalSecLen = sampleBytes[secLenOffset];
        Assert.True(originalSecLen >= 4 && originalSecLen < 0x80);
        {
            byte[] tooSmall = [.. sampleBytes];
            tooSmall[secLenOffset] = 3; // < 2 * 2 = 4
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(tooSmall, approvingOpts));
        }

        // 5. Bomb sectionByteLength (> InstructionCount * 20)
        {
            byte[] tooLarge = [.. sampleBytes];
            tooLarge[secLenOffset] = 41; // > 2 * 20 = 40
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(tooLarge, approvingOpts));
        }

        // 6. Truncated AoS-Compact payload (declared length 1 byte shorter than actual instructions)
        {
            byte[] truncated = new byte[sampleBytes.Length - 1];
            Buffer.BlockCopy(sampleBytes, 0, truncated, 0, secLenOffset + originalSecLen);
            truncated[secLenOffset] = (byte)(originalSecLen - 1);
            Buffer.BlockCopy(sampleBytes, secLenOffset + 1 + originalSecLen, truncated, secLenOffset + originalSecLen, sampleBytes.Length - (secLenOffset + 1 + originalSecLen));
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(truncated, approvingOpts));
        }

        // 7. Trailing garbage byte inside AoS-Compact section
        {
            byte[] trailing = new byte[sampleBytes.Length + 1];
            int sectionEnd = secLenOffset + 1 + originalSecLen;
            Buffer.BlockCopy(sampleBytes, 0, trailing, 0, sectionEnd);
            trailing[secLenOffset] = (byte)(originalSecLen + 1);
            trailing[sectionEnd] = 0xAA;
            Buffer.BlockCopy(sampleBytes, sectionEnd, trailing, sectionEnd + 1, sampleBytes.Length - sectionEnd);
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(trailing, approvingOpts));
        }

        // 8. Truncated overall file
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(sampleBytes.AsSpan(0, sampleBytes.Length - 1), approvingOpts));

        // 9. SourceMap non-zero runCount when HasLineSourceMap flag is cleared
        {
            var withRuns = new BytecodeModule
            {
                Header = BytecodeModuleHeader.Create(1, 0, 0, 0, 0),
                ModuleFlags = BytecodeModuleFlags.HasLineSourceMap,
                Instructions = [Instruction.Simple(OpCode.ReturnVoid)],
                SourceMap = new SourceMap([new SourceFileEntry(0, "erb/a.erb", "a.erb")], [new SourceMapRun(0, 0, 1)]),
            };
            byte[] rawWithRuns = BytecodeSerializer.Serialize(withRuns);
            BinaryPrimitives.WriteUInt16LittleEndian(rawWithRuns.AsSpan(6, 2), 0); // clear HasLineSourceMap bit
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(rawWithRuns, approvingOpts));
        }

        // None of the hard structural errors may ever consult SoftLimitApprovalCallback!
        Assert.Equal(0, callbackCount);
    }

    [Fact]
    public void LargeModule_ParallelDecodeDeterminism_AndCompactSmallerThanAoS16()
    {
        const int InsnCount = 70_000; // Exceeds parallel decode threshold (65,536)
        const int FuncCount = 100;
        const int InsnsPerFunc = InsnCount / FuncCount;

        var insns = new Instruction[InsnCount];
        var funcs = new FunctionDescriptor[FuncCount];
        var smBuilder = new SourceMapBuilder();
        int f0 = smBuilder.GetOrAddFile("erb/Big0.erb");
        int f1 = smBuilder.GetOrAddFile("erb/Big1.erb");

        for (int f = 0; f < FuncCount; f++)
        {
            int start = f * InsnsPerFunc;
            for (int k = 0; k < InsnsPerFunc - 1; k++)
            {
                int pc = start + k;
                insns[pc] = (k & 3) switch
                {
                    0 => Instruction.FromWideImmediate(OpCode.LoadIntImm, (ushort)(k % 8), k - 50),
                    1 => Instruction.Reg2(OpCode.AddIntImm, (ushort)(k % 8), (ushort)((k + 1) % 8), immediate: k),
                    2 => Instruction.Reg2(OpCode.JumpIfCmpInt, 0, 1, immediate: start + InsnsPerFunc - 1, aux: (ushort)CmpPredicate.Eq),
                    _ => Instruction.Reg1(OpCode.LoadStrConst, 0, immediate: k % 64),
                };
            }

            insns[start + InsnsPerFunc - 1] = Instruction.Simple(OpCode.ReturnVoid);
            int fileId = (f & 1) == 0 ? f0 : f1;
            smBuilder.AddMapping(start, fileId, f * 10 + 1);
            funcs[f] = MakeFunc(f, $"FN_{f}", start, InsnsPerFunc, intRegs: 8, strRegs: 2) with
            {
                HeaderFileId = fileId,
                HeaderLineNo = f * 10 + 1,
            };
        }

        string[] strConsts = [.. Enumerable.Range(0, 64).Select(static i => $"str_const_{i}_日本語")];

        var compactModule = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(InsnCount, FuncCount, 0, (uint)strConsts.Length, 0),
            ModuleFlags = BytecodeModuleFlags.CompactAosInstructions | BytecodeModuleFlags.HasLineSourceMap | BytecodeModuleFlags.IsOptimized,
            Instructions = [.. insns],
            StringConstants = [.. strConsts],
            Functions = [.. funcs],
            SourceMap = smBuilder.Build(),
        };

        var flatModule = new BytecodeModule
        {
            Header = compactModule.Header,
            ModuleFlags = BytecodeModuleFlags.HasLineSourceMap,
            CompilerOptions = CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.DebugUnoptimized },
            Instructions = compactModule.Instructions,
            StringConstants = compactModule.StringConstants,
            Functions = compactModule.Functions,
            SourceMap = compactModule.SourceMap,
        };

        byte[] compactBytes = BytecodeSerializer.Serialize(compactModule);
        byte[] flatBytes = BytecodeSerializer.Serialize(flatModule);
        Assert.True(compactBytes.Length < flatBytes.Length / 2, $"Expected AoS-Compact ({compactBytes.Length}B) < half of AoS16 ({flatBytes.Length}B).");

        BytecodeModule singleThread = BytecodeSerializer.Deserialize(
            compactBytes,
            new BytecodeReadOptions { MaxDecodeParallelism = 1 },
            verify: true);
        BytecodeModule multiThread = BytecodeSerializer.Deserialize(
            compactBytes,
            new BytecodeReadOptions { MaxDecodeParallelism = 4 },
            verify: true);

        Assert.Equal<Instruction>(singleThread.Instructions, multiThread.Instructions);
        Assert.Equal<string>(singleThread.StringConstants, multiThread.StringConstants);
        Assert.Equal(singleThread.Functions.Length, multiThread.Functions.Length);
        for (int i = 0; i < FuncCount; i++)
        {
            Assert.Equal(singleThread.Functions[i].HeaderFileId, multiThread.Functions[i].HeaderFileId);
            Assert.Equal(singleThread.Functions[i].HeaderLineNo, multiThread.Functions[i].HeaderLineNo);
            Assert.Equal(singleThread.Functions[i].EntryPc, multiThread.Functions[i].EntryPc);
        }

        Assert.Equal(singleThread.SourceMap.Runs.Count, multiThread.SourceMap.Runs.Count);
        string fpOrig = SaveStateGameIdentity.ComputeModuleFingerprint(compactModule);
        string fp1 = SaveStateGameIdentity.ComputeModuleFingerprint(singleThread);
        string fp4 = SaveStateGameIdentity.ComputeModuleFingerprint(multiThread);
        Assert.Equal(fpOrig, fp1);
        Assert.Equal(fp1, fp4);

        // Also round-trip AoS16 flat module
        BytecodeModule loadedFlat = BytecodeSerializer.Deserialize(flatBytes, new BytecodeReadOptions { MaxDecodeParallelism = 1 }, verify: true);
        Assert.Equal<Instruction>(flatModule.Instructions, loadedFlat.Instructions);
    }

    [Fact]
    public void BytecodeVerifier_IcfSharedBodyCache_HitsValidAliases_AndRejectsInsufficientRegsOrMissingLocals()
    {
        // Shared body uses int reg 5 (requires >= 6), str reg 2 (requires >= 3), and frame-local slot 0.
        Instruction[] body =
        [
            Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 5, 42L),
            Instruction.Reg1(OpCode.LoadStrConst, a: 2, immediate: 0),
            Instruction.Reg1(OpCode.StoreStaticInt, a: 5, immediate: 0, aux: (ushort)VariableSlotOrigin.FrameLocal),
            Instruction.Simple(OpCode.ReturnVoid),
        ];
        var dynLocal = new VariableSlotDescriptor(0, "L", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [1]);

        var canonical = MakeFunc(0, "CANON", 0, body.Length, intRegs: 8, strRegs: 4, locals: [dynLocal]);
        var aliasExact = MakeFunc(1, "ALIAS_EXACT", 0, body.Length, intRegs: 6, strRegs: 3, locals: [dynLocal]);
        var aliasExtra = MakeFunc(2, "ALIAS_EXTRA", 0, body.Length, intRegs: 10, strRegs: 5, locals: [dynLocal]);

        var validMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)body.Length, 3, 0, 1, 0),
            ModuleFlags = BytecodeModuleFlags.HasMergedFunctions,
            Instructions = [.. body],
            StringConstants = ["hi"],
            Functions = [canonical, aliasExact, aliasExtra],
        };

        Assert.True(BytecodeVerifier.TryVerifyInternal(validMod, BytecodeReadOptions.Default, out string? err, out int hits), err);
        Assert.Equal(2, hits);

        // Alias with insufficient IntRegisterCount (5 < required 6) MUST still fail!
        var lowIntAlias = MakeFunc(1, "ALIAS_LOW_INT", 0, body.Length, intRegs: 5, strRegs: 4, locals: [dynLocal]);
        var badIntMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)body.Length, 2, 0, 1, 0),
            ModuleFlags = BytecodeModuleFlags.HasMergedFunctions,
            Instructions = [.. body],
            StringConstants = ["hi"],
            Functions = [canonical, lowIntAlias],
        };
        Assert.False(BytecodeVerifier.TryVerifyInternal(badIntMod, BytecodeReadOptions.Default, out string? intErr, out int intHits));
        Assert.Equal(1, intHits);
        Assert.Contains("IntRegisterCount", intErr, StringComparison.Ordinal);

        // Alias with insufficient StrRegisterCount (2 < required 3) MUST still fail!
        var lowStrAlias = MakeFunc(1, "ALIAS_LOW_STR", 0, body.Length, intRegs: 8, strRegs: 2, locals: [dynLocal]);
        var badStrMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)body.Length, 2, 0, 1, 0),
            ModuleFlags = BytecodeModuleFlags.HasMergedFunctions,
            Instructions = [.. body],
            StringConstants = ["hi"],
            Functions = [canonical, lowStrAlias],
        };
        Assert.False(BytecodeVerifier.TryVerifyInternal(badStrMod, BytecodeReadOptions.Default, out string? strErr, out int strHits));
        Assert.Equal(1, strHits);
        Assert.Contains("StrRegisterCount", strErr, StringComparison.Ordinal);

        // Alias missing frame-local slot 0 must NOT falsely hit canonical's cache and MUST fail!
        var missingLocalAlias = MakeFunc(1, "ALIAS_NO_LOCAL", 0, body.Length, intRegs: 8, strRegs: 4, locals: []);
        var badLocalMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)body.Length, 2, 0, 1, 0),
            ModuleFlags = BytecodeModuleFlags.HasMergedFunctions,
            Instructions = [.. body],
            StringConstants = ["hi"],
            Functions = [canonical, missingLocalAlias],
        };
        Assert.False(BytecodeVerifier.TryVerifyInternal(badLocalMod, BytecodeReadOptions.Default, out _, out int localHits));
        Assert.Equal(0, localHits);
    }

    [Fact]
    public void BytecodeVerifier_RejectsInvalidNewOpcodeOperands_RemovedOpcodes_AndBadFunctionMetadata()
    {
        var staticVar = new VariableSlotDescriptor(0, "V", VariableValueKind.Int, VariableScopeKind.GlobalDim, [10]);
        BytecodeAbi.PackInt32ToRegs(-1, out ushort negLo, out ushort negHi);

        Instruction[] badInsns =
        [
            // Removed dead opcodes
            Instruction.Simple((OpCode)0x002E), // UnsignedShiftRight
            Instruction.Simple((OpCode)0x0031), // LogicalOr
            Instruction.Simple((OpCode)0x0039), // SelectInt
            Instruction.Simple((OpCode)0x0047), // SelectStr
            Instruction.Simple((OpCode)0x0100), // DataTableOp
            Instruction.Simple((OpCode)0x0101), // XmlOp
            Instruction.Simple((OpCode)0x0102), // MapOp
            // New opcode bounds violations
            Instruction.Reg2(OpCode.SubIntImm, 0, 0, immediate: 1, aux: 2),
            Instruction.Reg2(OpCode.CmpIntImm, 0, 0, immediate: 1, aux: 6),
            Instruction.Reg3(OpCode.LoadCharaInt1DImm, 0, 0, 0, immediate: 0, aux: BytecodeAbi.PackCharaAux(0, (ImplicitCharaKind)5)),
            Instruction.Reg3(OpCode.StoreCharaInt1DImmVal, 9, 0, 0, immediate: 0, aux: BytecodeAbi.PackCharaAux(0, ImplicitCharaKind.Reg)),
            new Instruction(OpCode.LoadStaticInt1DImm, (ushort)VariableSlotOrigin.ModuleStatic, 0, 0, negLo, negHi, 0),
            new Instruction(OpCode.AddStoreStaticInt1DImm, BytecodeAbi.PackAddStoreAux(VariableSlotOrigin.ModuleStatic, false, false), 0, 1, negLo, negHi, 0),
            new Instruction(OpCode.FormatStr1, BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Int, false, FormatStr1PrintKind.Print), 0, 0, C: 99, D: 0, Immediate: 0),
            new Instruction(OpCode.FormatStr1, BytecodeAbi.PackFormatStr1Aux((FormatStr1ValueKind)3, false, FormatStr1PrintKind.Print), 0, 0, C: 0, D: 0, Immediate: 0),
            new Instruction(OpCode.FormatStr1, BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, true, (FormatStr1PrintKind)7), 0, 0, C: 0, D: 0, Immediate: 0),
            new Instruction(OpCode.FormatStr1, BytecodeAbi.PackFormatStr1Aux(FormatStr1ValueKind.Str, true, FormatStr1PrintKind.Print), 0, 0, C: 0, D: (ushort)PrintModifierFlags.ConstString, Immediate: 0),
            Instruction.Simple(OpCode.Print, immediate: 0, aux: (ushort)(PrintModifierFlags.ConstString | PrintModifierFlags.FromStrForm)),
            Instruction.Simple(OpCode.Print, immediate: 5, aux: (ushort)PrintModifierFlags.ConstString),
            Instruction.Simple(OpCode.HtmlPrint, immediate: 0, aux: (ushort)(PrintModifierFlags.HtmlIsland | PrintModifierFlags.ConstString)),
            Instruction.Simple(OpCode.ReturnInt, immediate: 0, aux: 2),
            Instruction.Simple(OpCode.ReturnStr, immediate: 5, aux: 1),
            Instruction.Reg2(OpCode.JumpIfCmpInt, 0, 0, immediate: 99, aux: (ushort)CmpPredicate.Eq),
            Instruction.Reg3(OpCode.JumpIfCmpImm, 0, 0, 0, immediate: -1, aux: (ushort)CmpPredicate.Ne),
        ];

        foreach (Instruction bad in badInsns)
        {
            var mod = new BytecodeModule
            {
                Header = BytecodeModuleHeader.Create(1, 1, 0, 1, 1),
                Instructions = [bad],
                StringConstants = ["ok"],
                StaticVariables = [staticVar],
                Functions = [MakeFunc(0, "F", 0, 1, intRegs: 2, strRegs: 2)],
            };
            Assert.False(BytecodeVerifier.TryVerify(mod, BytecodeReadOptions.Default, out _), $"Expected verifier rejection for {bad}");
        }

        // Bad HeaderFileId, HeaderLineNo, ArgSlotId, ByRef Discard (-1), and non-ByRef -2
        FunctionDescriptor[] badFuncs =
        [
            MakeFunc(0, "BAD_HF", 0, 1, 1, 1) with { HeaderFileId = 9 },
            MakeFunc(0, "BAD_HF_NEG", 0, 1, 1, 1) with { HeaderFileId = -2 },
            MakeFunc(0, "BAD_HL", 0, 1, 1, 1) with { HeaderLineNo = -1 },
            MakeFunc(0, "BAD_ARG", 0, 1, 1, 1) with { ArgSlotId = 7 },
            MakeFunc(0, "BAD_ARGS", 0, 1, 1, 1) with { ArgsSlotId = -2 },
            MakeFunc(0, "BAD_ARGF", 0, 1, 1, 1) with { ArgfSlotId = 99 },
            MakeFunc(0, "BAD_BYREF_DISCARD", 0, 1, 1, 1, parameters: [new FunctionParameterDescriptor("R", VariableValueKind.Int, IsByRef: true, RegisterOrSlotIndex: -1)]),
            MakeFunc(0, "BAD_PARAM_NEG2", 0, 1, 1, 1, parameters: [new FunctionParameterDescriptor("P", VariableValueKind.Int, IsByRef: false, RegisterOrSlotIndex: -2)]),
        ];

        foreach (FunctionDescriptor badFn in badFuncs)
        {
            var mod = new BytecodeModule
            {
                Header = BytecodeModuleHeader.Create(1, 1, 0, 0, 1),
                Instructions = [Instruction.Simple(OpCode.ReturnVoid)],
                StaticVariables = [staticVar],
                Functions = [badFn],
                SourceMap = new SourceMap([new SourceFileEntry(0, "erb/a.erb", "a.erb")], []),
            };
            Assert.False(BytecodeVerifier.TryVerify(mod, BytecodeReadOptions.Default, out _), $"Expected verifier rejection for {badFn.Name}");
        }
    }

    [Fact]
    public void BytecodeVerifier_ParallelFunctionSlice_MatchesSequentialAndReportsFirstFailure()
    {
        const int FuncCount = 4_200; // Exceeds parallel verification threshold (4,096)
        Instruction[] sharedBody =
        [
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 1, 123L),
            Instruction.Simple(OpCode.ReturnVoid),
        ];

        var funcs = new FunctionDescriptor[FuncCount];
        for (int i = 0; i < FuncCount; i++)
        {
            funcs[i] = MakeFunc(i, $"PF_{i}", 0, 2, intRegs: 2, strRegs: 0);
        }

        var validMod = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(2, FuncCount, 0, 0, 0),
            ModuleFlags = BytecodeModuleFlags.HasMergedFunctions,
            Instructions = [.. sharedBody],
            Functions = [.. funcs],
        };

        Assert.True(BytecodeVerifier.TryVerifyInternal(validMod, new BytecodeReadOptions { MaxDecodeParallelism = 4 }, out string? err, out int parHits), err);
        Assert.True(parHits > 0);

        // Inject an alias with too few int registers near the tail
        funcs[4_100] = MakeFunc(4_100, "PF_BAD", 0, 2, intRegs: 1, strRegs: 0);
        var invalidMod = new BytecodeModule
        {
            Header = validMod.Header,
            ModuleFlags = validMod.ModuleFlags,
            Instructions = validMod.Instructions,
            Functions = [.. funcs],
        };

        Assert.False(BytecodeVerifier.TryVerify(invalidMod, new BytecodeReadOptions { MaxDecodeParallelism = 1 }, out string? seqErr));
        Assert.False(BytecodeVerifier.TryVerify(invalidMod, new BytecodeReadOptions { MaxDecodeParallelism = 4 }, out string? parErr));
        Assert.Contains("PF_BAD", seqErr, StringComparison.Ordinal);
        Assert.Contains("PF_BAD", parErr, StringComparison.Ordinal);
    }

    private static int FindCompactHeaderOffset(byte[] hebBytes, byte expectedDenseCount, ushort op0, ushort op1)
    {
        Span<byte> pattern = stackalloc byte[5];
        pattern[0] = expectedDenseCount;
        BinaryPrimitives.WriteUInt16LittleEndian(pattern[1..3], op0);
        BinaryPrimitives.WriteUInt16LittleEndian(pattern[3..5], op1);
        int idx = hebBytes.AsSpan(BytecodeModuleHeader.SizeInBytes).IndexOf(pattern);
        if (idx >= 0)
        {
            return BytecodeModuleHeader.SizeInBytes + idx;
        }

        // Order could be swapped if counts tie: op sorted ASC on tie -> op0 < op1
        BinaryPrimitives.WriteUInt16LittleEndian(pattern[1..3], op1);
        BinaryPrimitives.WriteUInt16LittleEndian(pattern[3..5], op0);
        idx = hebBytes.AsSpan(BytecodeModuleHeader.SizeInBytes).IndexOf(pattern);
        Assert.True(idx >= 0, "Could not locate AoS-Compact denseOp table in serialized HEB v4 buffer.");
        return BytecodeModuleHeader.SizeInBytes + idx;
    }

    private static FunctionDescriptor MakeFunc(
        int id,
        string name,
        int entryPc,
        int insnCount,
        ushort intRegs,
        ushort strRegs,
        ImmutableArray<FunctionParameterDescriptor> parameters = default,
        ImmutableArray<VariableSlotDescriptor> locals = default) =>
        new(
            id,
            name,
            entryPc,
            insnCount,
            intRegs,
            strRegs,
            IsMethodFunction: false,
            MethodReturnKind: null,
            EventFlags: EventDirectiveFlags.None,
            Parameters: parameters.IsDefault ? [] : parameters,
            LocalVariables: locals.IsDefault ? [] : locals);
}
