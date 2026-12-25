using System.Collections.Immutable;
using Hypera.Diagnostics;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

/// <summary>Writes a plugin as a single <c>.hpx</c> file: a <c>.hep</c> v2 container with deterministic bytes.</summary>
public static class PluginPackageWriter
{
    /// <param name="package">The plugin to write.</param>
    /// <param name="builtAtUtc">The build time to record. Without one the file records none.</param>
    public static byte[] ToBytes(PluginPackage package, DateTimeOffset? builtAtUtc = null) => Write(package, null, builtAtUtc);

    public static byte[] ToSignedBytes(PluginPackage package, PluginSigner signer, DateTimeOffset? builtAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(signer);
        return Write(package, signer, builtAtUtc);
    }

    private static byte[] Write(PluginPackage package, PluginSigner? signer, DateTimeOffset? builtAtUtc)
    {
        ArgumentNullException.ThrowIfNull(package);
        var options = new HepWriteOptions
        {
            BuiltAtUtc = builtAtUtc,
            UseAutoDictionary = false,
            SignTranscript = signer is null ? null : signer.Sign,
            SigningKeyId = signer?.KeyId,
        };
        using var output = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [(PluginManifest.FileName, package.ManifestBytes), (PluginPackage.BytecodeFileName, package.Bytecode)],
            output,
            options,
            includesPrebuiltBytecode: true,
            prebuiltBytecodeVirtualPath: PluginPackage.BytecodeFileName);
        return output.ToArray();
    }

    /// <summary>
    /// Checks what lies in <c>plugins/</c> of a game project and compiles the plugin folders there to the files that
    /// the game package carries in their place. A folder is meant as a plugin when it has a <c>plugin.json</c> or a
    /// script in it or up to two levels below; any other folder is data of the game and is not looked at. Every
    /// <c>.hpx</c> file and every folder meant as a plugin has to be one that this engine can use, and no two may be
    /// the same file or plugin. The results tell what stands in the way.
    /// </summary>
    /// <param name="gameDirectory">The directory of the game project.</param>
    /// <param name="include">
    /// False for a path the author leaves out, asked with <c>plugins/name.hpx</c> and, for folders, <c>plugins/name/</c>.
    /// What is left out is not looked at.
    /// </param>
    /// <param name="builtAtUtc">The build time to record in each packed folder; null records none.</param>
    public static ShippedPlugins PackShipped(
        string gameDirectory,
        Func<string, bool>? include = null,
        DateTimeOffset? builtAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        var entries = ImmutableArray.CreateBuilder<(string VirtualPath, byte[] Data)>();
        var folders = ImmutableArray.CreateBuilder<string>();
        var results = ImmutableArray.CreateBuilder<PluginLoadResult>();
        var included = ImmutableArray.CreateBuilder<PluginPackage>();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var data = new List<string>();
        string root = Path.Combine(gameDirectory, "plugins");
        IEnumerable<string> paths = !Directory.Exists(root) ? [] : Directory.EnumerateDirectories(root)
            .Where(static f => !Path.GetFileName(f).StartsWith('.'))
            .Concat(Directory.EnumerateFiles(root)
                .Where(static f => f.EndsWith(PluginPackage.Extension, StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            bool isFolder = Directory.Exists(path);
            string name = Path.GetFileName(path);
            string shown = "plugins/" + name;
            string target = isFolder ? shown + PluginPackage.Extension : shown;
            bool hasManifest = isFolder && File.Exists(Path.Combine(path, PluginManifest.FileName));
            if (hasManifest)
            {
                folders.Add(name);
            }
            else if (isFolder && !MeantAsPlugin(path))
            {
                data.Add(path);
                continue;
            }

            if (include is not null && !(include(target) && (!isFolder || include(shown + "/"))))
            {
                // Left out by either of its names, also when it is not a usable plugin yet: none of it is packed.
                if (isFolder && !hasManifest)
                {
                    folders.Add(name);
                }

                continue;
            }

            PluginLoadResult result = isFolder && !hasManifest ? NotAPlugin(path, shown) : PluginPackage.Open(path);
            if (result.Package is { } opened && PluginSelection.CheckEngine(opened) is { } tooNew)
            {
                result = Refuse(result, tooNew with { Severity = DiagnosticSeverity.Error });
            }

            if (!files.TryAdd(target, shown))
            {
                result = Refuse(result, PluginProblems.Error(
                    "HPX1109", path, "'{0}' and '{1}' would become the same file in the package.", files[target], shown));
            }

            if (result.Id is { } id && !ids.TryAdd(id, shown))
            {
                result = Refuse(result, PluginProblems.Error(
                    "HPX1110", path, "'{0}' and '{1}' are both the plugin '{2}'.", ids[id], shown, id));
            }

            results.Add(result);
            if (result.Package is { } package)
            {
                included.Add(package);
                if (isFolder)
                {
                    entries.Add((target, ToBytes(package, builtAtUtc)));
                }
            }
        }

        // A folder of data may have the very name of a file that the package gets for a plugin.
        foreach (string path in data)
        {
            string shown = "plugins/" + Path.GetFileName(path);
            if (files.TryGetValue(shown, out string? other) && (include is null || include(shown + "/")))
            {
                results.Add(new(path, null, null, [PluginProblems.Error(
                    "HPX1109", path, "'{0}' and '{1}' would become the same file in the package.", other, shown)]));
            }
        }

        return new ShippedPlugins(entries.ToImmutable(), folders.ToImmutable(), results.ToImmutable())
        {
            Included = included.ToImmutable(),
        };
    }

    private static PluginLoadResult Refuse(PluginLoadResult result, Diagnostic problem) =>
        result with { Package = null, Problems = result.Problems.Add(problem) };

    private static bool MeantAsPlugin(string folder) => Below(folder, "*").Any(static f =>
        Path.GetFileName(f).Equals(PluginManifest.FileName, StringComparison.OrdinalIgnoreCase)
        || f.EndsWith(".erb", StringComparison.OrdinalIgnoreCase)
        || f.EndsWith(".erh", StringComparison.OrdinalIgnoreCase));

    /// <summary>The files in a folder and up to two levels below, hidden ones included.</summary>
    private static IEnumerable<string> Below(string folder, string pattern) => Directory.EnumerateFiles(
        folder,
        pattern,
        new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 2,
            AttributesToSkip = 0,
            MatchCasing = MatchCasing.CaseInsensitive,
        });

    /// <summary>Why a folder without a <c>plugin.json</c> directly inside is not a plugin.</summary>
    private static PluginLoadResult NotAPlugin(string folder, string shown)
    {
        string? deeper = Below(folder, PluginManifest.FileName)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        string? other = Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal).FirstOrDefault();
        Diagnostic problem = deeper is not null
            ? PluginProblems.Error(
                "HPX1108", folder, "'{0}' is not a plugin: plugin.json has to lie directly inside it, not at '{1}'.",
                shown, $"{shown}/{Path.GetRelativePath(folder, deeper).Replace('\\', '/')}")
                with { MessageKey = "diag.HPX1108.Deeper" }
            : other is not null
                ? PluginProblems.Error(
                    "HPX1108", folder, "'{0}' is not a plugin: it has '{1}', but no file called plugin.json.",
                    shown, Path.GetFileName(other))
                    with { MessageKey = "diag.HPX1108.Name" }
                : PluginProblems.Error("HPX1108", folder, "'{0}' is not a plugin: it has no plugin.json.", shown);
        return new(folder, null, null, [problem]);
    }

    /// <summary>
    /// What an author has to exclude so that a result of <see cref="PackShipped"/> no longer stands in the way. Of a
    /// folder and a file that clash it is the folder, as the name of the file leaves out both.
    /// </summary>
    public static string ExclusionOf(PluginLoadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        string location = result.Location;
        string name = Path.GetFileName(location);
        if (result.Problems.Any(static p => p.Code == "HPX1109"))
        {
            if (Directory.Exists(location))
            {
                return $"plugins/{name}/";
            }

            if (Directory.Exists(Path.ChangeExtension(location, null)))
            {
                return $"plugins/{Path.GetFileNameWithoutExtension(name)}/";
            }
        }

        return "plugins/" + name;
    }

    public static PluginLoadResult Pack(string sourcePath, string outputPath) => Pack(sourcePath, outputPath, ToBytes);

    public static PluginLoadResult PackSigned(string sourcePath, string outputPath, PluginSigner signer)
    {
        ArgumentNullException.ThrowIfNull(signer);
        return Pack(sourcePath, outputPath, (package, builtAtUtc) => ToSignedBytes(package, signer, builtAtUtc));
    }

    private static PluginLoadResult Pack(
        string sourcePath, string outputPath, Func<PluginPackage, DateTimeOffset?, byte[]> write)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        PluginLoadResult result = PluginPackage.Open(sourcePath);
        if (result.Package is { } package)
        {
            string temporary = $"{outputPath}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(temporary, write(package, null));
                File.Move(temporary, outputPath, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        return result;
    }
}

/// <summary>What <see cref="PluginPackageWriter.PackShipped"/> made of the plugin folders of a game project.</summary>
/// <param name="Entries">The <c>.hpx</c> files to add to the game package.</param>
/// <param name="Folders">
/// Names of the folders below <c>plugins/</c> whose files the package does not carry as they are: those with a
/// <c>plugin.json</c>, left out or not, and those meant as a plugin that the author leaves out.
/// </param>
/// <param name="Results">One result for each folder and file that was looked at, with its problems.</param>
public sealed record ShippedPlugins(
    ImmutableArray<(string VirtualPath, byte[] Data)> Entries,
    ImmutableArray<string> Folders,
    ImmutableArray<PluginLoadResult> Results)
{
    /// <summary>The plugins the game package carries, whether they were folders or files.</summary>
    public ImmutableArray<PluginPackage> Included { get; init; } = [];

    public bool Failed => Results.Any(static r => r.Package is null);

    /// <summary>Whether a file of the project is a source of one of these plugins, which the package leaves out.</summary>
    public bool IsSource(string virtualPath) => Folders.Any(
        name => virtualPath.StartsWith($"plugins/{name}/", StringComparison.OrdinalIgnoreCase));
}
