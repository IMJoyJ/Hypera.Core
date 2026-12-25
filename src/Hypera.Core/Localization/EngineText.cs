using System.Collections.Immutable;
using System.Globalization;
using Hypera.Bytecode;
using Hypera.Plugins;

namespace Hypera.Localization;

/// <summary>
/// What the engine says while a game runs, in the language of the user of the engine that runs on this thread. An
/// engine enters its language for the time of a call, so that code without a reference to it, such as a variable
/// store, speaks it too.
/// </summary>
internal static class EngineText
{
    [ThreadStatic]
    private static string? _language;

    [ThreadStatic]
    private static int _depth;

    [ThreadStatic]
    private static ImmutableArray<PluginUnit> _plugins;

    /// <summary>Whether a running engine is what speaks on this thread.</summary>
    public static bool IsRunning => _depth > 0;

    /// <summary>Null stands for the default of the program, <see cref="HyperaLocalizer.CurrentLocale"/>.</summary>
    public static string? Language => _language;

    /// <param name="language">The language to speak; null for the default of the program.</param>
    /// <param name="module">The code that runs, for the plugins whose names it holds.</param>
    public static Scope Use(string? language, BytecodeModule? module = null)
    {
        var scope = new Scope(_language, _plugins);
        _language = language;
        _plugins = module?.Linked?.Units ?? (_depth > 0 ? _plugins : default);
        _depth++;
        return scope;
    }

    /// <summary>
    /// A text as a person reads it. A linked module stores what a plugin owns with the plugin's id or state, as in
    /// <c>state!NAME</c> or <c>ARG@id!NAME</c>, and that is not what the script calls it.
    /// </summary>
    public static string Shown(string text)
    {
        if (!_plugins.IsDefaultOrEmpty && text.Contains('!', StringComparison.Ordinal))
        {
            foreach (PluginUnit plugin in _plugins)
            {
                text = text
                    .Replace(plugin.LinkedName(string.Empty), string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Replace(plugin.StateName(string.Empty), string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        return text;
    }

    public static string Of(string key, params ReadOnlySpan<object?> args)
    {
        var texts = new string[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            texts[i] = Shown(Convert.ToString(args[i], CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return HyperaLocalizer.Default.Format(key, _language, fallbackTemplate: null, texts);
    }

    internal readonly ref struct Scope(string? previous, ImmutableArray<PluginUnit> previousPlugins)
    {
        public void Dispose()
        {
            _language = previous;
            _plugins = previousPlugins;
            _depth--;
        }
    }
}
