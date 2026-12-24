using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Plugins;
using Xunit;

namespace Hypera.Tests.Compiler;

/// <summary>What the optimizer knew before a plugin ran does not hold after it.</summary>
public sealed class ExtensionCallOptimizerTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    /// <summary>
    /// An <c>IF</c> with nothing in it may be left out only when reading its condition cannot fail. The game must end
    /// as it does without optimization.
    /// </summary>
    [Theory]
    // The call writes its value to a register that held a constant in range.
    [InlineData("IF A:0\nENDIF\nIF A:(FAR())\nENDIF")]
    [InlineData("X = A:1\nIF A:(FAR())\nENDIF")]
    [InlineData("IF A:2 + 1\nENDIF\nIF A:(FAR() + 0)\nENDIF")]
    [InlineData("PRINTFORM {Y + 1}\nIF A:(FAR())\nENDIF")]
    [InlineData("IF Y == 3\nENDIF\nIF A:(FAR())\nENDIF")]
    // The call takes away the character that had just been read.
    [InlineData("ADDVOIDCHARA\nTARGET = 0\nX = CFLAG:TARGET:0\nY = FAR()\nIF CFLAG:TARGET:0\nENDIF")]
    public void AConditionThatFailsAfterAPluginRan_StillFails(string body)
    {
        (EngineStepStatus Status, string Output, string? Fault) Play(BytecodeOptimizationProfile profile)
        {
            PluginPackage plugin = _kit.Plugin(
                "p.far", "@DO_FAR\n#FUNCTION\nSIF CHARANUM\nDELCHARA 0\nRETURNF 1000000\n", ["INT FAR()=DO_FAR"]);
            using HyperaGameHost host = LinkerTestKit.Game(
                $"@MAIN\n#DIM A, 10\n#DIM X\n#DIM Y\n{body}\nPRINTL survived\nQUIT\n",
                "#HPR_FUNC FAR()",
                [plugin],
                CompilerOptions.Default with { OptimizationProfile = profile, IgnoreUncalledFunction = false });
            EngineStepStatus status = LinkerTestKit.Start(host);
            return (status, LinkerTestKit.Output(host.Engine), host.Engine.FaultException?.Message);
        }

        var plain = Play(BytecodeOptimizationProfile.DebugUnoptimized);
        Assert.Equal(EngineStepStatus.Faulted, plain.Status);

        Assert.Equal(plain.Status, Play(BytecodeOptimizationProfile.DebugOptimized).Status);
        Assert.Equal(plain.Status, Play(BytecodeOptimizationProfile.Release).Status);
    }

    /// <summary>A register that held 0 before the call holds the result of the call after it.</summary>
    [Theory]
    [InlineData("TA:0:0:0 = 0")]
    [InlineData("TA:0:0:(X) = 0")]
    [InlineData("Y = CFLAG:0:(X)")]
    [InlineData("FLAG:0 = 0")]
    [InlineData("X = 0")]
    [InlineData("X = 1")]
    [InlineData("TARGET:1 = 0")]
    public void AnIndexThatCameFromAPlugin_IsNotTakenForTheConstantBeforeIt(string before)
    {
        EngineStepStatus Play(BytecodeOptimizationProfile profile)
        {
            PluginPackage plugin = _kit.Plugin("p.one", "@DO_ONE\n#FUNCTION\nRETURNF 1\n", ["INT ONE()=DO_ONE"]);
            using HyperaGameHost host = LinkerTestKit.Game(
                "@MAIN\n#DIM X\n#DIM Y\nADDVOIDCHARA\nTARGET:0 = 99\nTARGET:1 = 0\n"
                    + $"{before}\nY = CFLAG:(TARGET:(ONE())):0\nSIF Y\n\tPRINTL a\nIF CFLAG:TARGET:0\nENDIF\nPRINTL survived\nQUIT\n",
                "#HPR_FUNC ONE()",
                [plugin],
                CompilerOptions.Default with { OptimizationProfile = profile, IgnoreUncalledFunction = false });
            return LinkerTestKit.Start(host);
        }

        Assert.Equal(EngineStepStatus.Faulted, Play(BytecodeOptimizationProfile.DebugUnoptimized));
        Assert.Equal(EngineStepStatus.Faulted, Play(BytecodeOptimizationProfile.Release));
    }
}
