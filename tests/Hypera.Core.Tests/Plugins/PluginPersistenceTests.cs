using System.Buffers.Binary;
using System.Text;
using Hypera.Configuration;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.Tests.Persistence;
using Hypera.VirtualFs;
using Xunit;
using ZstdSharp;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

/// <summary>What save states, undo, saves and replays keep when plugins are added, updated, swapped or removed.</summary>
public sealed class PluginPersistenceTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Go = "#HPR_INSTR GO()\n";

    private PluginPackage Waiting(string id, string version = "1.0.0", string extra = "") => _kit.Plugin(
        id, "@H\n#DIM SEEN\nSEEN = 4\nCALL WAITIN, SEEN\nPRINTFORML {SEEN} {RESULT}\n@WAITIN(PLACE)\n#DIM REF PLACE\nINPUT\nPLACE += RESULT\n" + extra,
        ["GO()=H"], version: version);

    private static void Answer(EmueraEngine engine, long value)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: value));
        engine.Step(100_000);
        Assert.Null(engine.FaultException);
    }

    // Messages come in the language of the machine that runs the test.
    private static string Localized(string key, params string[] args) =>
        HyperaLocalizer.Default.Format(key, cultureCode: null, key, args);

    private static string Differs(string how, params string[] args) => Localized("diag.plugin_differs." + how, args);

    private static long Int(HyperaGameHost host, string name, int index = 0)
    {
        VariableStore vars = host.Engine.FastVariables!;
        Assert.True(vars.TryResolveSlot(name, out int slot), name);
        return vars.GetInt1D(slot, index);
    }

    [Fact]
    public void SaveState_InTheGame_LoadsWithAnyPlugins_AndCreatesNothingOfTheMissingOnes()
    {
        PluginPackage alice = _kit.Plugin("alice.mine", "@H\nSEEN = 11\nCALL LATER, 1\n@LATER\nLOCAL = 2\n", ["GO()=H"], "#DIM SEEN = 3\n");
        PluginPackage bob = _kit.Plugin("bob.mine", "@H\nSEEN = 22\n", ["GO()=H"], "#DIM SEEN = 3\n");
        const string Script = "@MAIN\nMINE = 5\nGO\nINPUT\nPRINTFORML {MINE}\n@NEW\nLOCAL = 1\n";
        const string Header = Go + "#DIM MINE\n";
        using HyperaGameHost first = Game(Script, Header, [alice]);
        Start(first);
        byte[] saved = first.Engine.ExportSaveState();

        foreach (PluginPackage[] plugins in new PluginPackage[][] { [bob], [alice, bob], [bob, alice], [] })
        {
            using HyperaGameHost host = Game(Script, Header, plugins);
            using HyperaGameHost plain = Game(Script, Header);
            SaveStateRestoreResult result = host.Engine.ImportSaveState(saved);
            Assert.True(result.Succeeded, result.ErrorMessage);

            Assert.Equal(5, Int(host, "MINE"));
            if (plugins.FirstOrDefault() == bob) // Only the first of the two serves GO, so only that one is linked.
            {
                Assert.Equal(3, Int(host, "bob.mine!SEEN"));
            }

            if (plugins.FirstOrDefault() == alice)
            {
                Assert.Equal(11, Int(host, "alice.mine!SEEN"));
                continue;
            }

            VariableStore vars = host.Engine.FastVariables!;
            Assert.False(vars.TryResolveExistingSlot("alice.mine!SEEN", out _));
            Assert.False(vars.TryResolveExistingSlot("ARG@alice.mine!LATER", out _));
            Assert.True(vars.TryResolveSlot("LOCAL@NEW", out int id));
            Assert.True(plain.Engine.ImportSaveState(saved).Succeeded);
            Assert.True(plain.Engine.FastVariables!.TryResolveSlot("LOCAL@NEW", out int plainId));
            Assert.Equal(plainId, id);
            Answer(host.Engine, 0);
            Assert.EndsWith("5\n", Output(host.Engine));
        }
    }

    [Fact]
    public void SaveState_InsideAPlugin_NeedsTheSamePluginsAndNamesTheOneThatDiffers()
    {
        PluginPackage alice = Waiting("alice.wait");
        PluginPackage bob = _kit.Plugin("bob.other", "@H\nPRINTL bob\n", ["OTHER()=H"]);
        const string Script = "@MAIN\nGO\nOTHER\n";
        const string Header = Go + "#HPR_INSTR OTHER()\n";
        using HyperaGameHost first = Game(Script, Header, [alice, bob]);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(first));
        byte[] saved = first.Engine.ExportSaveState();

        using HyperaGameHost same = Game(Script, Header, [alice, bob]);
        SaveStateRestoreResult result = same.Engine.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Answer(same.Engine, 9);
        Assert.Equal("13 0\nbob\n", Output(same.Engine));
        Assert.Equal(["alice.wait", "bob.other"], result.Metadata!.Plugins.Select(p => p.Id));

        void Refused(string expected, params PluginPackage[] plugins)
        {
            using HyperaGameHost host = Game(Script, Header, plugins);
            byte[] before = host.Engine.ExportSaveState();
            SaveStateRestoreResult refused = host.Engine.ImportSaveState(saved);
            Assert.Equal(SaveStateRestoreFailureReason.PluginMismatch, refused.FailureReason);
            Assert.Contains(expected, refused.ErrorMessage);
            Assert.Equal(SaveStateCodec.Deserialize(before).Metadata.FunctionName, host.Engine.CaptureSaveState().Metadata.FunctionName);
            Assert.Equal(EngineStepStatus.Running, host.Engine.Status);
        }

        Refused(Differs("changed", "alice.wait", "1.0.0", "1.1.0"), Waiting("alice.wait", "1.1.0", "PRINTL new\n"), bob);
        Refused(Differs("missing", "alice.wait", "1.0.0"), bob);
        Refused(Differs("missing", "alice.wait", "1.0.0"));
        Refused(Differs("order", "alice.wait", "1.0.0"), bob, alice);
        using HyperaGameHost alone = Game(Script, Header, [alice]);
        byte[] without = alone.Engine.ExportSaveState();
        Assert.True(Game(Script, Header, [alice, bob]).Engine.ImportSaveState(without).Succeeded);
    }

    [Fact]
    public void SavesAndReplays_AreRefusedInTheLanguageOfTheEnginesUser()
    {
        PluginPackage alice = Waiting("alice.wait");
        using HyperaGameHost first = Game("@MAIN\nGO\n", Go, [alice]);
        Start(first);
        using HyperaGameHost without = Game("@MAIN\nGO\n", Go, []);
        without.Engine.Language = "zh-CN";

        string? save = without.Engine.ImportSaveState(first.Engine.ExportSaveState()).ErrorMessage;

        Assert.Equal(
            "此即时存档是在插件代码运行中制作的，需要完全相同的插件。需要插件 'alice.wait' 版本 1.0.0，但现在没有启用。请把插件恢复到当时的状态，或读取普通存档。",
            save);

        PluginPackage old = _kit.Plugin("alice.rec", "@H\nPRINTFORML %HPR_ENV_HOST%\n", ["GO()=H"]);
        ReplayTape tape = ReplayCodec.Deserialize(RecordHost(out _, old));
        using HyperaGameHost other = Game(HostScript, Go, [_kit.Plugin("alice.rec", "@H\nPRINTL new\n", ["GO()=H"], version: "2.0.0")]);
        other.Engine.Language = "en";
        using var player = new ReplayPlayer(other.Engine, tape);

        Assert.Equal(
            "This replay was recorded with other plugins. Plugin 'alice.rec' version 1.0.0 is needed, and version 2.0.0 in use has other code. Switch the plugins back to what they were, then play it again.",
            player.Initialize().Divergence?.Message);
    }

    [Fact]
    public void SaveState_InsideAPlugin_DoesNotMindAPluginAddedInFront_OnlyWhenNoneWasRunning()
    {
        PluginPackage alice = Waiting("alice.wait");
        PluginPackage bob = _kit.Plugin("bob.other", "@H\nPRINTL bob\n", ["OTHER()=H"]);
        const string Header = Go + "#HPR_INSTR OTHER()\n";
        using HyperaGameHost first = Game("@MAIN\nGO\nOTHER\n", Header, [alice]);
        Start(first);
        using HyperaGameHost more = Game("@MAIN\nGO\nOTHER\n", Header, [alice, bob]);

        SaveStateRestoreResult result = more.Engine.ImportSaveState(first.Engine.ExportSaveState());

        Assert.Equal(SaveStateRestoreFailureReason.PluginMismatch, result.FailureReason);
        Assert.Contains(Differs("added", "bob.other", "1.0.0"), result.ErrorMessage);
    }

    [Fact]
    public void SaveState_AfterAnUpdate_CopiesOldValuesByIndexIntoTheNewShapes()
    {
        PluginPackage Version(string header) => _kit.Plugin(
            "alice.shape", "@H\nVA:1 = 7\nVA:3 = 8\nVB:1:2 = 5\nVS:1 = x\nVK = 6\n", ["GO()=H"], header);
        using HyperaGameHost first = Game("@MAIN\nGO\nINPUT\n", Go, [Version("#DIM VA, 4\n#DIM VB, 2, 3\n#DIMS VS, 3\n#DIM VK\n")]);
        Start(first);
        using HyperaGameHost updated = Game(
            "@MAIN\nGO\nINPUT\n", Go, [Version("#DIM VA, 2\n#DIM VB, 4, 5\n#DIMS VS, 9\n#DIMS VK = \"new\"\n")]);

        SaveStateRestoreResult result = updated.Engine.ImportSaveState(first.Engine.ExportSaveState());

        Assert.True(result.Succeeded, result.ErrorMessage);
        VariableStore vars = updated.Engine.FastVariables!;
        VariableSlotStorage Slot(string name)
        {
            Assert.True(vars.TryResolveSlot("alice.shape!" + name, out int id), name);
            return vars.GetSlotOrThrow(id);
        }

        Assert.Equal((2, 7L), (Slot("VA").Dim0, Slot("VA").ReadIntFlat(1)));
        Assert.Equal((4, 5, 5L), (Slot("VB").Dim0, Slot("VB").Dim1, Slot("VB").ReadIntFlat((1 * 5) + 2)));
        Assert.Equal((9, "x"), (Slot("VS").Dim0, Slot("VS").ReadStrFlat(1)));
        Assert.Equal("new", Slot("VK").ReadStrFlat(0));
    }

    [Fact]
    public void SaveState_KeepsCharacterDataAndReferencesToIt()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.ref", "@H\nCALL SET, TALENT:0:2\n@SET(PLACE)\n#DIM REF PLACE\nINPUT\nPLACE = 3\n", ["GO()=H"]);
        const string Script = "@MAIN\nADDVOIDCHARA\nMARKS:0:1 = 8\nCALL F\n@F\nGO\nPRINTFORML {MARKS:0:1}\n";
        const string Header = Go + "#DIM CHARADATA MARKS, 4\n";
        using HyperaGameHost first = Game(Script, Header, [alice]);
        Start(first);
        using HyperaGameHost second = Game(Script, Header, [alice]);

        SaveStateRestoreResult result = second.Engine.ImportSaveState(first.Engine.ExportSaveState());

        Assert.True(result.Succeeded, result.ErrorMessage);
        Answer(second.Engine, 0);
        Assert.Equal("8\n", Output(second.Engine));
    }

    [Fact]
    public void Undo_AcrossAPluginCall_RestoresBothSides_AndRunsThePluginAgain()
    {
        PluginPackage alice = _kit.Plugin("alice.undo", "@H\nCOUNTED += 1\nINPUT\nCOUNTED += RESULT\nPRINTFORML {COUNTED}\n", ["GO()=H"], "#DIM COUNTED\n");
        using HyperaGameHost host = Game("@MAIN\nINPUT\nMINE = RESULT\nGO\nPRINTFORML {MINE}\nINPUT\n", Go + "#DIM MINE\n", [alice]);
        EmueraEngine engine = host.Engine;
        engine.MaxUndoSteps = 8;
        Start(host);
        Answer(engine, 5);
        Answer(engine, 10);
        Assert.Equal((11, 5), (Int(host, "alice.undo!COUNTED"), Int(host, "MINE")));

        Assert.True(engine.TryUndo());
        Assert.True(engine.TryUndo());
        Assert.Equal((0, 0), (Int(host, "alice.undo!COUNTED"), Int(host, "MINE")));
        Answer(engine, 2);
        Answer(engine, 1);

        Assert.EndsWith("2\n2\n", Output(engine));
    }

    private static HyperaGameHost Stored(string script, string header, bool binary, InMemoryWritableStorage storage, params PluginPackage[] plugins)
    {
        HyperaGameHost host = Game(
            script, header, plugins, runtime: RuntimeOptions.Default with { SystemSaveInBinary = binary, ZipSaveData = false });
        host.Engine.ConfigureWritableStorage(storage);
        return host;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Saves_MadeWhileAPluginIsOff_KeepItsValues_UntilTheGameResetsThem(bool binary)
    {
        PluginPackage alice = _kit.Plugin(
            "alice.save", "@H\nEVER = 20\nKEPT = 6\n", ["GO()=H"], "#DIM GLOBAL SAVEDATA EVER\n#DIM SAVEDATA KEPT\n");
        const string Script = "@MAIN\nGO\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n@SAVE\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n"
            + "@LOAD\nLOADGLOBAL\nLOADDATA 1\n@RESET\nRESETGLOBAL\nRESETDATA\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n";
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost with = Stored(Script, Go, binary, storage, alice))
        {
            Run(with);
        }

        void Without(Action<HyperaGameHost> act)
        {
            using HyperaGameHost host = Stored(Script, Go, binary, storage);
            act(host);
            Assert.Null(host.Engine.FaultException);
        }

        (long, long) Values()
        {
            using HyperaGameHost host = Stored(Script, Go, binary, storage, alice);
            Assert.True(host.Engine.LoadGlobal());
            Assert.True(host.Engine.LoadFromSlot(1));
            return (Int(host, "alice.save!EVER"), Int(host, "alice.save!KEPT"));
        }

        Without(host =>
        {
            Assert.True(host.Engine.LoadFromSlot(1));
            host.Engine.SaveToSlot(1, "x");
            host.Engine.SaveGlobal();
        });
        Assert.Equal((20, 6), Values());

        Without(host => Start(host, "SAVE"));
        Assert.Equal((20, 0), Values());

        Without(host => Start(host, "RESET"));
        Assert.Equal((0, 0), Values());
    }

    [Theory]
    [InlineData("RESETGLOBAL\nSAVEGLOBAL\n", 0, 6)]
    [InlineData("RESETDATA\nSAVEDATA 1, \"x\"\n", 20, 0)]
    [InlineData("RESETGLOBAL\nLOADGLOBAL\nSAVEGLOBAL\n", 20, 6)]
    public void Saves_DropAnAbsentPluginsValuesWithTheRest(string reset, long ever, long kept)
    {
        PluginPackage alice = _kit.Plugin(
            "alice.save", "@H\nEVER = 20\nKEPT = 6\n", ["GO()=H"], "#DIM GLOBAL SAVEDATA EVER\n#DIM SAVEDATA KEPT\n");
        string script = "@MAIN\nGO\nSAVEGLOBAL\nSAVEDATA 1, \"x\"\n@OTHER\nLOADGLOBAL\n@RESET\n" + reset;
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost with = Stored(script, Go, false, storage, alice))
        {
            Run(with);
        }

        using (HyperaGameHost without = Stored(script, Go, false, storage))
        {
            Start(without, "OTHER");
            Assert.True(without.Engine.LoadFromSlot(1));
            Start(without, "RESET");
            Assert.Null(without.Engine.FaultException);
        }

        using HyperaGameHost again = Stored(script, Go, false, storage, alice);
        Assert.True(again.Engine.LoadGlobal());
        Assert.True(again.Engine.LoadFromSlot(1));
        Assert.Equal((ever, kept), (Int(again, "alice.save!EVER"), Int(again, "alice.save!KEPT")));
    }

    [Fact]
    public void LoadGlobal_SetsAPluginsVariableThatWasZeroWhenSaved()
    {
        PluginPackage alice = _kit.Plugin(
            "alice.save", "@H\nSAVEGLOBAL\nEVER = 20\nLOADGLOBAL\nPRINTFORML {EVER}\n", ["GO()=H"], "#DIM GLOBAL SAVEDATA EVER\n");
        using HyperaGameHost host = Game("@MAIN\nGO\n", Go, [alice]);

        Assert.Equal("0\n", Run(host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Saves_KeepAGamesAndAPluginsVariableOfOneNameApart(bool binary)
    {
        const string Variables = "#DIM SAVEDATA KEPT, 3\n#DIMS SAVEDATA WORD\n#DIM GLOBAL SAVEDATA EVER\n";
        PluginPackage alice = _kit.Plugin("alice.save", "@H\nKEPT:1 = 2\nWORD = theirs\nEVER = 20\n", ["GO()=H"], Variables);
        const string Script = "@MAIN\nKEPT:1 = 1\nWORD = ours\nEVER = 10\nGO\nSAVEDATA 0, \"x\"\nSAVEGLOBAL\n";
        const string Header = Go + Variables;
        var storage = new InMemoryWritableStorage();
        using (HyperaGameHost writer = Stored(Script, Header, binary, storage, alice))
        {
            Run(writer);
        }

        (long, long, string, long, long, string) Load(params PluginPackage[] plugins)
        {
            using HyperaGameHost host = Stored(Script, Header, binary, storage, plugins);
            Assert.True(host.Engine.LoadGlobal());
            Assert.True(host.Engine.LoadFromSlot(0));
            VariableStore vars = host.Engine.FastVariables!;
            string Word(string name) => vars.TryResolveSlot(name, out int id) ? vars.GetSlotOrThrow(id).ReadStrFlat(0) : "-";
            bool theirs = plugins.Length > 0;
            Assert.Equal(theirs, vars.TryResolveExistingSlot("alice.save!KEPT", out _));
            return (Int(host, "KEPT", 1), Int(host, "EVER"), Word("WORD"),
                theirs ? Int(host, "alice.save!KEPT", 1) : 0, theirs ? Int(host, "alice.save!EVER") : 0, Word("alice.save!WORD"));
        }

        Assert.Equal((1, 10, "ours", 2, 20, "theirs"), Load(alice));
        Assert.Equal((1, 10, "ours", 0, 0, "-"), Load());

        // An update that changes what a variable holds leaves it as declared and does not touch the rest.
        PluginPackage changed = _kit.Plugin(
            "alice.save", "@H\n", ["GO()=H"], "#DIMS SAVEDATA KEPT = \"new\"\n#DIM SAVEDATA WORD = 4\n#DIM GLOBAL SAVEDATA EVER, 2\n");
        using HyperaGameHost after = Stored(Script, Header, binary, storage, changed);
        Assert.True(after.Engine.LoadGlobal());
        Assert.True(after.Engine.LoadFromSlot(0));
        Assert.Equal((1, 10, 4, 20), (Int(after, "KEPT", 1), Int(after, "EVER"), Int(after, "alice.save!WORD"), Int(after, "alice.save!EVER")));
    }

    private byte[] RecordHost(out string shown, params PluginPackage[] plugins)
    {
        using HyperaGameHost host = Game(HostScript, Go, plugins);
        host.Engine.HostEnvironment = new HyperaEnvironment("server", true);
        using var recorder = new ReplayRecorder(host.Engine);
        host.Engine.StartSystemFlow();
        host.Engine.Step(100_000);
        Answer(host.Engine, 1);
        shown = Output(host.Engine);
        return ReplayCodec.Serialize(recorder.BuildTape());
    }

    private const string HostScript = "@SYSTEM_TITLE\nGO\nINPUT\nPRINTFORML {HPR_ENV_HOST == \"server\"} %HPR_ENV_HOST%\nINPUT\n";

    [Fact]
    public void Replay_ReturnsTheRecordedEnvironment_AndRefusesOtherPlugins()
    {
        PluginPackage alice = _kit.Plugin("alice.rec", "@H\nPRINTFORML %HPR_ENV_HOST%\n", ["GO()=H"]);
        ReplayTape tape = ReplayCodec.Deserialize(RecordHost(out string shown, alice));
        Assert.Equal("alice.rec", Assert.Single(tape.Header.Plugins!).Id);

        using HyperaGameHost desktop = Game(HostScript, Go, [alice], seed: tape.Header.InitialRandomSeed);
        desktop.Engine.HostEnvironment = new HyperaEnvironment("desktop", false);
        using (var player = new ReplayPlayer(desktop.Engine, tape))
        {
            ReplayStepResult started = player.Initialize();
            Assert.True(started.Succeeded, started.Divergence?.Message);
            ReplayStepResult stepped = player.StepNextInput();
            Assert.True(stepped.Succeeded, stepped.Divergence?.Message);
            Assert.Equal(shown, Output(desktop.Engine));
        }

        Assert.Equal("desktop", desktop.Engine.HostEnvironment.Host);

        PluginPackage updated = _kit.Plugin("alice.rec", "@H\nPRINTL new\n", ["GO()=H"], version: "2.0.0");
        using HyperaGameHost other = Game(HostScript, Go, [updated], seed: tape.Header.InitialRandomSeed);
        using var refused = new ReplayPlayer(other.Engine, tape);
        ReplayStepResult result = refused.Initialize();
        Assert.Equal(ReplayDivergenceKind.PluginMismatch, result.Divergence?.Kind);
        Assert.Contains(Differs("changed", "alice.rec", "1.0.0", "2.0.0"), result.Divergence!.Message);

        using HyperaGameHost allowed = Game(HostScript, Go, [updated]);
        using var anyway = new ReplayPlayer(
            allowed.Engine, tape, new ReplayPlaybackOptions { AllowPluginMismatch = true, VerifyStateDigests = false, VerifyFinalStateDigest = false });
        Assert.True(anyway.Initialize().Succeeded);
        Assert.Equal("new\n", Output(allowed.Engine));
    }

    [Fact]
    public void VersionOneReplay_StillPlays_AndVersionOneSaveStateChangesNothing()
    {
        ReplayTape tape = ReplayCodec.Deserialize(VersionOneFiles.Replay);
        Assert.Null(tape.Header.Plugins);
        Assert.Null(tape.Header.Environment);
        using HyperaGameHost host = Game(VersionOneFiles.Script, seed: tape.Header.InitialRandomSeed);
        using var player = new ReplayPlayer(host.Engine, tape, new ReplayPlaybackOptions { AllowFingerprintMismatch = true });
        ReplayStepResult started = player.Initialize();
        Assert.True(started.Succeeded, started.Divergence?.Message);
        ReplayStepResult stepped = player.StepNextInput();
        Assert.True(stepped.Succeeded, stepped.Divergence?.Message);
        Assert.Contains("got 42", Output(host.Engine));

        using HyperaGameHost target = Game(VersionOneFiles.Script);
        Start(target, "SYSTEM_TITLE");
        string before = target.Engine.ComputeDeterministicStateDigestHex();
        SaveStateRestoreResult result = target.Engine.ImportSaveState(VersionOneFiles.SaveState);
        Assert.Equal(SaveStateRestoreFailureReason.UnsupportedFormatVersion, result.FailureReason);
        Assert.Contains(Localized("diag.savestate_older_version", "1", "2"), result.ErrorMessage);
        Assert.Equal(before, target.Engine.ComputeDeterministicStateDigestHex());
    }

    // An extension area with one section, as a later Hypera might write it.
    private static byte[] Area(bool required)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(1u);
        w.Write("TASK"u8);
        w.Write((ushort)(required ? 1 : 0));
        w.Write((ushort)1);
        w.Write(8ul);
        w.Write(123L);
        w.Flush();
        return ms.ToArray();
    }

    // Changes the payload of a .hss file and puts its lengths and checksum right.
    private static byte[] Rewrite(byte[] hss, Func<byte[], byte[]> change)
    {
        int envelope = 12 + BinaryPrimitives.ReadInt32LittleEndian(hss.AsSpan(8));
        using var decompressor = new Decompressor();
        byte[] payload = change(decompressor.Unwrap(hss.AsSpan(envelope + 20)).ToArray());
        using var compressor = new Compressor();
        byte[] packed = compressor.Wrap(payload).ToArray();
        byte[] result = [.. hss.AsSpan(0, envelope), .. new byte[20], .. packed];
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(envelope), payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(envelope + 8), Crc32Helper.Compute(payload));
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(envelope + 12), packed.Length);
        return result;
    }

    [Fact]
    public void LaterAdditions_AreSkippedWhenOptional_AndOtherwiseNamedAsNewer()
    {
        using HyperaGameHost host = Game("@SYSTEM_TITLE\nINPUT\n");
        using var recorder = new ReplayRecorder(host.Engine);
        Start(host, "SYSTEM_TITLE");
        byte[] hss = host.Engine.ExportSaveState();
        byte[] hrp = ReplayCodec.Serialize(recorder.BuildTape());

        // Both files end with the count of an empty area.
        byte[] State(bool required) => Rewrite(hss, payload => [.. payload.AsSpan(0, payload.Length - 4), .. Area(required)]);
        byte[] Tape(bool required) => [.. hrp.AsSpan(0, hrp.Length - 4), .. Area(required)];

        Assert.True(host.Engine.ImportSaveState(State(required: false)).Succeeded);
        SaveStateRestoreResult state = host.Engine.ImportSaveState(State(required: true));
        Assert.Equal(Localized("diag.savestate_newer_version"), state.ErrorMessage);
        Assert.True(ReplayCodec.TryDeserialize(Tape(required: false), out _, out _, out string? error), error);
        Assert.False(ReplayCodec.TryDeserialize(Tape(required: true), out _, out _, out error));
        Assert.Equal(Localized("diag.replay_newer_version"), error);

        // The first byte after the frame count says what kind of frame follows.
        byte[] unknownFrame = Rewrite(hss, payload =>
        {
            int stack = payload.AsSpan().IndexOf("STCK"u8);
            Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(stack + 4)));
            payload[stack + 8] = 1;
            return payload;
        });
        state = host.Engine.ImportSaveState(unknownFrame);
        Assert.Equal(SaveStateRestoreFailureReason.UnsupportedFormatVersion, state.FailureReason);
        Assert.Equal(Localized("diag.savestate_newer_version"), state.ErrorMessage);
    }
}
