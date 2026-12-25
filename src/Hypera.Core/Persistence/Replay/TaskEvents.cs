using System.Collections.Immutable;
using System.Text;
using Hypera.Plugins;

namespace Hypera.Persistence.Replay;

internal static class TaskEvents
{
    private const int LongestText = 1_000_000;
    private const byte SameLook = 1;
    private const byte AnswerStarted = 2;
    private const byte TextGoesOn = 4;

    public static IEnumerable<ReplayEvent> Of(ImmutableArray<PluginTaskNews> look, int emptyLooks)
    {
        for (int i = 0; i < look.Length; i++)
        {
            PluginTaskNews news = look[i];
            string text = news.Text;
            for (int at = 0; ;)
            {
                int length = Math.Min(LongestText, text.Length - at);
                length -= at + length < text.Length && char.IsHighSurrogate(text[at + length - 1]) ? 1 : 0;
                bool goesOn = at + length < text.Length;
                yield return new ReplayEvent(
                    news.Kind switch
                    {
                        PluginTaskNewsKind.Ended => ReplayEventKind.AsyncTaskCompleted,
                        PluginTaskNewsKind.Message => ReplayEventKind.WebSocketFrame,
                        _ => ReplayEventKind.HttpResponseChunk,
                    },
                    Int64Value: news.TaskId,
                    Int32Aux0: news.Code,
                    Flags: (byte)((i > 0 || at > 0 ? SameLook : 0)
                        | (news.Kind == PluginTaskNewsKind.Started ? AnswerStarted : 0)
                        | (goesOn ? TextGoesOn : 0)),
                    StringValue: length == 0 ? null : text.Substring(at, length),
                    BinaryPayload: at > 0 ? null : Extras(i == 0 ? emptyLooks : 0, news.Name, news.EventId));
                at += length;
                if (!goesOn)
                {
                    break;
                }
            }
        }
    }

    public static bool TryReadLook(
        IReadOnlyList<ReplayEvent> events, ref int cursor, out ImmutableArray<PluginTaskNews> look, out int emptyLooks)
    {
        var news = ImmutableArray.CreateBuilder<PluginTaskNews>();
        int next = cursor;
        emptyLooks = 0;
        while (next < events.Count && IsNews(events[next].Kind) && (events[next].Flags & SameLook) == (next == cursor ? 0 : SameLook))
        {
            ReplayEvent first = events[next++];
            var text = new StringBuilder(first.StringValue);
            for (ReplayEvent part = first; (part.Flags & TextGoesOn) != 0 && next < events.Count && IsNews(events[next].Kind);)
            {
                part = events[next++];
                text.Append(part.StringValue);
            }

            if (!TryReadExtras(first.BinaryPayload, out int looks, out string name, out string eventId))
            {
                break;
            }

            emptyLooks = news.Count == 0 ? looks : emptyLooks;
            news.Add(new(first.Int64Value, KindOf(first), first.Int32Aux0, text.ToString(), name, eventId));
        }

        look = news.ToImmutable();
        cursor = look.IsEmpty ? cursor : next;
        return !look.IsEmpty;
    }

    private static bool IsNews(ReplayEventKind kind) =>
        kind is ReplayEventKind.HttpResponseChunk or ReplayEventKind.WebSocketFrame or ReplayEventKind.AsyncTaskCompleted;

    private static PluginTaskNewsKind KindOf(ReplayEvent recorded) => recorded.Kind switch
    {
        ReplayEventKind.AsyncTaskCompleted => PluginTaskNewsKind.Ended,
        ReplayEventKind.WebSocketFrame => PluginTaskNewsKind.Message,
        _ => (recorded.Flags & AnswerStarted) != 0 ? PluginTaskNewsKind.Started : PluginTaskNewsKind.Piece,
    };

    private static byte[]? Extras(int emptyLooks, string name, string eventId)
    {
        if (emptyLooks == 0 && name.Length == 0 && eventId.Length == 0)
        {
            return null;
        }

        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8);
        writer.Write7BitEncodedInt(emptyLooks);
        writer.Write(name);
        writer.Write(eventId);
        return bytes.ToArray();
    }

    private static bool TryReadExtras(byte[]? extras, out int emptyLooks, out string name, out string eventId)
    {
        (emptyLooks, name, eventId) = (0, string.Empty, string.Empty);
        if (extras is null)
        {
            return true;
        }

        try
        {
            using var reader = new BinaryReader(new MemoryStream(extras, writable: false), Encoding.UTF8);
            emptyLooks = reader.Read7BitEncodedInt();
            name = reader.ReadString();
            eventId = reader.ReadString();
            return true;
        }
        catch (Exception ex) when (ex is IOException or FormatException)
        {
            return false;
        }
    }
}
