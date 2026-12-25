using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Persistence;

public static partial class BytecodeSerializer
{
    private const int Utf8StackAllocThreshold = 512;
    private const byte ModeByteHasExtendedOptMask = 1 << 7;
    private const byte CompactOpEscape = 0xFF;
    private const int MaxDenseOpCount = 255; // 0x00..0xFE; 0xFF is raw u16 escape
    private const int CompactWriteFlushBufferBytes = 64 * 1024;

    // -------------------------------------------------------------------------
    // DefaultFunctionStaticSizes (6 x ULEB128)
    // -------------------------------------------------------------------------

    private static void WriteDefaultFunctionStaticSizes(BinaryWriter w, FunctionStaticDefaultSizes sizes)
    {
        WriteVarUInt32(w, ToNonNegativeUInt32(sizes.Local));
        WriteVarUInt32(w, ToNonNegativeUInt32(sizes.Locals));
        WriteVarUInt32(w, ToNonNegativeUInt32(sizes.Arg));
        WriteVarUInt32(w, ToNonNegativeUInt32(sizes.Args));
        WriteVarUInt32(w, ToNonNegativeUInt32(sizes.Localf));
        WriteVarUInt32(w, ToNonNegativeUInt32(sizes.Argf));

        static uint ToNonNegativeUInt32(int value) => value <= 0 ? 0u : (uint)value;
    }

    private static FunctionStaticDefaultSizes ReadDefaultFunctionStaticSizes(Stream input)
    {
        const string msg = "Truncated .heb DefaultFunctionStaticSizes header.";
        int local = ReadNonNegativeVarInt32(input, msg);
        int locals = ReadNonNegativeVarInt32(input, msg);
        int arg = ReadNonNegativeVarInt32(input, msg);
        int args = ReadNonNegativeVarInt32(input, msg);
        int localf = ReadNonNegativeVarInt32(input, msg);
        int argf = ReadNonNegativeVarInt32(input, msg);
        return new FunctionStaticDefaultSizes(local, locals, arg, args, localf, argf);
    }

    // -------------------------------------------------------------------------
    // CompilerOptions & ReplaceConfiguration (ULEB128 string length prefixes)
    // -------------------------------------------------------------------------

    // HEB v4 CompilerOptions wire layout (zero-copy peekable via TryReadCompilerOptions):
    //   uint32 flags: bits 0..29 bools, bits 30..31 FunctionNotFoundWarning.
    //   byte modeByte:
    //     bits 0..1: SifBlankLineBehavior (0..1)
    //     bits 2..3: ReduceArgumentOnLoad (0=NO, 1=ONCE, 2=YES)
    //     bit  4:    SkiaRealNumericProfile
    //     bits 5..6: OptimizationProfile wire code (0=DebugOptimized [default], 1=DebugUnoptimized, 2=Release)
    //     bit  7:    HasExtendedOptByte (0 when all opt-in flags are default; 1 -> followed by 1-byte extOptByte)
    //   [optional byte extOptByte when modeByte bit 7 == 1]:
    //     bit  0:    StripDebugStatements
    //     bit  1:    AdceElideBoundsChecks
    //     bit  2:    ForceDiscardDeadArgParams
    //     bits 3..4: CompactInstructions (0=null [auto], 1=false, 2=true)
    //     bits 5..7: reserved (0)
    //   ULEB128 byteLen + UTF-8 bytes: ReplaceContinuationBR
    private static void WriteCompilerOptions(BinaryWriter w, CompilerOptions o)
    {
        uint flags = 0;
        if (o.IgnoreCase) flags |= 1u << 0;
        if (o.CompatiFunctionNoIgnoreCase) flags |= 1u << 1;
        if (o.SystemAllowFullSpace) flags |= 1u << 2;
        if (o.SystemIgnoreTripleSymbol) flags |= 1u << 3;
        if (o.CompatiErrorLine) flags |= 1u << 4;
        if (o.CompatiRAND) flags |= 1u << 5;
        if (o.CompatiCALLNAME) flags |= 1u << 6;
        if (o.CompatiFuncArgOptional) flags |= 1u << 7;
        if (o.CompatiFuncArgAutoConvert) flags |= 1u << 8;
        if (o.CompatiSPChara) flags |= 1u << 9;
        if (o.CompatiCallEvent) flags |= 1u << 10;
        if (o.CompatiLinefeedAs1739) flags |= 1u << 11;
        if (o.TimesNotRigorousCalculation) flags |= 1u << 12;
        if (o.SystemNoTarget) flags |= 1u << 13;
        if (o.SystemIgnoreStringSet) flags |= 1u << 14;
        if (o.IgnoreUncalledFunction) flags |= 1u << 15;
        if (o.AllowFunctionOverloading) flags |= 1u << 16;
        if (o.WarnFunctionOverloading) flags |= 1u << 17;
        if (o.WarnNormalFunctionOverloading) flags |= 1u << 18;
        if (o.CheckDuplicateIdentifier) flags |= 1u << 19;
        if (o.UseRenameFile) flags |= 1u << 20;
        if (o.UseReplaceFile) flags |= 1u << 21;
        if (o.SearchSubdirectory) flags |= 1u << 22;
        if (o.SortWithFilename) flags |= 1u << 23;
        if (o.UseERD) flags |= 1u << 24;
        if (o.VarsizeDimConfig) flags |= 1u << 25;
        if (o.UseScopedVariableInstruction) flags |= 1u << 26;
        if (o.UseNewRandom) flags |= 1u << 27;
        if (o.UseButtonFocusBackgroundColor) flags |= 1u << 28;
        if (o.IncludeDotDirectories) flags |= 1u << 29;
        flags |= ((uint)o.FunctionNotFoundWarning & 0x3u) << 30;

        w.Write(flags);
        byte reduceArgWire = o.ReduceArgumentOnLoad switch
        {
            ReduceArgumentOnLoadFlag.ONCE => 1,
            ReduceArgumentOnLoadFlag.YES => 2,
            _ => 0,
        };
        byte profileWire = o.OptimizationProfile switch
        {
            BytecodeOptimizationProfile.DebugUnoptimized => 1,
            BytecodeOptimizationProfile.Release => 2,
            _ => 0,
        };

        byte extOptByte = 0;
        if (o.StripDebugStatements) extOptByte |= 1 << 0;
        if (o.AdceElideBoundsChecks) extOptByte |= 1 << 1;
        if (o.ForceDiscardDeadArgParams) extOptByte |= 1 << 2;
        if (o.CompactInstructions.HasValue)
        {
            extOptByte |= (byte)((o.CompactInstructions.Value ? 2 : 1) << 3);
        }

        byte modeByte = (byte)(((byte)o.SifBlankLineBehavior & 0x03)
            | ((reduceArgWire & 0x03) << 2)
            | (o.SkiaRealNumericProfile ? (1 << 4) : 0)
            | ((profileWire & 0x03) << 5)
            | (extOptByte != 0 ? ModeByteHasExtendedOptMask : 0));
        w.Write(modeByte);
        if (extOptByte != 0)
        {
            w.Write(extOptByte);
        }

        WriteVarUtf8String(w, o.ReplaceContinuationBR);
    }

    private static CompilerOptions ReadCompilerOptions(Stream input, BytecodeReadOptions opts, BytecodeReadState state)
    {
        Span<byte> fixedBuf = stackalloc byte[5];
        ReadExactlyOrThrowInvalidData(input, fixedBuf, "Truncated .heb CompilerOptions prefix.");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(fixedBuf[..4]);
        byte modeByte = fixedBuf[4];
        byte extOptByte = (modeByte & ModeByteHasExtendedOptMask) != 0
            ? ReadByteOrThrow(input, "Truncated .heb CompilerOptions extended byte.")
            : (byte)0;
        if (HasReservedOptionValue(modeByte, extOptByte))
        {
            throw new InvalidDataException($"Invalid .heb CompilerOptions: reserved value in 0x{modeByte:X2} 0x{extOptByte:X2}.");
        }

        string continuationBr = ReadVarUtf8String(input, opts, state);
        return BuildCompilerOptions(flags, modeByte, extOptByte, continuationBr);
    }

    private static bool HasReservedOptionValue(byte modeByte, byte extOptByte) =>
        (modeByte & 0x03) > (byte)SifBlankLineBehavior.EramakerBlankLineConsumesCondition
        || ((modeByte >> 2) & 0x03) == 3
        || ((modeByte >> 5) & 0x03) == 3
        || ((extOptByte >> 3) & 0x03) == 3
        || (extOptByte & 0xE0) != 0;

    private static CompilerOptions BuildCompilerOptions(uint flags, byte modeByte, byte extOptByte, string continuationBr)
    {
        var sifBehavior = (SifBlankLineBehavior)(modeByte & 0x03);
        ReduceArgumentOnLoadFlag reduceArgOnLoad = ((modeByte >> 2) & 0x03) switch
        {
            1 => ReduceArgumentOnLoadFlag.ONCE,
            2 => ReduceArgumentOnLoadFlag.YES,
            _ => ReduceArgumentOnLoadFlag.NO,
        };
        bool skiaRealNumericProfile = (modeByte & (1 << 4)) != 0;
        BytecodeOptimizationProfile optimizationProfile = ((modeByte >> 5) & 0x03) switch
        {
            1 => BytecodeOptimizationProfile.DebugUnoptimized,
            2 => BytecodeOptimizationProfile.Release,
            _ => BytecodeOptimizationProfile.DebugOptimized,
        };
        bool stripDebugStatements = (extOptByte & (1 << 0)) != 0;
        bool adceElideBoundsChecks = (extOptByte & (1 << 1)) != 0;
        bool forceDiscardDeadArgParams = (extOptByte & (1 << 2)) != 0;
        bool? compactInstructions = ((extOptByte >> 3) & 0x03) switch
        {
            1 => false,
            2 => true,
            _ => null,
        };

        return new CompilerOptions
        {
            IgnoreCase = (flags & (1u << 0)) != 0,
            CompatiFunctionNoIgnoreCase = (flags & (1u << 1)) != 0,
            SystemAllowFullSpace = (flags & (1u << 2)) != 0,
            SystemIgnoreTripleSymbol = (flags & (1u << 3)) != 0,
            CompatiErrorLine = (flags & (1u << 4)) != 0,
            CompatiRAND = (flags & (1u << 5)) != 0,
            CompatiCALLNAME = (flags & (1u << 6)) != 0,
            CompatiFuncArgOptional = (flags & (1u << 7)) != 0,
            CompatiFuncArgAutoConvert = (flags & (1u << 8)) != 0,
            CompatiSPChara = (flags & (1u << 9)) != 0,
            CompatiCallEvent = (flags & (1u << 10)) != 0,
            CompatiLinefeedAs1739 = (flags & (1u << 11)) != 0,
            TimesNotRigorousCalculation = (flags & (1u << 12)) != 0,
            SystemNoTarget = (flags & (1u << 13)) != 0,
            SystemIgnoreStringSet = (flags & (1u << 14)) != 0,
            IgnoreUncalledFunction = (flags & (1u << 15)) != 0,
            AllowFunctionOverloading = (flags & (1u << 16)) != 0,
            WarnFunctionOverloading = (flags & (1u << 17)) != 0,
            WarnNormalFunctionOverloading = (flags & (1u << 18)) != 0,
            CheckDuplicateIdentifier = (flags & (1u << 19)) != 0,
            UseRenameFile = (flags & (1u << 20)) != 0,
            UseReplaceFile = (flags & (1u << 21)) != 0,
            SearchSubdirectory = (flags & (1u << 22)) != 0,
            SortWithFilename = (flags & (1u << 23)) != 0,
            UseERD = (flags & (1u << 24)) != 0,
            VarsizeDimConfig = (flags & (1u << 25)) != 0,
            UseScopedVariableInstruction = (flags & (1u << 26)) != 0,
            UseNewRandom = (flags & (1u << 27)) != 0,
            UseButtonFocusBackgroundColor = (flags & (1u << 28)) != 0,
            IncludeDotDirectories = (flags & (1u << 29)) != 0,
            FunctionNotFoundWarning = (DisplayWarningFlag)((flags >> 30) & 0x3u),
            ReduceArgumentOnLoad = reduceArgOnLoad,
            SkiaRealNumericProfile = skiaRealNumericProfile,
            SifBlankLineBehavior = sifBehavior,
            ReplaceContinuationBR = continuationBr,
            OptimizationProfile = optimizationProfile,
            StripDebugStatements = stripDebugStatements,
            AdceElideBoundsChecks = adceElideBoundsChecks,
            ForceDiscardDeadArgParams = forceDiscardDeadArgParams,
            CompactInstructions = compactInstructions,
        };
    }

    private static void WriteReplaceConfig(BinaryWriter w, ReplaceConfiguration c)
    {
        WriteVarUtf8String(w, c.MoneyLabel);
        w.Write(c.MoneyFirst);
        WriteVarUtf8String(w, c.LoadLabel);
        WriteZigZagInt32(w, c.MaxShopItem);
        WriteVarUtf8String(w, c.DrawLineString);
        w.Write((ushort)c.BarChar1);
        w.Write((ushort)c.BarChar2);
        WriteVarUtf8String(w, c.TitleMenuString0);
        WriteVarUtf8String(w, c.TitleMenuString1);
        WriteZigZagInt32(w, c.ComAbleDefault);
        WriteLongList(w, c.StainDefault);
        WriteVarUtf8String(w, c.TimeupLabel);
        WriteLongList(w, c.ExpLvDef);
        WriteLongList(w, c.PalamLvDef);
        WriteZigZagInt64(w, c.PbandDef);
        WriteZigZagInt64(w, c.RelationDef);
    }

    private static ReplaceConfiguration ReadReplaceConfig(Stream input, BytecodeReadOptions opts, BytecodeReadState state)
    {
        const string msg = "Truncated .heb ReplaceConfig section.";
        string moneyLabel = ReadVarUtf8String(input, opts, state);
        byte moneyFirstByte = ReadByteOrThrow(input, msg);
        if (moneyFirstByte > 1)
        {
            throw new InvalidDataException($"Invalid .heb ReplaceConfig: reserved value {moneyFirstByte}.");
        }

        bool moneyFirst = moneyFirstByte == 1;
        string loadLabel = ReadVarUtf8String(input, opts, state);
        int maxShopItem = ReadZigZagInt32(input, msg);
        string drawLineString = ReadVarUtf8String(input, opts, state);
        Span<byte> barBuf = stackalloc byte[4];
        ReadExactlyOrThrowInvalidData(input, barBuf, msg);
        char barChar1 = (char)BinaryPrimitives.ReadUInt16LittleEndian(barBuf[..2]);
        char barChar2 = (char)BinaryPrimitives.ReadUInt16LittleEndian(barBuf[2..4]);
        string title0 = ReadVarUtf8String(input, opts, state);
        string title1 = ReadVarUtf8String(input, opts, state);
        int comAbleDefault = ReadZigZagInt32(input, msg);
        long[] stainDef = ReadLongList(input, opts, state);
        string timeupLabel = ReadVarUtf8String(input, opts, state);
        long[] expLvDef = ReadLongList(input, opts, state);
        long[] palamLvDef = ReadLongList(input, opts, state);
        long pbandDef = ReadZigZagInt64(input, msg);
        long relationDef = ReadZigZagInt64(input, msg);

        return new ReplaceConfiguration
        {
            MoneyLabel = moneyLabel,
            MoneyFirst = moneyFirst,
            LoadLabel = loadLabel,
            MaxShopItem = maxShopItem,
            DrawLineString = drawLineString,
            BarChar1 = barChar1,
            BarChar2 = barChar2,
            TitleMenuString0 = title0,
            TitleMenuString1 = title1,
            ComAbleDefault = comAbleDefault,
            StainDefault = stainDef,
            TimeupLabel = timeupLabel,
            ExpLvDef = expLvDef,
            PalamLvDef = palamLvDef,
            PbandDef = pbandDef,
            RelationDef = relationDef,
        };
    }

    // -------------------------------------------------------------------------
    // Instructions — Flat AoS16 (bit 2 == 0) & AoS-Compact PC-rel (bit 2 == 1)
    // -------------------------------------------------------------------------

    private static void WriteInstructionsFlat(Stream output, BinaryWriter writer, ReadOnlySpan<Instruction> insns)
    {
        if (insns.IsEmpty)
        {
            return;
        }

        if (BitConverter.IsLittleEndian)
        {
            output.Write(MemoryMarshal.AsBytes(insns));
            return;
        }

        foreach (Instruction insn in insns)
        {
            writer.Write((ushort)insn.Op);
            writer.Write(insn.Aux);
            writer.Write(insn.A);
            writer.Write(insn.B);
            writer.Write(insn.C);
            writer.Write(insn.D);
            writer.Write(insn.Immediate);
        }

        writer.Flush();
    }

    private static ImmutableArray<Instruction> ReadInstructionsFlat(
        Stream input,
        int insnCount,
        bool hasKnownLength,
        Action maybeReportProgress,
        CancellationToken cancellationToken)
    {
        if (insnCount == 0)
        {
            return [];
        }

        const int ChunkInsns = 131_072; // 131,072 * 16B = 2 MiB
        if (hasKnownLength)
        {
            var instructions = new Instruction[insnCount];
            if (BitConverter.IsLittleEndian)
            {
                int written = 0;
                while (written < insnCount)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int takeInsns = Math.Min(insnCount - written, ChunkInsns);
                    Span<byte> dest = MemoryMarshal.AsBytes(instructions.AsSpan(written, takeInsns));
                    ReadExactlyOrThrowInvalidData(input, dest, "Truncated .heb instruction stream.");
                    written += takeInsns;
                    maybeReportProgress();
                }
            }
            else
            {
                int chunkBufBytes = Math.Min(insnCount, ChunkInsns) * Instruction.SizeInBytes;
                byte[] rented = ArrayPool<byte>.Shared.Rent(chunkBufBytes);
                try
                {
                    int written = 0;
                    while (written < insnCount)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int takeInsns = Math.Min(insnCount - written, ChunkInsns);
                        int byteCount = takeInsns * Instruction.SizeInBytes;
                        ReadExactlyOrThrowInvalidData(input, rented.AsSpan(0, byteCount), "Truncated .heb instruction stream.");
                        DecodeInstructionsBigEndian(rented.AsSpan(0, byteCount), instructions.AsSpan(written, takeInsns));
                        written += takeInsns;
                        maybeReportProgress();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            return ImmutableCollectionsMarshal.AsImmutableArray(instructions);
        }

        var grown = new Instruction[Math.Min(insnCount, NonSeekableInitialCapacityCap)];
        int totalWritten = 0;
        byte[]? beScratch = BitConverter.IsLittleEndian ? null : ArrayPool<byte>.Shared.Rent(NonSeekableInitialCapacityCap * Instruction.SizeInBytes);
        try
        {
            while (totalWritten < insnCount)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (totalWritten == grown.Length)
                {
                    int nextCap = (int)Math.Min((long)insnCount, (long)grown.Length * 2L);
                    Array.Resize(ref grown, nextCap);
                }

                int maxChunk = BitConverter.IsLittleEndian ? ChunkInsns : NonSeekableInitialCapacityCap;
                int takeInsns = Math.Min(Math.Min(insnCount - totalWritten, grown.Length - totalWritten), maxChunk);
                if (BitConverter.IsLittleEndian)
                {
                    Span<byte> dest = MemoryMarshal.AsBytes(grown.AsSpan(totalWritten, takeInsns));
                    ReadExactlyOrThrowInvalidData(input, dest, "Truncated .heb instruction stream.");
                }
                else
                {
                    int byteCount = takeInsns * Instruction.SizeInBytes;
                    ReadExactlyOrThrowInvalidData(input, beScratch!.AsSpan(0, byteCount), "Truncated .heb instruction stream.");
                    DecodeInstructionsBigEndian(beScratch.AsSpan(0, byteCount), grown.AsSpan(totalWritten, takeInsns));
                }

                totalWritten += takeInsns;
                maybeReportProgress();
            }
        }
        finally
        {
            if (beScratch is not null)
            {
                ArrayPool<byte>.Shared.Return(beScratch);
            }
        }

        if (grown.Length != insnCount)
        {
            Array.Resize(ref grown, insnCount);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(grown);
    }

    private static void DecodeInstructionsBigEndian(ReadOnlySpan<byte> src, Span<Instruction> dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int off = i * Instruction.SizeInBytes;
            dst[i] = new Instruction(
                (OpCode)BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 2, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 4, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 6, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 8, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off + 10, 2)),
                BinaryPrimitives.ReadInt32LittleEndian(src.Slice(off + 12, 4)));
        }
    }

    private static void WriteInstructionsCompact(Stream output, ReadOnlySpan<Instruction> insns)
    {
        if (insns.IsEmpty)
        {
            WriteVarUInt32(output, 0u); // denseOpCount = 0
            WriteVarUInt64(output, 0UL); // sectionByteLength = 0
            return;
        }

        // Fast deterministic frequency histogram (direct table for standard opcodes 0..511 + overflow dictionary).
        Span<int> lowCounts = stackalloc int[512];
        Dictionary<ushort, int>? highCounts = null;
        for (int i = 0; i < insns.Length; i++)
        {
            ushort rawOp = (ushort)insns[i].Op;
            if (rawOp < 512)
            {
                lowCounts[rawOp]++;
            }
            else
            {
                highCounts ??= [];
                highCounts.TryGetValue(rawOp, out int c);
                highCounts[rawOp] = c + 1;
            }
        }

        var distinct = new List<(ushort RawOp, int Count)>(128);
        for (int op = 0; op < lowCounts.Length; op++)
        {
            if (lowCounts[op] > 0)
            {
                distinct.Add(((ushort)op, lowCounts[op]));
            }
        }

        if (highCounts is not null)
        {
            foreach ((ushort rawOp, int count) in highCounts)
            {
                distinct.Add((rawOp, count));
            }
        }

        // Deterministic sort: frequency DESC, raw opcode ASC.
        distinct.Sort(static (x, y) =>
        {
            int cmp = y.Count.CompareTo(x.Count);
            return cmp != 0 ? cmp : x.RawOp.CompareTo(y.RawOp);
        });

        int denseCount = Math.Min(distinct.Count, MaxDenseOpCount);
        Span<byte> lowToDense = stackalloc byte[512];
        lowToDense.Fill(CompactOpEscape);
        Dictionary<ushort, byte>? highToDense = null;

        WriteVarUInt32(output, (uint)denseCount);
        Span<byte> tableBytes = stackalloc byte[denseCount * 2];
        for (int i = 0; i < denseCount; i++)
        {
            ushort rawOp = distinct[i].RawOp;
            BinaryPrimitives.WriteUInt16LittleEndian(tableBytes.Slice(i * 2, 2), rawOp);
            if (rawOp < 512)
            {
                lowToDense[rawOp] = (byte)i;
            }
            else
            {
                highToDense ??= [];
                highToDense[rawOp] = (byte)i;
            }
        }

        output.Write(tableBytes);

        // Pass 1: compute exact encoded sectionByteLength with O(1) memory (supports non-seekable Sha256WriteStream!).
        long sectionByteLength = 0;
        for (int pc = 0; pc < insns.Length; pc++)
        {
            ref readonly Instruction insn = ref insns[pc];
            ushort rawOp = (ushort)insn.Op;
            byte dense = rawOp < 512
                ? lowToDense[rawOp]
                : (highToDense is not null && highToDense.TryGetValue(rawOp, out byte d) ? d : CompactOpEscape);
            sectionByteLength += ComputeCompactInstructionByteLength(in insn, pc, dense);
        }

        if (sectionByteLength > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $"Serialized AoS-Compact instruction section ({sectionByteLength} bytes) exceeds hard maximum ({ResourceLimitPolicy.HardMaxByteArrayLength}).");
        }

        WriteVarUInt64(output, (ulong)sectionByteLength);

        // Pass 2: stream encoded bytes through a pooled 64 KiB flush buffer.
        byte[] flushBuf = ArrayPool<byte>.Shared.Rent(CompactWriteFlushBufferBytes);
        try
        {
            int bufPos = 0;
            for (int pc = 0; pc < insns.Length; pc++)
            {
                if (flushBuf.Length - bufPos < MaxCompactInstructionBytes)
                {
                    output.Write(flushBuf, 0, bufPos);
                    bufPos = 0;
                }

                ref readonly Instruction insn = ref insns[pc];
                ushort rawOp = (ushort)insn.Op;
                byte dense = rawOp < 512
                    ? lowToDense[rawOp]
                    : (highToDense is not null && highToDense.TryGetValue(rawOp, out byte d) ? d : CompactOpEscape);
                bufPos += EncodeCompactInstruction(in insn, pc, dense, flushBuf.AsSpan(bufPos));
            }

            if (bufPos > 0)
            {
                output.Write(flushBuf, 0, bufPos);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flushBuf);
        }
    }

    private static int ComputeCompactInstructionByteLength(in Instruction insn, int pc, byte denseOp)
    {
        int len = (denseOp == CompactOpEscape ? 3 : 1) + 1; // opcode + mask

        if (insn.Op == OpCode.LoadIntImm)
        {
            if (insn.Aux != 0) len += insn.Aux <= 0xFF ? 1 : 2;
            if (insn.A != 0) len += insn.A <= 0xFF ? 1 : 2;
            if (insn.B != 0) len += 2;
            long wideImm = insn.WideImmediate;
            if (wideImm != 0) len += GetVarUInt64ByteCount(EncodeZigZag64(wideImm));
            return len;
        }

        bool wideRegs = (insn.A | insn.B | insn.C | insn.D) > 0xFF;
        if (wideRegs)
        {
            len += 2; // Aux as u16
            if (insn.A != 0) len += 2;
            if (insn.B != 0) len += 2;
            if (insn.C != 0) len += 2;
            if (insn.D != 0) len += 2;
        }
        else
        {
            if (insn.Aux != 0) len += insn.Aux <= 0xFF ? 1 : 2;
            if (insn.A != 0) len += 1;
            if (insn.B != 0) len += 1;
            if (insn.C != 0) len += 1;
            if (insn.D != 0) len += 1;
        }

        int effImm = OpCodeTraits.HasPcImmediate(insn.Op) ? unchecked(insn.Immediate - pc) : insn.Immediate;
        if (effImm != 0)
        {
            len += effImm is >= sbyte.MinValue and <= sbyte.MaxValue
                ? 1
                : effImm is >= short.MinValue and <= short.MaxValue
                    ? 2
                    : 4;
        }

        return len;
    }

    private static int EncodeCompactInstruction(in Instruction insn, int pc, byte denseOp, Span<byte> dst)
    {
        int pos = 0;
        if (denseOp == CompactOpEscape)
        {
            dst[pos++] = CompactOpEscape;
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), (ushort)insn.Op);
            pos += 2;
        }
        else
        {
            dst[pos++] = denseOp;
        }

        if (insn.Op == OpCode.LoadIntImm)
        {
            long wideImm = insn.WideImmediate;
            byte mask = 0;
            if (insn.A != 0)
            {
                mask |= 0x01;
                if (insn.A > 0xFF) mask |= 0x02;
            }

            if (insn.B != 0) mask |= 0x04;
            int auxMode = insn.Aux == 0 ? 0 : (insn.Aux <= 0xFF ? 1 : 2);
            mask |= (byte)(auxMode << 3);
            if (wideImm != 0) mask |= 0x20;
            dst[pos++] = mask;

            if (auxMode == 1)
            {
                dst[pos++] = (byte)insn.Aux;
            }
            else if (auxMode == 2)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.Aux);
                pos += 2;
            }

            if (insn.A != 0)
            {
                if (insn.A <= 0xFF)
                {
                    dst[pos++] = (byte)insn.A;
                }
                else
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.A);
                    pos += 2;
                }
            }

            if (insn.B != 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.B);
                pos += 2;
            }

            if (wideImm != 0)
            {
                pos += WriteVarUInt64ToSpan(EncodeZigZag64(wideImm), dst[pos..]);
            }

            return pos;
        }

        bool wideRegs = (insn.A | insn.B | insn.C | insn.D) > 0xFF;
        int effImm = OpCodeTraits.HasPcImmediate(insn.Op) ? unchecked(insn.Immediate - pc) : insn.Immediate;
        int immMode = effImm == 0
            ? 0
            : effImm is >= sbyte.MinValue and <= sbyte.MaxValue
                ? 1
                : effImm is >= short.MinValue and <= short.MaxValue
                    ? 2
                    : 3;

        int regAuxMode = wideRegs ? 3 : (insn.Aux == 0 ? 0 : (insn.Aux <= 0xFF ? 1 : 2));
        byte genMask = (byte)((regAuxMode << 4) | (immMode << 6));
        if (insn.A != 0) genMask |= 0x01;
        if (insn.B != 0) genMask |= 0x02;
        if (insn.C != 0) genMask |= 0x04;
        if (insn.D != 0) genMask |= 0x08;
        dst[pos++] = genMask;

        if (wideRegs)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.Aux);
            pos += 2;
            if (insn.A != 0) { BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.A); pos += 2; }
            if (insn.B != 0) { BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.B); pos += 2; }
            if (insn.C != 0) { BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.C); pos += 2; }
            if (insn.D != 0) { BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.D); pos += 2; }
        }
        else
        {
            if (regAuxMode == 1)
            {
                dst[pos++] = (byte)insn.Aux;
            }
            else if (regAuxMode == 2)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos, 2), insn.Aux);
                pos += 2;
            }

            if (insn.A != 0) dst[pos++] = (byte)insn.A;
            if (insn.B != 0) dst[pos++] = (byte)insn.B;
            if (insn.C != 0) dst[pos++] = (byte)insn.C;
            if (insn.D != 0) dst[pos++] = (byte)insn.D;
        }

        switch (immMode)
        {
            case 1:
                dst[pos++] = unchecked((byte)(sbyte)effImm);
                break;
            case 2:
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(pos, 2), (short)effImm);
                pos += 2;
                break;
            case 3:
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos, 4), effImm);
                pos += 4;
                break;
        }

        return pos;
    }

    private static RentedOrOwnedBuffer ReadCompactInstructionsSectionHeaderAndBytes(
        Stream input,
        int insnCount,
        bool hasKnownLength,
        Action maybeReportProgress,
        CancellationToken cancellationToken,
        out OpCode[] denseToOp)
    {
        uint denseCount = ReadVarUInt32(input, "Truncated .heb AoS-Compact denseOpCount.");
        if (denseCount > MaxDenseOpCount)
        {
            throw new InvalidDataException(
                $"Invalid .heb AoS-Compact denseOpCount {denseCount} (maximum is {MaxDenseOpCount}).");
        }

        if (denseCount == 0)
        {
            denseToOp = [];
        }
        else
        {
            Span<byte> tableBuf = stackalloc byte[(int)denseCount * 2];
            ReadExactlyOrThrowInvalidData(input, tableBuf, "Truncated .heb AoS-Compact denseToOp table.");
            denseToOp = new OpCode[denseCount];
            for (int i = 0; i < (int)denseCount; i++)
            {
                ushort rawOp = BinaryPrimitives.ReadUInt16LittleEndian(tableBuf.Slice(i * 2, 2));
                var op = (OpCode)rawOp;
                if (!Enum.IsDefined(op))
                {
                    throw new InvalidDataException(
                        $"Invalid OpCode 0x{rawOp:X4} in .heb AoS-Compact denseToOp table at index {i}. The file is damaged or needs a newer Hypera.");
                }

                denseToOp[i] = op;
            }
        }

        ulong sectionLenU64 = ReadVarUInt64(input, "Truncated .heb AoS-Compact sectionByteLength.");
        long minBytes = (long)insnCount * MinCompactInstructionBytes;
        long maxBytes = (long)insnCount * MaxCompactInstructionBytes;
        int sectionLen = ValidateSectionByteLength(sectionLenU64, minBytes, maxBytes, input, "AoS-Compact Instructions");
        return ReadSectionBytes(
            input,
            sectionLen,
            hasKnownLength,
            "Truncated .heb AoS-Compact instruction section.",
            maybeReportProgress,
            cancellationToken);
    }

    private static ImmutableArray<Instruction> DecodeInstructionsCompact(
        ReadOnlySpan<byte> payload,
        OpCode[] denseToOp,
        int insnCount,
        CancellationToken cancellationToken)
    {
        if (insnCount == 0)
        {
            if (!payload.IsEmpty)
            {
                throw new InvalidDataException("Non-empty AoS-Compact instruction section for zero InstructionCount.");
            }

            return [];
        }

        var instructions = new Instruction[insnCount];
        int pos = 0;
        int denseLen = denseToOp.Length;
        const string truncMsg = "Truncated .heb AoS-Compact instruction stream.";

        for (int pc = 0; pc < insnCount; pc++)
        {
            if ((pc & 0xFFFF) == 0xFFFF)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (payload.Length - pos < 2)
            {
                throw new InvalidDataException(truncMsg);
            }

            byte dense = payload[pos++];
            OpCode op;
            if (dense == CompactOpEscape)
            {
                if (payload.Length - pos < 3)
                {
                    throw new InvalidDataException(truncMsg);
                }

                ushort rawOp = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, 2));
                pos += 2;
                op = (OpCode)rawOp;
                if (!Enum.IsDefined(op))
                {
                    throw new InvalidDataException(
                        $"Invalid escaped OpCode 0x{rawOp:X4} in .heb AoS-Compact stream at PC {pc}.");
                }
            }
            else if (dense < denseLen)
            {
                op = denseToOp[dense];
            }
            else
            {
                throw new InvalidDataException(
                    $"Out-of-range dense OpCode index {dense} (denseOpCount={denseLen}) at PC {pc}.");
            }

            byte mask = payload[pos++];
            if (op == OpCode.LoadIntImm)
            {
                if ((mask & 0xC0) != 0)
                {
                    throw new InvalidDataException(
                        $"Invalid reserved bits in LoadIntImm mask 0x{mask:X2} at PC {pc}.");
                }

                bool hasA = (mask & 0x01) != 0;
                bool aIsU16 = (mask & 0x02) != 0;
                if (!hasA && aIsU16)
                {
                    throw new InvalidDataException(
                        $"Invalid LoadIntImm mask 0x{mask:X2} (aIsU16 without hasA) at PC {pc}.");
                }

                int auxMode = (mask >> 3) & 0x03;
                if (auxMode == 3)
                {
                    throw new InvalidDataException(
                        $"Invalid LoadIntImm auxMode 3 in mask 0x{mask:X2} at PC {pc}.");
                }

                ushort aux = auxMode switch
                {
                    0 => 0,
                    1 => ReadSpanByte(payload, ref pos, truncMsg),
                    _ => ReadSpanUInt16(payload, ref pos, truncMsg),
                };
                ushort a = !hasA
                    ? (ushort)0
                    : (aIsU16 ? ReadSpanUInt16(payload, ref pos, truncMsg) : ReadSpanByte(payload, ref pos, truncMsg));
                ushort b = (mask & 0x04) != 0 ? ReadSpanUInt16(payload, ref pos, truncMsg) : (ushort)0;
                long wideImm = (mask & 0x20) != 0 ? ReadSpanZigZagInt64(payload, ref pos, truncMsg) : 0L;

                ushort c = (ushort)(wideImm & 0xFFFF);
                ushort d = (ushort)((wideImm >> 16) & 0xFFFF);
                int hi = (int)(wideImm >> 32);
                instructions[pc] = new Instruction(OpCode.LoadIntImm, aux, a, b, c, d, hi);
                continue;
            }

            int genAuxMode = (mask >> 4) & 0x03;
            int immMode = (mask >> 6) & 0x03;
            ushort gAux;
            ushort gA;
            ushort gB;
            ushort gC;
            ushort gD;

            if (genAuxMode == 3)
            {
                gAux = ReadSpanUInt16(payload, ref pos, truncMsg);
                gA = (mask & 0x01) != 0 ? ReadSpanUInt16(payload, ref pos, truncMsg) : (ushort)0;
                gB = (mask & 0x02) != 0 ? ReadSpanUInt16(payload, ref pos, truncMsg) : (ushort)0;
                gC = (mask & 0x04) != 0 ? ReadSpanUInt16(payload, ref pos, truncMsg) : (ushort)0;
                gD = (mask & 0x08) != 0 ? ReadSpanUInt16(payload, ref pos, truncMsg) : (ushort)0;
            }
            else
            {
                gAux = genAuxMode switch
                {
                    0 => 0,
                    1 => ReadSpanByte(payload, ref pos, truncMsg),
                    _ => ReadSpanUInt16(payload, ref pos, truncMsg),
                };
                gA = (mask & 0x01) != 0 ? ReadSpanByte(payload, ref pos, truncMsg) : (ushort)0;
                gB = (mask & 0x02) != 0 ? ReadSpanByte(payload, ref pos, truncMsg) : (ushort)0;
                gC = (mask & 0x04) != 0 ? ReadSpanByte(payload, ref pos, truncMsg) : (ushort)0;
                gD = (mask & 0x08) != 0 ? ReadSpanByte(payload, ref pos, truncMsg) : (ushort)0;
            }

            int effImm = immMode switch
            {
                0 => 0,
                1 => unchecked((sbyte)ReadSpanByte(payload, ref pos, truncMsg)),
                2 => ReadSpanInt16(payload, ref pos, truncMsg),
                _ => ReadSpanInt32(payload, ref pos, truncMsg),
            };
            int imm = OpCodeTraits.HasPcImmediate(op) ? unchecked(effImm + pc) : effImm;
            instructions[pc] = new Instruction(op, gAux, gA, gB, gC, gD, imm);
        }

        if (pos != payload.Length)
        {
            throw new InvalidDataException(
                $"Trailing garbage in .heb AoS-Compact instruction section: consumed {pos} of {payload.Length} bytes.");
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(instructions);
    }

    // -------------------------------------------------------------------------
    // JumpTables — Dense Int, Sparse Int (unsigned delta), & Ordinal String
    // -------------------------------------------------------------------------

    private static void WriteJumpTablesSection(
        Stream output,
        ImmutableArray<DenseIntJumpTable> denseTables,
        ImmutableArray<SparseIntJumpTable> sparseTables,
        ImmutableArray<StringJumpTable> stringTables)
    {
        if (denseTables.IsEmpty && sparseTables.IsEmpty && stringTables.IsEmpty)
        {
            WriteVarUInt64(output, 0UL);
            return;
        }

        using var ms = new MemoryStream(Math.Max(64, (denseTables.Length + sparseTables.Length + stringTables.Length) * 24));
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteVarUInt32(w, (uint)denseTables.Length);
        WriteVarUInt32(w, (uint)sparseTables.Length);
        WriteVarUInt32(w, (uint)stringTables.Length);

        for (int i = 0; i < denseTables.Length; i++)
        {
            DenseIntJumpTable tbl = denseTables[i]
                ?? throw new InvalidDataException($"DenseIntJumpTables[{i}] is null.");
            ImmutableArray<int> targets = tbl.RelTargets;
            if (targets.Length > 0)
            {
                ulong maxSpanMinusOne = unchecked((ulong)long.MaxValue - (ulong)tbl.MinKey);
                if ((ulong)(targets.Length - 1) > maxSpanMinusOne)
                {
                    throw new InvalidDataException(
                        $"DenseIntJumpTables[{i}] key range (MinKey={tbl.MinKey}, Count={targets.Length}) overflows Int64.MaxValue.");
                }
            }

            WriteZigZagInt64(w, tbl.MinKey);
            WriteVarUInt32(w, (uint)targets.Length);
            WriteZigZagInt32(w, tbl.DefaultRelPc);
            for (int k = 0; k < targets.Length; k++)
            {
                WriteZigZagInt32(w, targets[k]);
            }
        }

        for (int i = 0; i < sparseTables.Length; i++)
        {
            SparseIntJumpTable tbl = sparseTables[i]
                ?? throw new InvalidDataException($"SparseIntJumpTables[{i}] is null.");
            ImmutableArray<long> keys = tbl.Keys;
            ImmutableArray<int> targets = tbl.RelTargets;
            if (keys.Length != targets.Length)
            {
                throw new InvalidDataException(
                    $"SparseIntJumpTables[{i}] has mismatched Keys.Length ({keys.Length}) vs RelTargets.Length ({targets.Length}).");
            }

            WriteVarUInt32(w, (uint)keys.Length);
            WriteZigZagInt32(w, tbl.DefaultRelPc);
            if (keys.Length > 0)
            {
                long prev = keys[0];
                WriteZigZagInt64(w, prev);
                for (int k = 1; k < keys.Length; k++)
                {
                    long curr = keys[k];
                    if (curr <= prev)
                    {
                        throw new InvalidDataException(
                            $"SparseIntJumpTables[{i}] keys must be strictly ascending (key[{k}]={curr} <= key[{k - 1}]={prev}).");
                    }

                    // Unsigned diff handles the full [long.MinValue..long.MaxValue] span without signed overflow.
                    ulong diff = unchecked((ulong)curr - (ulong)prev);
                    WriteVarUInt64(w, diff);
                    prev = curr;
                }
            }

            for (int k = 0; k < targets.Length; k++)
            {
                WriteZigZagInt32(w, targets[k]);
            }
        }

        for (int i = 0; i < stringTables.Length; i++)
        {
            StringJumpTable tbl = stringTables[i]
                ?? throw new InvalidDataException($"StringJumpTables[{i}] is null.");
            ImmutableArray<int> strIndices = tbl.StringConstantIndices;
            ImmutableArray<int> targets = tbl.RelTargets;
            if (strIndices.Length != targets.Length)
            {
                throw new InvalidDataException(
                    $"StringJumpTables[{i}] has mismatched StringConstantIndices.Length ({strIndices.Length}) vs RelTargets.Length ({targets.Length}).");
            }

            WriteVarUInt32(w, (uint)strIndices.Length);
            WriteZigZagInt32(w, tbl.DefaultRelPc);
            for (int k = 0; k < strIndices.Length; k++)
            {
                int strIdx = strIndices[k];
                if (strIdx < 0)
                {
                    throw new InvalidDataException(
                        $"StringJumpTables[{i}] entry[{k}] has negative StringConstantIndex {strIdx}.");
                }

                WriteVarUInt32(w, (uint)strIdx);
            }

            for (int k = 0; k < targets.Length; k++)
            {
                WriteZigZagInt32(w, targets[k]);
            }
        }

        w.Flush();
        if (ms.Length > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $"Serialized JumpTables section ({ms.Length} bytes) exceeds hard maximum ({ResourceLimitPolicy.HardMaxByteArrayLength}).");
        }

        WriteVarUInt64(output, (ulong)ms.Length);
        output.Write(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static RentedOrOwnedBuffer ReadJumpTablesSectionBytes(
        Stream input,
        bool hasKnownLength,
        Action maybeReportProgress,
        CancellationToken cancellationToken)
    {
        ulong sectionLenU64 = ReadVarUInt64(input, "Truncated .heb JumpTables section length.");
        if (sectionLenU64 == 0UL)
        {
            return default;
        }

        int sectionLen = ValidateSectionByteLength(
            sectionLenU64,
            minBytes: 3L, // denseCount(1) + sparseCount(1) + strCount(1)
            maxBytes: ResourceLimitPolicy.HardMaxByteArrayLength,
            input,
            "JumpTables");
        return ReadSectionBytes(
            input,
            sectionLen,
            hasKnownLength,
            "Truncated .heb JumpTables section.",
            maybeReportProgress,
            cancellationToken);
    }

    private static DecodedJumpTables DecodeJumpTablesSection(
        ReadOnlySpan<byte> payload,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        CancellationToken cancellationToken)
    {
        if (payload.IsEmpty)
        {
            return DecodedJumpTables.Empty;
        }

        const string truncMsg = "Truncated .heb JumpTables section.";
        int pos = 0;

        uint denseCountU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
        uint sparseCountU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
        uint strCountU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);

        ulong totalTablesU64 = (ulong)denseCountU32 + sparseCountU32 + strCountU32;
        if (totalTablesU64 > (ulong)ResourceLimitPolicy.HardMaxJumpTableCount)
        {
            throw new InvalidDataException(
                $"Invalid .heb JumpTables count {totalTablesU64} (hard limit: 0..{ResourceLimitPolicy.HardMaxJumpTableCount}).");
        }

        // Minimum serialized bytes per table header: Dense=3 (minKey+count+default), Sparse=2 (count+default), String=2 (count+default).
        ulong minTableHeaderBytes = (ulong)denseCountU32 * 3UL + (ulong)sparseCountU32 * 2UL + (ulong)strCountU32 * 2UL;
        if (minTableHeaderBytes > (ulong)(payload.Length - pos))
        {
            throw new InvalidDataException(
                $"Truncated .heb JumpTables section: {totalTablesU64} table(s) require at least {minTableHeaderBytes} bytes, but only {payload.Length - pos} bytes remain.");
        }

        if (totalTablesU64 > (ulong)opts.MaxJumpTableCount)
        {
            state.EnforceSoftLimit(
                ResourceLimitKind.BytecodeJumpTableCount,
                (long)totalTablesU64,
                opts.MaxJumpTableCount,
                "jump tables",
                $"Invalid .heb JumpTables count {totalTablesU64} exceeds soft limit {opts.MaxJumpTableCount} (allowed: 0..{opts.MaxJumpTableCount}).");
        }

        int denseCount = (int)denseCountU32;
        int sparseCount = (int)sparseCountU32;
        int strCount = (int)strCountU32;
        long totalEntries = 0L;

        void ConsumeEntryBudget(uint entryCount, int minBytesPerEntry, int remainingBytes, string label)
        {
            if (entryCount > (uint)ResourceLimitPolicy.HardMaxJumpTableEntryCount
                || totalEntries > ResourceLimitPolicy.HardMaxJumpTableEntryCount - entryCount)
            {
                throw new InvalidDataException(
                    $"Invalid .heb {label} entry count {entryCount} exceeds hard total limit ({ResourceLimitPolicy.HardMaxJumpTableEntryCount}).");
            }

            if ((ulong)entryCount * (ulong)minBytesPerEntry > (ulong)remainingBytes)
            {
                throw new InvalidDataException(
                    $"Truncated .heb {label}: {entryCount} entry(ies) require at least {(ulong)entryCount * (ulong)minBytesPerEntry} bytes, but only {remainingBytes} bytes remain.");
            }

            totalEntries += entryCount;
            if (totalEntries > opts.MaxJumpTableEntryCount)
            {
                state.EnforceSoftLimit(
                    ResourceLimitKind.BytecodeJumpTableEntryCount,
                    totalEntries,
                    opts.MaxJumpTableEntryCount,
                    "jump table entries",
                    $"Invalid .heb JumpTables total entry count {totalEntries} exceeds soft limit {opts.MaxJumpTableEntryCount} (allowed: 0..{opts.MaxJumpTableEntryCount}).");
            }
        }

        ImmutableArray<DenseIntJumpTable> dense;
        if (denseCount == 0)
        {
            dense = ImmutableArray<DenseIntJumpTable>.Empty;
        }
        else
        {
            var arr = new DenseIntJumpTable[denseCount];
            for (int i = 0; i < denseCount; i++)
            {
                if ((i & 0x3FF) == 0x3FF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                long minKey = ReadSpanZigZagInt64(payload, ref pos, truncMsg);
                uint countU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                int defaultRelPc = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                ConsumeEntryBudget(countU32, minBytesPerEntry: 1, payload.Length - pos, "DenseIntJumpTable");

                int count = (int)countU32;
                if (count > 0)
                {
                    ulong maxSpanMinusOne = unchecked((ulong)long.MaxValue - (ulong)minKey);
                    if ((ulong)(count - 1) > maxSpanMinusOne)
                    {
                        throw new InvalidDataException(
                            $"DenseIntJumpTable[{i}] key range (MinKey={minKey}, Count={count}) overflows Int64.MaxValue.");
                    }
                }

                ImmutableArray<int> targets;
                if (count == 0)
                {
                    targets = ImmutableArray<int>.Empty;
                }
                else
                {
                    var tArr = new int[count];
                    for (int k = 0; k < count; k++)
                    {
                        tArr[k] = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                    }

                    targets = ImmutableCollectionsMarshal.AsImmutableArray(tArr);
                }

                arr[i] = new DenseIntJumpTable(minKey, defaultRelPc, targets);
            }

            dense = ImmutableCollectionsMarshal.AsImmutableArray(arr);
        }

        ImmutableArray<SparseIntJumpTable> sparse;
        if (sparseCount == 0)
        {
            sparse = ImmutableArray<SparseIntJumpTable>.Empty;
        }
        else
        {
            var arr = new SparseIntJumpTable[sparseCount];
            for (int i = 0; i < sparseCount; i++)
            {
                if ((i & 0x3FF) == 0x3FF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                uint countU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                int defaultRelPc = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                ConsumeEntryBudget(countU32, minBytesPerEntry: 2, payload.Length - pos, "SparseIntJumpTable");

                int count = (int)countU32;
                ImmutableArray<long> keys;
                ImmutableArray<int> targets;
                if (count == 0)
                {
                    keys = ImmutableArray<long>.Empty;
                    targets = ImmutableArray<int>.Empty;
                }
                else
                {
                    var kArr = new long[count];
                    long prev = ReadSpanZigZagInt64(payload, ref pos, truncMsg);
                    kArr[0] = prev;
                    for (int k = 1; k < count; k++)
                    {
                        ulong diff = ReadSpanVarUInt64(payload, ref pos, truncMsg);
                        if (diff == 0UL)
                        {
                            throw new InvalidDataException(
                                $"SparseIntJumpTable[{i}] entry[{k}] has zero key delta (keys must be strictly ascending).");
                        }

                        ulong maxAllowedDiff = unchecked((ulong)long.MaxValue - (ulong)prev);
                        if (diff > maxAllowedDiff)
                        {
                            throw new InvalidDataException(
                                $"SparseIntJumpTable[{i}] entry[{k}] key delta {diff} overflows Int64.MaxValue from {prev}.");
                        }

                        prev = unchecked((long)((ulong)prev + diff));
                        kArr[k] = prev;
                    }

                    var tArr = new int[count];
                    for (int k = 0; k < count; k++)
                    {
                        tArr[k] = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                    }

                    keys = ImmutableCollectionsMarshal.AsImmutableArray(kArr);
                    targets = ImmutableCollectionsMarshal.AsImmutableArray(tArr);
                }

                arr[i] = new SparseIntJumpTable(defaultRelPc, keys, targets);
            }

            sparse = ImmutableCollectionsMarshal.AsImmutableArray(arr);
        }

        ImmutableArray<StringJumpTable> strings;
        if (strCount == 0)
        {
            strings = ImmutableArray<StringJumpTable>.Empty;
        }
        else
        {
            var arr = new StringJumpTable[strCount];
            for (int i = 0; i < strCount; i++)
            {
                if ((i & 0x3FF) == 0x3FF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                uint countU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                int defaultRelPc = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                ConsumeEntryBudget(countU32, minBytesPerEntry: 2, payload.Length - pos, "StringJumpTable");

                int count = (int)countU32;
                ImmutableArray<int> strIndices;
                ImmutableArray<int> targets;
                if (count == 0)
                {
                    strIndices = ImmutableArray<int>.Empty;
                    targets = ImmutableArray<int>.Empty;
                }
                else
                {
                    var sArr = new int[count];
                    for (int k = 0; k < count; k++)
                    {
                        uint strIdxU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                        if (strIdxU32 > int.MaxValue)
                        {
                            throw new InvalidDataException(
                                $"StringJumpTable[{i}] entry[{k}] StringConstantIndex {strIdxU32} exceeds Int32.MaxValue.");
                        }

                        sArr[k] = (int)strIdxU32;
                    }

                    var tArr = new int[count];
                    for (int k = 0; k < count; k++)
                    {
                        tArr[k] = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                    }

                    strIndices = ImmutableCollectionsMarshal.AsImmutableArray(sArr);
                    targets = ImmutableCollectionsMarshal.AsImmutableArray(tArr);
                }

                arr[i] = new StringJumpTable(defaultRelPc, strIndices, targets);
            }

            strings = ImmutableCollectionsMarshal.AsImmutableArray(arr);
        }

        if (pos != payload.Length)
        {
            throw new InvalidDataException(
                $"Trailing garbage in .heb JumpTables section: consumed {pos} of {payload.Length} bytes.");
        }

        return new DecodedJumpTables(dense, sparse, strings);
    }

    // -------------------------------------------------------------------------
    // IntConstants
    // -------------------------------------------------------------------------

    private static void WriteIntConstants(Stream output, BinaryWriter writer, ReadOnlySpan<long> ints)
    {
        if (ints.IsEmpty)
        {
            return;
        }

        if (BitConverter.IsLittleEndian)
        {
            output.Write(MemoryMarshal.AsBytes(ints));
            return;
        }

        foreach (long value in ints)
        {
            writer.Write(value);
        }

        writer.Flush();
    }

    private static ImmutableArray<long> ReadIntConstants(
        Stream input,
        int intConstCount,
        bool hasKnownLength,
        Action maybeReportProgress,
        CancellationToken cancellationToken)
    {
        if (intConstCount == 0)
        {
            return [];
        }

        const int ChunkLongs = 262_144; // 2 MiB
        if (hasKnownLength)
        {
            var values = new long[intConstCount];
            if (BitConverter.IsLittleEndian)
            {
                int written = 0;
                while (written < intConstCount)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int take = Math.Min(intConstCount - written, ChunkLongs);
                    ReadExactlyOrThrowInvalidData(input, MemoryMarshal.AsBytes(values.AsSpan(written, take)), "Truncated .heb int constant pool.");
                    written += take;
                    maybeReportProgress();
                }
            }
            else
            {
                Span<byte> buf = stackalloc byte[8];
                for (int i = 0; i < intConstCount; i++)
                {
                    ReadExactlyOrThrowInvalidData(input, buf, "Truncated .heb int constant pool.");
                    values[i] = BinaryPrimitives.ReadInt64LittleEndian(buf);
                    if ((i & 0xFFFF) == 0xFFFF)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        maybeReportProgress();
                    }
                }
            }

            return ImmutableCollectionsMarshal.AsImmutableArray(values);
        }

        var builder = CreateSafeBuilder<long>(intConstCount, canPreallocate: false);
        Span<byte> itemBuf = stackalloc byte[8];
        for (int i = 0; i < intConstCount; i++)
        {
            ReadExactlyOrThrowInvalidData(input, itemBuf, "Truncated .heb int constant pool.");
            builder.Add(BinaryPrimitives.ReadInt64LittleEndian(itemBuf));
            if ((i & 0xFFFF) == 0xFFFF)
            {
                cancellationToken.ThrowIfCancellationRequested();
                maybeReportProgress();
            }
        }

        return builder.ToImmutable();
    }

    // -------------------------------------------------------------------------
    // StringConstants — Order-Preserving SoA Blob
    // -------------------------------------------------------------------------

    private static void WriteStringConstantsSoA(Stream output, ReadOnlySpan<string> strings)
    {
        if (strings.IsEmpty)
        {
            WriteVarUInt64(output, 0UL);
            return;
        }

        int count = strings.Length;
        int[] lengths = ArrayPool<int>.Shared.Rent(count);
        try
        {
            long headerBytes = 0;
            long utf8Bytes = 0;
            for (int i = 0; i < count; i++)
            {
                string? s = strings[i];
                int len = string.IsNullOrEmpty(s) ? 0 : Encoding.UTF8.GetByteCount(s);
                lengths[i] = len;
                headerBytes += GetVarUInt32ByteCount((uint)len);
                utf8Bytes += len;
            }

            long totalSectionBytes = checked(headerBytes + utf8Bytes);
            if (totalSectionBytes > ResourceLimitPolicy.HardMaxByteArrayLength)
            {
                throw new InvalidDataException(
                    $"Serialized StringConstants SoA section ({totalSectionBytes} bytes) exceeds hard maximum ({ResourceLimitPolicy.HardMaxByteArrayLength}).");
            }

            WriteVarUInt64(output, (ulong)totalSectionBytes);
            WriteSoAStringBlobBody(output, strings, lengths.AsSpan(0, count));
        }
        finally
        {
            ArrayPool<int>.Shared.Return(lengths);
        }
    }

    private static void WriteSoAStringBlobBody(Stream output, ReadOnlySpan<string> strings, ReadOnlySpan<int> lengths)
    {
        byte[] flushBuf = ArrayPool<byte>.Shared.Rent(CompactWriteFlushBufferBytes);
        try
        {
            int pos = 0;
            for (int i = 0; i < lengths.Length; i++)
            {
                if (flushBuf.Length - pos < 5)
                {
                    output.Write(flushBuf, 0, pos);
                    pos = 0;
                }

                pos += WriteVarUInt32ToSpan((uint)lengths[i], flushBuf.AsSpan(pos));
            }

            for (int i = 0; i < strings.Length; i++)
            {
                int byteLen = lengths[i];
                if (byteLen == 0)
                {
                    continue;
                }

                string s = strings[i]!;
                if (byteLen <= flushBuf.Length - pos)
                {
                    pos += Encoding.UTF8.GetBytes(s.AsSpan(), flushBuf.AsSpan(pos));
                }
                else
                {
                    if (pos > 0)
                    {
                        output.Write(flushBuf, 0, pos);
                        pos = 0;
                    }

                    if (byteLen <= flushBuf.Length)
                    {
                        pos = Encoding.UTF8.GetBytes(s.AsSpan(), flushBuf);
                    }
                    else
                    {
                        byte[] big = ArrayPool<byte>.Shared.Rent(byteLen);
                        try
                        {
                            int written = Encoding.UTF8.GetBytes(s.AsSpan(), big);
                            output.Write(big, 0, written);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(big);
                        }
                    }
                }
            }

            if (pos > 0)
            {
                output.Write(flushBuf, 0, pos);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flushBuf);
        }
    }

    private static void WriteSoAStringBlob(Stream output, IReadOnlyList<string> strings)
    {
        int count = strings.Count;
        if (count == 0)
        {
            return;
        }

        int[] lengths = ArrayPool<int>.Shared.Rent(count);
        byte[] flushBuf = ArrayPool<byte>.Shared.Rent(CompactWriteFlushBufferBytes);
        try
        {
            int pos = 0;
            for (int i = 0; i < count; i++)
            {
                string? s = strings[i];
                int len = string.IsNullOrEmpty(s) ? 0 : Encoding.UTF8.GetByteCount(s);
                lengths[i] = len;
                if (flushBuf.Length - pos < 5)
                {
                    output.Write(flushBuf, 0, pos);
                    pos = 0;
                }

                pos += WriteVarUInt32ToSpan((uint)len, flushBuf.AsSpan(pos));
            }

            for (int i = 0; i < count; i++)
            {
                int byteLen = lengths[i];
                if (byteLen == 0)
                {
                    continue;
                }

                string s = strings[i]!;
                if (byteLen <= flushBuf.Length - pos)
                {
                    pos += Encoding.UTF8.GetBytes(s.AsSpan(), flushBuf.AsSpan(pos));
                }
                else
                {
                    if (pos > 0)
                    {
                        output.Write(flushBuf, 0, pos);
                        pos = 0;
                    }

                    if (byteLen <= flushBuf.Length)
                    {
                        pos = Encoding.UTF8.GetBytes(s.AsSpan(), flushBuf);
                    }
                    else
                    {
                        byte[] big = ArrayPool<byte>.Shared.Rent(byteLen);
                        try
                        {
                            int written = Encoding.UTF8.GetBytes(s.AsSpan(), big);
                            output.Write(big, 0, written);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(big);
                        }
                    }
                }
            }

            if (pos > 0)
            {
                output.Write(flushBuf, 0, pos);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flushBuf);
            ArrayPool<int>.Shared.Return(lengths);
        }
    }

    private static ImmutableArray<string> DecodeStringConstantsSoA(
        ReadOnlySpan<byte> payload,
        int strConstCount,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        CancellationToken cancellationToken)
    {
        if (strConstCount == 0)
        {
            if (!payload.IsEmpty)
            {
                throw new InvalidDataException("Non-empty StringConstants section for zero StringConstantCount.");
            }

            return [];
        }

        int pos = 0;
        string[] result = DecodeSoAStringBlob(
            payload,
            ref pos,
            strConstCount,
            requireExactEnd: true,
            "StringConstants",
            opts,
            state,
            cancellationToken);
        return ImmutableCollectionsMarshal.AsImmutableArray(result);
    }

    private static string[] DecodeSoAStringBlob(
        ReadOnlySpan<byte> payload,
        ref int pos,
        int count,
        bool requireExactEnd,
        string sectionLabel,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        CancellationToken cancellationToken)
    {
        if (count == 0)
        {
            if (requireExactEnd && pos != payload.Length)
            {
                throw new InvalidDataException($"Trailing garbage in .heb {sectionLabel} blob.");
            }

            return [];
        }

        if (payload.Length - pos < count)
        {
            throw new InvalidDataException($"Truncated .heb {sectionLabel} length table.");
        }

        string truncMsg = $"Truncated .heb {sectionLabel} length table.";
        int[] lengths = ArrayPool<int>.Shared.Rent(count);
        try
        {
            long totalUtf8 = 0;
            int maxLen = 0;
            for (int i = 0; i < count; i++)
            {
                uint len = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                if (len > (uint)ResourceLimitPolicy.HardMaxStringByteLength)
                {
                    throw new InvalidDataException(
                        $"UTF-8 string byte length {len} exceeds hard maximum ({ResourceLimitPolicy.HardMaxStringByteLength}) in .heb {sectionLabel}.");
                }

                int intLen = (int)len;
                lengths[i] = intLen;
                if (intLen > maxLen)
                {
                    maxLen = intLen;
                }

                totalUtf8 += intLen;
                if (totalUtf8 > payload.Length - pos)
                {
                    throw new InvalidDataException(
                        $"Truncated .heb {sectionLabel} UTF-8 blob: declared bytes exceed section boundary.");
                }
            }

            if (requireExactEnd && pos + totalUtf8 != payload.Length)
            {
                throw new InvalidDataException(
                    $"Trailing garbage in .heb {sectionLabel} section: consumed {pos + totalUtf8} of {payload.Length} bytes.");
            }

            if (maxLen > opts.MaxStringByteLength)
            {
                state.EnforceSoftLimit(
                    ResourceLimitKind.BytecodeStringByteLength,
                    maxLen,
                    opts.MaxStringByteLength,
                    "bytes",
                    $"UTF-8 string byte length {maxLen} exceeds MaxStringByteLength ({opts.MaxStringByteLength}) in .heb {sectionLabel}.");
            }

            var strings = new string[count];
            for (int i = 0; i < count; i++)
            {
                int byteLen = lengths[i];
                strings[i] = byteLen == 0
                    ? string.Empty
                    : Encoding.UTF8.GetString(payload.Slice(pos, byteLen));
                pos += byteLen;
                if ((i & 0x3FFF) == 0x3FFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            return strings;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(lengths);
        }
    }

    // -------------------------------------------------------------------------
    // Metadata — MetaV4NoDup
    // -------------------------------------------------------------------------

    private static void WriteMetadataSection(
        Stream output,
        ImmutableArray<FunctionDescriptor> functions,
        ImmutableArray<VariableSlotDescriptor> staticVariables,
        ImmutableArray<EventFunctionGroup> eventGroups,
        ImmutableArray<string> definedMacros,
        ImmutableArray<string> definedMacroBodies)
    {
        int funcCount = functions.Length;
        int staticCount = staticVariables.Length;

        bool nonDenseStaticIds = false;
        for (int i = 0; i < staticCount; i++)
        {
            if (staticVariables[i].SlotId != i)
            {
                nonDenseStaticIds = true;
                break;
            }
        }

        bool nonDenseFuncIds = false;
        var funcNames = funcCount == 0 ? Array.Empty<string>() : new string[funcCount];
        var funcNameToFirstIdx = new Dictionary<string, int>(funcCount, StringComparer.Ordinal);
        for (int i = 0; i < funcCount; i++)
        {
            FunctionDescriptor f = functions[i];
            if (f.FunctionId != i)
            {
                nonDenseFuncIds = true;
            }

            string fName = f.Name ?? string.Empty;
            funcNames[i] = fName;
            funcNameToFirstIdx.TryAdd(fName, i);
        }

        // Order-preserving short symbol table (interned on load to eliminate duplicate ARG:0, LOCAL, etc.).
        var shortSyms = new List<string>(256);
        var symIndexMap = new Dictionary<string, int>(256, StringComparer.Ordinal);
        int InternSym(string s)
        {
            s ??= string.Empty;
            if (!symIndexMap.TryGetValue(s, out int idx))
            {
                idx = shortSyms.Count;
                shortSyms.Add(s);
                symIndexMap[s] = idx;
            }

            return idx;
        }

        // Pre-plan static variable name splitting (PREFIX@FUNCNAME -> (prefixSymIdx, ownerFuncIdx)) and SlotId lookup.
        var staticSplitPrefixes = staticCount == 0 ? Array.Empty<string?>() : new string?[staticCount];
        var staticNameSymIndices = staticCount == 0 ? Array.Empty<int>() : new int[staticCount];
        var staticOwnerFuncIndices = staticCount == 0 ? Array.Empty<int>() : new int[staticCount];
        Dictionary<int, int>? sparseStaticIdxBySlotId = nonDenseStaticIds ? new Dictionary<int, int>(staticCount) : null;

        for (int i = 0; i < staticCount; i++)
        {
            VariableSlotDescriptor sv = staticVariables[i];
            if (sparseStaticIdxBySlotId is not null)
            {
                sparseStaticIdxBySlotId.TryAdd(sv.SlotId, i);
            }

            string name = sv.Name ?? string.Empty;
            int atIdx = name.IndexOf('@');
            if (atIdx > 0 && atIdx + 1 < name.Length && funcNameToFirstIdx.TryGetValue(name[(atIdx + 1)..], out int ownerIdx))
            {
                string prefix = name[..atIdx];
                staticSplitPrefixes[i] = prefix;
                staticNameSymIndices[i] = InternSym(prefix);
                staticOwnerFuncIndices[i] = ownerIdx;
            }
            else
            {
                staticSplitPrefixes[i] = null;
                staticNameSymIndices[i] = InternSym(name);
                staticOwnerFuncIndices[i] = -1;
            }
        }

        // Encode StaticVariables, Functions, HeaderLocations, EventGroups, DefinedMacros into body buffer
        // while collecting all parameter & inline-local symbols into shortSyms in strictly deterministic order.
        using var bodyStream = new MemoryStream(Math.Max(256, funcCount * 16 + staticCount * 8));
        using var bw = new BinaryWriter(bodyStream, Encoding.UTF8, leaveOpen: true);

        // 4. StaticVariables
        for (int i = 0; i < staticCount; i++)
        {
            VariableSlotDescriptor sv = staticVariables[i];
            if (nonDenseStaticIds)
            {
                WriteZigZagInt32(bw, sv.SlotId);
            }

            bool isLiteral = staticOwnerFuncIndices[i] < 0;
            ImmutableArray<int> dims = sv.Dimensions.IsDefault ? [] : sv.Dimensions;
            int dimBits = dims.Length < 3 ? dims.Length : 3;
            byte headerByte = (byte)(((int)sv.ValueKind & 0x03)
                | (((int)sv.Scope & 0x07) << 2)
                | (isLiteral ? (1 << 5) : 0)
                | (dimBits << 6));
            bw.Write(headerByte);

            bool hasDefInts = !sv.DefaultIntValues.IsDefaultOrEmpty;
            bool hasDefStrs = !sv.DefaultStrValues.IsDefaultOrEmpty;
            byte flagsByte = 0;
            if (sv.IsCharaData) flagsByte |= 1 << 0;
            if (sv.IsSavedata) flagsByte |= 1 << 1;
            if (sv.IsGlobal) flagsByte |= 1 << 2;
            if (sv.IsConst) flagsByte |= 1 << 3;
            if (hasDefInts) flagsByte |= 1 << 4;
            if (hasDefStrs) flagsByte |= 1 << 5;
            if (sv.IsGameDefined) flagsByte |= 1 << 6;
            bw.Write(flagsByte);

            WriteVarUInt32(bw, (uint)staticNameSymIndices[i]);
            if (!isLiteral)
            {
                WriteVarUInt32(bw, (uint)staticOwnerFuncIndices[i]);
            }

            if (dimBits == 3)
            {
                WriteVarUInt32(bw, (uint)dims.Length);
            }

            for (int d = 0; d < dims.Length; d++)
            {
                WriteZigZagInt32(bw, dims[d]);
            }

            if (hasDefInts)
            {
                WriteVarUInt32(bw, (uint)sv.DefaultIntValues.Length);
                for (int k = 0; k < sv.DefaultIntValues.Length; k++)
                {
                    WriteZigZagInt64(bw, sv.DefaultIntValues[k]);
                }
            }

            if (hasDefStrs)
            {
                WriteVarUInt32(bw, (uint)sv.DefaultStrValues.Length);
                for (int k = 0; k < sv.DefaultStrValues.Length; k++)
                {
                    WriteVarUtf8String(bw, sv.DefaultStrValues[k] ?? string.Empty);
                }
            }
        }

        // 5. FunctionDescriptors (sequential EntryPc delta OR ICF isSharedBody + canonicalFuncIdx)
        var firstFuncByBody = new Dictionary<(int EntryPc, int InstructionCount), int>();
        var inlineLocalsScratch = new List<VariableSlotDescriptor>(8);
        var staticLocalRefsScratch = new List<ulong>(8);
        int runningPc = 0;
        bool hasAnyHeaderLoc = false;

        for (int i = 0; i < funcCount; i++)
        {
            FunctionDescriptor f = functions[i];
            if (f.HeaderFileId != -1 || f.HeaderLineNo != 0)
            {
                hasAnyHeaderLoc = true;
            }

            if (nonDenseFuncIds)
            {
                WriteZigZagInt32(bw, f.FunctionId);
            }

            int retBits = f.MethodReturnKind switch
            {
                null => 0,
                VariableValueKind.Int => 1,
                VariableValueKind.Str => 2,
                VariableValueKind.Real => 3,
                _ => throw new InvalidDataException($"Invalid MethodReturnKind {(byte)f.MethodReturnKind.Value} on function '{f.Name}'."),
            };

            bool hasEventFlags = f.EventFlags != EventDirectiveFlags.None;
            int canonicalFuncIdx = 0;
            bool isSharedBody = f.InstructionCount > 0
                && firstFuncByBody.TryGetValue((f.EntryPc, f.InstructionCount), out canonicalFuncIdx);
            if (!isSharedBody && f.InstructionCount > 0)
            {
                firstFuncByBody.TryAdd((f.EntryPc, f.InstructionCount), i);
            }

            int entryPcDelta = unchecked(f.EntryPc - runningPc);
            bool hasNonZeroDelta = !isSharedBody && entryPcDelta != 0;
            bool hasArgSlotIds = f.ArgSlotId != -1 || f.ArgsSlotId != -1 || f.ArgfSlotId != -1;
            ImmutableArray<FunctionParameterDescriptor> parameters = f.Parameters.IsDefault ? [] : f.Parameters;
            ImmutableArray<VariableSlotDescriptor> locals = f.LocalVariables.IsDefault ? [] : f.LocalVariables;
            bool hasParamsOrLocals = !parameters.IsEmpty || !locals.IsEmpty;

            byte fnFlags = 0;
            if (f.IsMethodFunction) fnFlags |= 1 << 0;
            fnFlags |= (byte)(retBits << 1);
            if (hasEventFlags) fnFlags |= 1 << 3;
            if (isSharedBody) fnFlags |= 1 << 4;
            if (hasNonZeroDelta) fnFlags |= 1 << 5;
            if (hasArgSlotIds) fnFlags |= 1 << 6;
            if (hasParamsOrLocals) fnFlags |= 1 << 7;
            bw.Write(fnFlags);

            if (hasEventFlags)
            {
                bw.Write((byte)f.EventFlags);
            }

            if (isSharedBody)
            {
                WriteVarUInt32(bw, (uint)canonicalFuncIdx);
            }
            else
            {
                if (hasNonZeroDelta)
                {
                    WriteZigZagInt32(bw, entryPcDelta);
                }

                WriteZigZagInt32(bw, f.InstructionCount);
                runningPc = unchecked(f.EntryPc + f.InstructionCount);
            }

            WriteVarUInt32(bw, f.IntRegisterCount);
            WriteVarUInt32(bw, f.StrRegisterCount);

            if (hasArgSlotIds)
            {
                WriteZigZagInt32(bw, f.ArgSlotId);
                WriteZigZagInt32(bw, f.ArgsSlotId);
                WriteZigZagInt32(bw, f.ArgfSlotId);
            }

            if (hasParamsOrLocals)
            {
                WriteVarUInt32(bw, (uint)parameters.Length);
                for (int p = 0; p < parameters.Length; p++)
                {
                    FunctionParameterDescriptor param = parameters[p];
                    WriteVarUInt32(bw, (uint)InternSym(param.Name));
                    bool hasDefInt = param.DefaultIntValue != 0L;
                    bool hasDefStr = param.DefaultStrValue is not null;
                    byte pFlags = (byte)((int)param.ValueKind & 0x03);
                    if (param.IsByRef) pFlags |= 1 << 2;
                    if (param.HasDefaultValue) pFlags |= 1 << 3;
                    if (hasDefInt) pFlags |= 1 << 4;
                    if (hasDefStr) pFlags |= 1 << 5;
                    bw.Write(pFlags);
                    WriteZigZagInt32(bw, param.RegisterOrSlotIndex);
                    if (hasDefInt)
                    {
                        WriteZigZagInt64(bw, param.DefaultIntValue);
                    }

                    if (hasDefStr)
                    {
                        WriteVarUtf8String(bw, param.DefaultStrValue!);
                    }
                }

                // Split LocalVariables: keep FunctionDynamic / Reference / Constant (private #DIM CONST!) inline,
                // and deduplicate FunctionStatic entries matching StaticVariables into a compact SlotId reference list.
                // Shared #EVENT FunctionStatic slots are emitted per duplicate FunctionId so every handler retains visibility.
                inlineLocalsScratch.Clear();
                staticLocalRefsScratch.Clear();
                HashSet<ulong>? seenStaticRefs = locals.Length > 8 ? [] : null;

                for (int l = 0; l < locals.Length; l++)
                {
                    VariableSlotDescriptor lv = locals[l];
                    int matchedStaticIdx = -1;
                    if (lv.Scope == VariableScopeKind.FunctionStatic)
                    {
                        if (!nonDenseStaticIds)
                        {
                            if ((uint)lv.SlotId < (uint)staticCount)
                            {
                                matchedStaticIdx = lv.SlotId;
                            }
                        }
                        else if (sparseStaticIdxBySlotId!.TryGetValue(lv.SlotId, out int sIdx))
                        {
                            matchedStaticIdx = sIdx;
                        }
                    }

                    if (matchedStaticIdx >= 0
                        && TryMatchStaticLocalRef(lv, staticVariables[matchedStaticIdx], staticSplitPrefixes[matchedStaticIdx], out bool useShortName))
                    {
                        ulong encodedRef = ((ulong)(uint)matchedStaticIdx << 1) | (useShortName ? 1UL : 0UL);
                        if (seenStaticRefs is not null)
                        {
                            if (seenStaticRefs.Add(encodedRef))
                            {
                                staticLocalRefsScratch.Add(encodedRef);
                            }
                        }
                        else if (!staticLocalRefsScratch.Contains(encodedRef))
                        {
                            staticLocalRefsScratch.Add(encodedRef);
                        }
                    }
                    else
                    {
                        inlineLocalsScratch.Add(lv);
                    }
                }

                WriteVarUInt32(bw, (uint)inlineLocalsScratch.Count);
                for (int l = 0; l < inlineLocalsScratch.Count; l++)
                {
                    VariableSlotDescriptor lv = inlineLocalsScratch[l];
                    WriteZigZagInt32(bw, lv.SlotId);
                    WriteVarUInt32(bw, (uint)InternSym(lv.Name));
                    ImmutableArray<int> dims = lv.Dimensions.IsDefault ? [] : lv.Dimensions;
                    int dimBits = dims.Length < 3 ? dims.Length : 3;
                    byte kindScopeDim = (byte)(((int)lv.ValueKind & 0x03)
                        | (((int)lv.Scope & 0x07) << 2)
                        | (dimBits << 5));
                    bw.Write(kindScopeDim);

                    bool hasDefInts = !lv.DefaultIntValues.IsDefaultOrEmpty;
                    bool hasDefStrs = !lv.DefaultStrValues.IsDefaultOrEmpty;
                    byte lFlags = 0;
                    if (lv.IsCharaData) lFlags |= 1 << 0;
                    if (lv.IsSavedata) lFlags |= 1 << 1;
                    if (lv.IsGlobal) lFlags |= 1 << 2;
                    if (lv.IsConst) lFlags |= 1 << 3;
                    if (hasDefInts) lFlags |= 1 << 4;
                    if (hasDefStrs) lFlags |= 1 << 5;
                    if (lv.IsGameDefined) lFlags |= 1 << 6;
                    bw.Write(lFlags);

                    if (dimBits == 3)
                    {
                        WriteVarUInt32(bw, (uint)dims.Length);
                    }

                    for (int d = 0; d < dims.Length; d++)
                    {
                        WriteZigZagInt32(bw, dims[d]);
                    }

                    if (hasDefInts)
                    {
                        WriteVarUInt32(bw, (uint)lv.DefaultIntValues.Length);
                        for (int k = 0; k < lv.DefaultIntValues.Length; k++)
                        {
                            WriteZigZagInt64(bw, lv.DefaultIntValues[k]);
                        }
                    }

                    if (hasDefStrs)
                    {
                        WriteVarUInt32(bw, (uint)lv.DefaultStrValues.Length);
                        for (int k = 0; k < lv.DefaultStrValues.Length; k++)
                        {
                            WriteVarUtf8String(bw, lv.DefaultStrValues[k] ?? string.Empty);
                        }
                    }
                }

                WriteVarUInt32(bw, (uint)staticLocalRefsScratch.Count);
                for (int r = 0; r < staticLocalRefsScratch.Count; r++)
                {
                    WriteVarUInt64(bw, staticLocalRefsScratch[r]);
                }
            }
        }

        // 6. Function header locations — SoA delta+ZigZag varint (omitted when all are (-1, 0)).
        if (!hasAnyHeaderLoc || funcCount == 0)
        {
            bw.Write((byte)0);
        }
        else
        {
            bw.Write((byte)1);
            int prevFileId = -1;
            for (int i = 0; i < funcCount; i++)
            {
                int fileId = functions[i].HeaderFileId;
                WriteZigZagInt32(bw, unchecked(fileId - prevFileId));
                prevFileId = fileId;
            }

            int prevLineNo = 0;
            for (int i = 0; i < funcCount; i++)
            {
                int lineNo = functions[i].HeaderLineNo;
                WriteZigZagInt32(bw, unchecked(lineNo - prevLineNo));
                prevLineNo = lineNo;
            }
        }

        // 7. EventGroups (deterministic order)
        WriteVarUInt32(bw, (uint)eventGroups.Length);
        for (int g = 0; g < eventGroups.Length; g++)
        {
            EventFunctionGroup grp = eventGroups[g];
            WriteVarUtf8String(bw, grp.EventName);
            ImmutableArray<EventHandlerEntry> handlers = grp.OrderedHandlers.IsDefault ? [] : grp.OrderedHandlers;
            WriteVarUInt32(bw, (uint)handlers.Length);
            for (int h = 0; h < handlers.Length; h++)
            {
                EventHandlerEntry entry = handlers[h];
                WriteZigZagInt32(bw, entry.FunctionId);
                bw.Write((byte)entry.Flags);
                WriteZigZagInt32(bw, entry.DefinitionOrder);
            }
        }

        // 8. DefinedMacros: count, names (SoA blob), then their replacement texts (SoA blob of the same count)
        WriteVarUInt32(bw, (uint)definedMacros.Length);
        bw.Flush();
        WriteSoAStringBlob(bodyStream, definedMacros);
        WriteSoAStringBlob(bodyStream, definedMacroBodies);

        // Prefix: metaFlags + shortSymTable + funcNames SoA blob
        using var prefixStream = new MemoryStream(Math.Max(64, shortSyms.Count * 12 + funcCount * 16));
        byte metaFlags = (byte)((nonDenseStaticIds ? (1 << 0) : 0) | (nonDenseFuncIds ? (1 << 1) : 0));
        prefixStream.WriteByte(metaFlags);
        WriteVarUInt32(prefixStream, (uint)shortSyms.Count);
        WriteSoAStringBlob(prefixStream, shortSyms);
        WriteSoAStringBlob(prefixStream, funcNames);

        long totalMetaBytes = checked(prefixStream.Length + bodyStream.Length);
        if (totalMetaBytes > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $"Serialized Metadata section ({totalMetaBytes} bytes) exceeds hard maximum ({ResourceLimitPolicy.HardMaxByteArrayLength}).");
        }

        WriteVarUInt64(output, (ulong)totalMetaBytes);
        output.Write(prefixStream.GetBuffer(), 0, (int)prefixStream.Length);
        output.Write(bodyStream.GetBuffer(), 0, (int)bodyStream.Length);
    }

    private static DecodedMetadata DecodeMetadataSection(
        ReadOnlySpan<byte> payload,
        int funcCount,
        int staticVarCount,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        CancellationToken cancellationToken)
    {
        const string truncMsg = "Truncated .heb Metadata section.";
        int pos = 0;

        byte metaFlags = ReadSpanByte(payload, ref pos, truncMsg);
        if ((metaFlags & 0xFC) != 0)
        {
            throw new InvalidDataException($"Unsupported .heb Metadata flags 0x{metaFlags:X2}: reserved bits must be zero.");
        }

        bool nonDenseStaticIds = (metaFlags & (1 << 0)) != 0;
        bool nonDenseFuncIds = (metaFlags & (1 << 1)) != 0;

        // 1. ShortSymTable (order-preserving, interned inside shortSyms[] for shared string references).
        uint symCountU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
        int symCount = ValidateSpanHardCount(
            symCountU32,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            payload.Length - pos,
            1,
            "MetadataShortSymbolCount");
        string[] shortSyms = DecodeSoAStringBlob(
            payload,
            ref pos,
            symCount,
            requireExactEnd: false,
            "MetadataShortSymbols",
            opts,
            state,
            cancellationToken);

        // 2. FunctionNames SoA blob.
        string[] funcNames = DecodeSoAStringBlob(
            payload,
            ref pos,
            funcCount,
            requireExactEnd: false,
            "MetadataFunctionNames",
            opts,
            state,
            cancellationToken);

        // 3. StaticVariables.
        long scopedNameText = 0;
        long staticRefTotal = 0;
        VariableSlotDescriptor?[]? shortNamed = null;
        var staticVars = staticVarCount == 0 ? Array.Empty<VariableSlotDescriptor>() : new VariableSlotDescriptor[staticVarCount];
        var staticSplitPrefixes = staticVarCount == 0 ? Array.Empty<string?>() : new string?[staticVarCount];

        for (int i = 0; i < staticVarCount; i++)
        {
            if ((i & 0x1FFF) == 0x1FFF)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int slotId = nonDenseStaticIds ? ReadSpanZigZagInt32(payload, ref pos, truncMsg) : i;
            byte headerByte = ReadSpanByte(payload, ref pos, truncMsg);
            byte rawKind = (byte)(headerByte & 0x03);
            if (rawKind > (byte)VariableValueKind.Real)
            {
                throw new InvalidDataException($"Invalid static variable ValueKind {rawKind} at index {i}. The file is damaged or needs a newer Hypera.");
            }

            var valueKind = (VariableValueKind)rawKind;
            var scope = (VariableScopeKind)((headerByte >> 2) & 0x07);
            bool isLiteral = (headerByte & (1 << 5)) != 0;
            int dimBits = (headerByte >> 6) & 0x03;

            byte flagsByte = ReadSpanByte(payload, ref pos, truncMsg);
            if ((flagsByte & 0x80) != 0)
            {
                throw new InvalidDataException($"Invalid reserved bits in static variable flags 0x{flagsByte:X2} at index {i}.");
            }

            uint symIdx = ReadSpanVarUInt32(payload, ref pos, truncMsg);
            if (symIdx >= (uint)symCount)
            {
                throw new InvalidDataException($"Static variable symbol index {symIdx} out of range (count={symCount}).");
            }

            string name;
            if (isLiteral)
            {
                name = shortSyms[symIdx];
                staticSplitPrefixes[i] = null;
            }
            else
            {
                uint ownerFuncIdx = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                if (ownerFuncIdx >= (uint)funcCount)
                {
                    throw new InvalidDataException($"Static variable ownerFuncId {ownerFuncIdx} out of range (FunctionCount={funcCount}).");
                }

                string prefix = shortSyms[symIdx];
                staticSplitPrefixes[i] = prefix;
                scopedNameText += prefix.Length + 1 + funcNames[ownerFuncIdx].Length;
                if (scopedNameText > opts.MaxScopedNameTextLength)
                {
                    throw new InvalidDataException(
                        $"Invalid .heb module: the names of its static variables take more than {opts.MaxScopedNameTextLength} characters.");
                }

                name = string.Concat(prefix, "@", funcNames[ownerFuncIdx]);
            }

            int dimCount = dimBits < 3
                ? ValidateSpanHardCount((uint)dimBits, opts.MaxArrayDimensions, payload.Length - pos, 1, "VariableDimensionsCount")
                : ValidateSpanHardCount(ReadSpanVarUInt32(payload, ref pos, truncMsg), opts.MaxArrayDimensions, payload.Length - pos, 1, "VariableDimensionsCount");

            ImmutableArray<int> dims = ReadSpanDimensions(payload, ref pos, dimCount, truncMsg);
            ImmutableArray<long> defInts = (flagsByte & (1 << 4)) != 0
                ? ReadSpanDefaultInts(payload, ref pos, opts, state, truncMsg)
                : default;
            ImmutableArray<string> defStrs = (flagsByte & (1 << 5)) != 0
                ? ReadSpanDefaultStrs(payload, ref pos, opts, state, truncMsg)
                : default;

            staticVars[i] = new VariableSlotDescriptor(
                slotId,
                name,
                valueKind,
                scope,
                dims,
                IsCharaData: (flagsByte & (1 << 0)) != 0,
                IsSavedata: (flagsByte & (1 << 1)) != 0,
                IsGlobal: (flagsByte & (1 << 2)) != 0,
                IsConst: (flagsByte & (1 << 3)) != 0,
                DefaultIntValues: defInts,
                DefaultStrValues: defStrs,
                IsGameDefined: (flagsByte & (1 << 6)) != 0);
        }

        // 4. FunctionDescriptors.
        var functions = funcCount == 0 ? Array.Empty<FunctionDescriptor>() : new FunctionDescriptor[funcCount];
        int runningPc = 0;

        for (int i = 0; i < funcCount; i++)
        {
            if ((i & 0x7FF) == 0x7FF)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int fnId = nonDenseFuncIds ? ReadSpanZigZagInt32(payload, ref pos, truncMsg) : i;
            string fnName = funcNames[i];
            byte fnFlags = ReadSpanByte(payload, ref pos, truncMsg);

            bool isMethod = (fnFlags & (1 << 0)) != 0;
            VariableValueKind? retKind = ((fnFlags >> 1) & 0x03) switch
            {
                0 => null,
                1 => VariableValueKind.Int,
                2 => VariableValueKind.Str,
                _ => VariableValueKind.Real,
            };
            bool hasEventFlags = (fnFlags & (1 << 3)) != 0;
            bool isSharedBody = (fnFlags & (1 << 4)) != 0;
            bool hasNonZeroDelta = (fnFlags & (1 << 5)) != 0;
            bool hasArgSlotIds = (fnFlags & (1 << 6)) != 0;
            bool hasParamsOrLocals = (fnFlags & (1 << 7)) != 0;

            var eventFlags = hasEventFlags ? (EventDirectiveFlags)ReadSpanByte(payload, ref pos, truncMsg) : EventDirectiveFlags.None;

            int entryPc;
            int insnCount;
            if (isSharedBody)
            {
                if (hasNonZeroDelta)
                {
                    throw new InvalidDataException($"Function '{fnName}' (#{i}) cannot set both isSharedBody and hasNonZeroEntryPcDelta.");
                }

                uint canonicalIdx = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                if (canonicalIdx >= (uint)i)
                {
                    throw new InvalidDataException(
                        $"Function '{fnName}' (#{i}) references invalid canonical ICF function index {canonicalIdx} (must be < {i}).");
                }

                FunctionDescriptor canonical = functions[canonicalIdx];
                entryPc = canonical.EntryPc;
                insnCount = canonical.InstructionCount;
            }
            else
            {
                int delta = hasNonZeroDelta ? ReadSpanZigZagInt32(payload, ref pos, truncMsg) : 0;
                entryPc = unchecked(runningPc + delta);
                insnCount = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                runningPc = unchecked(entryPc + insnCount);
            }

            uint intRegU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
            uint strRegU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
            if (intRegU32 > ushort.MaxValue || strRegU32 > ushort.MaxValue
                || intRegU32 > (uint)opts.MaxRegisterCount || strRegU32 > (uint)opts.MaxRegisterCount)
            {
                throw new InvalidDataException(
                    $"Function '{fnName}' register count (int={intRegU32}, str={strRegU32}) exceeds MaxRegisterCount ({opts.MaxRegisterCount}).");
            }

            int argSlotId = -1;
            int argsSlotId = -1;
            int argfSlotId = -1;
            if (hasArgSlotIds)
            {
                argSlotId = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                argsSlotId = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                argfSlotId = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
            }

            ImmutableArray<FunctionParameterDescriptor> parameters = [];
            ImmutableArray<VariableSlotDescriptor> locals = [];
            if (hasParamsOrLocals)
            {
                int paramCount = ValidateSpanCount(
                    ReadSpanVarUInt32(payload, ref pos, truncMsg),
                    opts.MaxParametersPerFunction,
                    ResourceLimitPolicy.HardMaxMetadataListCount,
                    ResourceLimitKind.BytecodeParametersPerFunction,
                    "parameters",
                    payload.Length - pos,
                    MinParameterBytes,
                    "FunctionParameterCount",
                    state);
                if (paramCount > 0)
                {
                    var paramArr = new FunctionParameterDescriptor[paramCount];
                    for (int p = 0; p < paramCount; p++)
                    {
                        uint pNameIdx = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                        if (pNameIdx >= (uint)symCount)
                        {
                            throw new InvalidDataException($"Parameter symbol index {pNameIdx} out of range (count={symCount}).");
                        }

                        byte pFlags = ReadSpanByte(payload, ref pos, truncMsg);
                        if ((pFlags & 0xC0) != 0)
                        {
                            throw new InvalidDataException($"Invalid reserved bits in parameter flags 0x{pFlags:X2}.");
                        }

                        byte pKindRaw = (byte)(pFlags & 0x03);
                        if (pKindRaw > (byte)VariableValueKind.Real)
                        {
                            throw new InvalidDataException($"Invalid parameter ValueKind {pKindRaw}.");
                        }

                        bool isByRef = (pFlags & (1 << 2)) != 0;
                        bool hasDefault = (pFlags & (1 << 3)) != 0;
                        bool hasDefInt = (pFlags & (1 << 4)) != 0;
                        bool hasDefStr = (pFlags & (1 << 5)) != 0;
                        int regOrSlot = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                        long defInt = hasDefInt ? ReadSpanZigZagInt64(payload, ref pos, truncMsg) : 0L;
                        string? defStr = hasDefStr ? ReadSpanVarUtf8String(payload, ref pos, opts, state, truncMsg) : null;

                        paramArr[p] = new FunctionParameterDescriptor(
                            shortSyms[pNameIdx],
                            (VariableValueKind)pKindRaw,
                            isByRef,
                            regOrSlot,
                            hasDefault,
                            defInt,
                            defStr);
                    }

                    parameters = ImmutableCollectionsMarshal.AsImmutableArray(paramArr);
                }

                int inlineCount = ValidateSpanCount(
                    ReadSpanVarUInt32(payload, ref pos, truncMsg),
                    opts.MaxLocalVariablesPerFunction,
                    ResourceLimitPolicy.HardMaxMetadataListCount,
                    ResourceLimitKind.BytecodeLocalVariablesPerFunction,
                    "local variables",
                    payload.Length - pos,
                    MinInlineLocalBytes,
                    "FunctionInlineLocalVariableCount",
                    state);

                VariableSlotDescriptor[]? inlineArr = inlineCount > 0 ? new VariableSlotDescriptor[inlineCount] : null;
                for (int l = 0; l < inlineCount; l++)
                {
                    int lSlotId = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                    uint lNameIdx = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                    if (lNameIdx >= (uint)symCount)
                    {
                        throw new InvalidDataException($"Local variable symbol index {lNameIdx} out of range (count={symCount}).");
                    }

                    byte kindScopeDim = ReadSpanByte(payload, ref pos, truncMsg);
                    byte lKindRaw = (byte)(kindScopeDim & 0x03);
                    if (lKindRaw > (byte)VariableValueKind.Real)
                    {
                        throw new InvalidDataException($"Invalid local variable ValueKind {lKindRaw}.");
                    }

                    var lScope = (VariableScopeKind)((kindScopeDim >> 2) & 0x07);
                    int dimBits = (kindScopeDim >> 5) & 0x07;
                    if (dimBits > 3)
                    {
                        throw new InvalidDataException($"Invalid local variable dimBits {dimBits}.");
                    }

                    byte lFlags = ReadSpanByte(payload, ref pos, truncMsg);
                    if ((lFlags & 0x80) != 0)
                    {
                        throw new InvalidDataException($"Invalid reserved bits in local variable flags 0x{lFlags:X2}.");
                    }

                    int dimCount = dimBits < 3
                        ? ValidateSpanHardCount((uint)dimBits, opts.MaxArrayDimensions, payload.Length - pos, 1, "VariableDimensionsCount")
                        : ValidateSpanHardCount(ReadSpanVarUInt32(payload, ref pos, truncMsg), opts.MaxArrayDimensions, payload.Length - pos, 1, "VariableDimensionsCount");

                    ImmutableArray<int> dims = ReadSpanDimensions(payload, ref pos, dimCount, truncMsg);
                    ImmutableArray<long> defInts = (lFlags & (1 << 4)) != 0
                        ? ReadSpanDefaultInts(payload, ref pos, opts, state, truncMsg)
                        : default;
                    ImmutableArray<string> defStrs = (lFlags & (1 << 5)) != 0
                        ? ReadSpanDefaultStrs(payload, ref pos, opts, state, truncMsg)
                        : default;

                    inlineArr![l] = new VariableSlotDescriptor(
                        lSlotId,
                        shortSyms[lNameIdx],
                        (VariableValueKind)lKindRaw,
                        lScope,
                        dims,
                        IsCharaData: (lFlags & (1 << 0)) != 0,
                        IsSavedata: (lFlags & (1 << 1)) != 0,
                        IsGlobal: (lFlags & (1 << 2)) != 0,
                        IsConst: (lFlags & (1 << 3)) != 0,
                        DefaultIntValues: defInts,
                        DefaultStrValues: defStrs,
                        IsGameDefined: (lFlags & (1 << 6)) != 0);
                }

                uint staticRefCountU32 = ReadSpanVarUInt32(payload, ref pos, truncMsg);
                int staticRefCount = ValidateSpanHardCount(
                    staticRefCountU32,
                    ResourceLimitPolicy.HardMaxMetadataListCount,
                    payload.Length - pos,
                    1,
                    "FunctionStaticLocalRefCount");
                long totalLocalCount = (long)inlineCount + staticRefCount;
                staticRefTotal += staticRefCount;
                if (staticRefTotal > opts.MaxStaticLocalReferenceCount)
                {
                    throw new InvalidDataException(
                        $"Invalid .heb module: its functions refer to their static variables more than {opts.MaxStaticLocalReferenceCount} times.");
                }

                ValidateSpanCount(
                    (ulong)totalLocalCount,
                    opts.MaxLocalVariablesPerFunction,
                    ResourceLimitPolicy.HardMaxMetadataListCount,
                    ResourceLimitKind.BytecodeLocalVariablesPerFunction,
                    "local variables",
                    payload.Length - pos + inlineCount, // inline locals already consumed
                    0,
                    "FunctionLocalVariableCount",
                    state);

                if (totalLocalCount > 0)
                {
                    if (staticRefCount == 0)
                    {
                        locals = ImmutableCollectionsMarshal.AsImmutableArray(inlineArr!);
                    }
                    else
                    {
                        var combined = new VariableSlotDescriptor[(int)totalLocalCount];
                        if (inlineArr is not null)
                        {
                            Array.Copy(inlineArr, combined, inlineCount);
                        }

                        for (int r = 0; r < staticRefCount; r++)
                        {
                            ulong encodedRef = ReadSpanVarUInt64(payload, ref pos, truncMsg);
                            ulong staticIdxU64 = encodedRef >> 1;
                            if (staticIdxU64 >= (ulong)staticVarCount)
                            {
                                throw new InvalidDataException(
                                    $"Function '{fnName}' private static local ref index {staticIdxU64} out of range (StaticVariableCount={staticVarCount}).");
                            }

                            int sIdx = (int)staticIdxU64;
                            bool useShortName = (encodedRef & 1UL) != 0;
                            VariableSlotDescriptor staticDesc = staticVars[sIdx];
                            if (!useShortName)
                            {
                                combined[inlineCount + r] = staticDesc;
                            }
                            else
                            {
                                string? prefix = staticSplitPrefixes[sIdx];
                                if (prefix is null)
                                {
                                    int at = staticDesc.Name.IndexOf('@');
                                    if (at <= 0)
                                    {
                                        throw new InvalidDataException(
                                            $"Function '{fnName}' short-name static local ref points to non-scoped variable '{staticDesc.Name}'.");
                                    }

                                    prefix = staticDesc.Name[..at];
                                }

                                // One object for every function that shares the variable.
                                shortNamed ??= new VariableSlotDescriptor?[staticVarCount];
                                combined[inlineCount + r] = shortNamed[sIdx] ??= staticDesc with { Name = prefix };
                            }
                        }

                        locals = ImmutableCollectionsMarshal.AsImmutableArray(combined);
                    }
                }
            }

            functions[i] = new FunctionDescriptor(
                fnId,
                fnName,
                entryPc,
                insnCount,
                (ushort)intRegU32,
                (ushort)strRegU32,
                isMethod,
                retKind,
                eventFlags,
                parameters,
                locals)
            {
                ArgSlotId = argSlotId,
                ArgsSlotId = argsSlotId,
                ArgfSlotId = argfSlotId,
            };
        }

        // 5. Function header locations (SoA delta+ZigZag varint).
        byte headerLocMode = ReadSpanByte(payload, ref pos, truncMsg);
        if (headerLocMode > 1)
        {
            throw new InvalidDataException($"Invalid .heb Metadata header location mode {headerLocMode}.");
        }

        if (headerLocMode == 1 && funcCount > 0)
        {
            int[] fileIds = ArrayPool<int>.Shared.Rent(funcCount);
            try
            {
                int prevFileId = -1;
                for (int i = 0; i < funcCount; i++)
                {
                    int delta = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                    prevFileId = unchecked(prevFileId + delta);
                    fileIds[i] = prevFileId;
                }

                int prevLineNo = 0;
                for (int i = 0; i < funcCount; i++)
                {
                    int delta = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                    prevLineNo = unchecked(prevLineNo + delta);
                    int fId = fileIds[i];
                    if (fId != -1 || prevLineNo != 0)
                    {
                        functions[i] = functions[i] with { HeaderFileId = fId, HeaderLineNo = prevLineNo };
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(fileIds);
            }
        }

        // 6. EventGroups.
        int eventGroupCount = ValidateSpanCount(
            ReadSpanVarUInt32(payload, ref pos, truncMsg),
            opts.MaxEventGroupCount,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            ResourceLimitKind.BytecodeEventGroupCount,
            "event groups",
            payload.Length - pos,
            MinEventGroupBytes,
            "EventGroupCount",
            state);
        ImmutableArray<EventFunctionGroup> eventGroups;
        if (eventGroupCount == 0)
        {
            eventGroups = [];
        }
        else
        {
            var groupArr = new EventFunctionGroup[eventGroupCount];
            for (int g = 0; g < eventGroupCount; g++)
            {
                string eventName = ReadSpanVarUtf8String(payload, ref pos, opts, state, truncMsg);
                int handlerCount = ValidateSpanCount(
                    ReadSpanVarUInt32(payload, ref pos, truncMsg),
                    opts.MaxEventHandlersPerGroup,
                    ResourceLimitPolicy.HardMaxMetadataListCount,
                    ResourceLimitKind.BytecodeEventHandlersPerGroup,
                    "event handlers",
                    payload.Length - pos,
                    MinEventHandlerBytes,
                    "EventHandlerCount",
                    state);
                ImmutableArray<EventHandlerEntry> handlers;
                if (handlerCount == 0)
                {
                    handlers = [];
                }
                else
                {
                    var hArr = new EventHandlerEntry[handlerCount];
                    for (int h = 0; h < handlerCount; h++)
                    {
                        int hFnId = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                        var hFlags = (EventDirectiveFlags)ReadSpanByte(payload, ref pos, truncMsg);
                        int defOrder = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                        hArr[h] = new EventHandlerEntry(hFnId, hFlags, defOrder);
                    }

                    handlers = ImmutableCollectionsMarshal.AsImmutableArray(hArr);
                }

                groupArr[g] = new EventFunctionGroup(eventName, handlers);
            }

            eventGroups = ImmutableCollectionsMarshal.AsImmutableArray(groupArr);
        }

        // 7. DefinedMacros.
        int macroCount = ValidateSpanCount(
            ReadSpanVarUInt32(payload, ref pos, truncMsg),
            opts.MaxDefinedMacroCount,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            ResourceLimitKind.BytecodeDefinedMacroCount,
            "macros",
            payload.Length - pos,
            1,
            "DefinedMacroCount",
            state);
        string[] macros = DecodeSoAStringBlob(
            payload,
            ref pos,
            macroCount,
            requireExactEnd: false,
            "DefinedMacros",
            opts,
            state,
            cancellationToken);
        string[] macroBodies = DecodeSoAStringBlob(
            payload,
            ref pos,
            macroCount,
            requireExactEnd: true,
            "DefinedMacroBodies",
            opts,
            state,
            cancellationToken);

        return new DecodedMetadata(
            ImmutableCollectionsMarshal.AsImmutableArray(functions),
            ImmutableCollectionsMarshal.AsImmutableArray(staticVars),
            eventGroups,
            ImmutableCollectionsMarshal.AsImmutableArray(macros),
            ImmutableCollectionsMarshal.AsImmutableArray(macroBodies));
    }

    private static bool TryMatchStaticLocalRef(
        VariableSlotDescriptor local,
        VariableSlotDescriptor staticVar,
        string? staticSplitPrefix,
        out bool useShortName)
    {
        useShortName = false;
        if (local.Scope != VariableScopeKind.FunctionStatic
            || staticVar.Scope != VariableScopeKind.FunctionStatic
            || local.SlotId != staticVar.SlotId
            || local.ValueKind != staticVar.ValueKind
            || local.IsCharaData != staticVar.IsCharaData
            || local.IsSavedata != staticVar.IsSavedata
            || local.IsGlobal != staticVar.IsGlobal
            || local.IsConst != staticVar.IsConst
            || !IntArrayEqual(local.Dimensions, staticVar.Dimensions)
            || !LongArrayEqual(local.DefaultIntValues, staticVar.DefaultIntValues)
            || !StringArrayEqual(local.DefaultStrValues, staticVar.DefaultStrValues))
        {
            return false;
        }

        if (string.Equals(local.Name, staticVar.Name, StringComparison.Ordinal))
        {
            useShortName = false;
            return true;
        }

        if (staticSplitPrefix is not null && string.Equals(local.Name, staticSplitPrefix, StringComparison.Ordinal))
        {
            useShortName = true;
            return true;
        }

        return false;
    }

    private static bool IntArrayEqual(ImmutableArray<int> a, ImmutableArray<int> b)
    {
        ReadOnlySpan<int> sa = a.IsDefault ? ReadOnlySpan<int>.Empty : a.AsSpan();
        ReadOnlySpan<int> sb = b.IsDefault ? ReadOnlySpan<int>.Empty : b.AsSpan();
        return sa.SequenceEqual(sb);
    }

    private static bool LongArrayEqual(ImmutableArray<long> a, ImmutableArray<long> b)
    {
        ReadOnlySpan<long> sa = a.IsDefault ? ReadOnlySpan<long>.Empty : a.AsSpan();
        ReadOnlySpan<long> sb = b.IsDefault ? ReadOnlySpan<long>.Empty : b.AsSpan();
        return sa.SequenceEqual(sb);
    }

    private static bool StringArrayEqual(ImmutableArray<string> a, ImmutableArray<string> b)
    {
        int lenA = a.IsDefault ? 0 : a.Length;
        int lenB = b.IsDefault ? 0 : b.Length;
        if (lenA != lenB)
        {
            return false;
        }

        for (int i = 0; i < lenA; i++)
        {
            if (!string.Equals(a[i] ?? string.Empty, b[i] ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static ImmutableArray<int> ReadSpanDimensions(ReadOnlySpan<byte> payload, ref int pos, int dimCount, string truncMsg)
    {
        if (dimCount == 0)
        {
            return [];
        }

        var arr = new int[dimCount];
        for (int i = 0; i < dimCount; i++)
        {
            arr[i] = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(arr);
    }

    private static ImmutableArray<long> ReadSpanDefaultInts(
        ReadOnlySpan<byte> payload,
        ref int pos,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        string truncMsg)
    {
        int defCount = ValidateSpanCount(
            ReadSpanVarUInt32(payload, ref pos, truncMsg),
            opts.MaxDefaultValueCount,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            ResourceLimitKind.BytecodeDefaultValueCount,
            "default values",
            payload.Length - pos,
            1,
            "DefaultIntValuesCount",
            state);
        if (defCount == 0)
        {
            return [];
        }

        var arr = new long[defCount];
        for (int i = 0; i < defCount; i++)
        {
            arr[i] = ReadSpanZigZagInt64(payload, ref pos, truncMsg);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(arr);
    }

    private static ImmutableArray<string> ReadSpanDefaultStrs(
        ReadOnlySpan<byte> payload,
        ref int pos,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        string truncMsg)
    {
        int defCount = ValidateSpanCount(
            ReadSpanVarUInt32(payload, ref pos, truncMsg),
            opts.MaxDefaultValueCount,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            ResourceLimitKind.BytecodeDefaultValueCount,
            "default values",
            payload.Length - pos,
            1,
            "DefaultStrValuesCount",
            state);
        if (defCount == 0)
        {
            return [];
        }

        var arr = new string[defCount];
        for (int i = 0; i < defCount; i++)
        {
            arr[i] = ReadSpanVarUtf8String(payload, ref pos, opts, state, truncMsg);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(arr);
    }

    // -------------------------------------------------------------------------
    // SourceMap — v4 SoA Delta+ZigZag Varint
    // -------------------------------------------------------------------------

    private static void WriteSourceMapSection(Stream output, SourceMap map, bool hasLineSourceMap)
    {
        IReadOnlyList<SourceFileEntry> files = map.Files;
        IReadOnlyList<SourceMapRun> runs = hasLineSourceMap ? map.Runs : [];

        bool nonDenseFileIds = false;
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].FileId != i)
            {
                nonDenseFileIds = true;
                break;
            }
        }

        using var ms = new MemoryStream(Math.Max(64, files.Count * 24 + runs.Count * 4));
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteVarUInt32(w, (uint)files.Count);
        w.Write((byte)(nonDenseFileIds ? 1 : 0));
        for (int i = 0; i < files.Count; i++)
        {
            SourceFileEntry file = files[i];
            if (nonDenseFileIds)
            {
                WriteZigZagInt32(w, file.FileId);
            }

            string vpath = file.VirtualPath ?? string.Empty;
            string display = file.DisplayName ?? string.Empty;
            string derived = Path.GetFileName(vpath);
            bool hasCustomDisplay = !string.Equals(display, derived, StringComparison.Ordinal);

            WriteVarUtf8String(w, vpath);
            w.Write((byte)(hasCustomDisplay ? 1 : 0));
            if (hasCustomDisplay)
            {
                WriteVarUtf8String(w, display);
            }
        }

        WriteVarUInt32(w, (uint)runs.Count);
        if (runs.Count > 0)
        {
            int prevPc = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                int pc = runs[i].StartPc;
                WriteZigZagInt32(w, unchecked(pc - prevPc));
                prevPc = pc;
            }

            int prevFile = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                int fId = runs[i].FileId;
                WriteZigZagInt32(w, unchecked(fId - prevFile));
                prevFile = fId;
            }

            int prevLine = 0;
            for (int i = 0; i < runs.Count; i++)
            {
                int line = runs[i].LineNo;
                WriteZigZagInt32(w, unchecked(line - prevLine));
                prevLine = line;
            }
        }

        w.Flush();
        if (ms.Length > ResourceLimitPolicy.HardMaxByteArrayLength)
        {
            throw new InvalidDataException(
                $"Serialized SourceMap section ({ms.Length} bytes) exceeds hard maximum ({ResourceLimitPolicy.HardMaxByteArrayLength}).");
        }

        WriteVarUInt64(output, (ulong)ms.Length);
        output.Write(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static SourceMap DecodeSourceMapSection(
        ReadOnlySpan<byte> payload,
        bool hasLineSourceMap,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        CancellationToken cancellationToken)
    {
        const string truncMsg = "Truncated .heb SourceMap section.";
        int pos = 0;

        int fileCount = ValidateSpanCount(
            ReadSpanVarUInt32(payload, ref pos, truncMsg),
            opts.MaxSourceFileCount,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            ResourceLimitKind.BytecodeSourceFileCount,
            "source files",
            payload.Length - pos,
            MinSourceFileBytes,
            "SourceFileCount",
            state);
        byte fileFlags = ReadSpanByte(payload, ref pos, truncMsg);
        if ((fileFlags & 0xFE) != 0)
        {
            throw new InvalidDataException($"Invalid reserved bits in .heb SourceMap fileFlags 0x{fileFlags:X2}.");
        }

        bool nonDenseFileIds = (fileFlags & 1) != 0;
        SourceFileEntry[] files = fileCount == 0 ? [] : new SourceFileEntry[fileCount];
        for (int i = 0; i < fileCount; i++)
        {
            int id = nonDenseFileIds ? ReadSpanZigZagInt32(payload, ref pos, truncMsg) : i;
            string vpath = ReadSpanVarUtf8String(payload, ref pos, opts, state, truncMsg);
            byte hasCustom = ReadSpanByte(payload, ref pos, truncMsg);
            if (hasCustom > 1)
            {
                throw new InvalidDataException($"Invalid hasCustomDisplayName flag {hasCustom} in .heb SourceMap.");
            }

            string display = hasCustom == 1
                ? ReadSpanVarUtf8String(payload, ref pos, opts, state, truncMsg)
                : Path.GetFileName(vpath);
            files[i] = new SourceFileEntry(id, vpath, display);
        }

        uint rawRunCount = ReadSpanVarUInt32(payload, ref pos, truncMsg);
        if (!hasLineSourceMap && rawRunCount != 0)
        {
            throw new InvalidDataException(
                $"SourceMap run count must be 0 when HasLineSourceMap flag is clear (got {rawRunCount}).");
        }

        int runCount = ValidateSpanCount(
            rawRunCount,
            opts.MaxSourceMapRunCount,
            ResourceLimitPolicy.HardMaxSourceMapRunCount,
            ResourceLimitKind.BytecodeSourceMapRunCount,
            "source map runs",
            payload.Length - pos,
            MinSourceRunBytes,
            "SourceMapRunCount",
            state);

        SourceMapRun[] runs;
        if (runCount == 0)
        {
            runs = [];
        }
        else
        {
            runs = new SourceMapRun[runCount];
            int prevPc = 0;
            for (int i = 0; i < runCount; i++)
            {
                int delta = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                prevPc = checked(prevPc + delta);
                runs[i] = new SourceMapRun(prevPc, 0, 0);
                if ((i & 0x7FFF) == 0x7FFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            int prevFile = 0;
            for (int i = 0; i < runCount; i++)
            {
                int delta = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                prevFile = checked(prevFile + delta);
                runs[i] = runs[i] with { FileId = prevFile };
                if ((i & 0x7FFF) == 0x7FFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            int prevLine = 0;
            for (int i = 0; i < runCount; i++)
            {
                int delta = ReadSpanZigZagInt32(payload, ref pos, truncMsg);
                prevLine = checked(prevLine + delta);
                runs[i] = runs[i] with { LineNo = prevLine };
                if ((i & 0x7FFF) == 0x7FFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }

        if (pos != payload.Length)
        {
            throw new InvalidDataException(
                $"Trailing garbage in .heb SourceMap section: consumed {pos} of {payload.Length} bytes.");
        }

        return SourceMap.CreateFromOwnedArrays(files, runs);
    }

    // -------------------------------------------------------------------------
    // UTF-8 String & Long-List Helpers (ULEB128 + stackalloc / ArrayPool)
    // -------------------------------------------------------------------------

    private static void WriteVarUtf8String(BinaryWriter w, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            w.Write((byte)0);
            return;
        }

        if (value.Length <= Utf8StackAllocThreshold / 3)
        {
            Span<byte> stackBuf = stackalloc byte[Utf8StackAllocThreshold];
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), stackBuf);
            WriteVarUInt32(w, (uint)written);
            w.Write(stackBuf[..written]);
            return;
        }

        int exactBytes = Encoding.UTF8.GetByteCount(value);
        if (exactBytes <= Utf8StackAllocThreshold)
        {
            Span<byte> stackBuf = stackalloc byte[Utf8StackAllocThreshold];
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), stackBuf);
            WriteVarUInt32(w, (uint)written);
            w.Write(stackBuf[..written]);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(exactBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), rented);
            WriteVarUInt32(w, (uint)written);
            w.Write(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string ReadVarUtf8String(Stream stream, BytecodeReadOptions opts, BytecodeReadState state)
    {
        uint len = ReadVarUInt32(stream, "Truncated UTF-8 string length in .heb module.");
        if (len == 0)
        {
            return string.Empty;
        }

        if (len > (uint)ResourceLimitPolicy.HardMaxStringByteLength)
        {
            throw new InvalidDataException(
                $"UTF-8 string byte length {len} exceeds hard maximum ({ResourceLimitPolicy.HardMaxStringByteLength}) in .heb module.");
        }

        if (TryGetKnownRemainingBytes(stream, out long remaining))
        {
            if (len > remaining)
            {
                throw new InvalidDataException(
                    $"Truncated UTF-8 string in .heb module (declared {len} bytes, only {remaining} remain).");
            }

            if (len > (uint)opts.MaxStringByteLength)
            {
                state.EnforceSoftLimit(
                    ResourceLimitKind.BytecodeStringByteLength,
                    len,
                    opts.MaxStringByteLength,
                    "bytes",
                    $"UTF-8 string byte length {len} exceeds MaxStringByteLength ({opts.MaxStringByteLength}) in .heb module.");
            }

            int byteLen = (int)len;
            if (byteLen <= Utf8StackAllocThreshold)
            {
                Span<byte> stackBuf = stackalloc byte[byteLen];
                ReadExactlyOrThrowInvalidData(stream, stackBuf, "Truncated UTF-8 string in .heb module.");
                return Encoding.UTF8.GetString(stackBuf);
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(byteLen);
            try
            {
                Span<byte> slice = rented.AsSpan(0, byteLen);
                ReadExactlyOrThrowInvalidData(stream, slice, "Truncated UTF-8 string in .heb module.");
                return Encoding.UTF8.GetString(slice);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        if (len > (uint)opts.MaxStringByteLength)
        {
            state.EnforceSoftLimit(
                ResourceLimitKind.BytecodeStringByteLength,
                len,
                opts.MaxStringByteLength,
                "bytes",
                $"UTF-8 string byte length {len} exceeds MaxStringByteLength ({opts.MaxStringByteLength}) in .heb module.");
        }

        int targetLen = (int)len;
        if (targetLen <= Utf8StackAllocThreshold)
        {
            Span<byte> stackBuf = stackalloc byte[targetLen];
            ReadExactlyOrThrowInvalidData(stream, stackBuf, "Truncated UTF-8 string in .heb module.");
            return Encoding.UTF8.GetString(stackBuf);
        }

        const int ChunkSize = 64 * 1024;
        using var ms = new MemoryStream(Math.Min(targetLen, ChunkSize));
        byte[] chunk = ArrayPool<byte>.Shared.Rent(Math.Min(targetLen, ChunkSize));
        try
        {
            int left = targetLen;
            while (left > 0)
            {
                int read = stream.Read(chunk, 0, Math.Min(left, chunk.Length));
                if (read == 0)
                {
                    throw new InvalidDataException("Truncated UTF-8 string in .heb module.");
                }

                ms.Write(chunk, 0, read);
                left -= read;
            }

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static string ReadSpanVarUtf8String(
        ReadOnlySpan<byte> payload,
        ref int pos,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        string truncMsg)
    {
        uint len = ReadSpanVarUInt32(payload, ref pos, truncMsg);
        if (len == 0)
        {
            return string.Empty;
        }

        if (len > (uint)ResourceLimitPolicy.HardMaxStringByteLength)
        {
            throw new InvalidDataException(
                $"UTF-8 string byte length {len} exceeds hard maximum ({ResourceLimitPolicy.HardMaxStringByteLength}) in .heb module.");
        }

        if (len > (uint)(payload.Length - pos))
        {
            throw new InvalidDataException(truncMsg);
        }

        if (len > (uint)opts.MaxStringByteLength)
        {
            state.EnforceSoftLimit(
                ResourceLimitKind.BytecodeStringByteLength,
                len,
                opts.MaxStringByteLength,
                "bytes",
                $"UTF-8 string byte length {len} exceeds MaxStringByteLength ({opts.MaxStringByteLength}) in .heb module.");
        }

        string value = Encoding.UTF8.GetString(payload.Slice(pos, (int)len));
        pos += (int)len;
        return value;
    }

    private static void WriteLongList(BinaryWriter w, IReadOnlyList<long> values)
    {
        WriteVarUInt32(w, (uint)values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            WriteZigZagInt64(w, values[i]);
        }
    }

    private static long[] ReadLongList(Stream stream, BytecodeReadOptions opts, BytecodeReadState state)
    {
        const string msg = "Truncated .heb ReplaceConfig long list.";
        bool hasKnownLength = stream.CanSeek || stream is BoundedCrcDecompressionStream;
        uint rawCount = ReadVarUInt32(stream, msg);
        int count = ValidateCount(
            rawCount,
            opts.MaxLongListCount,
            ResourceLimitPolicy.HardMaxMetadataListCount,
            ResourceLimitKind.BytecodeLongListCount,
            "entries",
            stream,
            1,
            "ReplaceConfigLongList",
            state);
        if (count == 0)
        {
            return [];
        }

        if (hasKnownLength)
        {
            var result = new long[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = ReadZigZagInt64(stream, msg);
            }

            return result;
        }

        var list = new List<long>(Math.Min(count, NonSeekableInitialCapacityCap));
        for (int i = 0; i < count; i++)
        {
            list.Add(ReadZigZagInt64(stream, msg));
        }

        return list.ToArray();
    }

    // -------------------------------------------------------------------------
    // ULEB128 & ZigZag Primitives (Stream, BinaryWriter, Span)
    // -------------------------------------------------------------------------

    private static uint EncodeZigZag32(int value) => unchecked((uint)((value << 1) ^ (value >> 31)));

    private static int DecodeZigZag32(uint zz) => unchecked((int)((zz >> 1) ^ (uint)-(int)(zz & 1u)));

    private static ulong EncodeZigZag64(long value) => unchecked((ulong)((value << 1) ^ (value >> 63)));

    private static long DecodeZigZag64(ulong zz) => unchecked((long)((zz >> 1) ^ (ulong)-(long)(zz & 1UL)));

    private static int GetVarUInt32ByteCount(uint value)
    {
        int count = 1;
        while (value >= 0x80u)
        {
            value >>= 7;
            count++;
        }

        return count;
    }

    private static int GetVarUInt64ByteCount(ulong value)
    {
        int count = 1;
        while (value >= 0x80UL)
        {
            value >>= 7;
            count++;
        }

        return count;
    }

    private static int WriteVarUInt32ToSpan(uint value, Span<byte> dst)
    {
        int pos = 0;
        while (value >= 0x80u)
        {
            dst[pos++] = (byte)(value | 0x80u);
            value >>= 7;
        }

        dst[pos++] = (byte)value;
        return pos;
    }

    private static int WriteVarUInt64ToSpan(ulong value, Span<byte> dst)
    {
        int pos = 0;
        while (value >= 0x80UL)
        {
            dst[pos++] = (byte)(value | 0x80UL);
            value >>= 7;
        }

        dst[pos++] = (byte)value;
        return pos;
    }

    private static void WriteVarUInt32(BinaryWriter w, uint value)
    {
        Span<byte> buf = stackalloc byte[5];
        int len = WriteVarUInt32ToSpan(value, buf);
        w.Write(buf[..len]);
    }

    private static void WriteVarUInt64(BinaryWriter w, ulong value)
    {
        Span<byte> buf = stackalloc byte[10];
        int len = WriteVarUInt64ToSpan(value, buf);
        w.Write(buf[..len]);
    }

    private static void WriteVarUInt32(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[5];
        int len = WriteVarUInt32ToSpan(value, buf);
        s.Write(buf[..len]);
    }

    private static void WriteVarUInt64(Stream s, ulong value)
    {
        Span<byte> buf = stackalloc byte[10];
        int len = WriteVarUInt64ToSpan(value, buf);
        s.Write(buf[..len]);
    }

    private static void WriteZigZagInt32(BinaryWriter w, int value) => WriteVarUInt32(w, EncodeZigZag32(value));

    private static void WriteZigZagInt64(BinaryWriter w, long value) => WriteVarUInt64(w, EncodeZigZag64(value));

    private static byte ReadByteOrThrow(Stream s, string truncatedMessage)
    {
        int b = s.ReadByte();
        if (b < 0)
        {
            throw new InvalidDataException(truncatedMessage);
        }

        return (byte)b;
    }

    private static uint ReadVarUInt32(Stream s, string truncatedMessage)
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            int raw = s.ReadByte();
            if (raw < 0)
            {
                throw new InvalidDataException(truncatedMessage);
            }

            byte b = (byte)raw;
            if (shift == 28 && b > 0x0F)
            {
                throw new InvalidDataException("Malformed ULEB128 uint32 overflow in .heb stream.");
            }

            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static int ReadNonNegativeVarInt32(Stream s, string truncatedMessage)
    {
        uint v = ReadVarUInt32(s, truncatedMessage);
        if (v > int.MaxValue)
        {
            throw new InvalidDataException($"ULEB128 value {v} exceeds Int32.MaxValue in .heb stream.");
        }

        return (int)v;
    }

    private static ulong ReadVarUInt64(Stream s, string truncatedMessage)
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            int raw = s.ReadByte();
            if (raw < 0)
            {
                throw new InvalidDataException(truncatedMessage);
            }

            byte b = (byte)raw;
            if (shift == 63 && b > 0x01)
            {
                throw new InvalidDataException("Malformed ULEB128 uint64 overflow in .heb stream.");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static int ReadZigZagInt32(Stream s, string truncatedMessage) =>
        DecodeZigZag32(ReadVarUInt32(s, truncatedMessage));

    private static long ReadZigZagInt64(Stream s, string truncatedMessage) =>
        DecodeZigZag64(ReadVarUInt64(s, truncatedMessage));

    private static bool TryReadVarUInt32(ReadOnlySpan<byte> data, ref int pos, out uint value)
    {
        value = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            if (shift == 28 && b > 0x0F)
            {
                value = 0;
                return false;
            }

            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        value = 0;
        return false;
    }

    private static byte ReadSpanByte(ReadOnlySpan<byte> data, ref int pos, string truncMsg)
    {
        if (pos >= data.Length)
        {
            throw new InvalidDataException(truncMsg);
        }

        return data[pos++];
    }

    private static ushort ReadSpanUInt16(ReadOnlySpan<byte> data, ref int pos, string truncMsg)
    {
        if (data.Length - pos < 2)
        {
            throw new InvalidDataException(truncMsg);
        }

        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static short ReadSpanInt16(ReadOnlySpan<byte> data, ref int pos, string truncMsg)
    {
        if (data.Length - pos < 2)
        {
            throw new InvalidDataException(truncMsg);
        }

        short v = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static int ReadSpanInt32(ReadOnlySpan<byte> data, ref int pos, string truncMsg)
    {
        if (data.Length - pos < 4)
        {
            throw new InvalidDataException(truncMsg);
        }

        int v = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static uint ReadSpanVarUInt32(ReadOnlySpan<byte> data, ref int pos, string truncMsg)
    {
        uint result = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            if (shift == 28 && b > 0x0F)
            {
                throw new InvalidDataException("Malformed ULEB128 uint32 overflow in .heb section.");
            }

            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }

        throw new InvalidDataException(truncMsg);
    }

    private static ulong ReadSpanVarUInt64(ReadOnlySpan<byte> data, ref int pos, string truncMsg)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            if (shift == 63 && b > 0x01)
            {
                throw new InvalidDataException("Malformed ULEB128 uint64 overflow in .heb section.");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }

        throw new InvalidDataException(truncMsg);
    }

    private static int ReadSpanZigZagInt32(ReadOnlySpan<byte> data, ref int pos, string truncMsg) =>
        DecodeZigZag32(ReadSpanVarUInt32(data, ref pos, truncMsg));

    private static long ReadSpanZigZagInt64(ReadOnlySpan<byte> data, ref int pos, string truncMsg) =>
        DecodeZigZag64(ReadSpanVarUInt64(data, ref pos, truncMsg));
}
