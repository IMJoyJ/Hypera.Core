using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.VirtualFs;

namespace Hypera.Persistence;

/// <summary>
/// Binary serializer/deserializer for compiled <see cref="BytecodeModule"/> (<c>.heb</c> v5, magic <c>"HEBC"</c>)
/// featuring <c>AoS-Compact PC-rel</c> and flat <c>AoS16</c> instruction streams, order-preserving SoA string blobs,
/// deduplicated <c>MetaV4NoDup</c> metadata, SoA delta+ZigZag <c>SourceMap</c> runs, defense-in-depth hard/soft
/// allocation caps, zero-copy prefix peeking, CRC-verified sequential stream I/O, optional bounded parallel pure-CPU
/// section decoding, and optional <see cref="BytecodeVerifier"/> validation.
/// </summary>
/// <remarks>
/// <para>
/// Published games carry no source, so every later engine must run every v5 file with the same result. A file does
/// not hold everything: names that run-time strings are read with, start values, configuration and file format
/// defaults come from the engine. <c>FrozenDefaultsTests</c> in the test project lists them. Two rules keep them
/// in order:
/// </para>
/// <list type="number">
/// <item>A file without an engine stamp gets the behaviour of Hypera 6.0 for everything that it does not hold
/// itself. A name in the file (variable, function, macro) always wins over a name of the engine.</item>
/// <item>The first engine that changes one of these things writes a stamp into a new optional section, and keeps
/// the old behaviour for files without it.</item>
/// </list>
/// <para>
/// Additions need a feature name (<see cref="BytecodeFeatures"/>) or a new section. Reserved values and reserved
/// bits are refused, so that a later engine can give them a meaning.
/// </para>
/// <para>
/// Free for later: 8 header flags, 1,024 sections, 4,096 features, 16-bit opcodes (the highest is 0x0142), 1 flag of
/// static variables, 2 flags of parameters and inline locals, 4 event flags, 3 option bits and 1 value kind. Used up:
/// option flags, scopes, function flags and return kinds; more of these needs a feature and a section.
/// </para>
/// </remarks>
public static partial class BytecodeSerializer
{
    private const int MinCompactInstructionBytes = 2;  // u8 denseOp + u8 mask
    private const int MaxCompactInstructionBytes = 20; // 0xFF+u16(3) + mask(1) + aux(2) + a(2) + b(2) + zigzag64(10)
    private const int MinFunctionDescriptorBytes = 5;  // funcNameLen(1) + fnFlags(1) + insnCount/canonId(1) + intReg(1) + strReg(1)
    private const int MinParameterBytes = 3;           // nameSymIdx(1) + pFlags(1) + regIdx(1)
    private const int MinInlineLocalBytes = 4;         // slotId(1) + nameSymIdx(1) + kindScopeDim(1) + flags(1)
    private const int MinStaticVariableBytes = 3;      // headerByte(1) + flagsByte(1) + nameSymIdx(1)
    private const int MinEventGroupBytes = 2;          // nameLen(1) + handlerCount(1)
    private const int MinEventHandlerBytes = 3;        // funcId(1) + flags(1) + defOrder(1)
    private const int MinSourceFileBytes = 2;          // vpathLen(1) + hasCustomDisplay(1)
    private const int MinSourceRunBytes = 3;           // startPcDelta(1) + fileIdDelta(1) + lineNoDelta(1)
    private const int NonSeekableInitialCapacityCap = 4096;
    private const int ParallelDecodeInstructionThreshold = 65_536;
    private const int ArrayPoolSectionThresholdBytes = 1024 * 1024;
    private const int StreamReadChunkBytes = 2 * 1024 * 1024;

    public static byte[] Serialize(BytecodeModule module) =>
        Serialize(module, options: null, roundTripVerify: true);

    public static byte[] Serialize(BytecodeModule module, BytecodeReadOptions? options = null, bool roundTripVerify = true)
    {
        ArgumentNullException.ThrowIfNull(module);
        using var ms = new MemoryStream();
        Serialize(module, ms, options, roundTripVerify);
        return ms.ToArray();
    }

    /// <summary>
    /// Writes <paramref name="module"/> as a <c>.heb</c> file. The bytes are read back first, so that nothing is ever
    /// published that this Hypera would refuse to load.
    /// </summary>
    /// <exception cref="InvalidDataException">The module would be refused; nothing has been written.</exception>
    public static void Serialize(BytecodeModule module, Stream output) =>
        Serialize(module, output, options: null, roundTripVerify: true);

    public static void Serialize(
        BytecodeModule module,
        Stream output,
        BytecodeReadOptions? options,
        bool roundTripVerify = true)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(output);
        using var buffer = new MemoryStream();
        // A file that needs a feature can be written by whoever has it.
        BytecodeReadOptions checkedWith = (options ?? BytecodeReadOptions.Default) with
        {
            SupportedFeatures = (module.RequiredFeatures.IsDefault ? [] : module.RequiredFeatures).ToHashSet(StringComparer.Ordinal),
        };
        ValidateReadOptions(checkedWith);
        BytecodeReadOptions explainedWith = checkedWith;
        try
        {
            SerializeUnchecked(module, buffer);
            if (roundTripVerify)
            {
                using var written = new MemoryStream(buffer.GetBuffer(), 0, (int)buffer.Length, writable: false);
                Read(written, checkedWith, verify: true, isGame: false, byteProgress: null, cancellationToken: default);
            }
            else
            {
                explainedWith = ApproveSoftLimits(module, checkedWith);
                CheckContents(module, explainedWith);
                if (RefusalForAuthor(module, explainedWith) is { } refusal)
                {
                    throw new InvalidDataException(refusal);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or ResourceLimitExceededException)
        {
            string reason = RefusalForAuthor(module, explainedWith) ?? ex.Message;
            throw new InvalidDataException(HyperaLocalizer.Default.Format("diag.heb.unwritable", null, null, reason), ex);
        }

        output.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static BytecodeReadOptions ApproveSoftLimits(BytecodeModule module, BytecodeReadOptions options)
    {
        var state = new BytecodeReadState(Stream.Null, options);

        void Approve(ResourceLimitKind kind, long actual, int limit, string unitLabel) => state.EnforceSoftLimit(
            kind, actual, limit, unitLabel, $"Invalid .heb module: {actual} {unitLabel} exceed the soft limit {limit}.");

        Approve(ResourceLimitKind.BytecodeInstructionCount,
            module.Instructions.IsDefault ? 0 : module.Instructions.Length, options.MaxInstructionCount, "instructions");
        Approve(ResourceLimitKind.BytecodeFunctionCount,
            module.Functions.IsDefault ? 0 : module.Functions.Length, options.MaxFunctionCount, "functions");
        Approve(ResourceLimitKind.BytecodeIntConstantCount,
            module.IntConstants.IsDefault ? 0 : module.IntConstants.Length, options.MaxConstantCount, "int constants");
        Approve(ResourceLimitKind.BytecodeStringConstantCount,
            module.StringConstants.IsDefault ? 0 : module.StringConstants.Length, options.MaxConstantCount, "string constants");
        Approve(ResourceLimitKind.BytecodeStaticVariableCount,
            module.StaticVariables.IsDefault ? 0 : module.StaticVariables.Length, options.MaxStaticVariableCount, "static variables");
        Approve(ResourceLimitKind.BytecodeDefinedMacroCount,
            module.DefinedMacros.IsDefault ? 0 : module.DefinedMacros.Length, options.MaxDefinedMacroCount, "macros");

        int longest = 0;
        foreach (string text in AuthorTexts(module))
        {
            if (text.Length > options.MaxStringByteLength / 3)
            {
                longest = Math.Max(longest, Encoding.UTF8.GetByteCount(text));
            }
        }

        Approve(ResourceLimitKind.BytecodeStringByteLength, longest, options.MaxStringByteLength, "bytes");
        return state.BuildEffectiveVerifyOptions();
    }

    internal static byte[] SerializeUnchecked(BytecodeModule module)
    {
        using var ms = new MemoryStream();
        SerializeUnchecked(module, ms);
        return ms.ToArray();
    }

    /// <summary>
    /// The bytes without the check that they can be loaded: for the identity of a game compiled in memory, and for
    /// tests that write bad files.
    /// </summary>
    internal static void SerializeUnchecked(BytecodeModule module, Stream output)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(output);
        if (module.Linked is not null)
        {
            throw new InvalidOperationException("A linked module exists only in memory; save the game's own module.");
        }

        ImmutableArray<Instruction> instructions = module.Instructions.IsDefault ? [] : module.Instructions;
        ImmutableArray<DenseIntJumpTable> denseJumpTables = module.DenseIntJumpTables.IsDefault ? [] : module.DenseIntJumpTables;
        ImmutableArray<SparseIntJumpTable> sparseJumpTables = module.SparseIntJumpTables.IsDefault ? [] : module.SparseIntJumpTables;
        ImmutableArray<StringJumpTable> stringJumpTables = module.StringJumpTables.IsDefault ? [] : module.StringJumpTables;
        ImmutableArray<long> intConstants = module.IntConstants.IsDefault ? [] : module.IntConstants;
        ImmutableArray<string> stringConstants = module.StringConstants.IsDefault ? [] : module.StringConstants;
        ImmutableArray<FunctionDescriptor> functions = module.Functions.IsDefault ? [] : module.Functions;
        ImmutableArray<VariableSlotDescriptor> staticVariables = module.StaticVariables.IsDefault ? [] : module.StaticVariables;
        ImmutableArray<EventFunctionGroup> eventGroups = module.EventGroups.IsDefault ? [] : module.EventGroups;
        ImmutableArray<string> definedMacros = module.DefinedMacros.IsDefault ? [] : module.DefinedMacros;
        ImmutableArray<string> macroBodies = module.DefinedMacroBodies.IsDefault ? [] : module.DefinedMacroBodies;
        if (macroBodies.Length != definedMacros.Length)
        {
            throw new InvalidDataException("Invalid .heb module: every #DEFINE macro needs its replacement text.");
        }

        SourceMap sourceMap = module.SourceMap ?? SourceMap.Empty;
        CompilerOptions compilerOptions = module.CompilerOptions ?? CompilerOptions.Default;
        ReplaceConfiguration replaceConfig = module.ReplaceConfig ?? ReplaceConfiguration.Default;

        bool hasAnyJumpTables = !denseJumpTables.IsEmpty || !sparseJumpTables.IsEmpty || !stringJumpTables.IsEmpty;
        BytecodeModuleFlags effectiveFlags = ResolveSerializeFlags(module, compilerOptions, sourceMap, hasAnyJumpTables);
        bool compactInstructions = (effectiveFlags & BytecodeModuleFlags.CompactAosInstructions) != 0;
        bool hasLineSourceMap = (effectiveFlags & BytecodeModuleFlags.HasLineSourceMap) != 0;
        bool hasJumpTablesSection = (effectiveFlags & BytecodeModuleFlags.HasJumpTablesSection) != 0;

        BytecodeModuleHeader header = BytecodeModuleHeader.Create(
            instructionCount: (uint)instructions.Length,
            functionCount: (uint)functions.Length,
            intConstantCount: (uint)intConstants.Length,
            stringConstantCount: (uint)stringConstants.Length,
            staticVariableCount: (uint)staticVariables.Length,
            flags: (ushort)effectiveFlags);

        Span<byte> headerBytes = stackalloc byte[BytecodeModuleHeader.SizeInBytes];
        header.WriteTo(headerBytes);
        output.Write(headerBytes);

        WriteExtensionArea(output, module.RequiredFeatures, module.ExtensionImports, functions);

        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);

        // 1. DefaultFunctionStaticSizes (6 x ULEB128)
        WriteDefaultFunctionStaticSizes(writer, module.DefaultFunctionStaticSizes);

        // 2. CompilerOptions (zero-copy peekable prefix) & ReplaceConfig
        WriteCompilerOptions(writer, compilerOptions);
        WriteReplaceConfig(writer, replaceConfig);
        writer.Flush();

        // 3. Instructions (AoS-Compact PC-rel when bit 2 == 1; flat AoS16 otherwise)
        if (compactInstructions)
        {
            WriteInstructionsCompact(output, instructions.AsSpan());
        }
        else
        {
            WriteInstructionsFlat(output, writer, instructions.AsSpan());
        }

        // 4. Optional JumpTables section (Dense/Sparse Int + Ordinal String jump tables)
        if (hasJumpTablesSection)
        {
            WriteJumpTablesSection(output, denseJumpTables, sparseJumpTables, stringJumpTables);
        }

        // 5. IntConstants (bulk little-endian 8B)
        WriteIntConstants(output, writer, intConstants.AsSpan());

        // 6. StringConstants (order-preserving SoA blob framed by sectionByteLength)
        WriteStringConstantsSoA(output, stringConstants.AsSpan());

        // 7. Metadata (MetaV4NoDup framed by sectionByteLength)
        WriteMetadataSection(output, functions, staticVariables, eventGroups, definedMacros, macroBodies);

        // 8. SourceMap (v4 SoA delta+ZigZag framed by sectionByteLength)
        WriteSourceMapSection(output, sourceMap, hasLineSourceMap);

        writer.Flush();
    }

    public static BytecodeModule Deserialize(ReadOnlySpan<byte> data) =>
        Deserialize(data, options: null, verify: false);

    public static unsafe BytecodeModule Deserialize(
        ReadOnlySpan<byte> data,
        BytecodeReadOptions? options,
        bool verify = false)
    {
        if (data.IsEmpty)
        {
            using var emptyMs = new MemoryStream([], writable: false);
            return Deserialize(emptyMs, options, verify);
        }

        // Pin span in place to read zero-copy without duplicating multi-hundred-MiB payloads via data.ToArray().
        fixed (byte* ptr = &MemoryMarshal.GetReference(data))
        {
            using var ums = new UnmanagedMemoryStream(ptr, data.Length, data.Length, FileAccess.Read);
            return Deserialize(ums, options, verify);
        }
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
        CancellationToken cancellationToken = default) =>
        Read(input, options, verify, isGame: true, byteProgress, cancellationToken);

    internal static BytecodeModule DeserializePluginUnit(byte[] data, BytecodeReadOptions options)
    {
        using var input = new MemoryStream(data, writable: false);
        return Read(input, options, verify: true, isGame: false, byteProgress: null, cancellationToken: default);
    }

    private static BytecodeModule Read(
        Stream input,
        BytecodeReadOptions? options,
        bool verify,
        bool isGame,
        Action<long, long>? byteProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        BytecodeReadOptions opts = options ?? BytecodeReadOptions.Default;
        ValidateReadOptions(opts);

        BoundedCrcDecompressionStream? boundedStream = input as BoundedCrcDecompressionStream;
        bool hasKnownLength = input.CanSeek || boundedStream is not null;
        long totalBytes = input.CanSeek
            ? input.Length
            : boundedStream is not null
                ? boundedStream.DeclaredUncompressedBytes
                : -1L;
        long reportStep = byteProgress is not null && totalBytes > 0
            ? Math.Max(256 * 1024L, totalBytes / 100)
            : long.MaxValue;
        long nextReportAt = reportStep;

        long GetCurrentPosition() =>
            input.CanSeek
                ? input.Position
                : boundedStream is not null
                    ? boundedStream.BytesRead
                    : 0L;

        void MaybeReportProgress()
        {
            if (byteProgress is null || totalBytes <= 0)
            {
                return;
            }

            long pos = GetCurrentPosition();
            if (pos >= nextReportAt)
            {
                byteProgress(Math.Min(pos, totalBytes), totalBytes);
                nextReportAt = pos + reportStep;
            }
        }

        if (byteProgress is not null && totalBytes > 0)
        {
            byteProgress(GetCurrentPosition(), totalBytes);
        }

        var state = new BytecodeReadState(input, opts);
        using var hashed = new HashingReadStream(input);
        input = hashed;

        Span<byte> headerBytes = stackalloc byte[BytecodeModuleHeader.SizeInBytes];
        ReadExactlyOrThrowInvalidData(input, headerBytes, "Truncated .heb bytecode header.");

        if (!BytecodeModuleHeader.TryRead(headerBytes, out BytecodeModuleHeader header))
        {
            if (header.Magic != BytecodeModuleHeader.ExpectedMagic)
            {
                throw new InvalidDataException("Invalid .heb bytecode magic.");
            }

            if (header.Version > 0
                && header.Version is < BytecodeModuleHeader.LowestReadableVersion or > BytecodeModuleHeader.CurrentVersion)
            {
                // A package entry that is damaged must be reported as damaged, not as an old version.
                boundedStream?.VerifyToEnd(cancellationToken);
                throw BytecodeCompatibilityException.ForVersion(header.Version);
            }

            if (header.HasUnknownFlags)
            {
                boundedStream?.VerifyToEnd(cancellationToken);
                throw BytecodeCompatibilityException.ForHeaderFlags(header.Version, header.Flags);
            }

            throw new InvalidDataException("Invalid .heb bytecode header.");
        }

        var moduleFlags = (BytecodeModuleFlags)header.Flags;
        bool compactInstructions = (moduleFlags & BytecodeModuleFlags.CompactAosInstructions) != 0;
        bool hasLineSourceMap = (moduleFlags & BytecodeModuleFlags.HasLineSourceMap) != 0;
        bool hasJumpTablesSection = (moduleFlags & BytecodeModuleFlags.HasJumpTablesSection) != 0;
        int minInsnBytes = compactInstructions ? MinCompactInstructionBytes : Instruction.SizeInBytes;

        ExtensionArea extensions = ReadExtensionArea(
            input, header.Version, hasKnownLength, opts, state, MaybeReportProgress, cancellationToken);

        // Pre-validate all header counts against hard ceilings, remaining stream capacity, and soft caps BEFORE allocating.
        int insnCount = ValidateCount(
            header.InstructionCount,
            opts.MaxInstructionCount,
            ResourceLimitPolicy.HardMaxInstructionCount,
            ResourceLimitKind.BytecodeInstructionCount,
            "instructions",
            input,
            minInsnBytes,
            "InstructionCount",
            state);
        int funcCount = ValidateCount(
            header.FunctionCount,
            opts.MaxFunctionCount,
            ResourceLimitPolicy.HardMaxFunctionCount,
            ResourceLimitKind.BytecodeFunctionCount,
            "functions",
            input,
            MinFunctionDescriptorBytes,
            "FunctionCount",
            state);
        int intConstCount = ValidateCount(
            header.IntConstantCount,
            opts.MaxConstantCount,
            ResourceLimitPolicy.HardMaxConstantCount,
            ResourceLimitKind.BytecodeIntConstantCount,
            "int constants",
            input,
            sizeof(long),
            "IntConstantCount",
            state);
        int strConstCount = ValidateCount(
            header.StringConstantCount,
            opts.MaxConstantCount,
            ResourceLimitPolicy.HardMaxConstantCount,
            ResourceLimitKind.BytecodeStringConstantCount,
            "string constants",
            input,
            1,
            "StringConstantCount",
            state);
        int staticVarCount = ValidateCount(
            header.StaticVariableCount,
            opts.MaxStaticVariableCount,
            ResourceLimitPolicy.HardMaxStaticVariableCount,
            ResourceLimitKind.BytecodeStaticVariableCount,
            "static variables",
            input,
            MinStaticVariableBytes,
            "StaticVariableCount",
            state);

        if (TryGetKnownRemainingBytes(input, out long remainingAfterHeader))
        {
            long minCombinedBytes =
                (long)insnCount * minInsnBytes
                + (long)funcCount * MinFunctionDescriptorBytes
                + (long)intConstCount * sizeof(long)
                + (long)strConstCount
                + (long)staticVarCount * MinStaticVariableBytes;
            if (minCombinedBytes > remainingAfterHeader)
            {
                throw new InvalidDataException(
                    $"Truncated .heb stream: header counts require at least {minCombinedBytes} bytes, but only {remainingAfterHeader} bytes remain.");
            }
        }

        try
        {
            // All stream I/O executes strictly sequentially on the calling thread so non-seekable
            // streams and BoundedCrcDecompressionStream maintain linear decompression and CRC-32 state.
            FunctionStaticDefaultSizes defaultStaticSizes = ReadDefaultFunctionStaticSizes(input);
            CompilerOptions compilerOptions = ReadCompilerOptions(input, opts, state);
            ReplaceConfiguration replaceConfig = ReadReplaceConfig(input, opts, state);
            MaybeReportProgress();

            int decodeParallelism = opts.ResolveDecodeParallelism();
            bool useParallelSectionDecode = decodeParallelism > 1 && insnCount >= ParallelDecodeInstructionThreshold;

            ImmutableArray<Instruction> instructions = default;
            OpCode[]? denseToOp = null;
            using var compactInsnBuf = compactInstructions
                ? ReadCompactInstructionsSectionHeaderAndBytes(input, insnCount, hasKnownLength, MaybeReportProgress, cancellationToken, out denseToOp)
                : default;

            if (!compactInstructions)
            {
                EnsureRemainingBytes(input, insnCount, Instruction.SizeInBytes, "InstructionCount");
                instructions = ReadInstructionsFlat(input, insnCount, hasKnownLength, MaybeReportProgress, cancellationToken);
            }
            else if (!useParallelSectionDecode)
            {
                instructions = DecodeInstructionsCompact(compactInsnBuf.Span, denseToOp!, insnCount, cancellationToken);
                MaybeReportProgress();
            }

            DecodedJumpTables jumpTables = DecodedJumpTables.Empty;
            using var jumpTablesBuf = hasJumpTablesSection
                ? ReadJumpTablesSectionBytes(input, hasKnownLength, MaybeReportProgress, cancellationToken)
                : default;
            if (hasJumpTablesSection && !useParallelSectionDecode)
            {
                jumpTables = DecodeJumpTablesSection(jumpTablesBuf.Span, opts, state, cancellationToken);
            }

            // IntConstants: direct bulk LE read.
            EnsureRemainingBytes(input, intConstCount, sizeof(long), "IntConstantCount");
            ImmutableArray<long> intConstants = ReadIntConstants(input, intConstCount, hasKnownLength, MaybeReportProgress, cancellationToken);
            MaybeReportProgress();

            // Read framed section bytes sequentially on the I/O thread.
            ulong strSectionLenU64 = ReadVarUInt64(input, "Truncated .heb StringConstants section length.");
            int strSectionLen = ValidateSectionByteLength(
                strSectionLenU64,
                minBytes: strConstCount == 0 ? 0L : strConstCount,
                maxBytes: strConstCount == 0 ? 0L : ResourceLimitPolicy.HardMaxByteArrayLength,
                input,
                "StringConstants");
            using var strSectionBuf = ReadSectionBytes(input, strSectionLen, hasKnownLength, "Truncated .heb StringConstants section.", MaybeReportProgress, cancellationToken);

            ImmutableArray<string> strConstants = default;
            if (!useParallelSectionDecode)
            {
                strConstants = DecodeStringConstantsSoA(strSectionBuf.Span, strConstCount, opts, state, cancellationToken);
            }

            ulong metaSectionLenU64 = ReadVarUInt64(input, "Truncated .heb Metadata section length.");
            long minMetaBytes = 1L + (long)funcCount * MinFunctionDescriptorBytes + (long)staticVarCount * MinStaticVariableBytes;
            int metaSectionLen = ValidateSectionByteLength(
                metaSectionLenU64,
                minBytes: minMetaBytes,
                maxBytes: ResourceLimitPolicy.HardMaxByteArrayLength,
                input,
                "Metadata");
            using var metaSectionBuf = ReadSectionBytes(input, metaSectionLen, hasKnownLength, "Truncated .heb Metadata section.", MaybeReportProgress, cancellationToken);

            DecodedMetadata metadata = default;
            if (!useParallelSectionDecode)
            {
                metadata = DecodeMetadataSection(metaSectionBuf.Span, funcCount, staticVarCount, opts, state, cancellationToken);
            }

            ulong sourceMapLenU64 = ReadVarUInt64(input, "Truncated .heb SourceMap section length.");
            int sourceMapLen = ValidateSectionByteLength(
                sourceMapLenU64,
                minBytes: 2L, // fileCount(1) + fileFlags(1) minimum (plus runCount(1) -> >= 3)
                maxBytes: ResourceLimitPolicy.HardMaxByteArrayLength,
                input,
                "SourceMap");
            using var sourceMapBuf = ReadSectionBytes(input, sourceMapLen, hasKnownLength, "Truncated .heb SourceMap section.", MaybeReportProgress, cancellationToken);

            if (input.ReadByte() >= 0)
            {
                throw new InvalidDataException("Malformed .heb file: there are bytes after the last section.");
            }

            // Guarantee full EOF +1B decompression-bomb probe and CRC-32 verification BEFORE parallel decode or returning any module.
            boundedStream?.VerifyToEnd(cancellationToken);

            SourceMap sourceMap;
            if (useParallelSectionDecode)
            {
                sourceMap = SourceMap.Empty;
                Exception? insnEx = null;
                Exception? jtEx = null;
                Exception? strEx = null;
                Exception? metaEx = null;
                Exception? smEx = null;

                byte[] insnArr = compactInsnBuf.Array;
                int insnLen = compactInsnBuf.Length;
                OpCode[]? localDense = denseToOp;
                byte[] jtArr = jumpTablesBuf.Array;
                int jtLen = jumpTablesBuf.Length;
                byte[] strArr = strSectionBuf.Array;
                int strLen = strSectionBuf.Length;
                byte[] metaArr = metaSectionBuf.Array;
                int metaLen = metaSectionBuf.Length;
                byte[] smArr = sourceMapBuf.Array;
                int smLen = sourceMapBuf.Length;

                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = decodeParallelism,
                    CancellationToken = cancellationToken,
                };

                var tasks = new List<Action>(5);
                if (compactInstructions)
                {
                    tasks.Add(() =>
                    {
                        try
                        {
                            instructions = DecodeInstructionsCompact(insnArr.AsSpan(0, insnLen), localDense!, insnCount, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            insnEx = ex;
                        }
                    });
                }

                if (hasJumpTablesSection)
                {
                    tasks.Add(() =>
                    {
                        try
                        {
                            jumpTables = DecodeJumpTablesSection(jtArr.AsSpan(0, jtLen), opts, state, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            jtEx = ex;
                        }
                    });
                }

                tasks.Add(() =>
                {
                    try
                    {
                        strConstants = DecodeStringConstantsSoA(strArr.AsSpan(0, strLen), strConstCount, opts, state, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        strEx = ex;
                    }
                });

                tasks.Add(() =>
                {
                    try
                    {
                        metadata = DecodeMetadataSection(metaArr.AsSpan(0, metaLen), funcCount, staticVarCount, opts, state, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        metaEx = ex;
                    }
                });

                tasks.Add(() =>
                {
                    try
                    {
                        sourceMap = DecodeSourceMapSection(smArr.AsSpan(0, smLen), hasLineSourceMap, opts, state, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        smEx = ex;
                    }
                });

                Parallel.Invoke(parallelOptions, tasks.ToArray());
                RethrowFirstDeterministic(insnEx, jtEx, strEx, metaEx, smEx);
            }
            else
            {
                sourceMap = DecodeSourceMapSection(sourceMapBuf.Span, hasLineSourceMap, opts, state, cancellationToken);
            }

            if (byteProgress is not null && totalBytes > 0)
            {
                byteProgress(totalBytes, totalBytes);
            }

            var module = new BytecodeModule
            {
                Header = header,
                ModuleFlags = moduleFlags,
                CompilerOptions = compilerOptions,
                ReplaceConfig = replaceConfig,
                Instructions = instructions,
                DenseIntJumpTables = jumpTables.Dense,
                SparseIntJumpTables = jumpTables.Sparse,
                StringJumpTables = jumpTables.Strings,
                IntConstants = intConstants,
                StringConstants = strConstants,
                Functions = ApplyFunctionAttributes(metadata.Functions, extensions.Attributes),
                ExtensionImports = extensions.Imports,
                RequiredFeatures = extensions.RequiredFeatures,
                EventGroups = metadata.EventGroups,
                StaticVariables = metadata.StaticVariables,
                DefinedMacros = metadata.DefinedMacros,
                DefinedMacroBodies = metadata.DefinedMacroBodies,
                SourceMap = sourceMap,
                DefaultFunctionStaticSizes = defaultStaticSizes,
            };

            CheckContents(module, state.BuildEffectiveVerifyOptions());
            if (isGame)
            {
                CheckBuiltinVariables(module);
            }

            if (verify || opts.VerifyBytecode)
            {
                BytecodeVerifier.Verify(module, state.BuildEffectiveVerifyOptions());
            }

            module.SetGameFingerprint(new Lazy<string>(hashed.HashHex()));
            return module;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Unexpected end of .heb bytecode stream.", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("Integer overflow while decoding .heb bytecode stream.", ex);
        }
    }

    /// <summary>
    /// Safely peeks just the <see cref="CompilerOptions"/> prefix from a raw HEB v5 <c>.heb</c> span without
    /// copying the payload or running full deserialization.
    /// Used by <see cref="HepPackageWriter"/> to auto-populate <c>compilerOptionsSummary</c> in v2 manifests.
    /// </summary>
    internal static bool TryReadCompilerOptions(ReadOnlySpan<byte> hebBytes, out CompilerOptions? compilerOptions)
    {
        compilerOptions = null;
        // Minimum possible prefix: 28B header + 4B empty extension area + 6x1B DefaultFunctionStaticSizes
        // + 4B flags + 1B modeByte + 1B strLen(0)
        const int MinFixedPrefixBytes = BytecodeModuleHeader.SizeInBytes + 4 + 6 + 4 + 1 + 1;
        if (hebBytes.Length < MinFixedPrefixBytes)
        {
            return false;
        }

        if (!BytecodeModuleHeader.TryRead(hebBytes[..BytecodeModuleHeader.SizeInBytes], out _))
        {
            return false;
        }

        int pos = BytecodeModuleHeader.SizeInBytes;
        if (!TrySkipExtensionArea(hebBytes, ref pos))
        {
            return false;
        }

        // Skip 6 x ULEB128 DefaultFunctionStaticSizes (each must fit in non-negative int32).
        for (int i = 0; i < 6; i++)
        {
            if (!TryReadVarUInt32(hebBytes, ref pos, out uint sz) || sz > int.MaxValue)
            {
                return false;
            }
        }

        if (hebBytes.Length - pos < 4 + 1)
        {
            return false;
        }

        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(hebBytes.Slice(pos, 4));
        pos += 4;
        byte modeByte = hebBytes[pos++];
        byte extOptByte = 0;
        if ((modeByte & ModeByteHasExtendedOptMask) != 0)
        {
            if (hebBytes.Length - pos < 1 + 1)
            {
                return false;
            }

            extOptByte = hebBytes[pos++];
        }

        if (!TryReadVarUInt32(hebBytes, ref pos, out uint strLen))
        {
            return false;
        }

        if (strLen > (uint)BytecodeReadOptions.Default.MaxStringByteLength || (ulong)(hebBytes.Length - pos) < strLen)
        {
            return false;
        }

        string continuationBr = strLen == 0
            ? string.Empty
            : Encoding.UTF8.GetString(hebBytes.Slice(pos, (int)strLen));

        if (HasReservedOptionValue(modeByte, extOptByte))
        {
            return false;
        }

        compilerOptions = BuildCompilerOptions(flags, modeByte, extOptByte, continuationBr);
        return true;
    }

    private static BytecodeModuleFlags ResolveSerializeFlags(
        BytecodeModule module,
        CompilerOptions compilerOptions,
        SourceMap sourceMap,
        bool hasAnyJumpTables)
    {
        BytecodeModuleFlags flags;
        if (module.ModuleFlags != BytecodeModuleFlags.None)
        {
            flags = module.ModuleFlags;
        }
        else if (module.Header.Flags != 0)
        {
            flags = (BytecodeModuleFlags)module.Header.Flags;
        }
        else
        {
            bool isRelease = compilerOptions.OptimizationProfile == BytecodeOptimizationProfile.Release;
            flags = BytecodeModuleFlags.None;
            if (isRelease)
            {
                flags |= BytecodeModuleFlags.IsReleaseBuild;
            }

            if (compilerOptions.OptimizationProfile != BytecodeOptimizationProfile.DebugUnoptimized)
            {
                flags |= BytecodeModuleFlags.IsOptimized;
            }

            if (compilerOptions.EffectiveCompactInstructions)
            {
                flags |= BytecodeModuleFlags.CompactAosInstructions;
            }

            if (compilerOptions.StripDebugStatements)
            {
                flags |= BytecodeModuleFlags.DebugStatementsStripped;
            }

            if (!isRelease && sourceMap.Runs.Count > 0)
            {
                flags |= BytecodeModuleFlags.HasLineSourceMap;
            }
        }

        if (hasAnyJumpTables)
        {
            flags |= BytecodeModuleFlags.HasJumpTablesSection;
        }

        if (((ushort)flags & ~(ushort)BytecodeModuleFlags.KnownMask) != 0)
        {
            throw new InvalidDataException(
                $"Unsupported .heb bytecode header flags 0x{(ushort)flags:X4}: reserved bits 8..15 must be zero.");
        }

        return flags;
    }

    private static void RethrowFirstDeterministic(Exception? e0, Exception? e1, Exception? e2, Exception? e3, Exception? e4)
    {
        if (e0 is null && e1 is null && e2 is null && e3 is null && e4 is null)
        {
            return;
        }

        // Preserve cancellation first, then hard InvalidDataException over soft ResourceLimitExceededException,
        // breaking ties strictly in canonical section order (Instructions -> JumpTables -> StringConstants -> Metadata -> SourceMap).
        ReadOnlySpan<Exception?> ordered = [e0, e1, e2, e3, e4];
        foreach (Exception? ex in ordered)
        {
            if (ex is OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
        }

        foreach (Exception? ex in ordered)
        {
            if (ex is InvalidDataException or OverflowException or EndOfStreamException)
            {
                if (ex is InvalidDataException)
                {
                    ExceptionDispatchInfo.Capture(ex).Throw();
                }

                throw new InvalidDataException("Malformed .heb bytecode section.", ex);
            }
        }

        foreach (Exception? ex in ordered)
        {
            if (ex is not null)
            {
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
        }
    }

    private static int ValidateSectionByteLength(
        ulong sectionLen,
        long minBytes,
        long maxBytes,
        Stream input,
        string sectionName)
    {
        if (sectionLen > (ulong)ResourceLimitPolicy.HardMaxByteArrayLength || sectionLen > (ulong)maxBytes)
        {
            throw new InvalidDataException(
                $"Invalid .heb {sectionName} section byte length {sectionLen} exceeds hard limit ({Math.Min(maxBytes, ResourceLimitPolicy.HardMaxByteArrayLength)}).");
        }

        long len = (long)sectionLen;
        if (len < minBytes)
        {
            throw new InvalidDataException(
                $"Malformed .heb {sectionName} section byte length {len} is smaller than required minimum {minBytes} bytes.");
        }

        if (len > 0 && TryGetKnownRemainingBytes(input, out long remaining) && len > remaining)
        {
            throw new InvalidDataException(
                $"Truncated .heb {sectionName} section: declared {len} bytes, but only {remaining} bytes remain.");
        }

        return (int)len;
    }

    private static RentedOrOwnedBuffer ReadSectionBytes(
        Stream input,
        int byteLength,
        bool hasKnownLength,
        string truncatedMessage,
        Action maybeReportProgress,
        CancellationToken cancellationToken)
    {
        if (byteLength == 0)
        {
            return default;
        }

        if (hasKnownLength)
        {
            bool rented = byteLength <= ArrayPoolSectionThresholdBytes;
            byte[] buffer = rented ? ArrayPool<byte>.Shared.Rent(byteLength) : new byte[byteLength];
            try
            {
                int offset = 0;
                while (offset < byteLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int take = Math.Min(byteLength - offset, StreamReadChunkBytes);
                    ReadExactlyOrThrowInvalidData(input, buffer.AsSpan(offset, take), truncatedMessage);
                    offset += take;
                    maybeReportProgress();
                }

                return new RentedOrOwnedBuffer(buffer, byteLength, rented);
            }
            catch
            {
                if (rented)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                throw;
            }
        }

        // Unknown-length non-seekable stream: grow geometrically in bounded chunks so forged length prefixes cannot OOM.
        const int ChunkSize = 64 * 1024;
        int initialCap = Math.Min(byteLength, ChunkSize);
        using var ms = new MemoryStream(initialCap);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(initialCap);
        try
        {
            int left = byteLength;
            while (left > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = input.Read(chunk, 0, Math.Min(left, chunk.Length));
                if (read == 0)
                {
                    throw new InvalidDataException(truncatedMessage);
                }

                ms.Write(chunk, 0, read);
                left -= read;
                maybeReportProgress();
            }

            byte[] result = ms.ToArray();
            return new RentedOrOwnedBuffer(result, result.Length, rented: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static void ReadExactlyOrThrowInvalidData(Stream stream, Span<byte> destination, string truncatedMessage)
    {
        try
        {
            stream.ReadExactly(destination);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException(truncatedMessage, ex);
        }
    }

    private static bool TryGetKnownRemainingBytes(Stream stream, out long remainingBytes)
    {
        if (stream is HashingReadStream hashed)
        {
            stream = hashed.Source;
        }

        if (stream.CanSeek)
        {
            remainingBytes = Math.Max(0L, stream.Length - stream.Position);
            return true;
        }

        if (stream is BoundedCrcDecompressionStream bounded)
        {
            remainingBytes = Math.Max(0L, bounded.DeclaredUncompressedBytes - bounded.BytesRead);
            return true;
        }

        remainingBytes = -1L;
        return false;
    }

    private static void EnsureRemainingBytes(Stream stream, int count, int minBytesPerElement, string fieldName)
    {
        if (count > 0 && minBytesPerElement > 0 && TryGetKnownRemainingBytes(stream, out long remaining))
        {
            if (count > remaining / minBytesPerElement)
            {
                throw new InvalidDataException(
                    $"Truncated .heb stream: {fieldName} count {count} requires at least {count * (long)minBytesPerElement} bytes, but only {remaining} bytes remain.");
            }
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
            || opts.MaxMacroBodyLength < 0
            || opts.MaxMacroTextLength < 0
            || opts.MaxCharacterVariableElements < 0
            || opts.MaxElementsPerCharacter < 0
            || opts.MaxScopedNameTextLength < 0
            || opts.MaxStaticLocalReferenceCount < 0
            || opts.MaxSourceFileCount < 0
            || opts.MaxSourceMapRunCount < 0
            || opts.MaxLongListCount < 0
            || opts.MaxRegisterCount < 0
            || opts.MaxJumpTableCount < 0
            || opts.MaxJumpTableEntryCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(opts), "BytecodeReadOptions limits must be non-negative.");
        }
    }

    private static int ValidateCount(
        long count,
        int softLimit,
        int hardCeiling,
        ResourceLimitKind kind,
        string unitLabel,
        Stream stream,
        int minBytesPerElement,
        string fieldName,
        BytecodeReadState state)
    {
        if (count < 0 || count > hardCeiling)
        {
            throw new InvalidDataException($"Invalid .heb {fieldName} count {count} (hard limit: 0..{hardCeiling}).");
        }

        if (count > 0 && minBytesPerElement > 0 && TryGetKnownRemainingBytes(stream, out long remaining))
        {
            if (count > remaining / minBytesPerElement)
            {
                throw new InvalidDataException(
                    $"Truncated .heb stream: {fieldName} count {count} requires at least {count * (long)minBytesPerElement} bytes, but only {remaining} bytes remain.");
            }
        }

        if (count > softLimit)
        {
            state.EnforceSoftLimit(
                kind,
                count,
                softLimit,
                unitLabel,
                $"Invalid .heb {fieldName} count {count} exceeds soft limit {softLimit} (allowed: 0..{softLimit}).");
        }

        return (int)count;
    }

    private static int ValidateSpanCount(
        ulong countU64,
        int softLimit,
        int hardCeiling,
        ResourceLimitKind kind,
        string unitLabel,
        int remainingBytes,
        int minBytesPerElement,
        string fieldName,
        BytecodeReadState state)
    {
        if (countU64 > (ulong)hardCeiling)
        {
            throw new InvalidDataException($"Invalid .heb {fieldName} count {countU64} (hard limit: 0..{hardCeiling}).");
        }

        int count = (int)countU64;
        if (count > 0 && minBytesPerElement > 0 && count > remainingBytes / minBytesPerElement)
        {
            throw new InvalidDataException(
                $"Truncated .heb section: {fieldName} count {count} requires at least {count * (long)minBytesPerElement} bytes, but only {remainingBytes} bytes remain.");
        }

        if (count > softLimit)
        {
            state.EnforceSoftLimit(
                kind,
                count,
                softLimit,
                unitLabel,
                $"Invalid .heb {fieldName} count {count} exceeds soft limit {softLimit} (allowed: 0..{softLimit}).");
        }

        return count;
    }

    private static int ValidateSpanHardCount(ulong countU64, int maxLimit, int remainingBytes, int minBytesPerElement, string fieldName)
    {
        if (countU64 > (ulong)maxLimit)
        {
            throw new InvalidDataException($"Invalid .heb {fieldName} count {countU64} (allowed: 0..{maxLimit}).");
        }

        int count = (int)countU64;
        if (count > 0 && minBytesPerElement > 0 && count > remainingBytes / minBytesPerElement)
        {
            throw new InvalidDataException(
                $"Truncated .heb section: {fieldName} count {count} requires at least {count * (long)minBytesPerElement} bytes, but only {remainingBytes} bytes remain.");
        }

        return count;
    }

    private static ImmutableArray<T>.Builder CreateSafeBuilder<T>(int count, bool canPreallocate) =>
        ImmutableArray.CreateBuilder<T>(canPreallocate ? count : Math.Min(count, NonSeekableInitialCapacityCap));

    private struct RentedOrOwnedBuffer(byte[] array, int length, bool rented) : IDisposable
    {
        private byte[]? _array = array;
        private readonly int _length = length;
        private readonly bool _rented = rented;

        public readonly byte[] Array => _array ?? [];
        public readonly int Length => _length;
        public readonly ReadOnlySpan<byte> Span => _array is null || _length == 0 ? ReadOnlySpan<byte>.Empty : _array.AsSpan(0, _length);

        public void Dispose()
        {
            byte[]? arr = _array;
            _array = null;
            if (_rented && arr is not null)
            {
                ArrayPool<byte>.Shared.Return(arr);
            }
        }
    }

    private readonly record struct DecodedJumpTables(
        ImmutableArray<DenseIntJumpTable> Dense,
        ImmutableArray<SparseIntJumpTable> Sparse,
        ImmutableArray<StringJumpTable> Strings)
    {
        public static DecodedJumpTables Empty { get; } = new(
            ImmutableArray<DenseIntJumpTable>.Empty,
            ImmutableArray<SparseIntJumpTable>.Empty,
            ImmutableArray<StringJumpTable>.Empty);
    }

    private readonly record struct DecodedMetadata(
        ImmutableArray<FunctionDescriptor> Functions,
        ImmutableArray<VariableSlotDescriptor> StaticVariables,
        ImmutableArray<EventFunctionGroup> EventGroups,
        ImmutableArray<string> DefinedMacros,
        ImmutableArray<string> DefinedMacroBodies);

    /// <summary>
    /// Thread-safe soft-limit approval gate shared across sequential header checks and optional parallel section decoders.
    /// </summary>
    private sealed class BytecodeReadState
    {
        private readonly Lock _sync = new();
        private readonly BytecodeReadOptions _options;
        private readonly string? _packagePath;
        private readonly string? _entryPath;
        private readonly string? _packageFingerprint;
        private readonly long _compressedBytes;
        private readonly long _uncompressedBytes;
        private Dictionary<ResourceLimitKind, long>? _approvedMaxByKind;

        public BytecodeReadState(Stream input, BytecodeReadOptions options)
        {
            _options = options;
            if (input is BoundedCrcDecompressionStream bounded)
            {
                _packagePath = bounded.PackagePath;
                _entryPath = bounded.EntryPath;
                _packageFingerprint = bounded.PackageFingerprint;
                _compressedBytes = bounded.CompressedBytes;
                _uncompressedBytes = bounded.DeclaredUncompressedBytes;
            }
            else if (input is FileStream fs)
            {
                _packagePath = null;
                _entryPath = fs.Name;
                _packageFingerprint = null;
                long len = fs.CanSeek ? fs.Length : 0L;
                _compressedBytes = len;
                _uncompressedBytes = len;
            }
            else
            {
                _packagePath = null;
                _entryPath = null;
                _packageFingerprint = null;
                long len = input.CanSeek ? input.Length : 0L;
                _compressedBytes = len;
                _uncompressedBytes = len;
            }
        }

        public void EnforceSoftLimit(
            ResourceLimitKind kind,
            long actual,
            long limit,
            string unitLabel,
            string message)
        {
            if (actual <= limit)
            {
                return;
            }

            lock (_sync)
            {
                if (_approvedMaxByKind is not null
                    && _approvedMaxByKind.TryGetValue(kind, out long approvedMax)
                    && actual <= approvedMax)
                {
                    return;
                }

                var context = new ResourceLimitPromptContext(
                    Kind: kind,
                    PackagePath: _packagePath,
                    EntryPath: _entryPath,
                    PackageFingerprint: _packageFingerprint,
                    CompressedBytes: _compressedBytes,
                    UncompressedBytes: _uncompressedBytes,
                    CompressionRatio: ResourceLimitPolicy.ComputeCompressionRatio(_uncompressedBytes, _compressedBytes),
                    LimitBytesOrCount: limit,
                    ActualBytesOrCount: actual,
                    UnitLabel: unitLabel);

                ResourceLimitPolicy.EnforceSoftLimit(context, _options.SoftLimitApprovalCallback, message);

                _approvedMaxByKind ??= new Dictionary<ResourceLimitKind, long>();
                _approvedMaxByKind[kind] = actual;
            }
        }

        public BytecodeReadOptions BuildEffectiveVerifyOptions()
        {
            lock (_sync)
            {
                Dictionary<ResourceLimitKind, long>? approvedMap = _approvedMaxByKind;
                if (approvedMap is null || approvedMap.Count == 0)
                {
                    return _options;
                }

                static int GetEffective(Dictionary<ResourceLimitKind, long> map, ResourceLimitKind kind, int configured) =>
                    map.TryGetValue(kind, out long approved) && approved > configured
                        ? checked((int)approved)
                        : configured;

                int maxConst = Math.Max(
                    GetEffective(approvedMap, ResourceLimitKind.BytecodeIntConstantCount, _options.MaxConstantCount),
                    GetEffective(approvedMap, ResourceLimitKind.BytecodeStringConstantCount, _options.MaxConstantCount));

                return _options with
                {
                    MaxInstructionCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeInstructionCount, _options.MaxInstructionCount),
                    MaxFunctionCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeFunctionCount, _options.MaxFunctionCount),
                    MaxConstantCount = maxConst,
                    MaxStaticVariableCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeStaticVariableCount, _options.MaxStaticVariableCount),
                    MaxStringByteLength = GetEffective(approvedMap, ResourceLimitKind.BytecodeStringByteLength, _options.MaxStringByteLength),
                    MaxEventGroupCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeEventGroupCount, _options.MaxEventGroupCount),
                    MaxEventHandlersPerGroup = GetEffective(approvedMap, ResourceLimitKind.BytecodeEventHandlersPerGroup, _options.MaxEventHandlersPerGroup),
                    MaxParametersPerFunction = GetEffective(approvedMap, ResourceLimitKind.BytecodeParametersPerFunction, _options.MaxParametersPerFunction),
                    MaxLocalVariablesPerFunction = GetEffective(approvedMap, ResourceLimitKind.BytecodeLocalVariablesPerFunction, _options.MaxLocalVariablesPerFunction),
                    MaxDefaultValueCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeDefaultValueCount, _options.MaxDefaultValueCount),
                    MaxDefinedMacroCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeDefinedMacroCount, _options.MaxDefinedMacroCount),
                    MaxSourceFileCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeSourceFileCount, _options.MaxSourceFileCount),
                    MaxSourceMapRunCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeSourceMapRunCount, _options.MaxSourceMapRunCount),
                    MaxLongListCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeLongListCount, _options.MaxLongListCount),
                    MaxJumpTableCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeJumpTableCount, _options.MaxJumpTableCount),
                    MaxJumpTableEntryCount = GetEffective(approvedMap, ResourceLimitKind.BytecodeJumpTableEntryCount, _options.MaxJumpTableEntryCount),
                };
            }
        }
    }

    private sealed class HashingReadStream(Stream source) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public Stream Source => source;
        public override bool CanRead => true;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = source.Read(buffer);
            _hash.AppendData(buffer[..read]);
            return read;
        }

        public override int ReadByte()
        {
            byte value = 0;
            return Read(new Span<byte>(ref value)) == 0 ? -1 : value;
        }

        public string HashHex() => Convert.ToHexStringLower(_hash.GetCurrentHash());

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
