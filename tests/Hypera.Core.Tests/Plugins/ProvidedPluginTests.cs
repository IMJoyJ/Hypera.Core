using System.Collections.Immutable;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class ProvidedPluginTests
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProvidedPlugin");

    private static PluginPackage Signboard()
    {
        PluginCatalog catalog = PluginCatalog.Scan([PluginSource.FromDirectory(Fixture)]);
        return Assert.Single(catalog.Plugins, p => p.Package.Id == "example.signboard").Package;
    }

    private static HyperaGameHost Load(IVirtualFileSystem vfs, bool declare) => HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
    {
        AutoStartSystemFlow = true,
        Plugins = [Signboard()],
        DeclarePluginInstructions = declare,
    });

    private static string Play(HyperaGameHost host)
    {
        for (int i = 0; i < 100 && host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            host.Engine.Step(500_000);
        }

        Assert.Null(host.Engine.FaultException);
        Assert.Equal(EngineStepStatus.Completed, host.Engine.Status);
        return string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    private static void WithGame(string erb, Action<IVirtualFileSystem> run, string erh = "")
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "ERB"));
            File.WriteAllText(Path.Combine(root.FullName, "ERB", "MAIN.ERB"), erb);
            File.WriteAllText(Path.Combine(root.FullName, "ERB", "MAIN.ERH"), erh);
            using var vfs = new PhysicalDirectoryVfs(root.FullName);
            run(vfs);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheExampleGame_RunsOnlyWithTheOption()
    {
        using var vfs = new PhysicalDirectoryVfs(Path.Combine(Fixture, "game"));
        Assert.Throws<EmueraCompileException>(() => Load(vfs, declare: false));

        using HyperaGameHost host = Load(vfs, declare: true);
        string printed = Play(host);

        Assert.Contains("The sign is lit.", printed, StringComparison.Ordinal);
        Assert.Contains((long.MinValue + 41).ToString(), printed, StringComparison.Ordinal);
        Assert.Equal(4, host.GameModule.ExtensionImports.Length);
    }

    [Fact]
    public void TheBytecode_KeepsTheNamesAsImports()
    {
        using var vfs = new PhysicalDirectoryVfs(Path.Combine(Fixture, "game"));
        var compiler = new ErbProjectCompiler { ProvidedInstructions = Signboard().Manifest.Instructions };

        var read = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(compiler.CompileProject(vfs).Module));

        Assert.Equal(
            ["TEXT_BGC_OFF", "TEXT_BGC_ON", "UNCHECKED_ADD", "UNCHECKED_MUL"],
            read.ExtensionImports.Select(i => i.Signature.Name));
        Assert.All(read.ExtensionImports, i => Assert.True(i.IsUsed));
    }

    [Theory]
    [InlineData("@SYSTEM_TITLE\nPRINTFORML {UNCHECKED_ADD(2, 3)}\nQUIT\n@UNCHECKED_ADD(ARG, ARG:1)\n#FUNCTION\nRETURNF 99\n", "99")]
    [InlineData("@SYSTEM_TITLE\n#DIM UNCHECKED_ADD\nUNCHECKED_ADD = 7\nPRINTFORML {UNCHECKED_ADD}\nQUIT\n", "7")]
    public void ANameOfTheGame_Wins(string erb, string expected)
    {
        WithGame(erb, vfs =>
        {
            using HyperaGameHost host = Load(vfs, declare: true);

            Assert.Equal(expected, Play(host).Trim());
            Assert.DoesNotContain(host.GameModule.ExtensionImports, i => i.Signature.Name == "UNCHECKED_ADD");
        });
    }

    [Fact]
    public void APluginThatTheGameDoesNotUse_LeavesTheBytecodeAlone()
    {
        ImmutableArray<PluginInstruction> provided = Signboard().Manifest.Instructions;
        const string macro = "#DEFINE SUM UNCHECKED_ADD\n";

        WithGame("@SYSTEM_TITLE\nPRINTL sign\nQUIT\n", vfs => Assert.Equal(
            BytecodeSerializer.Serialize(new ErbProjectCompiler().CompileProject(vfs).Module),
            BytecodeSerializer.Serialize(new ErbProjectCompiler { ProvidedInstructions = provided }.CompileProject(vfs).Module)));
        WithGame("@SYSTEM_TITLE\n; UNCHECKED_ADD comment\nPRINTL MY_UNCHECKED_ADD_LABEL\nQUIT\n", vfs => Assert.Equal(
            BytecodeSerializer.Serialize(new ErbProjectCompiler().CompileProject(vfs).Module),
            BytecodeSerializer.Serialize(new ErbProjectCompiler { ProvidedInstructions = provided }.CompileProject(vfs).Module)));
        WithGame("@SYSTEM_TITLE\nPRINTFORML {SUM(1, 2)}\nQUIT\n", vfs => Assert.Equal(
            ["UNCHECKED_ADD"],
            new ErbProjectCompiler { ProvidedInstructions = provided }.CompileProject(vfs).Module.ExtensionImports.Select(i => i.Signature.Name)),
            macro);
    }

    [Fact]
    public void TheCompileCache_KnowsWhatThePluginsProvide()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            HyperaGameHost Start(bool declare) => HyperaGameHost.LoadFromDirectory(Path.Combine(Fixture, "game"), new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                Plugins = [Signboard()],
                DeclarePluginInstructions = declare,
                WritableStorage = new InMemoryWritableStorage(),
                CompileCache = new DirectoryCompileCache(root.FullName),
            });

            using HyperaGameHost first = Start(declare: true);
            using HyperaGameHost second = Start(declare: true);

            Assert.False(first.LoadedFromCompileCache);
            Assert.True(second.LoadedFromCompileCache);
            Assert.Equal(first.GameFingerprint, second.GameFingerprint);
            Assert.Contains("The sign is lit.", Play(second), StringComparison.Ordinal);
            Assert.Throws<EmueraCompileException>(() => Start(declare: false));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ANameOfTheEngine_Wins()
    {
        PluginInstruction first = Signboard().Manifest.Instructions[0];
        ErbProjectCompiler compiler = new()
        {
            ProvidedInstructions = [first with { Signature = first.Signature with { Name = "PRINTL" } }],
        };

        WithGame("@SYSTEM_TITLE\nQUIT\n", vfs => Assert.Empty(compiler.CompileProject(vfs).Module.ExtensionImports));
    }
}
