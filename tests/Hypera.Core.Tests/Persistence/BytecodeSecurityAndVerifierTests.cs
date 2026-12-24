using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class BytecodeSecurityAndVerifierTests
{
    [Theory]
    [InlineData(10_000_000u, 0u, 0u, 0u, 0u)] // 10M instructions in 100B file (within cap, fails remaining-bytes check!)
    [InlineData(25_000_000u, 0u, 0u, 0u, 0u)] // Exceeds MaxInstructionCount (20M)
    [InlineData(0u, 400_000u, 0u, 0u, 0u)]    // 400K functions in 100B file
    [InlineData(0u, 0u, 4_000_000u, 0u, 0u)]  // 4M int constants in 100B file
    [InlineData(0u, 0u, 0u, 4_000_000u, 0u)]  // 4M string constants in 100B file
    [InlineData(0u, 0u, 0u, 0u, 400_000u)]    // 400K static variables in 100B file
    public void Heb100ByteOomBomb_SeekableAndNonSeekable_RejectedWithoutOom(
        uint insns,
        uint funcs,
        uint intConsts,
        uint strConsts,
        uint staticVars)
    {
        byte[] bomb = new byte[100];
        BytecodeModuleHeader.Create(insns, funcs, intConsts, strConsts, staticVars).WriteTo(bomb);

        // Seekable stream
        using (var seekable = new MemoryStream(bomb, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(seekable));
        }

        // Non-seekable stream (must ALSO not OOM!)
        using (var nonSeekable = new NonSeekableReadStream(bomb))
        {
            if (insns > (uint)BytecodeReadOptions.Default.MaxInstructionCount)
            {
                Assert.Throws<ResourceLimitExceededException>(() => BytecodeSerializer.Deserialize(nonSeekable));
            }
            else
            {
                Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(nonSeekable));
            }
        }
    }

    [Fact]
    public void HebForgedStringLengthAndTrailingSectionCounts_RejectedWithoutOom()
    {
        static void WriteVarUInt32(Span<byte> dst, uint value)
        {
            int pos = 0;
            while (value >= 0x80u)
            {
                dst[pos++] = (byte)(value | 0x80u);
                value >>= 7;
            }

            dst[pos] = (byte)value;
        }

        // Forged 15 MiB string inside CompilerOptions.ReplaceContinuationBR in a 64-byte HEB v4 file:
        // 28B header + 6x1B zero DefaultFunctionStaticSizes + 4B flags + 1B modeByte = offset 39 -> ULEB128 strLen.
        const int StrLenOffset = BytecodeModuleHeader.SizeInBytes + 6 + 4 + 1;
        byte[] strBomb = new byte[64];
        BytecodeModuleHeader.Create(0, 0, 0, 0, 0).WriteTo(strBomb);
        WriteVarUInt32(strBomb.AsSpan(StrLenOffset), 15_000_000u);

        using (var ms = new MemoryStream(strBomb, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(ms));
        }

        using (var ns = new NonSeekableReadStream(strBomb))
        {
            Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(ns));
        }

        // Forged > MaxStringByteLength (32 MiB) in truncated buffer -> hard truncation InvalidDataException
        strBomb.AsSpan(StrLenOffset).Clear();
        WriteVarUInt32(strBomb.AsSpan(StrLenOffset), 32_000_000u);
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(strBomb));
    }

    [Fact]
    public void BytecodeVerifier_PassesOnRealMultiFeatureCompiledEraModule_AndSignedHepV2Validator()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_verify_real_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(tempDir, "ERB"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "CSV", "GameBase.csv"), "タイトル,VerifierE2E\nコード,9001\nバージョン,100\n");
            File.WriteAllText(Path.Combine(tempDir, "ERB", "Header.erh"), "#DIM GLOBAL G_ARR, 10, 5\n#DIMS SAVEDATA G_TAGS, 8\n");
            File.WriteAllText(Path.Combine(tempDir, "ERB", "Main.erb"), """
                @EVENTFIRST
                #PRI
                FLAG:0 = 1
                RETURN

                @SYSTEM_TITLE
                #DIM DYNAMIC L_SUM
                #DIM DYNAMIC L_BUF, 4
                #DIMS DYNAMIC L_TAG
                L_SUM = 0
                FOR LOCAL, 0, 5
                    L_SUM += LOCAL * 2
                NEXT
                REPEAT 3
                    L_BUF:COUNT = COUNT + 10
                REND
                CALL SUB_WORK(L_SUM, L_BUF)
                L_TAG = SUB_WORK
                CALLFORM %L_TAG%(1, L_BUF)
                SETCOLOR 0xFF8800
                PRINTBUTTON "[Start]", 1
                PRINTFORML Sum={L_SUM, 4} Val={HELPER_FUNC(3, 4)}
                DEBUGPRINTL Debug trace
                TRYCALL MAYBE_MISSING
                QUIT

                @SUB_WORK(ARG, REF_ARR)
                #DIM REF REF_ARR, 0
                REF_ARR:0 = ARG + 1
                RETURN

                @HELPER_FUNC(A, B)
                #FUNCTION
                RETURNF A + B
                """);

            using var vfs = new PhysicalDirectoryVfs(tempDir);
            BytecodeModule compiled = ErbProjectCompiler.Compile(vfs);

            // Direct verification must pass
            Assert.True(BytecodeVerifier.TryVerify(compiled, BytecodeReadOptions.Default, out string? err), err);

            // Serialize -> Deserialize with verify: true must pass
            byte[] hebBytes = BytecodeSerializer.Serialize(compiled);
            BytecodeModule roundTripped = BytecodeSerializer.Deserialize(hebBytes, BytecodeReadOptions.Default, verify: true);
            Assert.Equal(compiled.Functions.Length, roundTripped.Functions.Length);
            Assert.Equal(compiled.Instructions.Length, roundTripped.Instructions.Length);

            // Pack into signed .hep v2 and verify everything via HepArchiveValidator (verifyEmbeddedBytecode: true)
            HepPqcKeyPair kp = HepPqcSigner.GenerateKeyPair(HepPqcBackend.BouncyCastle);
            using var hepStream = new MemoryStream();
            HepPackageWriter.PackVfsV2(
                vfs,
                hepStream,
                new HepWriteOptions
                {
                    CompiledBytecodeModule = compiled,
                    SigningPrivateKey = kp.PrivateKey,
                    SigningPublicKey = kp.PublicKey,
                    PqcBackend = HepPqcBackend.BouncyCastle,
                },
                prebuiltBytecode: hebBytes);

            hepStream.Position = 0;
            HepArchiveValidationResult validation = HepArchiveValidator.ValidateStream(
                hepStream,
                new HepReadOptions
                {
                    RequireSignature = true,
                    TrustedPublicKey = kp.PublicKey,
                    PqcBackend = HepPqcBackend.BouncyCastle,
                },
                BytecodeReadOptions.Default,
                verifyEmbeddedBytecode: true);

            Assert.True(validation.IsValid, validation.ErrorMessage);
            Assert.True(validation.IntegrityDigestVerified);
            Assert.True(validation.SignatureVerified);
            Assert.True(validation.EmbeddedBytecodeVerified);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BytecodeVerifier_RejectsMalformedDimensionsAndIntegerOverflow()
    {
        // Zero dimension
        BytecodeModule zeroDim = CreateMinimalModule(staticVars: [
            new VariableSlotDescriptor(0, "BAD_ZERO", VariableValueKind.Int, VariableScopeKind.GlobalDim, [10, 0])
        ]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(zeroDim));

        // Negative dimension
        BytecodeModule negDim = CreateMinimalModule(staticVars: [
            new VariableSlotDescriptor(0, "BAD_NEG", VariableValueKind.Int, VariableScopeKind.GlobalDim, [-5])
        ]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(negDim));

        // Too many dimensions (> 3)
        BytecodeModule dim4 = CreateMinimalModule(staticVars: [
            new VariableSlotDescriptor(0, "BAD_4D", VariableValueKind.Int, VariableScopeKind.GlobalDim, [2, 2, 2, 2])
        ]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(dim4));

        // Element product exceeds MaxVariableTotalElements (20,000 * 20,000 = 400,000,000 > 100,000,000)
        BytecodeModule tooManyElems = CreateMinimalModule(staticVars: [
            new VariableSlotDescriptor(0, "BAD_HUGE", VariableValueKind.Int, VariableScopeKind.GlobalDim, [20_000, 20_000])
        ]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(tooManyElems));

        // Signed 32-bit / 64-bit multiplication overflow ([int.MaxValue, int.MaxValue, 2]) -> cleanly InvalidDataException (never OverflowException!)
        BytecodeModule overflowDim = CreateMinimalModule(staticVars: [
            new VariableSlotDescriptor(0, "BAD_OVF", VariableValueKind.Int, VariableScopeKind.GlobalDim, [int.MaxValue, int.MaxValue, 2])
        ]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(overflowDim));
    }

    [Fact]
    public void BytecodeVerifier_RejectsInvalidEntryPcBranchTargetsRegistersConstantsSlotsAndOpcodes()
    {
        // 1. EntryPc out of bounds
        BytecodeModule badEntryPc = CreateMinimalModule(
            instructions: [Instruction.Simple(OpCode.ReturnVoid)],
            functions: [MakeFunc(0, "F", entryPc: 5, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badEntryPc));

        // 2. EntryPc + InstructionCount overflow / out of bounds
        BytecodeModule badSpan = CreateMinimalModule(
            instructions: [Instruction.Simple(OpCode.ReturnVoid)],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: int.MaxValue, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badSpan));

        // 3. Jump target out of function range
        BytecodeModule badJump = CreateMinimalModule(
            instructions: [Instruction.Simple(OpCode.Jump, immediate: 99)],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badJump));

        // 4. Int register out of bounds (A = 5 >= IntRegisterCount = 2)
        BytecodeModule badIntReg = CreateMinimalModule(
            instructions: [Instruction.FromWideImmediate(OpCode.LoadIntImm, a: 5, 42L)],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 2, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badIntReg));

        // 5. String register out of bounds (A = 3 >= StrRegisterCount = 1)
        BytecodeModule badStrReg = CreateMinimalModule(
            instructions: [Instruction.Reg1(OpCode.LoadStrConst, a: 3, immediate: 0)],
            strConsts: ["hello"],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badStrReg));

        // 6. Constant pool index out of bounds
        BytecodeModule badIntConst = CreateMinimalModule(
            instructions: [Instruction.Reg1(OpCode.LoadIntConst, a: 0, immediate: 10)],
            intConsts: [1L],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badIntConst));

        // 7. Invalid static SlotId
        BytecodeModule badSlot = CreateMinimalModule(
            instructions: [Instruction.Reg1(OpCode.LoadStaticInt, a: 0, immediate: 999, aux: (ushort)VariableSlotOrigin.ModuleStatic)],
            staticVars: [new VariableSlotDescriptor(0, "FLAG", VariableValueKind.Int, VariableScopeKind.BuiltinStatic, [10])],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badSlot));

        // 8. Invalid frame-local SlotId
        BytecodeModule badLocalSlot = CreateMinimalModule(
            instructions: [Instruction.Reg1(OpCode.LoadStaticInt, a: 0, immediate: 7, aux: (ushort)VariableSlotOrigin.FrameLocal)],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badLocalSlot));

        // 9. Unknown OpCode
        BytecodeModule badOp = CreateMinimalModule(
            instructions: [Instruction.Simple((OpCode)0xDEAD)],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badOp));

        // 10. EventHandler referencing non-existent FunctionId
        BytecodeModule badEvent = CreateMinimalModule(
            instructions: [Instruction.Simple(OpCode.ReturnVoid)],
            functions: [MakeFunc(0, "F", entryPc: 0, insnCount: 1, intRegs: 1, strRegs: 1)],
            eventGroups: [new EventFunctionGroup("EVENTFIRST", [new EventHandlerEntry(FunctionId: 42, EventDirectiveFlags.None, 0)])]);
        Assert.Throws<InvalidDataException>(() => BytecodeVerifier.Verify(badEvent));

        // 11. Deserialize(..., verify: true) invokes BytecodeVerifier automatically
        byte[] badBytes = BytecodeSerializer.SerializeUnchecked(badIntReg);
        Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(badBytes, BytecodeReadOptions.Default, verify: true));
    }

    private static FunctionDescriptor MakeFunc(
        int id,
        string name,
        int entryPc,
        int insnCount,
        ushort intRegs,
        ushort strRegs) =>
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
            Parameters: [],
            LocalVariables: []);

    private static BytecodeModule CreateMinimalModule(
        Instruction[]? instructions = null,
        long[]? intConsts = null,
        string[]? strConsts = null,
        FunctionDescriptor[]? functions = null,
        VariableSlotDescriptor[]? staticVars = null,
        EventFunctionGroup[]? eventGroups = null)
    {
        Instruction[] insns = instructions ?? [];
        long[] ic = intConsts ?? [];
        string[] sc = strConsts ?? [];
        FunctionDescriptor[] fns = functions ?? [];
        VariableSlotDescriptor[] sv = staticVars ?? [];
        EventFunctionGroup[] eg = eventGroups ?? [];

        return new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create((uint)insns.Length, (uint)fns.Length, (uint)ic.Length, (uint)sc.Length, (uint)sv.Length),
            Instructions = [.. insns],
            IntConstants = [.. ic],
            StringConstants = [.. sc],
            Functions = [.. fns],
            StaticVariables = [.. sv],
            EventGroups = [.. eg],
        };
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int available = data.Length - _pos;
            if (available <= 0) return 0;
            int toCopy = Math.Min(count, available);
            Buffer.BlockCopy(data, _pos, buffer, offset, toCopy);
            _pos += toCopy;
            return toCopy;
        }
    }
}
