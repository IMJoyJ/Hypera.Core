using Hypera.Compiler;
using Hypera.Localization;
using Hypera.Plugins;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    public PluginConfigValues PluginConfig
    {
        get => _services.AskedConfig;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(value);
            _services.AskedConfig = value;
            RefreshConfig();
        }
    }

    internal PluginConfigValues ConfigInUse => _services.Config;

    internal event Action<PluginConfigValues>? ConfigChanged;

    internal bool TakesConfigFromTape
    {
        get => _services.TakesConfigFromTape;
        set
        {
            _services.TakesConfigFromTape = value;
            _services.ConfigIsOld = true;
            ApplyAskedConfig();
        }
    }

    internal TextLibrary Texts => _services.Texts;

    internal void UseConfig(PluginConfigValues values, Func<string, string, bool> hasSecret)
    {
        PluginConfigValues inUse = Module.Linked is { } linked ? values.Effective(linked.Units, hasSecret) : PluginConfigValues.Empty;
        if (inUse.IsEmpty && _services.Config.IsEmpty)
        {
            return;
        }

        _services.Config = inUse;
        ConfigChanged?.Invoke(inUse);
    }

    internal long ReadConfigNumber(PluginUnit plugin, string key)
    {
        PluginConfigField field = FindConfig(plugin, key, BuiltinMethodKind.HPR_CFG_GET);
        string? value = _services.Config.Find(plugin.Id, key);
        return field.Kind == PluginConfigKind.Secret ? (value == "1" ? 1 : 0) : field.NumberOf(value ?? field.Default);
    }

    internal string ReadConfigText(PluginUnit plugin, string key)
    {
        PluginConfigField field = FindConfig(plugin, key, BuiltinMethodKind.HPR_CFG_GETS);
        return _services.Config.Find(plugin.Id, key) ?? field.Default;
    }

    private static PluginConfigField FindConfig(PluginUnit plugin, string key, BuiltinMethodKind read) =>
        PluginValidator.CheckRead(plugin.Package.Manifest, read, key) is { } problem
            ? throw new InvalidOperationException(EngineText.Of("diag." + problem.Code, [.. problem.Arguments]))
            : plugin.Package.Manifest.Config.First(f => f.Key == key);

    private void RefreshConfig()
    {
        _services.ConfigIsOld = true;
        if (!_services.HasRun)
        {
            ApplyAskedConfig();
        }
    }

    private void ApplyAskedConfig()
    {
        if (!_services.ConfigIsOld || _services.TakesConfigFromTape)
        {
            return;
        }

        _services.ConfigIsOld = false;
        UseConfig(_services.AskedConfig, (plugin, key) => Capabilities.Network?.HasSecret(plugin, key) == true);
    }
}
