using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Data;

namespace Hypera.Persistence;

/// <summary>
/// Deterministic identity &amp; path-confinement helpers for Hypera save states:
/// <list type="bullet">
/// <item>SHA-256 game fingerprint over the loaded <c>.heb</c> bytes (strict PC/slot safety).</item>
/// <item>Filesystem-safe per-game isolation key derived from <see cref="GameBaseData"/> (<c>GAMEBASE</c> code + title + hash).</item>
/// </list>
/// </summary>
public static class SaveStateGameIdentity
{
    private const int MaxSlugLength = 32;
    private const int MaxGameKeyLength = 96;

    private static readonly HashSet<string> s_windowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Returns the deterministic lowercase 64-char SHA-256 hex fingerprint of <paramref name="module"/>: the hash
    /// of the <c>.heb</c> bytes it was loaded from, or for a module compiled in memory, of
    /// <see cref="BytecodeSerializer.Serialize(BytecodeModule, Stream)"/> output.
    /// </summary>
    public static string ComputeModuleFingerprint(BytecodeModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module.Linked is not null)
        {
            throw new InvalidOperationException("A linked module has no fingerprint; take the one of the game's own module.");
        }

        return module.GameFingerprint;
    }

    internal static string HashSerialized(BytecodeModule module)
    {
        using var shaStream = new Sha256WriteStream();
        BytecodeSerializer.SerializeUnchecked(module, shaStream);
        return shaStream.CompleteHexLower();
    }

    /// <summary>
    /// Computes a deterministic, cross-platform filesystem-safe isolation key derived from
    /// <see cref="GameBaseData.Code"/>, <see cref="GameBaseData.Title"/>, and a short SHA-256 suffix.
    /// When both code and title are unset (e.g. synthetic test games without <c>GameBase.csv</c>),
    /// <paramref name="fallbackModuleFingerprint"/> is mixed into the hash so distinct untitled games stay isolated.
    /// </summary>
    public static string ComputeGameKey(GameBaseData? gameBase, string? fallbackModuleFingerprint = null)
    {
        long code = gameBase?.Code ?? 0L;
        string title = (gameBase?.Title ?? string.Empty).Trim();

        string hashInput = code == 0L && title.Length == 0 && !string.IsNullOrEmpty(fallbackModuleFingerprint)
            ? $"0\0\0{fallbackModuleFingerprint}"
            : $"{code}\0{title}";

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(hashInput));
        string shortHash = Convert.ToHexStringLower(hash.AsSpan(0, 6)); // 12 hex chars

        string slug = BuildAsciiSlug(title);
        string codePart = code < 0
            ? $"n{unchecked((ulong)(-code))}"
            : code.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return slug.Length > 0
            ? $"g{codePart}_{slug}_{shortHash}"
            : $"g{codePart}_{shortHash}";
    }

    /// <summary>
    /// Validates and sanitizes an externally supplied <paramref name="gameKey"/> into a strictly confined single
    /// cross-platform directory segment (ASCII <c>[a-zA-Z0-9_-]</c>, non-empty, never a path traversal or Windows device name).
    /// Throws <see cref="ArgumentException"/> for empty keys and <see cref="UnauthorizedAccessException"/> for path traversal attempts.
    /// </summary>
    public static string SanitizeGameKeyForPath(string gameKey)
    {
        if (string.IsNullOrWhiteSpace(gameKey))
        {
            throw new ArgumentException("GameKey cannot be null or whitespace.", nameof(gameKey));
        }

        string trimmed = gameKey.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':') ||
            trimmed.Contains('\0'))
        {
            throw new UnauthorizedAccessException($"GameKey '{gameKey}' contains forbidden path characters.");
        }

        var sb = new StringBuilder(Math.Min(trimmed.Length, MaxGameKeyLength));
        bool lastUnderscore = false;
        for (int i = 0; i < trimmed.Length && sb.Length < MaxGameKeyLength; i++)
        {
            char c = trimmed[i];
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-')
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (c == '_')
            {
                if (!lastUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    lastUnderscore = true;
                }
            }
            else if (!char.IsControl(c))
            {
                if (!lastUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    lastUnderscore = true;
                }
            }
        }

        while (sb.Length > 0 && sb[^1] is '_' or '-' or '.')
        {
            sb.Length--;
        }

        string sanitized = sb.ToString();
        bool needsHashSuffix = sanitized.Length == 0 ||
                               !string.Equals(sanitized, trimmed, StringComparison.Ordinal) ||
                               s_windowsReservedNames.Contains(sanitized);

        if (needsHashSuffix)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
            string suffix = Convert.ToHexStringLower(hash.AsSpan(0, 6));
            if (sanitized.Length == 0 || s_windowsReservedNames.Contains(sanitized))
            {
                sanitized = $"game_{suffix}";
            }
            else
            {
                int prefixMax = Math.Max(1, MaxGameKeyLength - suffix.Length - 1);
                if (sanitized.Length > prefixMax)
                {
                    sanitized = sanitized[..prefixMax].TrimEnd('_', '-');
                }

                sanitized = $"{sanitized}_{suffix}";
            }
        }

        if (s_windowsReservedNames.Contains(sanitized))
        {
            sanitized = "g_" + sanitized;
        }

        return sanitized;
    }

    private static string BuildAsciiSlug(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(text.Length, MaxSlugLength));
        bool lastSep = false;
        for (int i = 0; i < text.Length && sb.Length < MaxSlugLength; i++)
        {
            char c = text[i];
            if (c >= 'A' && c <= 'Z')
            {
                sb.Append((char)(c + ('a' - 'A')));
                lastSep = false;
            }
            else if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
                lastSep = false;
            }
            else if (sb.Length > 0 && !lastSep)
            {
                sb.Append('_');
                lastSep = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '_')
        {
            sb.Length--;
        }

        string slug = sb.ToString();
        return s_windowsReservedNames.Contains(slug) ? string.Empty : slug;
    }

    private sealed class Sha256WriteStream : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            _hash.AppendData(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) =>
            _hash.AppendData(buffer);

        public override void WriteByte(byte value)
        {
            Span<byte> b = [value];
            _hash.AppendData(b);
        }

        public string CompleteHexLower()
        {
            Span<byte> digest = stackalloc byte[32];
            _hash.GetHashAndReset(digest);
            return Convert.ToHexStringLower(digest);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
