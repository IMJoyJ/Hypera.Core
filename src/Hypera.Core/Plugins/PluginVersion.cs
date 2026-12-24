using System.Globalization;

namespace Hypera.Plugins;

/// <summary>A plugin's <c>major.minor.patch</c> version, ordered by number.</summary>
public readonly record struct PluginVersion(int Major, int Minor, int Patch) : IComparable<PluginVersion>
{
    public int CompareTo(PluginVersion other) =>
        (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    public static bool TryParse(string? text, out PluginVersion version)
    {
        version = default;
        Span<int> parts = stackalloc int[3];
        if (!TryParseNumbers(text, parts))
        {
            return false;
        }

        version = new(parts[0], parts[1], parts[2]);
        return true;
    }

    /// <summary>Exactly <c>parts.Length</c> dot-separated runs of ASCII digits.</summary>
    internal static bool TryParseNumbers(string? text, Span<int> parts)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 32)
        {
            return false;
        }

        string[] items = text.Split('.');
        if (items.Length != parts.Length)
        {
            return false;
        }

        for (int i = 0; i < items.Length; i++)
        {
            if (!int.TryParse(items[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i]))
            {
                return false;
            }
        }

        return true;
    }
}
