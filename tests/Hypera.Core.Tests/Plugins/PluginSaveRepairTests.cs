using Hypera.Persistence;
using Hypera.Plugins;
using Hypera.Runtime;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

/// <summary>A save state loads completely or not at all, whatever plugins are there.</summary>
public sealed class PluginSaveRepairTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    private readonly PluginTestDirectory _dir = new();

    public void Dispose()
    {
        _kit.Dispose();
        _dir.Dispose();
    }

    private const string Go = "#HPR_INSTR GO()\n#DIM GOLD\n";

    private static void Answer(EmueraEngine engine, long value)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: value));
        engine.Step(100_000);
        Assert.Null(engine.FaultException);
    }

    private static byte[] Snapshot(EmueraEngine engine)
    {
        using EngineSaveState state = engine.CaptureSaveState(new SaveStateCaptureOptions { SavedAtUtc = DateTimeOffset.UnixEpoch });
        return SaveStateCodec.Serialize(state);
    }

    public static TheoryData<string, string, string> PluginVariables => new()
    {
        { "@H\n#DIM PRICE, 3\nPRICE:1 = 5\nJUMP ASK, PRICE\n", "", "" },
        { "@H\nLOCAL:1 = 5\nJUMP ASK, LOCAL\n", "", "" },
        { "@H\nJUMP P, 0\n@P(ARG)\nARG:1 = 5\nJUMP ASK, ARG\n", "", "" },
        { "@H\nSTOCK:1 = 5\nJUMP ASK, STOCK\n", "#DIM STOCK, 3\n", "" },
        { "@H\n#DIMS PRICE, 3\nPRICE:1 = 5\nJUMP ASK, PRICE\n", "", "S" },
    };

    [Theory]
    [MemberData(nameof(PluginVariables))]
    public void AFrameOfTheGameThatRefersToAVariableOfAPlugin_LoadsWithAndWithoutIt(string script, string header, string s)
    {
        // Both parameters are bound to the same variable.
        string game = "@MAIN\nGOLD = 100\nGO\n@ASK(FIRST, SECOND)\n#DIM" + s + " REF FIRST\n#DIM" + s + " REF SECOND\n"
            + "INPUT\nPRINTFORML before " + (s.Length == 0 ? "{FIRST:1}" : "%FIRST:1%") + "\n"
            + (s.Length == 0 ? "FIRST:1 = RESULT" : "FIRST:1 '= TOSTR(RESULT)") + "\n"
            + "PRINTFORML after " + (s.Length == 0 ? "{SECOND:1}" : "%SECOND:1%") + " {GOLD}\n";
        PluginPackage alice = _kit.Plugin("alice.shop", System.Text.RegularExpressions.Regex.Replace(script, "JUMP ASK, (\\w+)", "JUMP ASK, $1, $1"), ["GO()=H"], header);
        using HyperaGameHost first = Game(game, Go, [alice]);
        Assert.Equal(EngineStepStatus.WaitingInput, Start(first));
        byte[] saved = first.Engine.ExportSaveState();

        foreach (PluginPackage[] plugins in new PluginPackage[][] { [alice], [] })
        {
            using HyperaGameHost host = Game(game, Go, plugins);
            SaveStateRestoreResult result = host.Engine.ImportSaveState(saved);
            Assert.True(result.Succeeded, result.ErrorMessage);
            Answer(host.Engine, 7);
            Assert.Equal("before 5\nafter 7 100\n", Output(host.Engine));
        }
    }

    [Fact]
    public void AReferenceToAnArrayThatAnUpdateMadeSmaller_KeepsWhatItHeld()
    {
        const string Script = "@H\nSTOCK:5 = 5\nJUMP ASK, STOCK\n";
        const string Game_ = "@MAIN\nGO\n@ASK(PLACE)\n#DIM REF PLACE\nINPUT\nPRINTFORML {PLACE:5} {RESULT}\n";
        using HyperaGameHost first = Game(Game_, Go, [_kit.Plugin("alice.stock", Script, ["GO()=H"], "#DIM STOCK, 8\n")]);
        Start(first);
        byte[] saved = first.Engine.ExportSaveState();

        using HyperaGameHost host = Game(Game_, Go, [_kit.Plugin("alice.stock", "@H\n", ["GO()=H"], "#DIM STOCK, 2\n", version: "2.0.0")]);
        SaveStateRestoreResult result = host.Engine.ImportSaveState(saved);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Answer(host.Engine, 1);
        Assert.Equal("5 1\n", Output(host.Engine));
    }

    public static TheoryData<string> Damages => new() { "reference", "charaSize", "pages", "random" };

    [Theory]
    [MemberData(nameof(Damages))]
    public void ADamagedState_IsRefusedAndChangesNothing(string damage)
    {
        const string Script = "@MAIN\nADDVOIDCHARA\nCFLAG:0:1 = 3\nBIG:9000 = 4\nGOLD = 100\nCALL ASK, GOLD\n"
            + "@ASK(PLACE)\n#DIM REF PLACE\nINPUT\nPRINTFORML {PLACE} {CHARANUM}\n";
        const string Header = "#DIM GOLD\n#DIM BIG, 10000\n";
        using HyperaGameHost first = Game(Script, Header);
        Start(first);
        EngineSaveState state = first.Engine.CaptureSaveState();
        EngineSaveStatePayload payload = state.RequirePayload();
        VariableStoreSaveStateSnapshot variables = payload.Variables;
        CharacterStoreSaveStateSnapshot characters = payload.Characters;
        CallFrameSaveState[] frames = payload.CallStack;
        switch (damage)
        {
            case "reference":
                FrameLocalSaveState local = frames[^1].LocalSlots[0];
                frames[^1].LocalSlots[0] = local with { BoundRefTarget = local.BoundRefTarget! with { SlotName = "GONE" } };
                break;
            case "charaSize":
                characters = characters with
                {
                    IntSchemas = [.. characters.IntSchemas.Select(s => s with { Dim0 = int.MaxValue, Dim1 = 3 })],
                };
                break;
            case "pages":
                variables = variables with
                {
                    AllocatedSlots = [.. variables.AllocatedSlots.Select(v => v.Name == "BIG" ? v with { IntPageCount = 1 } : v)],
                };
                break;
            default:
                variables = variables with { SfmtIndex = -5 };
                break;
        }

        var damaged = new EngineSaveState(state.Metadata, new EngineSaveStatePayload
        {
            Variables = variables,
            Characters = characters,
            CallStack = frames,
            EventStack = payload.EventStack,
            SystemFlow = payload.SystemFlow,
            Console = payload.Console,
            Graphics = payload.Graphics,
            Sprites = payload.Sprites,
            Engine = payload.Engine,
            ObjectOwners = payload.ObjectOwners,
        });

        using HyperaGameHost host = Game(Script, Header);
        Start(host);
        Answer(host.Engine, 0);
        byte[] before = Snapshot(host.Engine);
        int undo = host.Engine.UndoCount;

        SaveStateRestoreResult result = host.Engine.RestoreSaveState(damaged);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.ErrorMessage!);
        Assert.Equal(before, Snapshot(host.Engine));
        Assert.Equal(undo, host.Engine.UndoCount);
    }

    private string Fingerprint(string instructions, string name = "A", string version = "1.0.0", int priority = 0) =>
        Opened($$"""
            {"schema":1,"id":"alice.print","version":"{{version}}","name":"{{name}}","author":"{{name}}","engine":"6.0",
             "priority":{{priority}},"instructions":[{{instructions}}]}
            """).Fingerprint;

    private PluginPackage Opened(string manifest)
    {
        string root = PluginTestDirectory.Plugin(_dir.Root, Guid.NewGuid().ToString("N"), manifest, "@H\n@OTHER\n@F\n#FUNCTION\n@G\n#FUNCTIONS\n");
        PluginLoadResult loaded = PluginPackage.Open(root);
        Assert.True(loaded.Package is not null, string.Join("\n", loaded.Problems.Select(p => p.ToString())));
        return loaded.Package;
    }

    [Fact]
    public void TheFingerprint_CoversWhatPluginJsonMakesRun_AndNothingElse()
    {
        const string One = """{"name":"ONE","params":["INT a"],"handler":"H"}""";
        const string Two = """{"name":"TWO","returns":"INT","params":[],"handler":"F"}""";
        string original = Fingerprint(One + "," + Two);

        Assert.Equal(original, Fingerprint(Two + "," + One, name: "B", version: "2.0.0", priority: 5));
        foreach (string changed in new[]
        {
            One.Replace("\"ONE\"", "\"UNO\""),
            One.Replace("INT a", "STR a"),
            One.Replace("INT a", "INT a?"),
            One.Replace("\"H\"", "\"OTHER\""),
            One.Replace("}", ",\"group\":\"g\"}"),
        })
        {
            Assert.NotEqual(original, Fingerprint(changed + "," + Two));
        }

        Assert.NotEqual(original, Fingerprint(One + "," + Two.Replace("INT", "STR").Replace("\"F\"", "\"G\"")));
    }
}
