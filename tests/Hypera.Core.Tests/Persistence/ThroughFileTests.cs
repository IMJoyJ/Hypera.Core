using System.Reflection;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Persistence;
using Xunit;

namespace Hypera.Tests.Persistence;

/// <summary>
/// Runs the behaviour tests of the compiler and the runtime a second time, with every compiled game replaced by what
/// its <c>.heb</c> file holds: the module read back, and symbols for run-time strings built from that module and the
/// game's data files alone. What a test expects of a game run from source, it must get from the published file.
/// </summary>
public sealed class ThroughFileTests
{
    [Fact]
    public async Task ScriptsBehaveTheSameFromTheFileAsFromSource()
    {
        var failures = new List<string>();
        int files = 0;
        ErbProjectCompiler.ThroughFile.Value = (compiled, external) =>
        {
            // A game with errors is never published, and nor is one that needs a made-up feature.
            if (compiled.Diagnostics.Any(static d => d.Severity == Hypera.Diagnostics.DiagnosticSeverity.Error)
                || !compiled.Module.RequiredFeatures.IsDefaultOrEmpty)
            {
                return compiled;
            }

            BytecodeModule loaded = BytecodeSerializer.Deserialize(BytecodeSerializer.Serialize(compiled.Module));
            Interlocked.Increment(ref files);
            return new CompilationResult(
                loaded, RuntimeDynamicCompiler.CreateSharedSymbolTable(loaded, external), compiled.Diagnostics);
        };

        try
        {
            foreach (Type type in Scripts())
            {
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    foreach (object?[] arguments in NotAboutRunning.Contains($"{type.Name}.{method.Name}") ? [] : Cases(method))
                    {
                        object instance = Activator.CreateInstance(type)!;
                        try
                        {
                            if (method.Invoke(instance, arguments) is Task task)
                            {
                                await task;
                            }
                        }
                        catch (Exception ex)
                        {
                            Exception cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                            failures.Add($"{type.Name}.{method.Name}: {cause.Message}");
                        }
                        finally
                        {
                            (instance as IDisposable)?.Dispose();
                        }
                    }
                }
            }
        }
        finally
        {
            ErbProjectCompiler.ThroughFile.Value = null;
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(files > 300, $"Only {files} games went through a file.");
    }

    // Optimizes a compilation a second time, with the compiler's own symbols, which no file has.
    private static readonly string[] NotAboutRunning =
        ["CallExtensionAbiTests.PostLink_KeepsTheArgumentArraysOfFunctionsAPluginCouldCall"];

    private static IEnumerable<Type> Scripts() => typeof(ThroughFileTests).Assembly.GetTypes()
        .Where(static t => t is { IsPublic: true, IsAbstract: false }
            && t.Namespace is "Hypera.Tests.Compiler" or "Hypera.Tests.Runtime" or "Hypera.Tests.Integration"
            && t.GetConstructor(Type.EmptyTypes) is not null)
        .OrderBy(static t => t.FullName, StringComparer.Ordinal);

    private static IEnumerable<object?[]> Cases(MethodInfo method)
    {
        if (method.GetCustomAttribute<TheoryAttribute>() is not null)
        {
            return method.GetCustomAttributes<InlineDataAttribute>().SelectMany(a => a.GetData(method));
        }

        return method.GetCustomAttribute<FactAttribute>() is { Skip: null } ? [[]] : [];
    }
}
