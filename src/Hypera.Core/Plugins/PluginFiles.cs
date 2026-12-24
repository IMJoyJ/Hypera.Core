using System.Text;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

/// <summary>Bounded reading of plugin files. The limits apply to folders on disk, folders in a package and <c>.hpx</c> files.</summary>
internal static class PluginLimits
{
    public const int MaxSourceFiles = 512;
    public const int MaxFolderEntries = 4096;
    public const int MaxFolderDepth = 8;
    public const long MaxSourceBytes = 16L * 1024 * 1024;
    public const int MaxBytecodeBytes = 32 * 1024 * 1024;
    public const int MaxPackageBytes = 32 * 1024 * 1024;

    /// <returns>The whole stream, or <see langword="null"/> when it is longer than <paramref name="maxBytes"/>.</returns>
    public static byte[]? ReadBounded(Stream stream, long maxBytes)
    {
        using var output = new MemoryStream();
        byte[] chunk = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
            {
                return null;
            }

            output.Write(chunk, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>
    /// The scripts under <c>ERB/</c> are all the compiler sees of a plugin folder. Whatever else lies in it, such
    /// as a header for game authors, is not part of the plugin.
    /// </summary>
    public static bool IsScriptPath(string path) =>
        path.StartsWith("ERB/", StringComparison.OrdinalIgnoreCase)
        && (path.EndsWith(".erb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".erh", StringComparison.OrdinalIgnoreCase));
}

/// <summary>The files of one plugin folder, held in memory.</summary>
internal sealed class PluginFiles : IVirtualFileSystem
{
    private readonly SortedDictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    private long _totalBytes;

    public string RootDescription { get; init; } = "plugin";

    public bool TryAdd(string path, byte[] data)
    {
        _totalBytes += data.Length;
        return _files.Count <= PluginLimits.MaxSourceFiles
            && _totalBytes <= PluginLimits.MaxSourceBytes
            && _files.TryAdd(path, data);
    }

    public bool FileExists(string virtualPath) => _files.ContainsKey(VfsPathNormalizer.Normalize(virtualPath));

    public bool DirectoryExists(string virtualPath)
    {
        string prefix = VfsPathNormalizer.Normalize(virtualPath);
        return prefix.Length == 0 || _files.Keys.Any(k => k.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase));
    }

    public Stream OpenRead(string virtualPath) => new MemoryStream(ReadAllBytes(virtualPath), writable: false);

    public byte[] ReadAllBytes(string virtualPath) =>
        _files.TryGetValue(VfsPathNormalizer.Normalize(virtualPath), out byte[]? data)
            ? data
            : throw new FileNotFoundException("Virtual file not found.", virtualPath);

    public string ReadAllText(string virtualPath, Encoding? overrideEncoding = null)
    {
        byte[] data = ReadAllBytes(virtualPath);
        return overrideEncoding?.GetString(data) ?? EncodingDetector.Default.Decode(data, out _);
    }

    public IEnumerable<string> EnumerateFiles(string directoryVirtualPath = "", string searchPattern = "*", bool recursive = true)
    {
        string directory = VfsPathNormalizer.Normalize(directoryVirtualPath);
        string prefix = directory.Length == 0 ? string.Empty : directory + "/";
        return _files.Keys.Where(k =>
            k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (recursive || k.IndexOf('/', prefix.Length) < 0)
            && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(searchPattern, VfsPathNormalizer.GetFileName(k)));
    }

    public void Dispose()
    {
    }
}
