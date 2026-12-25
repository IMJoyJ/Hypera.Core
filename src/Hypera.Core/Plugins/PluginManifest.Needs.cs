using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Hypera.Plugins;

public sealed partial record PluginManifest
{
    private const int MaxHosts = 64;
    private const int MaxConfigFields = 128;
    private const int MaxChoices = 64;
    private const int MaxDescriptionLength = 512;
    private const int MaxLanguages = 32;
    private const string ConfigPrefix = "config:";

    public PluginNeeds Needs { get; init; } = PluginNeeds.None;

    public ImmutableArray<PluginConfigField> Config { get; init; } = [];

    private sealed partial class Reader
    {
        private bool _isConfigIncomplete;

        private static readonly Dictionary<string, PluginConfigKind> ConfigKinds = new(StringComparer.Ordinal)
        {
            ["int"] = PluginConfigKind.Integer,
            ["bool"] = PluginConfigKind.Boolean,
            ["string"] = PluginConfigKind.String,
            ["color"] = PluginConfigKind.Color,
            ["enum"] = PluginConfigKind.Enum,
            ["secret"] = PluginConfigKind.Secret,
        };

        private PluginNeeds ReadNeeds(Dictionary<string, JsonElement> fields, ImmutableArray<PluginConfigField> config)
        {
            if (!fields.TryGetValue("capabilities", out JsonElement element))
            {
                return PluginNeeds.None;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                TypeError("capabilities", "Object", "an object");
                return PluginNeeds.None;
            }

            Dictionary<string, JsonElement> own = Fields(element, "capabilities.", "network", "storage");
            return new PluginNeeds
            {
                Network = ReadHosts(own, "network", "capabilities.network", config),
                Storage = Flag(own, "storage", "capabilities.storage"),
            };
        }

        private ImmutableArray<PluginConfigField> ReadConfig(Dictionary<string, JsonElement> fields)
        {
            if (!fields.TryGetValue("config", out JsonElement array))
            {
                return [];
            }

            if (!IsArray(array, "config", MaxConfigFields))
            {
                _isConfigIncomplete = true;
                return [];
            }

            var result = ImmutableArray.CreateBuilder<PluginConfigField>();
            var hosts = new List<(int Index, Dictionary<string, JsonElement> Fields, string Field)>();
            int index = 0;
            foreach (JsonElement element in array.EnumerateArray())
            {
                string field = string.Create(CultureInfo.InvariantCulture, $"config[{index++}]");
                if (element.ValueKind != JsonValueKind.Object)
                {
                    TypeError(field, "Object", "an object");
                    _isConfigIncomplete = true;
                    continue;
                }

                Dictionary<string, JsonElement> own = Fields(
                    element, field + ".", "key", "type", "label", "description", "default", "min", "max", "step", "maxLength", "values", "hosts");
                if (ReadConfigField(own, field) is not { } entry)
                {
                    _isConfigIncomplete = true;
                    continue;
                }

                if (result.Any(f => f.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    Error("HPX1017", "Field '{0}': '{1}' is listed twice.", field + ".key", entry.Key);
                }

                if (own.ContainsKey("hosts"))
                {
                    hosts.Add((result.Count, own, field + ".hosts"));
                }

                result.Add(entry);
            }

            foreach ((int at, Dictionary<string, JsonElement> own, string field) in hosts)
            {
                result[at] = result[at] with { Hosts = ReadHosts(own, "hosts", field, result.ToImmutable()) };
            }

            return result.ToImmutable();
        }

        private PluginConfigField? ReadConfigField(Dictionary<string, JsonElement> own, string field)
        {
            string? key = String(own, "key", field + ".key", required: true, MaxNameLength);
            if (key is not null && !IsIdentifier(key))
            {
                Error("HPX1011", "Field '{0}': '{1}' is not a valid name.", field + ".key", key);
            }

            string? type = String(own, "type", field + ".type", required: true, MaxNameLength);
            if (type is null || key is null)
            {
                return null;
            }

            if (!ConfigKinds.TryGetValue(type, out PluginConfigKind kind))
            {
                Error("HPX1025", "Field '{0}' must be int, bool, string, color, enum or secret, not '{1}'.", field + ".type", type);
                return null;
            }

            foreach ((string name, PluginConfigKind only) in new[]
            {
                ("min", PluginConfigKind.Integer), ("max", PluginConfigKind.Integer), ("step", PluginConfigKind.Integer),
                ("maxLength", PluginConfigKind.String), ("values", PluginConfigKind.Enum), ("hosts", PluginConfigKind.Secret),
            })
            {
                if (kind != only && own.ContainsKey(name))
                {
                    Error("HPX1026", "Field '{0}' only belongs to a setting of the type {1}.", field + "." + name, ConfigKinds.First(k => k.Value == only).Key);
                }
            }

            long step = Number(own, "step", field + ".step") ?? 1;
            if (kind == PluginConfigKind.Integer && step < 1)
            {
                Error("HPX1027", "Field '{0}': '{1}' does not fit the setting.", field + ".step", step.ToString(CultureInfo.InvariantCulture));
            }

            long maxLength = Number(own, "maxLength", field + ".maxLength") ?? PluginConfigField.LongestString;
            if (kind == PluginConfigKind.String && maxLength is < 1 or > PluginConfigField.LongestString)
            {
                Error("HPX1027", "Field '{0}': '{1}' does not fit the setting.", field + ".maxLength", maxLength.ToString(CultureInfo.InvariantCulture));
                return null;
            }

            ImmutableArray<PluginConfigChoice> choices = kind == PluginConfigKind.Enum ? ReadChoices(own, field + ".values") : [];
            if (choices.IsDefault)
            {
                return null;
            }

            var entry = new PluginConfigField(key, kind)
            {
                Label = Text(own, "label", field + ".label", MaxLabelLength),
                Description = Text(own, "description", field + ".description", MaxDescriptionLength),
                Minimum = Number(own, "min", field + ".min") ?? long.MinValue,
                Maximum = Number(own, "max", field + ".max") ?? long.MaxValue,
                Step = step,
                MaxLength = (int)Math.Clamp(maxLength, 1, PluginConfigField.LongestString),
                Choices = choices,
            };
            if (entry.Minimum > entry.Maximum)
            {
                Error("HPX1027", "Field '{0}': '{1}' does not fit the setting.", field + ".max", entry.Maximum.ToString(CultureInfo.InvariantCulture));
                return null;
            }

            return ReadDefault(own, entry, field + ".default") is { } value ? entry with { Default = value } : null;
        }

        private string? ReadDefault(Dictionary<string, JsonElement> own, PluginConfigField entry, string field)
        {
            if (entry.Kind == PluginConfigKind.Secret)
            {
                if (own.ContainsKey("default"))
                {
                    Error("HPX1028", "Field '{0}': a secret has no default. Only the player enters it.", field);
                }

                return string.Empty;
            }

            if (!own.TryGetValue("default", out JsonElement element))
            {
                switch (entry.Kind)
                {
                    case PluginConfigKind.Integer:
                        return Math.Clamp(0, entry.Minimum, entry.Maximum).ToString(CultureInfo.InvariantCulture);
                    case PluginConfigKind.Boolean:
                        return "0";
                    case PluginConfigKind.String:
                        return string.Empty;
                    default:
                        Error("HPX1002", "Required field '{0}' is missing.", field);
                        return null;
                }
            }

            bool fits = entry.Kind switch
            {
                PluginConfigKind.Integer => element.ValueKind == JsonValueKind.Number,
                PluginConfigKind.Boolean => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => element.ValueKind == JsonValueKind.String,
            };
            if (fits && entry.TryNormalize(element.ToString(), out string? value))
            {
                return value;
            }

            Error("HPX1027", "Field '{0}': '{1}' does not fit the setting.", field, PluginProblems.Shorten(element.ToString()));
            return null;
        }

        private ImmutableArray<PluginConfigChoice> ReadChoices(Dictionary<string, JsonElement> own, string field)
        {
            if (Require(own, "values", field) is not { } array || !IsArray(array, field, MaxChoices))
            {
                return default;
            }

            if (array.GetArrayLength() == 0)
            {
                Error("HPX1027", "Field '{0}': '{1}' does not fit the setting.", field, "[]");
                return default;
            }

            var result = ImmutableArray.CreateBuilder<PluginConfigChoice>();
            int index = 0;
            foreach (JsonElement element in array.EnumerateArray())
            {
                string at = string.Create(CultureInfo.InvariantCulture, $"{field}[{index++}]");
                if (element.ValueKind != JsonValueKind.Object)
                {
                    TypeError(at, "Object", "an object");
                    continue;
                }

                Dictionary<string, JsonElement> choice = Fields(element, at + ".", "value", "label");
                if (String(choice, "value", at + ".value", required: true, MaxNameLength) is not { } value)
                {
                    continue;
                }

                if (result.Any(c => c.Value == value))
                {
                    Error("HPX1017", "Field '{0}': '{1}' is listed twice.", at + ".value", value);
                }

                result.Add(new(value) { Label = Text(choice, "label", at + ".label", MaxLabelLength) });
            }

            return result.Count == array.GetArrayLength() ? result.ToImmutable() : default;
        }

        private PluginHosts ReadHosts(
            Dictionary<string, JsonElement> own, string name, string field, IReadOnlyList<PluginConfigField> config)
        {
            if (!own.TryGetValue(name, out JsonElement array) || !IsArray(array, field, MaxHosts))
            {
                return PluginHosts.None;
            }

            var listed = ImmutableArray.CreateBuilder<NetworkPattern>();
            var fromConfig = ImmutableArray.CreateBuilder<string>();
            int index = 0;
            foreach (JsonElement element in array.EnumerateArray())
            {
                string at = string.Create(CultureInfo.InvariantCulture, $"{field}[{index++}]");
                if (element.ValueKind != JsonValueKind.String)
                {
                    TypeError(at, "String", "a string");
                    continue;
                }

                string text = element.GetString()!;
                if (text.StartsWith(ConfigPrefix, StringComparison.Ordinal))
                {
                    string key = text[ConfigPrefix.Length..];
                    if (config.Any(f => f.Key == key && f.Kind == PluginConfigKind.String))
                    {
                        fromConfig.Add(key);
                    }
                    else if (!_isConfigIncomplete)
                    {
                        Error("HPX1029", "Field '{0}': 'config' has no setting '{1}' of the type string.", at, PluginProblems.Shorten(key));
                    }
                }
                else if (NetworkPattern.TryParse(text, out NetworkPattern? pattern))
                {
                    listed.Add(pattern);
                }
                else
                {
                    Error("HPX1024", "Field '{0}': '{1}' is not a host. Write api.example.com, *.example.com, https://host:port, or config: and the key of a string setting.", at, PluginProblems.Shorten(text));
                }
            }

            return new() { Listed = listed.ToImmutable(), FromConfig = fromConfig.ToImmutable() };
        }

        private PluginText? Text(Dictionary<string, JsonElement> own, string name, string field, int maxLength)
        {
            if (!own.TryGetValue(name, out JsonElement element))
            {
                return null;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                return Shown(element, field, maxLength) is { } text ? new([new("en", text)]) : null;
            }

            var texts = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
            foreach (JsonProperty property in element.EnumerateObject())
            {
                string at = field + "." + PluginProblems.Shorten(property.Name);
                if (!IsLanguage(property.Name) || texts.Count == MaxLanguages || texts.Any(t => t.Key == property.Name))
                {
                    Error("HPX1030", "Field '{0}': '{1}' is not a language such as en, ja or zh-CN, or is there twice.", at, PluginProblems.Shorten(property.Name));
                }
                else if (Shown(property.Value, at, maxLength) is { } text)
                {
                    texts.Add(new(property.Name, text));
                }
            }

            return texts.Count == 0 ? null : new(texts.ToImmutable());
        }

        private string? Shown(JsonElement element, string field, int maxLength)
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                TypeError(field, "String", "a string");
                return null;
            }

            string text = element.GetString()!.Trim();
            if (text.Length > 0 && text.EnumerateRunes().Count() <= maxLength && CanBeShown(text))
            {
                return text;
            }

            Error("HPX1008", "Field '{0}' must have 1 to {1} characters and no control or invisible formatting characters.", field, maxLength.ToString(CultureInfo.InvariantCulture));
            return null;
        }

        private static bool IsLanguage([NotNullWhen(true)] string? name) =>
            name is { Length: >= 2 and <= 16 } && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-') && char.IsAsciiLetter(name[0]);

        private long? Number(Dictionary<string, JsonElement> own, string name, string field)
        {
            if (!own.TryGetValue(name, out JsonElement element))
            {
                return null;
            }

            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long number))
            {
                return number;
            }

            TypeError(field, "Integer", "an integer");
            return null;
        }

        private bool Flag(Dictionary<string, JsonElement> own, string name, string field)
        {
            if (!own.TryGetValue(name, out JsonElement element) || element.ValueKind is JsonValueKind.False or JsonValueKind.True)
            {
                return element.ValueKind == JsonValueKind.True;
            }

            TypeError(field, "Boolean", "true or false");
            return false;
        }
    }
}
