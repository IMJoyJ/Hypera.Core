using System.Collections.Immutable;
using Hypera.Plugins;

namespace Hypera.Persistence;

public static partial class SaveStateCodec
{
    private const string TasksTag = "PTSK";
    private const int MaxHeaders = 1024;

    private static byte[] WriteTasks(PluginTaskSaveState[] tasks)
    {
        using var section = new PayloadWriter();
        section.Write(tasks.Length);
        foreach (PluginTaskSaveState task in tasks)
        {
            section.Write(task.Id);
            WriteString(section, task.PluginId);
            WriteRequest(section, task.Request);
            section.Write((int)task.State);
            section.Write(task.Status);
            WriteString(section, task.Headers);
            WriteString(section, task.Error);
            WriteNews(section, task.Seen);
            WriteNews(section, task.Arrived);
        }

        return section.Written.ToArray();
    }

    private static PluginTaskSaveState[] ReadTasks(PayloadReader reader, SaveStateReadOptions opts)
    {
        var tasks = new PluginTaskSaveState[ReadBoundedCount(reader, opts.MaxCollectionCount, "Task count")];
        for (int i = 0; i < tasks.Length; i++)
        {
            long id = reader.ReadInt64();
            tasks[i] = new(
                id,
                ReadString(reader, opts),
                ReadRequest(reader, opts),
                (PluginTaskState)reader.ReadInt32(),
                reader.ReadInt32(),
                ReadString(reader, opts),
                ReadString(reader, opts),
                ReadNews(reader, id, opts),
                ReadNews(reader, id, opts));
            if (id <= 0 || !Enum.IsDefined(tasks[i].State) || tasks[i].State == PluginTaskState.None
                || tasks[i].Seen.Any(static n => n.Kind is not (PluginTaskNewsKind.Piece or PluginTaskNewsKind.Message)))
            {
                throw Corrupt("a task");
            }
        }

        return tasks.DistinctBy(static t => t.Id).Count() == tasks.Length ? tasks : throw Corrupt("a task that is there twice");
    }

    private static void WriteRequest(PayloadWriter writer, PluginRequest request)
    {
        switch (request)
        {
            case HttpRequest http:
                writer.Write((byte)0);
                WriteString(writer, http.Method);
                WriteString(writer, http.Address);
                writer.Write(http.Headers.Length);
                foreach (PluginHeader header in http.Headers)
                {
                    WriteString(writer, header.Name);
                    WriteString(writer, header.Value);
                    WriteNullableString(writer, header.SecretKey);
                }

                WriteNullableString(writer, http.Body);
                WriteString(writer, http.ContentType);
                writer.Write((int)http.Mode);
                writer.Write(http.Milliseconds);
                break;

            case StorageRequest storage:
                writer.Write((byte)1);
                writer.Write((byte)storage.Operation);
                WriteString(writer, storage.Scope);
                WriteString(writer, storage.Key);
                WriteString(writer, storage.Text);
                break;

            default:
                throw new InvalidOperationException(request.GetType().Name);
        }
    }

    private static PluginRequest ReadRequest(PayloadReader reader, SaveStateReadOptions opts)
    {
        switch (reader.ReadByte())
        {
            case 0:
            {
                string method = ReadString(reader, opts);
                string address = ReadString(reader, opts);
                var headers = ImmutableArray.CreateBuilder<PluginHeader>();
                for (int left = ReadBoundedCount(reader, MaxHeaders, "Header count"); left > 0; left--)
                {
                    headers.Add(new(ReadString(reader, opts), ReadString(reader, opts), ReadNullableString(reader, opts)));
                }

                return new HttpRequest(method, address)
                {
                    Headers = headers.ToImmutable(),
                    Body = ReadNullableString(reader, opts),
                    ContentType = ReadString(reader, opts),
                    Mode = (PluginAnswerMode)reader.ReadInt32(),
                    Milliseconds = reader.ReadInt64(),
                };
            }

            case 1:
                return new StorageRequest(
                    (PluginStorageOperation)reader.ReadByte(), ReadString(reader, opts), ReadString(reader, opts), ReadString(reader, opts));

            default:
                throw Corrupt("a request");
        }
    }

    private static void WriteNews(PayloadWriter writer, PluginTaskNews[] news)
    {
        writer.Write(news.Length);
        foreach (PluginTaskNews item in news)
        {
            writer.Write((byte)item.Kind);
            writer.Write(item.Code);
            WriteString(writer, item.Text);
            WriteString(writer, item.Name);
            WriteString(writer, item.EventId);
        }
    }

    private static PluginTaskNews[] ReadNews(PayloadReader reader, long taskId, SaveStateReadOptions opts)
    {
        var news = new PluginTaskNews[ReadBoundedCount(reader, opts.MaxCollectionCount, "News count")];
        for (int i = 0; i < news.Length; i++)
        {
            news[i] = new(
                taskId, (PluginTaskNewsKind)reader.ReadByte(), reader.ReadInt32(),
                ReadString(reader, opts), ReadString(reader, opts), ReadString(reader, opts));
            if (!Enum.IsDefined(news[i].Kind))
            {
                throw Corrupt("the news of a task");
            }
        }

        return news;
    }

    private static SaveStateFormatException Corrupt(string part) =>
        new(SaveStateRestoreFailureReason.CorruptPayload, $"Damaged .hss payload: {part}.");
}
