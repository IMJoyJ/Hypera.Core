using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Persistence;

// HEB v5 extension area, directly after the 28-byte header. All integers are little-endian.
//   u32 sectionCount
//   per section: 4 bytes tag (ASCII), u16 flags (bit 0 = required), u16 section version, u64 length, payload
// A reader refuses a required section whose tag or version it does not know and skips an optional one.
public static partial class BytecodeSerializer
{
    private const int MaxExtensionSectionCount = 1024;
    private const int MaxRequiredFeatureCount = 4096;
    private const int ExtensionSectionHeaderBytes = 16;
    private const ushort SectionRequired = 1;
    private const ushort SectionVersion = 1;
    private const string FeatureTag = "FEAT";
    private const string ImportTag = "EXTI";
    private const string AttributeTag = "FNAT";

    private const byte ImportIsVariadic = 1 << 0;
    private const byte ImportIsUsed = 1 << 1;
    private const byte ImportIsForm = 1 << 2;
    private const FunctionAttributes KnownFunctionAttributes = FunctionAttributes.Exported | FunctionAttributes.BodyOmitted;

    private readonly record struct ExtensionArea(
        ImmutableArray<string> RequiredFeatures,
        ImmutableArray<ExtensionImport> Imports,
        byte[]? Attributes);

    private static void WriteExtensionArea(
        Stream output,
        ImmutableArray<string> requiredFeatures,
        ImmutableArray<ExtensionImport> imports,
        ImmutableArray<FunctionDescriptor> functions)
    {
        var sections = new List<(string Tag, byte[] Payload)>(3);
        if (!requiredFeatures.IsDefaultOrEmpty)
        {
            sections.Add((FeatureTag, EncodeSection(w =>
            {
                WriteVarUInt32(w, (uint)requiredFeatures.Length);
                foreach (string feature in requiredFeatures)
                {
                    WriteVarUtf8String(w, feature);
                }
            })));
        }

        if (!imports.IsDefaultOrEmpty)
        {
            sections.Add((ImportTag, EncodeSection(w => WriteImports(w, imports))));
        }

        int attributed = functions.Count(static f => f.Attributes != FunctionAttributes.None);
        if (attributed > 0)
        {
            sections.Add((AttributeTag, EncodeSection(w =>
            {
                WriteVarUInt32(w, (uint)attributed);
                for (int i = 0; i < functions.Length; i++)
                {
                    if (functions[i].Attributes != FunctionAttributes.None)
                    {
                        WriteVarUInt32(w, (uint)i);
                        w.Write((byte)functions[i].Attributes);
                    }
                }
            })));
        }

        Span<byte> header = stackalloc byte[ExtensionSectionHeaderBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)sections.Count);
        output.Write(header[..sizeof(uint)]);
        foreach ((string tag, byte[] payload) in sections)
        {
            Encoding.ASCII.GetBytes(tag, header);
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], SectionRequired);
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], SectionVersion);
            BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)payload.Length);
            output.Write(header);
            output.Write(payload);
        }
    }

    private static byte[] EncodeSection(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8);
        write(writer);
        writer.Flush();
        return ms.ToArray();
    }

    private static void WriteImports(BinaryWriter w, ImmutableArray<ExtensionImport> imports)
    {
        WriteVarUInt32(w, (uint)imports.Length);
        foreach (ExtensionImport import in imports)
        {
            ExtensionSignature signature = import.Signature;
            ImmutableArray<ExtensionParameter> parameters = signature.Parameters.IsDefault ? [] : signature.Parameters;
            WriteVarUtf8String(w, signature.Name);
            w.Write((byte)signature.ReturnKind);
            w.Write((byte)((signature.IsVariadic ? ImportIsVariadic : 0)
                | (import.IsUsed ? ImportIsUsed : 0)
                | (import.IsForm ? ImportIsForm : 0)));
            WriteVarUInt32(w, (uint)parameters.Length);
            foreach (ExtensionParameter parameter in parameters)
            {
                w.Write((byte)parameter.Kind);
                w.Write((byte)(parameter.IsOptional ? 1 : 0));
                WriteVarUtf8String(w, parameter.Name);
            }
        }
    }

    // Runs before anything else is decoded, so that an engine names what it lacks instead of failing on an
    // opcode it has never heard of.
    private static ExtensionArea ReadExtensionArea(
        Stream input,
        ushort formatVersion,
        bool hasKnownLength,
        BytecodeReadOptions opts,
        BytecodeReadState state,
        Action maybeReportProgress,
        CancellationToken cancellationToken)
    {
        const string truncated = "Truncated .heb extension area.";
        Span<byte> header = stackalloc byte[ExtensionSectionHeaderBytes];
        ReadExactlyOrThrowInvalidData(input, header[..sizeof(uint)], truncated);
        uint sectionCount = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (sectionCount > MaxExtensionSectionCount)
        {
            throw new InvalidDataException(
                $"Invalid .heb extension section count {sectionCount} (allowed: 0..{MaxExtensionSectionCount}).");
        }

        byte[]? features = null;
        byte[]? imports = null;
        byte[]? attributes = null;
        string? unknownRequired = null;

        for (uint i = 0; i < sectionCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadExactlyOrThrowInvalidData(input, header, truncated);
            string tag = Encoding.Latin1.GetString(header[..4]);
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            bool required = (flags & SectionRequired) != 0;
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);

            bool known = tag is FeatureTag or ImportTag or AttributeTag;
            if (!known || version != SectionVersion || flags != SectionRequired)
            {
                // A file cannot run without its features and imports, and none of the three may carry flags that
                // nobody knows: those in any other form are refused, whatever their required bit says.
                if (required || tag is FeatureTag or ImportTag || (tag == AttributeTag && version == SectionVersion))
                {
                    unknownRequired ??= tag;
                }

                SkipSection(input, length, maybeReportProgress, cancellationToken);
                continue;
            }

            int byteLength = ValidateSectionByteLength(length, 1, ResourceLimitPolicy.HardMaxByteArrayLength, input, tag);
            using var buffer = ReadSectionBytes(input, byteLength, hasKnownLength, truncated, maybeReportProgress, cancellationToken);
            byte[] payload = buffer.Span.ToArray();
            bool duplicate = tag switch
            {
                FeatureTag => features is not null,
                ImportTag => imports is not null,
                _ => attributes is not null,
            };
            if (duplicate)
            {
                throw new InvalidDataException($"Malformed .heb extension area: section '{tag}' appears twice.");
            }

            switch (tag)
            {
                case FeatureTag:
                    features = payload;
                    break;
                case ImportTag:
                    imports = payload;
                    break;
                default:
                    attributes = payload;
                    break;
            }
        }

        ImmutableArray<string> requiredFeatures = features is null ? [] : DecodeFeatures(features, opts, state);
        foreach (string feature in requiredFeatures)
        {
            if (!opts.SupportedFeatures.Contains(feature))
            {
                throw BytecodeCompatibilityException.ForFeature(formatVersion, feature);
            }
        }

        if (unknownRequired is not null)
        {
            throw BytecodeCompatibilityException.ForSection(formatVersion, unknownRequired);
        }

        return new ExtensionArea(
            requiredFeatures,
            imports is null ? [] : DecodeImports(imports, opts, state),
            attributes);
    }

    private static void SkipSection(Stream input, ulong length, Action maybeReportProgress, CancellationToken cancellationToken)
    {
        const string truncated = "Truncated .heb extension area.";
        if (length > long.MaxValue
            || (TryGetKnownRemainingBytes(input, out long remaining) && (long)length > remaining))
        {
            throw new InvalidDataException(truncated);
        }

        byte[] chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long left = (long)length;
            while (left > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int take = (int)Math.Min(left, chunk.Length);
                ReadExactlyOrThrowInvalidData(input, chunk.AsSpan(0, take), truncated);
                left -= take;
                maybeReportProgress();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static ImmutableArray<string> DecodeFeatures(ReadOnlySpan<byte> payload, BytecodeReadOptions opts, BytecodeReadState state)
    {
        const string truncated = "Truncated .heb FEAT section.";
        int pos = 0;
        int count = ValidateSpanHardCount(
            ReadSpanVarUInt32(payload, ref pos, truncated), MaxRequiredFeatureCount, payload.Length - pos, 1, "RequiredFeatures");
        var features = ImmutableArray.CreateBuilder<string>(count);
        for (int i = 0; i < count; i++)
        {
            features.Add(ReadSpanVarUtf8String(payload, ref pos, opts, state, truncated));
        }

        EnsureSectionConsumed(pos, payload.Length, FeatureTag);
        return features.MoveToImmutable();
    }

    private static ImmutableArray<ExtensionImport> DecodeImports(ReadOnlySpan<byte> payload, BytecodeReadOptions opts, BytecodeReadState state)
    {
        const string truncated = "Truncated .heb EXTI section.";
        int pos = 0;
        int count = ValidateSpanCount(
            ReadSpanVarUInt32(payload, ref pos, truncated),
            opts.MaxFunctionCount,
            ResourceLimitPolicy.HardMaxFunctionCount,
            ResourceLimitKind.BytecodeFunctionCount,
            "extension imports",
            payload.Length - pos,
            4,
            "ExtensionImportCount",
            state);
        var imports = ImmutableArray.CreateBuilder<ExtensionImport>(count);
        for (int i = 0; i < count; i++)
        {
            string name = ReadSpanVarUtf8String(payload, ref pos, opts, state, truncated);
            ExtensionValueKind returnKind = ReadExtensionKind(payload, ref pos, truncated);
            byte flags = ReadSpanByte(payload, ref pos, truncated);
            if ((flags & ~(ImportIsVariadic | ImportIsUsed | ImportIsForm)) != 0)
            {
                throw new InvalidDataException($"Malformed .heb EXTI section: unknown flags 0x{flags:X2} on '{name}'.");
            }

            int parameterCount = ValidateSpanCount(
                ReadSpanVarUInt32(payload, ref pos, truncated),
                opts.MaxParametersPerFunction,
                ResourceLimitPolicy.HardMaxFunctionCount,
                ResourceLimitKind.BytecodeParametersPerFunction,
                "parameters",
                payload.Length - pos,
                3,
                "ExtensionParameterCount",
                state);
            var parameters = ImmutableArray.CreateBuilder<ExtensionParameter>(parameterCount);
            for (int p = 0; p < parameterCount; p++)
            {
                ExtensionValueKind kind = ReadExtensionKind(payload, ref pos, truncated);
                byte optional = ReadSpanByte(payload, ref pos, truncated);
                if (optional > 1)
                {
                    throw new InvalidDataException($"Malformed .heb EXTI section: invalid parameter flag on '{name}'.");
                }

                string parameterName = ReadSpanVarUtf8String(payload, ref pos, opts, state, truncated);
                parameters.Add(new ExtensionParameter(kind, optional != 0, parameterName.Length == 0 ? null : parameterName));
            }

            var signature = new ExtensionSignature(name, returnKind, parameters.MoveToImmutable(), (flags & ImportIsVariadic) != 0);
            imports.Add(new ExtensionImport(signature, (flags & ImportIsUsed) != 0, (flags & ImportIsForm) != 0));
        }

        EnsureSectionConsumed(pos, payload.Length, ImportTag);
        return imports.MoveToImmutable();
    }

    private static ExtensionValueKind ReadExtensionKind(ReadOnlySpan<byte> payload, ref int pos, string truncated)
    {
        byte kind = ReadSpanByte(payload, ref pos, truncated);
        return kind <= (byte)ExtensionValueKind.StrRef
            ? (ExtensionValueKind)kind
            : throw new InvalidDataException($"Malformed .heb EXTI section: unknown value kind {kind}. The file is damaged or needs a newer Hypera.");
    }

    private static ImmutableArray<FunctionDescriptor> ApplyFunctionAttributes(
        ImmutableArray<FunctionDescriptor> functions,
        byte[]? section)
    {
        if (section is null)
        {
            return functions;
        }

        const string truncated = "Truncated .heb FNAT section.";
        ReadOnlySpan<byte> payload = section;
        int pos = 0;
        int count = ValidateSpanHardCount(
            ReadSpanVarUInt32(payload, ref pos, truncated), functions.Length, payload.Length - pos, 2, "FunctionAttributes");
        ImmutableArray<FunctionDescriptor>.Builder result = functions.ToBuilder();
        for (int i = 0; i < count; i++)
        {
            uint index = ReadSpanVarUInt32(payload, ref pos, truncated);
            var attributes = (FunctionAttributes)ReadSpanByte(payload, ref pos, truncated);
            if (index >= (uint)functions.Length || (attributes & ~KnownFunctionAttributes) != 0)
            {
                throw new InvalidDataException($"Malformed .heb FNAT section: invalid entry for function {index}.");
            }

            result[(int)index] = result[(int)index] with { Attributes = attributes };
        }

        EnsureSectionConsumed(pos, payload.Length, AttributeTag);
        return result.MoveToImmutable();
    }

    private static void EnsureSectionConsumed(int consumed, int length, string tag)
    {
        if (consumed != length)
        {
            throw new InvalidDataException(
                $"Trailing garbage in .heb {tag} section: consumed {consumed} of {length} bytes.");
        }
    }

    private static bool TrySkipExtensionArea(ReadOnlySpan<byte> data, ref int pos)
    {
        if (data.Length - pos < sizeof(uint))
        {
            return false;
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
        pos += sizeof(uint);
        if (count > MaxExtensionSectionCount)
        {
            return false;
        }

        for (uint i = 0; i < count; i++)
        {
            if (data.Length - pos < ExtensionSectionHeaderBytes)
            {
                return false;
            }

            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(data[(pos + 8)..]);
            pos += ExtensionSectionHeaderBytes;
            if (length > (ulong)(data.Length - pos))
            {
                return false;
            }

            pos += (int)length;
        }

        return true;
    }
}
