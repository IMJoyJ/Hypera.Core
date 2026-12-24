using Xunit;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Tests.Compiler;

namespace Hypera.Tests.Persistence;

public sealed class HebV5FormatTests : IDisposable
{
    private const int AreaOffset = BytecodeModuleHeader.SizeInBytes;
    private const string Script = "@SYSTEM_TITLE\nPRINTFORML answer {6 * 7}\nQUIT\n";

    private readonly string _work = Directory.CreateTempSubdirectory("hypera_heb5_").FullName;

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private static BytecodeModule Compile(string erb = Script, CompilerOptions? options = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/MAIN.ERB", erb);
        return new ErbProjectCompiler(options ?? CompilerOptions.Default).CompileProject(vfs, throwOnError: true).Module;
    }

    private static BytecodeModule Copy(
        BytecodeModule m,
        ImmutableArray<ExtensionImport>? imports = null,
        ImmutableArray<string>? features = null,
        ImmutableArray<FunctionDescriptor>? functions = null,
        ImmutableArray<VariableSlotDescriptor>? variables = null,
        ImmutableArray<Instruction>? instructions = null) => new()
        {
            Header = m.Header,
            ModuleFlags = m.ModuleFlags,
            CompilerOptions = m.CompilerOptions,
            ReplaceConfig = m.ReplaceConfig,
            Instructions = instructions ?? m.Instructions,
            DenseIntJumpTables = m.DenseIntJumpTables,
            SparseIntJumpTables = m.SparseIntJumpTables,
            StringJumpTables = m.StringJumpTables,
            IntConstants = m.IntConstants,
            StringConstants = m.StringConstants,
            Functions = functions ?? m.Functions,
            EventGroups = m.EventGroups,
            StaticVariables = variables ?? m.StaticVariables,
            DefinedMacros = m.DefinedMacros,
            ExtensionImports = imports ?? m.ExtensionImports,
            RequiredFeatures = features ?? m.RequiredFeatures,
            SourceMap = m.SourceMap,
            DefaultFunctionStaticSizes = m.DefaultFunctionStaticSizes,
        };

    private static byte[] Section(string tag, bool required, ushort version, byte[] payload)
    {
        byte[] section = new byte[16 + payload.Length];
        Encoding.ASCII.GetBytes(tag, section);
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(4), (ushort)(required ? 1 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(6), version);
        BinaryPrimitives.WriteUInt64LittleEndian(section.AsSpan(8), (ulong)payload.Length);
        payload.CopyTo(section, 16);
        return section;
    }

    /// <summary>Puts a section at the front of the extension area, as a later writer might.</summary>
    private static byte[] Inject(byte[] heb, byte[] section)
    {
        byte[] result = [.. heb[..(AreaOffset + 4)], .. section, .. heb[(AreaOffset + 4)..]];
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(AreaOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(AreaOffset), count + 1);
        return result;
    }

    private static byte[] WithVersion(byte[] heb, ushort version)
    {
        byte[] copy = [.. heb];
        BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(4), version);
        return copy;
    }

    private static BytecodeCompatibilityException Refusal(byte[] heb, BytecodeReadOptions? options = null)
    {
        var ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(heb.AsSpan(), options));
        var refusal = Assert.IsType<BytecodeCompatibilityException>(ex.InnerException);
        Assert.Equal(ex.Message, refusal.Message);
        return refusal;
    }

    private static string Run(HyperaGameHost host)
    {
        host.Engine.StartSystemFlow(SystemPhaseKind.Title);
        for (int i = 0; i < 30 && host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            host.Engine.Step(500_000);
        }

        return string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    private static HyperaGameHost LoadModule(BytecodeModule module) =>
        HyperaGameHost.LoadFromVfs(new CompilerMemoryVfs(), ownsVfs: true, options: null, preloadedModule: module);

    [Fact]
    public void ExtensionSections_RoundTripEveryField()
    {
        BytecodeModule plain = Compile("@SYSTEM_TITLE\nCALL OTHER\nQUIT\n@OTHER\nRETURN\n");
        var imports = ImmutableArray.Create(
            new ExtensionImport(
                new ExtensionSignature(
                    "SCREEN_FADE",
                    ExtensionValueKind.None,
                    [new(ExtensionValueKind.Int, false, "color"), new(ExtensionValueKind.Str, true)],
                    IsVariadic: false),
                IsUsed: true,
                IsForm: true),
            new ExtensionImport(
                new ExtensionSignature(
                    "翻译",
                    ExtensionValueKind.Str,
                    [new(ExtensionValueKind.IntRef, false), new(ExtensionValueKind.StrRef, true, "out")],
                    IsVariadic: true),
                IsUsed: false));
        ImmutableArray<FunctionDescriptor> functions =
        [
            plain.Functions[0] with { Attributes = FunctionAttributes.Exported },
            plain.Functions[1] with { Attributes = FunctionAttributes.Exported | FunctionAttributes.BodyOmitted },
        ];
        BytecodeModule module = Copy(plain, imports, ["later-a", "later-b"], functions);
        var options = new BytecodeReadOptions { SupportedFeatures = new HashSet<string> { "later-a", "later-b" } };

        BytecodeModule loaded = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(module).AsSpan(), options, verify: true);

        Assert.Equal<string>(module.RequiredFeatures, loaded.RequiredFeatures);
        Assert.Equal<ExtensionImport>(imports, loaded.ExtensionImports);
        Assert.Equal(
            imports.SelectMany(static i => i.Signature.Parameters).Select(static p => p.Name),
            loaded.ExtensionImports.SelectMany(static i => i.Signature.Parameters).Select(static p => p.Name));
        Assert.Equal(functions.Select(static f => f.Attributes), loaded.Functions.Select(static f => f.Attributes));
    }

    [Fact]
    public void UnknownOptionalSections_AreSkipped_AndTheGameStillRuns()
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile());
        heb = Inject(heb, Section("NEWS", required: false, 1, new byte[200_000]));
        heb = Inject(heb, Section("FNAT", required: false, 2, [1, 2, 3]));

        using HyperaGameHost host = LoadModule(BytecodeSerializer.Deserialize(heb.AsSpan(), null, verify: true));

        Assert.Contains("answer 42", Run(host));
        Assert.True(BytecodeSerializer.TryReadCompilerOptions(heb, out CompilerOptions? peeked));
        Assert.Equal(host.Module.CompilerOptions, peeked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingFeatureAndUnknownRequiredSection_AreNamed_BeforeAnUnknownOpCodeIsSeen(bool compact)
    {
        BytecodeModule plain = Compile(options: CompilerOptions.Default with { CompactInstructions = compact });
        var verified = new BytecodeReadOptions { VerifyBytecode = true };
        ImmutableArray<Instruction> instructions = plain.Instructions.SetItem(0, plain.Instructions[0] with { Op = (OpCode)60_000 });
        byte[] unknownOp = BytecodeSerializer.SerializeUnchecked(Copy(plain, instructions: instructions));
        var opcodeOnly = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(unknownOp.AsSpan(), verified));
        Assert.Null(opcodeOnly.InnerException);

        BytecodeCompatibilityException feature = Refusal(
            BytecodeSerializer.SerializeUnchecked(Copy(plain, features: ["time-travel"], instructions: instructions)),
            verified);
        Assert.Equal((BytecodeIncompatibility.MissingFeature, "time-travel"), (feature.Reason, feature.Name));

        foreach (ushort version in new ushort[] { 1, 2 })
        {
            string tag = version == 1 ? "HOOK" : "EXTI";
            BytecodeCompatibilityException section = Refusal(Inject(unknownOp, Section(tag, required: true, version, [0])), verified);
            Assert.Equal((BytecodeIncompatibility.UnknownRequiredSection, tag), (section.Reason, section.Name));
        }
    }

    [Fact]
    public void DamagedExtensionAreas_AreRefused()
    {
        BytecodeModule module = Copy(
            Compile(),
            [new ExtensionImport(new ExtensionSignature("FADE", ExtensionValueKind.None, [], false), false)]);
        byte[] heb = BytecodeSerializer.Serialize(module);
        int sectionEnd = AreaOffset + 4 + 16 + (int)BinaryPrimitives.ReadUInt64LittleEndian(heb.AsSpan(AreaOffset + 12));

        static void Refused(byte[] bytes)
        {
            var ex = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(bytes.AsSpan()));
            Assert.Null(ex.InnerException as BytecodeCompatibilityException);
        }

        for (int length = AreaOffset; length < sectionEnd; length++)
        {
            Refused(heb[..length]);
        }

        byte[] hugeCount = [.. heb];
        BinaryPrimitives.WriteUInt32LittleEndian(hugeCount.AsSpan(AreaOffset), uint.MaxValue);
        Refused(hugeCount);

        byte[] hugeLength = [.. heb];
        BinaryPrimitives.WriteUInt64LittleEndian(hugeLength.AsSpan(AreaOffset + 12), ulong.MaxValue);
        Refused(hugeLength);

        byte[] payload = heb[(AreaOffset + 20)..sectionEnd];
        Refused(Inject(heb, Section("EXTI", true, 1, payload)));
        byte[] empty = BytecodeSerializer.Serialize(Compile());
        Refused(Inject(empty, Section("EXTI", true, 1, [.. payload, 0])));
        Refused(Inject(empty, Section("EXTI", true, 1, [1, 0, 0, 0x80, 0])));
        Refused(Inject(empty, Section("FNAT", true, 1, [1, 99, 1])));
        Refused(Inject(empty, Section("FEAT", true, 1, [9])));
        Assert.False(BytecodeSerializer.TryReadCompilerOptions(hugeLength, out _));
    }

    [Theory]
    [InlineData((ushort)4, BytecodeIncompatibility.VersionTooOld)]
    [InlineData((ushort)6, BytecodeIncompatibility.VersionTooNew)]
    public void VersionsOutsideTheReadableRange_SayWhy_InEveryLanguage(ushort version, BytecodeIncompatibility reason)
    {
        BytecodeCompatibilityException refusal = Refusal(WithVersion(BytecodeSerializer.Serialize(Compile()), version));

        Assert.Equal((reason, version), (refusal.Reason, refusal.FoundVersion));
        // Outer hosts match this text to ask for repackaging, which would be wrong advice for a newer file.
        Assert.Equal(
            reason == BytecodeIncompatibility.VersionTooOld,
            refusal.Message.StartsWith($"Unsupported .heb bytecode format version {version}.", StringComparison.Ordinal));
        string[] localized = ["en", "ja", "zh-CN"];
        Assert.Equal(3, localized.Select(c => refusal.FormatMessage(HyperaLocalizer.Default, c))
            .Where(m => m != refusal.Message && m.Contains(version.ToString(), StringComparison.Ordinal))
            .Distinct()
            .Count());
    }

    [Theory]
    [InlineData((ushort)4)]
    [InlineData((ushort)6)]
    public void HostsGetOneMessage_HoweverDeepTheRefusalIsWrapped(ushort version)
    {
        byte[] heb = WithVersion(BytecodeSerializer.Serialize(Compile()), version);
        var thrown = Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Deserialize(heb.AsSpan()));
        var wrapped = new AggregateException(new IOException("other"), new InvalidOperationException("load failed", thrown));

        Assert.True(BytecodeCompatibilityException.TryDescribe(wrapped, HyperaLocalizer.Default, "en", out string message));
        Assert.Contains($"version {version}", message, StringComparison.Ordinal);
        Assert.Equal(
            BytecodeCompatibilityException.Find(thrown)!.FormatMessage(HyperaLocalizer.Default, "en"),
            message);
        Assert.False(BytecodeCompatibilityException.TryDescribe(
            new InvalidDataException("broken", new IOException()), HyperaLocalizer.Default, "en", out _));
    }

    private string WriteGame(string name, byte[]? heb, bool withSource)
    {
        string dir = Path.Combine(_work, name);
        Directory.CreateDirectory(Path.Combine(dir, "__hypera"));
        if (withSource)
        {
            Directory.CreateDirectory(Path.Combine(dir, "ERB"));
            File.WriteAllText(Path.Combine(dir, "ERB", "MAIN.ERB"), Script);
        }

        if (heb is not null)
        {
            File.WriteAllBytes(Path.Combine(dir, "__hypera", "module.heb"), heb);
        }

        return dir;
    }

    private string PackHep(string name, byte[] heb, bool withSource)
    {
        var entries = new List<(string, byte[])> { ("game.heb", heb) };
        if (withSource)
        {
            entries.Add(("ERB/MAIN.ERB", Encoding.UTF8.GetBytes(Script)));
        }

        string path = Path.Combine(_work, name + ".hep");
        using var stream = File.Create(path);
        HepPackageWriter.PackEntriesV2(entries, stream, includesPrebuiltBytecode: true);
        return path;
    }

    [Fact]
    public void OldEmbeddedBytecode_IsReplacedByTheSource_WhenThePackageHasIt()
    {
        byte[] old = WithVersion(BytecodeSerializer.Serialize(Compile()), 4);
        string hep = PackHep("old", old, withSource: true);

        using HyperaGameHost host = HyperaGameHost.Load(hep);
        Assert.False(host.LoadedFromPrebuiltBytecode);
        Assert.Contains("answer 42", Run(host));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(BytecodeSerializer.Serialize(host.Module))), host.GameFingerprint);

        using var vfs = new HepArchiveVfs(hep);
        Assert.False(HyperaGameHost.LoadSharedPackage(vfs).LoadedFromPrebuiltBytecode);
    }

    [Fact]
    public void OldEmbeddedBytecode_WithoutSource_AsksForRepackaging()
    {
        string hep = PackHep("sourceless", WithVersion(BytecodeSerializer.Serialize(Compile()), 4), withSource: false);

        var ex = Assert.Throws<InvalidDataException>(() => HyperaGameHost.Load(hep));
        Assert.Contains("repackage", ex.Message);
        using var vfs = new HepArchiveVfs(hep);
        Assert.Throws<InvalidDataException>(() => HyperaGameHost.LoadSharedPackage(vfs));
    }

    [Fact]
    public void DamagedOrNewerEmbeddedBytecode_NeverFallsBackToSource()
    {
        byte[] heb = BytecodeSerializer.Serialize(Compile());
        foreach ((string name, byte[] bytes) in new[] { ("cut", heb[..^3]), ("newer", WithVersion(heb, 6)), ("zero", WithVersion(heb, 0)) })
        {
            string dir = WriteGame(name, bytes, withSource: true);
            Assert.Throws<InvalidDataException>(() => HyperaGameHost.Load(dir));
        }
    }

    [Fact]
    public void Fingerprint_IsTheHashOfThePackagedBytes_NotOfWhatThisEngineWouldWrite()
    {
        // Another writer: the same game, plus a section that this engine neither knows nor writes.
        byte[] heb = Inject(BytecodeSerializer.Serialize(Compile()), Section("NOTE", required: false, 1, [1, 2, 3]));
        string expected = Convert.ToHexStringLower(SHA256.HashData(heb));
        string hep = PackHep("other-writer", heb, withSource: false);

        SharedGamePackage shared;
        using (var vfs = new HepArchiveVfs(hep))
        {
            shared = HyperaGameHost.LoadSharedPackage(vfs);
        }

        Assert.Equal(expected, shared.GameFingerprint);
        Assert.NotEqual(expected, Convert.ToHexStringLower(SHA256.HashData(BytecodeSerializer.Serialize(shared.Module))));

        using HyperaGameHost host = HyperaGameHost.Load(hep);
        Assert.Equal(expected, host.GameFingerprint);
        Assert.Equal(expected, host.Engine.ComputeModuleFingerprint());
        using HyperaGameHost loose = HyperaGameHost.Load(WriteGame("loose-heb", heb, withSource: false));
        Assert.Equal(expected, loose.GameFingerprint);
        string file = Path.Combine(_work, "single.heb");
        File.WriteAllBytes(file, heb);
        using HyperaGameHost single = HyperaGameHost.Load(file);
        Assert.Equal(expected, single.GameFingerprint);
    }

    [Theory]
    [InlineData("CHARANUM", false)]
    [InlineData("RESULT", false)]
    [InlineData("RESULT", true)]
    [InlineData("__INT_MAX__", true)]
    public void GameVariableWithTheNameOfABuiltin_StaysTheGamesOwn(string builtin, bool isConst)
    {
        // As if the built-in had been added to the engine after this game, with its own MYVAR, was compiled.
        string declaration = isConst ? "#DIM CONST MYVAR = 7\n" : "#DIM MYVAR = 7\n";
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/HEAD.ERH", declaration)
            .AddFile(
                "ERB/MAIN.ERB",
                "@SYSTEM_TITLE\nSTRLEN abcde\nPRINTFORML {MYVAR} {GETVAR(\"" + builtin + "\")}\nQUIT\n");
        BytecodeModule compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true).Module;
        ImmutableArray<VariableSlotDescriptor> variables =
        [
            .. compiled.StaticVariables
                .Where(v => v.Name != builtin)
                .Select(v => v.Name == "MYVAR" ? v with { Name = builtin } : v),
        ];
        byte[] heb = BytecodeSerializer.Serialize(Copy(compiled, variables: variables));

        using HyperaGameHost host = LoadModule(BytecodeSerializer.Deserialize(heb.AsSpan()));

        Assert.Contains("7 7", Run(host));
    }

    [Fact]
    public void GameSavedAndCharacterVariablesWithBuiltinNames_SurviveSaveStates()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/HEAD.ERH", "#DIM SAVEDATA MYSAVE\n#DIM CHARADATA MYCHARA\n")
            .AddFile(
                "ERB/MAIN.ERB",
                "@SYSTEM_TITLE\nADDVOIDCHARA\nMYSAVE = 7\nMYCHARA:0:0 = 9\nINPUT\nPRINTFORML {MYSAVE} {MYCHARA:0:0} {GETVAR(\"FLAG\")} {GETVAR(\"CFLAG:0:0\")}\nQUIT\n");
        BytecodeModule compiled = new ErbProjectCompiler(CompilerOptions.Default).CompileProject(vfs, throwOnError: true).Module;
        ImmutableArray<VariableSlotDescriptor> variables =
        [
            .. compiled.StaticVariables
                .Where(v => v.Name is not ("FLAG" or "CFLAG"))
                .Select(v => v.Name switch
                {
                    "MYSAVE" => v with { Name = "FLAG" },
                    "MYCHARA" => v with { Name = "CFLAG" },
                    _ => v,
                }),
        ];
        BytecodeModule module = BytecodeSerializer.Deserialize(
            BytecodeSerializer.Serialize(Copy(compiled, variables: variables)).AsSpan());

        using HyperaGameHost host = LoadModule(module);
        Run(host);
        Assert.True(host.Engine.Status == EngineStepStatus.WaitingInput, host.Engine.FaultException?.ToString());
        using var state = host.Engine.CaptureSaveState();
        byte[] saved = SaveStateCodec.Serialize(state);

        using HyperaGameHost restored = LoadModule(module);
        SaveStateRestoreResult result = restored.Engine.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);

        foreach (EmueraEngine engine in new[] { host.Engine, restored.Engine })
        {
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 0));
            for (int i = 0; i < 30 && engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
            {
                engine.Step(500_000);
            }

            Assert.Contains("7 9 7 9", string.Join('\n', engine.ConsoleBuffer.GetAllPlainTextLines()));
        }
    }

    [Fact]
    public void GameConstants_AreToldApartFromBuiltinConstants_ByTheirInitializer()
    {
        var vfs = new CompilerMemoryVfs()
            .AddFile("ERB/HEAD.ERH", "#DIM CONST ZERO = 0\n#DIMS CONST EMPTY = \"\"\n#DIM CONST ZEROS = 0, 0\n")
            .AddFile("ERB/MAIN.ERB", Script);
        CompilerOptions release = CompilerOptions.Default with { OptimizationProfile = BytecodeOptimizationProfile.Release };
        BytecodeModule module = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(
            new ErbProjectCompiler(release).CompileProject(vfs, throwOnError: true).Module).AsSpan());

        Assert.Equal(
            ["EMPTY", "ZERO", "ZEROS"],
            module.StaticVariables.Where(static v => v.IsGameDefined).Select(static v => v.Name).Order(StringComparer.Ordinal));
        Assert.Contains(module.StaticVariables, static v => v.Scope == VariableScopeKind.Constant && !v.IsGameDefined);
    }
}
