using System.Collections.Immutable;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

/// <summary>One place to look for plugins: <c>.hpx</c> files and folders with a <c>plugin.json</c> directly inside.</summary>
public sealed class PluginSource
{
    private PluginSource(string directory, IVirtualFileSystem? vfs)
    {
        Directory = directory;
        Vfs = vfs;
    }

    public string Directory { get; }

    /// <summary>The game package holding the plugins, or <see langword="null"/> for a directory on disk.</summary>
    public IVirtualFileSystem? Vfs { get; }

    /// <summary>Shipped inside a game package: always ordered after installed plugins.</summary>
    public bool IsShipped => Vfs is not null;

    /// <summary>A directory on disk. It need not exist.</summary>
    public static PluginSource FromDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        return new(directory, null);
    }

    public static PluginSource FromPackage(IVirtualFileSystem vfs, string directory = "plugins")
    {
        ArgumentNullException.ThrowIfNull(vfs);
        return new(VfsPathNormalizer.Normalize(directory), vfs);
    }
}

/// <summary>A usable plugin found by a scan.</summary>
public sealed record PluginCandidate(PluginPackage Package, bool IsShipped);

/// <summary>Candidates from ordered sources.</summary>
/// <param name="Plugins">One usable plugin per id, ordered by id.</param>
/// <param name="Broken">Every plugin that could not be used, with its errors.</param>
public sealed record PluginCatalog(ImmutableArray<PluginCandidate> Plugins, ImmutableArray<PluginLoadResult> Broken)
{
    /// <summary>
    /// Looks through <paramref name="sources"/>, most specific first. An id is taken from the first source that
    /// has a usable copy of it, and within one source the highest version wins.
    /// </summary>
    public static PluginCatalog Scan(IEnumerable<PluginSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var found = new SortedDictionary<string, PluginCandidate>(StringComparer.Ordinal);
        var broken = ImmutableArray.CreateBuilder<PluginLoadResult>();
        foreach (PluginSource source in sources)
        {
            var best = new Dictionary<string, PluginPackage>(StringComparer.Ordinal);
            foreach (PluginLoadResult result in Open(source))
            {
                if (result.Package is not { } package)
                {
                    broken.Add(result);
                }
                else if (!best.TryGetValue(package.Id, out PluginPackage? other) || package.Version.CompareTo(other.Version) > 0)
                {
                    best[package.Id] = package;
                }
            }

            foreach (PluginPackage package in best.Values)
            {
                found.TryAdd(package.Id, new PluginCandidate(package, source.IsShipped));
            }
        }

        return new PluginCatalog([.. found.Values], broken.ToImmutable());
    }

    private static IEnumerable<PluginLoadResult> Open(PluginSource source)
    {
        List<string> paths;
        try
        {
            paths = source.Vfs is { } vfs ? FindInPackage(vfs, source.Directory) : FindOnDisk(source.Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Diagnostic problem = PluginProblems.Error("HPX1102", source.Directory, "The plugin cannot be read: {0}", ex.Message);
            return [new PluginLoadResult(source.Directory, null, null, [problem])];
        }

        // Ordinal order, so that two copies of one version resolve the same way on every system.
        return paths.Order(StringComparer.Ordinal).Select(path =>
            source.Vfs is { } vfs ? PluginPackage.Open(vfs, path) : PluginPackage.Open(path));
    }

    private static List<string> FindOnDisk(string directory)
    {
        var result = new List<string>();
        if (!System.IO.Directory.Exists(directory))
        {
            return result;
        }

        foreach (string path in System.IO.Directory.EnumerateDirectories(directory))
        {
            if (!Path.GetFileName(path).StartsWith('.') && File.Exists(Path.Combine(path, PluginManifest.FileName)))
            {
                result.Add(path);
            }
        }

        result.AddRange(System.IO.Directory.EnumerateFiles(directory)
            .Where(static f => f.EndsWith(PluginPackage.Extension, StringComparison.OrdinalIgnoreCase)));
        return result;
    }

    private static List<string> FindInPackage(IVirtualFileSystem vfs, string directory)
    {
        var result = new List<string>();
        if (!vfs.DirectoryExists(directory))
        {
            return result;
        }

        int skip = directory.Length == 0 ? 0 : directory.Length + 1;
        foreach (string file in vfs.EnumerateFiles(directory, "*", recursive: true))
        {
            string[] parts = file[skip..].Split('/');
            if (parts.Length == 1 && parts[0].EndsWith(PluginPackage.Extension, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(file);
            }
            else if (parts.Length == 2 && parts[1].Equals(PluginManifest.FileName, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(file[..^(parts[1].Length + 1)]);
            }
        }

        return result;
    }
}
