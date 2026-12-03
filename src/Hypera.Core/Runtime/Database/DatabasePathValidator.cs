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
                throw new UnauthorizedAccessException(
                    $"Control characters or null bytes are forbidden in sandboxed database paths: '{rawPath}'.");
            }
        }

        string trimmed = rawPath.Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException($"Invalid relative database path: '{rawPath}'.", nameof(rawPath));
        }

        if (trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            Path.IsPathRooted(trimmed) ||
            trimmed.IndexOf(':') >= 0)
        {
            throw new UnauthorizedAccessException(
                $"Absolute paths, drive letters, and colon-prefixed paths are forbidden in sandboxed database storage: '{rawPath}'.");
        }

        string[] rawSegments = trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in rawSegments)
        {
            if (segment == "..")
            {
                throw new UnauthorizedAccessException(
                    $"Path traversal is forbidden in sandboxed database storage: '{rawPath}'.");
            }
        }

        string normalized = VfsPathNormalizer.Normalize(trimmed);
        if (normalized.Length == 0)
        {
            throw new ArgumentException($"Invalid relative database path: '{rawPath}'.", nameof(rawPath));
        }

        if (normalized.StartsWith('/') || normalized.IndexOf(':') >= 0)
        {
            throw new UnauthorizedAccessException(
                $"Normalized path is forbidden in sandboxed database storage: '{rawPath}'.");
        }

        foreach (string segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                throw new UnauthorizedAccessException(
                    $"Path traversal is forbidden in sandboxed database storage: '{rawPath}'.");
            }
        }

        return normalized;
    }
}
