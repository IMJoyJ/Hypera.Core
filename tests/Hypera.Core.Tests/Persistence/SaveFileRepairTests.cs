using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Tests.Plugins;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Persistence;

public sealed class SaveFileRepairTests
{
    private static HyperaGameHost Stored(InMemoryWritableStorage storage, string header, string script)
    {
        HyperaGameHost host = Game(script, header);
        host.Engine.ConfigureWritableStorage(storage);
        return host;
    }

    [Fact]
    public void LoadVar_OfAGamesVariableThatChangedItsType_ClearsIt()
    {
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost old = Stored(storage, "#DIMS HELD\n#DIM OTHER\n", "@MAIN\nHELD = x\nOTHER = 3\nSAVEVAR \"d\", \"t\", HELD, OTHER\n"))
        {
            Run(old);
        }

        using HyperaGameHost updated = Stored(
            storage, "#DIM HELD = 5\n#DIMS OTHER = \"new\"\n", "@MAIN\nHELD = 1\nOTHER = y\nLOADVAR \"d\"\nPRINTFORML {RESULT} {HELD} %OTHER%\n");

        Assert.Equal("1 0 \n", Run(updated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadGlobal_SetsAllThatWasSaved_AndNothingElse(bool fromStorage)
    {
        const string Header = "#DIM GLOBAL SAVEDATA KEPT\n#DIMS GLOBAL SAVEDATA WORD\n#DIM GLOBAL PLAIN\n";
        const string Script = "@MAIN\nSAVEGLOBAL\nKEPT = 3\nWORD = x\nGLOBAL:0 = 4\nPLAIN = 7\nLOADGLOBAL\nPRINTFORML {RESULT} {KEPT} [%WORD%] {GLOBAL:0} {PLAIN}\n";
        using HyperaGameHost host = Game(Script, Header);
        if (fromStorage)
        {
            host.Engine.ConfigureWritableStorage(new InMemoryWritableStorage());
        }

        Assert.Equal("1 3 [x] 4 7\n", Run(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGamesArrayThatChangedItsRank_KeepsItsSavedValues(bool binary)
    {
        RuntimeOptions runtime = RuntimeOptions.Default with { SystemSaveInBinary = binary, ZipSaveData = false };
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost old = Game(
            "@MAIN\nSLOT:3 = 42\nEVER:3 = 43\nNAMED:3 = 44\nSAVEDATA 0, \"t\"\nSAVEGLOBAL\nSAVEVAR \"d\", \"t\", NAMED\n",
            "#DIM SAVEDATA SLOT, 100\n#DIM GLOBAL SAVEDATA EVER, 100\n#DIM NAMED, 100\n", runtime: runtime))
        {
            old.Engine.ConfigureWritableStorage(storage);
            Run(old);
        }

        using HyperaGameHost updated = Game(
            "@MAIN\nLOADVAR \"d\"\nLOADGLOBAL\nPRINTFORML {SLOT:0:3} {EVER:0:3} {NAMED:0:3}\n",
            "#DIM SAVEDATA SLOT, 10, 10\n#DIM GLOBAL SAVEDATA EVER, 10, 10\n#DIM NAMED, 10, 10\n", runtime: runtime);
        updated.Engine.ConfigureWritableStorage(storage);
        Assert.True(updated.Engine.LoadFromSlot(0));

        Assert.Equal("42 43 44\n", Run(updated));
    }

    [Fact]
    public void LoadVar_OfADamagedFile_AnswersNo()
    {
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Stored(storage, "#DIM HELD\n", "@MAIN\nHELD = 3\nSAVEVAR \"d\", \"t\", HELD\n");
        Run(host);
        string path = storage.GetDatVirtualPath("d", isCharaVar: false);
        byte[] whole = storage.ReadAllBytes(path);
        storage.WriteAllBytes(path, whole[..(whole.Length - 3)]);

        using HyperaGameHost reader = Stored(storage, "#DIM HELD\n", "@MAIN\nHELD = 1\nLOADVAR \"d\"\nPRINTFORML {RESULT} {HELD}\n");

        Assert.Equal("0 1\n", Run(reader));
    }

    [Theory]
    [InlineData("SAVEGLOBAL", "LOADGLOBAL\nPRINTFORML {RESULT} {HELD}\n")]
    [InlineData("SAVECHARA \"c\", \"t\", 0", "LOADCHARA \"c\"\nPRINTFORML {RESULT} {HELD}\n")]
    public void LoadingADamagedFile_ChangesNothing(string save, string load)
    {
        const string Header = "#DIM GLOBAL SAVEDATA HELD\n";
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost writer = Stored(storage, Header, $"@MAIN\nADDVOIDCHARA\nHELD = 3\n{save}\n");
        Run(writer);
        Damage(storage);

        using HyperaGameHost reader = Stored(storage, Header, "@MAIN\nHELD = 1\n" + load);

        Assert.Equal("0 1\n", Run(reader));
        Assert.Equal(0, reader.Engine.FastCharacters!.Count);
    }

    [Fact]
    public void LoadData_OfADamagedSlot_StopsTheScriptAndChangesNothing()
    {
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost writer = Stored(storage, "#DIM SAVEDATA HELD\n", "@MAIN\nHELD = 3\nSAVEDATA 0, \"t\"\n");
        Run(writer);
        Damage(storage);

        using HyperaGameHost reader = Stored(storage, "#DIM SAVEDATA HELD\n", "@MAIN\nHELD = 1\nLOADDATA 0\n");
        Start(reader);

        Assert.NotNull(reader.Engine.FaultException);
        Assert.True(reader.Engine.FastVariables!.TryResolveSlot("HELD", out int held));
        Assert.Equal(1, reader.Engine.FastVariables.GetInt0D(held));
    }

    [Fact]
    public void ATextSave_CutShortAnywhere_IsRefused()
    {
        var snapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1, 1, "s", EraSaveFileType.Normal, EraSaveSerializer.CurrentBinaryVersion, EraSaveFormat.Text),
        };
        snapshot.Characters.Add(new EraCharacterSaveData { No = 1, Name = "n" });
        snapshot.Variables["A"] = EraSaveValue.FromIntArray([0, 5]);
        snapshot.Variables["B"] = EraSaveValue.FromInt(7);
        byte[] whole = EraSaveSerializer.Save(snapshot, EraSaveFormat.Text);

        // Only the last line break can go.
        for (int length = 0; length < whole.Length - 2; length++)
        {
            Assert.Throws<InvalidDataException>(() => EraSaveSerializer.Load(whole[..length]));
        }
    }

    /// <summary>Cuts the end off every file.</summary>
    private static void Damage(InMemoryWritableStorage storage)
    {
        string[] files = [.. storage.EnumerateFiles("", "*", recursive: true)];
        Assert.NotEmpty(files);
        foreach (string file in files)
        {
            byte[] whole = storage.ReadAllBytes(file);
            storage.WriteAllBytes(file, whole[..(whole.Length / 2)]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveGlobal_AndLoadGlobal_SkipTransientGameGlobals_WhilePersistingSavedAndBuiltinGlobals(bool binary)
    {
        RuntimeOptions runtime = RuntimeOptions.Default with { SystemSaveInBinary = binary, ZipSaveData = false };
        const string Header =
            "#DIM GLOBAL TRANSIENT_INT = 5\n" +
            "#DIMS GLOBAL TRANSIENT_STR = \"init\"\n" +
            "#DIM GLOBAL SAVEDATA SAVED_INT = 10\n" +
            "#DIMS GLOBAL SAVEDATA SAVED_STR = \"saved\"\n";
        const string Script =
            "@MAIN\n" +
            "TRANSIENT_INT = 111\n" +
            "TRANSIENT_STR '= \"before_save\"\n" +
            "SAVED_INT = 222\n" +
            "SAVED_STR '= \"persisted\"\n" +
            "GLOBAL:0 = 333\n" +
            "GLOBALS:0 '= \"builtin_saved\"\n" +
            "SAVEGLOBAL\n" +
            "TRANSIENT_INT = 444\n" +
            "TRANSIENT_STR '= \"mutated_transient\"\n" +
            "SAVED_INT = 555\n" +
            "SAVED_STR '= \"mutated_saved\"\n" +
            "GLOBAL:0 = 666\n" +
            "GLOBALS:0 '= \"mutated_builtin\"\n" +
            "LOADGLOBAL\n" +
            "PRINTFORML {RESULT} {TRANSIENT_INT} [%TRANSIENT_STR%] {SAVED_INT} [%SAVED_STR%] {GLOBAL:0} [%GLOBALS:0%]\n";

        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Game(Script, Header, runtime: runtime);
        host.Engine.ConfigureWritableStorage(storage);

        Assert.Equal("1 444 [mutated_transient] 222 [persisted] 333 [builtin_saved]\n", Run(host));

        string globalPath = storage.GetGlobalSaveVirtualPath(host.Engine.Options.UseSaveFolder);
        EraSaveSnapshot snapshot = EraSaveSerializer.Load(storage.ReadAllBytes(globalPath));
        Assert.False(snapshot.Variables.ContainsKey("TRANSIENT_INT"));
        Assert.False(snapshot.Variables.ContainsKey("TRANSIENT_STR"));
        Assert.True(snapshot.Variables.ContainsKey("SAVED_INT"));
        Assert.True(snapshot.Variables.ContainsKey("SAVED_STR"));
        Assert.True(snapshot.Variables.ContainsKey("GLOBAL"));
        Assert.True(snapshot.Variables.ContainsKey("GLOBALS"));
    }

    [Fact]
    public void LoadGlobal_IgnoresTransientGlobalEntry_WhenPresentInLegacyGlobalSav()
    {
        const string Header =
            "#DIM GLOBAL TRANSIENT_INT = 5\n" +
            "#DIM GLOBAL SAVEDATA SAVED_INT = 10\n";
        const string Script =
            "@MAIN\n" +
            "TRANSIENT_INT = 123\n" +
            "SAVED_INT = 456\n" +
            "LOADGLOBAL\n" +
            "PRINTFORML {RESULT} {TRANSIENT_INT} {SAVED_INT}\n";

        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Stored(storage, Header, Script);
        VariableStore vars = host.Engine.FastVariables!;
        var legacySnapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(
                vars.GameBase.Code,
                vars.GameBase.Version,
                "",
                EraSaveFileType.Global,
                EraSaveSerializer.CurrentBinaryVersion,
                EraSaveFormat.Text),
        };
        legacySnapshot.Variables["TRANSIENT_INT"] = EraSaveValue.FromInt(999);
        legacySnapshot.Variables["SAVED_INT"] = EraSaveValue.FromInt(777);

        string globalPath = storage.GetGlobalSaveVirtualPath(host.Engine.Options.UseSaveFolder);
        storage.WriteAllBytes(globalPath, EraSaveSerializer.Save(legacySnapshot, EraSaveFormat.Text));

        Assert.Equal("1 123 777\n", Run(host));
    }

    [Fact]
    public void PluginCheck_AllowsMultidimensionalSaveDataInTextSaves()
    {
        using var dir = new PluginTestDirectory();
        string root = PluginTestDirectory.Plugin(dir.Root, "p", PluginTestDirectory.Manifest("a.deep", "1.0.0", instructions: ""), "@H\n");
        File.WriteAllText(
            Path.Combine(root, "ERB", "main.ERH"),
            "#DIM SAVEDATA CUBE, 2, 2, 2\n#DIMS SAVEDATA GRID, 2, 2\n#DIMS SAVEDATA STR_CUBE, 2, 2, 2\n#DIM SAVEDATA FLAT, 2, 2\n#DIM WORK, 2, 2, 2\n");

        PluginLoadResult checkedPlugin = PluginPackage.Check(root);

        Assert.NotNull(checkedPlugin.Package);
        Assert.DoesNotContain(checkedPlugin.Problems, p => p.Code == "HPX1160");
    }
}
