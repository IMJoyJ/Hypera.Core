using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.PluginTestDirectory;

namespace Hypera.Tests.Plugins;

public sealed class PluginPackageTests : IDisposable
{
    private readonly PluginTestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("""{""", "HPX1001", "")]
    [InlineData("""[]""", "HPX1001", "")]
    [InlineData("""{"schema":1,"version":"1.0.0","engine":"6.0"}""", "HPX1002", "id")]
    [InlineData("""{"schema":1,"id":7,"version":"1.0.0","engine":"6.0"}""", "HPX1003", "id")]
    [InlineData("""{"schema":2,"id":"a","version":"1.0.0","engine":"6.0"}""", "HPX1004", "schema")]
    [InlineData("""{"schema":1,"id":"../a","version":"1.0.0","engine":"6.0"}""", "HPX1005", "id")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0","engine":"6.0"}""", "HPX1006", "version")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6"}""", "HPX1007", "engine")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","name":""}""", "HPX1008", "name")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","name":"\u202eabc"}""", "HPX1008", "name")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","author":"a\u200bb"}""", "HPX1008", "author")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","priority":1.5}""", "HPX1003", "priority")]
    [InlineData("""{"schema":1,"id":"a","id":"b","version":"1.0.0","engine":"6.0"}""", "HPX1010", "id")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","instructions":[{"name":"1X","handler":"H"}]}""", "HPX1011", "instructions[0].name")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","instructions":[{"name":"X","handler":"H"},{"name":"x","handler":"H"}]}""", "HPX1012", "instructions[1].name")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","instructions":[{"name":"HPR_X","handler":"H"}]}""", "HPX1013", "instructions[0].name")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","instructions":[{"name":"X","params":["BOOL b"],"handler":"H"}]}""", "HPX1014", "instructions[0].params[0]")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","instructions":[{"name":"X","returns":"REAL","handler":"H"}]}""", "HPX1015", "instructions[0].returns")]
    [InlineData("""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","instructions":[{"name":"X"}]}""", "HPX1002", "instructions[0].handler")]
    [InlineData("""{"schema":1,"id":"\ud800","version":"1.0.0","engine":"6.0"}""", "HPX1001", "")]
    public void Manifest_ReportsTheFieldAndTheReason(string json, string code, string field)
    {
        Assert.False(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), "p", out PluginManifest? manifest, out ImmutableArray<Diagnostic> problems));

        Assert.Null(manifest);
        Diagnostic problem = Assert.Single(problems, p => p.Code == code);
        Assert.Contains(field, problem.Message);
        AssertLocalized(problem);
    }

    [Theory]
    [InlineData("name", "Safe plugin \u202Exph.0.0.1 liva")]
    [InlineData("name", "\u200B\u200B")]
    [InlineData("name", "two\\nlines")]
    [InlineData("name", "\u3164")]
    [InlineData("name", "\uFE0F")]
    [InlineData("author", "\u2028\u2028x")]
    [InlineData("author", "a\u2066b\u2069")]
    public void Manifest_RefusesNamesThatHideOrTurnText(string field, string value)
    {
        string json = $$"""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","{{field}}":"{{value}}"}""";

        Assert.False(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), "p", out _, out ImmutableArray<Diagnostic> problems));

        Diagnostic problem = Assert.Single(problems);
        Assert.Equal("HPX1008", problem.Code);
        Assert.Contains(field, problem.Message);
        AssertLocalized(problem);
    }

    [Fact]
    public void Manifest_TrimsNamesAndCountsAtMostEightyCharacters()
    {
        static string Json(string name) => $$"""{"schema":1,"id":"a","version":"1.0.0","engine":"6.0","name":"{{name}}"}""";
        string eighty = new('灯', 78);

        Assert.True(PluginManifest.TryParse(Encoding.UTF8.GetBytes(Json($"  {eighty}葛\uDB40\uDD00  ")), null, out PluginManifest? manifest, out _));
        Assert.Equal(eighty + "葛\U000E0100", manifest.Name);
        Assert.False(PluginManifest.TryParse(Encoding.UTF8.GetBytes(Json(new string('W', 81))), null, out _, out var problems));
        Assert.Equal("HPX1008", Assert.Single(problems).Code);
    }

    [Fact]
    public void Open_AbsurdTextSizeInASource_DoesNotThrow()
    {
        string folder = Plugin(_dir.Root, "p", Manifest("a"), "@FADE_MAIN(ARG, ARG:1)\nLOCALS = %\"x\" * 4096 * 4096 * 64%\n");

        Assert.Equal("a", PluginPackage.Open(folder).Id);
    }

    [Fact]
    public void Open_GlobalRefBeforeTheFirstFunction_IsAProblemOnThatLine()
    {
        PluginLoadResult result = PluginPackage.Open(Plugin(_dir.Root, "p", Manifest("a"), Script.Replace("@FADE_MAIN", "#DIMS REF P3, ,\n@FADE_MAIN") + "P3:3 += 58\n"));

        Assert.Null(result.Package);
        Diagnostic problem = Assert.Single(result.Problems, p => p.Code == "ERA1509");
        Assert.Equal(1, problem.Span.StartLine);
    }

    [Fact]
    public void Open_ListsOnlySoManyProblems_AndSaysHowManyMore()
    {
        string script = Script + string.Concat(Enumerable.Range(0, 2000).Select(i => $"@F{i}\nX = NOSUCH{i}\n"));

        ImmutableArray<Diagnostic> problems = PluginPackage.Open(Plugin(_dir.Root, "p", Manifest("a"), script)).Problems;

        Assert.Equal(101, problems.Length);
        Assert.Equal("HPX1106", problems[^1].Code);
        AssertLocalized(problems[^1]);
    }

    [Fact]
    public void Manifest_UnknownFieldsOnlyWarn()
    {
        string json = """{"schema":1,"id":"a.b-c","version":"1.10.2","engine":"6.1","hooks":[],"instructions":[{"name":"X","returns":"str","params":["STR... rest"],"handler":"H","group":"g","cost":1}]}""";

        Assert.True(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), null, out PluginManifest? manifest, out var problems));

        Assert.Equal(["HPX1016", "HPX1016"], problems.Select(p => p.Code));
        Assert.All(problems, p => Assert.Equal(DiagnosticSeverity.Warning, p.Severity));
        Assert.Equal(new PluginVersion(1, 10, 2), manifest.Version);
        Assert.Equal(new Version(6, 1), manifest.Engine);
        PluginInstruction instruction = Assert.Single(manifest.Instructions);
        Assert.Equal(ExtensionValueKind.Str, instruction.Signature.ReturnKind);
        Assert.True(instruction.Signature.IsVariadic);
        Assert.Equal("g", instruction.Group);
    }

    [Fact]
    public void FolderAndHpx_HaveTheSameFingerprint_AndPackingIsDeterministic()
    {
        string folder = Plugin(_dir.Root, "one", Manifest("alice.fade"));
        string copy = Plugin(_dir.Sub("elsewhere"), "other-name", Manifest("alice.fade"));
        File.WriteAllText(Path.Combine(copy, "emuera.config"), "大文字小文字の違いを無視する:NO\n");
        string first = Path.Combine(_dir.Root, "first.hpx");
        string second = Path.Combine(_dir.Root, "second.hpx");

        PluginLoadResult loose = PluginPackageWriter.Pack(folder, first);
        PluginPackageWriter.Pack(copy, second);
        PluginLoadResult packed = PluginPackage.Open(first);

        Assert.Empty(HostProblems(loose));
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
        Assert.NotNull(packed.Package);
        Assert.Equal(loose.Package!.Fingerprint, packed.Package.Fingerprint);
        Assert.Equal(64, packed.Package.Fingerprint.Length);
        Assert.Equal("alice.fade", packed.Package.Id);
        Assert.Contains(packed.Package.Module.Functions, f => f.Name == "FADE_MAIN");
        Assert.Equal(File.ReadAllBytes(first), PluginPackageWriter.ToBytes(packed.Package));
    }

    [Fact]
    public void UncalledFunctionsKeepTheirBodies()
    {
        string folder = Plugin(_dir.Root, "p", Manifest("a"), Script + "@UNUSED\nPRINTL kept\n");

        PluginPackage package = PluginPackage.Open(folder).Package!;

        Assert.True(package.Module.Functions.Single(f => f.Name == "UNUSED").InstructionCount > 1);
    }

    [Theory]
    [InlineData("""{"name":"X","handler":"NOPE"}""", "@H\n", "HPX1120")]
    [InlineData("""{"name":"X","returns":"INT","handler":"H"}""", "@H\n", "HPX1123")]
    [InlineData("""{"name":"X","returns":"STR","handler":"H"}""", "@H\n#FUNCTION\nRETURNF 1\n", "HPX1123")]
    [InlineData("""{"name":"X","handler":"H"}""", "@H\n#FUNCTION\nRETURNF 1\n", "HPX1124")]
    [InlineData("""{"name":"X","params":["INT a","INT b"],"handler":"H"}""", "@H(ARG)\n", "HPX1125")]
    [InlineData("""{"name":"X","params":["STR a"],"handler":"H"}""", "@H(ARG)\n", "HPX1126")]
    [InlineData("""{"name":"X","params":["REF a"],"handler":"H"}""", "@H(ARG)\n", "HPX1126")]
    [InlineData("""{"name":"X","params":["INT a"],"handler":"H"}""", "@H(R)\n#DIM REF R\n", "HPX1126")]
    [InlineData("""{"name":"X","params":["REF a"],"handler":"H"}""", "@H\n", "HPX1126")]
    [InlineData("""{"name":"X","params":["REF a?"],"handler":"H"}""", "@H(R)\n#DIM REF R\n", "HPX1127")]
    [InlineData("""{"name":"X","handler":"EVENTFIRST"}""", "@EVENTFIRST\n", "HPX1122")]
    public void HandlerThatCannotServeTheDeclaration_IsRefused(string instruction, string script, string code)
    {
        string folder = Plugin(_dir.Root, "p", Manifest("a", instructions: instruction), script);

        PluginLoadResult result = PluginPackage.Open(folder);

        Assert.Null(result.Package);
        Assert.Equal("a", result.Id);
        AssertLocalized(Assert.Single(result.Problems, p => p.Code == code));
    }

    [Theory]
    [InlineData("""{"name":"X","params":["INT... values"],"handler":"H"}""", "@H\nRESULT = ARG:0 + ARG:1\n")]
    [InlineData("""{"name":"X","params":["STR a","INT b"],"handler":"H"}""", "@H\nRESULTS = %ARGS:0%\n")]
    [InlineData("""{"name":"X","params":["INT a","STR b?"],"handler":"H"}""", "@H(ARG, ARGS)\n")]
    [InlineData("""{"name":"X","params":["REF a","REFS b"],"handler":"H"}""", "@H(R, S)\n#DIM REF R\n#DIMS REF S\n")]
    [InlineData("""{"name":"X","returns":"STR","params":["INT a"],"handler":"H"}""", "@H(ARG)\n#FUNCTIONS\nRETURNF \"x\"\n")]
    public void HandlerThatCanServeTheDeclaration_IsAccepted(string instruction, string script)
    {
        PluginLoadResult result = PluginPackage.Open(Plugin(_dir.Root, "p", Manifest("a", instructions: instruction), script));

        Assert.Empty(HostProblems(result));
        Assert.NotNull(result.Package);
    }

    [Fact]
    public void ForbiddenDeclarations_AreRefused()
    {
        var charaData = new VariableSlotDescriptor(1, "AFFECTION", VariableValueKind.Int, VariableScopeKind.CharacterDim, [1], IsCharaData: true);
        var reserved = new VariableSlotDescriptor(2, "HPR_COUNT", VariableValueKind.Int, VariableScopeKind.GlobalDim, [1]);

        ImmutableArray<Diagnostic> problems = Validate(m => m with
        {
            Variables = [charaData, reserved],
            Macros = ["HPR_MACRO"],
            Functions = [.. m.Functions, m.Functions[0] with { FunctionId = 1, Name = "HPR_HELPER" }],
        });

        Assert.Equal(["HPX1131", "HPX1132", "HPX1132", "HPX1132"], problems.Select(p => p.Code).Order());
        Assert.All(problems, AssertLocalized);
    }

    [Fact]
    public void BuiltinNameAndEventFunction_OnlyWarn()
    {
        string folder = Plugin(
            _dir.Root,
            "p",
            Manifest("a", instructions: """{"name":"PRINTL","handler":"H"}"""),
            "@H\n@EVENTFIRST\n");

        PluginLoadResult result = PluginPackage.Open(folder);

        Assert.NotNull(result.Package);
        Assert.Equal(["HPX1133", "HPX1134"], HostProblems(result).Select(p => p.Code).Order());
        Assert.All(HostProblems(result), AssertLocalized);
    }

    [Fact]
    public void PluginThatDeclaresWhatItProvides_IsRefused()
    {
        ImmutableArray<Diagnostic> problems = Validate(m => m with
        {
            Imports = [new ExtensionImport(new ExtensionSignature("fade", ExtensionValueKind.None, [], false), IsUsed: true)],
        });

        AssertLocalized(Assert.Single(problems, p => p.Code == "HPX1130"));
    }

    [Fact]
    public void VariadicHandlerWithParameters_WarnsThatFurtherArgumentsAreDropped()
    {
        string instruction = """{"name":"X","params":["INT... values"],"handler":"H"}""";

        PluginLoadResult result = PluginPackage.Open(Plugin(_dir.Root, "p", Manifest("a", instructions: instruction), "@H(ARG, ARG:1)\n"));

        Assert.NotNull(result.Package);
        AssertLocalized(Assert.Single(result.Problems, p => p.Code == "HPX1128"));
    }

    [Fact]
    public void HpxBytes_CanBeOpenedWithoutAPath()
    {
        PluginPackage folder = PluginPackage.Open(Plugin(_dir.Root, "p", Manifest("a"))).Package!;

        PluginLoadResult result = PluginPackage.Open(new MemoryStream(PluginPackageWriter.ToBytes(folder)), "imported.hpx");

        Assert.Equal(folder.Fingerprint, result.Package!.Fingerprint);
    }

    [Fact]
    public void CompileError_IsReportedWithItsSource()
    {
        PluginLoadResult result = PluginPackage.Open(Plugin(_dir.Root, "p", Manifest("a"), "@FADE_MAIN\nIF 1\n"));

        Assert.Null(result.Package);
        Assert.Contains(result.Problems, p => p.Severity == DiagnosticSeverity.Error && p.Code.StartsWith("ERA", StringComparison.Ordinal));
    }

    [Fact]
    public void TraversalPathInHpx_IsRefused()
    {
        using var output = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [("plugin.json", Encoding.UTF8.GetBytes(Manifest("a"))), ("zz/evil", [1])],
            output,
            new HepWriteOptions { Compress = false });
        byte[] bytes = output.ToArray();
        int at = bytes.AsSpan().IndexOf("zz/evil"u8);
        "../evil"u8.CopyTo(bytes.AsSpan(at));

        Diagnostic problem = OpenFile(bytes);

        Assert.Equal("HPX1102", problem.Code);
        Assert.Contains("traversal", problem.Message);
    }

    [Fact]
    public void OversizedHpxEntry_IsRefused()
    {
        using var output = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [("plugin.json", Encoding.UTF8.GetBytes(Manifest("a"))), ("plugin.heb", new byte[32 * 1024 * 1024 + 1])],
            output);

        Diagnostic problem = OpenFile(output.ToArray());

        Assert.Equal("HPX1102", problem.Code);
        Assert.Contains("plugin.heb", problem.Message);
    }

    [Fact]
    public void ExtraEntry_CorruptBytes_AndBadBytecode_AreRefused()
    {
        byte[] manifest = Encoding.UTF8.GetBytes(Manifest("a"));
        Assert.Equal("HPX1103", OpenFile(Pack(("plugin.json", manifest), ("run.dll", [1]))).Code);
        Assert.Equal("HPX1104", OpenFile(Pack(("plugin.json", manifest))).Code);
        Assert.Equal("HPX1107", OpenFile(Pack(("plugin.json", manifest), ("plugin.heb", [1, 2, 3]))).Code);
        Assert.Equal("HPX1102", OpenFile([1, 2, 3, 4, 5, 6, 7, 8]).Code);

        string hpx = Path.Combine(_dir.Root, "ok.hpx");
        PluginPackageWriter.Pack(Plugin(_dir.Root, "p", Manifest("a")), hpx);
        byte[] bytes = File.ReadAllBytes(hpx);
        bytes[HepHeaderV2.SizeInBytes + 3] ^= 0x40;
        Assert.Equal("HPX1102", OpenFile(bytes).Code);
    }

    [Fact]
    public void OversizedFolderFiles_AreRefused_AndOtherFilesAreNotRead()
    {
        string folder = Plugin(_dir.Root, "p", Manifest("a"));
        File.WriteAllBytes(Path.Combine(folder, "readme.bin"), new byte[20 * 1024 * 1024]);
        Assert.NotNull(PluginPackage.Open(folder).Package);

        File.WriteAllBytes(Path.Combine(folder, "plugin.json"), new byte[300 * 1024]);
        AssertLocalized(Assert.Single(PluginPackage.Open(folder).Problems, p => p.Code == "HPX1105"));
    }

    private sealed record Parts(
        ImmutableArray<FunctionDescriptor> Functions,
        ImmutableArray<VariableSlotDescriptor> Variables,
        ImmutableArray<string> Macros,
        ImmutableArray<ExtensionImport> Imports);

    /// <summary>
    /// Validates a module that the compiler need not be able to produce, as a hostile <c>.hpx</c> can carry one.
    /// </summary>
    private ImmutableArray<Diagnostic> Validate(Func<Parts, Parts> change)
    {
        PluginPackage package = PluginPackage.Open(Plugin(_dir.Root, "base", Manifest("a"))).Package!;
        Parts parts = change(new Parts(package.Module.Functions, [], [], []));
        var module = new BytecodeModule
        {
            Header = package.Module.Header,
            Functions = parts.Functions,
            StaticVariables = parts.Variables,
            DefinedMacros = parts.Macros,
            ExtensionImports = parts.Imports,
        };
        return PluginValidator.Validate(package.Manifest, module, "p");
    }

    /// <summary>The plugin checks' own problems; the compiler may add warnings of its own.</summary>
    private static IEnumerable<Diagnostic> HostProblems(PluginLoadResult result) =>
        result.Problems.Where(p => p.Code.StartsWith("HPX", StringComparison.Ordinal));

    private static byte[] Pack(params (string, byte[])[] entries)
    {
        using var output = new MemoryStream();
        HepPackageWriter.PackEntriesV2(entries, output);
        return output.ToArray();
    }

    private Diagnostic OpenFile(byte[] bytes)
    {
        string path = Path.Combine(_dir.Root, "bad.hpx");
        File.WriteAllBytes(path, bytes);
        PluginLoadResult result = PluginPackage.Open(path);
        Assert.Null(result.Package);
        Diagnostic problem = Assert.Single(result.Problems);
        AssertLocalized(problem);
        return problem;
    }

    /// <summary>The English entry gives the built-in message, and the other locales have their own.</summary>
    private static void AssertLocalized(Diagnostic problem)
    {
        using var localizer = new HyperaLocalizer();
        string english = problem.FormatMessage(localizer, "en");
        Assert.Equal(problem.Message, english);

        Assert.NotEqual(english, problem.FormatMessage(localizer, "ja"));
        Assert.NotEqual(english, problem.FormatMessage(localizer, "zh-CN"));
    }

    [Fact]
    public void VariableNamesThatAreTooLongTogether_AreRefused()
    {
        BytecodeModule module = LinkerTestKit.Module(CompilerOptions.Default, PluginTestDirectory.Script, "#DIM SHARED\n");
        VariableSlotDescriptor template = module.StaticVariables.Single(v => v.Name == "SHARED");
        int next = module.StaticVariables.Max(v => v.SlotId) + 1;
        string name = new('A', 32_768);
        BytecodeModule crafted = WithVariables(module,
            [.. module.StaticVariables, .. Enumerable.Range(0, 400).Select(i => template with { SlotId = next + i, Name = name })]);
        byte[] manifest = Encoding.UTF8.GetBytes(Manifest("a"));

        PluginLoadResult result = PluginPackage.Open(
            new MemoryStream(LinkerTestKit.Hpx(manifest, BytecodeSerializer.Serialize(crafted))), "a.hpx");

        Assert.Null(result.Package);
        Diagnostic problem = Assert.Single(result.Problems);
        Assert.Equal("HPX1137", problem.Code);
        Assert.Contains("8000000", problem.Message);
        Assert.InRange(problem.Message.Length, 0, 400);
        AssertLocalized(problem);
    }

    [Theory]
    [InlineData(19, null)]
    [InlineData(21, "HPX1136")]
    public void VariablesWithTooManyElementsTogether_AreRefused(int millions, string? code)
    {
        string root = Plugin(_dir.Root, "p", Manifest("a"));
        File.WriteAllText(
            Path.Combine(root, "ERB", "main.ERH"),
            string.Concat(Enumerable.Range(0, millions).Select(i => $"#DIM GLOBAL SAVEDATA X{i}, 1000, 1000\n")),
            new UTF8Encoding(true));

        PluginLoadResult result = PluginPackage.Open(root);

        Assert.Equal(code, HostProblems(result).Select(p => p.Code).SingleOrDefault());
        Assert.Equal(code is null, result.Package is not null);
        if (code is not null)
        {
            Diagnostic problem = HostProblems(result).Single();
            Assert.Contains("20000000", problem.Message);
            Assert.Contains("'X", problem.Message);
            AssertLocalized(problem);
        }
    }

    [Fact]
    public void CallSharp_IsReportedWithFileLineAndPlugin()
    {
        string root = Plugin(_dir.Root, "p", Manifest("a.b"), "@FADE_MAIN(ARG, ARG:1)\nCALLSHARP DeleteFiles, \"C:/\"\n");

        PluginLoadResult result = PluginPackage.Open(root);

        Assert.NotNull(result.Package);
        Diagnostic problem = Assert.Single(HostProblems(result));
        Assert.Equal(("HPX1135", DiagnosticSeverity.Warning, 2), (problem.Code, problem.Severity, problem.Span.StartLine));
        Assert.Equal("ERB/main.ERB", problem.FilePath, ignoreCase: true);
        Assert.Contains("'a.b'", problem.Message);
        Assert.Contains("DeleteFiles", problem.Message);
        AssertLocalized(problem);
    }

    private static BytecodeModule WithVariables(BytecodeModule module, ImmutableArray<VariableSlotDescriptor> variables) => new()
    {
        Header = module.Header,
        ModuleFlags = module.ModuleFlags,
        CompilerOptions = module.CompilerOptions,
        ReplaceConfig = module.ReplaceConfig,
        Instructions = module.Instructions,
        DenseIntJumpTables = module.DenseIntJumpTables,
        SparseIntJumpTables = module.SparseIntJumpTables,
        StringJumpTables = module.StringJumpTables,
        IntConstants = module.IntConstants,
        StringConstants = module.StringConstants,
        Functions = module.Functions,
        EventGroups = module.EventGroups,
        StaticVariables = variables,
        DefinedMacros = module.DefinedMacros,
        DefinedMacroBodies = module.DefinedMacroBodies,
        SourceMap = module.SourceMap,
        DefaultFunctionStaticSizes = module.DefaultFunctionStaticSizes,
    };
}
