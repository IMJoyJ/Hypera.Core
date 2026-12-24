using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>One plugin's place in the order, and whether it is switched on.</summary>
public sealed record PluginSettingsEntry(string Id, bool Enabled)
{
    /// <summary>
    /// What a newer version wrote into the entry, as a JSON object, or <see langword="null"/>. It is written back
    /// unchanged, so change an entry with <c>with</c>.
    /// </summary>
    public string? UnknownFields { get; init; }
}

/// <summary>
/// The user's plugin order. Stored as <c>{"plugins":[{"id":"a.b","enabled":true}]}</c>. Entries for plugins that
/// are not installed are kept, so that they return to their place.
/// </summary>
public sealed record PluginSettings(ImmutableArray<PluginSettingsEntry> Entries)
{
    private const int MaxBytes = 1024 * 1024;

    public static PluginSettings Empty { get; } = new([]);

    /// <summary>As <see cref="PluginSettingsEntry.UnknownFields"/>, for the fields beside <c>plugins</c>.</summary>
    public string? UnknownFields { get; init; }

    public byte[] ToUtf8Json()
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("plugins");
            foreach (PluginSettingsEntry entry in Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("id", entry.Id);
                writer.WriteBoolean("enabled", entry.Enabled);
                WriteUnknown(writer, entry.UnknownFields);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            WriteUnknown(writer, UnknownFields);
            writer.WriteEndObject();
        }

        return output.ToArray();
    }

    /// <summary>
    /// Reads what <see cref="ToUtf8Json"/> writes. On failure <paramref name="settings"/> is empty, and the host
    /// should not overwrite the file with it.
    /// </summary>
    public static bool TryParse(ReadOnlyMemory<byte> utf8Json, string? path, out PluginSettings settings, out Diagnostic? problem)
    {
        settings = Empty;
        problem = null;
        if (utf8Json.Span.StartsWith("\uFEFF"u8))
        {
            utf8Json = utf8Json[3..];
        }

        string reason = "expected {\"plugins\":[{\"id\":...,\"enabled\":...}]}";
        string? key = "diag.HPX1202.Shape";
        if (utf8Json.Length <= MaxBytes)
        {
            try
            {
                using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("plugins", out JsonElement array)
                    && array.ValueKind == JsonValueKind.Array
                    && TryReadEntries(array, out ImmutableArray<PluginSettingsEntry> entries))
                {
                    settings = new(entries) { UnknownFields = ReadUnknown(document.RootElement, "plugins") };
                    return true;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                (reason, key) = (ex.Message, null);
            }
        }
        else
        {
            (reason, key) = ("too large", "diag.HPX1202.TooLarge");
        }

        problem = PluginProblems.Error("HPX1202", path, "The plugin settings cannot be read: {0}", reason)
            with { MessageKey = key };
        return false;
    }

    private static bool TryReadEntries(JsonElement array, out ImmutableArray<PluginSettingsEntry> entries)
    {
        var result = ImmutableArray.CreateBuilder<PluginSettingsEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        entries = [];
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out JsonElement id)
                || id.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("enabled", out JsonElement enabled)
                || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            if (seen.Add(id.GetString()!))
            {
                result.Add(new(id.GetString()!, enabled.GetBoolean()) { UnknownFields = ReadUnknown(item, "id", "enabled") });
            }
        }

        entries = result.ToImmutable();
        return true;
    }

    private static string? ReadUnknown(JsonElement source, params ReadOnlySpan<string> known)
    {
        using var output = new MemoryStream();
        bool any = false;
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in source.EnumerateObject())
            {
                if (!known.Contains(property.Name))
                {
                    property.WriteTo(writer);
                    any = true;
                }
            }

            writer.WriteEndObject();
        }

        return any ? Encoding.UTF8.GetString(output.ToArray()) : null;
    }

    private static void WriteUnknown(Utf8JsonWriter writer, string? fields)
    {
        if (fields is null)
        {
            return;
        }

        using var document = JsonDocument.Parse(fields);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            property.WriteTo(writer);
        }
    }

    public bool Equals(PluginSettings? other) =>
        other is not null && UnknownFields == other.UnknownFields && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => Entries.Length;
}
