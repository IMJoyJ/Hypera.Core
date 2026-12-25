using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Hypera.Localization;
using Hypera.VirtualFs;
using ZstdSharp;

namespace Hypera.Persistence;

/// <summary>
/// Unified <c>.hss</c> binary save state codec:
/// <list type="number">
/// <item>4-byte ASCII magic <c>"HSS1"</c> + <c>uint16</c> format version + <c>uint16</c> flags.</item>
/// <item>Uncompressed length-prefixed UTF-8 JSON <see cref="SaveStateMetadata"/> section for microsecond <see cref="PeekMetadata(Stream, SaveStateReadOptions?)"/>.</item>
/// <item>Uncompressed payload byte length + CRC-32 checksum + Zstd-compressed binary section stream.</item>
/// </list>
/// </summary>
public static partial class SaveStateCodec
{
    public const ushort CurrentFormatVersion = SaveStateMetadata.CurrentFormatVersion;
    public const int HeaderFixedPrefixBytes = 12; // Magic(4) + Version(2) + Flags(2) + MetaLen(4)
    private const ushort FlagZstdCompressed = 1 << 0;

    private static ReadOnlySpan<byte> MagicBytes => "HSS1"u8;

    public static byte[] Serialize(EngineSaveState state, int compressionLevel = 3)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var ms = new MemoryStream(64 * 1024);
        Serialize(state, ms, compressionLevel);
        return ms.ToArray();
    }

    public static void Serialize(EngineSaveState state, Stream output, int compressionLevel = 3) =>
        Serialize(state, output, compressionLevel, SaveStateReadOptions.Default.MaxUncompressedPayloadBytes);

    internal static void Serialize(EngineSaveState state, Stream output, int compressionLevel, long maxPayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(output);

        EngineSaveStatePayload payload = state.RequirePayload();

        // 1. Serialize binary payload sections into uncompressed buffer to compute exact byte size and CRC-32.
        using var writer = new PayloadWriter();
        WriteVariablesSection(writer, payload.Variables);
        WriteCharactersSection(writer, payload.Characters);
        WriteCallStackSection(writer, payload.CallStack, payload.EventStack);
        WriteSystemFlowSection(writer, payload.SystemFlow);
        WriteConsoleSection(writer, payload.Console);
        WriteGraphicsSection(writer, payload.Graphics);
        WriteSpritesSection(writer, payload.Sprites);
        WriteEngineRuntimeSection(writer, payload.Engine);
        SectionArea.Write(
            writer,
            (ObjectOwnersTag, true, payload.ObjectOwners.Length == 0 ? null : WriteObjectOwners(payload.ObjectOwners)),
            (TasksTag, false, payload.Tasks.Length == 0 ? null : WriteTasks(payload.Tasks)),
            (StreamTag, false, payload.Console.StreamLineId == 0 ? null : WriteStream(payload.Console)));

        // Nothing is written that could not be read back.
        if (writer.Length > maxPayloadBytes)
        {
            throw new InvalidOperationException(EngineText.Of("diag.savestate.too_large", writer.Length >> 20, maxPayloadBytes >> 20));
        }

        ReadOnlySpan<byte> rawPayload = writer.Written;
        uint payloadCrc = PayloadCrc32.Compute(rawPayload);

        // 2. Embed exact UncompressedPayloadBytes in the plain UTF-8 JSON header metadata.
        SaveStateMetadata headerMeta = state.Metadata with
        {
            FormatVersion = CurrentFormatVersion,
            UncompressedPayloadBytes = rawPayload.Length,
        };
        byte[] metadataJson = SerializeMetadataJson(headerMeta);

        // 3. Compress payload using ZstdSharp.Port.
        int clampedLevel = Math.Clamp(compressionLevel, 1, 22);
        byte[] compressedPayload = CompressZstd(rawPayload, clampedLevel);

        // 4. Emit header + plain metadata + payload envelope + compressed payload.
        Span<byte> prefix = stackalloc byte[HeaderFixedPrefixBytes];
        MagicBytes.CopyTo(prefix[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[4..6], CurrentFormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[6..8], FlagZstdCompressed);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[8..12], metadataJson.Length);
        output.Write(prefix);
        output.Write(metadataJson);

        Span<byte> payloadEnvelope = stackalloc byte[20]; // UncompressedLen(8) + Crc32(4) + CompressedLen(8)
        BinaryPrimitives.WriteInt64LittleEndian(payloadEnvelope[0..8], rawPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payloadEnvelope[8..12], payloadCrc);
        BinaryPrimitives.WriteInt64LittleEndian(payloadEnvelope[12..20], compressedPayload.Length);
        output.Write(payloadEnvelope);
        output.Write(compressedPayload);
    }

    public static SaveStateMetadata PeekMetadata(ReadOnlySpan<byte> data, SaveStateReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return PeekMetadata(ms, options);
    }

    public static SaveStateMetadata PeekMetadata(Stream input, SaveStateReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        SaveStateReadOptions opts = options ?? SaveStateReadOptions.Default;
        (SaveStateMetadata metadata, _, _) = ReadHeaderAndMetadata(input, opts);
        return metadata;
    }

    public static bool TryPeekMetadata(
        ReadOnlySpan<byte> data,
        out SaveStateMetadata? metadata,
        out SaveStateRestoreFailureReason failureReason,
        out string? errorMessage,
        SaveStateReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return TryPeekMetadata(ms, out metadata, out failureReason, out errorMessage, options);
    }

    public static bool TryPeekMetadata(
        Stream input,
        out SaveStateMetadata? metadata,
        out SaveStateRestoreFailureReason failureReason,
        out string? errorMessage,
        SaveStateReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        SaveStateReadOptions opts = options ?? SaveStateReadOptions.Default;
        try
        {
            (SaveStateMetadata parsed, _, _) = ReadHeaderAndMetadata(input, opts);
            metadata = parsed;
            failureReason = SaveStateRestoreFailureReason.None;
            errorMessage = null;
            return true;
        }
        catch (SaveStateFormatException ex)
        {
            metadata = null;
            failureReason = ex.FailureReason;
            errorMessage = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            metadata = null;
            failureReason = SaveStateRestoreFailureReason.InvalidFormat;
            errorMessage = ex.Message;
            return false;
        }
    }

    public static EngineSaveState Deserialize(ReadOnlySpan<byte> data, SaveStateReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return Deserialize(ms, options);
    }

    public static EngineSaveState Deserialize(Stream input, SaveStateReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        SaveStateReadOptions opts = options ?? SaveStateReadOptions.Default;

        (SaveStateMetadata metadata, _, ushort flags) = ReadHeaderAndMetadata(input, opts);
        Span<byte> envelope = stackalloc byte[20];
        ReadExactlyOrThrow(input, envelope, SaveStateRestoreFailureReason.CorruptPayload, "Truncated .hss payload envelope.");

        long declaredUncompressedLen = BinaryPrimitives.ReadInt64LittleEndian(envelope[0..8]);
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(envelope[8..12]);
        long compressedLen = BinaryPrimitives.ReadInt64LittleEndian(envelope[12..20]);

        if (declaredUncompressedLen < 0 || declaredUncompressedLen > opts.MaxUncompressedPayloadBytes || declaredUncompressedLen > int.MaxValue)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"Declared uncompressed .hss payload size ({declaredUncompressedLen}) exceeds allowed bound ({opts.MaxUncompressedPayloadBytes}).");
        }

        if (compressedLen < 0 || compressedLen > opts.MaxUncompressedPayloadBytes + 1024 * 1024 || compressedLen > int.MaxValue)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"Declared compressed .hss payload size ({compressedLen}) is out of valid bounds.");
        }

        byte[] storedBytes = StreamReads.Bytes(input, (int)compressedLen)
            ?? throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, "Truncated .hss compressed payload.");

        bool isZstd = (flags & FlagZstdCompressed) != 0;
        byte[] rawPayload = isZstd
            ? DecompressZstdBounded(storedBytes, (int)declaredUncompressedLen)
            : storedBytes;

        if (rawPayload.Length != declaredUncompressedLen)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"Decompressed .hss payload size ({rawPayload.Length}) does not match declared length ({declaredUncompressedLen}).");
        }

        uint actualCrc = PayloadCrc32.Compute(rawPayload);
        if (actualCrc != expectedCrc)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"CRC-32 mismatch in .hss payload (expected 0x{expectedCrc:X8}, actual 0x{actualCrc:X8}).");
        }

        SaveStateMetadata finalMeta = metadata with { UncompressedPayloadBytes = rawPayload.Length };
        var reader = new PayloadReader(rawPayload);

        VariableStoreSaveStateSnapshot variables = ReadVariablesSection(reader, opts);
        CharacterStoreSaveStateSnapshot characters = ReadCharactersSection(reader, opts);
        (CallFrameSaveState[] callStack, EventDispatchCursorSaveState[] eventStack) = ReadCallStackSection(reader, opts);
        SystemFlowSaveStateSnapshot systemFlow = ReadSystemFlowSection(reader, opts);
        Rendering.VirtualConsoleBuffer.ConsoleBufferUndoSnapshot console = ReadConsoleSection(reader, opts);
        GraphicsSaveStateSnapshot graphics = ReadGraphicsSection(reader, opts);
        SpriteSaveStateSnapshot sprites = ReadSpritesSection(reader, opts);
        EngineRuntimeSaveStateSnapshot engineRuntime = ReadEngineRuntimeSection(reader, opts);
        ObjectOwnerSaveState[] objectOwners = [];
        Plugins.PluginTaskSaveState[] tasks = [];
        using var areaStream = new MemoryStream(rawPayload, writable: false) { Position = reader.Position };
        using var areaReader = new BinaryReader(areaStream, Encoding.UTF8, leaveOpen: true);
        string? unknown = SectionArea.Skip(areaReader, (tag, version, length) =>
        {
            if (tag is not (ObjectOwnersTag or TasksTag or StreamTag) || version != 1)
            {
                return false;
            }

            reader.Position = (int)areaStream.Position;
            switch (tag)
            {
                case TasksTag:
                    tasks = ReadTasks(reader, opts);
                    break;

                case StreamTag:
                    console = ReadStream(reader, console, opts);
                    break;

                default:
                    objectOwners = ReadObjectOwners(reader, opts);
                    break;
            }

            areaStream.Position = reader.Position;
            return true;
        });
        if (unknown is not null)
        {
            throw NewerVersion();
        }

        var payload = new EngineSaveStatePayload
        {
            Variables = variables,
            Characters = characters,
            CallStack = callStack,
            EventStack = eventStack,
            SystemFlow = systemFlow,
            Console = console,
            Graphics = graphics,
            Sprites = sprites,
            ObjectOwners = objectOwners,
            Tasks = tasks,
            Engine = engineRuntime,
        };

        return new EngineSaveState(finalMeta, payload);
    }

    private static (SaveStateMetadata Metadata, ushort FormatVersion, ushort Flags) ReadHeaderAndMetadata(
        Stream input,
        SaveStateReadOptions opts)
    {
        Span<byte> prefix = stackalloc byte[HeaderFixedPrefixBytes];
        ReadExactlyOrThrow(input, prefix, SaveStateRestoreFailureReason.InvalidFormat, "Truncated .hss header.");

        if (!prefix[0..4].SequenceEqual(MagicBytes))
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.InvalidFormat,
                "Invalid .hss header magic (expected 'HSS1').");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(prefix[4..6]);
        if (version != CurrentFormatVersion)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.UnsupportedFormatVersion,
                version < CurrentFormatVersion
                    ? HyperaLocalizer.Default.Format(
                        "diag.savestate_older_version",
                        cultureCode: EngineText.Language,
                        "This save state (.hss format {0}) was made by an older Hypera and cannot be loaded (this version reads format {1}).",
                        version.ToString(CultureInfo.InvariantCulture),
                        CurrentFormatVersion.ToString(CultureInfo.InvariantCulture))
                    : NewerVersion().Message);
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(prefix[6..8]);
        int metaLen = BinaryPrimitives.ReadInt32LittleEndian(prefix[8..12]);
        if (metaLen <= 0 || metaLen > opts.MaxMetadataBytes)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.InvalidFormat,
                $"Invalid .hss metadata length {metaLen} (max {opts.MaxMetadataBytes}).");
        }

        byte[] metaBytes = new byte[metaLen];
        ReadExactlyOrThrow(input, metaBytes, SaveStateRestoreFailureReason.InvalidFormat, "Truncated .hss metadata JSON section.");

        try
        {
            return (DeserializeMetadataJson(metaBytes, version), version, flags);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Reading a string that is not valid UTF-8 throws InvalidOperationException.
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.InvalidFormat,
                "Corrupt .hss metadata JSON section.",
                ex);
        }
    }

    private static SaveStateFormatException NewerVersion() => new(
        SaveStateRestoreFailureReason.UnsupportedFormatVersion,
        HyperaLocalizer.Default.Format(
            "diag.savestate_newer_version",
            cultureCode: EngineText.Language,
            "This save state was made by a newer Hypera and cannot be loaded."));

    private static byte[] SerializeMetadataJson(SaveStateMetadata meta)
    {
        using var ms = new MemoryStream(512);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("gameKey", meta.GameKey);
            w.WriteString("gameTitle", meta.GameTitle);
            w.WriteNumber("gameCode", meta.GameCode);
            w.WriteString("moduleFingerprint", meta.ModuleFingerprint);
            w.WriteNumber("formatVersion", meta.FormatVersion);
            w.WriteString("savedAtUtc", meta.SavedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("summary", meta.Summary);
            w.WriteString("functionName", meta.FunctionName);
            w.WriteNumber("lineNumber", meta.LineNumber);
            w.WriteNumber("dayValue", meta.DayValue);
            w.WriteNumber("uncompressedPayloadBytes", meta.UncompressedPayloadBytes);
            w.WriteStartArray("plugins");
            foreach (PluginStamp plugin in meta.Plugins)
            {
                w.WriteStartObject();
                w.WriteString("id", plugin.Id);
                w.WriteString("version", plugin.Version);
                w.WriteString("fingerprint", plugin.Fingerprint);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static SaveStateMetadata DeserializeMetadataJson(byte[] jsonBytes, ushort headerVersion)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonBytes);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new SaveStateFormatException(SaveStateRestoreFailureReason.InvalidFormat, ".hss metadata JSON root must be an object.");
        }

        string gameKey = ReadJsonString(root, "gameKey");
        string gameTitle = ReadJsonString(root, "gameTitle");
        long gameCode = ReadJsonInt64(root, "gameCode");
        string fingerprint = ReadJsonString(root, "moduleFingerprint");
        ushort formatVersion = root.TryGetProperty("formatVersion", out JsonElement fv) && fv.TryGetUInt16(out ushort parsedVer)
            ? parsedVer
            : headerVersion;
        DateTimeOffset savedAtUtc = root.TryGetProperty("savedAtUtc", out JsonElement dtEl) &&
                                    dtEl.ValueKind == JsonValueKind.String &&
                                    DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto)
            ? dto
            : DateTimeOffset.UnixEpoch;
        string summary = ReadJsonString(root, "summary");
        string functionName = ReadJsonString(root, "functionName");
        int lineNumber = (int)ReadJsonInt64(root, "lineNumber");
        long dayValue = ReadJsonInt64(root, "dayValue");
        long uncompressedBytes = ReadJsonInt64(root, "uncompressedPayloadBytes");
        PluginStamp[] plugins = root.TryGetProperty("plugins", out JsonElement list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(static p => p.ValueKind == JsonValueKind.Object
                ? new PluginStamp(ReadJsonString(p, "id"), ReadJsonString(p, "version"), ReadJsonString(p, "fingerprint"))
                : new PluginStamp(string.Empty, string.Empty, string.Empty))]
            : [];

        return new SaveStateMetadata
        {
            GameKey = gameKey,
            GameTitle = gameTitle,
            GameCode = gameCode,
            ModuleFingerprint = fingerprint,
            FormatVersion = formatVersion,
            SavedAtUtc = savedAtUtc,
            Summary = summary,
            FunctionName = functionName,
            LineNumber = lineNumber,
            DayValue = dayValue,
            UncompressedPayloadBytes = uncompressedBytes,
            Plugins = plugins,
        };
    }

    private static string ReadJsonString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;

    private static long ReadJsonInt64(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement el) && el.TryGetInt64(out long val)
            ? val
            : 0L;

    private static byte[] CompressZstd(ReadOnlySpan<byte> raw, int level)
    {
        using var compressor = new Compressor(level);
        int bound = Compressor.GetCompressBound(raw.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(bound);
        try
        {
            int written = compressor.Wrap(raw, rented.AsSpan(0, bound));
            return rented.AsSpan(0, written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] DecompressZstdBounded(byte[] compressed, int expectedUncompressedLen)
    {
        try
        {
            using var ms = new MemoryStream(compressed, writable: false);
            using var zstd = new DecompressionStream(ms, bufferSize: 0, checkEndOfStream: true, leaveOpen: true);
            byte[] result = StreamReads.Bytes(zstd, expectedUncompressedLen)
                ?? throw new SaveStateFormatException(
                    SaveStateRestoreFailureReason.CorruptPayload,
                    $"Unexpected end of Zstd stream in .hss payload (declared {expectedUncompressedLen} bytes).");
            Span<byte> probe = stackalloc byte[1];
            if (zstd.Read(probe) != 0)
            {
                throw new SaveStateFormatException(
                    SaveStateRestoreFailureReason.CorruptPayload,
                    $"Zstd stream produced more bytes than declared uncompressed length ({expectedUncompressedLen}).");
            }

            return result;
        }
        catch (ZstdException ex)
        {
            throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, "Corrupt Zstd stream in .hss payload.", ex);
        }
    }

    private static void ReadExactlyOrThrow(Stream stream, Span<byte> buffer, SaveStateRestoreFailureReason reason, string message)
    {
        try
        {
            stream.ReadExactly(buffer);
        }
        catch (EndOfStreamException ex)
        {
            throw new SaveStateFormatException(reason, message, ex);
        }
    }

    // -------------------------------------------------------------------------
    // Shared Binary Primitives for Partial Codec Sections
    // -------------------------------------------------------------------------

    private static void WriteTag(PayloadWriter w, ReadOnlySpan<byte> fourCc)
    {
        w.Write(fourCc);
    }

    private static void ExpectTag(PayloadReader r, ReadOnlySpan<byte> expected, string sectionName)
    {
        Span<byte> actual = stackalloc byte[4];
        int read = r.Read(actual);
        if (read != 4 || !actual.SequenceEqual(expected))
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"Missing or invalid .hss section tag for '{sectionName}'.");
        }
    }

    private static void WriteString(PayloadWriter w, string value)
    {
        w.WriteUtf8(value ?? string.Empty);
    }

    private static string ReadString(PayloadReader r, SaveStateReadOptions opts)
    {
        int len = ReadBoundedCount(r, opts.MaxUncompressedPayloadBytes > int.MaxValue ? int.MaxValue : (int)opts.MaxUncompressedPayloadBytes, "string byte length");
        if (len == 0)
        {
            return string.Empty;
        }

        return r.ReadUtf8(len);
    }

    private static void WriteNullableString(PayloadWriter w, string? value)
    {
        if (value is null)
        {
            w.Write((byte)0);
            return;
        }

        w.Write((byte)1);
        WriteString(w, value);
    }

    private static string? ReadNullableString(PayloadReader r, SaveStateReadOptions opts)
    {
        byte present = r.ReadByte();
        return present == 0 ? null : ReadString(r, opts);
    }

    private static void WriteBytes(PayloadWriter w, byte[] bytes)
    {
        w.Write(bytes.Length);
        if (bytes.Length > 0)
        {
            w.Write(bytes);
        }
    }

    private static byte[] ReadBytes(PayloadReader r, SaveStateReadOptions opts, string fieldName)
    {
        int len = ReadBoundedCount(r, opts.MaxUncompressedPayloadBytes > int.MaxValue ? int.MaxValue : (int)opts.MaxUncompressedPayloadBytes, fieldName);
        if (len == 0)
        {
            return [];
        }

        byte[] bytes = r.ReadBytes(len);
        if (bytes.Length != len)
        {
            throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, $"Truncated byte array for '{fieldName}'.");
        }

        return bytes;
    }

    /// <summary>A count of things that the payload still has to hold, each in at least one byte.</summary>
    private static int ReadBoundedCount(PayloadReader r, int maxAllowed, string fieldName)
    {
        int count = ReadBoundedSize(r, maxAllowed, fieldName);
        if (count > r.Remaining)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"Count {count} for '{fieldName}' exceeds what is left of the payload.");
        }

        return count;
    }

    private static int ReadBoundedSize(PayloadReader r, int maxAllowed, string fieldName)
    {
        int count = r.ReadInt32();
        if (count < 0 || count > maxAllowed)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"Out-of-range count {count} for '{fieldName}' (max {maxAllowed}).");
        }

        return count;
    }
}

internal sealed class SaveStateFormatException : IOException
{
    public SaveStateFormatException(SaveStateRestoreFailureReason reason, string message, Exception? inner = null)
        : base(message, inner)
    {
        FailureReason = reason;
    }

    public SaveStateRestoreFailureReason FailureReason { get; }
}
