using System.Collections.Frozen;

namespace Hypera.Bytecode;

/// <summary>
/// Engine capabilities that a <c>.heb</c> file can require in its <c>FEAT</c> section.
/// </summary>
/// <remarks>
/// Everything in the engine when HEB v5 is finalised is the baseline and is not listed. Instructions, built-in
/// functions, opcodes and built-in variables added later each belong to a name that is added here and never removed.
/// </remarks>
internal static class BytecodeFeatures
{
    public const string PluginWraps = "plugin-wraps";
    public const string PluginTasks = "plugin-tasks";
    public const string PluginConfig = "plugin-config";
    public const string TextLibrary = "text-library";
    public const string PrintStream = "print-stream";
    public const string AudioData = "audio-data";

    public static FrozenSet<string> Supported { get; } =
        new[] { PluginWraps, PluginTasks, PluginConfig, TextLibrary, PrintStream, AudioData }.ToFrozenSet(StringComparer.Ordinal);
}
