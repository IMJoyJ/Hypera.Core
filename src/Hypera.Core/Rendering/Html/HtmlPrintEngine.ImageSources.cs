using System.Text;

namespace Hypera.Rendering;

public static partial class HtmlPrintEngine
{
    /// <summary>
    /// Passes the <c>src</c>, <c>srcb</c> and <c>srcm</c> of every <c>&lt;img&gt;</c> through
    /// <paramref name="resolve"/> and writes changed names back. All other text stays as it is.
    /// </summary>
    internal static string RewriteImageSources(string html, Func<string, string> resolve)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        string[] tokens = TagSplit(html);
        bool changed = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            string tag = tokens[i];
            if (tag.Length > 2 && tag[0] == '<' && tag[^1] == '>' &&
                tag.AsSpan(1).TrimStart().StartsWith("img", StringComparison.OrdinalIgnoreCase))
            {
                tokens[i] = RewriteImageTag(tag, resolve);
                changed |= !ReferenceEquals(tokens[i], tag);
            }
        }

        return changed ? string.Concat(tokens) : html;
    }

    // Reads attributes the way ParseTagHeader does, keeping where each value stands.
    private static string RewriteImageTag(string tag, Func<string, string> resolve)
    {
        int end = tag.Length - 1;
        int i = 1;
        while (i < end && char.IsWhiteSpace(tag[i])) i++;
        while (i < end && !char.IsWhiteSpace(tag[i]) && tag[i] != '/') i++;

        StringBuilder? result = null;
        int copied = 0;
        while (i < end)
        {
            while (i < end && char.IsWhiteSpace(tag[i])) i++;
            int keyStart = i;
            while (i < end && tag[i] != '=' && !char.IsWhiteSpace(tag[i])) i++;
            ReadOnlySpan<char> key = tag.AsSpan(keyStart, i - keyStart);
            bool isSource = key.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("srcb", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("srcm", StringComparison.OrdinalIgnoreCase);
            while (i < end && char.IsWhiteSpace(tag[i])) i++;
            if (i >= end || tag[i] != '=')
            {
                continue;
            }

            i++;
            while (i < end && char.IsWhiteSpace(tag[i])) i++;
            int start;
            int length;
            if (i < end && tag[i] is '\'' or '"')
            {
                char quote = tag[i++];
                start = i;
                while (i < end && tag[i] != quote) i++;
                length = i - start;
                if (i < end) i++;
            }
            else
            {
                start = i;
                while (i < end && !char.IsWhiteSpace(tag[i])) i++;
                length = i - start;
                if (i == end && length > 0 && tag[i - 1] == '/') length--;
            }

            if (!isSource || length == 0)
            {
                continue;
            }

            string name = Unescape(tag.Substring(start, length)).Trim();
            string resolved = resolve(name);
            if (resolved != name)
            {
                result ??= new StringBuilder(tag.Length + 32);
                result.Append(tag, copied, start - copied).Append(Escape(resolved));
                copied = start + length;
            }
        }

        return result is null ? tag : result.Append(tag, copied, tag.Length - copied).ToString();
    }
}
