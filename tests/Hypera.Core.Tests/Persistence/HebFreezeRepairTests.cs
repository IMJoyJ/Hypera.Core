using System.Collections.Immutable;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

/// <summary>
/// Packages that miss nothing a game needs, and files that are read the same however the engine is configured.
/// </summary>
public sealed class HebFreezeRepairTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("hypera_heb5f_").FullName;

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private string Write(string path, string text)
    {
        string full = Path.Combine(_work, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(true));
        return full;
    }

    private static string Play(IVirtualFileSystem vfs)
    {
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = true,
            WritableStorage = new InMemoryWritableStorage(),
        });
        host.Engine.Step(1_000_000);
        return string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines()) + $"\n[{host.Engine.Status}]";
    }

    private static BytecodeModule Compile(string erb, string? erh = null, CompilerOptions? options = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        if (erh is not null)
        {
            vfs.AddFile("ERB/HEAD.ERH", erh);
        }

        return new ErbProjectCompiler(options ?? CompilerOptions.Default).CompileProject(vfs, throwOnError: true).Module;
    }

    [Fact]
    public void CompiledOnlyPackage_KeepsTheDataBesideTheScripts_AndNothingElseOfThoseFolders()
    {
        Write("game/A.ERH", "#DIM GRID, 5\n");
        Write("game/ERB/GRID.erd", "1,right\n");
        Write("game/ERH/GRID.als", "1,east\n");
        Write("game/ERB/notes.txt", "secret");
        Write("game/ERB/main.erb.bak", "@OLD\n");
        Write("game/ERB/MAIN.ERB", "@SYSTEM_TITLE\nGRID:1 = 7\nPRINTFORML %ERDNAME(GRID, 1)% {GETVAR(\"GRID:right\")}\nQUIT\n");
        string game = Path.Combine(_work, "game");
        string package = Path.Combine(_work, "game.hep");

        HebCorpus.Pack(game, package);

        using var folder = new PhysicalDirectoryVfs(game);
        using var archive = new HepArchiveVfs(package);
        Assert.Equal("right 7\n[Completed]", Play(folder));
        Assert.Equal("right 7\n[Completed]", Play(archive));
        Assert.Equal(
            ["ERB/GRID.erd", "ERH/GRID.als"],
            archive.EnumerateFiles().Where(SourceFolderFiles.IsInSourceFolder).Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(
            ["ERB/main.erb.bak", "ERB/notes.txt"],
            folder.EnumerateFiles().Where(SourceFolderFiles.IsLeftBehind).Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SearchSubdirectory", "CSV/sub/Chara5.csv", "番号,5\n名前,Alice\n", "ADDCHARA 5\nPRINTFORML %NAME:0%", "Alice")]
    [InlineData("CompatiCALLNAME", "CSV/Chara5.csv", "番号,5\n名前,Alice\n", "ADDCHARA 5\nPRINTFORML <%CALLNAME:0%>", "<Alice>")]
    public void OptionsThatDecideHowDataIsRead_ComeFromTheFile(
        string option, string file, string content, string script, string printed)
    {
        CompilerOptions compiled = CompilerOptionsOverride.FromJson($"{{\"{option}\":true}}")!.ApplyTo(CompilerOptions.Default);
        var vfs = new CompilerMemoryVfs()
            .AddFile(file, content)
            .AddFile("ERB/MAIN.ERB", $"@SYSTEM_TITLE\n{script}\nQUIT\n");
        BytecodeModule module = new ErbProjectCompiler(compiled).CompileProject(vfs, throwOnError: true).Module;
        var published = new CompilerMemoryVfs()
            .AddFile(file, content)
            .AddBinaryFile("game.heb", BytecodeSerializer.Serialize(module));

        Assert.Equal(printed + "\n[Completed]", Play(published));
    }

    [Fact]
    public void EveryOptionThatMattersWhileRunning_SurvivesTheFile()
    {
        // Every switch turned over; the three that only decide warnings are not stored.
        var changed = new CompilerOptions
        {
            IgnoreCase = false, CompatiFunctionNoIgnoreCase = true, SystemAllowFullSpace = false,
            SystemIgnoreTripleSymbol = true, ReplaceContinuationBR = "|", CompatiErrorLine = true, CompatiRAND = true,
            SifBlankLineBehavior = SifBlankLineBehavior.EramakerBlankLineConsumesCondition,
            CompatiCALLNAME = true, CompatiFuncArgOptional = true, CompatiFuncArgAutoConvert = true,
            CompatiSPChara = true, CompatiCallEvent = true, CompatiLinefeedAs1739 = true,
            TimesNotRigorousCalculation = true, SystemNoTarget = true, SystemIgnoreStringSet = true,
            ReduceArgumentOnLoad = ReduceArgumentOnLoadFlag.YES, IgnoreUncalledFunction = false,
            FunctionNotFoundWarning = DisplayWarningFlag.ONCE, AllowFunctionOverloading = false,
            WarnFunctionOverloading = false, WarnNormalFunctionOverloading = true, CheckDuplicateIdentifier = true,
            UseRenameFile = true, UseReplaceFile = false, SearchSubdirectory = true, SortWithFilename = true,
            UseERD = false, VarsizeDimConfig = true, IncludeDotDirectories = true, UseScopedVariableInstruction = true,
            UseNewRandom = true, UseButtonFocusBackgroundColor = true, SkiaRealNumericProfile = true,
            OptimizationProfile = BytecodeOptimizationProfile.Release, StripDebugStatements = true,
            AdceElideBoundsChecks = true, ForceDiscardDeadArgParams = true, CompactInstructions = false,
        };
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n", options: changed);

        BytecodeModule read = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(module).AsSpan());

        Assert.Equal(changed, read.CompilerOptions);
    }

    /// <summary>A file of an engine that did not yet have a built-in of the name the game uses for itself.</summary>
    [Fact]
    public void CsvFileOfAVariableThatTheFileCallsTheGamesOwn_StaysTheGames()
    {
        const string Script = "@SYSTEM_TITLE\nPRINTFORML {GETNUM(NOITEX, \"sad\")}\nQUIT\n";
        BytecodeModule module = Compile(Script.Replace("GETNUM(NOITEX, \"sad\")", "1"), "#DIM NOITEX, 10\n");
        VariableSlotDescriptor builtin = module.StaticVariables.Single(static v => v.Name == "NOITEM");
        VariableSlotDescriptor own = module.StaticVariables.Single(static v => v.Name == "NOITEX");
        // Make the file one that knows no built-in NOITEM and a game variable of that name.
        VariableSlotDescriptor[] variables = ImmutableCollectionsMarshal.AsArray(module.StaticVariables)!;
        variables[Array.IndexOf(variables, builtin)] = builtin with { Name = "NOITEZ", IsGameDefined = true, Scope = VariableScopeKind.GlobalDim };
        variables[Array.IndexOf(variables, own)] = own with { Name = "NOITEM" };
        byte[] heb = BytecodeSerializer.Serialize(module);
        var published = new CompilerMemoryVfs().AddFile("CSV/NOITEM.csv", "4,sad\n").AddBinaryFile("game.heb", heb);

        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(published);

        Assert.True(host.Engine.Variables is VariableStore store && store.TryResolveKeywordIndex("NOITEM", 0, "sad", out long index) && index == 4);
    }

    [Fact]
    public void ZipEntryWithDamagedBytes_IsRefused()
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = zip.CreateEntry("data.txt", CompressionLevel.NoCompression).Open();
            entry.Write("unchanged"u8);
        }

        byte[] data = bytes.ToArray();
        int at = data.AsSpan().IndexOf("unchanged"u8);
        data[at] ^= 1;

        using var vfs = new ZipArchiveVfs(new MemoryStream(data));
        Assert.Throws<InvalidDataException>(() => vfs.ReadAllBytes("data.txt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PackageThatSaysItIsCompiled_NeverRunsTheSourceInstead(bool damaged)
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nPRINTL compiled\nQUIT\n"));
        if (damaged)
        {
            // The version field, so that the file looks old.
            heb[4] = 1;
        }

        string package = Path.Combine(_work, "game.hep");
        var entries = new List<(string, byte[])> { ("ERB/MAIN.ERB", "@SYSTEM_TITLE\nPRINTL source\nQUIT\n"u8.ToArray()) };
        if (damaged)
        {
            entries.Add(("game.heb", heb));
        }

        using (var output = File.Create(package))
        {
            HepPackageWriter.PackEntries(entries, output, includesPrebuiltBytecode: true);
        }

        using var vfs = new HepArchiveVfs(package);
        if (damaged)
        {
            // An old version with source beside it is compiled anew and announced; a wrong checksum is not.
            Assert.Equal("source\n[Completed]", Play(vfs).Split('\n', 2)[1]);
        }
        else
        {
            Assert.Contains("game.heb", Assert.Throws<InvalidDataException>(() => Play(vfs)).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DamagedBytecodeInAPackage_IsAnErrorAndNeverTheSource()
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile("@SYSTEM_TITLE\nPRINTL compiled\nQUIT\n"));
        var bytes = new MemoryStream();
        HepPackageWriter.PackEntries(
            [("ERB/MAIN.ERB", "@SYSTEM_TITLE\nPRINTL source\nQUIT\n"u8.ToArray()), ("game.heb", heb)],
            bytes, compress: false, includesPrebuiltBytecode: true);
        byte[] package = bytes.ToArray();
        package[package.AsSpan().IndexOf(heb) + heb.Length - 1] ^= 1;
        string path = Path.Combine(_work, "damaged.hep");
        File.WriteAllBytes(path, package);

        using var vfs = new HepArchiveVfs(path);
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => Play(vfs));

        Assert.Contains("game.heb", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Modules that compile, or compiled with an older engine, and that no reader would take.</summary>
    [Theory]
    [InlineData("HUGE")]
    [InlineData("LONGMACRO")]
    [InlineData("NOITEM")]
    public void RefusalOfTheWriter_NamesWhatToChange(string name)
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n", "#DIM HUGE, 10\n#DEFINE LONGMACRO 1\n");
        VariableSlotDescriptor[] variables = ImmutableCollectionsMarshal.AsArray(module.StaticVariables)!;
        if (name == "LONGMACRO")
        {
            string[] bodies = ImmutableCollectionsMarshal.AsArray(module.DefinedMacroBodies)!;
            bodies[module.DefinedMacros.IndexOf(name)] = new string('1', 100_000);
        }
        else
        {
            int at = Array.FindIndex(variables, v => v.Name == name);
            variables[at] = name == "HUGE" ? variables[at] with { Dimensions = [20_000, 20_000] } : variables[at] with { IsConst = true };
        }

        Exception refused = Assert.ThrowsAny<Exception>(() => BytecodeSerializer.Serialize(module));

        Assert.Contains("'" + name + "'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void VerifyingAModule_AllocatesNoTextForEveryVariable()
    {
        BytecodeModule module = Compile("@SYSTEM_TITLE\nQUIT\n", string.Concat(Enumerable.Range(0, 2000)
            .Select(static i => $"#DIM {new string('V', 2000)}{i}\n")));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(BytecodeVerifier.TryVerify(module, null, out string? error), error);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // A text for every variable would be more than 8 MB.
        Assert.True(allocated < 2_000_000, $"{allocated:N0} bytes");
    }

    [Fact]
    public void WritingOverAFile_LeavesItWhenTheWriteFails()
    {
        string target = Write("out.heb", "older");

        Assert.Throws<InvalidOperationException>(() => AtomicFile.Write(target, static stream =>
        {
            stream.WriteByte(1);
            throw new InvalidOperationException();
        }));

        Assert.Equal("older", File.ReadAllText(target));
        Assert.Single(Directory.GetFiles(_work));
    }
}
