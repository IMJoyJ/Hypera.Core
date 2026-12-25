using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Hypera.Tests.Compiler;
using Xunit;
using static Hypera.Tests.Plugins.PluginTestDirectory;

namespace Hypera.Tests.Plugins;

/// <summary>Builds plugin folders and games, and runs them through <see cref="HyperaGameHost"/>.</summary>
internal sealed class LinkerTestKit : IDisposable
{
    private readonly PluginTestDirectory _dir = new();
    private int _folders;

    public void Dispose() => _dir.Dispose();

    /// <param name="instructions">Declarations such as <c>SCREEN(INT a, STR b?)=HANDLER</c>, with an optional
    /// leading <c>INT </c> or <c>STR </c> return type.</param>
    public PluginPackage Plugin(string id, string script, string[]? instructions = null, string? header = null, string? config = null, string version = "1.0.0", string[]? wraps = null, string? fields = null)
    {
        PluginLoadResult loaded = Open(id, script, instructions, header, version, wraps, fields);
        Assert.True(loaded.Package is not null, string.Join("\n", loaded.Problems.Select(p => p.ToString())));
        return loaded.Package;
    }

    public PluginLoadResult Open(string id, string script, string[]? instructions = null, string? header = null, string version = "1.0.0", string[]? wraps = null, string? fields = null)
    {
        string root = PluginTestDirectory.Plugin(
            _dir.Root,
            (++_folders).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Manifest(id, version, instructions: string.Join(",", (instructions ?? []).Select(Instruction)), wraps: wraps, fields: fields),
            script);
        if (header is not null)
        {
            File.WriteAllText(Path.Combine(root, "ERB", "main.ERH"), header, new UTF8Encoding(true));
        }

        return PluginPackage.Open(root);
    }

    /// <summary>A plugin compiled with other options than a folder gets, as the bytes of a <c>.hpx</c> file.</summary>
    public static PluginPackage Compiled(
        string id, CompilerOptions options, string script, string[]? instructions = null, string? header = null) =>
        Packed(id, Module(options, script, header), instructions);

    public static BytecodeModule Module(CompilerOptions options, string script, string? header = null)
    {
        var vfs = new CompilerMemoryVfs();
        if (header is not null)
        {
            vfs.AddFile("ERB/MAIN.ERH", header);
        }

        vfs.AddFile("ERB/MAIN.ERB", script);
        options = options with { IgnoreUncalledFunction = false, SearchSubdirectory = true, SortWithFilename = true };
        ConfigLoadResult config = ConfigLoader.Default.LoadFromText(null, null, null) with { CompilerOptions = options };
        CompilationResult compiled = new ErbProjectCompiler(options, new CompilerExternalContext { IsPluginUnit = true }, config)
            .CompileProject(vfs, throwOnError: false);
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        return compiled.Module;
    }

    public static PluginPackage Packed(string id, BytecodeModule module, string[]? instructions = null)
    {
        byte[] manifest = Encoding.UTF8.GetBytes(
            Manifest(id, instructions: string.Join(",", (instructions ?? []).Select(Instruction))));
        PluginLoadResult loaded = PluginPackage.Open(new MemoryStream(Hpx(manifest, BytecodeSerializer.Serialize(module))), id + ".hpx");
        Assert.True(loaded.Package is not null, string.Join("\n", loaded.Problems.Select(p => p.ToString())));
        return loaded.Package;
    }

    public static byte[] Hpx(byte[] manifest, byte[] bytecode)
    {
        using var output = new MemoryStream();
        HepPackageWriter.PackEntriesV2(
            [(PluginManifest.FileName, manifest), (PluginPackage.BytecodeFileName, bytecode)],
            output,
            new HepWriteOptions { BuiltAtUtc = DateTimeOffset.UnixEpoch, UseAutoDictionary = false },
            includesPrebuiltBytecode: true,
            prebuiltBytecodeVirtualPath: PluginPackage.BytecodeFileName);
        return output.ToArray();
    }

    private static string Manifest(string id, string version = "1.0.0", string instructions = "", string[]? wraps = null, string? fields = null)
    {
        string added = (wraps is null ? "" : $"\"wraps\":[{string.Join(",", wraps.Select(Wrap))}],") + (fields is null ? "" : fields + ",");
        return PluginTestDirectory.Manifest(id, version, engine: added.Length == 0 ? "6.0" : "6.1", instructions: instructions)
            .Replace("\"schema\":1,", "\"schema\":1," + added, StringComparison.Ordinal);
    }

    private static string Wrap(string wrap)
    {
        string[] parts = wrap.TrimEnd('?').Split('=');
        return $$"""{"target":"{{parts[0]}}","handler":"{{parts[1]}}"{{(wrap.EndsWith('?') ? ",\"optional\":true" : "")}}}""";
    }

    private static string Instruction(string declaration)
    {
        int equals = declaration.LastIndexOf('=');
        string head = declaration[..equals];
        string handler = declaration[(equals + 1)..];
        string? returns = head.StartsWith("INT ", StringComparison.Ordinal) ? "INT"
            : head.StartsWith("STR ", StringComparison.Ordinal) ? "STR"
            : null;
        head = returns is null ? head : head[4..];
        int paren = head.IndexOf('(');
        string[] parameters = head[(paren + 1)..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string list = string.Join(",", parameters.Select(p => "\"" + p + "\""));
        string result = returns is null ? "" : $"\"returns\":\"{returns}\",";
        return $$"""{"name":"{{head[..paren]}}",{{result}}"params":[{{list}}],"handler":"{{handler}}"}""";
    }

    public static HyperaGameHost Game(
        string script,
        string? header = null,
        PluginPackage[]? plugins = null,
        CompilerOptions? options = null,
        RuntimeOptions? runtime = null,
        long? seed = null,
        PluginPolicy? policy = null)
    {
        var vfs = new CompilerMemoryVfs();
        if (header is not null)
        {
            vfs.AddFile("ERH/HEADER.ERH", header);
        }

        vfs.AddFile("ERB/MAIN.ERB", script);
        return HyperaGameHost.LoadFromVfs(vfs, options: new HyperaGameLoadOptions
        {
            CompilerOptionsOverride = options ?? CompilerOptions.Default with { IgnoreUncalledFunction = false },
            Plugins = [.. plugins ?? []],
            PluginPolicy = policy,
            RuntimeOptionsOverride = runtime,
            RandomSeed = seed,
        });
    }

    public static EngineStepStatus Start(HyperaGameHost host, string entry = "MAIN")
    {
        EmueraEngine engine = host.Engine;
        engine.PushEntryFrame(engine.Module.Functions.First(f => f.Name == entry));
        return engine.Step(2_000_000);
    }

    /// <summary>Runs <c>@MAIN</c> to its end and returns what it printed.</summary>
    public static string Run(HyperaGameHost host)
    {
        EngineStepStatus status = Start(host);
        if (host.Engine.FaultException is { } fault)
        {
            throw fault;
        }

        Assert.Equal(EngineStepStatus.Completed, status);
        return Output(host.Engine);
    }

    public static string Output(EmueraEngine engine)
    {
        var text = new StringBuilder();
        foreach (DisplayOperation operation in engine.CaptureSnapshot().Operations)
        {
            if (operation.Kind is DisplayOperationKind.PrintTextSpan or DisplayOperationKind.PrintButtonSpan)
            {
                text.Append(operation.Text);
            }
            else if (operation.Kind == DisplayOperationKind.NewLine)
            {
                text.Append('\n');
            }
        }

        return text.ToString();
    }
}
