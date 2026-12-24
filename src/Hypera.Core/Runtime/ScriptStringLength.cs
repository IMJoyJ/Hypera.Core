using Hypera.Compiler;

namespace Hypera.Runtime;

/// <summary>An absurd size is an ordinary script error, raised before the memory is asked for.</summary>
internal static class ScriptStringLength
{
    public static int Require(int unit, long times)
    {
        if (times > CompileLimits.MaxScriptStringLength / Math.Max(1, unit))
        {
            throw new InvalidOperationException(
                $"A text of more than {CompileLimits.MaxScriptStringLength} characters was asked for.");
        }

        return (int)(unit * Math.Max(0, times));
    }
}
