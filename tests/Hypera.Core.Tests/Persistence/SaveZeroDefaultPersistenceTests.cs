using Hypera.Configuration;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Persistence;

public sealed class SaveZeroDefaultPersistenceTests
{
    private const string ReplaceCsv =
        """
        RelationDef,100
        汚れの初期値,0/0/2/1/8
        """;

    private static RuntimeOptions OptionsFor(EraSaveFormat format) => format switch
    {
        EraSaveFormat.Text => RuntimeOptions.Default with { SystemSaveInBinary = false, ZipSaveData = false },
        EraSaveFormat.Binary => RuntimeOptions.Default with { SystemSaveInBinary = true, ZipSaveData = false },
        EraSaveFormat.GZipBinary => RuntimeOptions.Default with { SystemSaveInBinary = true, ZipSaveData = true },
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    private static HyperaGameHost CreateHost(
        string workDir,
        InMemoryWritableStorage? storage,
        EraSaveFormat format)
    {
        var vfs = new PhysicalDirectoryVfs(workDir);
        return HyperaGameHost.LoadFromVfs(
            vfs,
            ownsVfs: true,
            options: new HyperaGameLoadOptions
            {
                AutoStartSystemFlow = true,
                RuntimeOptionsOverride = OptionsFor(format),
                WritableStorage = storage,
            });
    }

    private static string CreateTempGameDir(string erbSource)
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_zero_default_save_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));
        Directory.CreateDirectory(Path.Combine(workDir, "CSV"));
        File.WriteAllText(Path.Combine(workDir, "CSV", "_Replace.csv"), ReplaceCsv);
        File.WriteAllText(Path.Combine(workDir, "ERB", "Main.erb"), erbSource);
        return workDir;
    }

    [Theory]
    [InlineData(EraSaveFormat.Text)]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    public void SaveData_AndLoadData_PreservesZeroedStainRelationPalamLvAndExpLv(EraSaveFormat format)
    {
        string workDir = CreateTempGameDir(
            """
            @SYSTEM_TITLE
            ; Character 0: trailing-zeroed STAIN (index 4 cleared) and trailing-zeroed RELATION
            ADDVOIDCHARA
            STAIN:0:4 = 0
            FOR LOCAL, 0, VARSIZE("RELATION")
                RELATION:0:LOCAL = 0
            NEXT
            RELATION:0:0 = 150

            ; Character 1: fully zeroed STAIN and RELATION
            ADDVOIDCHARA
            FOR LOCAL, 0, VARSIZE("STAIN")
                STAIN:1:LOCAL = 0
            NEXT
            FOR LOCAL, 0, VARSIZE("RELATION")
                RELATION:1:LOCAL = 0
            NEXT

            ; Character 2: untouched defaults
            ADDVOIDCHARA

            ; Zero all PALAMLV and EXPLV thresholds
            FOR LOCAL, 0, VARSIZE("PALAMLV")
                PALAMLV:LOCAL = 0
            NEXT
            FOR LOCAL, 0, VARSIZE("EXPLV")
                EXPLV:LOCAL = 0
            NEXT

            SAVEDATA 0, "zero-default-test"
            QUIT
            """);

        try
        {
            var storage = new InMemoryWritableStorage();

            using (HyperaGameHost saveHost = CreateHost(workDir, storage, format))
            {
                Assert.Equal(EngineStepStatus.Completed, saveHost.Engine.Step());

                // Verify compact wire representation: all-zero character STAIN/RELATION are omitted,
                // while zeroed PALAMLV/EXPLV are emitted as empty arrays.
                string relPath = storage.GetSaveSlotVirtualPath(0, saveHost.Engine.Options.UseSaveFolder);
                Assert.True(storage.FileExists(relPath));
                EraSaveSnapshot written = EraSaveSerializer.Load(storage.ReadAllBytes(relPath));
                Assert.Equal(3, written.Characters.Count);
                Assert.False(written.Characters[1].BuiltinVariables.ContainsKey("STAIN"));
                Assert.False(written.Characters[1].BuiltinVariables.ContainsKey("RELATION"));
                Assert.True(written.Variables.TryGetValue("PALAMLV", out EraSaveValue? palamVal));
                Assert.Empty(palamVal!.AsIntArray());
                Assert.True(written.Variables.TryGetValue("EXPLV", out EraSaveValue? expVal));
                Assert.Empty(expVal!.AsIntArray());
            }

            using HyperaGameHost loadHost = CreateHost(workDir, storage, format);
            Assert.True(loadHost.Engine.LoadFromSlot(0));

            VariableStore vars = loadHost.Engine.FastVariables!;
            CharacterStore chars = vars.Characters;
            Assert.Equal(3, chars.Count);

            // Character 0: trailing-zeroed STAIN and RELATION
            Assert.Equal(0L, chars.GetInt1D(0, chars.StainSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(0, chars.StainSlotId, 1));
            Assert.Equal(2L, chars.GetInt1D(0, chars.StainSlotId, 2));
            Assert.Equal(1L, chars.GetInt1D(0, chars.StainSlotId, 3));
            Assert.Equal(0L, chars.GetInt1D(0, chars.StainSlotId, 4));
            Assert.Equal(0L, chars.GetInt1D(0, chars.StainSlotId, 5));
            Assert.Equal(150L, chars.GetInt1D(0, chars.RelationSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 1));
            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 50));

            // Character 1: fully zeroed STAIN and RELATION
            for (int i = 0; i < 6; i++)
            {
                Assert.Equal(0L, chars.GetInt1D(1, chars.StainSlotId, i));
            }

            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 50));

            // Character 2: untouched _Replace.csv defaults restored
            Assert.Equal(0L, chars.GetInt1D(2, chars.StainSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(2, chars.StainSlotId, 1));
            Assert.Equal(2L, chars.GetInt1D(2, chars.StainSlotId, 2));
            Assert.Equal(1L, chars.GetInt1D(2, chars.StainSlotId, 3));
            Assert.Equal(8L, chars.GetInt1D(2, chars.StainSlotId, 4));
            Assert.Equal(100L, chars.GetInt1D(2, chars.RelationSlotId, 0));
            Assert.Equal(100L, chars.GetInt1D(2, chars.RelationSlotId, 50));

            // PALAMLV and EXPLV remain all 0
            ReadOnlySpan<long> palamLv = vars.GetIntSpan(vars.PalamLvSlotId);
            for (int i = 0; i < palamLv.Length; i++)
            {
                Assert.Equal(0L, palamLv[i]);
            }

            ReadOnlySpan<long> expLv = vars.GetIntSpan(vars.ExpLvSlotId);
            for (int i = 0; i < expLv.Length; i++)
            {
                Assert.Equal(0L, expLv[i]);
            }
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(EraSaveFormat.Text)]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    public void SaveChara_AndLoadChara_PreservesZeroedAndDefaultStainAndRelation(EraSaveFormat format)
    {
        string workDir = CreateTempGameDir(
            """
            @SYSTEM_TITLE
            ADDVOIDCHARA
            STAIN:0:4 = 0
            FOR LOCAL, 0, VARSIZE("RELATION")
                RELATION:0:LOCAL = 0
            NEXT
            RELATION:0:2 = 75

            ADDVOIDCHARA
            FOR LOCAL, 0, VARSIZE("STAIN")
                STAIN:1:LOCAL = 0
            NEXT
            FOR LOCAL, 0, VARSIZE("RELATION")
                RELATION:1:LOCAL = 0
            NEXT

            ADDVOIDCHARA

            SAVECHARA "test_roster", "chara-zero-test", 0, 1, 2
            QUIT
            """);

        try
        {
            var storage = new InMemoryWritableStorage();

            using (HyperaGameHost saveHost = CreateHost(workDir, storage, format))
            {
                Assert.Equal(EngineStepStatus.Completed, saveHost.Engine.Step());
            }

            using HyperaGameHost loadHost = CreateHost(workDir, storage, format);
            Assert.True(loadHost.Engine.LoadCharaData("test_roster"));

            CharacterStore chars = loadHost.Engine.FastVariables!.Characters;
            Assert.Equal(3, chars.Count);

            // Chara 0: trailing-zeroed STAIN and RELATION
            Assert.Equal(2L, chars.GetInt1D(0, chars.StainSlotId, 2));
            Assert.Equal(1L, chars.GetInt1D(0, chars.StainSlotId, 3));
            Assert.Equal(0L, chars.GetInt1D(0, chars.StainSlotId, 4));
            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 0));
            Assert.Equal(75L, chars.GetInt1D(0, chars.RelationSlotId, 2));
            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 3));
            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 50));

            // Chara 1: fully zeroed STAIN and RELATION
            for (int i = 0; i < 6; i++)
            {
                Assert.Equal(0L, chars.GetInt1D(1, chars.StainSlotId, i));
            }

            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 50));

            // Chara 2: untouched defaults
            Assert.Equal(2L, chars.GetInt1D(2, chars.StainSlotId, 2));
            Assert.Equal(1L, chars.GetInt1D(2, chars.StainSlotId, 3));
            Assert.Equal(8L, chars.GetInt1D(2, chars.StainSlotId, 4));
            Assert.Equal(100L, chars.GetInt1D(2, chars.RelationSlotId, 0));
            Assert.Equal(100L, chars.GetInt1D(2, chars.RelationSlotId, 50));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(EraSaveFormat.Text)]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    public void UpstreamTrimmedAndOmittedCharacterSave_LoadsZerosInsteadOfReplaceDefaults(EraSaveFormat format)
    {
        string workDir = CreateTempGameDir(
            """
            @SYSTEM_TITLE
            QUIT
            """);

        try
        {
            var storage = new InMemoryWritableStorage();
            using HyperaGameHost host = CreateHost(workDir, storage, format);
            VariableStore vars = host.Engine.FastVariables!;

            // Simulate an upstream EmuEra save file where:
            // - Character 0 omits STAIN and RELATION completely (all zeros)
            // - Character 1 trims trailing zeros from STAIN ([0, 0, 2, 1]) and RELATION ([120, 0, 80])
            var upstreamSnap = new EraSaveSnapshot
            {
                Header = new EraSaveHeader(
                    vars.GameBase.Code,
                    vars.GameBase.Version,
                    "upstream-trimmed",
                    EraSaveFileType.Normal,
                    EraSaveSerializer.CurrentBinaryVersion,
                    format),
                Characters =
                {
                    new EraCharacterSaveData { No = 10, Name = "OmittedAllZero" },
                    new EraCharacterSaveData
                    {
                        No = 11,
                        Name = "TrailingTrimmed",
                        BuiltinVariables =
                        {
                            ["STAIN"] = EraSaveValue.FromIntArray([0L, 0L, 2L, 1L]),
                            ["RELATION"] = EraSaveValue.FromIntArray([120L, 0L, 80L]),
                        },
                    },
                },
            };

            string relPath = storage.GetSaveSlotVirtualPath(0, host.Engine.Options.UseSaveFolder);
            storage.WriteAllBytes(relPath, EraSaveSerializer.Save(upstreamSnap, format));

            Assert.True(host.Engine.LoadFromSlot(0));

            CharacterStore chars = vars.Characters;
            Assert.Equal(2, chars.Count);

            // Character 0: omitted STAIN and RELATION must be 0, not _Replace.csv defaults
            for (int i = 0; i < 6; i++)
            {
                Assert.Equal(0L, chars.GetInt1D(0, chars.StainSlotId, i));
            }

            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(0, chars.RelationSlotId, 50));

            // Character 1: trailing indices beyond saved length must be 0, not _Replace.csv defaults
            Assert.Equal(0L, chars.GetInt1D(1, chars.StainSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(1, chars.StainSlotId, 1));
            Assert.Equal(2L, chars.GetInt1D(1, chars.StainSlotId, 2));
            Assert.Equal(1L, chars.GetInt1D(1, chars.StainSlotId, 3));
            Assert.Equal(0L, chars.GetInt1D(1, chars.StainSlotId, 4));
            Assert.Equal(120L, chars.GetInt1D(1, chars.RelationSlotId, 0));
            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 1));
            Assert.Equal(80L, chars.GetInt1D(1, chars.RelationSlotId, 2));
            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 3));
            Assert.Equal(0L, chars.GetInt1D(1, chars.RelationSlotId, 50));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void InMemorySaveSlot_PreservesAllZeroPalamLvAndExpLv()
    {
        string workDir = CreateTempGameDir(
            """
            @SYSTEM_TITLE
            FOR LOCAL, 0, VARSIZE("PALAMLV")
                PALAMLV:LOCAL = 0
            NEXT
            FOR LOCAL, 0, VARSIZE("EXPLV")
                EXPLV:LOCAL = 0
            NEXT
            SAVEDATA 0, "in-memory-zero-levels"
            QUIT
            """);

        try
        {
            using HyperaGameHost host = CreateHost(workDir, storage: null, EraSaveFormat.Text);
            Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());

            VariableStore vars = host.Engine.FastVariables!;
            vars.ResetNonGlobalVariables();
            Assert.NotEqual(0L, vars.GetInt(vars.PalamLvSlotId, [1L]));
            Assert.NotEqual(0L, vars.GetInt(vars.ExpLvSlotId, [1L]));

            Assert.True(vars.TryLoadFromMemorySlot(0));

            ReadOnlySpan<long> palamLv = vars.GetIntSpan(vars.PalamLvSlotId);
            for (int i = 0; i < palamLv.Length; i++)
            {
                Assert.Equal(0L, palamLv[i]);
            }

            ReadOnlySpan<long> expLv = vars.GetIntSpan(vars.ExpLvSlotId);
            for (int i = 0; i < expLv.Length; i++)
            {
                Assert.Equal(0L, expLv[i]);
            }
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }
}
