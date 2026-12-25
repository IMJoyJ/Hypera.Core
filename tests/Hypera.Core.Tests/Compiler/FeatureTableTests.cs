using Hypera.Bytecode;
using Hypera.Compiler;
using Xunit;

namespace Hypera.Tests.Compiler;

public sealed class FeatureTableTests
{
    [Fact]
    public void EveryNumberAddedAfterTheBaseline_HasAFeatureName()
    {
        FeatureTable table = FeatureTable.Current;

        Assert.DoesNotContain(Enum.GetValues<OpCode>(), o => (int)o > 0x0142 && !table.OpCodes.ContainsKey(o));
        Assert.DoesNotContain(Enum.GetValues<BuiltinInstructionKind>(), k => (int)k > 313 && !table.Instructions.ContainsKey(k));
        Assert.DoesNotContain(Enum.GetValues<BuiltinMethodKind>(), k => (int)k is (> 310 and < 1000) or > 1002 && !table.Methods.ContainsKey(k));
    }
}
