using System.Globalization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed partial class HebLimitTests
{
    private const string WideSizes = "CFLAG,2000000\n";
    private const string MacroHeader = "#DEFINE SHORTMACRO 1 + 2 + 3\n";
    private const string Title = "@SYSTEM_TITLE\nPRINTL text\nQUIT\n";

    private static readonly BytecodeReadOptions Raised = new() { MaxCharacterVariableElements = 3_000_000 };
    private static readonly BytecodeReadOptions ShortMacros = new() { MaxMacroBodyLength = 4 };

    private static CompilerMemoryVfs Game(string? erh = null, string? sizes = null)
    {
        var vfs = new CompilerMemoryVfs().AddFile("ERB/A.ERB", Title);
        if (erh is not null)
        {
            vfs.AddFile("ERB/A.ERH", erh);
        }

        if (sizes is not null)
        {
            vfs.AddFile("CSV/VariableSize.csv", sizes);
        }

        return vfs;
    }

    private static string[] Errors(IVirtualFileSystem vfs, BytecodeReadOptions limits) =>
    [
        .. new ErbProjectCompiler { BytecodeLimits = limits }
            .CompileProject(vfs, throwOnError: false)
            .Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.Code),
    ];

    private static BytecodeModule WideModule() => ErbProjectCompiler.Compile(Game(sizes: WideSizes), null, null, Raised);

    [Fact]
    public void RaisedElementLimit_ReachesTheCompiler()
    {
        Assert.Contains("ERA1132", Errors(Game(sizes: WideSizes), BytecodeReadOptions.Default));
        Assert.Empty(Errors(Game(sizes: WideSizes), Raised));
        Assert.Throws<EmueraCompileException>(() => ErbProjectCompiler.Compile(Game(sizes: WideSizes)));
        Assert.Contains(WideModule().StaticVariables, static v => v.Name == "CFLAG" && v.Dimensions[^1] == 2_000_000);
    }

    [Fact]
    public void LoweredMacroLimit_ReachesTheHeaderCompiler()
    {
        Assert.Empty(Errors(Game(erh: MacroHeader), BytecodeReadOptions.Default));
        Assert.Equal(["ERA1131"], Errors(Game(erh: MacroHeader), ShortMacros));
    }

    [Fact]
    public void NullCompilerLimits_AreRefused() =>
        Assert.Throws<ArgumentNullException>(() => new ErbProjectCompiler { BytecodeLimits = null! });

    public enum SourceLoad
    {
        WithoutPrebuiltBytecode,
        NoBytecodeInThePackage,
        OutdatedBytecodeInThePackage,
        SharedPackage,
    }

    [Theory]
    [InlineData(SourceLoad.WithoutPrebuiltBytecode)]
    [InlineData(SourceLoad.NoBytecodeInThePackage)]
    [InlineData(SourceLoad.OutdatedBytecodeInThePackage)]
    [InlineData(SourceLoad.SharedPackage)]
    public void RaisedElementLimit_ReachesEveryLoadFromSource(SourceLoad load)
    {
        CompilerMemoryVfs vfs = Game(sizes: WideSizes);
        if (load == SourceLoad.OutdatedBytecodeInThePackage)
        {
            byte[] heb = BytecodeSerializer.Serialize(ErbProjectCompiler.Compile(Game()));
            heb[4] = 4;
            heb[5] = 0;
            vfs.AddBinaryFile(HepPackageWriter.DefaultPrebuiltBytecodePath, heb);
        }

        void Load(BytecodeReadOptions? limits)
        {
            if (load == SourceLoad.SharedPackage)
            {
                HyperaGameHost.LoadSharedPackage(vfs, bytecodeReadOptions: limits);
                return;
            }

            using EmueraEngine engine = EmueraEngine.LoadFromVfs(vfs, new HyperaGameLoadOptions
            {
                BytecodeReadOptions = limits,
                UsePrebuiltBytecode = load != SourceLoad.WithoutPrebuiltBytecode,
            });
        }

        EmueraCompileException refused = Assert.Throws<EmueraCompileException>(() => Load(null));
        Assert.Contains(refused.Diagnostics, static d => d.Code == "ERA1132");
        Load(Raised);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RaisedOptions_LetTheModuleBeWrittenAndRead(bool roundTripVerify)
    {
        BytecodeModule module = WideModule();

        byte[] heb = BytecodeSerializer.Serialize(module, Raised, roundTripVerify);
        BytecodeModule read = BytecodeSerializer.Deserialize(heb.AsSpan(), Raised, verify: true);

        Assert.Contains(read.StaticVariables, static v => v.Name == "CFLAG" && v.Dimensions[^1] == 2_000_000);
        Assert.Equal(heb, BytecodeSerializer.Serialize(module, Raised));
        Assert.Contains("CFLAG", Assert.Throws<InvalidDataException>(() => BytecodeSerializer.Serialize(module)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WritingWithoutReadingBack_GivesTheSameBytes()
    {
        BytecodeModule module = ErbProjectCompiler.Compile(Game(erh: MacroHeader));
        using var stream = new MemoryStream();

        BytecodeSerializer.Serialize(module, stream, options: null, roundTripVerify: false);

        Assert.Equal(BytecodeSerializer.Serialize(module), stream.ToArray());
        Assert.Equal(stream.ToArray(), BytecodeSerializer.Serialize(module, roundTripVerify: false));
    }

    private static string? Refusal(BytecodeModule module, BytecodeReadOptions options, bool roundTripVerify)
    {
        using var stream = new MemoryStream();
        try
        {
            BytecodeSerializer.Serialize(module, stream, options, roundTripVerify);
        }
        catch (InvalidDataException refused)
        {
            Assert.Equal(0, stream.Length);
            return refused.Message;
        }

        Assert.NotEqual(0, stream.Length);
        return null;
    }

    [Theory]
    [InlineData("elements", "CFLAG")]
    [InlineData("macro", "SHORTMACRO")]
    [InlineData("functions", null)]
    public void WritingWithoutReadingBack_RefusesWithTheSameText(string limit, string? named)
    {
        BytecodeModule module = limit == "elements" ? WideModule() : ErbProjectCompiler.Compile(Game(erh: MacroHeader));
        BytecodeReadOptions options = limit switch
        {
            "elements" => BytecodeReadOptions.Default,
            "macro" => ShortMacros,
            _ => new BytecodeReadOptions { MaxFunctionCount = 0 },
        };

        string? unread = Refusal(module, options, roundTripVerify: false);

        Assert.NotNull(unread);
        Assert.Contains(
            named ?? HyperaLocalizer.Default.Format(
                "diag.heb.too_many_functions", null, null, [module.Functions.Length.ToString(CultureInfo.InvariantCulture), "0"]),
            unread,
            StringComparison.Ordinal);
        Assert.Equal(Refusal(module, options, roundTripVerify: true), unread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SoftLimitApproval_CountsWhenWriting(bool roundTripVerify)
    {
        BytecodeModule module = ErbProjectCompiler.Compile(Game(erh: MacroHeader));
        var asked = new List<ResourceLimitKind>();
        BytecodeReadOptions Limits(bool approve) => new()
        {
            MaxFunctionCount = 0,
            MaxStaticVariableCount = 0,
            MaxStringByteLength = 1,
            SoftLimitApprovalCallback = context =>
            {
                asked.Add(context.Kind);
                return approve;
            },
        };

        Assert.Null(Refusal(module, Limits(approve: true), roundTripVerify));
        Assert.Contains(ResourceLimitKind.BytecodeFunctionCount, asked);
        Assert.Contains(ResourceLimitKind.BytecodeStaticVariableCount, asked);
        Assert.Contains(ResourceLimitKind.BytecodeStringByteLength, asked);
        Assert.NotNull(Refusal(module, Limits(approve: false), roundTripVerify));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConstantLimit_AppliesToEachKindOfConstant(bool roundTripVerify)
    {
        var module = new BytecodeModule
        {
            Header = WideModule().Header,
            IntConstants = [1, 2],
            StringConstants = ["a", "b"],
        };

        Assert.Null(Refusal(module, new BytecodeReadOptions { MaxConstantCount = 2 }, roundTripVerify));
        Assert.NotNull(Refusal(module, new BytecodeReadOptions { MaxConstantCount = 1 }, roundTripVerify));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ModuleWithDefaultArrays_IsWritten(bool roundTripVerify)
    {
        var module = new BytecodeModule
        {
            Header = ErbProjectCompiler.Compile(Game()).Header,
            Instructions = default,
            DenseIntJumpTables = default,
            SparseIntJumpTables = default,
            StringJumpTables = default,
            IntConstants = default,
            StringConstants = default,
            Functions = default,
            EventGroups = default,
            StaticVariables = default,
            DefinedMacros = default,
            DefinedMacroBodies = default,
            ExtensionImports = default,
            RequiredFeatures = default,
        };

        Assert.Equal(BytecodeSerializer.SerializeUnchecked(module), BytecodeSerializer.Serialize(module, roundTripVerify: roundTripVerify));
    }

    [Theory]
    [InlineData(nameof(BytecodeReadOptions.MaxInstructionCount))]
    [InlineData(nameof(BytecodeReadOptions.MaxMacroBodyLength))]
    [InlineData(nameof(BytecodeReadOptions.MaxMacroTextLength))]
    [InlineData(nameof(BytecodeReadOptions.MaxCharacterVariableElements))]
    [InlineData(nameof(BytecodeReadOptions.MaxElementsPerCharacter))]
    [InlineData(nameof(BytecodeReadOptions.MaxScopedNameTextLength))]
    [InlineData(nameof(BytecodeReadOptions.MaxStaticLocalReferenceCount))]
    public void NegativeLimits_AreInvalidArguments(string limit)
    {
        BytecodeReadOptions options = limit switch
        {
            nameof(BytecodeReadOptions.MaxInstructionCount) => new() { MaxInstructionCount = -1 },
            nameof(BytecodeReadOptions.MaxMacroBodyLength) => new() { MaxMacroBodyLength = -1 },
            nameof(BytecodeReadOptions.MaxMacroTextLength) => new() { MaxMacroTextLength = -1 },
            nameof(BytecodeReadOptions.MaxCharacterVariableElements) => new() { MaxCharacterVariableElements = -1 },
            nameof(BytecodeReadOptions.MaxElementsPerCharacter) => new() { MaxElementsPerCharacter = -1 },
            nameof(BytecodeReadOptions.MaxScopedNameTextLength) => new() { MaxScopedNameTextLength = -1 },
            _ => new() { MaxStaticLocalReferenceCount = -1 },
        };
        BytecodeModule module = ErbProjectCompiler.Compile(Game());
        using var stream = new MemoryStream();

        Assert.Throws<ArgumentOutOfRangeException>(() => BytecodeSerializer.Serialize(module, stream, options, roundTripVerify: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => BytecodeSerializer.Serialize(module, stream, options, roundTripVerify: false));
        Assert.Throws<ArgumentOutOfRangeException>(() => BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(module).AsSpan(), options));
        Assert.Equal(0, stream.Length);
    }
}
