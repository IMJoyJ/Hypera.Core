using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;

namespace Hypera.Tests.Persistence;

/// <summary>
/// A folder of frozen samples that every later engine must load and play with the same result. A sample holds
/// <list type="bullet">
/// <item><c>game.hep</c>, the compiled-only package with its <c>game.heb</c>, data files and plugins;</item>
/// <item><c>inputs.txt</c>, what the player enters, one line for each wait;</item>
/// <item><c>expected.txt</c>, what the game prints and how it looks;</item>
/// <item><c>replay.hrep</c>, a replay of that run;</item>
/// <item><c>state.hss</c> and <c>expected-state.txt</c>, a save state taken half way through the inputs and what follows it;</item>
/// <item><c>sav/</c> and <c>expected-load.txt</c>, the files that the game saved and a second run that finds them.</item>
/// </list>
/// The last three are there when the game waits or saves.
/// </summary>
internal static class HebCorpus
{
    private const string Package = "game.hep";

    // Compiler options of a test game that emuera.config cannot set, as --compiler-options-json takes them.
    private const string CompilerOptionsFile = "compiler-options.json";
    private const string Inputs = "inputs.txt";
    private const string Expected = "expected.txt";
    private const string Replay = "replay.hrep";
    private const string State = "state.hss";
    private const string ExpectedState = "expected-state.txt";
    private const string Saves = "sav";
    private const string ExpectedLoad = "expected-load.txt";

    /// <summary>
    /// Whether everything is compared with the recordings. A Mac without the font that they were made with breaks and
    /// fills lines elsewhere, so state digests and the lengths of repeated characters are not compared there.
    /// </summary>
    internal static bool MeasuresAsRecorded { get; } = !OperatingSystem.IsMacOS() || MeasureRecordedFont();

    private static bool MeasureRecordedFont()
    {
        const string font = "\uFF2D\uFF33 \u30B4\u30B7\u30C3\u30AF";
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts);
        return "-= a".All(c => glyphs.MeasureTextWidth(new string(c, 40), 18f, font) == 360f) &&
               glyphs.MeasureTextWidth("\u3042", 18f, font) == 18f;
    }

    /// <summary>Takes out what depends on the widths of the font: padded cells that wrapped, and long runs.</summary>
    internal static string WithoutFontWidths(string output)
    {
        output = Regex.Replace(output, @"(?<=  )\n(?=  )", string.Empty);
        output = Regex.Replace(
            output, @"\[(?<look>[^'\[\]\n]+) '(?<text>[^\n]*  )'\]\n\w+: \[\k<look> '(?=  )", "[${look} '${text}");
        return Regex.Replace(output, @"(.)\1{4,}", "$1$1$1$1$1");
    }

    private sealed record Recording(string Output, byte[] Replay, byte[]? State, Dictionary<string, byte[]> Saves);

    /// <summary>
    /// Makes a new sample of the game in <paramref name="gameDirectory"/>. The game plays from its folder and from
    /// its compiled-only package, and the sample is refused when the two differ.
    /// </summary>
    public static void Add(string corpusDirectory, string name, string gameDirectory)
    {
        string sample = Path.Combine(corpusDirectory, name);
        if (Path.Exists(sample))
        {
            throw new InvalidOperationException($"Sample '{name}' exists. Samples are never changed or regenerated.");
        }

        string inputsFile = Path.Combine(gameDirectory, Inputs);
        string[] inputs = File.Exists(inputsFile) ? File.ReadAllLines(inputsFile) : [];

        Recording fromFolder;
        using (var folder = new PhysicalDirectoryVfs(gameDirectory))
        {
            fromFolder = Record(folder, inputs, Options(folder));
        }

        if (fromFolder.Output.Contains($"\n[{EngineStepStatus.Faulted}]\n", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Game '{name}' faults, so there is nothing to freeze:\n{fromFolder.Output}");
        }

        string staging = Directory.CreateTempSubdirectory("hypera_sample_").FullName;
        try
        {
            string package = Path.Combine(staging, Package);
            Pack(gameDirectory, package);
            Recording fromPackage;
            using (var archive = new HepArchiveVfs(package))
            {
                fromPackage = Record(archive, inputs);
            }

            // What is frozen is what the source does; a package that behaves otherwise is a defect, not a new truth.
            if (fromPackage.Output != fromFolder.Output)
            {
                throw new InvalidOperationException(
                    $"Game '{name}' plays differently from its package:\n{fromFolder.Output}\n--- package\n{fromPackage.Output}");
            }

            if (inputs.Length > 0)
            {
                File.WriteAllLines(Path.Combine(staging, Inputs), inputs);
                File.WriteAllBytes(Path.Combine(staging, Replay), fromPackage.Replay);
            }

            WriteText(staging, Expected, fromPackage.Output);
            if (fromPackage.State is { } state)
            {
                File.WriteAllBytes(Path.Combine(staging, State), state);
                WriteText(staging, ExpectedState, PlayState(package, state, inputs));
            }

            if (fromPackage.Saves.Count > 0)
            {
                foreach ((string path, byte[] data) in fromPackage.Saves)
                {
                    string target = Path.Combine(staging, Saves, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllBytes(target, data);
                }

                WriteText(staging, ExpectedLoad, PlayLoad(staging, inputs));
            }

            List<string> failures = VerifySample(staging);
            if (failures.Count > 0)
            {
                throw new InvalidOperationException($"Game '{name}' does not repeat itself:\n{string.Join('\n', failures)}");
            }

            Directory.CreateDirectory(corpusDirectory);
            CopyDirectory(staging, sample);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>Returns a message for everything in a sample that no longer loads or no longer does what it did.</summary>
    public static List<string> Verify(string corpusDirectory) =>
        [.. Directory.EnumerateDirectories(corpusDirectory)
            .Order(StringComparer.Ordinal)
            .SelectMany(static sample => VerifySample(sample).Select(f => $"{Path.GetFileName(sample)}: {f}"))];

    private static List<string> VerifySample(string sample)
    {
        var failures = new List<string>();
        string package = Path.Combine(sample, Package);
        string inputsFile = Path.Combine(sample, Inputs);
        string[] inputs = File.Exists(inputsFile) ? File.ReadAllLines(inputsFile) : [];

        void Check(string expectedFile, Func<string> play)
        {
            try
            {
                string expected = File.ReadAllText(Path.Combine(sample, expectedFile)).ReplaceLineEndings("\n");
                string actual = play();
                if (actual != expected &&
                    (MeasuresAsRecorded || WithoutFontWidths(actual) != WithoutFontWidths(expected)))
                {
                    failures.Add($"{expectedFile}: expected\n{expected}\nbut got\n{actual}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{expectedFile}: {ex.Message}");
            }
        }

        Check(Expected, () =>
        {
            using var archive = new HepArchiveVfs(package);
            return Record(archive, inputs).Output;
        });
        if (File.Exists(Path.Combine(sample, Replay)))
        {
            Check(Expected, () => PlayReplay(package, File.ReadAllBytes(Path.Combine(sample, Replay))));
        }

        if (File.Exists(Path.Combine(sample, State)))
        {
            Check(ExpectedState, () => PlayState(package, File.ReadAllBytes(Path.Combine(sample, State)), inputs));
        }

        if (Directory.Exists(Path.Combine(sample, Saves)))
        {
            Check(ExpectedLoad, () => PlayLoad(sample, inputs));
        }

        return failures;
    }

    /// <summary>The package that an author would publish: compiled only, with the shipped plugins.</summary>
    internal static void Pack(string gameDirectory, string package)
    {
        using var vfs = new PhysicalDirectoryVfs(gameDirectory);
        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        if (Options(vfs) is { } options)
        {
            config = config with { CompilerOptions = options };
        }

        GameData data = CsvGameDataLoader.Default.Load(vfs, config.CompilerOptions);
        CompilerExternalContext external = CompilerExternalContext.FromGameData(data, config.CompilerOptions.IgnoreCase);
        BytecodeModule module = new ErbProjectCompiler(config.CompilerOptions, external, config, data)
            .CompileProject(vfs, throwOnError: true).Module;
        ShippedPlugins shipped = PluginPackageWriter.PackShipped(gameDirectory);
        if (shipped.Failed)
        {
            throw new InvalidOperationException(
                string.Join('\n', shipped.Results.SelectMany(static r => r.Problems).Select(static p => p.Message)));
        }

        Func<string, bool> compiledOnly = HepPackageWriter.CreateCompiledDistributionFilter();
        HepPackageWriter.PackDirectoryV2(
            gameDirectory,
            package,
            options: new HepWriteOptions
            {
                Compress = true,
                CompiledOnly = true,
                CompiledBytecodeModule = module,
                CompilerOptions = config.CompilerOptions,
                BuiltAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            prebuiltBytecode: BytecodeSerializer.Serialize(module),
            includeFileFilter: path => !shipped.IsSource(path) && compiledOnly(path),
            extraEntries: shipped.Entries);
    }

    private static CompilerOptions? Options(IVirtualFileSystem vfs) => vfs.FileExists(CompilerOptionsFile)
        ? CompilerOptionsOverride.FromJson(vfs.ReadAllText(CompilerOptionsFile))!.ApplyTo(ConfigLoader.Default.Load(vfs).CompilerOptions)
        : null;

    private static HyperaGameHost Load(IVirtualFileSystem vfs, IWritableUserStorage storage, CompilerOptions? options = null)
    {
        PluginCatalog plugins = PluginCatalog.Scan([PluginSource.FromPackage(vfs)]);
        return HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = false,
            CompilerOptionsOverride = options,
            RandomSeed = 1,
            WritableStorage = storage,
            Plugins = [.. plugins.Plugins.Select(static p => p.Package)],
        });
    }

    /// <summary>Runs the engine and answers its waits until it ends or there are no answers left.</summary>
    private static void Play(EmueraEngine engine, IEnumerable<string> inputs, int stateAt = -1, Action? capture = null)
    {
        using IEnumerator<string> answers = inputs.GetEnumerator();
        int answered = 0;
        while (true)
        {
            for (int i = 0; i < 1000 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
            {
                engine.Step(500_000);
            }

            if (engine.PendingInputRequest is not { } request)
            {
                return;
            }

            if (answered++ == stateAt)
            {
                capture!();
            }

            if (!answers.MoveNext())
            {
                return;
            }

            string answer = answers.Current;
            engine.SubmitInput(new InputResponse(
                request.GenerationId,
                IntValue: long.TryParse(answer, out long number) ? number : null,
                StringValue: answer));
        }
    }

    private static int StateAt(string[] inputs) => inputs.Length / 2;

    private static string Printed(EmueraEngine engine) =>
        string.Join('\n', engine.ConsoleBuffer.GetAllPlainTextLines()) + $"\n[{engine.Status}]\n" + engine.FaultException?.Message
        + $"\n{Looks(engine.ConsoleBuffer)}";

    private static string Looks(VirtualConsoleBuffer console)
    {
        var looks = new StringBuilder();
        looks.Append(CultureInfo.InvariantCulture, $"[looks on {console.CurrentBackColorRgba:X8}]\n");
        foreach (ConsoleLine line in console.PhysicalLines)
        {
            looks.Append(CultureInfo.InvariantCulture, $"{line.Alignment}:");
            string? look = null;
            var text = new StringBuilder();
            foreach (ConsoleRenderPart part in line.Parts)
            {
                string next = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{part.Kind} {part.ColorRgba:X8} {part.BackgroundRgba:X8} {part.FontStyle}");
                if (part.Button is { } button)
                {
                    next += button.IsInteger
                        ? string.Create(CultureInfo.InvariantCulture, $" button {button.IntValue}")
                        : $" button '{button.StringValue}'";
                }

                if (next != look)
                {
                    Close();
                    look = next;
                }

                text.Append(part.Text ?? part.ImageSrc);
            }

            Close();
            looks.Append('\n');

            void Close()
            {
                if (look is not null)
                {
                    looks.Append(CultureInfo.InvariantCulture, $" [{look} '{text}']");
                    text.Clear();
                }
            }
        }

        return looks.ToString();
    }

    private static Recording Record(IVirtualFileSystem vfs, string[] inputs, CompilerOptions? options = null)
    {
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Load(vfs, storage, options);
        EmueraEngine engine = host.Engine;
        using var recorder = new ReplayRecorder(engine);
        engine.StartSystemFlow();
        byte[]? state = null;
        Play(engine, inputs, StateAt(inputs), () => state = engine.ExportSaveState());
        var saves = storage.EnumerateFiles().ToDictionary(static p => p, storage.ReadAllBytes, StringComparer.Ordinal);
        return new Recording(Printed(engine), ReplayCodec.Serialize(recorder.BuildTape()), state, saves);
    }

    private static string PlayReplay(string package, byte[] replay)
    {
        using var archive = new HepArchiveVfs(package);
        using HyperaGameHost host = Load(archive, new InMemoryWritableStorage());
        using var player = new ReplayPlayer(host.Engine, ReplayCodec.Deserialize(replay), ReplayOptions());
        ReplayRunResult result = player.RunToEnd();
        return result.Succeeded
            ? Printed(player.Engine)
            : throw new InvalidOperationException($"The replay diverges: {result.Divergence}");
    }

    internal static ReplayPlaybackOptions ReplayOptions() => ReplayPlaybackOptions.Default with
    {
        VerifyStateDigests = MeasuresAsRecorded,
        VerifyFinalStateDigest = MeasuresAsRecorded,
    };

    private static string PlayState(string package, byte[] state, string[] inputs)
    {
        using var archive = new HepArchiveVfs(package);
        using HyperaGameHost host = Load(archive, new InMemoryWritableStorage());
        SaveStateRestoreResult restored = host.Engine.ImportSaveState(state);
        if (!restored.Succeeded)
        {
            throw new InvalidOperationException($"The save state is refused: {restored}");
        }

        Play(host.Engine, inputs.Skip(StateAt(inputs)));
        return Printed(host.Engine);
    }

    private static string PlayLoad(string sample, string[] inputs)
    {
        var storage = new InMemoryWritableStorage();
        string saves = Path.Combine(sample, Saves);
        foreach (string file in Directory.EnumerateFiles(saves, "*", SearchOption.AllDirectories))
        {
            storage.WriteAllBytes(Path.GetRelativePath(saves, file).Replace('\\', '/'), File.ReadAllBytes(file));
        }

        using var archive = new HepArchiveVfs(Path.Combine(sample, Package));
        using HyperaGameHost host = Load(archive, storage);
        host.Engine.StartSystemFlow();
        Play(host.Engine, inputs);
        return Printed(host.Engine);
    }

    private static void WriteText(string folder, string file, string text) =>
        File.WriteAllText(Path.Combine(folder, file), text, new UTF8Encoding(false));

    private static void CopyDirectory(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
