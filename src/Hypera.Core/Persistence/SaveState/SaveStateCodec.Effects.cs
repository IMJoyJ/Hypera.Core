using Hypera.Rendering;

namespace Hypera.Persistence;

public static partial class SaveStateCodec
{
    private const string StreamTag = "STRM";

    private static byte[] WriteStream(VirtualConsoleBuffer.ConsoleBufferUndoSnapshot console)
    {
        using var section = new PayloadWriter();
        section.Write(console.StreamLineId);
        WriteEffects(section, console.StreamEffects ?? []);
        return section.Written.ToArray();
    }

    private static VirtualConsoleBuffer.ConsoleBufferUndoSnapshot ReadStream(
        PayloadReader reader, VirtualConsoleBuffer.ConsoleBufferUndoSnapshot console, SaveStateReadOptions opts)
    {
        long id = reader.ReadInt64();
        ConsoleLine? line = console.PhysicalLines.FirstOrDefault(l => l.LogicalLineId == id && l.IsLogicalLine);
        return console with { StreamLineId = id, StreamEffects = ReadEffects(reader, line?.RawHtml.Length ?? 0, opts) };
    }

    private static void WriteEffects(PayloadWriter writer, HtmlEffectSpan[] effects)
    {
        writer.Write(effects.Length);
        foreach (HtmlEffectSpan span in effects)
        {
            writer.Write(span.Start);
            writer.Write(span.End);
            writer.Write(span.OutlineRgba);
            writer.Write(span.OutlineWidth);
            writer.Write(span.BackgroundRgba);
        }
    }

    private static HtmlEffectSpan[] ReadEffects(PayloadReader reader, int textLength, SaveStateReadOptions opts)
    {
        var effects = new HtmlEffectSpan[ReadBoundedCount(reader, opts.MaxCollectionCount, "Effect count")];
        for (int i = 0; i < effects.Length; i++)
        {
            var span = new HtmlEffectSpan(
                reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32(), ReadOutlineWidth(reader), reader.ReadUInt32());
            if (span.Start < 0 || span.End < span.Start || span.End > textLength)
            {
                throw new SaveStateFormatException(
                    SaveStateRestoreFailureReason.CorruptPayload,
                    $"Effect span {span.Start}..{span.End} is not inside its text of {textLength} characters.");
            }

            effects[i] = span;
        }

        return effects;
    }
}
