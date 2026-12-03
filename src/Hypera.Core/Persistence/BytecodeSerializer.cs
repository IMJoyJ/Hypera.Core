using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Persistence;

/// <summary>
/// Binary serializer/deserializer for compiled <see cref="BytecodeModule"/> (<c>.heb</c>, magic <c>"HEBC"</c>)
/// with defense-in-depth allocation caps, stream-length pre-validation, and optional <see cref="BytecodeVerifier"/> checks.
/// </summary>
public static partial class BytecodeSerializer
{
    private const int MinFunctionDescriptorBytes = 31; // id(4)+nameLen(4)+entryPc(4)+insnCount(4)+intReg(2)+strReg(2)+isMethod(1)+retKind(1)+eventFlags(1)+paramCount(4)+localCount(4)
    private const int MinParameterBytes = 20;          // nameLen(4)+kind(1)+isByRef(1)+regIdx(4)+hasDef(1)+defInt(8)+hasDefStr(1)
    private const int MinVariableSlotBytes = 15;       // slotId(4)+nameLen(4)+kind(1)+scope(1)+dimCount(4)+flags(1)
    private const int MinEventGroupBytes = 8;          // nameLen(4)+handlerCount(4)
    private const int MinEventHandlerBytes = 9;        // funcId(4)+flags(1)+defOrder(4)
    private const int MinSourceFileBytes = 12;         // id(4)+vpathLen(4)+displayLen(4)
    private const int MinSourceRunBytes = 12;          // startPc(4)+fileId(4)+lineNo(4)
    private const int NonSeekableInitialCapacityCap = 4096;

    public static byte[] Serialize(BytecodeModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        using var ms = new MemoryStream();
        Serialize(module, ms);
        return ms.ToArray();
    }

    public static void Serialize(BytecodeModule module, Stream output)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(output);

        BytecodeModuleHeader header = BytecodeModuleHeader.Create(
            instructionCount: (uint)module.Instructions.Length,
            functionCount: (uint)module.Functions.Length,
            intConstantCount: (uint)module.IntConstants.Length,
            stringConstantCount: (uint)module.StringConstants.Length,
            staticVariableCount: (uint)module.StaticVariables.Length,
            flags: module.Header.Flags);

        Span<byte> headerBytes = stackalloc byte[BytecodeModuleHeader.SizeInBytes];
        header.WriteTo(headerBytes);
        output.Write(headerBytes);

        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);

        WriteCompilerOptions(writer, module.CompilerOptions);
        WriteReplaceConfig(writer, module.ReplaceConfig);

        // Flat blittable Instruction[]
        if (!module.Instructions.IsEmpty)
        {
            ReadOnlySpan<Instruction> insns = module.Instructions.AsSpan();
            if (BitConverter.IsLittleEndian)
            {
                writer.Write(MemoryMarshal.AsBytes(insns));
            }
            else
            {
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
            }
        }

        // IntConstants
        foreach (long value in module.IntConstants)
        {
            writer.Write(value);
        }

        // StringConstants
        foreach (string str in module.StringConstants)
        {
            WriteUtf8String(writer, str);
        }

        // FunctionDescriptors
        foreach (FunctionDescriptor func in module.Functions)
        {
            WriteFunctionDescriptor(writer, func);
        }

        // EventFunctionGroups
        writer.Write(module.EventGroups.Length);
        foreach (EventFunctionGroup group in module.EventGroups)
        {
            WriteUtf8String(writer, group.EventName);
            writer.Write(group.OrderedHandlers.Length);
            foreach (EventHandlerEntry handler in group.OrderedHandlers)
            {
                writer.Write(handler.FunctionId);
                writer.Write((byte)handler.Flags);
                writer.Write(handler.DefinitionOrder);
            }
        }

        // StaticVariables
        foreach (VariableSlotDescriptor slot in module.StaticVariables)
        {
            WriteVariableSlot(writer, slot);
        }

        // DefinedMacros
        ImmutableArray<string> macros = module.DefinedMacros.IsDefault ? [] : module.DefinedMacros;
        writer.Write(macros.Length);
        foreach (string macro in macros)
        {
            WriteUtf8String(writer, macro);
        }

        // SourceMap
        WriteSourceMap(writer, module.SourceMap);
        writer.Flush();
    }

    public static BytecodeModule Deserialize(ReadOnlySpan<byte> data) =>
        Deserialize(data, options: null, verify: false);

    public static BytecodeModule Deserialize(
        ReadOnlySpan<byte> data,
        BytecodeReadOptions? options,
        bool verify = false)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return Deserialize(ms, options, verify);
    }

    public static BytecodeModule Deserialize(Stream input) =>
        Deserialize(input, options: null, verify: false, byteProgress: null, cancellationToken: default);

    public static BytecodeModule Deserialize(
        Stream input,
        Action<long, long>? byteProgress,
        CancellationToken cancellationToken = default) =>
        Deserialize(input, options: null, verify: false, byteProgress: byteProgress, cancellationToken: cancellationToken);

    public static BytecodeModule Deserialize(
        Stream input,
        BytecodeReadOptions? options,
        bool verify = false,
        Action<long, long>? byteProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        BytecodeReadOptions opts = options ?? BytecodeReadOptions.Default;
        ValidateReadOptions(opts);

        long totalBytes = input.CanSeek ? input.Length : -1L;
        long reportStep = byteProgress is not null && totalBytes > 0
            ? Math.Max(256 * 1024L, totalBytes / 100)
            : long.MaxValue;
        long nextReportAt = reportStep;

        void MaybeReportProgress()
        {
            if (byteProgress is null || totalBytes <= 0)
            {
                return;
            }

            long pos = input.Position;
            if (pos >= nextReportAt)
            {
                byteProgress(Math.Min(pos, totalBytes), totalBytes);
                nextReportAt = pos + reportStep;
            }
        }

        if (byteProgress is not null && totalBytes > 0)
        {
            byteProgress(input.Position, totalBytes);
        }

        Span<byte> headerBytes = stackalloc byte[BytecodeModuleHeader.SizeInBytes];
        try
        {
            input.ReadExactly(headerBytes);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated .heb bytecode header.", ex);
        }

        if (!BytecodeModuleHeader.TryRead(headerBytes, out BytecodeModuleHeader header))
        {
            throw new InvalidDataException("Invalid .heb bytecode magic or unsupported version.");
        }

        // Pre-validate all header counts against limits and remaining stream capacity BEFORE allocating anything.
        int insnCount = ValidateCount(header.InstructionCount, opts.MaxInstructionCount, input, Instruction.SizeInBytes, "InstructionCount");
        int funcCount = ValidateCount(header.FunctionCount, opts.MaxFunctionCount, input, MinFunctionDescriptorBytes, "FunctionCount");
        int intConstCount = ValidateCount(header.IntConstantCount, opts.MaxConstantCount, input, sizeof(long), "IntConstantCount");
        int strConstCount = ValidateCount(header.StringConstantCount, opts.MaxConstantCount, input, sizeof(uint), "StringConstantCount");
        int staticVarCount = ValidateCount(header.StaticVariableCount, opts.MaxStaticVariableCount, input, MinVariableSlotBytes, "StaticVariableCount");

        if (input.CanSeek)
        {
            long remaining = input.Length - input.Position;
            long minCombinedBytes =
                (long)insnCount * Instruction.SizeInBytes
                + (long)funcCount * MinFunctionDescriptorBytes
                + (long)intConstCount * sizeof(long)
                + (long)strConstCount * sizeof(uint)
                + (long)staticVarCount * MinVariableSlotBytes;
            if (minCombinedBytes > remaining)
            {
                throw new InvalidDataException(
                    $"Truncated .heb stream: header counts require at least {minCombinedBytes} bytes, but only {Math.Max(0L, remaining)} bytes remain.");
            }
        }

        try
        {
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);

            CompilerOptions compilerOptions = ReadCompilerOptions(reader, opts);
            ReplaceConfiguration replaceConfig = ReadReplaceConfig(reader, opts);
            MaybeReportProgress();

            // Re-validate instruction count against current remaining bytes before allocating builder.
            ValidateCount(insnCount, opts.MaxInstructionCount, input, Instruction.SizeInBytes, "InstructionCount");
            var instructions = CreateSafeBuilder<Instruction>(insnCount, input.CanSeek);
            if (insnCount > 0)
            {
                const int ChunkInsns = 131_072; // 131,072 * 16B = 2 MB
                int chunkBufInsns = Math.Min(insnCount, ChunkInsns);
                byte[] chunkBuf = new byte[chunkBufInsns * Instruction.SizeInBytes];
                int remaining = insnCount;

                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int takeInsns = Math.Min(remaining, chunkBufInsns);
                    int byteCount = takeInsns * Instruction.SizeInBytes;
                    int offset = 0;
                    while (offset < byteCount)
                    {
                        int read = input.Read(chunkBuf, offset, byteCount - offset);
                        if (read == 0)
                        {
                            throw new InvalidDataException("Truncated .heb instruction stream.");
                        }

                        offset += read;
                    }

                    if (BitConverter.IsLittleEndian)
                    {
                        ReadOnlySpan<Instruction> casted = MemoryMarshal.Cast<byte, Instruction>(chunkBuf.AsSpan(0, byteCount));
                        for (int i = 0; i < casted.Length; i++)
                        {
                            instructions.Add(casted[i]);
                        }
                    }
                    else
                    {
                        using var insnReader = new BinaryReader(new MemoryStream(chunkBuf, 0, byteCount, writable: false));
                        for (int i = 0; i < takeInsns; i++)
                        {
                            instructions.Add(new Instruction(
                                (OpCode)insnReader.ReadUInt16(),
                                insnReader.ReadUInt16(),
                                insnReader.ReadUInt16(),
                                insnReader.ReadUInt16(),
                                insnReader.ReadUInt16(),
                                insnReader.ReadUInt16(),
                                insnReader.ReadInt32()));
                        }
                    }

                    remaining -= takeInsns;
                    MaybeReportProgress();
                }
            }

            // IntConstants
            ValidateCount(intConstCount, opts.MaxConstantCount, input, sizeof(long), "IntConstantCount");
            var intConstants = CreateSafeBuilder<long>(intConstCount, input.CanSeek);
            for (int i = 0; i < intConstCount; i++)
            {
                intConstants.Add(reader.ReadInt64());
                if ((i & 0xFFFF) == 0xFFFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MaybeReportProgress();
                }
            }

            MaybeReportProgress();

            // StringConstants
            ValidateCount(strConstCount, opts.MaxConstantCount, input, sizeof(uint), "StringConstantCount");
            var strConstants = CreateSafeBuilder<string>(strConstCount, input.CanSeek);
            for (int i = 0; i < strConstCount; i++)
            {
                strConstants.Add(ReadUtf8String(reader, opts));
                if ((i & 0x1FFF) == 0x1FFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MaybeReportProgress();
                }
            }

            MaybeReportProgress();

            // Functions
            ValidateCount(funcCount, opts.MaxFunctionCount, input, MinFunctionDescriptorBytes, "FunctionCount");
            var functions = CreateSafeBuilder<FunctionDescriptor>(funcCount, input.CanSeek);
            for (int i = 0; i < funcCount; i++)
            {
                functions.Add(ReadFunctionDescriptor(reader, opts));
                if ((i & 0x3FF) == 0x3FF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MaybeReportProgress();
                }
            }

            MaybeReportProgress();

            // EventGroups
            int eventGroupCount = ValidateCount(reader.ReadInt32(), opts.MaxEventGroupCount, input, MinEventGroupBytes, "EventGroupCount");
            var eventGroups = CreateSafeBuilder<EventFunctionGroup>(eventGroupCount, input.CanSeek);
            for (int i = 0; i < eventGroupCount; i++)
            {
                string eventName = ReadUtf8String(reader, opts);
                int handlerCount = ValidateCount(reader.ReadInt32(), opts.MaxEventHandlersPerGroup, input, MinEventHandlerBytes, "EventHandlerCount");
                var handlers = CreateSafeBuilder<EventHandlerEntry>(handlerCount, input.CanSeek);
                for (int h = 0; h < handlerCount; h++)
                {
                    int funcId = reader.ReadInt32();
                    var flags = (EventDirectiveFlags)reader.ReadByte();
                    int defOrder = reader.ReadInt32();
                    handlers.Add(new EventHandlerEntry(funcId, flags, defOrder));
                }

                eventGroups.Add(new EventFunctionGroup(eventName, handlers.ToImmutable()));
            }

            MaybeReportProgress();

            // StaticVariables
            ValidateCount(staticVarCount, opts.MaxStaticVariableCount, input, MinVariableSlotBytes, "StaticVariableCount");
            var staticVars = CreateSafeBuilder<VariableSlotDescriptor>(staticVarCount, input.CanSeek);
            for (int i = 0; i < staticVarCount; i++)
            {
                staticVars.Add(ReadVariableSlot(reader, opts));
                if ((i & 0xFFF) == 0xFFF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MaybeReportProgress();
                }
            }

            MaybeReportProgress();

            // DefinedMacros
            int macroCount = ValidateCount(reader.ReadInt32(), opts.MaxDefinedMacroCount, input, sizeof(uint), "DefinedMacroCount");
            var definedMacros = CreateSafeBuilder<string>(macroCount, input.CanSeek);
            for (int i = 0; i < macroCount; i++)
            {
                definedMacros.Add(ReadUtf8String(reader, opts));
            }

            // SourceMap
            SourceMap sourceMap = ReadSourceMap(reader, opts, MaybeReportProgress, cancellationToken);

            if (byteProgress is not null && totalBytes > 0)
            {
                byteProgress(totalBytes, totalBytes);
            }

            var module = new BytecodeModule
            {
                Header = header,
                CompilerOptions = compilerOptions,
                ReplaceConfig = replaceConfig,
                Instructions = instructions.ToImmutable(),
                IntConstants = intConstants.ToImmutable(),
                StringConstants = strConstants.ToImmutable(),
                Functions = functions.ToImmutable(),
                EventGroups = eventGroups.ToImmutable(),
                StaticVariables = staticVars.ToImmutable(),
                DefinedMacros = definedMacros.ToImmutable(),
                SourceMap = sourceMap,
            };

            if (verify || opts.VerifyBytecode)
            {
                BytecodeVerifier.Verify(module, opts);
            }

            return module;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Unexpected end of .heb bytecode stream.", ex);
        }
    }

    /// <summary>
    /// Safely peeks just the <see cref="CompilerOptions"/> prefix from a raw <c>.heb</c> buffer without full deserialization.
    /// Used by <see cref="VirtualFs.HepPackageWriter"/> to auto-populate <c>compilerOptionsSummary</c> in v2 manifests.
    /// </summary>
    internal static bool TryReadCompilerOptions(ReadOnlySpan<byte> hebBytes, out CompilerOptions? compilerOptions)
    {
        compilerOptions = null;
        if (hebBytes.Length < BytecodeModuleHeader.SizeInBytes + 9)
        {
            return false;
        }

        if (!BytecodeModuleHeader.TryRead(hebBytes[..BytecodeModuleHeader.SizeInBytes], out _))
        {
            return false;
        }

        try
        {
            using var ms = new MemoryStream(hebBytes[BytecodeModuleHeader.SizeInBytes..].ToArray(), writable: false);
            using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
            compilerOptions = ReadCompilerOptions(reader, BytecodeReadOptions.Default);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return false;
        }
    }

    private static void ValidateReadOptions(BytecodeReadOptions opts)
    {
        if (opts.MaxInstructionCount < 0
            || opts.MaxFunctionCount < 0
            || opts.MaxConstantCount < 0
            || opts.MaxStaticVariableCount < 0
            || opts.MaxStringByteLength < 0
            || opts.MaxEventGroupCount < 0
            || opts.MaxEventHandlersPerGroup < 0
            || opts.MaxParametersPerFunction < 0
            || opts.MaxLocalVariablesPerFunction < 0
            || opts.MaxArrayDimensions < 0
            || opts.MaxVariableTotalElements <= 0
            || opts.MaxDefaultValueCount < 0
            || opts.MaxDefinedMacroCount < 0
            || opts.MaxSourceFileCount < 0
            || opts.MaxSourceMapRunCount < 0
            || opts.MaxLongListCount < 0
            || opts.MaxRegisterCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(opts), "BytecodeReadOptions limits must be non-negative.");
        }
    }

    private static int ValidateCount(long count, int maxLimit, Stream stream, int minBytesPerElement, string fieldName)
    {
        if (count < 0 || count > maxLimit)
        {
            throw new InvalidDataException($"Invalid .heb {fieldName} count {count} (allowed: 0..{maxLimit}).");
        }

        if (count > 0 && minBytesPerElement > 0 && stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining < 0 || count > remaining / minBytesPerElement)
            {
                throw new InvalidDataException(
                    $"Truncated .heb stream: {fieldName} count {count} requires at least {count * (long)minBytesPerElement} bytes, but only {Math.Max(0L, remaining)} bytes remain.");
            }
        }

        return (int)count;
    }

    private static ImmutableArray<T>.Builder CreateSafeBuilder<T>(int count, bool canSeek) =>
        ImmutableArray.CreateBuilder<T>(canSeek ? count : Math.Min(count, NonSeekableInitialCapacityCap));
}
