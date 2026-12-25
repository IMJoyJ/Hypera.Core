using System.Collections.Immutable;
using System.Text.Json;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

public sealed class PluginConfigValues
{
    private const int MaxBytes = 16 * 1024 * 1024;

    private readonly ImmutableSortedDictionary<string, ImmutableSortedDictionary<string, string>> _plugins;

    private PluginConfigValues(ImmutableSortedDictionary<string, ImmutableSortedDictionary<string, string>> plugins) => _plugins = plugins;

    public static PluginConfigValues Empty { get; } =
        new(ImmutableSortedDictionary.Create<string, ImmutableSortedDictionary<string, string>>(StringComparer.Ordinal));

    internal bool IsEmpty => _plugins.IsEmpty;

    public string? Find(string pluginId, string key) =>
        _plugins.TryGetValue(pluginId, out ImmutableSortedDictionary<string, string>? own) ? own.GetValueOrDefault(key) : null;

    public string Read(PluginManifest plugin, PluginConfigField field)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(field);
        return Find(plugin.Id, field.Key) is { } text && field.TryNormalize(text, out string? value) ? value : field.Default;
    }

    public PluginConfigValues With(PluginManifest plugin, string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        PluginConfigField field = plugin.Config.FirstOrDefault(f => f.Key == key)
            ?? throw new ArgumentException($"'{plugin.Id}' has no setting '{key}'.", nameof(key));
        if (field.Kind == PluginConfigKind.Secret)
        {
            throw new ArgumentException($"'{key}' is a secret. It belongs in the secret store of the host.", nameof(key));
        }

        if (value is null)
        {
            return Set(plugin.Id, key, null);
        }

        return field.TryNormalize(value, out string? normalized)
            ? Set(plugin.Id, key, normalized)
            : throw new ArgumentException($"The value does not fit the setting '{key}'.", nameof(value));
    }

    public byte[] ToUtf8Json()
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach ((string id, ImmutableSortedDictionary<string, string> own) in _plugins)
            {
                writer.WriteStartObject(id);
                foreach ((string key, string value) in own)
                {
                    writer.WriteString(key, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return output.ToArray();
    }

    public static bool TryParse(ReadOnlyMemory<byte> utf8Json, string? path, out PluginConfigValues values, out Diagnostic? problem)
    {
        values = Empty;
        problem = null;
        if (utf8Json.Span.StartsWith("\uFEFF"u8))
        {
            utf8Json = utf8Json[3..];
        }

        try
        {
            if (utf8Json.Length <= MaxBytes)
            {
                using JsonDocument document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 4 });
                foreach (JsonProperty plugin in document.RootElement.EnumerateObject())
                {
                    foreach (JsonProperty entry in plugin.Value.EnumerateObject())
                    {
                        if (entry.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                        {
                            values = values.Set(plugin.Name, entry.Name, entry.Value.ToString());
                        }
                    }
                }

                return true;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            values = Empty;
        }

        problem = PluginProblems.Error("HPX1211", path, "The plugin settings cannot be read. They are left as they are, and the defaults are used.");
        return false;
    }

    internal PluginConfigValues Effective(ImmutableArray<PluginUnit> plugins, Func<string, string, bool> hasSecret)
    {
        PluginConfigValues result = Empty;
        foreach (PluginManifest plugin in plugins.Select(static u => u.Package.Manifest))
        {
            foreach (PluginConfigField field in plugin.Config)
            {
                result = result.Set(
                    plugin.Id, field.Key,
                    field.Kind == PluginConfigKind.Secret ? (hasSecret(plugin.Id, field.Key) ? "1" : "0") : Read(plugin, field));
            }
        }

        return result;
    }

    private PluginConfigValues Set(string pluginId, string key, string? value)
    {
        ImmutableSortedDictionary<string, string> own = _plugins.TryGetValue(pluginId, out ImmutableSortedDictionary<string, string>? found)
            ? found
            : ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);
        own = value is null ? own.Remove(key) : own.SetItem(key, value);
        return new(own.IsEmpty ? _plugins.Remove(pluginId) : _plugins.SetItem(pluginId, own));
    }
}
