using Hypera.Localization;

namespace Hypera.Runtime;

/// <summary>
/// A fault in the code of a plugin. The message is that of the fault itself, the inner exception, followed by the
/// plugin, its file and its line, so that whoever shows the message shows where to look.
/// </summary>
public sealed class PluginFaultException : InvalidOperationException
{
    internal PluginFaultException(Exception fault, string pluginId, string pluginVersion, string file, long line)
        : base(EngineText.Of("diag.runtime.plugin_fault", fault.Message, pluginId, pluginVersion, file, line), fault)
    {
        PluginId = pluginId;
        PluginVersion = pluginVersion;
        File = file;
        Line = line;
    }

    public string PluginId { get; }
    public string PluginVersion { get; }

    /// <summary>The script file inside the plugin; empty when the code carries no source positions.</summary>
    public string File { get; }

    public long Line { get; }
}
