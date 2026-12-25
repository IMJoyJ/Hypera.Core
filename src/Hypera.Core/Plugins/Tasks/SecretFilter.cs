using System.Text;
using System.Text.Json;

namespace Hypera.Plugins;

internal sealed class SecretFilter
{
    private const int ShortestSecret = 4;
    private const string Mask = "***";

    private readonly HashSet<string> _secrets = new(StringComparer.OrdinalIgnoreCase);
    private string _held = string.Empty;
    private int _masked;

    public void Add(string secret)
    {
        if (secret.Length >= ShortestSecret)
        {
            _secrets.UnionWith(
            [
                secret, Uri.EscapeDataString(secret), JsonEncodedText.Encode(secret).ToString(), secret.Replace("/", "\\/", StringComparison.Ordinal),
            ]);
        }
    }

    public string Clean(string text)
    {
        int masked = 0;
        return MaskUpTo(text, text.Length, ref masked);
    }

    public byte[] Clean(byte[] bytes)
    {
        if (_secrets.Count == 0)
        {
            return bytes;
        }

        byte[] original = [.. bytes];
        foreach (string secret in _secrets)
        {
            byte[] pattern = Encoding.UTF8.GetBytes(secret);
            for (int at = 0; original.AsSpan(at).IndexOf(pattern) is >= 0 and var next; at += next + 1)
            {
                bytes.AsSpan(at + next, pattern.Length).Fill((byte)'*');
            }
        }

        return bytes;
    }

    public string Push(string text)
    {
        string all = _held + text;
        int keep = _secrets.Count == 0 ? 0 : _secrets.Max(secret => BeginningAtTheEnd(all, secret));
        string ready = MaskUpTo(all, all.Length - keep, ref _masked);
        _held = all[(all.Length - keep)..];
        return ready;
    }

    public string Flush()
    {
        string rest = MaskUpTo(_held, _held.Length, ref _masked);
        _held = string.Empty;
        _masked = 0;
        return rest;
    }

    private string MaskUpTo(string text, int end, ref int masked)
    {
        var found = new List<(int Start, int End)>();
        foreach (string secret in _secrets)
        {
            const StringComparison AnyCase = StringComparison.OrdinalIgnoreCase;
            for (int at = text.IndexOf(secret, AnyCase); at >= 0; at = text.IndexOf(secret, at + 1, AnyCase))
            {
                found.Add((at, at + secret.Length));
            }
        }

        found.Sort();
        var clean = new StringBuilder();
        int reach = masked;
        foreach ((int start, int stop) in found)
        {
            if (start >= end)
            {
                break;
            }

            if (start >= reach)
            {
                clean.Append(text, reach, start - reach).Append(Mask);
            }

            reach = Math.Max(reach, stop);
        }

        if (reach < end)
        {
            clean.Append(text, reach, end - reach);
        }

        masked = Math.Max(0, reach - end);
        return clean.ToString();
    }

    private static int BeginningAtTheEnd(string text, string secret)
    {
        for (int length = Math.Min(text.Length, secret.Length - 1); length > 0; length--)
        {
            if (text.AsSpan(text.Length - length).Equals(secret.AsSpan(0, length), StringComparison.OrdinalIgnoreCase))
            {
                return length;
            }
        }

        return 0;
    }
}
