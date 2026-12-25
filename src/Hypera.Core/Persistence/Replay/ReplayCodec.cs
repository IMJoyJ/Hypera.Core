using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Localization;
using ZstdSharp;

namespace Hypera.Persistence.Replay;

/// <summary>
/// Unified <c>.hrep</c> deterministic replay tape binary codec (NativeAOT zero-reflection):
/// <list type="number">
/// <item>12-byte little-endian prefix: <c>"HREP"</c> (4) + <c>FormatVersion</c> (2) + <c>Flags</c> (2) + <c>HeaderJsonLength</c> (4).</item>
/// <item>Plain UTF-8 JSON <see cref="ReplayHeader"/> for microsecond <see cref="PeekHeader(Stream, ReplayReadOptions?)"/>.</item>
/// <item>20-byte events envelope (<c>UncompressedLen</c> + <c>Crc32</c> + <c>CompressedLen</c>) + Zstd-compressed binary event stream.</item>
/// <item>Snapshots section containing CRC-guarded initial <c>.hss</c> (optional) and embedded <c>.hss</c> keyframes without wasteful double-compression.</item>
/// </list>
/// </summary>
public static class ReplayCodec
{
    public const ushort CurrentFormatVersion = ReplayHeader.CurrentFormatVersion;
    public const int HeaderFixedPrefixBytes = 12;

    private static ReadOnlySpan<byte> MagicBytes => "HREP"u8;

    public static byte[] Serialize(ReplayTape tape, int compressionLevel = 3)
    {
        ArgumentNullException.ThrowIfNull(tape);
        using var ms = new MemoryStream(32 * 1024);
        Serialize(tape, ms, compressionLevel);
        return ms.ToArray();
    }

    public static void Serialize(ReplayTape tape, Stream output, int compressionLevel = 3)
    {
        ArgumentNullException.ThrowIfNull(tape);
        ArgumentNullException.ThrowIfNull(output);

        int inputCount = 0;
        for (int i = 0; i < tape.Events.Count; i++)
        {
            if (tape.Events[i].Kind == ReplayEventKind.InputResponse)
            {
                inputCount++;
            }
        }

        // 1. Serialize binary event stream.
        byte[] rawEvents;
        using (var eventsMs = new MemoryStream(Math.Max(1024, tape.Events.Count * 24)))
        {
            using (var writer = new BinaryWriter(eventsMs, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(tape.Events.Count);
                for (int i = 0; i < tape.Events.Count; i++)
                {
                    WriteEvent(writer, tape.Events[i]);
                }

                writer.Flush();
            }

            rawEvents = eventsMs.ToArray();
        }

        uint eventsCrc = Crc32Helper.Compute(rawEvents);
        int clampedLevel = Math.Clamp(compressionLevel, 1, 22);
        byte[] compressedEvents = CompressZstd(rawEvents, clampedLevel);

        // 2. Build canonical header & flags.
        ReplayFormatFlags flags = ReplayFormatFlags.ZstdCompressedEvents;
        if (tape.Keyframes.Count > 0)
        {
            flags |= ReplayFormatFlags.HasKeyframes;
        }

        if (tape.InitialSnapshotBytes.Length > 0)
        {
            flags |= ReplayFormatFlags.HasInitialSnapshot;
        }

        if (tape.Header.IsMinimalRepro)
        {
            flags |= ReplayFormatFlags.IsMinimalRepro;
        }

        if (tape.Header.IncludesNewRandomDraws)
        {
            flags |= ReplayFormatFlags.IncludesNewRandomDraws;
        }

        ReplayHeader normalizedHeader = tape.Header with
        {
            FormatVersion = CurrentFormatVersion,
            StartsFromSnapshot = tape.InitialSnapshotBytes.Length > 0,
            EventCount = tape.Events.Count,
            InputEventCount = inputCount,
            KeyframeCount = tape.Keyframes.Count,
        };
        byte[] headerJson = JsonSerializer.SerializeToUtf8Bytes(normalizedHeader, ReplayJsonContext.Default.ReplayHeader);

        // 3. Emit prefix + plain JSON header.
        Span<byte> prefix = stackalloc byte[HeaderFixedPrefixBytes];
        MagicBytes.CopyTo(prefix[0..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[4..6], CurrentFormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[6..8], (ushort)flags);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[8..12], headerJson.Length);
        output.Write(prefix);
        output.Write(headerJson);

        // 4. Emit events envelope + Zstd payload.
        Span<byte> eventsEnvelope = stackalloc byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(eventsEnvelope[0..8], rawEvents.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(eventsEnvelope[8..12], eventsCrc);
        BinaryPrimitives.WriteInt64LittleEndian(eventsEnvelope[12..20], compressedEvents.Length);
        output.Write(eventsEnvelope);
        output.Write(compressedEvents);

        // 5. Emit snapshots section (already-Zstd .hss blobs with independent CRC-32 protection).
        using var snapWriter = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        byte[] initial = tape.InitialSnapshotBytes;
        snapWriter.Write(initial.Length);
        snapWriter.Write(initial.Length > 0 ? Crc32Helper.Compute(initial) : 0u);
        if (initial.Length > 0)
        {
            snapWriter.Write(initial);
        }

        snapWriter.Write(tape.Keyframes.Count);
        for (int i = 0; i < tape.Keyframes.Count; i++)
        {
            ReplayKeyframe kf = tape.Keyframes[i];
            byte[] hss = kf.HssBytes ?? [];
            snapWriter.Write(kf.InputIndex);
            snapWriter.Write(kf.EventCursor);
            snapWriter.Write(kf.InputGeneration);
            snapWriter.Write(kf.StateDigest);
            WriteUtf8String(snapWriter, kf.Label ?? string.Empty);
            snapWriter.Write(hss.Length);
            snapWriter.Write(hss.Length > 0 ? Crc32Helper.Compute(hss) : 0u);
            if (hss.Length > 0)
            {
                snapWriter.Write(hss);
            }
        }

        SectionArea.WriteEmpty(snapWriter);
        snapWriter.Flush();
    }

    public static ReplayHeader PeekHeader(ReadOnlySpan<byte> data, ReplayReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return PeekHeader(ms, options);
    }

    public static ReplayHeader PeekHeader(Stream input, ReplayReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ReplayReadOptions opts = options ?? ReplayReadOptions.Default;
        (ReplayHeader header, _, _) = ReadHeader(input, opts);
        return header;
    }

    public static bool TryPeekHeader(
        ReadOnlySpan<byte> data,
        out ReplayHeader? header,
        out ReplayFailureReason failureReason,
        out string? errorMessage,
        ReplayReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return TryPeekHeader(ms, out header, out failureReason, out errorMessage, options);
    }

    public static bool TryPeekHeader(
        Stream input,
        out ReplayHeader? header,
        out ReplayFailureReason failureReason,
        out string? errorMessage,
        ReplayReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        try
        {
            header = PeekHeader(input, options);
            failureReason = ReplayFailureReason.None;
            errorMessage = null;
            return true;
        }
        catch (ReplayFormatException ex)
        {
            header = null;
            failureReason = ex.FailureReason;
            errorMessage = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            header = null;
            failureReason = ReplayFailureReason.CorruptHeader;
            errorMessage = ex.Message;
            return false;
        }
    }

    public static ReplayTape Deserialize(ReadOnlySpan<byte> data, ReplayReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return Deserialize(ms, options);
    }

    public static ReplayTape Deserialize(Stream input, ReplayReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        try
        {
            return ReadTape(input, options ?? ReplayReadOptions.Default);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, ex.Message, ex);
        }
    }

    private static ReplayTape ReadTape(Stream input, ReplayReadOptions opts)
    {
        (ReplayHeader header, ReplayFormatFlags flags, ushort version) = ReadHeader(input, opts);

        // 1. Read events envelope.
        Span<byte> envelope = stackalloc byte[20];
        ReadExactlyOrThrow(input, envelope, ReplayFailureReason.CorruptPayload, "Unexpected EOF reading replay events envelope.");
        long uncompressedLen = BinaryPrimitives.ReadInt64LittleEndian(envelope[0..8]);
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(envelope[8..12]);
        long compressedLen = BinaryPrimitives.ReadInt64LittleEndian(envelope[12..20]);

        if (uncompressedLen < 4 || uncompressedLen > opts.MaxUncompressedEventsBytes)
        {
            throw new ReplayFormatException(
                uncompressedLen > opts.MaxUncompressedEventsBytes ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                $"Invalid uncompressed events length: {uncompressedLen}.");
        }

        if (compressedLen <= 0 || compressedLen > opts.MaxCompressedEventsBytes)
        {
            throw new ReplayFormatException(
                compressedLen > opts.MaxCompressedEventsBytes ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                $"Invalid compressed events length: {compressedLen}.");
        }

        byte[] compressedEvents = StreamReads.Bytes(input, (int)compressedLen)
            ?? throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, "Unexpected EOF reading compressed replay events.");

        byte[] rawEvents = (flags & ReplayFormatFlags.ZstdCompressedEvents) != 0
            ? DecompressZstdBounded(compressedEvents, (int)uncompressedLen)
            : compressedEvents;

        if (rawEvents.Length != uncompressedLen)
        {
            throw new ReplayFormatException(
                ReplayFailureReason.CorruptPayload,
                $"Decompressed events length mismatch: expected {uncompressedLen}, got {rawEvents.Length}.");
        }

        uint actualCrc = Crc32Helper.Compute(rawEvents);
        if (actualCrc != expectedCrc)
        {
            throw new ReplayFormatException(
                ReplayFailureReason.ChecksumMismatch,
                $"Replay events CRC-32 mismatch: expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}.");
        }

        // 2. Decode binary event list.
        List<ReplayEvent> events;
        using (var eventsMs = new MemoryStream(rawEvents, writable: false))
        using (var reader = new BinaryReader(eventsMs, Encoding.UTF8, leaveOpen: true))
        {
            int eventCount = reader.ReadInt32();
            if (eventCount < 0 || eventCount > opts.MaxEventCount)
            {
                throw new ReplayFormatException(
                    eventCount > opts.MaxEventCount ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                    $"Invalid replay event count: {eventCount}.");
            }

            events = new List<ReplayEvent>(Math.Min(eventCount, 65536));
            for (int i = 0; i < eventCount; i++)
            {
                events.Add(ReadEvent(reader));
            }
        }

        // 3. Decode snapshots section.
        using var snapReader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        long totalSnapshotBytes = 0;

        int initialLen = ReadInt32OrThrow(snapReader, "initial snapshot length");
        uint initialCrc = ReadUInt32OrThrow(snapReader, "initial snapshot CRC");
        byte[] initialSnapshot = [];
        if (initialLen < 0 || initialLen > opts.MaxSingleSnapshotBytes)
        {
            throw new ReplayFormatException(
                initialLen > opts.MaxSingleSnapshotBytes ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                $"Invalid initial snapshot length: {initialLen}.");
        }

        if (initialLen > 0)
        {
            totalSnapshotBytes += initialLen;
            if (totalSnapshotBytes > opts.MaxTotalSnapshotBytes)
            {
                throw new ReplayFormatException(ReplayFailureReason.LimitExceeded, "Total replay snapshot size exceeds limit.");
            }

            initialSnapshot = StreamReads.Bytes(input, initialLen)
                ?? throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, "Unexpected EOF reading initial snapshot.");
            uint actualInitCrc = Crc32Helper.Compute(initialSnapshot);
            if (actualInitCrc != initialCrc)
            {
                throw new ReplayFormatException(
                    ReplayFailureReason.ChecksumMismatch,
                    $"Initial snapshot CRC-32 mismatch: expected 0x{initialCrc:X8}, got 0x{actualInitCrc:X8}.");
            }
        }

        int keyframeCount = ReadInt32OrThrow(snapReader, "keyframe count");
        if (keyframeCount < 0 || keyframeCount > opts.MaxKeyframeCount)
        {
            throw new ReplayFormatException(
                keyframeCount > opts.MaxKeyframeCount ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                $"Invalid keyframe count: {keyframeCount}.");
        }

        var keyframes = new List<ReplayKeyframe>(keyframeCount);
        for (int i = 0; i < keyframeCount; i++)
        {
            int inputIndex = ReadInt32OrThrow(snapReader, "keyframe inputIndex");
            int eventCursor = ReadInt32OrThrow(snapReader, "keyframe eventCursor");
            long inputGen = ReadInt64OrThrow(snapReader, "keyframe inputGeneration");
            ulong stateDigest = ReadUInt64OrThrow(snapReader, "keyframe stateDigest");
            string label = ReadUtf8String(snapReader, maxBytes: 4096);
            int hssLen = ReadInt32OrThrow(snapReader, "keyframe HssBytes length");
            uint hssCrc = ReadUInt32OrThrow(snapReader, "keyframe HssBytes CRC");

            if (inputIndex < 0 || eventCursor < 0 || eventCursor > events.Count)
            {
                throw new ReplayFormatException(
                    ReplayFailureReason.CorruptPayload,
                    $"Keyframe #{i} has out-of-range anchor (inputIndex={inputIndex}, eventCursor={eventCursor}, events={events.Count}).");
            }

            if (hssLen < 0 || hssLen > opts.MaxSingleSnapshotBytes)
            {
                throw new ReplayFormatException(
                    hssLen > opts.MaxSingleSnapshotBytes ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                    $"Invalid keyframe #{i} snapshot length: {hssLen}.");
            }

            byte[] hssBytes = [];
            if (hssLen > 0)
            {
                totalSnapshotBytes += hssLen;
                if (totalSnapshotBytes > opts.MaxTotalSnapshotBytes)
                {
                    throw new ReplayFormatException(ReplayFailureReason.LimitExceeded, "Total replay snapshot size exceeds limit.");
                }

                hssBytes = StreamReads.Bytes(input, hssLen)
                    ?? throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, $"Unexpected EOF reading keyframe #{i} snapshot.");
                uint actualKfCrc = Crc32Helper.Compute(hssBytes);
                if (actualKfCrc != hssCrc)
                {
                    throw new ReplayFormatException(
                        ReplayFailureReason.ChecksumMismatch,
                        $"Keyframe #{i} CRC-32 mismatch: expected 0x{hssCrc:X8}, got 0x{actualKfCrc:X8}.");
                }
            }

            keyframes.Add(new ReplayKeyframe(inputIndex, eventCursor, inputGen, stateDigest, label, hssBytes));
        }

        // The format version before this one had no extension area.
        if (version >= 2 && SectionArea.Skip(snapReader) is not null)
        {
            throw NewerReplay(ReplayFailureReason.UnsupportedVersion);
        }

        return new ReplayTape(header, initialSnapshot, events, keyframes);
    }

    public static bool TryDeserialize(
        ReadOnlySpan<byte> data,
        out ReplayTape? tape,
        out ReplayFailureReason failureReason,
        out string? errorMessage,
        ReplayReadOptions? options = null)
    {
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        return TryDeserialize(ms, out tape, out failureReason, out errorMessage, options);
    }

    public static bool TryDeserialize(
        Stream input,
        out ReplayTape? tape,
        out ReplayFailureReason failureReason,
        out string? errorMessage,
        ReplayReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        try
        {
            tape = Deserialize(input, options);
            failureReason = ReplayFailureReason.None;
            errorMessage = null;
            return true;
        }
        catch (ReplayFormatException ex)
        {
            tape = null;
            failureReason = ex.FailureReason;
            errorMessage = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            tape = null;
            failureReason = ReplayFailureReason.CorruptPayload;
            errorMessage = ex.Message;
            return false;
        }
    }

    private static (ReplayHeader Header, ReplayFormatFlags Flags, ushort Version) ReadHeader(Stream input, ReplayReadOptions opts)
    {
        Span<byte> prefix = stackalloc byte[HeaderFixedPrefixBytes];
        ReadExactlyOrThrow(input, prefix, ReplayFailureReason.InvalidMagic, "Replay stream is shorter than the 12-byte HREP header.");

        if (!prefix[0..4].SequenceEqual(MagicBytes))
        {
            throw new ReplayFormatException(ReplayFailureReason.InvalidMagic, "Invalid replay file magic (expected 'HREP').");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(prefix[4..6]);
        if (version is 0 or > CurrentFormatVersion)
        {
            throw NewerReplay(ReplayFailureReason.UnsupportedVersion);
        }

        ushort rawFlags = BinaryPrimitives.ReadUInt16LittleEndian(prefix[6..8]);
        if ((rawFlags & ~(ushort)ReplayFormatFlags.KnownMask) != 0)
        {
            throw NewerReplay(ReplayFailureReason.UnsupportedFlags);
        }

        int headerJsonLen = BinaryPrimitives.ReadInt32LittleEndian(prefix[8..12]);
        if (headerJsonLen <= 0 || headerJsonLen > opts.MaxHeaderJsonBytes)
        {
            throw new ReplayFormatException(
                headerJsonLen > opts.MaxHeaderJsonBytes ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptHeader,
                $"Invalid replay header JSON length: {headerJsonLen}.");
        }

        byte[] headerBytes = new byte[headerJsonLen];
        ReadExactlyOrThrow(input, headerBytes, ReplayFailureReason.CorruptHeader, "Unexpected EOF reading replay JSON header.");

        ReplayHeader? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(headerBytes, ReplayJsonContext.Default.ReplayHeader);
        }
        catch (JsonException ex)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptHeader, $"Malformed replay JSON header: {ex.Message}", ex);
        }

        if (parsed is null)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptHeader, "Replay JSON header deserialized to null.");
        }

        if (parsed.CompilerOptions is null || parsed.Plugins?.Any(static plugin => plugin is null) == true)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptHeader, "Replay JSON header holds a null value.");
        }

        // What the file was written as decides how it is played.
        return (parsed with { FormatVersion = version }, (ReplayFormatFlags)rawFlags, version);
    }

    private static void WriteEvent(BinaryWriter writer, ReplayEvent ev)
    {
        writer.Write((byte)ev.Kind);
        switch (ev.Kind)
        {
            case ReplayEventKind.InputResponse:
                writer.Write(ev.Flags);
                writer.Write((byte)ev.Int32Aux0);
                writer.Write(ev.GenerationId);
                if ((ev.Flags & ReplayEvent.InputFlagHasIntValue) != 0)
                {
                    writer.Write(ev.Int64Value);
                }

                if ((ev.Flags & ReplayEvent.InputFlagHasStringValue) != 0)
                {
                    WriteUtf8String(writer, ev.StringValue ?? string.Empty);
                }

                InputHitTestSlots hit = ev.HitTest;
                bool hasHit = hit != default;
                writer.Write(hasHit ? (byte)1 : (byte)0);
                if (hasHit)
                {
                    writer.Write(hit.HasHitColor ? (byte)1 : (byte)0);
                    writer.Write(hit.Result3PrimaryColor);
                    writer.Write(hit.Result4SecondaryColor);
                    writer.Write(hit.Result6HoverOrAuxColor);
                    writer.Write(hit.LogicalX);
                    writer.Write(hit.LogicalY);
                    writer.Write(hit.MouseButton);
                    writer.Write(hit.ModifierKeyBits);
                }

                break;

            case ReplayEventKind.LocalTime:
            case ReplayEventKind.UnixTimeMs:
            case ReplayEventKind.UnixTimeSec:
            case ReplayEventKind.UnseededRandomizeSeed:
            case ReplayEventKind.NewRandomDraw:
            case ReplayEventKind.DataTableRowId:
            case ReplayEventKind.MemoryUsageBytes:
            case ReplayEventKind.ElapsedAnimationMs:
                writer.Write(ev.Int64Value);
                break;

            case ReplayEventKind.WindowActive:
                writer.Write(ev.Flags);
                break;

            case ReplayEventKind.AudioPlaying:
                writer.Write((byte)ev.Int32Aux0);
                writer.Write(ev.Flags);
                break;

            case ReplayEventKind.SkipFlag:
                writer.Write((byte)ev.Int32Aux0);
                writer.Write(ev.Flags);
                break;

            case ReplayEventKind.KeyState:
                writer.Write(ev.Int32Aux0);
                writer.Write((byte)(ev.Int32Aux1 != 0 ? 1 : 0));
                writer.Write(ev.Flags);
                break;

            case ReplayEventKind.MouseCoord:
                writer.Write(ev.Flags);
                writer.Write(ev.Int32Aux0);
                break;

            case ReplayEventKind.StateCheckpointDigest:
                writer.Write(ev.Int32Aux0);
                writer.Write(ev.Int64Value);
                writer.Write(ev.Int32Aux1);
                writer.Write(ev.GenerationId);
                break;

            case ReplayEventKind.AsyncTaskCompleted:
            case ReplayEventKind.HttpResponseChunk:
            case ReplayEventKind.WebSocketFrame:
            case ReplayEventKind.AsyncWaitTimedOut:
            case ReplayEventKind.RequestSent:
            case ReplayEventKind.PluginConfig:
                writer.Write(ev.Int32Aux0);
                writer.Write(ev.Flags);
                writer.Write(ev.Int64Value);
                writer.Write(ev.StringValue is not null ? (byte)1 : (byte)0);
                if (ev.StringValue is not null)
                {
                    WriteUtf8String(writer, ev.StringValue);
                }

                byte[] bin = ev.BinaryPayload ?? [];
                writer.Write(bin.Length);
                if (bin.Length > 0)
                {
                    writer.Write(bin);
                }

                break;

            default:
                throw new ReplayFormatException(ReplayFailureReason.UnknownEventKind, $"Cannot serialize unknown replay event kind {(byte)ev.Kind}.");
        }
    }

    private static ReplayEvent ReadEvent(BinaryReader reader)
    {
        byte rawKind = reader.ReadByte();
        var kind = (ReplayEventKind)rawKind;
        switch (kind)
        {
            case ReplayEventKind.InputResponse:
            {
                byte flags = reader.ReadByte();
                byte expectedKind = reader.ReadByte();
                long genId = reader.ReadInt64();
                long intVal = (flags & ReplayEvent.InputFlagHasIntValue) != 0 ? reader.ReadInt64() : 0L;
                string? strVal = (flags & ReplayEvent.InputFlagHasStringValue) != 0
                    ? ReadUtf8String(reader, maxBytes: 1 * 1024 * 1024)
                    : null;
                InputHitTestSlots hit = default;
                if (reader.ReadByte() != 0)
                {
                    bool hasHitColor = reader.ReadByte() != 0;
                    long r3 = reader.ReadInt64();
                    long r4 = reader.ReadInt64();
                    long r6 = reader.ReadInt64();
                    int lx = reader.ReadInt32();
                    int ly = reader.ReadInt32();
                    int btn = reader.ReadInt32();
                    int mod = reader.ReadInt32();
                    hit = new InputHitTestSlots(hasHitColor, r3, r4, r6, lx, ly, btn, mod);
                }

                return new ReplayEvent(kind, intVal, expectedKind, 0, flags, genId, strVal, hit);
            }

            case ReplayEventKind.LocalTime:
            case ReplayEventKind.UnixTimeMs:
            case ReplayEventKind.UnixTimeSec:
            case ReplayEventKind.UnseededRandomizeSeed:
            case ReplayEventKind.NewRandomDraw:
            case ReplayEventKind.DataTableRowId:
            case ReplayEventKind.MemoryUsageBytes:
            case ReplayEventKind.ElapsedAnimationMs:
                return new ReplayEvent(kind, Int64Value: reader.ReadInt64());

            case ReplayEventKind.WindowActive:
                return new ReplayEvent(kind, Flags: reader.ReadByte());

            case ReplayEventKind.AudioPlaying:
            {
                byte channel = reader.ReadByte();
                byte playing = reader.ReadByte();
                return new ReplayEvent(kind, Int32Aux0: channel, Flags: playing);
            }

            case ReplayEventKind.SkipFlag:
            {
                byte subKind = reader.ReadByte();
                byte val = reader.ReadByte();
                return new ReplayEvent(kind, Int32Aux0: subKind, Flags: val);
            }

            case ReplayEventKind.KeyState:
            {
                int vk = reader.ReadInt32();
                byte isTrig = reader.ReadByte();
                byte val = reader.ReadByte();
                return new ReplayEvent(kind, Int32Aux0: vk, Int32Aux1: isTrig, Flags: val);
            }

            case ReplayEventKind.MouseCoord:
            {
                byte isY = reader.ReadByte();
                int coord = reader.ReadInt32();
                return new ReplayEvent(kind, Int32Aux0: coord, Flags: isY);
            }

            case ReplayEventKind.StateCheckpointDigest:
            {
                int inputIdx = reader.ReadInt32();
                long digest = reader.ReadInt64();
                int lines = reader.ReadInt32();
                long gen = reader.ReadInt64();
                return new ReplayEvent(kind, Int64Value: digest, Int32Aux0: inputIdx, Int32Aux1: lines, GenerationId: gen);
            }

            case ReplayEventKind.AsyncTaskCompleted:
            case ReplayEventKind.HttpResponseChunk:
            case ReplayEventKind.WebSocketFrame:
            case ReplayEventKind.AsyncWaitTimedOut:
            case ReplayEventKind.RequestSent:
            case ReplayEventKind.PluginConfig:
            {
                int handle = reader.ReadInt32();
                byte status = reader.ReadByte();
                long intPayload = reader.ReadInt64();
                string? strPayload = reader.ReadByte() != 0 ? ReadUtf8String(reader, maxBytes: 4 * 1024 * 1024) : null;
                int binLen = reader.ReadInt32();
                if (binLen < 0 || binLen > 16 * 1024 * 1024)
                {
                    throw new ReplayFormatException(ReplayFailureReason.LimitExceeded, $"Invalid async event binary payload length: {binLen}.");
                }

                byte[]? bin = binLen > 0 ? StreamReads.Bytes(reader.BaseStream, binLen) ?? [] : null;
                if (bin is not null && bin.Length != binLen)
                {
                    throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, "Unexpected EOF reading async event binary payload.");
                }

                return new ReplayEvent(kind, intPayload, handle, 0, status, 0L, strPayload, default, bin);
            }

            default:
                throw NewerReplay(ReplayFailureReason.UnknownEventKind);
        }
    }

    private static ReplayFormatException NewerReplay(ReplayFailureReason reason) => new(
        reason,
        HyperaLocalizer.Default.Format(
            "diag.replay_newer_version",
            cultureCode: null,
            "This replay was made by a newer Hypera and cannot be played."));

    private static byte[] CompressZstd(byte[] raw, int level)
    {
        using var compressor = new Compressor(level);
        return compressor.Wrap(raw).ToArray();
    }

    private static byte[] DecompressZstdBounded(byte[] compressed, int expectedUncompressedLength)
    {
        try
        {
            using var inputMs = new MemoryStream(compressed, writable: false);
            using var decompressionStream = new DecompressionStream(inputMs, leaveOpen: true);
            byte[] result = StreamReads.Bytes(decompressionStream, expectedUncompressedLength)
                ?? throw new ReplayFormatException(
                    ReplayFailureReason.CorruptPayload,
                    $"Truncated Zstd replay event stream (declared {expectedUncompressedLength} bytes).");

            // +1 byte probe to reject decompression bombs masquerading with a smaller declared length.
            Span<byte> probe = stackalloc byte[1];
            if (decompressionStream.Read(probe) > 0)
            {
                throw new ReplayFormatException(
                    ReplayFailureReason.LimitExceeded,
                    "Decompressed replay event stream exceeded its declared uncompressed byte length.");
            }

            return result;
        }
        catch (ZstdException ex)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, "Corrupt Zstd replay event stream.", ex);
        }
    }

    private static void WriteUtf8String(BinaryWriter writer, string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        writer.Write(byteCount);
        if (byteCount == 0)
        {
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int written = Encoding.UTF8.GetBytes(value, rented);
            writer.Write(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string ReadUtf8String(BinaryReader reader, int maxBytes)
    {
        int len = ReadInt32OrThrow(reader, "UTF-8 string length");
        if (len < 0 || len > maxBytes)
        {
            throw new ReplayFormatException(
                len > maxBytes ? ReplayFailureReason.LimitExceeded : ReplayFailureReason.CorruptPayload,
                $"Invalid UTF-8 string length in replay stream: {len}.");
        }

        if (len == 0)
        {
            return string.Empty;
        }

        byte[]? bytes = StreamReads.Bytes(reader.BaseStream, len);
        if (bytes is null)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, "Unexpected EOF reading UTF-8 string in replay stream.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static void ReadExactlyOrThrow(Stream stream, Span<byte> buffer, ReplayFailureReason reason, string message)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0)
            {
                throw new ReplayFormatException(reason, message);
            }

            total += read;
        }
    }

    private static int ReadInt32OrThrow(BinaryReader reader, string field)
    {
        try
        {
            return reader.ReadInt32();
        }
        catch (EndOfStreamException ex)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, $"Unexpected EOF reading {field}.", ex);
        }
    }

    private static uint ReadUInt32OrThrow(BinaryReader reader, string field)
    {
        try
        {
            return reader.ReadUInt32();
        }
        catch (EndOfStreamException ex)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, $"Unexpected EOF reading {field}.", ex);
        }
    }

    private static long ReadInt64OrThrow(BinaryReader reader, string field)
    {
        try
        {
            return reader.ReadInt64();
        }
        catch (EndOfStreamException ex)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, $"Unexpected EOF reading {field}.", ex);
        }
    }

    private static ulong ReadUInt64OrThrow(BinaryReader reader, string field)
    {
        try
        {
            return reader.ReadUInt64();
        }
        catch (EndOfStreamException ex)
        {
            throw new ReplayFormatException(ReplayFailureReason.CorruptPayload, $"Unexpected EOF reading {field}.", ex);
        }
    }
}
