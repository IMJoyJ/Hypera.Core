using Hypera.Localization;
using Hypera.VirtualFs;

namespace Hypera.Runtime.Database;

/// <summary>
/// Strict relative-path sanitizer shared by database XML map loading and file-backed database providers.
/// Rejects rooted/absolute paths, drive letters, colons (including NTFS ADS and URI schemes such as <c>file:</c>),
/// <c>..</c> traversal segments, null bytes, and ASCII/Unicode control characters.
/// </summary>
public static class DatabasePathValidator
{
    public static string ValidateConfinedRelativePath(string rawPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPath);

        for (int i = 0; i < rawPath.Length; i++)
        {
            char c = rawPath[i];
            if (c == '\0' || char.IsControl(c))
            {
                throw new UnauthorizedAccessException(EngineText.Of("diag.runtime.database_path_control", rawPath));
            }
        }

        string trimmed = rawPath.Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException(EngineText.Of("diag.runtime.database_path_invalid", rawPath));
        }

        if (trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            Path.IsPathRooted(trimmed) ||
            trimmed.IndexOf(':') >= 0)
        {
            throw new UnauthorizedAccessException(EngineText.Of("diag.runtime.database_path_absolute", rawPath));
        }

        string[] rawSegments = trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in rawSegments)
        {
            if (segment == "..")
            {
                throw new UnauthorizedAccessException(EngineText.Of("diag.runtime.database_path_traversal", rawPath));
            }
        }

        string normalized = VfsPathNormalizer.Normalize(trimmed);
        if (normalized.Length == 0)
        {
            throw new ArgumentException(EngineText.Of("diag.runtime.database_path_invalid", rawPath));
        }

        if (normalized.StartsWith('/') || normalized.IndexOf(':') >= 0)
        {
            throw new UnauthorizedAccessException(EngineText.Of("diag.runtime.database_path_forbidden", rawPath));
        }

        foreach (string segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                throw new UnauthorizedAccessException(EngineText.Of("diag.runtime.database_path_traversal", rawPath));
            }
        }

        return normalized;
    }
}
