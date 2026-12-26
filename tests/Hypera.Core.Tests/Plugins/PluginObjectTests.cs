using System.Globalization;
using System.Text;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Plugins;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.VirtualFs;
using Hypera.Tests.Persistence;
using Xunit;
using static Hypera.Tests.Plugins.LinkerTestKit;

namespace Hypera.Tests.Plugins;

/// <summary>Canvases, sprites, maps, XML documents and data tables belong to whoever's code creates them.</summary>
public sealed class PluginObjectTests : IDisposable
{
    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private const string Alice = "alice.one";
    private const string Bob = "bob.two";
    private const string Instructions = "#HPR_INSTR ACT_A(INT op)\n#HPR_INSTR ACT_B(INT op)\n";

    // The game and the plugins run this same text. ME tells them apart in what they make.
    private const string Objects = """
        @OPS(OP, ME)
        #DIM OP
        #DIM ME
        SELECTCASE OP
        CASE 0
            PRINTFORML {ME} {GCREATE(1, 2 + ME, 2)} {GCLEAR(1, 0xFF000000 + ME)}
        CASE 1
            PRINTFORML {ME} {GDISPOSE(1)}
        CASE 2
            PRINTFORML {ME} {SPRITECREATE("icon", 1)}
        CASE 3
            PRINTFORML {ME} {SPRITEDISPOSE("icon")}
        CASE 4
            PRINTFORML {ME} {MAP_CREATE("cache")}
            PRINTFORML {ME} {MAP_SET("cache", "who", TOSTR(ME))}
        CASE 5
            PRINTFORML {ME} {MAP_RELEASE("cache")}
        CASE 6
            PRINTFORML {ME} {XML_DOCUMENT(0, @"<a>%TOSTR(ME)%</a>")}
        CASE 7
            PRINTFORML {ME} {XML_RELEASE(0)}
        CASE 8
            PRINTFORML {ME} {DT_CREATE("t")}
            DT_COLUMN_ADD "t", "who", "int64"
            DT_ROW_ADD "t", "who", ME
        CASE 9
            PRINTFORML {ME} {DT_RELEASE("t")}
        CASE 10
            PRINTFORML {ME} {SPRITEDISPOSEALL(0)}
        CASEELSE
            PRINTFORML {ME} {GCREATED(1)} {GWIDTH(1)} {SPRITECREATED("icon")} {SPRITEWIDTH("icon")} {MAP_EXIST("cache")} [%MAP_GET("cache", "who")%] {XML_EXIST(0)} [%XML_TOSTR(0)%] {DT_EXIST("t")} {DT_ROW_LENGTH("t")}
            HTML_PRINT "<img src='icon'>"
            PRINTFORML %HTML_GETPRINTEDSTR()%
        ENDSELECT

        """;

    private PluginPackage Operator(string id, string instruction, int me) => _kit.Plugin(
        id, $"@H(OP)\n#DIM OP\nCALL OPS, OP, {me}\n" + Objects, [$"{instruction}(INT op)=H"]);

    private sealed class Owned
    {
        public int? Canvas; // Its width.
        public int? Sprite; // Its width.
        public bool Map, Xml, Table;
    }

    // What a script of owner `me` is told, from who owns what.
    private static void Expect(StringBuilder text, Owned[] all, int op, int me)
    {
        Owned own = all[me];
        Owned game = all[0];
        int canvas = own.Canvas ?? game.Canvas ?? 0;
        void Line(params object[] values) => text.Append(me).Append(' ').AppendJoin(' ', values).Append('\n');
        switch (op)
        {
            case 0:
                own.Canvas = 2 + me;
                Line(1, 1);
                break;
            case 1:
                Line(own.Canvas is null ? 0 : 1);
                own.Canvas = null;
                break;
            case 2:
                if (canvas != 0)
                {
                    own.Sprite = canvas;
                }

                Line(canvas != 0 ? 1 : 0);
                break;
            case 3:
                Line(own.Sprite is null ? 0 : 1);
                own.Sprite = null;
                break;
            case 4:
                Line(own.Map ? 0 : 1);
                own.Map = true;
                Line(1);
                break;
            case 5:
                Line(1);
                own.Map = false;
                break;
            case 6:
                Line(own.Xml ? 0 : 1);
                own.Xml = true;
                break;
            case 7:
                Line(own.Xml ? 1 : 0);
                own.Xml = false;
                break;
            case 8:
                Line(own.Table ? 0 : 1);
                own.Table = true;
                break;
            case 9:
                Line(1);
                own.Table = false;
                break;
            case 10:
                Line(own.Sprite is null ? 0 : 1);
                own.Sprite = null;
                break;
        }
    }

    // Row counts depend on the whole history, so they are tracked beside the flags.
    private static void Observe(StringBuilder text, Owned[] all, int[] rows, int me)
    {
        Owned own = all[me];
        Owned game = all[0];
        int canvas = own.Canvas ?? game.Canvas ?? 0;
        int? map = own.Map ? me : game.Map ? 0 : null;
        int? xml = own.Xml ? me : game.Xml ? 0 : null;
        int table = own.Table ? rows[me] : game.Table ? rows[0] : -1;
        text.Append(CultureInfo.InvariantCulture, $"{me} {(own.Canvas is null ? 0 : 1)} {canvas} {(own.Sprite is null ? 0 : 1)} {own.Sprite ?? game.Sprite ?? 0} ");
        text.Append(CultureInfo.InvariantCulture, $"{(own.Map ? 1 : 0)} [{map}] {(own.Xml ? 1 : 0)} [{(xml is null ? "" : $"<a>{xml}</a>")}] {(own.Table ? 1 : 0)} {table}\n");

        // The picture is named when it is printed: the plugin's own, else the game's, else still the plugin's.
        string source = me != 0 && (own.Sprite is not null || game.Sprite is null) ? (me == 1 ? Alice : Bob) + "!icon" : "icon";
        // The line with the picture, then the same text as HTML_GETPRINTEDSTR gives it.
        string html = $"<img src='{source}'>\n";
        text.Append(html).Append(html);
    }

    private static string Printed(EmueraEngine engine) => string.Concat(
        engine.ConsoleBuffer.PhysicalLines.Select(l => (l.RawHtml.StartsWith("<img", StringComparison.Ordinal) && l.PlainText.Length == 0 ? l.RawHtml : l.PlainText) + "\n"));

    [Fact]
    public void RandomCreatingAndDisposing_GivesEveryOwnerItsOwn_AndTheGameWhatItHasWithoutPlugins()
    {
        PluginPackage[] plugins = [Operator(Alice, "ACT_A", 1), Operator(Bob, "ACT_B", 2)];
        for (int seed = 0; seed < 12; seed++)
        {
            var random = new Random(seed);
            var script = new StringBuilder("@MAIN\n");
            var alone = new StringBuilder("@MAIN\n");
            var expected = new StringBuilder();
            var expectedAlone = new StringBuilder();
            Owned[] all = [new(), new(), new()];
            int[] rows = new int[3];
            for (int step = 0; step < 120; step++)
            {
                int me = random.Next(3);
                int op = random.Next(12);
                string call = me == 0 ? $"CALL OPS, {op}, 0\n" : $"{(me == 1 ? "ACT_A" : "ACT_B")} {op}\n";
                script.Append(call);
                if (op == 8)
                {
                    rows[me] = all[me].Table ? rows[me] + 1 : 1;
                }

                var said = new StringBuilder();
                if (op == 11)
                {
                    Observe(said, all, rows, me);
                }
                else
                {
                    Expect(said, all, op, me);
                }

                expected.Append(said);
                if (me == 0)
                {
                    alone.Append(call);
                    expectedAlone.Append(said);
                }
            }

            using HyperaGameHost together = Game(script + Objects, Instructions, plugins);
            using HyperaGameHost plain = Game(alone + Objects);
            Run(together);
            Run(plain);

            Assert.Equal(expected.ToString(), Printed(together.Engine));
            Assert.Equal(expectedAlone.ToString(), Printed(plain.Engine));
        }
    }

    [Fact]
    public void APlugin_DrawsOnTheGamesCanvas_AndFillsItsContainers()
    {
        PluginPackage alice = _kit.Plugin(
            Alice,
            """
            @H
            GFILLRECTANGLE 7, 0, 0, 1, 1
            MAP_SET "cache", "k", "from alice"
            MAP_FROMXML "other", "<map><p><k>k</k><v>filled</v></p></map>"
            XML_SET 0, "/a", "changed"
            DT_ROW_ADD "t"
            PRINTFORML {GWIDTH(7)} {GCREATED(7)} {MAP_EXIST("cache")} {XML_EXIST(0)} {DT_EXIST("t")} {DT_ROW_LENGTH("t")}
            """,
            ["GO()=H"]);
        using HyperaGameHost host = Game(
            """
            @MAIN
            GCREATE 7, 3, 3
            GSETBRUSH 7, 0xFF112233
            MAP_CREATE "cache"
            MAP_CREATE "other"
            XML_DOCUMENT 0, "<a>as made</a>"
            DT_CREATE "t"
            GO
            PRINTFORML {GGETCOLOR(7, 0, 0) == 0xFF112233} %MAP_GET("cache", "k")% %MAP_GET("other", "k")% %XML_TOSTR(0)% {DT_ROW_LENGTH("t")}
            """,
            "#HPR_INSTR GO()\n",
            [alice]);

        Assert.Equal("3 0 0 0 0 1\n1 from alice filled <a>changed</a> 1\n", Run(host));
    }

    private const string Keeping = """
        @H(OP)
        #DIM OP
        IF OP == 0
            GCREATE 1, 5, 5
            GCLEAR 1, 0xFF0000AA
            SPRITECREATE "icon", 1
            MAP_CREATE "cache"
            MAP_SET "cache", "who", "alice"
            XML_DOCUMENT 0, "<a>alice</a>"
            DT_CREATE "t"
            DT_COLUMN_ADD "t", "word", "string"
            DT_ROW_ADD "t", "word", "kept"
            HTML_PRINT "<img src='icon' srcb='icon'>"
            SETBGIMAGE icon, 3
            CBGSETSPRITE "icon", 1, 2, 3
            CBGSETG 1, 4, 5, 6
            CBGSETBMAPG 1
            CBGSETBUTTONSPRITE 9, "icon", "icon", 0, 0, 7
            PRINT_IMG "icon"
        ELSE
            PRINTFORML {GWIDTH(1)} {GGETCOLOR(1, 0, 0) == 0xFF0000AA} {SPRITEWIDTH("icon")} %MAP_GET("cache", "who")% %XML_TOSTR(0)% {DT_EXIST("t")} %DT_CELL_GETS("t", 0, "word")%
        ENDIF
        """;

    private const string KeepingGame = """
        @MAIN
        GCREATE 1, 3, 3
        SPRITECREATE "icon", 1
        MAP_CREATE "cache"
        MAP_SET "cache", "who", "game"
        XML_DOCUMENT 0, "<a>game</a>"
        DT_CREATE "t"
        ACT_A 0
        HTML_PRINT HTML_GETPRINTEDSTR(0)
        INPUT
        ACT_A 1
        PRINTFORML {GWIDTH(1)} {SPRITEWIDTH("icon")} %MAP_GET("cache", "who")% %XML_TOSTR(0)% {DT_EXIST("t")}
        INPUT
        @OTHER
        ACT_B 0
        """;

    private const string Seen = "5 1 5 alice <a>alice</a> 1 kept\n3 3 game <a>game</a> 1\n";

    private static void Answer(EmueraEngine engine, long value)
    {
        engine.SubmitInput(new InputResponse(engine.PendingInputRequest!.GenerationId, IntValue: value));
        engine.Step(1_000_000);
        Assert.Null(engine.FaultException);
    }

    // Every picture of the screen, with the size it has when it is looked up now.
    private static string Pictures(EmueraEngine engine)
    {
        ConsoleScene scene = engine.ConsoleBuffer.CaptureScene();
        var text = new StringBuilder();
        string Sprite(string name) => engine.Sprites.TryGetDefinition(name, out SpriteDefinition sprite) ? $"{name}:{sprite.Width}" : $"{name}:-";
        string Canvas(int id) => engine.Graphics.TryGetSurface(id, out GraphicsSurface surface) ? $"g:{surface.Width}" : "g:-";
        foreach (ConsoleRenderPart part in engine.ConsoleBuffer.PhysicalLines.SelectMany(l => l.Parts).Where(p => p.Kind == ConsolePartKind.Image))
        {
            text.Append(Sprite(part.ImageSrc!)).Append(' ');
        }

        foreach (BackgroundImageLayer background in scene.BackgroundImages)
        {
            text.Append("bg ").Append(Sprite(background.SpriteName)).Append(' ');
        }

        foreach (CbgLayer layer in scene.CbgLayers.OrderBy(l => l.Depth))
        {
            text.Append("cbg ").Append(layer.SpriteName is { } name ? Sprite(name) : Canvas(layer.GraphicsId!.Value)).Append(' ');
        }

        if (scene.CbgButtonMapGraphicsId is { } map)
        {
            text.Append("map ").Append(Canvas(map)).Append(' ');
        }

        foreach (DisplayOperation operation in engine.CaptureSnapshot().Operations.Where(o => o.Kind == DisplayOperationKind.DrawSprite && o.ResourceKey is not null))
        {
            text.Append("op ").Append(Sprite(operation.ResourceKey!)).Append(' ');
        }

        return text.ToString();
    }

    [Fact]
    public void SaveStatesAndUndo_KeepEveryOwnersObjects_AndALoadWithoutThePluginHasOnlyTheGames()
    {
        PluginPackage alice = _kit.Plugin(Alice, Keeping, ["ACT_A(INT op)=H"]);
        PluginPackage bob = _kit.Plugin(Bob, "@H(OP)\n#DIM OP\nGCREATE 1, 9, 9\n", ["ACT_B(INT op)=H"]);
        const string Header = Instructions;
        using HyperaGameHost first = Game(KeepingGame, Header, [alice]);
        EmueraEngine engine = first.Engine;
        engine.MaxUndoSteps = 8;
        Start(first);
        string pictures = Pictures(engine);
        Assert.Contains($"{Alice}!icon:5", pictures);
        Assert.Contains("cbg g:5", pictures);
        // The plugin's HTML_PRINT line, its inline PRINT_IMG line, and the game's second print of HTML_GETPRINTEDSTR(0).
        ConsoleRenderPart[] images = [.. engine.ConsoleBuffer.PhysicalLines.SelectMany(l => l.Parts).Where(p => p.Kind == ConsolePartKind.Image)];
        Assert.Equal(
            [($"{Alice}!icon", $"{Alice}!icon"), ($"{Alice}!icon", null), ($"{Alice}!icon", $"{Alice}!icon")],
            images.Select(p => (p.ImageSrc!, p.ImageSrcHover)));
        Assert.DoesNotContain(":-", pictures);
        // PRINT_IMG now persists inline in ConsoleBuffer across save states, while its legacy DisplayOperation remains transient.
        Assert.Contains($"op {Alice}!icon:5", pictures);
        static string Kept(string all) => all.Split("op ")[0];
        byte[] saved = engine.ExportSaveState();

        Answer(engine, 0);
        Assert.EndsWith(Seen, Output(engine));
        Assert.True(engine.TryUndo());
        Assert.Equal(pictures, Pictures(engine));
        Answer(engine, 0);
        Assert.EndsWith(Seen, Output(engine));

        // Into a new session, one that has handed out a canvas before, and one with another plugin in front.
        foreach ((PluginPackage[] plugins, bool used) in new[] { (new[] { alice }, false), (new[] { bob, alice }, true) })
        {
            using HyperaGameHost host = Game(KeepingGame, Header, plugins);
            if (used)
            {
                Start(host, "OTHER");
            }

            SaveStateRestoreResult result = host.Engine.ImportSaveState(saved);
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(Kept(pictures), Kept(Pictures(host.Engine)));
            Answer(host.Engine, 0);
            Assert.EndsWith(Seen, Output(host.Engine));
        }

        using HyperaGameHost linked = Game(KeepingGame, Header, [alice]);
        Assert.True(linked.Engine.ImportSaveState(saved).Succeeded);
        using HyperaGameHost gone = Game(KeepingGame, Header, []);
        SaveStateRestoreResult loaded = gone.Engine.ImportSaveState(saved);
        Assert.True(loaded.Succeeded, loaded.ErrorMessage);
        EmueraEngine alone = gone.Engine;
        Assert.Equal((1, 1), (alone.Graphics.Count, alone.Sprites.Count));
        Assert.Equal(["cache"], alone.FastVariables!.Maps.MapNames);
        Assert.Equal(["0"], alone.FastVariables.Xmls.DocumentKeys);
        Assert.Equal(["t"], alone.FastVariables.DataTables.TableNames);
        Assert.DoesNotContain("g:5", Pictures(alone));
        Assert.DoesNotContain("g:3", Pictures(alone));

        // Saved again without the plugin, the state holds nothing of it.
        Assert.True(linked.Engine.ImportSaveState(alone.ExportSaveState()).Succeeded);
        Assert.Equal((1, 1), (linked.Engine.Graphics.Count, linked.Engine.Sprites.Count));
    }

    [Fact]
    public void AReplay_OfASessionWithPluginObjects_PlaysWithoutDivergence()
    {
        PluginPackage alice = _kit.Plugin(Alice, Keeping, ["ACT_A(INT op)=H"]);
        string script = "@SYSTEM_TITLE" + KeepingGame[KeepingGame.IndexOf('\n')..] + "\n";
        byte[] tape;
        string shown;
        string pictures;
        using (HyperaGameHost host = Game(script, Instructions, [alice]))
        {
            using var recorder = new ReplayRecorder(host.Engine);
            host.Engine.StartSystemFlow();
            host.Engine.Step(1_000_000);
            Answer(host.Engine, 0);
            shown = Output(host.Engine);
            pictures = Pictures(host.Engine);
            tape = ReplayCodec.Serialize(recorder.BuildTape());
        }

        ReplayTape read = ReplayCodec.Deserialize(tape);
        using HyperaGameHost again = Game(script, Instructions, [alice], seed: read.Header.InitialRandomSeed);
        using var player = new ReplayPlayer(again.Engine, read);
        ReplayStepResult started = player.Initialize();
        Assert.True(started.Succeeded, started.Divergence?.Message);
        ReplayStepResult stepped = player.StepNextInput();
        Assert.True(stepped.Succeeded, stepped.Divergence?.Message);
        Assert.Equal(shown, Output(again.Engine));
        Assert.Equal(pictures, Pictures(again.Engine));
    }

    [Fact]
    public void APluginsFullName_ShowsItsPictureForEverybody_ButIsNoObjectOfTheGame()
    {
        PluginPackage alice = _kit.Plugin(
            Alice,
            """
            @H(OP)
            #DIM OP
            IF OP == 0
                GCREATE 1, 8, 2
                SPRITECREATE "icon", 1
                DT_CREATE "t"
                SETBGIMAGE icon, 1
                PRINTFORML {HTML_STRINGLEN("<img src='icon' height='100'>")} %HTML_SUBSTRING("<img src='icon'>", 100)%
                PRINTFORML {STRFIND(DT_TOXML("t"), "alice") < 0}
            ELSE
                PRINTFORML {SPRITEWIDTH("icon")} {SPRITECREATED("alice.one!icon")}
                REMOVEBGIMAGE icon
            ENDIF
            """,
            ["ACT_A(INT op)=H"]);
        using HyperaGameHost host = Game(
            """
            @MAIN
            GCREATE 1, 2, 2
            SPRITECREATE "icon", 1
            SETBGIMAGE icon, 2
            ACT_A 0
            PRINTFORML {HTML_STRINGLEN("<img src='icon' height='100'>")}
            PRINTFORML {HTML_STRINGLEN("<img src='alice.one!icon' height='100'>")}
            PRINTFORML {SPRITECREATED("alice.one!icon")} {SPRITEWIDTH("alice.one!icon")} {SPRITECREATE("alice.one!icon", 1)} {SPRITEWIDTH("alice.one!icon")}
            SPRITEDISPOSE "alice.one!icon"
            ACT_A 1
            """,
            Instructions,
            [alice]);
        string[] said = Run(host).Split('\n');

        string wide = said[0].Split(' ')[0];
        Assert.Equal(wide + " <img src='icon'>", said[0]);
        Assert.Equal("1", said[1]);
        Assert.NotEqual(wide, said[2]);
        Assert.Equal(wide, said[3]);
        Assert.Equal("0 0 1 2", said[4]);
        Assert.Equal("8 1", said[5]);
        Assert.Equal(["icon"], host.Engine.ConsoleBuffer.CaptureScene().BackgroundImages.Select(b => b.SpriteName));
    }

    [Fact]
    public void NumberedPictures_OfAPlugin_AreItsOwn_InFilesAndInASaveState()
    {
        PluginPackage alice = _kit.Plugin(
            Alice,
            """
            @H(OP)
            #DIM OP
            IF OP == 0
                GCREATE 1, 5, 5
                PRINTFORML {GLOAD(2, 1)} {GSAVE(1, 1)}
            ELSE
                PRINTFORML {GLOAD(2, 1)} {GWIDTH(2)}
            ENDIF
            """,
            ["ACT_A(INT op)=H"]);
        const string Script = """
            @MAIN
            GCREATE 1, 3, 3
            PRINTFORML {GSAVE(1, 1)}
            ACT_A 0
            INPUT
            PRINTFORML {GLOAD(2, 1)} {GWIDTH(2)}
            ACT_A 1
            """;
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost first = Game(Script, Instructions, [alice]);
        first.Engine.ConfigureWritableStorage(storage);
        Start(first);
        Assert.EndsWith("1\n0 1\n", Output(first.Engine));
        Assert.True(storage.FileExists("img0001.png") && storage.FileExists("alice.one-img0001.png"));
        byte[] saved = first.Engine.ExportSaveState();

        // Without the files, what the state remembers is all there is.
        using HyperaGameHost second = Game(Script, Instructions, [alice]);
        Assert.True(second.Engine.ImportSaveState(saved).Succeeded);
        Answer(second.Engine, 0);
        Assert.EndsWith("1 3\n1 5\n", Output(second.Engine));

        using HyperaGameHost without = Game(Script, Instructions, []);
        Assert.True(without.Engine.ImportSaveState(saved).Succeeded);
        Assert.Single(without.Engine.CaptureSaveState().RequirePayload().Graphics.MemorySavedImages);
    }

    // What a guide can tell a plugin author to ask about something that the game hands over.
    [Fact]
    public void SizeQuestions_SeeTheGamesObject_AndAnswerClearlyWhenThereIsNone()
    {
        const string Ask = "PRINTFORML {GWIDTH(1)} {SPRITEWIDTH(\"s\")} {MAP_SIZE(\"m\")} {DT_ROW_LENGTH(\"t\")} [%XML_TOSTR(\"x\")%] [%XML_TOSTR(0)%]\n";
        PluginPackage alice = _kit.Plugin(Alice, "@H\n" + Ask, ["GO()=H"]);
        using HyperaGameHost host = Game(
            "@MAIN\nGO\nGCREATE 1, 4, 4\nSPRITECREATE \"s\", 1\nMAP_CREATE \"m\"\nDT_CREATE \"t\"\nXML_DOCUMENT \"x\", \"<a/>\"\nXML_DOCUMENT 0, \"<b/>\"\nGO\n",
            "#HPR_INSTR GO()\n",
            [alice]);

        Assert.Equal("0 0 -1 -1 [] []\n4 4 0 0 [<a />] [<b />]\n", Run(host));
    }

    [Fact]
    public void APluginsCanvas_ReachesTheHostWithAnIdWithoutASign()
    {
        PluginPackage alice = _kit.Plugin(Alice, "@H\nGCREATE 1, 4, 4\nCBGSETG 1, 0, 0, 1\n", ["GO()=H"]);
        using HyperaGameHost host = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [alice]);
        Run(host);

        Assert.True(Assert.Single(host.Engine.ConsoleBuffer.CaptureScene().CbgLayers).GraphicsId > 0);
    }

    [Fact]
    public void TheGame_CannotCreateTheCanvasThatStandsForNone()
    {
        PluginPackage alice = _kit.Plugin(Alice, "@H\nPRINTFORML {GCREATED(5)} {GWIDTH(5)}\n", ["GO()=H"]);
        using HyperaGameHost host = Game("@MAIN\nPRINTFORML {GCREATE(2147483647, 2, 2)}\nGO\n", "#HPR_INSTR GO()\n", [alice]);

        Assert.Equal("0\n0 0\n", Run(host));
    }

    [Fact]
    public void AStateWithoutPluginObjects_HasNoOwnerSection()
    {
        PluginPackage alice = _kit.Plugin(Alice, "@H\nPRINTL a\n", ["GO()=H"]);
        using HyperaGameHost host = Game("@MAIN\nGCREATE 1, 2, 2\nGO\nINPUT\n", "#HPR_INSTR GO()\n", [alice]);
        Start(host);

        Assert.Empty(host.Engine.CaptureSaveState().RequirePayload().ObjectOwners);
    }

    [Fact]
    public void NumberedTextFiles_OfAPlugin_StartWithItsId_AndPathsStayShared()
    {
        PluginPackage alice = _kit.Plugin(
            Alice,
            "@H\nSAVETEXT \"theirs\", 1\nSAVETEXT \"shared\", \"note.txt\"\nPRINTFORML %LOADTEXT(1)%\n",
            ["GO()=H"]);
        var storage = new InMemoryWritableStorage();
        using HyperaGameHost host = Game(
            "@MAIN\nSAVETEXT \"ours\", 1\nGO\nPRINTFORML %LOADTEXT(1)% %LOADTEXT(\"note.txt\")%\n", "#HPR_INSTR GO()\n", [alice]);
        host.Engine.ConfigureWritableStorage(storage);

        Assert.Equal("theirs\nours shared\n", Run(host));
        Assert.True(storage.FileExists("alice.one-txt01.txt") || storage.FileExists("sav/alice.one-txt01.txt"));
    }

    [Fact]
    public void APluginsDataTable_RoundTripsWithTwoArgumentDtFromXml()
    {
        PluginPackage alice = _kit.Plugin(
            Alice,
            """
            @H
            #DIMS XML_DATA
            DT_CREATE "t"
            DT_COLUMN_ADD "t", "label", "string"
            DT_ROW_ADD "t", "label", "saved"
            XML_DATA '= DT_TOXML("t")
            DT_CLEAR "t"
            DT_ROW_ADD "t", "label", "temp"
            PRINTFORML {DT_FROMXML("t", XML_DATA)} {DT_ROW_LENGTH("t")} %DT_CELL_GETS("t", 0, "label")%
            PRINTFORML {DT_FROMXML("t", "<broken")} {DT_ROW_LENGTH("t")} %DT_CELL_GETS("t", 0, "label")%
            """,
            ["GO()=H"]);
        using HyperaGameHost host = Game("@MAIN\nGO\n", "#HPR_INSTR GO()\n", [alice]);

        Assert.Equal("1 1 saved\n0 1 saved\n", Run(host));
    }
}
