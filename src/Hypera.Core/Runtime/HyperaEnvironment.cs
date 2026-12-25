namespace Hypera.Runtime;

/// <summary>What a script can learn about the host that runs it, through the <c>HPR_ENV_*</c> variables.</summary>
/// <param name="Host"><c>desktop</c>, <c>server</c>, <c>browser</c>, <c>libretro</c>, <c>mobile</c>, <c>cli</c> or <c>tool</c>; empty when the host does not say.</param>
/// <param name="PluginsAllowed">The host allows plugins.</param>
/// <param name="NetworkAllowed">The host grants network access. A game that is loaded with a network for plugins says so by itself.</param>
public sealed record HyperaEnvironment(string Host = "", bool PluginsAllowed = false, bool NetworkAllowed = false)
{
    public static HyperaEnvironment Unknown { get; } = new();
}
