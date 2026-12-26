using System.Globalization;
using System.Text;

namespace Hypera.Persistence;

public static partial class EraSaveSerializer
{
    private enum TextSaveLayout
    {
        EmuEraGlobal,
        LegacyHyperaGlobal,
        EmuEraNormal,
        LegacyHyperaNormal,
    }

    private static readonly string[] ClassicCharaIntArrays =
    [
        "BASE", "MAXBASE", "ABL", "TALENT", "EXP", "MARK",
        "PALAM", "JUEL", "CFLAG", "EQUIP", "RELATION", "STAIN",
    ];

    private static readonly string[] ClassicGlobalIntArrays =
    [
        "DAY", "MONEY", "TIME", "ITEM", "ITEMSALES",
        "FLAG", "TFLAG", "TARGET", "MASTER", "ASSI",
        "ASSIPLAY", "PREVCOM", "NEXTCOM", "LOSEBASE",
        "PALAMLV", "EXPLV", "EJAC", "DOWN", "RESULT", "COUNT",
    ];

    private static readonly HashSet<string> BuiltinCharaVariableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BASE", "MAXBASE", "ABL", "TALENT", "EXP", "MARK",
        "PALAM", "SOURCE", "EX", "CFLAG", "JUEL", "RELATION",
        "EQUIP", "TEQUIP", "STAIN", "GOTJUEL", "NOWEX",
        "DOWNBASE", "CUP", "CDOWN", "TCVAR", "CSTR", "CDFLAG",
    };

    private static void SaveText(EraSaveSnapshot snapshot, Stream output)
    {
        using var w = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        w.NewLine = "\r\n";

        w.WriteLine(snapshot.Header.ScriptUniqueCode.ToString(CultureInfo.InvariantCulture));
        w.WriteLine(snapshot.Header.ScriptVersion.ToString(CultureInfo.InvariantCulture));

        if (snapshot.Header.FileType == EraSaveFileType.Global)
        {
            // EmuEra global.sav omits SaveDataText and starts with classic GLOBAL / GLOBALS arrays.
            WriteClassicIntArray(w, TryGetClassicIntArray(snapshot.Variables, "GLOBAL"));
            WriteClassicStrArray(w, TryGetClassicStrArray(snapshot.Variables, "GLOBALS"));

            w.WriteLine(Emu1808Start);
            WriteTextExtendedVariables(w, snapshot.Variables);
            w.WriteLine(EmuSeparator);
            WriteTextExtendedVariables(w, snapshot.VarExtVariables);
            w.WriteLine(Finisher);
            w.Flush();
            return;
        }

        // EmuEra normal save: 3-line header + character count + classic 4-line chara headers & sequential arrays.
        w.WriteLine(EscapeTextLine(snapshot.Header.SaveDataText));
        w.WriteLine(snapshot.Characters.Count.ToString(CultureInfo.InvariantCulture));

        foreach (EraCharacterSaveData chara in snapshot.Characters)
        {
            w.WriteLine(chara.No.ToString(CultureInfo.InvariantCulture));
            w.WriteLine(EscapeTextLine(chara.Name));
            w.WriteLine(EscapeTextLine(chara.CallName));
            w.WriteLine(chara.IsAssi.ToString(CultureInfo.InvariantCulture));

            foreach (string arrName in ClassicCharaIntArrays)
            {
                WriteClassicIntArray(w, TryGetClassicIntArray(chara.BuiltinVariables, arrName));
            }
        }

        foreach (string arrName in ClassicGlobalIntArrays)
        {
            WriteClassicIntArray(w, TryGetClassicIntArray(snapshot.Variables, arrName));
        }

        WriteClassicStrArray(w, TryGetClassicStrArray(snapshot.Variables, "SAVESTR"));

        w.WriteLine(Emu1808Start);

        foreach (EraCharacterSaveData chara in snapshot.Characters)
        {
            if (!string.IsNullOrEmpty(chara.NickName))
            {
                w.WriteLine($"S:NICKNAME:{EscapeTextLine(chara.NickName)}");
            }

            if (!string.IsNullOrEmpty(chara.MasterName))
            {
                w.WriteLine($"S:MASTERNAME:{EscapeTextLine(chara.MasterName)}");
            }

            WriteTextExtendedVariables(w, chara.BuiltinVariables);
            w.WriteLine(EmuSeparator);
            WriteTextExtendedVariables(w, chara.UserVariables);
            w.WriteLine(Finisher);
        }

        WriteTextExtendedVariables(w, snapshot.Variables);
        w.WriteLine(EmuSeparator);
        WriteTextExtendedVariables(w, snapshot.VarExtVariables);
        w.WriteLine(Finisher);
        w.Flush();
    }

    private static EraSaveHeader PeekTextHeader(string text)
    {
        using var sr = new StringReader(text);
        long code = ReadLineLong(sr);
        long version = ReadLineLong(sr);
        string? line3 = sr.ReadLine();

        TextSaveLayout layout = DetectTextSaveLayout(text);
        return layout switch
        {
            TextSaveLayout.EmuEraGlobal => new EraSaveHeader(
                code, version, string.Empty, EraSaveFileType.Global, CurrentBinaryVersion, EraSaveFormat.Text),
            TextSaveLayout.LegacyHyperaGlobal => new EraSaveHeader(
                code, version, UnescapeTextLine(line3 ?? string.Empty), EraSaveFileType.Global, CurrentBinaryVersion, EraSaveFormat.Text),
            _ => new EraSaveHeader(
                code, version, UnescapeTextLine(line3 ?? string.Empty), EraSaveFileType.Normal, CurrentBinaryVersion, EraSaveFormat.Text),
        };
    }

    private static EraSaveSnapshot LoadText(string text, SaveArrayLimits limits)
    {
        TextSaveLayout layout = DetectTextSaveLayout(text);
        return layout switch
        {
            TextSaveLayout.EmuEraGlobal => LoadEmuEraGlobalText(text, limits),
            TextSaveLayout.EmuEraNormal => LoadEmuEraNormalText(text, limits),
            TextSaveLayout.LegacyHyperaGlobal => LoadLegacyHyperaText(text, limits, isGlobal: true),
            TextSaveLayout.LegacyHyperaNormal => LoadLegacyHyperaText(text, limits, isGlobal: false),
            _ => throw CutShort(),
        };
    }

    private static TextSaveLayout DetectTextSaveLayout(string text)
    {
        using var sr = new StringReader(text);
        if (sr.ReadLine() is null || sr.ReadLine() is null)
        {
            return TextSaveLayout.EmuEraNormal;
        }

        string? line3 = sr.ReadLine();
        if (line3 is null)
        {
            return TextSaveLayout.EmuEraNormal;
        }

        // EmuEra global.sav with all-zero GLOBAL array starts line 3 with __FINISHED.
        if (line3 == Finisher)
        {
            return TextSaveLayout.EmuEraGlobal;
        }

        string? line4 = sr.ReadLine();
        if (line4 is null)
        {
            return TextSaveLayout.EmuEraNormal;
        }

        // Legacy Hypera global text save places an EmuEra start marker directly on line 4.
        if (IsEmueraStartMarker(line4))
        {
            return TextSaveLayout.LegacyHyperaGlobal;
        }

        // Check for EmuEra global.sav with non-empty GLOBAL array:
        // [int lines...] __FINISHED [string lines...] __FINISHED (EOF or EmuStartMarker).
        if (long.TryParse(line3.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _) &&
            LooksLikeEmuEraGlobalAfterLine3(line4, sr))
        {
            return TextSaveLayout.EmuEraGlobal;
        }

        // Normal save: distinguish Legacy Hypera vs EmuEra EraDataStream.
        using var srNormal = new StringReader(text);
        srNormal.ReadLine();
        srNormal.ReadLine();
        srNormal.ReadLine();
        string? charaCountLine = srNormal.ReadLine();
        if (charaCountLine is not null &&
            long.TryParse(charaCountLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long charaCount) &&
            charaCount >= 0)
        {
            string? line5 = srNormal.ReadLine();
            if (charaCount == 0 && line5 is not null && IsEmueraStartMarker(line5))
            {
                return TextSaveLayout.LegacyHyperaNormal;
            }

            string? scan = line5;
            while (scan is not null)
            {
                if (IsEmueraStartMarker(scan))
                {
                    break;
                }

                if (scan == EmuSeparator)
                {
                    return TextSaveLayout.LegacyHyperaNormal;
                }

                scan = srNormal.ReadLine();
            }
        }

        return TextSaveLayout.EmuEraNormal;
    }

    private static bool LooksLikeEmuEraGlobalAfterLine3(string line4, StringReader sr)
    {
        // Consume the rest of the first __FINISHED block (must all be integers).
        string? cur = line4;
        while (cur is not null && cur != Finisher)
        {
            if (!long.TryParse(cur.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }

            cur = sr.ReadLine();
        }

        if (cur != Finisher)
        {
            return false;
        }

        // Consume the second __FINISHED block (GLOBALS string array).
        while ((cur = sr.ReadLine()) is not null && cur != Finisher)
        {
            if (IsEmueraStartMarker(cur) || cur == EmuSeparator)
            {
                return false;
            }
        }

        if (cur != Finisher)
        {
            return false;
        }

        string? afterGlobals = sr.ReadLine();
        return afterGlobals is null || IsEmueraStartMarker(afterGlobals);
    }

    private static EraSaveSnapshot LoadEmuEraGlobalText(string text, SaveArrayLimits limits)
    {
        using var sr = new SaveTextReader(text, limits);
        long uniqueCode = ReadRequiredLineLong(sr);
        long scriptVersion = ReadRequiredLineLong(sr);

        var variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        var varExt = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);

        long[] classicGlobal = ReadClassicIntArray(sr);
        if (classicGlobal.Length > 0)
        {
            variables["GLOBAL"] = EraSaveValue.FromIntArray(classicGlobal);
        }

        string[] classicGlobals = ReadClassicStrArray(sr);
        if (classicGlobals.Length > 0)
        {
            variables["GLOBALS"] = EraSaveValue.FromStrArray(classicGlobals);
        }

        string? marker = sr.ReadLine();
        if (marker is not null)
        {
            if (!IsEmueraStartMarker(marker))
            {
                throw CutShort();
            }

            if (ReadTextExtendedSection(sr, variables, stopOnSeparator: true, varExt: varExt))
            {
                ReadTextExtendedSection(sr, variables, stopOnSeparator: false, varExt: varExt);
            }
        }

        return new EraSaveSnapshot
        {
            Header = new EraSaveHeader(uniqueCode, scriptVersion, string.Empty, EraSaveFileType.Global, CurrentBinaryVersion, EraSaveFormat.Text),
            Characters = [],
            Variables = variables,
            VarExtVariables = varExt,
        };
    }

    private static EraSaveSnapshot LoadEmuEraNormalText(string text, SaveArrayLimits limits)
    {
        using var sr = new SaveTextReader(text, limits);
        long uniqueCode = ReadRequiredLineLong(sr);
        long scriptVersion = ReadRequiredLineLong(sr);
        string saveTextLine = sr.ReadLine() ?? throw CutShort();
        string saveText = UnescapeTextLine(saveTextLine);

        string charaCountLine = sr.ReadLine() ?? throw CutShort();
        if (!long.TryParse(charaCountLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long charaCount) ||
            charaCount < 0 || charaCount > 1_000_000)
        {
            throw new InvalidDataException($"Invalid character count in save file: {charaCountLine}.");
        }

        var characters = new List<EraCharacterSaveData>((int)Math.Min(charaCount, 1024));
        for (long i = 0; i < charaCount; i++)
        {
            sr.Arrays.BeginCharacter();
            var chara = new EraCharacterSaveData
            {
                No = ReadRequiredLineLong(sr),
                Name = UnescapeTextLine(sr.ReadLine() ?? throw CutShort()),
                CallName = UnescapeTextLine(sr.ReadLine() ?? throw CutShort()),
                IsAssi = ReadRequiredLineLong(sr),
            };

            foreach (string arrName in ClassicCharaIntArrays)
            {
                long[] arr = ReadClassicIntArray(sr);
                if (arr.Length > 0)
                {
                    chara.BuiltinVariables[arrName] = EraSaveValue.FromIntArray(arr);
                }
            }

            characters.Add(chara);
        }

        var variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        var varExt = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);

        bool sawStartMarker = false;
        foreach (string arrName in ClassicGlobalIntArrays)
        {
            if (TryReadClassicIntArrayOrStartMarker(sr, out long[] arr, out bool isMarker))
            {
                if (isMarker)
                {
                    sawStartMarker = true;
                    break;
                }

                if (arr.Length > 0)
                {
                    variables[arrName] = EraSaveValue.FromIntArray(arr);
                }
            }
            else
            {
                throw CutShort();
            }
        }

        if (!sawStartMarker)
        {
            if (TryReadClassicStrArrayOrStartMarker(sr, out string[] saveStrArr, out bool isMarker))
            {
                if (isMarker)
                {
                    sawStartMarker = true;
                }
                else if (saveStrArr.Length > 0)
                {
                    variables["SAVESTR"] = EraSaveValue.FromStrArray(saveStrArr);
                }
            }
            else
            {
                throw CutShort();
            }
        }

        if (!sawStartMarker)
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (IsEmueraStartMarker(line))
                {
                    sawStartMarker = true;
                    break;
                }
            }
        }

        if (!sawStartMarker)
        {
            throw CutShort();
        }

        // Read per-character extended sections after __EMUERA_*_STRAT__
        for (int i = 0; i < characters.Count; i++)
        {
            EraCharacterSaveData chara = characters[i];
            if (ReadTextExtendedSection(sr, chara.BuiltinVariables, stopOnSeparator: true, targetChara: chara))
            {
                ReadTextExtendedSection(sr, chara.UserVariables, stopOnSeparator: false, targetChara: chara);
            }
        }

        // Read non-character extended variables and VarExt sections
        if (ReadTextExtendedSection(sr, variables, stopOnSeparator: true, varExt: varExt))
        {
            ReadTextExtendedSection(sr, variables, stopOnSeparator: false, varExt: varExt);
        }

        return new EraSaveSnapshot
        {
            Header = new EraSaveHeader(uniqueCode, scriptVersion, saveText, EraSaveFileType.Normal, CurrentBinaryVersion, EraSaveFormat.Text),
            Characters = characters,
            Variables = variables,
            VarExtVariables = varExt,
        };
    }

    private static EraSaveSnapshot LoadLegacyHyperaText(string text, SaveArrayLimits limits, bool isGlobal)
    {
        using var sr = new SaveTextReader(text, limits);
        long uniqueCode = ReadLineLong(sr);
        long scriptVersion = ReadLineLong(sr);
        string saveText = UnescapeTextLine(sr.ReadLine() ?? string.Empty);

        string? fourthLine = sr.ReadLine();
        var characters = new List<EraCharacterSaveData>();
        var variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        var varExt = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        EraSaveFileType fileType = EraSaveFileType.Normal;

        if (isGlobal && fourthLine is not null && IsEmueraStartMarker(fourthLine))
        {
            fileType = EraSaveFileType.Global;
            if (ReadTextExtendedSection(sr, variables, stopOnSeparator: true))
            {
                ReadTextExtendedSection(sr, varExt, stopOnSeparator: false);
            }
        }
        else if (fourthLine is not null && long.TryParse(fourthLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long charaCount) && charaCount >= 0)
        {
            for (long i = 0; i < charaCount; i++)
            {
                sr.Arrays.BeginCharacter();
                var chara = new EraCharacterSaveData
                {
                    No = ReadLineLong(sr),
                    Name = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    CallName = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    NickName = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    MasterName = UnescapeTextLine(sr.ReadLine() ?? string.Empty),
                    IsAssi = ReadLineLong(sr),
                };

                if (ReadTextExtendedSection(sr, chara.BuiltinVariables, stopOnSeparator: true))
                {
                    ReadTextExtendedSection(sr, chara.UserVariables, stopOnSeparator: false);
                }

                characters.Add(chara);
            }

            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (IsEmueraStartMarker(line))
                {
                    if (ReadTextExtendedSection(sr, variables, stopOnSeparator: true))
                    {
                        ReadTextExtendedSection(sr, varExt, stopOnSeparator: false);
                    }

                    break;
                }
            }

            if (line is null)
            {
                throw CutShort();
            }
        }
        else
        {
            throw CutShort();
        }

        return new EraSaveSnapshot
        {
            Header = new EraSaveHeader(uniqueCode, scriptVersion, saveText, fileType, CurrentBinaryVersion, EraSaveFormat.Text),
            Characters = characters,
            Variables = variables,
            VarExtVariables = varExt,
        };
    }

    private static bool IsEmueraStartMarker(string line) =>
        line is Emu1808Start or Emu1803Start or Emu1729Start or Emu1708Start or Emu1700Start;

    private static long[]? TryGetClassicIntArray(Dictionary<string, EraSaveValue> vars, string name)
    {
        if (!vars.TryGetValue(name, out EraSaveValue? val))
        {
            return null;
        }

        return val.DataType switch
        {
            EraSaveDataType.IntArray => val.AsIntArray(),
            EraSaveDataType.Int => val.AsInt() == 0 ? null : [val.AsInt()],
            _ => null,
        };
    }

    private static string[]? TryGetClassicStrArray(Dictionary<string, EraSaveValue> vars, string name)
    {
        if (!vars.TryGetValue(name, out EraSaveValue? val))
        {
            return null;
        }

        return val.DataType switch
        {
            EraSaveDataType.StrArray => val.AsStrArray(),
            EraSaveDataType.Str => string.IsNullOrEmpty(val.AsStr()) ? null : [val.AsStr()],
            _ => null,
        };
    }

    private static void WriteClassicIntArray(StreamWriter w, long[]? arr)
    {
        if (arr is not null)
        {
            int count = arr.Length;
            while (count > 0 && arr[count - 1] == 0)
            {
                count--;
            }

            for (int i = 0; i < count; i++)
            {
                w.WriteLine(arr[i].ToString(CultureInfo.InvariantCulture));
            }
        }

        w.WriteLine(Finisher);
    }

    private static void WriteClassicStrArray(StreamWriter w, string[]? arr)
    {
        if (arr is not null)
        {
            int count = arr.Length;
            while (count > 0 && string.IsNullOrEmpty(arr[count - 1]))
            {
                count--;
            }

            for (int i = 0; i < count; i++)
            {
                w.WriteLine(EscapeTextLine(arr[i] ?? string.Empty));
            }
        }

        w.WriteLine(Finisher);
    }

    private static long[] ReadClassicIntArray(SaveTextReader sr)
    {
        if (!TryReadClassicIntArrayOrStartMarker(sr, out long[] arr, out bool isMarker) || isMarker)
        {
            throw CutShort();
        }

        return arr;
    }

    private static bool TryReadClassicIntArrayOrStartMarker(SaveTextReader sr, out long[] result, out bool isStartMarker)
    {
        var list = new List<long>();
        string? line;
        bool first = true;
        while ((line = sr.ReadLine()) is not null)
        {
            if (first && IsEmueraStartMarker(line))
            {
                result = [];
                isStartMarker = true;
                return true;
            }

            first = false;
            if (line == Finisher)
            {
                if (list.Count > 0)
                {
                    sr.Arrays.Claim(list.Count);
                }

                result = list.Count == 0 ? [] : [.. list];
                isStartMarker = false;
                return true;
            }

            if (list.Count >= sr.Arrays.MaxArray)
            {
                throw new InvalidDataException($"Save data declares too large an array: {list.Count + 1}x1x1.");
            }

            if (!long.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
            {
                throw new InvalidDataException($"Invalid integer in classic text save array: '{line}'.");
            }

            list.Add(v);
        }

        result = [];
        isStartMarker = false;
        return false;
    }

    private static string[] ReadClassicStrArray(SaveTextReader sr)
    {
        if (!TryReadClassicStrArrayOrStartMarker(sr, out string[] arr, out bool isMarker) || isMarker)
        {
            throw CutShort();
        }

        return arr;
    }

    private static bool TryReadClassicStrArrayOrStartMarker(SaveTextReader sr, out string[] result, out bool isStartMarker)
    {
        var list = new List<string>();
        string? line;
        bool first = true;
        while ((line = sr.ReadLine()) is not null)
        {
            if (first && IsEmueraStartMarker(line))
            {
                result = [];
                isStartMarker = true;
                return true;
            }

            first = false;
            if (line == Finisher)
            {
                if (list.Count > 0)
                {
                    sr.Arrays.Claim(list.Count);
                }

                result = list.Count == 0 ? [] : [.. list];
                isStartMarker = false;
                return true;
            }

            if (list.Count >= sr.Arrays.MaxArray)
            {
                throw new InvalidDataException($"Save data declares too large an array: {list.Count + 1}x1x1.");
            }

            list.Add(UnescapeTextLine(line));
        }

        result = [];
        isStartMarker = false;
        return false;
    }

    private static void WriteTextExtendedVariables(StreamWriter w, Dictionary<string, EraSaveValue> vars)
    {
        foreach ((string key, EraSaveValue val) in vars)
        {
            switch (val.DataType)
            {
                case EraSaveDataType.Int:
                    w.WriteLine($"I:{key}:{val.AsInt().ToString(CultureInfo.InvariantCulture)}");
                    break;
                case EraSaveDataType.Float:
                    w.WriteLine($"F:{key}:{val.AsFloat().ToString("G17", CultureInfo.InvariantCulture)}");
                    break;
                case EraSaveDataType.Str:
                    w.WriteLine($"S:{key}:{EscapeTextLine(val.AsStr())}");
                    break;
                case EraSaveDataType.IntArray:
                {
                    long[] arr = val.AsIntArray();
                    w.WriteLine($"IA:{key}:{arr.Length}");
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (arr[i] != 0)
                        {
                            w.WriteLine($"{i}:{arr[i].ToString(CultureInfo.InvariantCulture)}");
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.FloatArray:
                {
                    double[] arr = val.AsFloatArray();
                    w.WriteLine($"FA:{key}:{arr.Length}");
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (BitConverter.DoubleToInt64Bits(arr[i]) != 0L)
                        {
                            w.WriteLine($"{i}:{arr[i].ToString("G17", CultureInfo.InvariantCulture)}");
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.StrArray:
                {
                    string[] arr = val.AsStrArray();
                    w.WriteLine($"SA:{key}:{arr.Length}");
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(arr[i]))
                        {
                            w.WriteLine($"{i}:{EscapeTextLine(arr[i])}");
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.IntArray2D:
                {
                    long[,] arr = val.AsIntArray2D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    w.WriteLine($"IA2:{key}:{d0},{d1}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            if (arr[i, j] != 0)
                            {
                                w.WriteLine($"{i},{j}:{arr[i, j].ToString(CultureInfo.InvariantCulture)}");
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.IntArray3D:
                {
                    long[,,] arr = val.AsIntArray3D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    int d2 = arr.GetLength(2);
                    w.WriteLine($"IA3:{key}:{d0},{d1},{d2}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            for (int k = 0; k < d2; k++)
                            {
                                if (arr[i, j, k] != 0)
                                {
                                    w.WriteLine($"{i},{j},{k}:{arr[i, j, k].ToString(CultureInfo.InvariantCulture)}");
                                }
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.FloatArray2D:
                {
                    double[,] arr = val.AsFloatArray2D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    w.WriteLine($"FA2:{key}:{d0},{d1}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            if (BitConverter.DoubleToInt64Bits(arr[i, j]) != 0L)
                            {
                                w.WriteLine($"{i},{j}:{arr[i, j].ToString("G17", CultureInfo.InvariantCulture)}");
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.FloatArray3D:
                {
                    double[,,] arr = val.AsFloatArray3D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    int d2 = arr.GetLength(2);
                    w.WriteLine($"FA3:{key}:{d0},{d1},{d2}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            for (int k = 0; k < d2; k++)
                            {
                                if (BitConverter.DoubleToInt64Bits(arr[i, j, k]) != 0L)
                                {
                                    w.WriteLine($"{i},{j},{k}:{arr[i, j, k].ToString("G17", CultureInfo.InvariantCulture)}");
                                }
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.StrArray2D:
                {
                    string[,] arr = val.AsStrArray2D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    w.WriteLine($"SA2:{key}:{d0},{d1}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            if (!string.IsNullOrEmpty(arr[i, j]))
                            {
                                w.WriteLine($"{i},{j}:{EscapeTextLine(arr[i, j])}");
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.StrArray3D:
                {
                    string[,,] arr = val.AsStrArray3D();
                    int d0 = arr.GetLength(0);
                    int d1 = arr.GetLength(1);
                    int d2 = arr.GetLength(2);
                    w.WriteLine($"SA3:{key}:{d0},{d1},{d2}");
                    for (int i = 0; i < d0; i++)
                    {
                        for (int j = 0; j < d1; j++)
                        {
                            for (int k = 0; k < d2; k++)
                            {
                                if (!string.IsNullOrEmpty(arr[i, j, k]))
                                {
                                    w.WriteLine($"{i},{j},{k}:{EscapeTextLine(arr[i, j, k])}");
                                }
                            }
                        }
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.Map:
                {
                    Dictionary<string, string> map = val.AsMap();
                    w.WriteLine($"MAP:{key}:{map.Count}");
                    foreach ((string mk, string mv) in map)
                    {
                        w.WriteLine($"{EscapeTextLine(mk)}\t{EscapeTextLine(mv)}");
                    }

                    w.WriteLine(Finisher);
                    break;
                }
                case EraSaveDataType.Xml:
                    w.WriteLine($"XML:{key}:{EscapeTextLine(val.AsXml())}");
                    break;
                case EraSaveDataType.DataTable:
                {
                    (string schemaXml, string dataXml) = SerializeDataTableXml(key, val.AsDataTable());
                    w.WriteLine($"DT:{key}:2");
                    w.WriteLine(EscapeTextLine(schemaXml));
                    w.WriteLine(EscapeTextLine(dataXml));
                    w.WriteLine(Finisher);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Reads an extended variable section until <see cref="Finisher"/> (or <see cref="EmuSeparator"/> when
    /// <paramref name="stopOnSeparator"/> is true). Returns true if the section terminated on <see cref="EmuSeparator"/>.
    /// </summary>
    private static bool ReadTextExtendedSection(
        SaveTextReader sr,
        Dictionary<string, EraSaveValue> target,
        bool stopOnSeparator,
        EraCharacterSaveData? targetChara = null,
        Dictionary<string, EraSaveValue>? varExt = null)
    {
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (line == Finisher)
            {
                return false;
            }

            if (line == EmuSeparator)
            {
                if (stopOnSeparator)
                {
                    return true;
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int firstColon = line.IndexOf(':');
            if (firstColon > 0)
            {
                int secondColon = line.IndexOf(':', firstColon + 1);
                if (secondColon > firstColon)
                {
                    string kind = line[..firstColon];
                    if (IsTypedExtendedKind(kind))
                    {
                        string key = line[(firstColon + 1)..secondColon];
                        string rest = line[(secondColon + 1)..];
                        ReadTypedExtendedRecord(sr, kind, key, rest, target, targetChara, varExt);
                        continue;
                    }
                }

                // Authentic EmuEra EraDataStream scalar extended line: "KEY:VALUE"
                string rawKey = line[..firstColon].Trim();
                string rawVal = line[(firstColon + 1)..];
                StoreEmuEraExtendedScalar(rawKey, rawVal, target, targetChara);
                continue;
            }

            // Authentic EmuEra EraDataStream array block: "KEY\n<elements...>\n__FINISHED"
            string blockKey = line.Trim();
            ReadEmuEraExtendedArrayBlock(sr, blockKey, target, targetChara);
        }

        throw CutShort();
    }

    private static bool IsTypedExtendedKind(string kind) => kind is
        "I" or "F" or "S" or
        "IA" or "FA" or "SA" or
        "IA2" or "IA3" or
        "FA2" or "FA3" or
        "SA2" or "SA3" or
        "MAP" or "XML" or "DT";

    private static void ReadTypedExtendedRecord(
        SaveTextReader sr,
        string kind,
        string key,
        string rest,
        Dictionary<string, EraSaveValue> target,
        EraCharacterSaveData? targetChara,
        Dictionary<string, EraSaveValue>? varExt = null)
    {
        switch (kind)
        {
            case "I":
                if (long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
                {
                    target[key] = EraSaveValue.FromInt(iv);
                }

                break;
            case "F":
                if (double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out double fv))
                {
                    target[key] = EraSaveValue.FromFloat(fv);
                }

                break;
            case "S":
            {
                string strVal = UnescapeTextLine(rest);
                if (targetChara is not null && key.Equals("NICKNAME", StringComparison.OrdinalIgnoreCase))
                {
                    targetChara.NickName = strVal;
                }
                else if (targetChara is not null && key.Equals("MASTERNAME", StringComparison.OrdinalIgnoreCase))
                {
                    targetChara.MasterName = strVal;
                }
                else
                {
                    target[key] = EraSaveValue.FromStr(strVal);
                }

                break;
            }
            case "IA":
            {
                int len = ParseSingleDimension(rest, kind);
                sr.Arrays.Claim(len);
                long[] arr = new long[len];
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0 &&
                        int.TryParse(itemLine[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                        long.TryParse(itemLine[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) &&
                        (uint)idx < (uint)arr.Length)
                    {
                        arr[idx] = v;
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromIntArray(arr);
                break;
            }
            case "FA":
            {
                int len = ParseSingleDimension(rest, kind);
                sr.Arrays.Claim(len);
                double[] arr = new double[len];
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0 &&
                        int.TryParse(itemLine[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                        double.TryParse(itemLine[(sep + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                        (uint)idx < (uint)arr.Length)
                    {
                        arr[idx] = v;
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromFloatArray(arr);
                break;
            }
            case "SA":
            {
                int len = ParseSingleDimension(rest, kind);
                sr.Arrays.Claim(len);
                string[] arr = new string[len];
                Array.Fill(arr, string.Empty);
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0 &&
                        int.TryParse(itemLine[..sep], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
                        (uint)idx < (uint)arr.Length)
                    {
                        arr[idx] = UnescapeTextLine(itemLine[(sep + 1)..]);
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromStrArray(arr);
                break;
            }
            case "IA2":
            {
                (int d0, int d1) = ParseTwoDimensions(rest, kind);
                sr.Arrays.Claim(d0, d1);
                long[,] arr = new long[d0, d1];
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0)
                    {
                        string[] coords = itemLine[..sep].Split(',');
                        if (coords.Length == 2 &&
                            int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                            int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                            long.TryParse(itemLine[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) &&
                            (uint)i < (uint)d0 && (uint)j < (uint)d1)
                        {
                            arr[i, j] = v;
                        }
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromIntArray2D(arr);
                break;
            }
            case "IA3":
            {
                (int d0, int d1, int d2) = ParseThreeDimensions(rest, kind);
                sr.Arrays.Claim(d0, d1, d2);
                long[,,] arr = new long[d0, d1, d2];
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0)
                    {
                        string[] coords = itemLine[..sep].Split(',');
                        if (coords.Length == 3 &&
                            int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                            int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                            int.TryParse(coords[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) &&
                            long.TryParse(itemLine[(sep + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) &&
                            (uint)i < (uint)d0 && (uint)j < (uint)d1 && (uint)k < (uint)d2)
                        {
                            arr[i, j, k] = v;
                        }
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromIntArray3D(arr);
                break;
            }
            case "FA2":
            {
                (int d0, int d1) = ParseTwoDimensions(rest, kind);
                sr.Arrays.Claim(d0, d1);
                double[,] arr = new double[d0, d1];
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0)
                    {
                        string[] coords = itemLine[..sep].Split(',');
                        if (coords.Length == 2 &&
                            int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                            int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                            double.TryParse(itemLine[(sep + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                            (uint)i < (uint)d0 && (uint)j < (uint)d1)
                        {
                            arr[i, j] = v;
                        }
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromFloatArray2D(arr);
                break;
            }
            case "FA3":
            {
                (int d0, int d1, int d2) = ParseThreeDimensions(rest, kind);
                sr.Arrays.Claim(d0, d1, d2);
                double[,,] arr = new double[d0, d1, d2];
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0)
                    {
                        string[] coords = itemLine[..sep].Split(',');
                        if (coords.Length == 3 &&
                            int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                            int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                            int.TryParse(coords[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) &&
                            double.TryParse(itemLine[(sep + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) &&
                            (uint)i < (uint)d0 && (uint)j < (uint)d1 && (uint)k < (uint)d2)
                        {
                            arr[i, j, k] = v;
                        }
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromFloatArray3D(arr);
                break;
            }
            case "SA2":
            {
                (int d0, int d1) = ParseTwoDimensions(rest, kind);
                sr.Arrays.Claim(d0, d1);
                string[,] arr = new string[d0, d1];
                for (int a = 0; a < d0; a++)
                {
                    for (int b = 0; b < d1; b++)
                    {
                        arr[a, b] = string.Empty;
                    }
                }

                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0)
                    {
                        string[] coords = itemLine[..sep].Split(',');
                        if (coords.Length == 2 &&
                            int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                            int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                            (uint)i < (uint)d0 && (uint)j < (uint)d1)
                        {
                            arr[i, j] = UnescapeTextLine(itemLine[(sep + 1)..]);
                        }
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromStrArray2D(arr);
                break;
            }
            case "SA3":
            {
                (int d0, int d1, int d2) = ParseThreeDimensions(rest, kind);
                sr.Arrays.Claim(d0, d1, d2);
                string[,,] arr = new string[d0, d1, d2];
                for (int a = 0; a < d0; a++)
                {
                    for (int b = 0; b < d1; b++)
                    {
                        for (int c = 0; c < d2; c++)
                        {
                            arr[a, b, c] = string.Empty;
                        }
                    }
                }

                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int sep = itemLine.IndexOf(':');
                    if (sep > 0)
                    {
                        string[] coords = itemLine[..sep].Split(',');
                        if (coords.Length == 3 &&
                            int.TryParse(coords[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) &&
                            int.TryParse(coords[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) &&
                            int.TryParse(coords[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) &&
                            (uint)i < (uint)d0 && (uint)j < (uint)d1 && (uint)k < (uint)d2)
                        {
                            arr[i, j, k] = UnescapeTextLine(itemLine[(sep + 1)..]);
                        }
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                target[key] = EraSaveValue.FromStrArray3D(arr);
                break;
            }
            case "MAP":
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                string? itemLine;
                while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
                {
                    int tab = itemLine.IndexOf('\t');
                    if (tab >= 0)
                    {
                        map[UnescapeTextLine(itemLine[..tab])] = UnescapeTextLine(itemLine[(tab + 1)..]);
                    }
                }

                if (itemLine is null)
                {
                    throw CutShort();
                }

                (varExt ?? target)[key] = EraSaveValue.FromMap(map);
                break;
            }
            case "XML":
                (varExt ?? target)[key] = EraSaveValue.FromXml(UnescapeTextLine(rest));
                break;
            case "DT":
            {
                string schemaLine = sr.ReadLine() ?? throw CutShort();
                if (schemaLine == Finisher)
                {
                    throw CutShort();
                }

                string dataLine = sr.ReadLine() ?? throw CutShort();
                if (dataLine == Finisher)
                {
                    throw CutShort();
                }

                string endLine = sr.ReadLine() ?? throw CutShort();
                if (endLine != Finisher)
                {
                    throw CutShort();
                }

                (varExt ?? target)[key] = EraSaveValue.FromDataTable(
                    DeserializeDataTableXml(UnescapeTextLine(schemaLine), UnescapeTextLine(dataLine)));
                break;
            }
        }
    }

    private static void StoreEmuEraExtendedScalar(
        string key,
        string value,
        Dictionary<string, EraSaveValue> target,
        EraCharacterSaveData? targetChara)
    {
        if (targetChara is not null)
        {
            if (key.Equals("NICKNAME", StringComparison.OrdinalIgnoreCase))
            {
                targetChara.NickName = UnescapeTextLine(value);
                return;
            }

            if (key.Equals("MASTERNAME", StringComparison.OrdinalIgnoreCase))
            {
                targetChara.MasterName = UnescapeTextLine(value);
                return;
            }
        }

        Dictionary<string, EraSaveValue> dest = ResolveEmuEraTargetDict(key, target, targetChara);
        if (long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
        {
            dest[key] = EraSaveValue.FromInt(iv);
        }
        else
        {
            dest[key] = EraSaveValue.FromStr(UnescapeTextLine(value));
        }
    }

    private static void ReadEmuEraExtendedArrayBlock(
        SaveTextReader sr,
        string key,
        Dictionary<string, EraSaveValue> target,
        EraCharacterSaveData? targetChara)
    {
        var lines = new List<string>();
        string? itemLine;
        while ((itemLine = sr.ReadLine()) is not null && itemLine != Finisher)
        {
            if (lines.Count >= sr.Arrays.MaxArray)
            {
                throw new InvalidDataException($"Save data declares too large an array: {lines.Count + 1}x1x1.");
            }

            lines.Add(itemLine);
        }

        if (itemLine is null)
        {
            throw CutShort();
        }

        Dictionary<string, EraSaveValue> dest = ResolveEmuEraTargetDict(key, target, targetChara);
        if (lines.Count == 0)
        {
            return;
        }

        // Check if every line is a plain integer (1D Int64 array).
        bool allInts = true;
        for (int i = 0; i < lines.Count; i++)
        {
            if (!long.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                allInts = false;
                break;
            }
        }

        if (allInts)
        {
            sr.Arrays.Claim(lines.Count);
            long[] arr = new long[lines.Count];
            for (int i = 0; i < lines.Count; i++)
            {
                arr[i] = long.Parse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
            }

            dest[key] = EraSaveValue.FromIntArray(arr);
            return;
        }

        // Check if rows are comma-separated integers (2D Int64 array, e.g. CDFLAG / DA).
        bool anyComma = false;
        bool allIntRows = true;
        int maxCols = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            string row = lines[i];
            if (row.Length == 0)
            {
                continue;
            }

            if (row.Contains(','))
            {
                anyComma = true;
            }

            string[] parts = row.Split(',');
            if (parts.Length > maxCols)
            {
                maxCols = parts.Length;
            }

            foreach (string p in parts)
            {
                if (!long.TryParse(p.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    allIntRows = false;
                    break;
                }
            }

            if (!allIntRows)
            {
                break;
            }
        }

        if (anyComma && allIntRows && maxCols > 0)
        {
            sr.Arrays.Claim(lines.Count, maxCols);
            long[,] arr2 = new long[lines.Count, maxCols];
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Length == 0)
                {
                    continue;
                }

                string[] parts = lines[i].Split(',');
                for (int j = 0; j < parts.Length; j++)
                {
                    arr2[i, j] = long.Parse(parts[j].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
                }
            }

            dest[key] = EraSaveValue.FromIntArray2D(arr2);
            return;
        }

        // Default: 1D string array (e.g. CSTR / SAVESTR / STR).
        sr.Arrays.Claim(lines.Count);
        string[] strArr = new string[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            strArr[i] = UnescapeTextLine(lines[i]);
        }

        dest[key] = EraSaveValue.FromStrArray(strArr);
    }

    private static Dictionary<string, EraSaveValue> ResolveEmuEraTargetDict(
        string key,
        Dictionary<string, EraSaveValue> defaultTarget,
        EraCharacterSaveData? targetChara)
    {
        if (targetChara is not null && BuiltinCharaVariableNames.Contains(key))
        {
            return targetChara.BuiltinVariables;
        }

        return defaultTarget;
    }

    private static int ParseSingleDimension(string rest, string kind)
    {
        if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len) || len < 0)
        {
            throw new InvalidDataException($"Invalid {kind} array dimension: '{rest}'.");
        }

        return len;
    }

    private static (int D0, int D1) ParseTwoDimensions(string rest, string kind)
    {
        string[] dims = rest.Split(',');
        if (dims.Length != 2 ||
            !int.TryParse(dims[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d0) ||
            !int.TryParse(dims[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d1) ||
            d0 < 0 || d1 < 0)
        {
            throw new InvalidDataException($"Invalid {kind} array dimensions: '{rest}'.");
        }

        return (d0, d1);
    }

    private static (int D0, int D1, int D2) ParseThreeDimensions(string rest, string kind)
    {
        string[] dims = rest.Split(',');
        if (dims.Length != 3 ||
            !int.TryParse(dims[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d0) ||
            !int.TryParse(dims[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d1) ||
            !int.TryParse(dims[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d2) ||
            d0 < 0 || d1 < 0 || d2 < 0)
        {
            throw new InvalidDataException($"Invalid {kind} array dimensions: '{rest}'.");
        }

        return (d0, d1, d2);
    }

    private static InvalidDataException CutShort() => new("The save data ends before its end mark.");

    private static long ReadLineLong(StringReader sr)
    {
        string? line = sr.ReadLine();
        return line is not null && long.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0L;
    }

    private static long ReadRequiredLineLong(StringReader sr)
    {
        string? line = sr.ReadLine() ?? throw CutShort();
        if (!long.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
        {
            throw new InvalidDataException($"Expected integer in text save, got '{line}'.");
        }

        return v;
    }

    private static string EscapeTextLine(string value) =>
        (value ?? string.Empty).Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    private static string UnescapeTextLine(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('\\'))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                char next = value[i + 1];
                switch (next)
                {
                    case 'r':
                        sb.Append('\r');
                        i++;
                        break;
                    case 'n':
                        sb.Append('\n');
                        i++;
                        break;
                    case '\\':
                        sb.Append('\\');
                        i++;
                        break;
                    default:
                        sb.Append('\\');
                        break;
                }
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}
