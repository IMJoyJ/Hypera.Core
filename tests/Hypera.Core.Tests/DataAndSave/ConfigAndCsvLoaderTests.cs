using System.Text;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.DataAndSave;

public sealed class ConfigAndCsvLoaderTests
{
    [Fact]
    public void ConfigLoader_ThreeTierCascade_RespectsFixedLocksAndMultilingualKeys()
    {
        string defaultConfig = """
            ; Tier 1: Japanese canonical keys
            ウィンドウ幅:900
            ウィンドウ高さ:640
            フォントサイズ:20
            セーブデータをバイナリ形式で保存する:YES
            ERD機能を利用する:YES
            内部で使用する東アジア言語:JAPANESE
            """;

        string userConfig = """
            ; Tier 2: Chinese aliases & English labels overriding defaults
            窗口宽度:1280
            Window height:720
            字体大小:22
            使用SP角色:YES
            Compress save data:YES
            内部使用东亚语言:CHINESE_HANS
            文字色:255,128,64
            """;

        string fixedConfig = """
            ; Tier 3: Fixed overrides that lock WindowX and CompatiCALLNAME
            ウィンドウ幅:1024
            CALLNAME空字符串时代入NAME:YES
            """;

        string settingJson = """
            {
              "UseScopedVariableInstruction": true,
              "UseNewRandom": true,
              "UseButtonFocusBackgroundColor": true,
              "ValidExtension": ["txt", "csv", "json"]
            }
            """;

        ConfigLoadResult result = ConfigLoader.Default.LoadFromText(
            defaultConfig,
            userConfig,
            fixedConfig,
            settingJson);

        // Fixed overrides win over user config
        Assert.Equal(1024, result.RuntimeOptions.WindowX);
        Assert.Contains(ConfigCode.WindowX, result.FixedKeys);
        Assert.True(result.CompilerOptions.CompatiCALLNAME);
        Assert.Contains(ConfigCode.CompatiCALLNAME, result.FixedKeys);

        // User config overrides default config
        Assert.Equal(720, result.RuntimeOptions.WindowY);
        Assert.Equal(22, result.RuntimeOptions.FontSize);
        Assert.True(result.CompilerOptions.CompatiSPChara);
        Assert.True(result.RuntimeOptions.ZipSaveData);
        Assert.Equal(936, result.RuntimeOptions.LanguageCodePage);
        Assert.Equal(0xFF8040FFu, result.RuntimeOptions.ForeColorRgba);

        // Default config preserved where not overridden
        Assert.True(result.RuntimeOptions.SystemSaveInBinary);
        Assert.True(result.CompilerOptions.UseERD);

        // setting.json flags applied
        Assert.True(result.CompilerOptions.UseScopedVariableInstruction);
        Assert.True(result.CompilerOptions.UseNewRandom);
        Assert.True(result.CompilerOptions.UseButtonFocusBackgroundColor);
        Assert.Equal(["txt", "csv", "json"], result.RuntimeOptions.ValidExtensions);

        // Subsequent user override cannot change locked FixedKeys, but can change unlocked keys
        ConfigLoadResult afterOverride = ConfigLoader.Default.ApplyUserOverride(
            result,
            "Window width:1920\nWindow height:1080\n");

        Assert.Equal(1024, afterOverride.RuntimeOptions.WindowX);
        Assert.Equal(1080, afterOverride.RuntimeOptions.WindowY);
    }

    [Fact]
    public void CsvGameDataLoader_ParsesAllCsvErdAlsVarExtAndResources()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/GameBase.csv", Utf8("""
                    コード,123456
                    バージョン,105
                    バージョン名,v1.0.5
                    バージョン違い認める,100
                    タイトル,Hypera Sample Era
                    作者,Hypera Team
                    製作年,2026
                    最初からいるキャラ,1
                    """)),
                ("csv/_Replace.csv", Utf8("""
                    お金の単位,円
                    単位の位置,後
                    BAR文字1,#
                    BAR文字2,-
                    汚れの初期値,0/1/2/4/8
                    EXPLVの初期値,0/10/50/200
                    PBANDの初期値,7
                    """)),
                ("csv/_Rename.csv", Utf8("""
                    FLAG:100,[[HERO_GOLD]]
                    CFLAG:0,[[MOOD]]
                    """)),
                ("csv/VariableSize.csv", Utf8("""
                    ABL,50
                    ITEM,200
                    CDFLAG,10,20
                    """)),
                ("csv/Abl.csv", Utf8("""
                    0,従順
                    1,欲望
                    99,OutOfBoundsIgnored
                    """)),
                ("csv/Talent.csv", Utf8("""
                    10,勇敢
                    20,器用
                    """)),
                ("csv/Item.csv", Utf8("""
                    0,薬草,500
                    1,鉄の剣,1500
                    """)),
                ("csv/Base.csv", Utf8("""
                    0,体力
                    1,気力
                    """)),
                ("csv/Chara1.csv", Utf8("""
                    番号,1
                    名前,アリス
                    呼び名,
                    あだ名,不思議な少女
                    基礎,体力,1500
                    基礎,1,1000
                    能力,従順,3
                    素質,勇敢
                    相性,2,120
                    CSTR,0,初期紹介文
                    """)),
                ("csv/Chara99_SP.csv", Utf8("""
                    番号,99
                    名前,SPアリス
                    呼び名,SP
                    SP,1
                    """)),
                ("erb/CustomFlags@0.erd", Utf8("""
                    0,QUEST_STARTED
                    5,BOSS_DEFEATED
                    """)),
                ("csv/Abl.als", Utf8("""
                    0,服従,オベディエンス
                    1,欲望別名
                    """)),
                ("csv/VarExtMap.csv", Utf8("""
                    SAVE_DICT,MAP,SAVEDATA
                    GLOBAL_XML,XML,GLOBAL
                    ITEM_DB,DT,SAVEDATA
                    """)),
                ("resources/sprites.csv", Utf8("""
                    HERO_IDLE,hero.png,0,0,64,64,2,4
                    HERO_WALK,ANIME,64,64
                    HERO_WALK,hero.png,0,64,64,64,0,0,120
                    HERO_WALK,hero.png,64,64,64,64,0,0,120
                    """)),
            ],
            hepStream);

        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "sample.hep");

        var options = new CompilerOptions
        {
            UseRenameFile = true,
            UseReplaceFile = true,
            UseERD = true,
            CompatiCALLNAME = true,
            CompatiSPChara = true,
        };

        GameData data = CsvGameDataLoader.Default.Load(vfs, options);

        // GameBase
        Assert.Equal(123456L, data.GameBase.Code);
        Assert.Equal(105L, data.GameBase.Version);
        Assert.Equal("v1.0.5", data.GameBase.VersionName);
        Assert.Equal("Hypera Sample Era", data.GameBase.Title);
        Assert.Equal(1L, data.GameBase.DefaultChara);

        // _Replace.csv
        Assert.Equal("円", data.ReplaceConfig.MoneyLabel);
        Assert.False(data.ReplaceConfig.MoneyFirst);
        Assert.Equal('#', data.ReplaceConfig.BarChar1);
        Assert.Equal('-', data.ReplaceConfig.BarChar2);
        Assert.Equal([0L, 1L, 2L, 4L, 8L], data.ReplaceConfig.StainDefault);
        Assert.Equal(7L, data.ReplaceConfig.PbandDef);

        // _Rename.csv
        Assert.Equal("FLAG:100", data.RenameDictionary["[[HERO_GOLD]]"]);
        Assert.Equal("CFLAG:0", data.RenameDictionary["[[MOOD]]"]);

        // VariableSize + NameTables + bounds clipping + warning diagnostic
        Assert.Equal(50, data.NameTables["ABLNAME"].Length);
        Assert.Equal("従順", data.NameTables["ABLNAME"][0]);
        Assert.False(data.NameTables["ABLNAME"].TryGetIndex("OutOfBoundsIgnored", out _));
        Assert.Contains(data.Diagnostics, d =>
            d.Code == "ERA1801"
            && d.Severity == Hypera.Diagnostics.DiagnosticSeverity.Warning
            && string.Equals(d.FilePath, "csv/Abl.csv", StringComparison.OrdinalIgnoreCase)
            && d.Span.StartLine == 3
            && d.Message.Contains("99", StringComparison.Ordinal));
        Assert.Equal(500L, data.ItemPrices[0]);
        Assert.Equal(1500L, data.ItemPrices[1]);
        Assert.Equal(10, data.GetVariableSize("CDFLAG", 0));
        Assert.Equal(20, data.GetVariableSize("CDFLAG", 1));

        // Chara1.csv (CompatiCALLNAME fallback + named index resolution)
        Assert.True(data.Characters.TryGetValue(1, out CharacterTemplate? alice));
        Assert.Equal("アリス", alice.Name);
        Assert.Equal("アリス", alice.CallName); // fallback from NAME
        Assert.Equal("不思議な少女", alice.NickName);
        Assert.Equal(1500L, alice.Base[0]);
        Assert.Equal(1500L, alice.MaxBase[0]);
        Assert.Equal(1000L, alice.Base[1]);
        Assert.Equal(3L, alice.Abl[0]);
        Assert.Equal(1L, alice.Talent[10]);
        Assert.Equal(120L, alice.Relation[2]);
        Assert.Equal("初期紹介文", alice.CStr[0]);

        // SP Chara
        Assert.True(data.SpCharacters.ContainsKey(99));

        // ERD
        ErdDefinition erd = Assert.Single(data.ErdDefinitions);
        Assert.Equal("CustomFlags", erd.VariableName);
        Assert.Equal(0, erd.DimensionIndex);
        Assert.True(erd.TryGetIndex("BOSS_DEFEATED", out int bossIdx));
        Assert.Equal(5, bossIdx);

        // ALS (bound by filename stem to ABLNAME; primary CSV name preserved while aliases resolve to same index)
        Assert.True(data.NameTables["ABLNAME"].TryGetIndex("従順", out int primaryAblIdx));
        Assert.Equal(0, primaryAblIdx);
        Assert.True(data.NameTables["ABLNAME"].TryGetIndex("服従", out int aliasAblIdx1));
        Assert.Equal(0, aliasAblIdx1);
        Assert.True(data.NameTables["ABLNAME"].TryGetIndex("オベディエンス", out int aliasAblIdx2));
        Assert.Equal(0, aliasAblIdx2);
        Assert.True(data.NameTables["ABLNAME"].TryGetIndex("欲望別名", out int aliasAblIdx3));
        Assert.Equal(1, aliasAblIdx3);
        Assert.Equal("従順", data.NameTables["ABLNAME"][0]);

        // VarExt
        Assert.Equal(3, data.VarExtDefinitions.Count);
        Assert.Contains(data.VarExtDefinitions, v => v.Name == "SAVE_DICT" && v.Kind == VarExtKind.Map && v.IsSavedata);
        Assert.Contains(data.VarExtDefinitions, v => v.Name == "GLOBAL_XML" && v.Kind == VarExtKind.Xml && v.IsGlobal);
        Assert.Contains(data.VarExtDefinitions, v => v.Name == "ITEM_DB" && v.Kind == VarExtKind.DataTable && v.IsSavedata);

        // Resources (static sprite + ANIME)
        Assert.True(data.Resources.Sprites.TryGetValue("HERO_IDLE", out SpriteDescriptor? idle));
        Assert.Equal("resources/hero.png", idle.SourceImagePath);
        Assert.Equal(64, idle.Width);
        Assert.Equal(2, idle.OffsetX);

        Assert.True(data.Resources.AnimeSprites.TryGetValue("HERO_WALK", out AnimeSpriteDescriptor? walk));
        Assert.Equal(2, walk.Frames.Count);
        Assert.Equal(120, walk.Frames[0].DelayMs);
        Assert.Equal(64, walk.Frames[1].X);
    }

    [Fact]
    public void ConfigLoader_EmptyVfs_MatchesUpstreamEmueraDefaults()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries([], hepStream);
        hepStream.Position = 0;
        using var emptyVfs = new HepArchiveVfs(hepStream, "empty.hep");

        ConfigLoadResult loaded = ConfigLoader.Default.Load(emptyVfs);
        CompilerOptions fromLoader = loaded.CompilerOptions;
        CompilerOptions fromDefault = CompilerOptions.Default;

        // Verified directly against upstream Emuera 1824 & Emuera.NET (EM+EE) ConfigData.cs defaults:
        Assert.False(fromLoader.SearchSubdirectory);
        Assert.False(fromLoader.SortWithFilename);
        Assert.True(fromLoader.AllowFunctionOverloading);
        Assert.True(fromLoader.SystemAllowFullSpace);
        Assert.True(fromLoader.UseERD);
        Assert.False(fromLoader.WarnNormalFunctionOverloading);
        Assert.Equal(DisplayWarningFlag.IGNORE, fromLoader.FunctionNotFoundWarning);
        Assert.False(fromLoader.IncludeDotDirectories);

        Assert.Equal(fromLoader.SearchSubdirectory, fromDefault.SearchSubdirectory);
        Assert.Equal(fromLoader.SortWithFilename, fromDefault.SortWithFilename);
        Assert.Equal(fromLoader.AllowFunctionOverloading, fromDefault.AllowFunctionOverloading);
        Assert.Equal(fromLoader.SystemAllowFullSpace, fromDefault.SystemAllowFullSpace);
        Assert.Equal(fromLoader.UseERD, fromDefault.UseERD);
        Assert.Equal(fromLoader.WarnNormalFunctionOverloading, fromDefault.WarnNormalFunctionOverloading);
        Assert.Equal(fromLoader.FunctionNotFoundWarning, fromDefault.FunctionNotFoundWarning);
        Assert.Equal(fromLoader.IncludeDotDirectories, fromDefault.IncludeDotDirectories);
    }

    [Fact]
    public void ConfigLoader_FallbackFilenames_ReadsDefaultAndFixedConfigWithoutUnderscore()
    {
        // Upstream ConfigData.LoadConfig falls back to csv/default.config and csv/fixed.config
        // when csv/_default.config or csv/_fixed.config is absent.
        using (var fallbackStream = new MemoryStream())
        {
            HepPackageWriter.PackEntries(
                [
                    ("csv/default.config", Utf8("サブディレクトリを検索する:YES\nウィンドウ幅:1000\n")),
                    ("emuera.config", Utf8("ウィンドウ幅:1100\nウィンドウ高さ:700\n")),
                    ("csv/fixed.config", Utf8("ウィンドウ高さ:720\n")),
                ],
                fallbackStream);
            fallbackStream.Position = 0;
            using var vfs = new HepArchiveVfs(fallbackStream, "fallback.hep");

            ConfigLoadResult res = ConfigLoader.Default.Load(vfs);
            Assert.True(res.CompilerOptions.SearchSubdirectory);
            Assert.Equal(1100, res.RuntimeOptions.WindowX);
            Assert.Equal(720, res.RuntimeOptions.WindowY);
            Assert.Contains(ConfigCode.WindowY, res.FixedKeys);
        }

        // When underscore-prefixed files exist, they take precedence over non-underscore fallback files.
        using (var underscoreStream = new MemoryStream())
        {
            HepPackageWriter.PackEntries(
                [
                    ("csv/_default.config", Utf8("ウィンドウ幅:900\n")),
                    ("csv/default.config", Utf8("ウィンドウ幅:500\n")),
                    ("csv/_fixed.config", Utf8("ウィンドウ高さ:600\n")),
                    ("csv/fixed.config", Utf8("ウィンドウ高さ:400\n")),
                ],
                underscoreStream);
            underscoreStream.Position = 0;
            using var vfs = new HepArchiveVfs(underscoreStream, "underscore.hep");

            ConfigLoadResult res = ConfigLoader.Default.Load(vfs);
            Assert.Equal(900, res.RuntimeOptions.WindowX);
            Assert.Equal(600, res.RuntimeOptions.WindowY);
        }
    }

    [Theory]
    [InlineData("関数が見つからない警告の扱い:IGNORE", DisplayWarningFlag.IGNORE)]
    [InlineData("関数が見つからない警告の扱い:LATER", DisplayWarningFlag.LATER)]
    [InlineData("函数未找到时的警告处理:once", DisplayWarningFlag.ONCE)]
    [InlineData("Function is not found warning:DISPLAY", DisplayWarningFlag.DISPLAY)]
    public void ConfigLoader_FunctionNotFoundWarning_FlowsIntoCompilerOptions(string line, DisplayWarningFlag expected)
    {
        ConfigLoadResult res = ConfigLoader.Default.LoadFromText(null, line, null);
        Assert.Equal(expected, res.CompilerOptions.FunctionNotFoundWarning);
    }

    [Fact]
    public void ConfigLoader_FunctionNotFoundWarning_RejectsInvalidAndOutOfRangeValues()
    {
        ConfigLoadResult res = ConfigLoader.Default.LoadFromText(
            "関数が見つからない警告の扱い:DISPLAY",
            "関数が見つからない警告の扱い:99\n関数が見つからない警告の扱い:NOT_A_FLAG\n",
            null);

        Assert.Equal(DisplayWarningFlag.DISPLAY, res.CompilerOptions.FunctionNotFoundWarning);
    }

    [Fact]
    public void ConfigLoader_ValidExtension_SupportsThreeTierCascadeLocksMultilingualKeysAndSettingJsonFallback()
    {
        // 1. Default without config or setting.json is ["txt"]
        ConfigLoadResult def = ConfigLoader.Default.LoadFromText(null, null, null);
        Assert.Equal(["txt"], def.RuntimeOptions.ValidExtensions);

        // 2. Three-tier cascade with JP / EN / ZH keys + normalization (case, leading dot, whitespace, dedup)
        ConfigLoadResult cascaded = ConfigLoader.Default.LoadFromText(
            "LOADTEXTとSAVETEXTで使える拡張子: .TXT , xml\n",
            "Valid extensions for LOADTEXT and SAVETEXT: txt, .XML, CSV, xml\n",
            null,
            """{"ValidExtension": ["json"]}""");

        // .config explicitly set ValidExtension -> wins over setting.json fallback
        Assert.Equal(["txt", "xml", "csv"], cascaded.RuntimeOptions.ValidExtensions);
        Assert.Equal(["txt", "xml", "csv"], Assert.IsType<string[]>(cascaded.RawValues[ConfigCode.ValidExtension]));

        // 3. _fixed.config locks ValidExtension against user overrides
        ConfigLoadResult locked = ConfigLoader.Default.LoadFromText(
            "LOADTEXTとSAVETEXTで使える拡張子:txt,csv\n",
            "LOADTEXT与SAVETEXT可用扩展名:txt,csv,xml\n",
            "LOADTEXTとSAVETEXTで使える拡張子:txt,xml\n");

        Assert.Equal(["txt", "xml"], locked.RuntimeOptions.ValidExtensions);
        Assert.Contains(ConfigCode.ValidExtension, locked.FixedKeys);

        ConfigLoadResult afterOverride = ConfigLoader.Default.ApplyUserOverride(
            locked,
            "Valid extensions for LOADTEXT and SAVETEXT:txt,json\n");
        Assert.Equal(["txt", "xml"], afterOverride.RuntimeOptions.ValidExtensions);

        // 4. setting.json fallback applies when .config does not explicitly set ValidExtension
        ConfigLoadResult jsonFallback = ConfigLoader.Default.LoadFromText(
            "ウィンドウ幅:900\n",
            null,
            null,
            """{"ValidExtensions": [".TXT", "XML", "txt"]}""");
        Assert.Equal(["txt", "xml"], jsonFallback.RuntimeOptions.ValidExtensions);
        Assert.Equal(["txt", "xml"], Assert.IsType<string[]>(jsonFallback.RawValues[ConfigCode.ValidExtension]));

        // 5. Incremental user override updates ValidExtension when not locked
        ConfigLoadResult updated = ConfigLoader.Default.ApplyUserOverride(
            jsonFallback,
            "LOADTEXT与SAVETEXT可用扩展名: txt, csv, dat\n");
        Assert.Equal(["txt", "csv", "dat"], updated.RuntimeOptions.ValidExtensions);
    }

    [Fact]
    public void ConfigLoader_ValidExtension_EndToEnd_AllowsSaveLoadTextAndGetConfigS()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/_default.config", Utf8("LOADTEXTとSAVETEXTで使える拡張子:txt,xml\n")),
                ("erb/MAIN.ERB", Utf8("""
                    @SYSTEM_TITLE
                    #DIMS CONST COMPILE_EXTS = GETCONFIGS("LOADTEXTとSAVETEXTで使える拡張子")
                    RESULTS:0 '= COMPILE_EXTS
                    RESULTS:1 '= GETCONFIGS("Valid extensions for LOADTEXT and SAVETEXT")
                    RESULTS:2 '= GETCONFIGS("LOADTEXT与SAVETEXT可用扩展名")
                    SAVETEXT "hello-xml", "custom.xml", 1, 1
                    RESULTS:3 '= LOADTEXT("custom.xml", 1, 1)
                    QUIT
                    """)),
            ],
            hepStream);
        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "valid_ext.hep");

        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        Assert.Equal(["txt", "xml"], config.RuntimeOptions.ValidExtensions);

        GameData gameData = CsvGameDataLoader.Default.Load(vfs, config.CompilerOptions);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, config.CompilerOptions.IgnoreCase);
        BytecodeModule module = new ErbProjectCompiler(config.CompilerOptions, ext, config, gameData)
            .CompileProject(vfs, throwOnError: true).Module;

        using var engine = new EmueraEngine(module, vfs, config.RuntimeOptions);
        engine.ConfigureConfigValues(config.RawValues);
        engine.ApplyGameData(gameData);
        engine.PushEntryFrame(module.Functions.First(static f => f.Name.Equals("SYSTEM_TITLE", StringComparison.OrdinalIgnoreCase)));

        while (engine.Step() == EngineStepStatus.Yielded) { }

        Assert.Equal("txt,xml", engine.FastVariables!.GetStr("RESULTS", 0));
        Assert.Equal("txt,xml", engine.FastVariables.GetStr("RESULTS", 1));
        Assert.Equal("txt,xml", engine.FastVariables.GetStr("RESULTS", 2));
        Assert.Equal("hello-xml", engine.FastVariables.GetStr("RESULTS", 3));
    }

    [Fact]
    public void ConfigLoader_OfficialEmEeItemsAndLegacyKeys_All125ConfigCodesComplete()
    {
        ConfigCode[] allCodes = Enum.GetValues<ConfigCode>();
        Assert.Equal(125, allCodes.Length);

        IReadOnlyDictionary<ConfigCode, object> defaults = ConfigLoader.CreateDefaultConfigValues();
        foreach (ConfigCode code in allCodes)
        {
            Assert.True(defaults.ContainsKey(code), $"Missing default value for ConfigCode.{code}");
            Assert.True(ConfigLoader.TryResolveConfigCode(code.ToString(), out ConfigCode resolved), $"Missing enum name mapping for ConfigCode.{code}");
            Assert.Equal(code, resolved);
        }

        // Official EM+EE missing items + official EN fixes + legacy 1824 + Chinese aliases
        (string Key, ConfigCode Expected)[] checks =
        [
            ("LOADTEXTとSAVETEXTで使える拡張子", ConfigCode.ValidExtension),
            ("Valid extensions for LOADTEXT and SAVETEXT", ConfigCode.ValidExtension),
            ("LOADTEXT与SAVETEXT可用扩展名", ConfigCode.ValidExtension),
            ("ポップアップの背景色", ConfigCode.RikaiColorBack),
            ("Rikai- Back Color", ConfigCode.RikaiColorBack),
            ("Rikai弹窗背景色", ConfigCode.RikaiColorBack),
            ("ポップアップの文字色", ConfigCode.RikaiColorText),
            ("Rikai- Text Color", ConfigCode.RikaiColorText),
            ("Rikai弹窗文字色", ConfigCode.RikaiColorText),
            ("イメージバッファを使用する", ConfigCode.UseImageBuffer),
            ("イメージバッファを使用", ConfigCode.UseImageBuffer),
            ("Use image buffer", ConfigCode.UseImageBuffer),
            ("使用图像缓冲区", ConfigCode.UseImageBuffer),
            ("汚れの初期値", ConfigCode.StainDefault),
            ("Default Stain", ConfigCode.StainDefault),
            ("污垢初始值", ConfigCode.StainDefault),
            ("EXPLVの初期値", ConfigCode.ExpLvDef),
            ("Default EXPLV", ConfigCode.ExpLvDef),
            ("EXPLV初始值", ConfigCode.ExpLvDef),
            ("PALAMLVの初期値", ConfigCode.PalamLvDef),
            ("Default PALAMLV", ConfigCode.PalamLvDef),
            ("PALAMLV初始值", ConfigCode.PalamLvDef),
            ("History log color", ConfigCode.LogColor),
            ("History text color", ConfigCode.LogColor),
            ("Plugin available warning", ConfigCode.PluginAvailableWarn),
            ("If available pllugins, Show warning", ConfigCode.PluginAvailableWarn),
            ("外部插件可用时显示警告", ConfigCode.PluginAvailableWarn),
            ("セーブデータをUTF-8で保存する", ConfigCode.SystemSaveInUTF8),
            ("以UTF-8格式保存存档", ConfigCode.SystemSaveInUTF8),
            ("Use UTF-8 for save data", ConfigCode.SystemSaveInUTF8),
            ("禁止UPDATECHECK", ConfigCode.ForbidUpdateCheck),
            ("启用ERD功能", ConfigCode.UseERD),
            ("启用Ctrl-Z撤销功能", ConfigCode.Ctrl_Z_Enabled),
            ("DRAWLINE字符", ConfigCode.DrawLineString),
            ("BAR字符1", ConfigCode.BarChar1),
            ("BAR字符2", ConfigCode.BarChar2),
            ("Emuera显示语言", ConfigCode.EmueraLang),
            ("Emuera图标路径", ConfigCode.EmueraIcon),
        ];

        foreach ((string key, ConfigCode expected) in checks)
        {
            Assert.True(ConfigLoader.TryResolveKey(key, out ConfigCode actual), $"Key '{key}' did not resolve.");
            Assert.Equal(expected, actual);
        }

        // Parse values for newly added config items
        string cfg = """
            Rikai- Back Color:10,20,30
            Rikai- Text Color:240,245,250
            イメージバッファを使用:NO
            セーブデータをUTF-8で保存する:NO
            汚れの初期値:0/1/2/3/4
            Default EXPLV:0/5/25/100
            PALAMLV初始值:0,50,200
            History log color:100,110,120
            """;
        ConfigLoadResult parsed = ConfigLoader.Default.LoadFromText(null, cfg, null);
        Assert.Equal(0x0A141EFFu, Assert.IsType<uint>(parsed.RawValues[ConfigCode.RikaiColorBack]));
        Assert.Equal(0xF0F5FAFFu, Assert.IsType<uint>(parsed.RawValues[ConfigCode.RikaiColorText]));
        Assert.False(Assert.IsType<bool>(parsed.RawValues[ConfigCode.UseImageBuffer]));
        Assert.False(Assert.IsType<bool>(parsed.RawValues[ConfigCode.SystemSaveInUTF8]));
        Assert.Equal([0L, 1L, 2L, 3L, 4L], Assert.IsType<long[]>(parsed.RawValues[ConfigCode.StainDefault]));
        Assert.Equal([0L, 5L, 25L, 100L], Assert.IsType<long[]>(parsed.RawValues[ConfigCode.ExpLvDef]));
        Assert.Equal([0L, 50L, 200L], Assert.IsType<long[]>(parsed.RawValues[ConfigCode.PalamLvDef]));
        Assert.Equal(0x646E78FFu, parsed.RuntimeOptions.LogColorRgba);
    }

    [Fact]
    public void ReplaceConfigArrayItems_GetConfigS_ConsistentAcrossCompileAndRuntime()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("csv/_Replace.csv", Utf8("""
                    Default Stain,0/2/4/8
                    EXPLV初始值,0/10/50
                    PALAMLVの初期値,0/100/500
                    """)),
                ("erb/MAIN.ERB", Utf8("""
                    @SYSTEM_TITLE
                    #DIMS CONST C_STAIN = GETCONFIGS("汚れの初期値")
                    #DIMS CONST C_EXPLV = GETCONFIGS("Default EXPLV")
                    #DIMS CONST C_PALAM = GETCONFIGS("PALAMLV初始值")
                    RESULTS:0 '= C_STAIN
                    RESULTS:1 '= C_EXPLV
                    RESULTS:2 '= C_PALAM
                    RESULTS:3 '= GETCONFIGS("Default Stain")
                    RESULTS:4 '= GETCONFIGS("EXPLVの初期値")
                    RESULTS:5 '= GETCONFIGS("Default PALAMLV")
                    QUIT
                    """)),
            ],
            hepStream);
        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "replace_arrays.hep");

        ConfigLoadResult config = ConfigLoader.Default.Load(vfs);
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, config.CompilerOptions);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, config.CompilerOptions.IgnoreCase);
        BytecodeModule module = new ErbProjectCompiler(config.CompilerOptions, ext, config, gameData)
            .CompileProject(vfs, throwOnError: true).Module;

        using var engine = new EmueraEngine(module, vfs, config.RuntimeOptions);
        engine.ConfigureConfigValues(config.RawValues);
        engine.ApplyGameData(gameData);
        engine.PushEntryFrame(module.Functions.First(static f => f.Name.Equals("SYSTEM_TITLE", StringComparison.OrdinalIgnoreCase)));

        while (engine.Step() == EngineStepStatus.Yielded) { }

        Assert.Equal("0/2/4/8", engine.FastVariables!.GetStr("RESULTS", 0));
        Assert.Equal("0/10/50", engine.FastVariables.GetStr("RESULTS", 1));
        Assert.Equal("0/100/500", engine.FastVariables.GetStr("RESULTS", 2));
        Assert.Equal("0/2/4/8", engine.FastVariables.GetStr("RESULTS", 3));
        Assert.Equal("0/10/50", engine.FastVariables.GetStr("RESULTS", 4));
        Assert.Equal("0/100/500", engine.FastVariables.GetStr("RESULTS", 5));
    }

    [Fact]
    public void CompilerWarningConfigOptions_FunctionNotCalled_WarnBackCompatibility_AndDisplayWarningLevel()
    {
        using var hepStream = new MemoryStream();
        HepPackageWriter.PackEntries(
            [
                ("erb/MAIN.ERB", Utf8("""
                    @SYSTEM_TITLE
                    FLAG:0 == 1
                    CALL USED_HELPER
                    QUIT

                    @USED_HELPER
                    RETURN

                    @DEAD_ONE
                    RETURN

                    @DEAD_TWO
                    RETURN
                    """)),
            ],
            hepStream);
        hepStream.Position = 0;
        using var vfs = new HepArchiveVfs(hepStream, "warnings.hep");
        GameData gameData = CsvGameDataLoader.Default.Load(vfs, CompilerOptions.Default);
        CompilerExternalContext ext = CompilerExternalContext.FromGameData(gameData, ignoreCase: true);

        // 1. Default: FunctionNotCalledWarning=IGNORE, WarnBackCompatibility=true, DisplayWarningLevel=1
        var defaultRes = new ErbProjectCompiler(CompilerOptions.Default, ext, null, gameData).CompileProject(vfs, throwOnError: true);
        var defaultList = defaultRes.Diagnostics;
        Assert.Contains(defaultList, d => d.Code == "ERA1555");
        Assert.DoesNotContain(defaultList, d => d.Code == "ERA1707");

        // 2. FunctionNotCalledWarning=DISPLAY emits ERA1707 for every uncalled non-system function + localized template
        ConfigLoadResult displayCfg = ConfigLoader.Default.LoadFromText(
            "関数が呼び出されなかった警告の扱い:DISPLAY\neramaker互換性に関する警告を表示する:NO\n",
            null,
            null);
        Assert.Equal(DisplayWarningFlag.DISPLAY, displayCfg.CompilerOptions.FunctionNotCalledWarning);
        Assert.False(displayCfg.CompilerOptions.WarnBackCompatibility);

        var displayRes = new ErbProjectCompiler(displayCfg.CompilerOptions, ext, displayCfg, gameData).CompileProject(vfs, throwOnError: true);
        var displayList = displayRes.Diagnostics;
        Assert.DoesNotContain(displayList, d => d.Code == "ERA1555");
        var uncalledDiags = displayList.Where(static d => d.Code == "ERA1707").ToArray();
        Assert.Equal(2, uncalledDiags.Length);
        var localizer = new HyperaLocalizer(loadBuiltIn: true);
        Assert.Contains("DEAD_ONE", uncalledDiags[0].FormatMessage(localizer, "zh-CN"), StringComparison.Ordinal);
        Assert.Contains("DEAD_ONE", uncalledDiags[0].FormatMessage(localizer, "ja"), StringComparison.Ordinal);
        Assert.Contains("DEAD_ONE", uncalledDiags[0].FormatMessage(localizer, "en"), StringComparison.Ordinal);

        // 3. FunctionNotCalledWarning=ONCE reports at most once per file
        ConfigLoadResult onceCfg = ConfigLoader.Default.LoadFromText("Function not called warning:ONCE\n", null, null);
        var onceRes = new ErbProjectCompiler(onceCfg.CompilerOptions, ext, onceCfg, gameData).CompileProject(vfs, throwOnError: true);
        Assert.Single(onceRes.Diagnostics, d => d.Code == "ERA1707");

        // 4. DisplayWarningLevel=3 suppresses compiler warnings
        ConfigLoadResult silentCfg = ConfigLoader.Default.LoadFromText(
            "表示する最低警告レベル:3\n関数が呼び出されなかった警告の扱い:DISPLAY\n",
            null,
            null);
        Assert.Equal(3, silentCfg.CompilerOptions.DisplayWarningLevel);
        var silentRes = new ErbProjectCompiler(silentCfg.CompilerOptions, ext, silentCfg, gameData).CompileProject(vfs, throwOnError: true);
        Assert.DoesNotContain(silentRes.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void CsvGameDataLoader_TreatsOnlyLeadingSemicolonsAsComments_AndPreservesInlineSemicolons()
    {
        // 1. ParseNameTable (Str.csv / Item.csv): leading-semicolon comments (with/without spaces/tabs) are skipped,
        // while HTML entities, multiple inline semicolons, and trailing price columns remain intact.
        string nameTableCsv =
            "; Full-line comment\n" +
            "   ; Indented space comment\n" +
            "\t; Indented tab comment\n" +
            "\n" +
            "   \t  \n" +
            "0,Hearts &amp; Spades\n" +
            "1,&#x2665; Love &amp; Peace &#x2665;,1250;price\n";

        long[] itemPrices = new long[10];
        CsvNameTable table = CsvGameDataLoader.ParseNameTable(nameTableCsv, length: 10, itemPrices: itemPrices);

        Assert.Equal("Hearts &amp; Spades", table[0]);
        Assert.Equal("&#x2665; Love &amp; Peace &#x2665;", table[1]);
        Assert.Equal(1250L, itemPrices[1]);

        // 2. ParseCharacterCsv: preserves HTML entities and inline semicolons in string fields while parsing
        // numeric IDs, indices, and signed values that carry trailing inline ;comments (matching EmuEra ConstantData.tryToInt64),
        // and still resolving pure non-numeric names via TryResolveIndex.
        string charaCsv =
            "; Character comment\n" +
            "  ; Indented character comment\n" +
            "番号,7;id\n" +
            "名前,Alice &amp; Bob\n" +
            "呼び名,&#x2665;Alice&#x2665;\n" +
            "あだ名,A;B;C\n" +
            "基礎,0,2000;体力\n" +
            "素質,2,2;性別\n" +
            "素質,11,-1;態度\n" +
            "素質,処女\n" +
            "能力,0,0;C感覚\n" +
            "フラグ,7,573;服装\n" +
            "相性,2;partner,120;affinity\n" +
            "CSTR,0,Line 1 &lt;b&gt;&#x2665;&lt;/b&gt;\n";

        var charaTables = new Dictionary<string, CsvNameTable>(StringComparer.OrdinalIgnoreCase)
        {
            ["TALENTNAME"] = new CsvNameTable(100, new Dictionary<int, string> { [0] = "処女" }, ignoreCase: true),
        };

        CharacterTemplate? chara = CsvGameDataLoader.ParseCharacterCsv(
            charaCsv,
            charaTables,
            CompilerOptions.Default);

        Assert.NotNull(chara);
        Assert.Equal(7, chara.Id);
        Assert.Equal("Alice &amp; Bob", chara.Name);
        Assert.Equal("&#x2665;Alice&#x2665;", chara.CallName);
        Assert.Equal("A;B;C", chara.NickName);
        Assert.Equal(2000L, chara.Base[0]);
        Assert.Equal(2000L, chara.MaxBase[0]);
        Assert.Equal(2L, chara.Talent[2]);
        Assert.Equal(-1L, chara.Talent[11]);
        Assert.Equal(1L, chara.Talent[0]);
        Assert.Equal(0L, chara.Abl[0]);
        Assert.Equal(573L, chara.CFlag[7]);
        Assert.Equal(120L, chara.Relation[2]);
        Assert.Equal("Line 1 &lt;b&gt;&#x2665;&lt;/b&gt;", chara.CStr[0]);

        // 3. ParseGameBase: preserves inline semicolons in string fields while parsing trailing-comment numerics.
        string gameBaseCsv =
            "; GameBase comment\n" +
            "\t; Tabbed comment\n" +
            "コード,42;code\n" +
            "タイトル,Era &amp; Hypera; Redux\n" +
            "追加情報,Part 1; Part 2; &#x2665;\n" +
            "URL,https://example.invalid/game?a=1;b=2\n";

        GameBaseData gameBase = CsvGameDataLoader.ParseGameBase(gameBaseCsv);
        Assert.Equal(42L, gameBase.Code);
        Assert.Equal("Era &amp; Hypera; Redux", gameBase.Title);
        Assert.Equal("Part 1; Part 2; &#x2665;", gameBase.Info);
        Assert.Equal("https://example.invalid/game?a=1;b=2", gameBase.Url);

        // 4. ParseRenameCsv: preserves semicolons in column 0 without dropping column 1 macro keys.
        string renameCsv =
            "; Rename comment\n" +
            "   ; Indented rename comment\n" +
            "&amp;,[[AMP]]\n" +
            "&#x2665;;&#x2661;,[[HEARTS]]\n" +
            "foo;bar,[[SEMI_PAIR]]\n";

        Dictionary<string, string> renames = CsvGameDataLoader.ParseRenameCsv(renameCsv);
        Assert.Equal(3, renames.Count);
        Assert.Equal("&amp;", renames["[[AMP]]"]);
        Assert.Equal("&#x2665;;&#x2661;", renames["[[HEARTS]]"]);
        Assert.Equal("foo;bar", renames["[[SEMI_PAIR]]"]);

        // 5. ParseReplaceConfig: preserves inline semicolons in string values while parsing trailing-comment numerics.
        string replaceCsv =
            "; Replace comment\n" +
            "  ; Indented replace comment\n" +
            "お金の単位,&yen;\n" +
            "起動時簡略表示,Loading&#x2026;;Please wait\n" +
            "販売アイテム数,50;shop limit\n" +
            "汚れの初期値,0/1/2/4;stain default\n";

        ReplaceConfiguration replace = CsvGameDataLoader.ParseReplaceConfig(replaceCsv);
        Assert.Equal("&yen;", replace.MoneyLabel);
        Assert.Equal("Loading&#x2026;;Please wait", replace.LoadLabel);
        Assert.Equal(50, replace.MaxShopItem);
        Assert.Equal([0L, 1L, 2L, 4L], replace.StainDefault);

        // 6. ApplyVariableSizeCsv: parses numeric dimensions with trailing inline ;comments.
        var varSizes = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        CsvGameDataLoader.ApplyVariableSizeCsv("ABL,50;ability size\nCDFLAG,10,20;dimensions,99\n", varSizes);
        Assert.Equal([50], varSizes["ABL"]);
        Assert.Equal([10, 20], varSizes["CDFLAG"]);
    }

    [Fact]
    public void ParseRenameCsv_UnescapesCommas_TrimsBothColumns_AndNormalizesKeys()
    {
        string renameCsv =
            "; comment line\n" +
            "   ; indented comment line\n" +
            "SINGLE_COLUMN_ONLY\n" +
            "EMPTY_KEY_VAL,   \n" +
            "CALL FOO\\, 1,[[MY_MACRO]]\n" +
            "A\\, B\\, C, MULTI_COMMA\n" +
            "  hello\\, world  ,  TRIM_KEY  \n" +
            "OLD,[[OVERRIDE_KEY]]\n" +
            "NEW,OVERRIDE_KEY\n" +
            "LEFT_VAL,[[LEFT_ONLY\n" +
            "RIGHT_VAL,RIGHT_ONLY]]\n" +
            "C:\\dir\\file\\nline,[[KEEP_BACKSLASH]]\n";

        Dictionary<string, string> renames = CsvGameDataLoader.ParseRenameCsv(renameCsv);

        Assert.Equal(7, renames.Count);
        Assert.Equal("CALL FOO, 1", renames["[[MY_MACRO]]"]);
        Assert.Equal("A, B, C", renames["[[MULTI_COMMA]]"]);
        Assert.Equal("hello, world", renames["[[TRIM_KEY]]"]);
        Assert.Equal("NEW", renames["[[OVERRIDE_KEY]]"]);
        Assert.False(renames.ContainsKey("OVERRIDE_KEY"));
        Assert.Equal("LEFT_VAL", renames["[[LEFT_ONLY]]"]);
        Assert.Equal("RIGHT_VAL", renames["[[RIGHT_ONLY]]"]);
        Assert.Equal("C:\\dir\\file\\nline", renames["[[KEEP_BACKSLASH]]"]);
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}
