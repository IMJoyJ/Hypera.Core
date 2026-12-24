using System.Collections.Immutable;

namespace Hypera.VirtualFs;

/// <summary>
/// The files in the folders of the scripts, <c>ERB/</c> and <c>ERH/</c>, that are not scripts and that a game is
/// loaded with. The loader reads these and a compiled-only package keeps these, so that the two cannot differ.
/// </summary>
public static class SourceFolderFiles
{
    public const string NamedIndices = ".erd";
    public const string Aliases = ".als";

    public static readonly ImmutableArray<string> DataExtensions = [NamedIndices, Aliases];

    private static readonly ImmutableArray<string> ScriptExtensions = [".erb", ".erh"];

    public static bool IsInSourceFolder(string normalizedPath) =>
        normalizedPath.StartsWith("erb/", StringComparison.OrdinalIgnoreCase)
        || normalizedPath.StartsWith("erh/", StringComparison.OrdinalIgnoreCase);

    public static bool IsDataFile(string normalizedPath) => Has(DataExtensions, normalizedPath);

    /// <summary>
    /// A file that a compiled-only package leaves behind although it is no script: a note, a backup, or something
    /// that the game reads by a path of its own, which the author then has to move elsewhere.
    /// </summary>
    public static bool IsLeftBehind(string normalizedPath) =>
        IsInSourceFolder(normalizedPath)
        && !normalizedPath.EndsWith("/__dir__", StringComparison.Ordinal)
        && !IsDataFile(normalizedPath)
        && !Has(ScriptExtensions, normalizedPath);

    private static bool Has(ImmutableArray<string> extensions, string path)
    {
        ReadOnlySpan<char> extension = VfsPathNormalizer.GetExtension(path);
        foreach (string candidate in extensions)
        {
            if (extension.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
