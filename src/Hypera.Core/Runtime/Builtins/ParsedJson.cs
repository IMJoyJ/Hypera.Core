using System.Text.Json;

namespace Hypera.Runtime;

internal sealed class ParsedJson : IDisposable
{
    private const int FewReads = 8;
    private const int FewChildren = 32;
    private const int KeptPlaces = 16;

    private readonly JsonDocument? _document;
    private readonly Place? _root;
    private int _reads;

    public ParsedJson(string text)
    {
        Text = text;
        try
        {
            _document = JsonDocument.Parse(text);
            _root = new(this, _document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
        }
    }

    public string Text { get; }

    public bool IsDamaged => _root is null;

    private bool IsReadOften => _reads > FewReads;

    public void Dispose() => _document?.Dispose();

    public Place? Find(string[] steps)
    {
        _reads++;
        return steps.Aggregate(_root, static (place, step) => place?.Go(step));
    }

    private static string? NameOf(JsonProperty member)
    {
        try
        {
            return member.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal sealed class Place(ParsedJson json, JsonElement element)
    {
        private List<(string Step, Place Place)>? _visited;
        private JsonElement[]? _items;
        private JsonProperty[]? _members;
        private Dictionary<string, JsonElement>? _byName;

        public JsonElement Element => element;

        public Place? Go(string step)
        {
            foreach ((string visited, Place place) in _visited ?? [])
            {
                if (visited == step)
                {
                    return place;
                }
            }

            if (!TryGetChild(step, out JsonElement child))
            {
                return null;
            }

            var found = new Place(json, child);
            if (json.IsReadOften)
            {
                _visited ??= [];
                if (_visited.Count == KeptPlaces)
                {
                    _visited.Clear();
                }

                _visited.Add((step, found));
            }

            return found;
        }

        public string KeyAt(long index)
        {
            if (element.ValueKind != JsonValueKind.Object || index < 0 || index >= element.GetPropertyCount())
            {
                return string.Empty;
            }

            JsonProperty member = IsLarge(element.GetPropertyCount())
                ? (_members ??= [.. element.EnumerateObject()])[index]
                : element.EnumerateObject().ElementAt((int)index);
            return NameOf(member) ?? string.Empty;
        }

        private bool IsLarge(int children) => json.IsReadOften && children > FewChildren;

        private bool TryGetChild(string step, out JsonElement child)
        {
            child = default;
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    return IsLarge(element.GetPropertyCount())
                        ? (_byName ??= ByName()).TryGetValue(step, out child)
                        : TryGetMember(step, out child);

                case JsonValueKind.Array when TextLibrary.TryGetIndex(step, element.GetArrayLength(), out int index):
                    child = IsLarge(element.GetArrayLength()) ? (_items ??= [.. element.EnumerateArray()])[index] : element[index];
                    return true;

                default:
                    return false;
            }
        }

        private bool TryGetMember(string name, out JsonElement child)
        {
            try
            {
                return element.TryGetProperty(name, out child);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return ByName().TryGetValue(name, out child);
            }
        }

        private Dictionary<string, JsonElement> ByName()
        {
            var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty member in element.EnumerateObject())
            {
                if (NameOf(member) is { } name)
                {
                    members[name] = member.Value;
                }
            }

            return members;
        }
    }
}
