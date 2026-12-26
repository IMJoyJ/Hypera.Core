using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;
using Hypera.Persistence;
using Xunit;

namespace Hypera.Tests.DataAndSave;

public sealed class PersistenceSerializerTests
{
    static PersistenceSerializerTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void BytecodeSerializer_FullModuleRoundtrip_PreservesAllSections()
    {
        var sourceMapBuilder = new SourceMapBuilder();
        int f0 = sourceMapBuilder.GetOrAddFile("erb/System.erb", "System.erb");
        int f1 = sourceMapBuilder.GetOrAddFile("erb/Events.erb", "Events.erb");
        sourceMapBuilder.AddMapping(0, f0, 10);
        sourceMapBuilder.AddMapping(2, f1, 42);

        ImmutableArray<Instruction> instructions =
        [
            Instruction.FromWideImmediate(OpCode.LoadIntImm, 1, 0x0123_4567_89AB_CDEF),
            Instruction.Reg2(OpCode.AddInt, 2, 1, immediate: 5, aux: 3),
            Instruction.Simple(OpCode.ReturnInt, immediate: 0),
        ];

        var original = new BytecodeModule
        {
            Header = BytecodeModuleHeader.Create(3, 1, 2, 2, 1, flags: 0x0003),
            CompilerOptions = new CompilerOptions
            {
                IgnoreCase = false,
                CompatiCALLNAME = true,
                UseScopedVariableInstruction = true,
                ReplaceContinuationBR = "<br>",
                SifBlankLineBehavior = SifBlankLineBehavior.EramakerBlankLineConsumesCondition,
            },
            ReplaceConfig = new ReplaceConfiguration
            {
                MoneyLabel = "G",
                MoneyFirst = false,
                BarChar1 = '=',
                BarChar2 = '_',
                StainDefault = [1L, 2L, 3L],
                PbandDef = 9L,
            },
            Instructions = instructions,
            IntConstants = [42L, -9_000_000_000_000L],
            StringConstants = ["Hello", "日本語テスト"],
            Functions =
            [
                new FunctionDescriptor(
                    FunctionId: 0,
                    Name: "CALC_DAMAGE",
                    EntryPc: 0,
                    InstructionCount: 3,
                    IntRegisterCount: 8,
                    StrRegisterCount: 4,
                    IsMethodFunction: true,
                    MethodReturnKind: VariableValueKind.Int,
                    EventFlags: EventDirectiveFlags.Pri | EventDirectiveFlags.Single,
                    Parameters:
                    [
                        new FunctionParameterDescriptor("ATK", VariableValueKind.Int, false, 0, true, 100L, null),
                        new FunctionParameterDescriptor("TAG", VariableValueKind.Str, true, 1, true, 0L, "DEFAULT"),
                    ],
                    LocalVariables:
                    [
                        new VariableSlotDescriptor(0, "TEMP_ARR", VariableValueKind.Int, VariableScopeKind.FunctionDynamic, [16]),
                    ]),
            ],
            EventGroups =
            [
                new EventFunctionGroup("EVENTFIRST", [new EventHandlerEntry(0, EventDirectiveFlags.Only, 0)]),
            ],
            StaticVariables =
            [
                new VariableSlotDescriptor(0, "CUSTOM_SAVED", VariableValueKind.Int, VariableScopeKind.GlobalDimSavedata, [10, 20], IsSavedata: true),
            ],
            SourceMap = sourceMapBuilder.Build(),
        };

        byte[] bytes = BytecodeSerializer.SerializeUnchecked(original);
        BytecodeModule loaded = BytecodeSerializer.Deserialize(bytes);

        Assert.True(loaded.Header.IsValid);
        Assert.Equal(original.Header.Flags, loaded.Header.Flags);
        Assert.Equal(original.CompilerOptions, loaded.CompilerOptions);
        Assert.Equal(original.ReplaceConfig.MoneyLabel, loaded.ReplaceConfig.MoneyLabel);
        Assert.Equal(original.ReplaceConfig.MoneyFirst, loaded.ReplaceConfig.MoneyFirst);
        Assert.Equal(original.ReplaceConfig.BarChar1, loaded.ReplaceConfig.BarChar1);
        Assert.Equal(original.ReplaceConfig.StainDefault, loaded.ReplaceConfig.StainDefault);
        Assert.Equal(original.ReplaceConfig.PbandDef, loaded.ReplaceConfig.PbandDef);

        Assert.Equal(original.Instructions.Length, loaded.Instructions.Length);
        Assert.Equal(0x0123_4567_89AB_CDEF, loaded.Instructions[0].WideImmediate);
        Assert.Equal(original.Instructions[1], loaded.Instructions[1]);
        Assert.Equal<long>(original.IntConstants, loaded.IntConstants);
        Assert.Equal<string>(original.StringConstants, loaded.StringConstants);

        FunctionDescriptor fn = Assert.Single(loaded.Functions);
        Assert.Equal("CALC_DAMAGE", fn.Name);
        Assert.Equal(VariableValueKind.Int, fn.MethodReturnKind);
        Assert.Equal(2, fn.Parameters.Length);
        Assert.Equal("DEFAULT", fn.Parameters[1].DefaultStrValue);
        Assert.Single(fn.LocalVariables);
        Assert.Equal<int>([16], fn.LocalVariables[0].Dimensions);

        EventFunctionGroup ev = Assert.Single(loaded.EventGroups);
        Assert.Equal("EVENTFIRST", ev.EventName);
        Assert.Equal(EventDirectiveFlags.Only, ev.OrderedHandlers[0].Flags);

        VariableSlotDescriptor sv = Assert.Single(loaded.StaticVariables);
        Assert.Equal("CUSTOM_SAVED", sv.Name);
        Assert.True(sv.IsSavedata);
        Assert.Equal<int>([10, 20], sv.Dimensions);

        Assert.True(loaded.SourceMap.TryLookup(2, out SourceLocation loc));
        Assert.Equal("erb/Events.erb", loc.VirtualPath);
        Assert.Equal(42, loc.LineNo);
    }

    [Theory]
    [InlineData(EraSaveFormat.Binary)]
    [InlineData(EraSaveFormat.GZipBinary)]
    [InlineData(EraSaveFormat.Text)]
    public void EraSaveSerializer_RoundtripsAllFormats_WithCharactersRleArraysAndVarExt(EraSaveFormat format)
    {
        // Sparse 1D array with large zero runs to exercise Ebdb RLE tokens
        long[] flagArray = new long[200];
        flagArray[0] = 5;           // inline byte (<= 0xCF)
        flagArray[1] = 1500;        // Int16
        flagArray[50] = -123456;    // Int32
        flagArray[120] = 9_876_543_210_123L; // Int64

        long[,] matrix2d = new long[6, 5];
        matrix2d[2, 3] = 777;
        matrix2d[5, 0] = -42;

        string[] saveStr = new string[10];
        Array.Fill(saveStr, string.Empty);
        saveStr[0] = "Chapter 1";
        saveStr[7] = "セーブ文字列\n改行付き";

        var chara = new EraCharacterSaveData
        {
            No = 1,
            IsAssi = 1,
            Name = "アリス",
            CallName = "アリスちゃん",
            NickName = "少女",
            MasterName = "マスター",
        };
        long[] baseArr = new long[20];
        baseArr[0] = 1500;
        baseArr[1] = 950;
        chara.BuiltinVariables["BASE"] = EraSaveValue.FromIntArray(baseArr);
        chara.UserVariables["CUSTOM_CHARA_SCORE"] = EraSaveValue.FromInt(999);

        var dt = new EraDataTableSnapshot
        {
            Columns =
            [
                new EraDataColumnDefinition("Id", "Int64"),
                new EraDataColumnDefinition("Title", "String"),
            ],
            Rows =
            [
                [1L, "Sword"],
                [2L, null],
            ],
        };

        long[,,] cube3d = new long[3, 3, 3];
        cube3d[2, 1, 2] = 314159;

        string[,] str2d = new string[3, 2];
        for (int a = 0; a < 3; a++)
        {
            for (int b = 0; b < 2; b++)
            {
                str2d[a, b] = string.Empty;
            }
        }

        str2d[0, 1] = "Row0Col1";
        str2d[2, 0] = "二行目\n改行";

        string[,,] str3d = new string[2, 2, 2];
        for (int a = 0; a < 2; a++)
        {
            for (int b = 0; b < 2; b++)
            {
                for (int c = 0; c < 2; c++)
                {
                    str3d[a, b, c] = string.Empty;
                }
            }
        }

        str3d[1, 0, 1] = "CubeLeaf";

        var snapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(
                ScriptUniqueCode: 987654321L,
                ScriptVersion: 204L,
                SaveDataText: "Day 12 - Forest Camp",
                FileType: EraSaveFileType.Normal),
            Characters = [chara],
            Variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["DAY"] = EraSaveValue.FromInt(12),
                ["FLAG"] = EraSaveValue.FromIntArray(flagArray),
                ["DA"] = EraSaveValue.FromIntArray2D(matrix2d),
                ["TA"] = EraSaveValue.FromIntArray3D(cube3d),
                ["SAVESTR"] = EraSaveValue.FromStrArray(saveStr),
                ["STR_2D"] = EraSaveValue.FromStrArray2D(str2d),
                ["STR_3D"] = EraSaveValue.FromStrArray3D(str3d),
            },
            VarExtVariables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["QUEST_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["q1"] = "done", ["q2"] = "active" }),
                ["DIALOG_XML"] = EraSaveValue.FromXml("<root><node id=\"1\">ok</node></root>"),
                ["ITEMS_DT"] = EraSaveValue.FromDataTable(dt),
            },
        };

        byte[] serialized = EraSaveSerializer.Save(snapshot, format);

        // Verify exact wire magic for Binary & GZipBinary
        Assert.Equal(format, EraSaveSerializer.DetectFormat(serialized));
        if (format == EraSaveFormat.Binary)
        {
            Assert.Equal(EraSaveSerializer.BinaryHeaderMagic, BinaryPrimitives.ReadUInt64LittleEndian(serialized.AsSpan(0, 8)));
        }
        else if (format == EraSaveFormat.GZipBinary)
        {
            Assert.Equal(EraSaveSerializer.ZipHeaderMagic, BinaryPrimitives.ReadUInt64LittleEndian(serialized.AsSpan(0, 8)));
        }

        // Fast header peek
        EraSaveHeader peeked = EraSaveSerializer.PeekHeader(serialized);
        Assert.Equal(987654321L, peeked.ScriptUniqueCode);
        Assert.Equal(204L, peeked.ScriptVersion);
        Assert.Equal("Day 12 - Forest Camp", peeked.SaveDataText);

        // Full load
        EraSaveSnapshot loaded = EraSaveSerializer.Load(serialized);
        Assert.Equal(987654321L, loaded.Header.ScriptUniqueCode);
        Assert.Equal(204L, loaded.Header.ScriptVersion);
        Assert.Equal("Day 12 - Forest Camp", loaded.Header.SaveDataText);

        EraCharacterSaveData loadedChara = Assert.Single(loaded.Characters);
        Assert.Equal(1L, loadedChara.No);
        Assert.Equal(1L, loadedChara.IsAssi);
        Assert.Equal("アリス", loadedChara.Name);
        Assert.Equal("アリスちゃん", loadedChara.CallName);
        Assert.Equal("少女", loadedChara.NickName);
        Assert.Equal("マスター", loadedChara.MasterName);
        Assert.Equal(1500L, loadedChara.BuiltinVariables["BASE"].AsIntArray()[0]);
        Assert.Equal(999L, loadedChara.UserVariables["CUSTOM_CHARA_SCORE"].AsInt());

        Assert.Equal(12L, loaded.Variables["DAY"].AsInt());
        long[] loadedFlag = loaded.Variables["FLAG"].AsIntArray();
        Assert.Equal(200, loadedFlag.Length);
        Assert.Equal(5L, loadedFlag[0]);
        Assert.Equal(1500L, loadedFlag[1]);
        Assert.Equal(0L, loadedFlag[25]);
        Assert.Equal(-123456L, loadedFlag[50]);
        Assert.Equal(9_876_543_210_123L, loadedFlag[120]);

        long[,] loaded2d = loaded.Variables["DA"].AsIntArray2D();
        Assert.Equal(777L, loaded2d[2, 3]);
        Assert.Equal(-42L, loaded2d[5, 0]);
        Assert.Equal(0L, loaded2d[0, 0]);

        long[,,] loaded3d = loaded.Variables["TA"].AsIntArray3D();
        Assert.Equal(314159L, loaded3d[2, 1, 2]);
        Assert.Equal(0L, loaded3d[0, 0, 0]);

        string[] loadedSaveStr = loaded.Variables["SAVESTR"].AsStrArray();
        Assert.Equal("Chapter 1", loadedSaveStr[0]);
        Assert.Equal(string.Empty, loadedSaveStr[3]);
        Assert.Equal("セーブ文字列\n改行付き", loadedSaveStr[7]);

        string[,] loadedStr2d = loaded.Variables["STR_2D"].AsStrArray2D();
        Assert.Equal(3, loadedStr2d.GetLength(0));
        Assert.Equal(2, loadedStr2d.GetLength(1));
        Assert.Equal("Row0Col1", loadedStr2d[0, 1]);
        Assert.Equal("二行目\n改行", loadedStr2d[2, 0]);
        Assert.Equal(string.Empty, loadedStr2d[1, 1]);

        string[,,] loadedStr3d = loaded.Variables["STR_3D"].AsStrArray3D();
        Assert.Equal(2, loadedStr3d.GetLength(0));
        Assert.Equal(2, loadedStr3d.GetLength(1));
        Assert.Equal(2, loadedStr3d.GetLength(2));
        Assert.Equal("CubeLeaf", loadedStr3d[1, 0, 1]);
        Assert.Equal(string.Empty, loadedStr3d[0, 0, 0]);

        Dictionary<string, string> loadedMap = loaded.VarExtVariables["QUEST_MAP"].AsMap();
        Assert.Equal("done", loadedMap["q1"]);
        Assert.Equal("active", loadedMap["q2"]);
        Assert.Equal("<root><node id=\"1\">ok</node></root>", loaded.VarExtVariables["DIALOG_XML"].AsXml());

        EraDataTableSnapshot loadedDt = loaded.VarExtVariables["ITEMS_DT"].AsDataTable();
        Assert.Equal(2, loadedDt.Columns.Count);
        Assert.Equal(2, loadedDt.Rows.Count);
        Assert.Equal(1L, loadedDt.Rows[0][0]);
        Assert.Equal("Sword", loadedDt.Rows[0][1]);
        Assert.Null(loadedDt.Rows[1][1]);
    }

    [Fact]
    public void EraSaveSerializer_TextGlobalSave_OmitsSaveDataTextAndRoundtripsAllExtendedTypes()
    {
        long[,,] cube = new long[2, 2, 2];
        cube[1, 1, 0] = -888;
        string[,] grid = new string[2, 2] { { "alpha", "" }, { "", "beta\nline2" } };
        string[,,] strCube = new string[2, 1, 2] { { { "", "deep" } }, { { "leaf", "" } } };
        var dt = new EraDataTableSnapshot
        {
            Columns =
            [
                new EraDataColumnDefinition("Key", "Int32"),
                new EraDataColumnDefinition("Label", "String"),
            ],
            Rows =
            [
                [10L, "GlobalItem"],
                [20L, null],
            ],
        };

        var globalSnapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1001L, 50L, "IGNORED_IN_EMUERA_GLOBAL", EraSaveFileType.Global),
            Variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["GLOBAL"] = EraSaveValue.FromIntArray([10L, 0L, 0L, 99L]),
                ["GLOBALS"] = EraSaveValue.FromStrArray(["UNLOCKED", string.Empty, "TRUE_END"]),
                ["G_CUBE"] = EraSaveValue.FromIntArray3D(cube),
                ["G_STR2D"] = EraSaveValue.FromStrArray2D(grid),
                ["G_STR3D"] = EraSaveValue.FromStrArray3D(strCube),
            },
            VarExtVariables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["GLOBAL_MAP"] = EraSaveValue.FromMap(new Dictionary<string, string> { ["k"] = "v" }),
                ["GLOBAL_XML"] = EraSaveValue.FromXml("<cfg ok=\"1\" />"),
                ["GLOBAL_DT"] = EraSaveValue.FromDataTable(dt),
            },
        };

        byte[] bytes = EraSaveSerializer.Save(globalSnapshot, EraSaveFormat.Text);
        string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        string[] lines = text.Split("\r\n");

        // EmuEra global.sav omits SaveDataText: line 0 = code, line 1 = version, line 2 = GLOBAL[0]
        Assert.Equal("1001", lines[0]);
        Assert.Equal("50", lines[1]);
        Assert.Equal("10", lines[2]);
        Assert.DoesNotContain("IGNORED_IN_EMUERA_GLOBAL", text);

        EraSaveHeader peeked = EraSaveSerializer.PeekHeader(bytes);
        Assert.Equal(EraSaveFileType.Global, peeked.FileType);
        Assert.Equal(1001L, peeked.ScriptUniqueCode);
        Assert.Equal(50L, peeked.ScriptVersion);
        Assert.Equal(string.Empty, peeked.SaveDataText);

        EraSaveSnapshot loaded = EraSaveSerializer.Load(bytes);
        Assert.Equal(EraSaveFileType.Global, loaded.Header.FileType);
        Assert.Equal(string.Empty, loaded.Header.SaveDataText);
        Assert.Equal(99L, loaded.Variables["GLOBAL"].AsIntArray()[3]);
        Assert.Equal("TRUE_END", loaded.Variables["GLOBALS"].AsStrArray()[2]);
        Assert.Equal(-888L, loaded.Variables["G_CUBE"].AsIntArray3D()[1, 1, 0]);
        Assert.Equal("beta\nline2", loaded.Variables["G_STR2D"].AsStrArray2D()[1, 1]);
        Assert.Equal("deep", loaded.Variables["G_STR3D"].AsStrArray3D()[0, 0, 1]);
        Assert.Equal("v", loaded.VarExtVariables["GLOBAL_MAP"].AsMap()["k"]);
        Assert.Equal("<cfg ok=\"1\" />", loaded.VarExtVariables["GLOBAL_XML"].AsXml());
        EraDataTableSnapshot loadedDt = loaded.VarExtVariables["GLOBAL_DT"].AsDataTable();
        Assert.Equal(2, loadedDt.Rows.Count);
        Assert.Equal(10L, loadedDt.Rows[0][0]);
        Assert.Equal("GlobalItem", loadedDt.Rows[0][1]);
        Assert.Null(loadedDt.Rows[1][1]);
    }

    [Fact]
    public void EraSaveSerializer_TextNormalSave_MatchesEmuEraDataStreamStructure()
    {
        var chara = new EraCharacterSaveData
        {
            No = 7,
            IsAssi = 1,
            Name = "Reimu",
            CallName = "Reimu-san",
            NickName = "Shrine Maiden",
            MasterName = "Player",
        };
        chara.BuiltinVariables["BASE"] = EraSaveValue.FromIntArray([1000L, 500L]);

        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(12345L, 678L, "Day 1 - Shrine", EraSaveFileType.Normal),
            Characters = [chara],
            Variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["DAY"] = EraSaveValue.FromIntArray([3L]),
                ["SAVESTR"] = EraSaveValue.FromStrArray(["Memo"]),
            },
        };

        byte[] bytes = EraSaveSerializer.Save(snap, EraSaveFormat.Text);
        string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        string[] lines = text.Split("\r\n");

        // Header + chara count + 4-line character header (NO, NAME, CALLNAME, ISASSI)
        Assert.Equal("12345", lines[0]);
        Assert.Equal("678", lines[1]);
        Assert.Equal("Day 1 - Shrine", lines[2]);
        Assert.Equal("1", lines[3]);
        Assert.Equal("7", lines[4]);
        Assert.Equal("Reimu", lines[5]);
        Assert.Equal("Reimu-san", lines[6]);
        Assert.Equal("1", lines[7]);
        // Classic sequential BASE array immediately follows 4-line character header
        Assert.Equal("1000", lines[8]);
        Assert.Equal("500", lines[9]);
        Assert.Equal(EraSaveSerializer.Finisher, lines[10]);

        int emuStartIdx = Array.IndexOf(lines, EraSaveSerializer.Emu1808Start);
        Assert.True(emuStartIdx > 10);
        // No __EMU_SEPARATOR__ before __EMUERA_1808_STRAT__
        Assert.DoesNotContain(EraSaveSerializer.EmuSeparator, lines[..emuStartIdx]);
    }

    [Fact]
    public void EraSaveSerializer_LoadsAuthenticEmuEraTextNormalAndGlobalFixtures()
    {
        // 1. Authentic EmuEra 1808 text normal save (Shift-JIS encoded)
        var sbNormal = new StringBuilder();
        sbNormal.AppendLine("7153");
        sbNormal.AppendLine("800");
        sbNormal.AppendLine("2026/12/25 10:00 霧の湖");
        sbNormal.AppendLine("1");       // CharaCount
        sbNormal.AppendLine("1");       // NO
        sbNormal.AppendLine("チルノ");  // NAME
        sbNormal.AppendLine("あたい");  // CALLNAME
        sbNormal.AppendLine("0");       // ISASSI
        // Classic character arrays: BASE has [1500, 800], remaining 11 empty
        sbNormal.AppendLine("1500");
        sbNormal.AppendLine("800");
        sbNormal.AppendLine("__FINISHED");
        for (int i = 0; i < 11; i++)
        {
            sbNormal.AppendLine("__FINISHED");
        }

        // Classic global arrays: DAY=[9], MONEY=[2500], remaining 18 int arrays empty, SAVESTR=["記録A"]
        sbNormal.AppendLine("9");
        sbNormal.AppendLine("__FINISHED");
        sbNormal.AppendLine("2500");
        sbNormal.AppendLine("__FINISHED");
        for (int i = 0; i < 18; i++)
        {
            sbNormal.AppendLine("__FINISHED");
        }

        sbNormal.AppendLine("記録A");
        sbNormal.AppendLine("__FINISHED");
        sbNormal.AppendLine("__EMUERA_1808_STRAT__");
        // Character 0 extended: NICKNAME, MASTERNAME, CSTR, CDFLAG
        sbNormal.AppendLine("NICKNAME:氷の妖精");
        sbNormal.AppendLine("MASTERNAME:ご主人様");
        sbNormal.AppendLine("__EMU_SEPARATOR__");
        sbNormal.AppendLine("CSTR");
        sbNormal.AppendLine("最強");
        sbNormal.AppendLine("__FINISHED");
        sbNormal.AppendLine("CDFLAG");
        sbNormal.AppendLine("1,2");
        sbNormal.AppendLine("3,4");
        sbNormal.AppendLine("__FINISHED");
        sbNormal.AppendLine("__FINISHED");
        // Global extended variables
        sbNormal.AppendLine("USER_INT:42");
        sbNormal.AppendLine("__EMU_SEPARATOR__");
        sbNormal.AppendLine("USER_STR:hello");
        sbNormal.AppendLine("__FINISHED");

        byte[] sjisBytes = Encoding.GetEncoding(932).GetBytes(sbNormal.ToString());
        EraSaveHeader normalHeader = EraSaveSerializer.PeekHeader(sjisBytes);
        Assert.Equal(EraSaveFileType.Normal, normalHeader.FileType);
        Assert.Equal(7153L, normalHeader.ScriptUniqueCode);
        Assert.Equal(800L, normalHeader.ScriptVersion);
        Assert.Equal("2026/12/25 10:00 霧の湖", normalHeader.SaveDataText);

        EraSaveSnapshot normalLoaded = EraSaveSerializer.Load(sjisBytes);
        EraCharacterSaveData c = Assert.Single(normalLoaded.Characters);
        Assert.Equal(1L, c.No);
        Assert.Equal("チルノ", c.Name);
        Assert.Equal("あたい", c.CallName);
        Assert.Equal("氷の妖精", c.NickName);
        Assert.Equal("ご主人様", c.MasterName);
        Assert.Equal([1500L, 800L], c.BuiltinVariables["BASE"].AsIntArray());
        Assert.Equal(["最強"], c.BuiltinVariables["CSTR"].AsStrArray());
        Assert.Equal(4L, c.BuiltinVariables["CDFLAG"].AsIntArray2D()[1, 1]);
        Assert.Equal([9L], normalLoaded.Variables["DAY"].AsIntArray());
        Assert.Equal([2500L], normalLoaded.Variables["MONEY"].AsIntArray());
        Assert.Equal(["記録A"], normalLoaded.Variables["SAVESTR"].AsStrArray());
        Assert.Equal(42L, normalLoaded.Variables["USER_INT"].AsInt());
        Assert.Equal("hello", normalLoaded.Variables["USER_STR"].AsStr());

        // 2. Authentic EmuEra global.sav (pre-1808 classic without __EMUERA_1808_STRAT__)
        string classicGlobalText = "7153\r\n800\r\n0\r\n0\r\n16\r\n1\r\n__FINISHED\r\nUNLOCKED\r\n\r\nTRUE_END\r\n__FINISHED\r\n";
        byte[] classicGlobalBytes = Encoding.UTF8.GetBytes(classicGlobalText);
        EraSaveHeader globalHeader = EraSaveSerializer.PeekHeader(classicGlobalBytes);
        Assert.Equal(EraSaveFileType.Global, globalHeader.FileType);
        Assert.Equal(7153L, globalHeader.ScriptUniqueCode);
        Assert.Equal(800L, globalHeader.ScriptVersion);
        Assert.Equal(string.Empty, globalHeader.SaveDataText);

        EraSaveSnapshot globalLoaded = EraSaveSerializer.Load(classicGlobalBytes);
        Assert.Equal(EraSaveFileType.Global, globalLoaded.Header.FileType);
        Assert.Equal([0L, 0L, 16L, 1L], globalLoaded.Variables["GLOBAL"].AsIntArray());
        Assert.Equal(["UNLOCKED", string.Empty, "TRUE_END"], globalLoaded.Variables["GLOBALS"].AsStrArray());
    }

    [Fact]
    public void EraSaveSerializer_LoadsLegacyHyperaTextFixturesViaFallbackParser()
    {
        string legacyNormal =
            "42\r\n" +
            "10\r\n" +
            "Legacy Save\r\n" +
            "1\r\n" +
            "5\r\n" +
            "LegacyName\r\n" +
            "LegacyCall\r\n" +
            "LegacyNick\r\n" +
            "LegacyMaster\r\n" +
            "1\r\n" +
            "IA:BASE:2\r\n0:100\r\n1:200\r\n__FINISHED\r\n" +
            "__EMU_SEPARATOR__\r\n" +
            "I:UVAL:77\r\n" +
            "__FINISHED\r\n" +
            "__EMUERA_1808_STRAT__\r\n" +
            "I:DAY:15\r\n" +
            "__EMU_SEPARATOR__\r\n" +
            "__FINISHED\r\n";

        byte[] legacyNormalBytes = Encoding.UTF8.GetBytes(legacyNormal);
        EraSaveHeader header = EraSaveSerializer.PeekHeader(legacyNormalBytes);
        Assert.Equal(EraSaveFileType.Normal, header.FileType);
        Assert.Equal("Legacy Save", header.SaveDataText);

        EraSaveSnapshot snap = EraSaveSerializer.Load(legacyNormalBytes);
        EraCharacterSaveData chara = Assert.Single(snap.Characters);
        Assert.Equal(5L, chara.No);
        Assert.Equal("LegacyName", chara.Name);
        Assert.Equal("LegacyNick", chara.NickName);
        Assert.Equal("LegacyMaster", chara.MasterName);
        Assert.Equal(1L, chara.IsAssi);
        Assert.Equal(200L, chara.BuiltinVariables["BASE"].AsIntArray()[1]);
        Assert.Equal(77L, chara.UserVariables["UVAL"].AsInt());
        Assert.Equal(15L, snap.Variables["DAY"].AsInt());

        string legacyGlobal =
            "42\r\n" +
            "10\r\n" +
            "LEGACY_GLOBAL\r\n" +
            "__EMUERA_1808_STRAT__\r\n" +
            "IA:GLOBAL:2\r\n1:99\r\n__FINISHED\r\n" +
            "__EMU_SEPARATOR__\r\n" +
            "__FINISHED\r\n";

        byte[] legacyGlobalBytes = Encoding.UTF8.GetBytes(legacyGlobal);
        EraSaveHeader gHeader = EraSaveSerializer.PeekHeader(legacyGlobalBytes);
        Assert.Equal(EraSaveFileType.Global, gHeader.FileType);
        Assert.Equal("LEGACY_GLOBAL", gHeader.SaveDataText);

        EraSaveSnapshot gSnap = EraSaveSerializer.Load(legacyGlobalBytes);
        Assert.Equal(EraSaveFileType.Global, gSnap.Header.FileType);
        Assert.Equal(99L, gSnap.Variables["GLOBAL"].AsIntArray()[1]);
    }

    [Theory]
    [InlineData("IA3:A:1000,1000,1000")]
    [InlineData("IA3:A:-1,2,2")]
    [InlineData("IA3:A:2,2")]
    [InlineData("SA2:A:60000,60000")]
    [InlineData("SA2:A:-1,5")]
    [InlineData("SA2:A:5")]
    [InlineData("SA3:A:1000,1000,1000")]
    [InlineData("SA3:A:1,-2,3")]
    [InlineData("SA3:A:1,2")]
    [InlineData("FA3:A:1000,1000,1000")]
    [InlineData("FA2:A:60000,60000")]
    public void EraSaveSerializer_TextSave_RejectsMalformedOrOversizedMultiDimensionalArrays(string declaration)
    {
        string payload = $"1\r\n1\r\n__FINISHED\r\n__FINISHED\r\n__EMUERA_1808_STRAT__\r\n{declaration}\r\n__FINISHED\r\n__EMU_SEPARATOR__\r\n__FINISHED\r\n";
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        Assert.Throws<InvalidDataException>(() => EraSaveSerializer.Load(bytes));
    }

    [Fact]
    public void EraSaveSerializer_GlobalSaveRoundtrip_WorksInTextAndBinary()
    {
        var globalSnapshot = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(1001L, 50L, "GLOBAL", EraSaveFileType.Global),
            Variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["GLOBAL"] = EraSaveValue.FromIntArray([10L, 0L, 0L, 99L]),
                ["GLOBALS"] = EraSaveValue.FromStrArray(["UNLOCKED", string.Empty, "TRUE_END"]),
            },
        };

        foreach (EraSaveFormat fmt in new[] { EraSaveFormat.Text, EraSaveFormat.Binary, EraSaveFormat.GZipBinary })
        {
            byte[] bytes = EraSaveSerializer.Save(globalSnapshot, fmt);
            EraSaveSnapshot loaded = EraSaveSerializer.Load(bytes);
            Assert.Equal(EraSaveFileType.Global, loaded.Header.FileType);
            Assert.Equal(99L, loaded.Variables["GLOBAL"].AsIntArray()[3]);
            Assert.Equal("TRUE_END", loaded.Variables["GLOBALS"].AsStrArray()[2]);
        }
    }

    [Fact]
    public void EraSaveSerializer_ExactUpstreamEmuera1808GlobalBinary_ByteForByteRoundtrip()
    {
        // Exact 80-byte global.sav produced by upstream Emuera.NET 1824+EM+EE (version 1808, UTF-16LE, raw Int64/Int32)
        byte[] upstreamGlobalSav =
        [
            0x89, 0x45, 0x52, 0x41, 0x0D, 0x0A, 0x1A, 0x0A, // magic: \x89ERA\r\n\x1A\n
            0x10, 0x07, 0x00, 0x00,                         // version = 1808
            0x00, 0x00, 0x00, 0x00,                         // dataCount = 0
            0x01,                                           // fileType = Global (1)
            0xF1, 0x1B, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // uniqueCode = 7153 (raw Int64)
            0x20, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // scriptVersion = 800 (raw Int64)
            0x00,                                           // saveDataText = "" (UTF-16LE len 0)
            0x01, 0x0C,                                     // IntArray, key len 12 bytes ("GLOBAL" UTF-16LE)
            0x47, 0x00, 0x4C, 0x00, 0x4F, 0x00, 0x42, 0x00, 0x41, 0x00, 0x4C, 0x00,
            0xD0, 0x07, 0x00, 0x00,                         // length = 2000 (raw Int32)
            0xF0, 0x02, 0x10, 0x01, 0xFF,                   // Zero(2), 16, 1, EoD
            0x11, 0x0E,                                     // StrArray, key len 14 bytes ("GLOBALS" UTF-16LE)
            0x47, 0x00, 0x4C, 0x00, 0x4F, 0x00, 0x42, 0x00, 0x41, 0x00, 0x4C, 0x00, 0x53, 0x00,
            0x64, 0x00, 0x00, 0x00,                         // length = 100 (raw Int32)
            0xFF,                                           // EoD
            0xFF,                                           // EndOfFile (variables)
            0xFF,                                           // EndOfFile (VarExt)
        ];

        EraSaveHeader peeked = EraSaveSerializer.PeekHeader(upstreamGlobalSav);
        Assert.Equal(EraSaveFormat.Binary, peeked.Format);
        Assert.Equal(1808u, peeked.BinaryVersion);
        Assert.Equal(EraSaveFileType.Global, peeked.FileType);
        Assert.Equal(7153L, peeked.ScriptUniqueCode);
        Assert.Equal(800L, peeked.ScriptVersion);
        Assert.Equal(string.Empty, peeked.SaveDataText);

        EraSaveSnapshot loaded = EraSaveSerializer.Load(upstreamGlobalSav);
        long[] global = loaded.Variables["GLOBAL"].AsIntArray();
        Assert.Equal(2000, global.Length);
        Assert.Equal(0L, global[0]);
        Assert.Equal(0L, global[1]);
        Assert.Equal(16L, global[2]);
        Assert.Equal(1L, global[3]);
        Assert.Equal(100, loaded.Variables["GLOBALS"].AsStrArray().Length);

        byte[] reserialized = EraSaveSerializer.Save(loaded, EraSaveFormat.Binary);
        Assert.Equal(upstreamGlobalSav, reserialized);
    }

    [Fact]
    public void EraSaveSerializer_GZipBinary_WritesUncompressedOuterHeaderBeforeGZipAndSkipsExtraDataCount()
    {
        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(7153L, 900L, "圧縮テスト", EraSaveFileType.Normal),
            Variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["DAY"] = EraSaveValue.FromInt(42),
                ["SAVESTR"] = EraSaveValue.FromStrArray(["Hello", string.Empty, "世界"]),
            },
        };

        byte[] gzipBytes = EraSaveSerializer.Save(snap, EraSaveFormat.GZipBinary);

        // Bytes 0..15 MUST be uncompressed: ZipHeaderMagic + version(1808) + dataCount(0)
        Assert.Equal(EraSaveSerializer.ZipHeaderMagic, BinaryPrimitives.ReadUInt64LittleEndian(gzipBytes.AsSpan(0, 8)));
        Assert.Equal(1808u, BinaryPrimitives.ReadUInt32LittleEndian(gzipBytes.AsSpan(8, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(gzipBytes.AsSpan(12, 4)));
        // Bytes 16..17 MUST be GZip header (0x1F, 0x8B)
        Assert.Equal((byte)0x1F, gzipBytes[16]);
        Assert.Equal((byte)0x8B, gzipBytes[17]);

        // Also verify non-zero dataCount reserved header words are skipped before GZip payload
        byte[] withExtraHeader = new byte[gzipBytes.Length + 8];
        gzipBytes.AsSpan(0, 12).CopyTo(withExtraHeader.AsSpan(0, 12));
        BinaryPrimitives.WriteUInt32LittleEndian(withExtraHeader.AsSpan(12, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(withExtraHeader.AsSpan(16, 4), 0x11223344u);
        BinaryPrimitives.WriteUInt32LittleEndian(withExtraHeader.AsSpan(20, 4), 0x55667788u);
        gzipBytes.AsSpan(16).CopyTo(withExtraHeader.AsSpan(24));

        EraSaveSnapshot loaded = EraSaveSerializer.Load(withExtraHeader);
        Assert.Equal(7153L, loaded.Header.ScriptUniqueCode);
        Assert.Equal(900L, loaded.Header.ScriptVersion);
        Assert.Equal("圧縮テスト", loaded.Header.SaveDataText);
        Assert.Equal(42L, loaded.Variables["DAY"].AsInt());
        Assert.Equal("世界", loaded.Variables["SAVESTR"].AsStrArray()[2]);
    }

    [Fact]
    public void BytecodeSerializer_CompilerOptions_RoundTripsIncludeDotDirsAndFunctionNotFoundWarning_WireCompatible()
    {
        static BytecodeModule CreateModule(CompilerOptions options) => new()
        {
            Header = BytecodeModuleHeader.Create(0, 0, 0, 0, 0),
            CompilerOptions = options,
            ReplaceConfig = ReplaceConfiguration.Default,
            Instructions = [],
            IntConstants = [],
            StringConstants = [],
            Functions = [],
            EventGroups = [],
            StaticVariables = [],
            SourceMap = new SourceMapBuilder().Build(),
        };

        static int SkipVarUInt32Count(ReadOnlySpan<byte> data, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                while ((data[offset++] & 0x80) != 0)
                {
                }
            }

            return offset;
        }

        byte[] defaultBytes = BytecodeSerializer.Serialize(CreateModule(CompilerOptions.Default));
        int compilerOptsOffset = SkipVarUInt32Count(defaultBytes, BytecodeModuleHeader.SizeInBytes + sizeof(uint), 6);
        uint defaultFlags = BinaryPrimitives.ReadUInt32LittleEndian(defaultBytes.AsSpan(compilerOptsOffset, 4));
        // Bits 29..31 must be zero for default options to preserve compact wire compatibility in HEB v4 binaries.
        Assert.Equal(0u, defaultFlags & 0xE000_0000u);

        foreach (bool includeDotDirs in new[] { false, true })
        {
            foreach (DisplayWarningFlag warningFlag in Enum.GetValues<DisplayWarningFlag>())
            {
                CompilerOptions opts = CompilerOptions.Default with
                {
                    IncludeDotDirectories = includeDotDirs,
                    FunctionNotFoundWarning = warningFlag,
                };
                byte[] bytes = BytecodeSerializer.Serialize(CreateModule(opts));
                Assert.Equal(defaultBytes.Length, bytes.Length);

                BytecodeModule roundTripped = BytecodeSerializer.Deserialize(bytes);
                Assert.Equal(includeDotDirs, roundTripped.CompilerOptions.IncludeDotDirectories);
                Assert.Equal(warningFlag, roundTripped.CompilerOptions.FunctionNotFoundWarning);
                Assert.Equal(opts, roundTripped.CompilerOptions);
            }
        }
    }
}
