using System.Globalization;

namespace Hypera.VirtualFs;

/// <summary>The build time a packing tool records in a package.</summary>
public static class HepBuildTime
{
    /// <summary>The variable that reproducible builds set, in seconds since 1970.</summary>
    public const string EnvironmentVariable = "SOURCE_DATE_EPOCH";

    /// <summary>
    /// Takes <paramref name="given"/>, or else <c>SOURCE_DATE_EPOCH</c>. A time is ISO 8601 or seconds since 1970;
    /// one without a zone is UTC. With neither, <paramref name="time"/> is null and no time is recorded.
    /// </summary>
    /// <returns>False when the one that is set is not a time.</returns>
    public static bool TryResolve(string? given, out DateTimeOffset? time)
    {
        time = null;
        string? text = given ?? Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrEmpty(text))
        {
            return given is null;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds))
        {
            if (seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            {
                return false;
            }

            time = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }

        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed))
        {
            return false;
        }

        time = parsed;
        return true;
    }
}
