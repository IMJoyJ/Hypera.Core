using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.DataAndSave;

public sealed class ConfigVarExtAndErdTests
{
    static ConfigVarExtAndErdTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    // -------------------------------------------------------------------------
    // 1. ReduceArgumentOnLoad & SkiaRealNumericProfile config, serialization, CLI
    // -------------------------------------------------------------------------

    [Fact]
    public void CompilerOptions_And_ConfigLoader_DefaultToUpstreamReduceArgNoAndStandardNumericProfile()
    {
        Assert.Equal(ReduceArgumentOnLoadFlag.NO, CompilerOptions.Default.ReduceArgumentOnLoad);
        Assert.False(CompilerOptions.Default.SkiaRealNumericProfile);

        ConfigLoadResult empty = ConfigLoader.Default.LoadFromText(null, null, null);
        Assert.Equal(ReduceArgumentOnLoadFlag.NO, empty.CompilerOptions.ReduceArgumentOnLoad);
        Assert.False(empty.CompilerOptions.SkiaRealNumericProfile);
    }

    [Theory]
    [InlineData("ロード時に引数を解析する:YES", ReduceArgumentOnLoadFlag.YES)]
    [InlineData("ロード時に引数を解析する:ONCE", ReduceArgumentOnLoadFlag.ONCE)]
    [InlineData("ロード時に引数を解析する:NO", ReduceArgumentOnLoadFlag.NO)]
    [InlineData("加载时解析参数:yes", ReduceArgumentOnLoadFlag.YES)]
    [InlineData("Reduce argument on load:once", ReduceArgumentOnLoadFlag.ONCE)]
    public void ConfigLoader_ReduceArgumentOnLoad_ParsesAllMultilingualKeysAndValues(
        string configLine,
        ReduceArgumentOnLoadFlag expected)
    {
        ConfigLoadResult loaded = ConfigLoader.Default.LoadFromText(null, configLine, null);
        Assert.Equal(expected, loaded.CompilerOptions.ReduceArgumentOnLoad);
    }

    [Fact]
    public void ConfigLoader_ReduceArgumentOnLoad_RespectsCascadeLocksAndRejectsInvalidValues()
    {
        ConfigLoadResult locked = ConfigLoader.Default.LoadFromText(
            defaultConfigText: "ロード時に引数を解析する:YES\n",
            userConfigText: "ロード時に引数を解析する:NO\n",
            fixedConfigText: "ロード時に引数を解析する:ONCE\n");

        Assert.Equal(ReduceArgumentOnLoadFlag.ONCE, locked.CompilerOptions.ReduceArgumentOnLoad);
        Assert.Contains(ConfigCode.ReduceArgumentOnLoad, locked.FixedKeys);

        ConfigLoadResult afterOverride = ConfigLoader.Default.ApplyUserOverride(
            locked,
            "ロード時に引数を解析する:YES\n");
        Assert.Equal(ReduceArgumentOnLoadFlag.ONCE, afterOverride.CompilerOptions.ReduceArgumentOnLoad);

        ConfigLoadResult invalidIgnored = ConfigLoader.Default.LoadFromText(
            "ロード時に引数を解析する:YES",
            "ロード時に引数を解析する:99\nロード時に引数を解析する:BOGUS\n",
            null);
        Assert.Equal(ReduceArgumentOnLoadFlag.YES, invalidIgnored.CompilerOptions.ReduceArgumentOnLoad);
    }

    [Theory]
    [InlineData(SifBlankLineBehavior.EmueraStandard, ReduceArgumentOnLoadFlag.NO, false)]
    [InlineData(SifBlankLineBehavior.EmueraStandard, ReduceArgumentOnLoadFlag.ONCE, false)]
    [InlineData(SifBlankLineBehavior.EmueraStandard, ReduceArgumentOnLoadFlag.YES, false)]
    [InlineData(SifBlankLineBehavior.EramakerBlankLineConsumesCondition, ReduceArgumentOnLoadFlag.NO, true)]
    [InlineData(SifBlankLineBehavior.EramakerBlankLineConsumesCondition, ReduceArgumentOnLoadFlag.ONCE, true)]
    [InlineData(SifBlankLineBehavior.EramakerBlankLineConsumesCondition, ReduceArgumentOnLoadFlag.YES, true)]
    public void BytecodeSerializer_RoundTripsReduceArgOnLoadAndSkiaRealNumericProfile_WithoutBreakingWireCompat(
        SifBlankLineBehavior sif,
        ReduceArgumentOnLoadFlag reduceArg,
        bool skiaReal)
    {
        var original = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
            CompilerOptions = new CompilerOptions
            {
                SifBlankLineBehavior = sif,
                ReduceArgumentOnLoad = reduceArg,
                SkiaRealNumericProfile = skiaReal,
                FunctionNotFoundWarning = DisplayWarningFlag.ONCE,
                IncludeDotDirectories = true,
            },
            ReplaceConfig = ReplaceConfiguration.Default,
            Instructions = ImmutableArray<Instruction>.Empty,
            IntConstants = ImmutableArray<long>.Empty,
            StringConstants = ImmutableArray<string>.Empty,
            Functions = ImmutableArray<FunctionDescriptor>.Empty,
            EventGroups = ImmutableArray<EventFunctionGroup>.Empty,
            StaticVariables = ImmutableArray<VariableSlotDescriptor>.Empty,
            SourceMap = SourceMap.Empty,
        };

        byte[] serialized = BytecodeSerializer.Serialize(original);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(serialized);

        Assert.Equal(original.CompilerOptions, loaded.CompilerOptions);

        // Verify wire layout: the mode byte sits immediately after the 28-byte header + empty extension area + 6x ULEB128 DefaultFunctionStaticSizes + 4-byte flags.
        int optsOffset = BytecodeModuleHeader.SizeInBytes + sizeof(uint);
        for (int i = 0; i < 6; i++)
        {
            while ((serialized[optsOffset++] & 0x80) != 0)
            {
            }
        }

        int modeByteOffset = optsOffset + sizeof(uint);
        if (sif == SifBlankLineBehavior.EmueraStandard && reduceArg == ReduceArgumentOnLoadFlag.NO && !skiaReal)
        {
            Assert.Equal((byte)0x00, serialized[modeByteOffset]);
        }

        // Simulate a legacy .heb written before ReduceArgumentOnLoad / SkiaRealNumericProfile existed (bits 2..7 == 0).
        byte[] legacyPayload = (byte[])serialized.Clone();
        legacyPayload[modeByteOffset] = (byte)SifBlankLineBehavior.EramakerBlankLineConsumesCondition;
        BytecodeModule legacyLoaded = BytecodeSerializer.Deserialize(legacyPayload);
        Assert.Equal(SifBlankLineBehavior.EramakerBlankLineConsumesCondition, legacyLoaded.CompilerOptions.SifBlankLineBehavior);
        Assert.Equal(ReduceArgumentOnLoadFlag.NO, legacyLoaded.CompilerOptions.ReduceArgumentOnLoad);
        Assert.False(legacyLoaded.CompilerOptions.SkiaRealNumericProfile);
    }

    // -------------------------------------------------------------------------
    // 2. VarExt*.csv (all 9 EM+EE keywords, non-eager startup, RESETDATA/RESETGLOBAL, save/load isolation)
    // -------------------------------------------------------------------------

    [Fact]
    public void CsvGameDataLoader_ParseVarExtInto_SupportsAll9EmEeKeywordsAndLegacyFallback()
    {
        string csv = """
            ; Standard EM+EE VarExt*.csv format (all 9 row headers)
            SAVE_MAPS, SaveMapA, SaveMapB,
            ; Full-line comment before GLOBAL_MAPS
            GLOBAL_MAPS, GlobalMapA
            STATIC_MAPS, StaticMapA, StaticMapB
            SAVE_XMLS, 10, SaveXmlA
            GLOBAL_XMLS, GlobalXmlA
            STATIC_XMLS, StaticXmlA
            SAVE_DTS, SaveDtA, SaveDtB
            GLOBAL_DTS, GlobalDtA
            STATIC_DTS, StaticDtA
            ; Lowercase keyword tolerance
            save_dts, SaveDtLower
            ; Legacy fallback format
            LEGACY_MAP,MAP,SAVEDATA
            LEGACY_XML,XML,GLOBAL,<root/>
            LEGACY_DT,DATATABLE,STATIC
            """;

        var defs = new List<VarExtDefinition>();
        CsvGameDataLoader.ParseVarExtInto(csv, defs);

        Assert.Contains(defs, d => d is { Name: "SaveMapA", Kind: VarExtKind.Map, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "SaveMapB", Kind: VarExtKind.Map, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "GlobalMapA", Kind: VarExtKind.Map, IsSavedata: false, IsGlobal: true, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "StaticMapA", Kind: VarExtKind.Map, IsSavedata: false, IsGlobal: false, IsStatic: true });
        Assert.Contains(defs, d => d is { Name: "StaticMapB", Kind: VarExtKind.Map, IsSavedata: false, IsGlobal: false, IsStatic: true });

        Assert.Contains(defs, d => d is { Name: "10", Kind: VarExtKind.Xml, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "SaveXmlA", Kind: VarExtKind.Xml, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "GlobalXmlA", Kind: VarExtKind.Xml, IsSavedata: false, IsGlobal: true, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "StaticXmlA", Kind: VarExtKind.Xml, IsSavedata: false, IsGlobal: false, IsStatic: true });

        Assert.Contains(defs, d => d is { Name: "SaveDtA", Kind: VarExtKind.DataTable, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "SaveDtB", Kind: VarExtKind.DataTable, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "SaveDtLower", Kind: VarExtKind.DataTable, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "GlobalDtA", Kind: VarExtKind.DataTable, IsSavedata: false, IsGlobal: true, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "StaticDtA", Kind: VarExtKind.DataTable, IsSavedata: false, IsGlobal: false, IsStatic: true });

        // Legacy rows still parsed cleanly
        Assert.Contains(defs, d => d is { Name: "LEGACY_MAP", Kind: VarExtKind.Map, IsSavedata: true, IsGlobal: false, IsStatic: false });
        Assert.Contains(defs, d => d is { Name: "LEGACY_XML", Kind: VarExtKind.Xml, IsSavedata: false, IsGlobal: true, IsStatic: false, InitialValue: "<root/>" });
        Assert.Contains(defs, d => d is { Name: "LEGACY_DT", Kind: VarExtKind.DataTable, IsSavedata: false, IsGlobal: false, IsStatic: true });
        Assert.Equal(17, defs.Count);
    }

    [Fact]
    public void VarExt_NonEagerStartup_ResetData_ResetGlobal_And_SaveLoadIsolation()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/GameBase.csv", Utf8("タイトル,VarExtIsolation\nコード,777\nバージョン,100\n")),
                ("csv/VarExt.csv", Utf8("""
                    SAVE_MAPS, S_MAP, S_MAP_EMPTY
                    GLOBAL_MAPS, G_MAP
                    STATIC_MAPS, ST_MAP
                    SAVE_XMLS, S_XML, S_XML_EMPTY
                    GLOBAL_XMLS, G_XML
                    STATIC_XMLS, ST_XML
                    SAVE_DTS, S_DT, S_DT_EMPTY
                    GLOBAL_DTS, G_DT
                    STATIC_DTS, ST_DT
                    """)),
                ("erb/Main.erb", Utf8("""
                    @DO_SAVE
                    SAVEDATA 1, "VarExtTest"
                    SAVEGLOBAL
                    RETURN

                    @DO_RESETDATA
                    RESETDATA
                    RETURN

                    @DO_RESETGLOBAL
                    RESETGLOBAL
                    RETURN

                    @DO_LOADGLOBAL
                    LOADGLOBAL
                    RETURN

                    @EVENTLOAD
                    RETURN
                    """)),
            ],
            hepStream);

        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "varext.hep");
        var compileOpts = CompilerOptions.Default with { IgnoreUncalledFunction = false };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compileOpts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        BytecodeModule module = new ErbProjectCompiler(compileOpts, ext).CompileProject(vfs, throwOnError: true).Module;

        var storage = new InMemoryWritableStorage();
        var rtOpts = RuntimeOptions.Default with { SystemSaveInBinary = true, ZipSaveData = false };
        using var engine = new EmueraEngine(module, vfs, options: rtOpts);
        engine.ConfigureWritableStorage(storage);
        engine.ApplyGameData(gameData);
        VariableStore vars = engine.FastVariables!;

        void RunFunc(string name)
        {
            engine.PushEntryFrame(module.Functions.First(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(EngineStepStatus.Completed, engine.Step());
        }

        // 1. Startup MUST NOT eagerly instantiate any VarExt containers!
        Assert.Equal(0L, vars.Maps.Exists("S_MAP"));
        Assert.Equal(0L, vars.Maps.Exists("G_MAP"));
        Assert.Equal(0L, vars.Maps.Exists("ST_MAP"));
        Assert.Equal(0L, vars.Xmls.Exists("S_XML"));
        Assert.Equal(0L, vars.Xmls.Exists("G_XML"));
        Assert.Equal(0L, vars.Xmls.Exists("ST_XML"));
        Assert.Equal(0L, vars.DataTables.Exists("S_DT"));
        Assert.Equal(0L, vars.DataTables.Exists("G_DT"));
        Assert.Equal(0L, vars.DataTables.Exists("ST_DT"));

        // 2. Populate SAVE_*, GLOBAL_*, STATIC_*, and transient unregistered containers (leave *_EMPTY uncreated)
        PopulateMap(vars.Maps, "S_MAP", "k", "save_v");
        PopulateMap(vars.Maps, "G_MAP", "k", "global_v");
        PopulateMap(vars.Maps, "ST_MAP", "k", "static_v");
        PopulateMap(vars.Maps, "TMP_MAP", "k", "tmp_v");

        vars.Xmls.CreateDocument("S_XML", "<x>save</x>");
        vars.Xmls.CreateDocument("G_XML", "<x>global</x>");
        vars.Xmls.CreateDocument("ST_XML", "<x>static</x>");
        vars.Xmls.CreateDocument("TMP_XML", "<x>tmp</x>");

        PopulateDt(vars.DataTables, "S_DT", "save_row");
        PopulateDt(vars.DataTables, "G_DT", "global_row");
        PopulateDt(vars.DataTables, "ST_DT", "static_row");
        PopulateDt(vars.DataTables, "TMP_DT", "tmp_row");

        // 3. Save normal slot 1 & global.sav via ERB SAVEDATA / SAVEGLOBAL, then inspect exact persisted snapshots!
        RunFunc("DO_SAVE");

        string save01Path = storage.GetSaveSlotVirtualPath(1, useSaveFolder: false);
        string globalPath = storage.GetGlobalSaveVirtualPath(useSaveFolder: false);
        Assert.True(storage.FileExists(save01Path));
        Assert.True(storage.FileExists(globalPath));

        EraSaveSnapshot saveSnap = EraSaveSerializer.Load(storage.ReadAllBytes(save01Path));
        // Normal save contains ONLY existing SAVE_* keys (no *_EMPTY, no GLOBAL_*, no STATIC_*, no TMP_*)
        Assert.Equal(3, saveSnap.VarExtVariables.Count);
        Assert.True(saveSnap.VarExtVariables.ContainsKey("S_MAP"));
        Assert.True(saveSnap.VarExtVariables.ContainsKey("S_XML"));
        Assert.True(saveSnap.VarExtVariables.ContainsKey("S_DT"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("S_MAP_EMPTY"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("G_MAP"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("ST_MAP"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("TMP_MAP"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("ST_XML"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("TMP_XML"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("ST_DT"));
        Assert.False(saveSnap.VarExtVariables.ContainsKey("TMP_DT"));

        EraSaveSnapshot globalSnap = EraSaveSerializer.Load(storage.ReadAllBytes(globalPath));
        // Global save contains ONLY existing GLOBAL_* keys (no SAVE_*, no STATIC_*, no TMP_*)
        Assert.Equal(3, globalSnap.VarExtVariables.Count);
        Assert.True(globalSnap.VarExtVariables.ContainsKey("G_MAP"));
        Assert.True(globalSnap.VarExtVariables.ContainsKey("G_XML"));
        Assert.True(globalSnap.VarExtVariables.ContainsKey("G_DT"));
        Assert.False(globalSnap.VarExtVariables.ContainsKey("S_MAP"));
        Assert.False(globalSnap.VarExtVariables.ContainsKey("ST_MAP"));
        Assert.False(globalSnap.VarExtVariables.ContainsKey("TMP_MAP"));

        // 4. Verify CloneSnapshot / RestoreFrom preserves IsStatic policy
        MapStore clonedMap = vars.Maps.CloneSnapshot();
        XmlStore clonedXml = vars.Xmls.CloneSnapshot();
        DataTableStore clonedDt = vars.DataTables.CloneSnapshot();
        Assert.True(clonedMap.IsStatic("ST_MAP"));
        Assert.True(clonedXml.IsStatic("ST_XML"));
        Assert.True(clonedDt.IsStatic("ST_DT"));

        // 5. RESETDATA clears SAVE_* and transient containers, while preserving GLOBAL_* AND STATIC_*!
        RunFunc("DO_RESETDATA");
        Assert.Equal(0L, vars.Maps.Exists("S_MAP"));
        Assert.Equal(0L, vars.Maps.Exists("TMP_MAP"));
        Assert.Equal(1L, vars.Maps.Exists("G_MAP"));
        Assert.Equal("global_v", vars.Maps.Get("G_MAP", "k"));
        Assert.Equal(1L, vars.Maps.Exists("ST_MAP"));
        Assert.Equal("static_v", vars.Maps.Get("ST_MAP", "k"));

        Assert.Equal(0L, vars.Xmls.Exists("S_XML"));
        Assert.Equal(0L, vars.Xmls.Exists("TMP_XML"));
        Assert.Equal(1L, vars.Xmls.Exists("G_XML"));
        Assert.Equal(1L, vars.Xmls.Exists("ST_XML"));

        Assert.Equal(0L, vars.DataTables.Exists("S_DT"));
        Assert.Equal(0L, vars.DataTables.Exists("TMP_DT"));
        Assert.Equal(1L, vars.DataTables.Exists("G_DT"));
        Assert.Equal("global_row", vars.DataTables.GetCellStr("G_DT", 0, "VAL"));
        Assert.Equal(1L, vars.DataTables.Exists("ST_DT"));
        Assert.Equal("static_row", vars.DataTables.GetCellStr("ST_DT", 0, "VAL"));

        // 6. Verify RESETGLOBAL clears GLOBAL_* AND STATIC_* while leaving SAVE_* untouched!
        PopulateMap(vars.Maps, "S_MAP", "k", "before_resetglobal");
        RunFunc("DO_RESETGLOBAL");
        Assert.Equal(0L, vars.Maps.Exists("G_MAP"));
        Assert.Equal(0L, vars.Maps.Exists("ST_MAP"));
        Assert.Equal(0L, vars.Xmls.Exists("G_XML"));
        Assert.Equal(0L, vars.Xmls.Exists("ST_XML"));
        Assert.Equal(0L, vars.DataTables.Exists("G_DT"));
        Assert.Equal(0L, vars.DataTables.Exists("ST_DT"));
        Assert.Equal(1L, vars.Maps.Exists("S_MAP"));
        Assert.Equal("before_resetglobal", vars.Maps.Get("S_MAP", "k"));

        // 7. LOADGLOBAL restores ONLY GLOBAL_* (ignores tampered unregistered/static keys in global.sav)
        globalSnap.VarExtVariables["ST_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["k"] = "should_ignore" });
        globalSnap.VarExtVariables["UNREGISTERED_GLOBAL_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["k"] = "should_ignore" });
        storage.WriteAllBytes(globalPath, EraSaveSerializer.Save(globalSnap, EraSaveFormat.Binary));

        RunFunc("DO_LOADGLOBAL");
        Assert.Equal(1L, vars.Maps.Exists("G_MAP"));
        Assert.Equal("global_v", vars.Maps.Get("G_MAP", "k"));
        Assert.Equal(1L, vars.Xmls.Exists("G_XML"));
        Assert.Equal(1L, vars.DataTables.Exists("G_DT"));
        Assert.Equal("global_row", vars.DataTables.GetCellStr("G_DT", 0, "VAL"));
        Assert.Equal(0L, vars.Maps.Exists("ST_MAP"));
        Assert.Equal(0L, vars.Maps.Exists("UNREGISTERED_GLOBAL_MAP"));

        // 8. Tamper save01.sav with unregistered / mismatched-scope entries and verify LOADDATA ignores them
        //    while preserving live STATIC_* and GLOBAL_* containers.
        PopulateMap(vars.Maps, "ST_MAP", "k", "static_live");
        saveSnap.VarExtVariables["UNREGISTERED_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["k"] = "rogue" });
        saveSnap.VarExtVariables["ST_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["k"] = "overwritten_static" });
        saveSnap.VarExtVariables["G_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["k"] = "overwritten_global" });
        saveSnap.VarExtVariables["UNREGISTERED_XML"] = EraSaveValue.FromXml("<rogue/>");
        storage.WriteAllBytes(save01Path, EraSaveSerializer.Save(saveSnap, EraSaveFormat.Binary));

        engine.SystemFlow.ExecuteLoadData(1);
        Assert.Equal(1L, vars.Maps.Exists("S_MAP"));
        Assert.Equal("save_v", vars.Maps.Get("S_MAP", "k"));
        Assert.Equal(1L, vars.Xmls.Exists("S_XML"));
        Assert.Equal(1L, vars.DataTables.Exists("S_DT"));
        Assert.Equal("save_row", vars.DataTables.GetCellStr("S_DT", 0, "VAL"));
        Assert.Equal(0L, vars.Maps.Exists("UNREGISTERED_MAP"));
        Assert.Equal(0L, vars.Xmls.Exists("UNREGISTERED_XML"));
        Assert.Equal("static_live", vars.Maps.Get("ST_MAP", "k"));
        Assert.Equal("global_v", vars.Maps.Get("G_MAP", "k"));
    }

    // -------------------------------------------------------------------------
    // 3. Runtime DRAWLINESTR returns full repeated line (cached), GETCONFIGS returns raw unit
    // -------------------------------------------------------------------------

    [Fact]
    public void VariableStore_And_EmueraEngine_RuntimeDrawLineStr_ReturnsCachedFullRepeatedLine()
    {
        // Standalone VariableStore (RuntimeOptions.Default has WindowX=800, FontSize=18 -> 800 / 9 = 88 '-')
        var store = new VariableStore();
        string defaultLine = store.GetStr("DRAWLINESTR");
        Assert.Equal(88, defaultLine.Length);
        Assert.All(defaultLine, static ch => Assert.Equal('-', ch));
        // Cached instance returned on repeated reads
        Assert.Same(defaultLine, store.GetStr("DRAWLINESTR"));

        // Updating RuntimeOptions invalidates cache
        store.ConfigureDrawLineOptions(RuntimeOptions.Default with { WindowX = 400, FontSize = 20 });
        string resizedLine = store.GetStr("DRAWLINESTR");
        Assert.Equal(40, resizedLine.Length);

        // Updating ReplaceConfig via ApplyGameData invalidates cache
        store.ApplyGameData(CreateMinimalGameData(ReplaceConfiguration.Default with { DrawLineString = "=" }));
        string eqLine = store.GetStr("DRAWLINESTR");
        Assert.Equal(40, eqLine.Length);
        Assert.All(eqLine, static ch => Assert.Equal('=', ch));

        // Full EmueraEngine runtime execution: DRAWLINESTR matches GETLINESTR("=") (engine.BuildLineString)
        // while GETCONFIGS("DRAWLINE文字") keeps returning the raw single unit "=".
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/_Replace.csv", Utf8("DRAWLINE文字,=\n")),
                ("erb/Main.erb", Utf8("""
                    @MAIN
                    RESULTS:0 = %DRAWLINESTR%
                    FLAG:0 = STRLENS(DRAWLINESTR)
                    RESULTS:1 = %GETCONFIGS("DRAWLINE文字")%
                    RESULTS:2 = %GETLINESTR("=")%
                    RETURN
                    """)),
            ],
            hepStream);

        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "drawline.hep");
        var compileOpts = CompilerOptions.Default with { IgnoreUncalledFunction = false };
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compileOpts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);
        BytecodeModule module = new ErbProjectCompiler(compileOpts, ext).CompileProject(vfs, throwOnError: true).Module;

        using var engine = new EmueraEngine(module, vfs, options: RuntimeOptions.Default with { WindowX = 760, FontSize = 18 });
        engine.ApplyGameData(gameData);
        engine.PushEntryFrame(module.Functions.First(static f => f.Name.Equals("MAIN", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(EngineStepStatus.Completed, engine.Step());

        string expectedEngineLine = engine.FastVariables!.GetStr("RESULTS", 2);
        Assert.True(expectedEngineLine.Length > 1);
        Assert.All(expectedEngineLine, static ch => Assert.Equal('=', ch));
        Assert.Equal(expectedEngineLine, engine.FastVariables.GetStr("RESULTS", 0));
        Assert.Equal(expectedEngineLine.Length, engine.FastVariables.GetInt("FLAG", 0));
        Assert.Equal("=", engine.FastVariables.GetStr("RESULTS", 1));
    }

    // -------------------------------------------------------------------------
    // 4. ERD / CSV stem binding is ALWAYS case-insensitive even when IgnoreCase == false
    // -------------------------------------------------------------------------

    [Fact]
    public void ErdAndCustomCsvStemBinding_AlwaysCaseInsensitive_EvenWhenIgnoreCaseIsFalse()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/_default.config", Utf8("大文字小文字の違いを無視する:NO\n")),
                ("csv/Hoge.csv", Utf8("0,ALPHA\n3,BETA\n")),
                ("csv/hoge.als", Utf8("3,BETA_ALIAS\n")),
                ("csv/Hoges.csv", Utf8("1,LABEL_ONE\n")),
                ("erb/Choge.ERD", Utf8("2,CHARA_SLOT_TWO\n")),
                ("erb/Header.ERH", Utf8("""
                    #DIM HOGE, 10
                    #DIMS HOGES, 10
                    #DIM CHARADATA CHOGE, 10
                    """)),
                ("erb/Main.ERB", Utf8("""
                    @MAIN
                    ADDVOIDCHARA
                    HOGE:ALPHA = 11
                    HOGE:BETA_ALIAS = 22
                    HOGES:LABEL_ONE '= "OK"
                    CHOGE:0:CHARA_SLOT_TWO = 33
                    FLAG:0 = HOGE:0
                    FLAG:1 = HOGE:3
                    FLAG:2 = CHOGE:0:2
                    RESULTS:0 '= HOGES:1
                    RETURN
                    """)),
            ],
            hepStream);

        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "erd_case.hep");

        ConfigLoadResult cfg = ConfigLoader.Default.Load(vfs);
        Assert.False(cfg.CompilerOptions.IgnoreCase);
        Assert.True(cfg.CompilerOptions.UseERD);
        CompilerOptions compileOpts = cfg.CompilerOptions with { IgnoreUncalledFunction = false };

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, compileOpts);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: compileOpts.IgnoreCase);

        CompilationResult compiled = new ErbProjectCompiler(compileOpts, ext, cfg, gameData)
            .CompileProject(vfs, throwOnError: true);

        // Verify zero runtime name-index lookups were emitted (all subscripts folded to integer constants;
        // none of the ERD/CSV keyword names enter the compiled string constant pool!)
        Assert.DoesNotContain(compiled.Module.Instructions, static insn =>
            insn.Op is OpCode.DynamicGetVarInt or OpCode.DynamicGetVarStr or OpCode.DynamicSetVarInt or OpCode.DynamicSetVarStr);
        Assert.DoesNotContain("ALPHA", compiled.Module.StringConstants);
        Assert.DoesNotContain("BETA_ALIAS", compiled.Module.StringConstants);
        Assert.DoesNotContain("LABEL_ONE", compiled.Module.StringConstants);
        Assert.DoesNotContain("CHARA_SLOT_TWO", compiled.Module.StringConstants);

        using var engine = new EmueraEngine(compiled.Module, vfs, options: cfg.RuntimeOptions);
        engine.ApplyGameData(gameData);
        engine.PushEntryFrame(compiled.Module.Functions.First(static f => f.Name == "MAIN"));
        Assert.Equal(EngineStepStatus.Completed, engine.Step());

        Assert.Equal(11L, engine.FastVariables!.GetInt("FLAG", 0));
        Assert.Equal(22L, engine.FastVariables.GetInt("FLAG", 1));
        Assert.Equal(33L, engine.FastVariables.GetInt("FLAG", 2));
        Assert.Equal("OK", engine.FastVariables.GetStr("RESULTS", 0));

        // Keyword lookup itself still honors IgnoreCase=false (lowercase "alpha" does not match "ALPHA").
        Assert.NotNull(ext.KeywordResolver);
        Assert.True(ext.KeywordResolver!("HOGE", 0, "ALPHA", out long alphaIdx));
        Assert.Equal(0L, alphaIdx);
        Assert.False(ext.KeywordResolver!("HOGE", 0, "alpha", out _));
    }

    [Fact]
    public void UseErdFalse_SkipsLoadingErdAndCustomCsvNameTables()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/_default.config", Utf8("ERD機能を利用する:NO\n")),
                ("csv/Hoge.csv", Utf8("0,ALPHA\n")),
                ("erb/Choge.ERD", Utf8("2,CHARA_SLOT_TWO\n")),
            ],
            hepStream);

        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "no_erd.hep");

        ConfigLoadResult cfg = ConfigLoader.Default.Load(vfs);
        Assert.False(cfg.CompilerOptions.UseERD);

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, cfg.CompilerOptions);
        Assert.Empty(gameData.ErdDefinitions);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void PopulateMap(MapStore store, string name, string k, string v)
    {
        Assert.Equal(1L, store.Create(name));
        Assert.Equal(1L, store.Set(name, k, v));
    }

    private static void PopulateDt(DataTableStore store, string name, string val)
    {
        Assert.Equal(1L, store.Create(name));
        Assert.Equal(1L, store.AddColumn(name, "VAL", typeof(string)));
        Assert.True(store.AddRow(name, [("VAL", val)]) > 0);
    }

    private static GameData CreateMinimalGameData(ReplaceConfiguration replaceConfig) =>
        new()
        {
            GameBase = GameBaseData.Default,
            ReplaceConfig = replaceConfig,
            RenameDictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            VariableSizes = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase),
            NameTables = new Dictionary<string, CsvNameTable>(StringComparer.OrdinalIgnoreCase),
            ItemPrices = [],
            Characters = new Dictionary<int, CharacterTemplate>(),
            SpCharacters = new Dictionary<int, CharacterTemplate>(),
            ErdDefinitions = [],
            VarExtDefinitions = [],
            Resources = ResourceCatalog.Empty,
        };

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}
