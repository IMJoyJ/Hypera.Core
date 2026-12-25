using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hypera.Localization;

namespace Hypera.Runtime;

internal sealed class TextLibrary
{
    private const int MaxDepth = 64;

    private static readonly JsonSerializerOptions Written = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = MaxDepth };
    private static readonly JsonDocumentOptions Changed = new() { MaxDepth = MaxDepth, AllowDuplicateProperties = false };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private const int KeptTexts = 4;

    private readonly List<ParsedJson> _parsed = [];

    public long GetNumber(string json, string path, long otherwise)
    {
        if (!TryFind(json, path, out JsonElement found))
        {
            return otherwise;
        }

        return found.ValueKind switch
        {
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Number => ToNumber(found.GetRawText()) ?? otherwise,
            JsonValueKind.String => ToNumber(StringOf(found) ?? string.Empty) ?? otherwise,
            _ => otherwise,
        };
    }

    public string GetText(string json, string path, string otherwise)
    {
        if (!TryFind(json, path, out JsonElement found) || found.ValueKind == JsonValueKind.Null)
        {
            return otherwise;
        }

        return found.ValueKind == JsonValueKind.String ? StringOf(found) ?? otherwise : found.GetRawText();
    }

    public long GetKind(string json, string path)
    {
        bool there = TryFind(json, path, out JsonElement found);
        if (Parse(json).IsDamaged)
        {
            return -1;
        }

        return !there ? 0 : found.ValueKind switch
        {
            JsonValueKind.Null => 1,
            JsonValueKind.True or JsonValueKind.False => 2,
            JsonValueKind.Number => 3,
            JsonValueKind.String => 4,
            JsonValueKind.Array => 5,
            _ => 6,
        };
    }

    public long Count(string json, string path) => !TryFind(json, path, out JsonElement found) ? 0 : found.ValueKind switch
    {
        JsonValueKind.Array => found.GetArrayLength(),
        JsonValueKind.Object => found.GetPropertyCount(),
        _ => 0,
    };

    public string GetKey(string json, string path, long index) => Find(json, path)?.KeyAt(index) ?? string.Empty;

    public static string Set(string json, string path, JsonNode? value)
    {
        string[] steps = [.. StepsOf(path).Select(static s => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s)))];
        JsonNode? root = json.Length == 0 ? new JsonObject() : ParseToChange(json);
        if (steps.Length == 0)
        {
            return ToText(value);
        }

        JsonNode at = root is not null && steps.Length <= MaxDepth ? root : throw NoPlace(path);
        for (int i = 0; i < steps.Length - 1; i++)
        {
            if (Child(at, steps[i]) is { } next)
            {
                at = next;
                continue;
            }

            JsonNode created = steps[i + 1] is "0" or "-" ? new JsonArray() : new JsonObject();
            Place(at, steps[i], created, path);
            at = created;
        }

        Place(at, steps[^1], value, path);
        try
        {
            return ToText(root);
        }
        catch (InvalidOperationException)
        {
            throw NoPlace(path);
        }
    }

    public static string Remove(string json, string path)
    {
        string[] steps = StepsOf(path);
        JsonNode? root = json.Length == 0 ? new JsonObject() : ParseToChange(json);
        JsonNode? at = steps.Take(Math.Max(0, steps.Length - 1)).Aggregate(root, Child);
        switch (at)
        {
            case JsonObject members when steps.Length > 0:
                members.Remove(steps[^1]);
                break;

            case JsonArray items when steps.Length > 0 && TryGetIndex(steps[^1], items.Count, out int index):
                items.RemoveAt(index);
                break;
        }

        return ToText(root);
    }

    public static JsonNode? ParseToChange(string json)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(json, documentOptions: Changed);
            _ = ToText(node);
            return node;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new FormatException(EngineText.Of("diag.runtime.json_damaged"));
        }
    }

    public static string ToBase64(string text, string form) => Show(Encoding.UTF8.GetBytes(text), form);

    public static string FromBase64(string text)
    {
        try
        {
            return TryFromBase64(text, out byte[] bytes) ? StrictUtf8.GetString(bytes) : string.Empty;
        }
        catch (DecoderFallbackException)
        {
            return string.Empty;
        }
    }

    public static bool TryFromBase64(string text, out byte[] bytes)
    {
        string standard = text.Replace('-', '+').Replace('_', '/');
        int over = (standard.Length - standard.AsSpan().CountAny(" \t\r\n")) % 4;
        try
        {
            bytes = Convert.FromBase64String(over is 2 or 3 ? standard + new string('=', 4 - over) : standard);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    public static string Hash(string algorithm, string text, string format)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        return Show(CryptographicOperations.HashData(AlgorithmOf(algorithm), data), format);
    }

    public static string Hmac(string algorithm, string key, string text, string format) =>
        Show(CryptographicOperations.HmacData(AlgorithmOf(algorithm), Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(text)), format);

    private static HashAlgorithmName AlgorithmOf(string name) => name.ToLowerInvariant() switch
    {
        "sha1" => HashAlgorithmName.SHA1,
        "sha256" => HashAlgorithmName.SHA256,
        "sha384" => HashAlgorithmName.SHA384,
        "sha512" => HashAlgorithmName.SHA512,
        _ => throw new ArgumentException(EngineText.Of("diag.runtime.hash_unknown", name)),
    };

    private static string Show(byte[] hash, string format) => format.ToLowerInvariant() switch
    {
        "hex" => Convert.ToHexStringLower(hash),
        "base64" => Convert.ToBase64String(hash),
        "base64url" => Base64Url.EncodeToString(hash),
        _ => throw new ArgumentException(EngineText.Of("diag.runtime.hash_format", format)),
    };

    private bool TryFind(string json, string path, out JsonElement found)
    {
        ParsedJson.Place? place = Find(json, path);
        found = place?.Element ?? default;
        return place is not null;
    }

    private ParsedJson.Place? Find(string json, string path)
    {
        string[] steps = StepsOf(path);
        return Parse(json).Find(steps);
    }

    private ParsedJson Parse(string json)
    {
        int at = _parsed.FindIndex(p => p.Text == json);
        ParsedJson parsed = at < 0 ? new(json) : _parsed[at];
        if (at == 0)
        {
            return parsed;
        }

        if (at > 0)
        {
            _parsed.RemoveAt(at);
        }
        else if (_parsed.Count == KeptTexts)
        {
            _parsed[^1].Dispose();
            _parsed.RemoveAt(_parsed.Count - 1);
        }

        _parsed.Insert(0, parsed);
        return parsed;
    }

    private static string? StringOf(JsonElement text)
    {
        try
        {
            return text.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string[] StepsOf(string path)
    {
        if (path.Length == 0)
        {
            return [];
        }

        return path[0] == '/'
            ? [.. path[1..].Split('/').Select(static s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))]
            : throw new ArgumentException(EngineText.Of("diag.runtime.json_path", path));
    }

    private static JsonNode? Child(JsonNode? parent, string step) => parent switch
    {
        JsonObject members => members[step],
        JsonArray items when TryGetIndex(step, items.Count, out int index) => items[index],
        _ => null,
    };

    private static void Place(JsonNode parent, string step, JsonNode? value, string path)
    {
        switch (parent)
        {
            case JsonObject members:
                members[step] = value;
                break;

            case JsonArray items when step == "-" || step == items.Count.ToString(CultureInfo.InvariantCulture):
                items.Add(value);
                break;

            case JsonArray items when TryGetIndex(step, items.Count, out int index):
                items[index] = value;
                break;

            default:
                throw NoPlace(path);
        }
    }

    internal static bool TryGetIndex(string step, int count, out int index) =>
        int.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out index) && (step is "0" || step[0] != '0') && index < count;

    private static long? ToNumber(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long whole) ? whole
        : decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            && decimal.Truncate(number) is >= long.MinValue and <= long.MaxValue ? (long)decimal.Truncate(number)
        : null;

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only the escaping is set; nodes write themselves.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only the escaping is set; nodes write themselves.")]
    private static string ToText(JsonNode? node) => node?.ToJsonString(Written) ?? "null";

    private static ArgumentException NoPlace(string path) => new(EngineText.Of("diag.runtime.json_no_place", path));
}
