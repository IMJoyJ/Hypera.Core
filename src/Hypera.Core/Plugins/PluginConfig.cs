using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Hypera.Compiler;

namespace Hypera.Plugins;

public enum PluginConfigKind : byte
{
    Integer = 0,
    Boolean = 1,
    String = 2,
    Color = 3,
    Enum = 4,
    Secret = 5,
}

public sealed record PluginText(ImmutableArray<KeyValuePair<string, string>> Texts)
{
    public string For(string? language)
    {
        string Primary(string name) => name.Split('-')[0];
        string wanted = language ?? "en";
        return Texts
            .OrderBy(t => t.Key.Equals(wanted, StringComparison.OrdinalIgnoreCase) ? 0
                : t.Key.Equals(Primary(wanted), StringComparison.OrdinalIgnoreCase) ? 1
                : Primary(t.Key).Equals(Primary(wanted), StringComparison.OrdinalIgnoreCase) ? 2
                : t.Key.Equals("en", StringComparison.OrdinalIgnoreCase) ? 3 : 4)
            .First().Value;
    }
}

public sealed record PluginConfigChoice(string Value)
{
    public PluginText? Label { get; init; }
}

public sealed record PluginHosts
{
    public static PluginHosts None { get; } = new();

    public ImmutableArray<NetworkPattern> Listed { get; init; } = [];

    public ImmutableArray<string> FromConfig { get; init; } = [];

    public bool IsEmpty => Listed.IsEmpty && FromConfig.IsEmpty;
}

public sealed record PluginNeeds
{
    public static PluginNeeds None { get; } = new();

    public PluginHosts Network { get; init; } = PluginHosts.None;

    public bool Storage { get; init; }
}

public sealed record PluginConfigField(string Key, PluginConfigKind Kind)
{
    public const int LongestString = 32 * 1024;

    public PluginText? Label { get; init; }

    public PluginText? Description { get; init; }

    public string Default { get; init; } = string.Empty;

    public long Minimum { get; init; } = long.MinValue;

    public long Maximum { get; init; } = long.MaxValue;

    public long Step { get; init; } = 1;

    public int MaxLength { get; init; } = LongestString;

    public ImmutableArray<PluginConfigChoice> Choices { get; init; } = [];

    public PluginHosts Hosts { get; init; } = PluginHosts.None;

    public bool TryNormalize(string text, [NotNullWhen(true)] out string? value)
    {
        ArgumentNullException.ThrowIfNull(text);
        value = Kind switch
        {
            PluginConfigKind.Integer => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number)
                && number >= Minimum && number <= Maximum
                    ? number.ToString(CultureInfo.InvariantCulture)
                    : null,
            PluginConfigKind.Boolean => text.ToLowerInvariant() switch
            {
                "true" or "1" => "1",
                "false" or "0" => "0",
                _ => null,
            },
            PluginConfigKind.Color => text.Length == 7 && text[0] == '#' && text[1..].All(char.IsAsciiHexDigit) ? text.ToUpperInvariant() : null,
            PluginConfigKind.Enum => Choices.Any(c => c.Value == text) ? text : null,
            PluginConfigKind.String => text.Length <= MaxLength && !text.Contains('\0', StringComparison.Ordinal) ? text.ReplaceLineEndings("\n") : null,
            _ => null,
        };
        return value is not null;
    }

    internal bool IsReadWith(BuiltinMethodKind read) => Kind switch
    {
        PluginConfigKind.Enum => true,
        PluginConfigKind.String => read == BuiltinMethodKind.HPR_CFG_GETS,
        _ => read == BuiltinMethodKind.HPR_CFG_GET,
    };

    internal long NumberOf(string value) => Kind switch
    {
        PluginConfigKind.Color => long.Parse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture),
        PluginConfigKind.Enum => Choices.IndexOf(Choices.First(c => c.Value == value)),
        _ => long.Parse(value, CultureInfo.InvariantCulture),
    };
}
