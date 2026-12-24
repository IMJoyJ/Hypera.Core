using Hypera.Localization;
using System.Text;

namespace Hypera.VirtualFs;

/// <summary>
/// Stateless, cross-platform virtual path normalizer (converts '\' to '/', collapses redundant segments,
/// prevents directory escape above virtual root, and provides case-insensitive comparison).
/// </summary>
public static class VfsPathNormalizer
{
    public const int DefaultMaxArchivePathLength = 1024;

    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Strictly validates a raw archive entry path from a <c>.hep</c> index table, returning the canonical POSIX path
    /// (without trailing slash) and setting <paramref name="isDirectoryMarker"/> when the entry ends with <c>'/'</c>.
    /// Rejects traversal segments (<c>.</c>, <c>..</c>) anywhere in the path, rooted paths, backslashes, drive letters,
    /// NTFS alternate data streams (<c>:</c>), NUL/control characters, trailing dots or spaces on any segment,
    /// empty segments, and paths exceeding <paramref name="maxPathLength"/>.
    /// </summary>
    public static string ValidateStrictArchivePath(
        string? rawPath,
        out bool isDirectoryMarker,
        int maxPathLength = DefaultMaxArchivePathLength)
    {
        if (!TryValidateStrictArchivePath(rawPath, maxPathLength, out string normalized, out isDirectoryMarker, out string? error))
        {
            throw new InvalidDataException(error);
        }

        return normalized;
    }

    /// <summary>
    /// Non-throwing strict archive path validator for <c>.hep</c> index tables.
    /// </summary>
    public static bool TryValidateStrictArchivePath(
        string? rawPath,
        int maxPathLength,
        out string normalizedPath,
        out bool isDirectoryMarker,
        out string? error)
    {
        normalizedPath = string.Empty;
        isDirectoryMarker = false;
        error = null;

        if (string.IsNullOrEmpty(rawPath))
        {
            error = "Archive entry path cannot be null or empty.";
            return false;
        }

        if (rawPath.Length > maxPathLength)
        {
            error = $"Archive entry path length {rawPath.Length} exceeds maximum allowed length {maxPathLength}.";
            return false;
        }

        if (char.IsWhiteSpace(rawPath[0]) || char.IsWhiteSpace(rawPath[^1]))
        {
            error = $"Archive entry path '{rawPath}' contains leading or trailing whitespace.";
            return false;
        }

        if (rawPath[0] is '/' or '\\')
        {
            error = $"Archive entry path '{rawPath}' must not be rooted.";
            return false;
        }

        for (int i = 0; i < rawPath.Length; i++)
        {
            char c = rawPath[i];
            if (c == '\0' || char.IsControl(c))
            {
                error = $"Archive entry path '{FormatPathForDiagnostic(rawPath)}' contains illegal control character U+{(int)c:X4} at index {i}.";
                return false;
            }

            if (c == ':')
            {
                error = $"Archive entry path '{rawPath}' contains illegal ':' character (drive letter or ADS).";
                return false;
            }

            if (c == '\\')
            {
                error = $"Archive entry path '{rawPath}' contains non-canonical backslash separator.";
                return false;
            }
        }

        ReadOnlySpan<char> body = rawPath.AsSpan();
        if (body[^1] == '/')
        {
            isDirectoryMarker = true;
            body = body[..^1];
            if (body.IsEmpty)
            {
                error = "Archive directory marker path cannot be empty.";
                return false;
            }
        }

        int segStart = 0;
        for (int i = 0; i <= body.Length; i++)
        {
            if (i == body.Length || body[i] == '/')
            {
                ReadOnlySpan<char> seg = body.Slice(segStart, i - segStart);
                if (seg.IsEmpty)
                {
                    error = $"Archive entry path '{rawPath}' contains an empty path segment.";
                    return false;
                }

                if (seg.SequenceEqual(".") || seg.SequenceEqual(".."))
                {
                    error = $"Archive entry path '{rawPath}' contains forbidden traversal segment '{seg}'.";
                    return false;
                }

                char lastChar = seg[^1];
                if (lastChar is '.' or ' ')
                {
                    error = $"Archive entry path '{rawPath}' contains segment '{seg}' ending with a trailing dot or space.";
                    return false;
                }

                segStart = i + 1;
            }
        }

        normalizedPath = isDirectoryMarker ? rawPath[..^1] : rawPath;
        return true;
    }

    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string unified = path.Replace('\\', '/').Trim();
        string[] rawSegments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            return string.Empty;
        }

        var stack = new List<string>(rawSegments.Length);
        foreach (string segment in rawSegments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count == 0)
                {
                    throw new InvalidOperationException(EngineText.Of("diag.runtime.path_outside_root", path));
                }

                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(segment);
        }

        return stack.Count == 0 ? string.Empty : string.Join('/', stack);
    }

    public static string Combine(string? basePath, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return Normalize(relativePath);
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return Normalize(basePath);
        }

        return Normalize($"{basePath}/{relativePath}");
    }

    public static bool EqualsIgnoreCase(string? left, string? right) =>
        Comparer.Equals(Normalize(left), Normalize(right));

    public static string GetDirectoryName(string? path)
    {
        string normalized = Normalize(path);
        int lastSlash = normalized.LastIndexOf('/');
        return lastSlash < 0 ? string.Empty : normalized[..lastSlash];
    }

    public static string GetFileName(string? path)
    {
        string normalized = Normalize(path);
        int lastSlash = normalized.LastIndexOf('/');
        return lastSlash < 0 ? normalized : normalized[(lastSlash + 1)..];
    }

    public static string GetExtension(string? path)
    {
        string fileName = GetFileName(path);
        int lastDot = fileName.LastIndexOf('.');
        return lastDot < 0 ? string.Empty : fileName[lastDot..];
    }

    private static string FormatPathForDiagnostic(string rawPath)
    {
        var sb = new StringBuilder(rawPath.Length + 8);
        foreach (char c in rawPath)
        {
            if (c == '\0' || char.IsControl(c))
            {
                sb.Append($"\\u{(int)c:X4}");
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
