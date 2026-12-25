using Hypera.Configuration;
using Hypera.Persistence.Replay;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Persistence;

public sealed class MasterSavesTests
{
    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MasterSaves", name));

    private static string Text(string name) => System.Text.Encoding.UTF8.GetString(Fixture(name)).TrimStart('\uFEFF');

    private static HyperaGameHost Master(InMemoryWritableStorage storage, bool binary = false)
    {
        HyperaGameHost host = Game(
            Text("MAIN.ERB"), Text("HEADER.ERH"), seed: 7,
            runtime: binary ? RuntimeOptions.Default with { SystemSaveInBinary = true, ZipSaveData = false } : null);
        host.Engine.ConfigureWritableStorage(storage);
        return host;
    }

    private static long Int(HyperaGameHost host, string name, int index = 0)
    {
        VariableStore vars = host.Engine.FastVariables!;
        Assert.True(vars.TryResolveSlot(name, out int slot), name);
        return vars.GetSlotOrThrow(slot).ReadIntFlat(index);
    }

    [Theory]
    [InlineData(false, "text")]
    [InlineData(true, "binary")]
    public void ASaveSlotOfMaster_Loads(bool binary, string kind)
    {
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Master(storage, binary);
        storage.WriteAllBytes(storage.GetSaveSlotVirtualPath(0, host.Engine.Options.UseSaveFolder), Fixture($"save00-{kind}.sav"));

        Assert.True(host.Engine.LoadFromSlot(0));

        Assert.Equal((100, 21), (Int(host, "MONEY"), Int(host, "KEPT", 3)));
    }

    [Theory]
    [InlineData(false, "text")]
    [InlineData(true, "binary")]
    public void TheGlobalSaveOfMaster_LoadsAndIsWrittenBackWhole(bool binary, string kind)
    {
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost first = Master(storage, binary))
        {
            storage.WriteAllBytes(
                storage.GetGlobalSaveVirtualPath(first.Engine.Options.UseSaveFolder), Fixture($"global-{kind}.sav"));
            Assert.True(first.Engine.LoadGlobal());
            first.Engine.SaveGlobal();
        }

        using HyperaGameHost host = Master(storage, binary);
        Assert.True(host.Engine.LoadGlobal());

        VariableStore vars = host.Engine.FastVariables!;
        Assert.True(vars.TryResolveSlot("WORD", out int word));
        Assert.Equal("seen", vars.GetSlotOrThrow(word).ReadStrFlat(0));
        Assert.Equal((42, 5, 9), (Int(host, "UNLOCKED"), Int(host, "SHARED", 1), Int(host, "GLOBAL", 2)));
    }

    [Fact]
    public void AReplayOfMaster_PlaysToItsEnd()
    {
        Assert.True(ReplayCodec.TryDeserialize(Fixture("tape.hrep"), out ReplayTape? tape, out _, out string? error), error);
        using HyperaGameHost host = Master(new InMemoryWritableStorage());
        using var player = new ReplayPlayer(host.Engine, tape!, HebCorpus.ReplayOptions());

        ReplayRunResult result = player.RunToEnd();

        Assert.True(result.Succeeded, result.Divergence?.Message);
        Assert.Equal(142, Int(host, "MONEY"));
    }

    [Fact]
    public void ADifferentFontChangesOnlyWhatIsNotCompared()
    {
        const string windows =
            "======================\n      cell2         \n           cell3\n" +
            "Left: [Text A Regular '======================']\n" +
            "Left: [Text A Regular '      cell2         ']\nLeft: [Text A Regular '           cell3']\n";
        const string mac =
            "================\n      cell2                    cell3\n" +
            "Left: [Text A Regular '================']\n" +
            "Left: [Text A Regular '      cell2                    cell3']\n";

        Assert.Equal(HebCorpus.WithoutFontWidths(windows), HebCorpus.WithoutFontWidths(mac));
        Assert.NotEqual(
            HebCorpus.WithoutFontWidths(windows), HebCorpus.WithoutFontWidths(mac.Replace("cell3", "cell4")));
    }
}
