using System.Text.Json.Serialization;

namespace Hypera.Persistence.Replay;

/// <summary>
/// NativeAOT-compatible System.Text.Json source-generated context for <see cref="ReplayHeader"/>.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ReplayHeader))]
[JsonSerializable(typeof(ReplayCompilerSnapshot))]
[JsonSerializable(typeof(ReplayFaultSummary))]
internal sealed partial class ReplayJsonContext : JsonSerializerContext
{
}
