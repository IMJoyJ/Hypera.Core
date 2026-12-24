using Hypera.Compiler;
using Hypera.Persistence;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class EngineWrittenVariableCatalogTests
{
    [Fact]
    public void EveryEngineWrittenVariable_IsInTheCatalogWithTheKindTheEngineWrites()
    {
        Assert.NotEmpty(BytecodeSerializer.EngineWrittenVariables);
        string[] drifted =
        [
            .. BytecodeSerializer.EngineWrittenVariables
                .Where(static written => !BuiltinVariableCatalog.TryGet(written.Key, ignoreCase: true, out BuiltinVariableSpec? spec)
                    || spec!.ValueKind != written.Value)
                .Select(static written => written.Key),
        ];

        Assert.Empty(drifted);
    }

    [Fact]
    public void EveryVariableWrittenOnLoad_IsEngineWrittenAndInTheCatalog()
    {
        Assert.NotEmpty(BytecodeSerializer.WrittenOnLoad);
        string[] drifted =
        [
            .. BytecodeSerializer.WrittenOnLoad.Where(static name =>
                !BytecodeSerializer.EngineWrittenVariables.ContainsKey(name)
                || !BuiltinVariableCatalog.TryGet(name, ignoreCase: true, out _)),
        ];

        Assert.Empty(drifted);
    }
}
