using System.Text.Encodings.Web;
using System.Text.Json;
using Hypera.Localization;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

public sealed class PluginFileStorage(IWritableUserStorage files) : IPluginStorage
{
    private static readonly JsonWriterOptions Written = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _gate = new();

    public int MaxBytes { get; init; } = 16 * 1024 * 1024;

    public Task<string?> LoadAsync(string scope, string key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(Read(scope).GetValueOrDefault(key));
        }
    }

    public Task SaveAsync(string scope, string key, string text, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            SortedDictionary<string, string> entries = Read(scope);
            entries[key] = text;
            Write(scope, entries);
            return Task.CompletedTask;
        }
    }

    public Task DeleteAsync(string scope, string key, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            SortedDictionary<string, string> entries = Read(scope);
            if (entries.Remove(key))
            {
                Write(scope, entries);
            }

            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<string>> ListAsync(string scope, string prefix, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<string>>(
                [.. Read(scope).Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]);
        }
    }

    private static string PathOf(string scope) => $"dat/plugin_{scope}.json";

    private static string UnfinishedPathOf(string scope) => PathOf(scope) + ".new";

    private SortedDictionary<string, string> Read(string scope)
    {
        string path = PathOf(scope);
        string unfinished = UnfinishedPathOf(scope);
        if (files.FileExists(unfinished) && files.ReadAllBytes(unfinished) is var bytes && Parse(bytes) is { } newer)
        {
            Finish(scope, bytes);
            return newer;
        }

        return !files.FileExists(path) ? new(StringComparer.Ordinal)
            : Parse(files.ReadAllBytes(path)) ?? throw new PluginCallException(EngineText.Of("diag.task.storage_damaged", path));
    }

    private void Write(string scope, SortedDictionary<string, string> entries)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, Written))
        {
            writer.WriteStartObject();
            foreach ((string key, string text) in entries)
            {
                writer.WriteString(key, text);
            }

            writer.WriteEndObject();
        }

        if (output.Length > MaxBytes)
        {
            throw new PluginCallException(EngineText.Of("diag.task.storage_full", MaxBytes)) { State = PluginTaskState.TooLarge };
        }

        byte[] bytes = output.ToArray();
        files.WriteAllBytes(UnfinishedPathOf(scope), bytes);
        Finish(scope, bytes);
    }

    private void Finish(string scope, byte[] bytes)
    {
        files.WriteAllBytes(PathOf(scope), bytes);
        files.DeleteFile(UnfinishedPathOf(scope));
    }

    private static SortedDictionary<string, string>? Parse(byte[] bytes)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty entry in document.RootElement.EnumerateObject())
            {
                entries[entry.Name] = entry.Value.GetString() ?? string.Empty;
            }

            return entries;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
