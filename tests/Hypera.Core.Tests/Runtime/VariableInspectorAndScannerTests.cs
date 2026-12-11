using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Runtime;
using Hypera.Runtime.Inspection;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class VariableInspectorAndScannerTests
{
    private static HyperaGameHost CreateInspectableHost()
    {
        var vfs = new MemoryTestVfs();
        vfs.AddFile("csv/GameBase.csv", "タイトル,InspectorTest\nコード,12345\nバージョン,1000\n");
        vfs.AddFile("csv/Base.csv", "0,体力\n1,気力\n");
        vfs.AddFile("csv/Abl.csv", "0,従順\n1,欲望\n");
        vfs.AddFile("csv/Talent.csv", "3,恋慕\n");
        vfs.AddFile("csv/Chara0.csv", "番号,0\n名前,Alice\n呼び名,Ali\n基礎,0,1500\n基礎,1,800\n能力,1,4\n素質,3,1\n");
        vfs.AddFile("csv/Chara1.csv", "番号,1\n名前,Bob\n呼び名,Bobby\n基礎,0,2200\n能力,0,2\n");
        vfs.AddFile("erb/Header.erh", "#DIM MY_GOLD\n#DIMS MY_TITLE\n");
        vfs.AddFile("erb/Main.erb", """
            @SYSTEM_TITLE
            #DIM DYNAMIC LOCAL_SECRET = 777
            MONEY = 12345
            FLAG:10 = 42
            MY_GOLD = 999
            MY_TITLE = Hero
            ADDCHARA 0
            ADDCHARA 1
            TARGET = 0
            MASTER = 1
            PRINTL Ready
            INPUT
            MONEY -= 200
            MY_GOLD -= 150
            BASE:0:0 = 1100
            INPUT
            """);

        HyperaGameHost host = HyperaGameHost.LoadFromVfs(vfs, ownsVfs: false, options: new HyperaGameLoadOptions
        {
            AutoStartSystemFlow = true,
            RandomSeed = 42,
        });
        host.Engine.MaxUndoSteps = 5;
        host.Engine.Step(100_000);
        Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Status);
        return host;
    }

    [Fact]
    public void Inspector_ListsGlobalsCharactersAndLocals_WithoutMaterializingUntouchedSlots()
    {
        using HyperaGameHost host = CreateInspectableHost();
        EmueraEngine engine = host.Engine;
        int materializedBefore = engine.FastVariables!.MaterializedSlotCount;

        IReadOnlyList<CharacterRosterEntry> chars = EngineVariableInspector.GetCharacters(engine);
        Assert.Equal(2, chars.Count);
        Assert.Equal("Alice", chars[0].Name);
        Assert.True(chars[0].IsTarget);
        Assert.Equal("Bob", chars[1].Name);
        Assert.True(chars[1].IsMaster);

        IReadOnlyList<VariableSummaryEntry> globals = EngineVariableInspector.ListVariables(engine, VariableInspectorScope.Global);
        Assert.Contains(globals, v => v.Name.Equals("MONEY", StringComparison.OrdinalIgnoreCase) && v.PreviewValue == "12345");
        Assert.Contains(globals, v => v.Name.Equals("MY_GOLD", StringComparison.OrdinalIgnoreCase) && v.PreviewValue == "999");
        Assert.Contains(globals, v => v.Name.Equals("MY_TITLE", StringComparison.OrdinalIgnoreCase) && v.PreviewValue == "Hero");

        // Listing variables must NOT force untouched slots in the module to allocate backing storage.
        Assert.Equal(materializedBefore, engine.FastVariables.MaterializedSlotCount);

        // Searching by CSV semantic label "体力" locates BASE / MAXBASE!
        IReadOnlyList<VariableSummaryEntry> staminaVars = EngineVariableInspector.ListVariables(engine, VariableInspectorScope.Character, search: "体力");
        Assert.Contains(staminaVars, v => v.Name.Equals("BASE", StringComparison.OrdinalIgnoreCase));

        // Active frame dynamic local is visible while suspended at INPUT.
        IReadOnlyList<VariableSummaryEntry> locals = EngineVariableInspector.ListVariables(engine, VariableInspectorScope.FunctionLocal);
        Assert.Contains(locals, v => v.Name.Equals("LOCAL_SECRET", StringComparison.OrdinalIgnoreCase) && v.PreviewValue == "777");
    }

    [Fact]
    public void Inspector_InspectsElementsWithSemanticLabels_AndWritesWithUndoGuard()
    {
        using HyperaGameHost host = CreateInspectableHost();
        EmueraEngine engine = host.Engine;

        VariableElementsPage? basePage = EngineVariableInspector.InspectVariable(
            engine,
            "BASE",
            VariableInspectorScope.Character,
            characterIndex: 0,
            nonDefaultOnly: true);
        Assert.NotNull(basePage);
        Assert.Contains(basePage!.Entries, e => e.Indices.SequenceEqual([0]) && e.SemanticLabel == "体力" && e.IntValue == 1500);
        Assert.Contains(basePage.Entries, e => e.Indices.SequenceEqual([1]) && e.SemanticLabel == "気力" && e.IntValue == 800);

        // Edit MONEY with hex notation and verify Undo restores original value.
        int undoBefore = engine.UndoCount;
        VariableMutationResult moneyEdit = EngineVariableInspector.TrySetValue(
            engine,
            VariableInspectorScope.Global,
            "MONEY",
            [],
            "0x1000",
            captureUndoCheckpoint: true);
        Assert.True(moneyEdit.Success);
        Assert.True(moneyEdit.UndoCheckpointCaptured);
        Assert.Equal("12345", moneyEdit.PreviousValue);
        Assert.Equal("4096", moneyEdit.NewValue);
        Assert.Equal(undoBefore + 1, engine.UndoCount);
        Assert.Equal(4096L, engine.FastVariables!.GetInt0D(engine.FastVariables.MoneySlotId));

        Assert.True(engine.TryUndo());
        Assert.Equal(12345L, engine.FastVariables.GetInt0D(engine.FastVariables.MoneySlotId));

        // Edit character BASE:0:0, string MY_TITLE, and active frame local LOCAL_SECRET.
        Assert.True(EngineVariableInspector.TrySetValue(engine, VariableInspectorScope.Character, "BASE", [0], "9999", characterIndex: 0).Success);
        Assert.Equal(9999L, engine.FastCharacters!.GetInt1D(0, engine.FastCharacters.BaseSlotId, 0));

        Assert.True(EngineVariableInspector.TrySetValue(engine, VariableInspectorScope.Global, "MY_TITLE", [], "Archmage").Success);
        VariableElementsPage? titlePage = EngineVariableInspector.InspectVariable(engine, "MY_TITLE", VariableInspectorScope.Global);
        Assert.Equal("Archmage", titlePage!.Entries[0].StrValue);

        Assert.True(EngineVariableInspector.TrySetValue(engine, VariableInspectorScope.FunctionLocal, "LOCAL_SECRET", [], "888", functionName: "SYSTEM_TITLE").Success);
        VariableElementsPage? localPage = EngineVariableInspector.InspectVariable(engine, "LOCAL_SECRET", VariableInspectorScope.FunctionLocal, functionName: "SYSTEM_TITLE");
        Assert.Equal(888L, localPage!.Entries[0].IntValue);

        // Reject out-of-range, invalid format, and read-only variables.
        Assert.False(EngineVariableInspector.TrySetValue(engine, VariableInspectorScope.Global, "MONEY", [], "not-a-number").Success);
        Assert.False(EngineVariableInspector.TrySetValue(engine, VariableInspectorScope.Global, "CHARANUM", [], "99").Success);
        Assert.False(EngineVariableInspector.TrySetValue(engine, VariableInspectorScope.Character, "BASE", [999999], "1", characterIndex: 0).Success);
    }

    [Fact]
    public void ValueScanner_NarrowsDownChangedVariablesAcrossGameSteps()
    {
        using HyperaGameHost host = CreateInspectableHost();
        EmueraEngine engine = host.Engine;
        var scanner = new VariableScanSession();

        // 1. Exact value scan for 999 -> locates MY_GOLD
        VariableScanResult exact = scanner.FirstScan(engine, new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 999));
        Assert.Contains(exact.Candidates, c => c.VariableName.Equals("MY_GOLD", StringComparison.OrdinalIgnoreCase));

        // 2. Capture unknown-value baseline, step game forward (MONEY -= 200, MY_GOLD -= 150, BASE:0:0 1500->1100), then NextScan(Decreased)
        scanner.CaptureBaseline(engine);
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: 0));
        engine.Step(100_000);
        Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);

        VariableScanResult decreased = scanner.NextScan(engine, new VariableScanQuery(VariableScanMode.Decreased));
        Assert.Contains(decreased.Candidates, c => c.VariableName.Equals("MONEY", StringComparison.OrdinalIgnoreCase) && c.CurrentIntValue == 12145);
        Assert.Contains(decreased.Candidates, c => c.VariableName.Equals("MY_GOLD", StringComparison.OrdinalIgnoreCase) && c.CurrentIntValue == 849);
        Assert.Contains(decreased.Candidates, c => c.Scope == VariableInspectorScope.Character && c.VariableName.Equals("BASE", StringComparison.OrdinalIgnoreCase) && c.CharacterIndex == 0 && c.Indices.SequenceEqual([0]) && c.CurrentIntValue == 1100);

        // 3. Narrow further with exact new value 1100 -> isolates BASE:0:0
        VariableScanResult narrowed = scanner.NextScan(engine, new VariableScanQuery(VariableScanMode.ExactInt, IntValue: 1100));
        Assert.Single(narrowed.Candidates);
        Assert.Equal("BASE:0:0", narrowed.Candidates[0].CoordinateDisplay);
        Assert.Equal("体力", narrowed.Candidates[0].SemanticLabel);

        // 4. Text scan finds Alice's NAME & MY_TITLE
        VariableScanResult textHits = scanner.FirstScan(engine, new VariableScanQuery(VariableScanMode.ContainsText, TextValue: "Her"));
        Assert.Contains(textHits.Candidates, c => c.VariableName.Equals("MY_TITLE", StringComparison.OrdinalIgnoreCase));
    }
}
