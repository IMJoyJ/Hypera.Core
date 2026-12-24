using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.Tests.Compiler;
using Hypera.Tests.Plugins;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Persistence;

/// <summary>What a game can save, it can load, and a file cannot claim much more than the game holds.</summary>
public sealed class SaveArrayLimitTests
{
    private static readonly SaveArrayLimits Small = new()
    {
        ArrayFloor = 4,
        FileFloor = 8,
        LargestArray = 10,
        GlobalElements = 10,
        CharacterElements = 5,
    };

    private static byte[] Saved(EraSaveFormat format, int characters, int characterArray, params int[] arrays)
    {
        var snapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1, 1, "s", EraSaveFileType.Normal, EraSaveSerializer.CurrentBinaryVersion, format),
        };
        for (int i = 0; i < characters; i++)
        {
            var chara = new EraCharacterSaveData { No = i, Name = "n" };
            chara.UserVariables["C"] = EraSaveValue.FromIntArray(new long[characterArray]);
            snapshot.Characters.Add(chara);
        }

        for (int i = 0; i < arrays.Length; i++)
        {
            snapshot.Variables["A" + i] = EraSaveValue.FromIntArray(new long[arrays[i]]);
        }

        return EraSaveSerializer.Save(snapshot, format);
    }

    [Theory]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    [InlineData(EraSaveFormat.Text)]
    public void AFile_MayHoldWhatTheGameHolds_AndNotMuchMore(EraSaveFormat format)
    {
        // Twelve characters are far over the floor for a file, and twice as large as an older version had them.
        EraSaveSnapshot read = EraSaveSerializer.LoadWithin(Saved(format, 12, 10, 10), Small);
        Assert.Equal(12, read.Characters.Count);

        byte[][] refused =
        [
            Saved(format, 1, 11), // larger than any array of the game
            Saved(format, 1, 10, 10, 10, 10), // few characters and huge arrays
        ];
        Assert.All(refused, file => Assert.Throws<InvalidDataException>(() => EraSaveSerializer.LoadWithin(file, Small)));
        Assert.Throws<InvalidDataException>(
            () => EraSaveSerializer.LoadWithin(Saved(format, 12, 10), new SaveArrayLimits { ArrayFloor = 10, FileFloor = 8 }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AGame_LoadsWhatItSaved_HoweverFarOverTheFloors(bool binary, bool compressed)
    {
        const string Script = """
            @MAIN
            REPEAT 20
                ADDVOIDCHARA
            REND
            HELD:9999 = 5
            SAVEDATA 0, "t"
            HELD:9999 = 0
            LOADDATA 0
            @EVENTLOAD
            PRINTFORML {HELD:9999} {CHARANUM}
            @SHOW_SHOP
            INPUT
            """;
        var runtime = Hypera.Configuration.RuntimeOptions.Default with { SystemSaveInBinary = binary, ZipSaveData = compressed };
        using HyperaGameHost host = Game(Script, "#DIM SAVEDATA HELD, 10000\n", runtime: runtime);
        host.Engine.ConfigureWritableStorage(new InMemoryWritableStorage());
        host.Engine.SaveArrayFloors = new SaveArrayLimits { ArrayFloor = 4, FileFloor = 8 };
        Start(host);

        Assert.Null(host.Engine.FaultException);
        Assert.Contains("5 20", host.Engine.ConsoleBuffer.GetAllPlainTextLines());
    }

    [Fact]
    public void ASaveState_OfAGameWithAnArrayOverTheCollectionLimit_IsReadBack()
    {
        var vfs = new CompilerMemoryVfs();
        vfs.AddFile("CSV/VariableSize.csv", "FLAG,4100000\n");
        vfs.AddFile("ERB/MAIN.ERB", "@EVENTFIRST\nFLAG:4099999 = 5\nINPUT\nPRINTFORML {FLAG:4099999}\nINPUT\n");
        using HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs);
        host.Engine.StartSystemFlow();
        foreach (long answer in new long[] { 0, -1 })
        {
            while (host.Engine.Status == EngineStepStatus.Running)
            {
                host.Engine.Step(100_000);
            }

            if (answer == 0)
            {
                host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: 0));
            }
        }

        SaveStateRestoreResult result = host.Engine.ImportSaveState(host.Engine.ExportSaveState());

        Assert.True(result.Succeeded, result.ErrorMessage);
    }

    [Fact]
    public void ASaveState_TooLargeToReadBack_IsNotWritten()
    {
        using HyperaGameHost host = Game("@MAIN\nINPUT\n");
        Start(host);
        using EngineSaveState state = host.Engine.CaptureSaveState();
        using var output = new MemoryStream();

        Assert.Throws<InvalidOperationException>(() => SaveStateCodec.Serialize(state, output, 3, maxPayloadBytes: 16));
        Assert.Equal(0, output.Length);
    }
}
