using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using Hypera.Audio;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime.Database;
using Hypera.Runtime.Determinism;
using Hypera.VirtualFs;

namespace Hypera.Runtime;

/// <summary>
/// Typed value passed across the optional legacy <c>CALLSHARP</c> plugin bridge.
/// </summary>
public readonly record struct SharpPluginArgument(bool IsString, long IntValue, string StrValue);

/// <summary>
/// Optional plugin dispatch contract so hosts (such as <c>Hypera.LegacyPluginShim.PluginManager</c>)
/// can handle <c>CALLSHARP</c> instructions without introducing a hard dependency in <c>Hypera.Core</c>.
/// </summary>
public interface ISharpPluginHost
{
    void Invoke(string methodName, SharpPluginArgument[] arguments);
}

/// <summary>
/// Structured progress report emitted while <see cref="HyperaGameHost"/> loads a game package or directory.
/// </summary>
public readonly record struct GameLoadProgress(
    int Percent,
    string Stage,
    string? Detail = null,
    long? BytesRead = null,
    long? TotalBytes = null);

/// <summary>
/// Read-only compiled game package bundle shareable across concurrent <see cref="HyperaGameHost"/> sessions
/// (amortizing <see cref="BytecodeModule"/>, <see cref="ConfigLoadResult"/>, <see cref="GameData"/>,
/// and <see cref="SymbolTable"/> memory once per game package in multi-user server hosts).
/// </summary>
public sealed class SharedGamePackage
{
    /// <summary>What the engine runs: the game, linked with its plugins when one of them serves something.</summary>
    public required BytecodeModule Module { get; init; }

    /// <summary>The game's own module; the same object as <see cref="Module"/> when nothing is linked.</summary>
    public BytecodeModule GameModule => Module.GameModule;

    /// <summary>The enabled plugins, as given.</summary>
    public ImmutableArray<PluginPackage> Plugins { get; init; } = [];

    /// <summary>Which plugin runs which instruction, and why.</summary>
    public BindingReport Binding { get; init; } = BindingReport.Empty;

    public PluginPolicy PluginPolicy { get; init; } = PluginPolicy.Default;

    public required ConfigLoadResult Config { get; init; }
    public required GameData GameData { get; init; }
    public required SymbolTable SharedSymbols { get; init; }
    public bool LoadedFromPrebuiltBytecode { get; init; }

    /// <inheritdoc cref="HyperaGameHost.PrebuiltBytecodeFallback"/>
    public BytecodeCompatibilityException? PrebuiltBytecodeFallback { get; init; }

    /// <summary>SHA-256 of the game's <c>.heb</c> bytes, as used by save states and replays.</summary>
    public string GameFingerprint => GameModule.GameFingerprint;

    /// <summary>A package of the same game for another set of plugins, sharing everything else.</summary>
    /// <param name="plugins">The enabled plugins in the player's order.</param>
    public SharedGamePackage WithPlugins(ImmutableArray<PluginPackage> plugins) => WithPlugins(plugins, PluginPolicy);

    public SharedGamePackage WithPlugins(ImmutableArray<PluginPackage> plugins, PluginPolicy policy)
    {
        PluginLinkResult link = PluginLinker.Link(GameModule, plugins, policy);
        return new SharedGamePackage
        {
            Module = link.Module,
            Plugins = plugins.IsDefault ? [] : plugins,
            PluginPolicy = policy,
            Binding = link.Binding,
            Config = Config,
            GameData = GameData,
            SharedSymbols = SharedSymbols,
            LoadedFromPrebuiltBytecode = LoadedFromPrebuiltBytecode,
            PrebuiltBytecodeFallback = PrebuiltBytecodeFallback,
        };
    }
}

/// <summary>
/// Configuration options for turnkey game startup via <see cref="HyperaGameHost"/> or <see cref="EmueraEngine"/>.
/// </summary>
public sealed class HyperaGameLoadOptions
{
    /// <summary>
    /// Optional host directory path used for runtime <c>.sav</c>, <c>global.sav</c>, <c>dat/</c>,
    /// and <c>SAVETEXT</c>/<c>LOADTEXT</c> persistence. When null on a physical game directory load,
    /// defaults to the game directory itself; on read-only archives (<c>.hep</c>/<c>.zip</c>),
    /// save files remain in-memory unless a writable directory is explicitly provided.
    /// </summary>
    public string? SaveDirectory { get; init; }

    /// <summary>
    /// The enabled plugins in the player's order. With a <see cref="SharedPackage"/> the default means the
    /// package's own set, and an empty list means none.
    /// </summary>
    public ImmutableArray<PluginPackage> Plugins { get; init; }

    public PluginPolicy? PluginPolicy { get; init; }

    public PluginCapabilities? Capabilities { get; init; }

    public PluginConfigValues? PluginConfig { get; init; }

    /// <summary>
    /// When the game is compiled from source, it may use what <see cref="Plugins"/> provide without declaring it.
    /// A name of the engine or of the game wins. Has no effect with <see cref="SharedPackage"/> or prebuilt bytecode.
    /// </summary>
    public bool DeclarePluginInstructions { get; init; }

    /// <summary>
    /// Optional pluggable <see cref="IWritableUserStorage"/> backend (e.g. <see cref="InMemoryWritableStorage"/>
    /// for Web/Server IndexedDB sync, or custom quota-enforced storage). Takes precedence over
    /// <see cref="WritableSaveDirectory"/> and <see cref="SaveDirectory"/>.
    /// </summary>
    public IWritableUserStorage? WritableStorage { get; init; }

    /// <summary>
    /// Optional pre-constructed <see cref="WritableSaveDirectory"/> (takes precedence over <see cref="SaveDirectory"/>).
    /// </summary>
    public WritableSaveDirectory? WritableSaveDirectory { get; init; }

    /// <summary>
    /// Optional override for <see cref="CompilerOptions"/> loaded by <see cref="ConfigLoader"/>.
    /// </summary>
    public CompilerOptions? CompilerOptionsOverride { get; init; }

    /// <summary>
    /// Optional override for <see cref="RuntimeOptions"/> loaded by <see cref="ConfigLoader"/>.
    /// </summary>
    public RuntimeOptions? RuntimeOptionsOverride { get; init; }

    /// <summary>
    /// Optional cross-platform audio backend (e.g. <c>Hypera.Audio.CrossPlatformAudioMixer</c>).
    /// </summary>
    public IAudioBackend? AudioBackend { get; init; }

    /// <summary>
    /// Draws characters that no font of the game or the system has, on hosts without system fonts (the browser).
    /// </summary>
    public IGlyphRasterizer? GlyphRasterizer { get; init; }

    /// <summary>
    /// Optional display snapshot sink for headless/Web/CloudEmuera hosts.
    /// </summary>
    public IDisplaySnapshotSink? DisplaySink { get; init; }

    /// <summary>
    /// Optional legacy <c>CALLSHARP</c> plugin host (e.g. <c>PluginManager</c>).
    /// </summary>
    public ISharpPluginHost? SharpPluginHost { get; init; }

    /// <summary>What scripts read through <c>HPR_ENV_HOST</c>, <c>HPR_ENV_PLUGINS</c> and <c>HPR_ENV_NETWORK</c>.</summary>
    public HyperaEnvironment? HostEnvironment { get; init; }

    /// <summary>
    /// Optional database backend factory for <c>SQL_*</c> builtins (for example <c>SqliteDatabaseBackendFactory</c>
    /// from <c>Hypera.Database.Sqlite</c>, or a custom <see cref="IDatabaseBackendFactory"/> implementation).
    /// </summary>
    public IDatabaseBackendFactory? DatabaseBackendFactory { get; init; }

    /// <summary>Sets <see cref="EmueraEngine.Language"/> of the new engine.</summary>
    public string? Language { get; init; }

    /// <summary>
    /// When true (default), loads precompiled embedded <c>.heb</c> bytecode from <c>.hep</c> archives if present.
    /// </summary>
    public bool UsePrebuiltBytecode { get; init; } = true;

    /// <summary>
    /// Keeps what a game compiles to, so that a later start of the unchanged game loads it instead of compiling.
    /// Null (the default) compiles every time. See <see cref="DirectoryCompileCache"/>.
    /// </summary>
    public ICompileCache? CompileCache { get; init; }

    internal Guid? EngineBuild { get; init; }

    /// <summary>
    /// When true, automatically calls <see cref="EmueraEngine.StartSystemFlow"/> (<c>BEGIN TITLE</c>) upon load.
    /// </summary>
    public bool AutoStartSystemFlow { get; init; }

    /// <summary>
    /// Optional deterministic RNG seed for reproducible runs and tests.
    /// </summary>
    public long? RandomSeed { get; init; }

    /// <summary>
    /// Optional wall-clock <see cref="ITimeProvider"/> used when <see cref="Boundary"/> is not explicitly supplied.
    /// </summary>
    public ITimeProvider? TimeProvider { get; init; }

    /// <summary>
    /// Optional unified <see cref="INondeterministicBoundary"/> intercepting all script-visible external time,
    /// unseeded RNG, and host-environment reads.
    /// </summary>
    public INondeterministicBoundary? Boundary { get; init; }

    /// <summary>
    /// When true, enables <c>[IF_DEBUG]</c> and <c>;!;</c> debug compilation directives.
    /// </summary>
    public bool IsDebugMode { get; init; }

    /// <summary>
    /// Optional progress callback receiving percentage and stage descriptions during load.
    /// </summary>
    public IProgress<GameLoadProgress>? Progress { get; init; }

    /// <summary>
    /// Optional cancellation token observed across loading stages.
    /// </summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Optional preloaded immutable <see cref="SharedGamePackage"/> reused across concurrent sessions
    /// so each session only allocates its own mutable <see cref="VariableStore"/> and <see cref="CharacterStore"/>.
    /// </summary>
    public SharedGamePackage? SharedPackage { get; init; }

    /// <summary>
    /// Optional decoded pixel-buffer byte budget for <see cref="SpriteRegistry.MaxDecodedCacheBytes"/>
    /// (defaults to <see cref="SpriteRegistry.DefaultMaxDecodedCacheBytes"/>, 128 MB).
    /// </summary>
    public long? MaxSpriteCacheBytes { get; init; }

    /// <summary>
    /// Optional resource caps, soft-limit approval callback, and integrity/signature policy
    /// forwarded to <see cref="HepArchiveVfs"/> when opening <c>.hep</c> packages.
    /// </summary>
    public HepReadOptions? HepReadOptions { get; init; }

    /// <summary>
    /// Optional resource caps, soft-limit approval callback, decode parallelism, and verification policy
    /// forwarded to <see cref="BytecodeSerializer"/> when loading <c>.heb</c> bytecode.
    /// </summary>
    public BytecodeReadOptions? BytecodeReadOptions { get; init; }
}

/// <summary>
/// High-level turnkey loader that wires the complete Hypera startup pipeline in a single call:
/// VFS mount (<see cref="PhysicalDirectoryVfs"/>, <see cref="HepArchiveVfs"/>, <see cref="ZipArchiveVfs"/>) ->
/// <see cref="ConfigLoader"/> -> <see cref="CsvGameDataLoader"/> -> prebuilt <c>.heb</c> or <see cref="ErbProjectCompiler"/> ->
/// fully populated <see cref="EmueraEngine"/> with <see cref="RuntimeDynamicCompiler"/>, <see cref="WritableSaveDirectory"/>,
/// audio backend, and optional <see cref="ISharpPluginHost"/>.
/// </summary>
public sealed class HyperaGameHost : IDisposable
{
    public const string LegacyEmbeddedBytecodePath = "__hypera/module.heb";

    private readonly bool _ownsVfs;
    private readonly SymbolTable? _sharedSymbols;
    private bool _disposed;

    private HyperaGameHost(
        EmueraEngine engine,
        IVirtualFileSystem fileSystem,
        bool ownsVfs,
        ConfigLoadResult config,
        GameData gameData,
        RuntimeDynamicCompiler dynamicCompiler,
        WritableSaveDirectory? saveDirectory,
        IWritableUserStorage? writableStorage,
        bool loadedFromPrebuiltBytecode,
        SymbolTable? sharedSymbols)
    {
        Engine = engine;
        FileSystem = fileSystem;
        _ownsVfs = ownsVfs;
        Config = config;
        GameData = gameData;
        DynamicCompiler = dynamicCompiler;
        SaveDirectory = saveDirectory;
        WritableStorage = writableStorage;
        LoadedFromPrebuiltBytecode = loadedFromPrebuiltBytecode;
        _sharedSymbols = sharedSymbols;
    }

    public EmueraEngine Engine { get; }
    public IVirtualFileSystem FileSystem { get; }
    public BytecodeModule Module => Engine.Module;

    /// <inheritdoc cref="SharedGamePackage.GameModule"/>
    public BytecodeModule GameModule => Module.GameModule;

    /// <inheritdoc cref="SharedGamePackage.Plugins"/>
    public ImmutableArray<PluginPackage> Plugins { get; private init; } = [];

    /// <inheritdoc cref="SharedGamePackage.Binding"/>
    public BindingReport Binding { get; private init; } = BindingReport.Empty;

    private PluginPolicy Policy { get; init; } = PluginPolicy.Default;

    public ConfigLoadResult Config { get; }
    public GameData GameData { get; }
    public RuntimeDynamicCompiler DynamicCompiler { get; }
    public WritableSaveDirectory? SaveDirectory { get; }
    public IWritableUserStorage? WritableStorage { get; }
    public bool LoadedFromPrebuiltBytecode { get; }

    /// <summary>Whether <see cref="HyperaGameLoadOptions.CompileCache"/> supplied the game instead of the compiler.</summary>
    public bool LoadedFromCompileCache { get; private init; }

    /// <summary>
    /// What the compiler said about the game, also when <see cref="LoadedFromCompileCache"/>; empty when this load
    /// did not compile it from source.
    /// </summary>
    public ImmutableArray<Diagnostic> CompilationDiagnostics { get; private init; } = [];

    /// <summary>
    /// Why the package's <c>game.heb</c> was not used and the game was compiled from its source instead;
    /// <see langword="null"/> when that did not happen. The console says so as well.
    /// </summary>
    public BytecodeCompatibilityException? PrebuiltBytecodeFallback { get; private init; }

    /// <inheritdoc cref="SharedGamePackage.GameFingerprint"/>
    public string GameFingerprint => Module.GameFingerprint;

    /// <summary>
    /// Returns a reusable read-only <see cref="SharedGamePackage"/> wrapping this host's already-loaded
    /// <see cref="BytecodeModule"/>, <see cref="Config"/>, and <see cref="GameData"/> so replay playback
    /// or fresh restarts can construct clean <see cref="EmueraEngine"/> instances in milliseconds without recompiling.
    /// </summary>
    public SharedGamePackage CreateSharedPackage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SymbolTable symbols = _sharedSymbols ?? RuntimeDynamicCompiler.CreateSharedSymbolTable(
            Module,
            CompilerExternalContext.FromGameData(GameData, Module.CompilerOptions.IgnoreCase));

        // The package may outlive this host and its file system, so the hash cannot stay lazy.
        _ = Module.GameFingerprint;
        return new SharedGamePackage
        {
            Module = Module,
            Plugins = Plugins,
            PluginPolicy = Policy,
            Binding = Binding,
            Config = Config,
            GameData = GameData,
            SharedSymbols = symbols,
            LoadedFromPrebuiltBytecode = LoadedFromPrebuiltBytecode,
            PrebuiltBytecodeFallback = PrebuiltBytecodeFallback,
        };
    }

    /// <summary>
    /// Auto-detects and loads a raw game directory, <c>.hep</c> package, <c>.zip</c> archive, or standalone <c>.heb</c> file.
    /// </summary>
    public static HyperaGameHost Load(string path, HyperaGameLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);

        if (Directory.Exists(fullPath))
        {
            return LoadFromDirectory(fullPath, options);
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Game directory or package not found: '{fullPath}'.", fullPath);
        }

        string ext = Path.GetExtension(fullPath);
        if (ext.Equals(".hep", StringComparison.OrdinalIgnoreCase))
        {
            return LoadFromHepArchive(fullPath, options);
        }

        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return LoadFromZipArchive(fullPath, options);
        }

        if (ext.Equals(".heb", StringComparison.OrdinalIgnoreCase))
        {
            return LoadFromHebFile(fullPath, options);
        }

        throw new NotSupportedException($"Unsupported Hypera game target extension '{ext}' for '{fullPath}'.");
    }

    public static HyperaGameHost LoadFromDirectory(string gameDirectory, HyperaGameLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        string fullDir = Path.GetFullPath(gameDirectory);
        var vfs = new PhysicalDirectoryVfs(fullDir);
        try
        {
            return LoadFromVfsCore(vfs, ownsVfs: true, defaultSaveRoot: fullDir, options, preloadedModule: null);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static HyperaGameHost LoadFromHepArchive(string hepFilePath, HyperaGameLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hepFilePath);
        var vfs = new HepArchiveVfs(hepFilePath, options: options?.HepReadOptions);
        try
        {
            return LoadFromVfsCore(vfs, ownsVfs: true, defaultSaveRoot: null, options, preloadedModule: null);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static HyperaGameHost LoadFromHepStream(
        Stream hepStream,
        string rootDescription = "memory.hep",
        bool leaveOpen = false,
        HyperaGameLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(hepStream);
        var vfs = new HepArchiveVfs(hepStream, rootDescription, leaveOpen, options: options?.HepReadOptions);
        try
        {
            return LoadFromVfsCore(vfs, ownsVfs: true, defaultSaveRoot: null, options, preloadedModule: null);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static HyperaGameHost LoadFromZipArchive(string zipFilePath, HyperaGameLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipFilePath);
        var vfs = new ZipArchiveVfs(zipFilePath, options: options?.HepReadOptions);
        try
        {
            return LoadFromVfsCore(vfs, ownsVfs: true, defaultSaveRoot: null, options, preloadedModule: null);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static HyperaGameHost LoadFromHebFile(string hebFilePath, HyperaGameLoadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hebFilePath);
        string fullHeb = Path.GetFullPath(hebFilePath);
        BytecodeModule module;
        using (var fs = new FileStream(fullHeb, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            module = BytecodeSerializer.Deserialize(
                fs,
                options?.BytecodeReadOptions,
                verify: options?.BytecodeReadOptions?.VerifyBytecode ?? false,
                cancellationToken: options?.CancellationToken ?? default);

            // Hashed while the handle is open, because a loose .heb file can be rewritten under a running game.
            fs.Position = 0;
            string fingerprint = Convert.ToHexStringLower(SHA256.HashData(fs));
            module.SetGameFingerprint(new Lazy<string>(fingerprint));
        }

        string parentDir = Path.GetDirectoryName(fullHeb) ?? Environment.CurrentDirectory;
        var vfs = new PhysicalDirectoryVfs(parentDir);
        try
        {
            return LoadFromVfsCore(vfs, ownsVfs: true, defaultSaveRoot: parentDir, options, preloadedModule: module);
        }
        catch
        {
            vfs.Dispose();
            throw;
        }
    }

    public static HyperaGameHost LoadFromVfs(
        IVirtualFileSystem vfs,
        bool ownsVfs = false,
        HyperaGameLoadOptions? options = null,
        BytecodeModule? preloadedModule = null)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        string? defaultSaveRoot = vfs is PhysicalDirectoryVfs && Directory.Exists(vfs.RootDescription)
            ? vfs.RootDescription
            : null;
        return LoadFromVfsCore(vfs, ownsVfs, defaultSaveRoot, options, preloadedModule);
    }

    /// <summary>
    /// Loads and caches the immutable portions of a game package (<see cref="ConfigLoadResult"/>,
    /// <see cref="GameData"/>, <see cref="BytecodeModule"/>, and lazy <see cref="SymbolTable"/>) once for
    /// sharing across many concurrent sessions via <see cref="HyperaGameLoadOptions.SharedPackage"/>.
    /// </summary>
    public static SharedGamePackage LoadSharedPackage(
        IVirtualFileSystem vfs,
        bool usePrebuiltBytecode = true,
        bool isDebugMode = false,
        CompilerOptions? compilerOptionsOverride = null,
        BytecodeReadOptions? bytecodeReadOptions = null)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        CompilerOptions compilerOptions = compilerOptionsOverride ?? config.CompilerOptions;
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compilerOptions);

        BytecodeModule module;
        SymbolTable symbols;
        bool loadedPrebuilt = false;
        BytecodeCompatibilityException? fallback = null;

        CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, compilerOptions.IgnoreCase) with
        {
            IsDebugMode = isDebugMode,
        };

        if (usePrebuiltBytecode && TryLoadPrebuiltBytecode(vfs, out BytecodeModule? embedded, bytecodeReadOptions: bytecodeReadOptions, onFallback: ex => fallback = ex) && embedded is not null)
        {
            module = embedded;
            gameData = ReadDataAsCompiled(vfs, gameData, module, compilerOptions);
            external = CompilerExternalContext.FromGameData(gameData, module.CompilerOptions.IgnoreCase) with
            {
                IsDebugMode = isDebugMode,
            };
            symbols = RuntimeDynamicCompiler.CreateSharedSymbolTable(module, external);
            loadedPrebuilt = true;
        }
        else
        {
            var compiler = new ErbProjectCompiler(compilerOptions, external, config, gameData)
            {
                BytecodeLimits = bytecodeReadOptions ?? BytecodeReadOptions.Default,
            };
            CompilationResult compilation = compiler.CompileProject(vfs, throwOnError: true);
            module = compilation.Module;
            symbols = RuntimeDynamicCompiler.CreateSharedSymbolTable(module, external);
        }

        // Callers may dispose the file system as soon as this returns, so the hash cannot stay lazy.
        _ = module.GameFingerprint;

        return new SharedGamePackage
        {
            Module = module,
            Config = config,
            GameData = gameData,
            SharedSymbols = symbols,
            LoadedFromPrebuiltBytecode = loadedPrebuilt,
            PrebuiltBytecodeFallback = fallback,
        }.WithPlugins([]);
    }

    /// <summary>
    /// The package's data files as the compiler of <paramref name="module"/> read them. The options that decide how
    /// they are read come from the module, and so does the replace table when the package has no <c>_Replace.csv</c>.
    /// </summary>
    private static GameData ReadDataAsCompiled(
        IVirtualFileSystem vfs,
        GameData gameData,
        BytecodeModule module,
        CompilerOptions configured)
    {
        // Everything the file records; it leaves out only what decides warnings while compiling.
        CompilerOptions options = module.CompilerOptions with
        {
            FunctionNotCalledWarning = configured.FunctionNotCalledWarning,
            DisplayWarningLevel = configured.DisplayWarningLevel,
            WarnBackCompatibility = configured.WarnBackCompatibility,
        };
        var gameVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sharesName = false;
        foreach (VariableSlotDescriptor variable in module.StaticVariables)
        {
            if (variable.IsGameDefined && variable.Scope != VariableScopeKind.FunctionStatic)
            {
                gameVariables.Add(variable.Name);
                sharesName = sharesName || CsvGameDataLoader.IsEngineName(variable.Name);
            }
        }

        if (sharesName || !CsvGameDataLoader.ReadsDataAlike(options, configured))
        {
            gameData = CsvGameDataLoader.Default.Load(vfs, options, diagnostics: null, gameVariables);
        }

        return options.UseReplaceFile && vfs.FileExists("csv/_Replace.csv")
            ? gameData
            : gameData.WithReplaceConfig(module.ReplaceConfig);
    }

    /// <summary>
    /// Makes what goes wrong during a load speak <see cref="HyperaGameLoadOptions.Language"/>, on this thread only.
    /// Without a language nothing changes: errors then carry their English text.
    /// </summary>
    private readonly ref struct LoadLanguage
    {
        private readonly bool _entered;
        private readonly EngineText.Scope _scope;

        public LoadLanguage(string? language)
        {
            _entered = language is not null;
            _scope = _entered ? EngineText.Use(language) : default;
        }

        public void Dispose()
        {
            if (_entered)
            {
                _scope.Dispose();
            }
        }
    }

    internal static HyperaGameHost LoadFromVfsCore(
        IVirtualFileSystem vfs,
        bool ownsVfs,
        string? defaultSaveRoot,
        HyperaGameLoadOptions? options,
        BytecodeModule? preloadedModule)
    {
        HyperaGameLoadOptions opts = options ?? new HyperaGameLoadOptions();
        IProgress<GameLoadProgress>? progress = opts.Progress;
        CancellationToken ct = opts.CancellationToken;
        using var language = new LoadLanguage(opts.Language);

        static void Report(
            IProgress<GameLoadProgress>? sink,
            int percent,
            string stage,
            string? detail = null,
            long? bytesRead = null,
            long? totalBytes = null) =>
            sink?.Report(new GameLoadProgress(Math.Clamp(percent, 0, 100), stage, detail, bytesRead, totalBytes));

        static string FormatByteDetail(string label, long read, long total)
        {
            if (total >= 1024 * 1024)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{label} ({read / 1048576.0:0.0} / {total / 1048576.0:0.0} MB)");
            }

            if (total >= 1024)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{label} ({read / 1024.0:0.0} / {total / 1024.0:0.0} KB)");
            }

            return string.Create(CultureInfo.InvariantCulture, $"{label} ({read:N0} / {total:N0} B)");
        }

        ct.ThrowIfCancellationRequested();

        ConfigLoadResult config;
        CompilerOptions compilerOptions;
        RuntimeOptions runtimeOptions;
        GameData gameData;
        BytecodeModule module;
        CompilationResult? compilation = null;
        SymbolTable? sharedSymbols = null;
        bool loadedPrebuilt = false;
        PluginPolicy policy = opts.PluginPolicy ?? opts.SharedPackage?.PluginPolicy ?? PluginPolicy.Default;
        ImmutableArray<PluginPackage> plugins = opts.Plugins.IsDefault || !policy.AllowPlugins ? [] : opts.Plugins;
        BindingReport? binding = null;
        BytecodeCompatibilityException? fallback = null;
        bool loadedFromCache = false;
        ImmutableArray<Diagnostic> compilationDiagnostics = [];
        ImmutableArray<PluginInstruction> provided = opts.DeclarePluginInstructions
            ? [.. plugins.SelectMany(static p => p.Manifest.Instructions)]
            : [];
        CompileCacheSession? cache = opts.SharedPackage is not null || preloadedModule is not null
            ? null
            : CompileCacheSession.Open(opts, vfs, ct);

        BytecodeModule CompileOrReadCache()
        {
            if (cache is not null
                && cache.TryLoad(compilerOptions, opts.IsDebugMode, provided, out BytecodeModule? cached, out compilationDiagnostics))
            {
                loadedFromCache = true;
                return cached;
            }

            CompilerExternalContext external = CompilerExternalContext.FromGameData(gameData, compilerOptions.IgnoreCase) with
            {
                IsDebugMode = opts.IsDebugMode,
            };
            var compiler = new ErbProjectCompiler(compilerOptions, external, config, gameData)
            {
                BytecodeLimits = opts.BytecodeReadOptions ?? BytecodeReadOptions.Default,
                ProvidedInstructions = provided,
            };
            compilation = compiler.CompileProject(cache?.CompilerFiles ?? vfs, throwOnError: true);
            compilationDiagnostics = compilation.Diagnostics;
            cache?.Store(compilation);
            return compilation.Module;
        }

        if (opts.SharedPackage is { } shared)
        {
            Report(progress, 88, "Attaching shared game package...");
            config = shared.Config;
            compilerOptions = opts.CompilerOptionsOverride ?? config.CompilerOptions;
            runtimeOptions = opts.RuntimeOptionsOverride ?? config.RuntimeOptions;
            gameData = shared.GameData;
            plugins = opts.Plugins.IsDefault ? shared.Plugins : plugins;
            if (policy != shared.PluginPolicy || !plugins.SequenceEqual(shared.Plugins))
            {
                shared = shared.WithPlugins(plugins, policy);
            }

            module = shared.Module;
            plugins = shared.Plugins;
            binding = shared.Binding;
            sharedSymbols = shared.SharedSymbols;
            loadedPrebuilt = shared.LoadedFromPrebuiltBytecode;
            fallback = shared.PrebuiltBytecodeFallback;
        }
        else
        {
            // Empirical .hep load time budget (measured on a large precompiled .hep package, ~2.1s cold / ~1.8s warm):
            //   0..2%:   Open .hep VFS & load configuration (~1-2%)
            //   2..8%:   Load CSV / ERD / resource metadata (~6-8%)
            //   8..36%:  Read & decompress game.heb bytes from .hep (~26-33%)
            //   36..88%: Deserialize game.heb bytecode stream (~52-53%)
            //   88..92%: Allocate lazy VariableStore / CharacterStore (~3-4%)
            //   92..96%: Initialize engine, fonts & sprites (~2-5%)
            //   96..100%: Apply game data, dynamic evaluator, save storage & start title (~2-4%)

            // 1. Load layered configuration: csv/_default.config -> emuera.config -> csv/_fixed.config + setting.json
            Report(progress, 2, "Loading configuration...", "emuera.config & defaults");
            config = ConfigLoader.Default.Load(cache?.DataFiles ?? vfs);
            compilerOptions = opts.CompilerOptionsOverride ?? config.CompilerOptions;
            runtimeOptions = opts.RuntimeOptionsOverride ?? config.RuntimeOptions;
            ct.ThrowIfCancellationRequested();

            // 2. Load all CSV, ERD, ALS, VarExt, and resources metadata
            Report(progress, 3, "Loading CSV & resource metadata...", "CSV / ERD / resources");
            gameData = CsvGameDataLoader.Default.Load(cache?.DataFiles ?? vfs, compilerOptions);
            Report(progress, 8, "Loaded CSV & resource metadata", "CSV / ERD / resources");
            ct.ThrowIfCancellationRequested();

            // 3. Resolve BytecodeModule: explicit preloaded -> embedded .heb in VFS -> strict ErbProjectCompiler
            if (preloadedModule is not null)
            {
                Report(progress, 88, "Using preloaded bytecode...");
                module = preloadedModule;
                loadedPrebuilt = true;
            }
            else if (opts.UsePrebuiltBytecode && HasPrebuiltBytecode(vfs))
            {
                Report(progress, 8, "Reading package bytecode...", "game.heb");
                if (TryLoadPrebuiltBytecode(
                        vfs,
                        out BytecodeModule? embedded,
                        decompressProgress: progress is null
                            ? null
                            : (entryName, read, total) =>
                            {
                                double frac = total > 0 ? Math.Clamp((double)read / total, 0.0, 1.0) : 1.0;
                                int pct = 8 + (int)Math.Round(28.0 * frac);
                                Report(progress, pct, "Reading package bytecode...", FormatByteDetail(entryName, read, total), read, total);
                            },
                        deserializeProgress: progress is null
                            ? null
                            : (entryName, read, total) =>
                            {
                                double frac = total > 0 ? Math.Clamp((double)read / total, 0.0, 1.0) : 1.0;
                                int pct = 36 + (int)Math.Round(52.0 * frac);
                                Report(progress, pct, "Loading precompiled bytecode...", FormatByteDetail(entryName, read, total), read, total);
                            },
                        cancellationToken: ct,
                        bytecodeReadOptions: opts.BytecodeReadOptions,
                        onFallback: ex => fallback = ex) && embedded is not null)
                {
                    module = embedded;
                    loadedPrebuilt = true;
                }
                else
                {
                    Report(progress, 10, "Compiling ERB scripts...");
                    module = CompileOrReadCache();
                }
            }
            else
            {
                Report(progress, 10, "Compiling ERB scripts...");
                module = CompileOrReadCache();
            }
        }

        ct.ThrowIfCancellationRequested();

        if (loadedPrebuilt && opts.SharedPackage is null)
        {
            gameData = ReadDataAsCompiled(vfs, gameData, module, compilerOptions);
        }

        if (binding is null)
        {
            PluginLinkResult link = PluginLinker.Link(module, plugins, policy);
            module = link.Module;
            binding = link.Binding;
        }

        // 4. Construct isolated stores & engine
        INondeterministicBoundary effectiveBoundary = opts.Boundary
            ?? (opts.TimeProvider is not null
                ? new SystemNondeterministicBoundary(opts.TimeProvider)
                : SystemNondeterministicBoundary.Default);
        long effectiveSeed = opts.RandomSeed ?? effectiveBoundary.ReadInitialRandomSeed();

        int totalStaticVars = module.StaticVariables.Length;
        Report(progress, 88, "Allocating runtime variables...", totalStaticVars > 0 ? $"0 / {totalStaticVars:N0} slots" : null);
        var characters = new CharacterStore(module.CompilerOptions, gameData.ReplaceConfig);
        var variables = new VariableStore(
            module,
            characters,
            effectiveSeed,
            progress is null
                ? null
                : (done, total) =>
                {
                    int pct = 88 + (int)Math.Round(4.0 * done / Math.Max(1, total));
                    Report(progress, pct, "Allocating runtime variables...", $"{done:N0} / {total:N0} slots");
                },
            ct);
        ct.ThrowIfCancellationRequested();

        Report(progress, 92, "Initializing engine, fonts & sprites...");
        var engine = new EmueraEngine(
            module,
            vfs,
            runtimeOptions,
            variables,
            characters,
            opts.AudioBackend,
            opts.DisplaySink,
            opts.DatabaseBackendFactory,
            effectiveBoundary);
        using var unfinished = new UnfinishedEngine { Engine = engine };
        engine.Glyphs.Rasterizer = opts.GlyphRasterizer;
        if (opts.MaxSpriteCacheBytes.HasValue)
        {
            engine.Sprites.MaxDecodedCacheBytes = opts.MaxSpriteCacheBytes.Value;
        }

        ct.ThrowIfCancellationRequested();

        // 5. Populate CSV tables, VariableSize overrides, STR.CSV, _Replace.csv, Chara*.csv, ERD, VarExt, and #DIM initializers
        Report(progress, 96, "Applying game data tables...");
        engine.HostEnvironment = opts.HostEnvironment ?? HyperaEnvironment.Unknown;
        engine.Capabilities = opts.Capabilities ?? PluginCapabilities.None;
        if (engine.Capabilities.Network is not null)
        {
            engine.HostEnvironment = engine.HostEnvironment with { NetworkAllowed = true };
        }

        engine.PluginConfig = opts.PluginConfig ?? PluginConfigValues.Empty;
        engine.Language = opts.Language;
        engine.Binding = binding;
        engine.ConfigureConfigValues(config.RawValues);
        engine.ApplyGameData(gameData);
        compilation?.ApplyStaticInitializers(variables);
        ct.ThrowIfCancellationRequested();

        // 6. Wire RuntimeDynamicCompiler (IDynamicEvaluator)
        Report(progress, 97, "Preparing dynamic expression evaluator...");
        SymbolTable? dynamicSymbols = sharedSymbols ?? compilation?.Symbols;
        CompilerExternalContext? dynamicExternal = dynamicSymbols is null
            ? CompilerExternalContext.FromGameData(gameData, module.CompilerOptions.IgnoreCase, isDebugMode: opts.IsDebugMode)
            : null;
        var dynamicCompiler = new RuntimeDynamicCompiler(module, dynamicSymbols, dynamicExternal);
        dynamicCompiler.AttachTo(engine);
        ct.ThrowIfCancellationRequested();

        // 7. Wire sandboxed IWritableUserStorage (pluggable host backend; never mutates read-only archives)
        Report(progress, 98, "Configuring save storage...");
        IWritableUserStorage? writableStorage = opts.WritableStorage ?? opts.WritableSaveDirectory;
        if (writableStorage is null)
        {
            string? savePath = !string.IsNullOrWhiteSpace(opts.SaveDirectory)
                ? opts.SaveDirectory
                : defaultSaveRoot;
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                writableStorage = new WritableSaveDirectory(savePath, runtimeOptions.ValidExtensions);
            }
        }

        if (writableStorage is not null)
        {
            engine.ConfigureWritableStorage(writableStorage);
        }

        // 8. Wire optional legacy CALLSHARP plugin host
        if (opts.SharpPluginHost is not null)
        {
            engine.SharpPluginHost = opts.SharpPluginHost;
        }

        if (fallback is not null)
        {
            engine.PrintSingleLine(HyperaLocalizer.Default.Format("diag.heb.fallback_to_source", opts.Language, null, fallback.FoundVersion.ToString(CultureInfo.InvariantCulture)));
        }

        // 9. Optionally enter BEGIN TITLE lifecycle
        if (opts.AutoStartSystemFlow)
        {
            Report(progress, 99, "Starting title sequence...");
            engine.StartSystemFlow(SystemPhaseKind.Title);
        }

        Report(progress, 100, "Ready");
        unfinished.Engine = null;
        return new HyperaGameHost(
            engine,
            vfs,
            ownsVfs,
            config,
            gameData,
            dynamicCompiler,
            writableStorage as WritableSaveDirectory,
            writableStorage,
            loadedPrebuilt,
            dynamicSymbols)
        {
            Plugins = plugins,
            Policy = policy,
            Binding = binding,
            PrebuiltBytecodeFallback = fallback,
            LoadedFromCompileCache = loadedFromCache,
            CompilationDiagnostics = compilationDiagnostics,
        };
    }

    /// <summary>
    /// Releases what a cancelled or failed load built, because no caller ever gets the engine to dispose it.
    /// The audio backend is left alone: it is the host's, which may load again.
    /// </summary>
    private sealed class UnfinishedEngine : IDisposable
    {
        public required EmueraEngine? Engine { get; set; }

        public void Dispose() => Engine?.ReleaseDrawingResources();
    }

    private static bool HasPrebuiltBytecode(IVirtualFileSystem vfs)
    {
        if (vfs.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath) ||
            vfs.FileExists(LegacyEmbeddedBytecodePath))
        {
            return true;
        }

        return SaysItIsCompiled(vfs);
    }

    /// <summary>A package that says so never runs from source instead of its compiled game.</summary>
    private static bool SaysItIsCompiled(IVirtualFileSystem vfs) => vfs switch
    {
        OverlayVirtualFileSystem overlay => SaysItIsCompiled(overlay.Upper) || SaysItIsCompiled(overlay.Lower),
        HepArchiveVfs hep => hep.HasPrebuiltBytecode || hep.Manifest is { CompiledOnly: true },
        _ => false,
    };

    /// <summary>
    /// Returns <see langword="false"/> when the package has no embedded bytecode, or when that bytecode is too old
    /// to read and the package has ERB source to compile instead. Every other failure throws.
    /// </summary>
    internal static bool TryLoadPrebuiltBytecode(
        IVirtualFileSystem vfs,
        out BytecodeModule? module,
        Action<string, long, long>? decompressProgress = null,
        Action<string, long, long>? deserializeProgress = null,
        CancellationToken cancellationToken = default,
        BytecodeReadOptions? bytecodeReadOptions = null,
        Action<BytecodeCompatibilityException>? onFallback = null)
    {
        try
        {
            return TryReadPrebuiltBytecode(
                vfs, out module, decompressProgress, deserializeProgress, cancellationToken, bytecodeReadOptions);
        }
        catch (InvalidDataException ex) when (
            ex.InnerException is BytecodeCompatibilityException { Reason: BytecodeIncompatibility.VersionTooOld }
            && HasScriptSources(vfs))
        {
            // The version is read before the checksum is, so make sure that the file is old and not damaged.
            if (vfs.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath))
            {
                try
                {
                    _ = vfs.ReadAllBytes(HepPackageWriter.DefaultPrebuiltBytecodePath);
                }
                catch (InvalidDataException damaged) when (SaysItIsCompiled(vfs))
                {
                    throw Damaged(damaged);
                }
            }

            onFallback?.Invoke((BytecodeCompatibilityException)ex.InnerException!);
            module = null;
            return false;
        }
        catch (InvalidDataException ex) when (SaysItIsCompiled(vfs) && BytecodeCompatibilityException.Find(ex) is null)
        {
            throw Damaged(ex);
        }
    }

    private static InvalidDataException Damaged(InvalidDataException cause) =>
        new(EngineText.Of("diag.runtime.package_bytecode_damaged", cause.Message), cause);

    private static bool HasScriptSources(IVirtualFileSystem vfs)
    {
        var preprocessor = new ErbPreprocessor(CompilerOptions.Default);
        return (vfs.DirectoryExists("ERB") && !preprocessor.DiscoverScriptFiles(vfs, "ERB", ".ERB").IsEmpty)
            || !preprocessor.DiscoverScriptFiles(vfs, "", ".ERB").IsEmpty;
    }

    private static bool TryReadPrebuiltBytecode(
        IVirtualFileSystem vfs,
        out BytecodeModule? module,
        Action<string, long, long>? decompressProgress,
        Action<string, long, long>? deserializeProgress,
        CancellationToken cancellationToken,
        BytecodeReadOptions? bytecodeReadOptions)
    {
        module = null;

        if (vfs.FileExists(HepPackageWriter.DefaultPrebuiltBytecodePath))
        {
            module = ReadAndDeserializeBytecodeEntry(
                vfs,
                HepPackageWriter.DefaultPrebuiltBytecodePath,
                bytecodeReadOptions,
                decompressProgress,
                deserializeProgress,
                cancellationToken);
            return true;
        }

        if (vfs.FileExists(LegacyEmbeddedBytecodePath))
        {
            module = ReadAndDeserializeBytecodeEntry(
                vfs,
                LegacyEmbeddedBytecodePath,
                bytecodeReadOptions,
                decompressProgress,
                deserializeProgress,
                cancellationToken);
            return true;
        }

        if (TryLoadFromHepIfPrebuilt(vfs, out module, bytecodeReadOptions, decompressProgress, deserializeProgress, cancellationToken))
        {
            return true;
        }

        if (SaysItIsCompiled(vfs))
        {
            throw new InvalidDataException(EngineText.Of("diag.runtime.package_bytecode_missing"));
        }

        return false;
    }

    private static BytecodeModule ReadAndDeserializeBytecodeEntry(
        IVirtualFileSystem vfs,
        string entryPath,
        BytecodeReadOptions? bytecodeReadOptions,
        Action<string, long, long>? decompressProgress,
        Action<string, long, long>? deserializeProgress,
        CancellationToken cancellationToken)
    {
        string displayName = Path.GetFileName(entryPath);
        bool verify = bytecodeReadOptions?.VerifyBytecode ?? false;
        if (TryResolveHepArchiveForEntry(vfs, entryPath, out HepArchiveVfs? hepVfs) && hepVfs is not null)
        {
            // Stream directly via BoundedCrcDecompressionStream to avoid materializing huge game.heb byte[] buffers.
            // CRC-32 and +1B decompression-bomb probes are verified inside BytecodeSerializer.Deserialize before return.
            using BoundedCrcDecompressionStream entryStream = hepVfs.OpenEntryStream(
                entryPath,
                byteProgress: null,
                cancellationToken: cancellationToken);
            decompressProgress?.Invoke(displayName, entryStream.DeclaredUncompressedBytes, entryStream.DeclaredUncompressedBytes);
            BytecodeModule loaded = BytecodeSerializer.Deserialize(
                entryStream,
                bytecodeReadOptions,
                verify: verify,
                byteProgress: deserializeProgress is null ? null : (read, total) => deserializeProgress(displayName, read, total),
                cancellationToken: cancellationToken);

            // The archive keeps its file open, so the same bytes can be read again when a save first needs them.
            loaded.SetGameFingerprint(new Lazy<string>(() =>
            {
                using Stream entry = hepVfs.OpenEntryStream(entryPath, byteProgress: null, cancellationToken: default);
                return Convert.ToHexStringLower(SHA256.HashData(entry));
            }));
            return loaded;
        }

        using Stream s = vfs.OpenRead(entryPath);
        if (s is BoundedCrcDecompressionStream bounded)
        {
            decompressProgress?.Invoke(displayName, bounded.DeclaredUncompressedBytes, bounded.DeclaredUncompressedBytes);
        }
        else if (s.CanSeek)
        {
            decompressProgress?.Invoke(displayName, s.Length, s.Length);
        }

        BytecodeModule module = BytecodeSerializer.Deserialize(
            s,
            bytecodeReadOptions,
            verify: verify,
            byteProgress: deserializeProgress is null ? null : (read, total) => deserializeProgress(displayName, read, total),
            cancellationToken: cancellationToken);

        // A loose file can change under a running game, so this one is hashed at once.
        using Stream bytes = vfs.OpenRead(entryPath);
        module.SetGameFingerprint(new Lazy<string>(Convert.ToHexStringLower(SHA256.HashData(bytes))));
        return module;
    }

    private static bool TryResolveHepArchiveForEntry(IVirtualFileSystem vfs, string entryPath, out HepArchiveVfs? hepVfs)
    {
        if (vfs is HepArchiveVfs hep && hep.FileExists(entryPath))
        {
            hepVfs = hep;
            return true;
        }

        if (vfs is OverlayVirtualFileSystem overlay)
        {
            if (overlay.Upper.FileExists(entryPath))
            {
                return TryResolveHepArchiveForEntry(overlay.Upper, entryPath, out hepVfs);
            }

            if (overlay.Lower.FileExists(entryPath))
            {
                return TryResolveHepArchiveForEntry(overlay.Lower, entryPath, out hepVfs);
            }
        }

        hepVfs = null;
        return false;
    }

    private static bool TryLoadFromHepIfPrebuilt(
        IVirtualFileSystem vfs,
        out BytecodeModule? module,
        BytecodeReadOptions? bytecodeReadOptions = null,
        Action<string, long, long>? decompressProgress = null,
        Action<string, long, long>? deserializeProgress = null,
        CancellationToken cancellationToken = default)
    {
        module = null;
        if (vfs is OverlayVirtualFileSystem overlay)
        {
            return TryLoadFromHepIfPrebuilt(overlay.Upper, out module, bytecodeReadOptions, decompressProgress, deserializeProgress, cancellationToken) ||
                   TryLoadFromHepIfPrebuilt(overlay.Lower, out module, bytecodeReadOptions, decompressProgress, deserializeProgress, cancellationToken);
        }

        if (vfs is HepArchiveVfs { HasPrebuiltBytecode: true } hep)
        {
            // Version 2 marks the entry. Plugins travel as .hpx, so any .heb of a version 1 archive is the game.
            string? firstHeb = hep.FormatVersion == HepHeaderV2.CurrentVersion
                ? hep.Entries.FirstOrDefault(static e => e.EntryFlags.HasFlag(HepEntryFlags.PrebuiltBytecode)).NormalizedPath
                : hep.EnumerateFiles(recursive: true)
                    .FirstOrDefault(static p => VfsPathNormalizer.GetExtension(p).Equals(".heb", StringComparison.OrdinalIgnoreCase));
            if (firstHeb is not null)
            {
                module = ReadAndDeserializeBytecodeEntry(vfs, firstHeb, bytecodeReadOptions, decompressProgress, deserializeProgress, cancellationToken);
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Engine.Dispose();
        if (_ownsVfs)
        {
            FileSystem.Dispose();
        }
    }
}
