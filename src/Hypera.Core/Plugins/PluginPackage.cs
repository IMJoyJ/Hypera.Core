using System.Collections.Immutable;
using System.Security.Cryptography;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.VirtualFs;

namespace Hypera.Plugins;

/// <summary>Outcome of opening a plugin.</summary>
/// <param name="Location">The folder or <c>.hpx</c> file.</param>
/// <param name="Package"><see langword="null"/> when <paramref name="Problems"/> holds an error.</param>
/// <param name="Id">The manifest's id, also when the rest of the plugin is broken; null when the manifest is unreadable.</param>
/// <param name="Problems">Errors and warnings.</param>
public sealed record PluginLoadResult(
    string Location,
    PluginPackage? Package,
    string? Id,
    ImmutableArray<Diagnostic> Problems);

/// <summary>A validated, compiled plugin.</summary>
public sealed class PluginPackage
{
    public const string Extension = ".hpx";
    internal const string BytecodeFileName = "plugin.heb";

    private PluginPackage(
        string location,
        PluginManifest manifest,
        BytecodeModule module,
        byte[] manifestBytes,
        byte[] bytecode,
        ImmutableArray<Diagnostic> problems)
    {
        Location = location;
        Manifest = manifest;
        Module = module;
        ManifestBytes = manifestBytes;
        Bytecode = bytecode;
        Problems = problems;
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytecode));
    }

    public string Location { get; }
    public PluginManifest Manifest { get; }
    public string Id => Manifest.Id;
    public PluginVersion Version => Manifest.Version;
    public BytecodeModule Module { get; }

    /// <summary>Lowercase hexadecimal SHA-256 of the code: of <c>plugin.heb</c>, or of the module compiled from a folder.</summary>
    public string Fingerprint { get; }

    /// <summary>Warnings found while opening.</summary>
    public ImmutableArray<Diagnostic> Problems { get; }

    internal byte[] ManifestBytes { get; }
    internal byte[] Bytecode { get; }

    /// <summary>Opens a plugin folder or a <c>.hpx</c> file. Problems are returned, not thrown.</summary>
    public static PluginLoadResult Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Guard(path, () =>
        {
            if (Directory.Exists(path))
            {
                return OpenFolder(path, ReadDirectory(path, out Diagnostic? problem), problem);
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return OpenArchive(path, stream);
        });
    }

    /// <summary>Opens the bytes of a <c>.hpx</c> file that has no path, such as one a user imported in a browser.</summary>
    public static PluginLoadResult Open(Stream hpx, string location)
    {
        ArgumentNullException.ThrowIfNull(hpx);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        return Guard(location, () => OpenArchive(location, hpx));
    }

    /// <summary>Opens a plugin folder or a <c>.hpx</c> file that lies inside a game package.</summary>
    public static PluginLoadResult Open(IVirtualFileSystem vfs, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string path = VfsPathNormalizer.Normalize(virtualPath);
        string location = $"{vfs.RootDescription}:{path}";
        return Guard(location, () =>
        {
            if (vfs.FileExists(path))
            {
                using Stream stream = vfs.OpenRead(path);
                return OpenArchive(location, stream);
            }

            return OpenFolder(location, ReadVfsFolder(vfs, path, location, out Diagnostic? problem), problem);
        });
    }

    /// <summary>Plugin files are untrusted: whatever one of them provokes stays its own problem.</summary>
    private static PluginLoadResult Guard(string location, Func<PluginLoadResult> open)
    {
        try
        {
            return open();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failed(location, PluginProblems.Error("HPX1102", location, "The plugin cannot be read: {0}", ex.Message));
        }
    }

    private static PluginLoadResult Failed(string location, Diagnostic problem) => new(location, null, null, [problem]);

    private static Diagnostic TooLarge(string location, string file) =>
        PluginProblems.Error("HPX1105", location, "'{0}' exceeds the size or number limit for plugins.", file);

    private static (byte[]? Manifest, PluginFiles Sources) ReadDirectory(string root, out Diagnostic? problem)
    {
        var sources = new PluginFiles { RootDescription = root };
        byte[]? manifest = null;
        problem = null;
        int visited = 0;
        var pending = new Stack<(DirectoryInfo Directory, string Prefix, int Depth)>();
        pending.Push((new DirectoryInfo(root), string.Empty, 0));
        while (problem is null && pending.TryPop(out var current))
        {
            foreach (FileSystemInfo entry in current.Directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                string path = current.Prefix + entry.Name;
                bool isManifest = current.Depth == 0 && entry.Name.Equals(PluginManifest.FileName, StringComparison.OrdinalIgnoreCase);
                bool isScriptRoot = current.Depth == 0
                    && entry is DirectoryInfo
                    && (entry.Name.Equals("ERB", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals("ERH", StringComparison.OrdinalIgnoreCase));
                bool isScript = entry is FileInfo && PluginLimits.IsScriptPath(path);
                bool isScriptDirectory = entry is DirectoryInfo && (current.Depth > 0 ? entry.Name[0] != '.' : isScriptRoot);
                if (!isManifest && !isScript && !isScriptDirectory)
                {
                    continue;
                }

                if (++visited > PluginLimits.MaxFolderEntries || current.Depth >= PluginLimits.MaxFolderDepth)
                {
                    problem = TooLarge(root, path);
                    break;
                }

                // A link could lead outside the folder, or into a cycle.
                if (entry.LinkTarget is not null)
                {
                    problem = PluginProblems.Error("HPX1103", root, "Unexpected entry '{0}' in the plugin.", path);
                    break;
                }

                if (entry is DirectoryInfo directory)
                {
                    pending.Push((directory, path + "/", current.Depth + 1));
                    continue;
                }

                using var stream = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[]? data = PluginLimits.ReadBounded(stream, isManifest ? PluginManifest.MaxBytes : PluginLimits.MaxSourceBytes);
                if (data is null || (!isManifest && !sources.TryAdd(path, data)))
                {
                    problem = TooLarge(root, path);
                    break;
                }

                if (isManifest)
                {
                    manifest = data;
                }
            }
        }

        return (manifest, sources);
    }

    private static (byte[]? Manifest, PluginFiles Sources) ReadVfsFolder(
        IVirtualFileSystem vfs,
        string root,
        string location,
        out Diagnostic? problem)
    {
        var sources = new PluginFiles { RootDescription = location };
        byte[]? manifest = null;
        problem = null;
        int visited = 0;
        foreach (string file in vfs.EnumerateFiles(root, "*", recursive: true))
        {
            string path = file[(root.Length + 1)..];
            bool isManifest = path.Equals(PluginManifest.FileName, StringComparison.OrdinalIgnoreCase);
            if (!isManifest && !PluginLimits.IsScriptPath(path))
            {
                continue;
            }

            using Stream stream = vfs.OpenRead(file);
            byte[]? data = PluginLimits.ReadBounded(stream, isManifest ? PluginManifest.MaxBytes : PluginLimits.MaxSourceBytes);
            if (++visited > PluginLimits.MaxFolderEntries || data is null || (!isManifest && !sources.TryAdd(path, data)))
            {
                problem = TooLarge(location, path);
                break;
            }

            if (isManifest)
            {
                manifest = data;
            }
        }

        return (manifest, sources);
    }

    private static PluginLoadResult OpenFolder(string location, (byte[]? Manifest, PluginFiles Sources) folder, Diagnostic? problem)
    {
        if (problem is { } found)
        {
            return Failed(location, found);
        }

        if (folder.Manifest is null)
        {
            return Failed(location, PluginProblems.Error("HPX1101", location, "plugin.json is missing."));
        }

        if (!PluginManifest.TryParse(folder.Manifest, location, out PluginManifest? manifest, out ImmutableArray<Diagnostic> problems))
        {
            return new(location, null, null, problems);
        }

        CompilationResult compiled = Compile(folder.Sources);
        problems = problems.AddRange(compiled.Diagnostics.Where(static d => d.Severity != DiagnosticSeverity.Info));
        if (problems.HasErrors())
        {
            return new(location, null, manifest!.Id, problems);
        }

        return Finish(location, manifest!, compiled.Module, folder.Manifest, BytecodeSerializer.Serialize(compiled.Module), problems);
    }

    /// <summary>
    /// The options depend on nothing outside the plugin, so that a folder compiles to the same bytes everywhere.
    /// </summary>
    private static CompilationResult Compile(PluginFiles sources)
    {
        CompilerOptions options = CompilerOptions.Default with
        {
            IgnoreUncalledFunction = false,
            SearchSubdirectory = true,
            SortWithFilename = true,
        };
        ConfigLoadResult config = ConfigLoader.Default.LoadFromText(null, null, null) with { CompilerOptions = options };
        var external = new CompilerExternalContext { IsPluginUnit = true };
        return new ErbProjectCompiler(options, external, config).CompileProject(sources, throwOnError: false);
    }

    private static PluginLoadResult OpenArchive(string location, Stream input)
    {
        byte[]? bytes = PluginLimits.ReadBounded(input, PluginLimits.MaxPackageBytes);
        if (bytes is null)
        {
            return Failed(location, TooLarge(location, Path.GetFileName(location)));
        }

        var options = new HepReadOptions
        {
            MaxEntryCount = 2,
            MaxIndexBytes = 4096,
            MaxManifestBytes = 64 * 1024,
            MaxDictionaryBytes = 0,
            MaxSingleEntryUncompressedBytes = PluginLimits.MaxBytecodeBytes,
            MaxTotalUncompressedBytes = PluginLimits.MaxBytecodeBytes + PluginManifest.MaxBytes,
            VerifyIntegrityOnOpen = true,
        };
        using var archive = new HepArchiveVfs(new MemoryStream(bytes, writable: false), location, options: options);
        if (archive.FormatVersion != HepHeaderV2.CurrentVersion)
        {
            return Failed(location, PluginProblems.Error("HPX1102", location, "The plugin cannot be read: {0}", "not a .hep v2 container")
                with { MessageKey = "diag.HPX1102.Version" });
        }

        foreach (string entry in archive.EnumerateFiles().Concat(archive.Directories.Where(static d => d.Length > 0)))
        {
            if (!entry.Equals(PluginManifest.FileName, StringComparison.OrdinalIgnoreCase)
                && !entry.Equals(BytecodeFileName, StringComparison.OrdinalIgnoreCase))
            {
                return Failed(location, PluginProblems.Error("HPX1103", location, "Unexpected entry '{0}' in the plugin.", entry));
            }
        }

        if (!archive.FileExists(PluginManifest.FileName))
        {
            return Failed(location, PluginProblems.Error("HPX1101", location, "plugin.json is missing."));
        }

        if (!archive.FileExists(BytecodeFileName))
        {
            return Failed(location, PluginProblems.Error("HPX1104", location, "plugin.heb is missing."));
        }

        byte[] manifestBytes = archive.ReadAllBytes(PluginManifest.FileName);
        if (!PluginManifest.TryParse(manifestBytes, location, out PluginManifest? manifest, out ImmutableArray<Diagnostic> problems))
        {
            return new(location, null, null, problems);
        }

        byte[] bytecode = archive.ReadAllBytes(BytecodeFileName);
        BytecodeModule module;
        try
        {
            module = BytecodeSerializer.Deserialize(bytecode, new BytecodeReadOptions { MaxDecodeParallelism = 1 }, verify: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(location, null, manifest!.Id, problems.Add(
                PluginProblems.Error("HPX1107", location, "plugin.heb is not valid bytecode for this engine: {0}", ex.Message)));
        }

        return Finish(location, manifest!, module, manifestBytes, bytecode, problems);
    }

    private static PluginLoadResult Finish(
        string location,
        PluginManifest manifest,
        BytecodeModule module,
        byte[] manifestBytes,
        byte[] bytecode,
        ImmutableArray<Diagnostic> problems)
    {
        problems = problems.AddRange(PluginValidator.Validate(manifest, module, location));
        PluginPackage? package = problems.HasErrors()
            ? null
            : new PluginPackage(location, manifest, module, manifestBytes, bytecode, problems);
        return new(location, package, manifest.Id, problems);
    }
}
