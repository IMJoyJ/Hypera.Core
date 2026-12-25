using System.Globalization;
using System.Text;
using System.Text.Json;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>Where each field of a <c>plugin.json</c> stands, by paths such as <c>instructions[0].name</c>.</summary>
internal sealed class ManifestPositions
{
    public static readonly ManifestPositions Unknown = new(default);

    private const int MaxPaths = PluginManifest.MaxInstructions * (PluginManifest.MaxParameters + 16);

    private readonly ReadOnlyMemory<byte> _json;
    private Dictionary<string, (int Name, int Value)>? _fields;

    /// <param name="json">The manifest without a byte order mark.</param>
    public ManifestPositions(ReadOnlyMemory<byte> json) => _json = json;

    /// <summary>
    /// The place of a field, of its name or of its value. A field that is missing gives the place of the object
    /// that should hold it.
    /// </summary>
    public SourceSpan Find(string field, bool atName = false)
    {
        _fields ??= Scan(_json.Span);
        string path = field;
        while (true)
        {
            if (_fields.TryGetValue(path, out (int Name, int Value) found))
            {
                return At(atName && path == field ? found.Name : found.Value);
            }

            if (path.Length == 0)
            {
                return At(0);
            }

            int cut = Math.Max(path.LastIndexOf('.'), path.LastIndexOf('['));
            path = cut < 0 ? string.Empty : path[..cut];
        }
    }

    /// <summary>The place where the JSON reader stopped; its numbers count from zero and in bytes.</summary>
    public SourceSpan Find(long lineNumber, long bytePositionInLine)
    {
        ReadOnlySpan<byte> json = _json.Span;
        int start = 0;
        for (long line = 0; line < lineNumber; line++)
        {
            int next = json[start..].IndexOf((byte)'\n');
            if (next < 0)
            {
                break;
            }

            start += next + 1;
        }

        return At((int)Math.Min(json.Length, start + bytePositionInLine));
    }

    private SourceSpan At(int offset)
    {
        ReadOnlySpan<byte> before = _json.Span[..offset];
        int line = before.Count((byte)'\n') + 1;
        int column = Encoding.UTF8.GetCharCount(before[(before.LastIndexOf((byte)'\n') + 1)..]) + 1;
        return SourceSpan.SingleLine(0, line, column, column);
    }

    private static Dictionary<string, (int Name, int Value)> Scan(ReadOnlySpan<byte> json)
    {
        var fields = new Dictionary<string, (int Name, int Value)>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 8 });
        // The path of every open object or array, with the number of the next item of an array.
        var open = new Stack<(string Path, int Next, bool IsArray)>();
        string? property = null;
        int nameAt = 0;
        try
        {
            while (fields.Count < MaxPaths && reader.Read())
            {
                int at = (int)reader.TokenStartIndex;
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    property = PluginProblems.Shorten(reader.GetString()!);
                    nameAt = at;
                    continue;
                }

                if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
                {
                    open.Pop();
                    continue;
                }

                string path = string.Empty;
                if (open.TryPop(out (string Path, int Next, bool IsArray) parent))
                {
                    if (parent.IsArray)
                    {
                        path = string.Create(CultureInfo.InvariantCulture, $"{parent.Path}[{parent.Next}]");
                        nameAt = at;
                        parent.Next++;
                    }
                    else
                    {
                        path = parent.Path.Length == 0 ? property! : parent.Path + "." + property;
                    }

                    open.Push(parent);
                }

                // Of a field that is written twice, the second is the one to point at.
                fields[path] = (path.Length == 0 ? at : nameAt, at);
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    open.Push((path, 0, reader.TokenType == JsonTokenType.StartArray));
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return fields;
    }
}
