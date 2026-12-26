using System.Globalization;
using System.Text;

namespace Hypera.Persistence;

public static partial class EraSaveSerializer
{
    private static void SaveText(EraSaveSnapshot snapshot, Stream output)
    {
        using var w = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        w.NewLine = "\r\n";

        w.WriteLine(snapshot.Header.ScriptUniqueCode.ToString(CultureInfo.InvariantCulture));
        w.WriteLine(snapshot.Header.ScriptVersion.ToString(CultureInfo.InvariantCulture));
        w.WriteLine(EscapeTextLine(snapshot.Header.SaveDataText));

        if (snapshot.Header.FileType == EraSaveFileType.Global)
        {
            w.WriteLine(Emu1808Start);
            WriteTextExtendedVariables(w, snapshot.Variables);
            w.WriteLine(EmuSeparator);
            WriteTextExtendedVariables(w, snapshot.VarExtVariables);
            w.WriteLine(Finisher);
            w.Flush();
            return;
        }

        w.WriteLine(snapshot.Characters.Count.ToString(CultureInfo.InvariantCulture));
        foreach (EraCharacterSaveData chara in snapshot.Characters)
        {
            w.WriteLine(chara.No.ToString(CultureInfo.InvariantCulture));
            w.WriteLine(EscapeTextLine(chara.Name));
            w.WriteLine(EscapeTextLine(chara.CallName));
            w.WriteLine(EscapeTextLine(chara.NickName));
            w.WriteLine(EscapeTextLine(chara.MasterName));
            w.WriteLine(chara.IsAssi.ToString(CultureInfo.InvariantCulture));
            WriteTextExtendedVariables(w, chara.BuiltinVariables);
            w.WriteLine(EmuSeparator);
            WriteTextExtendedVariables(w, chara.UserVariables);
            w.WriteLine(Finisher);
        }

        w.WriteLine(Emu1808Start);
        WriteTextExtendedVariables(w, snapshot.Variables);
        w.WriteLine(EmuSeparator);
        WriteTextExtendedVariables(w, snapshot.VarExtVariables);
        w.WriteLine(Finisher);
        w.Flush();
    }

    private static EraSaveSnapshot LoadText(string text, SaveArrayLimits limits)
    {
        using var sr = new SaveTextReader(text, limits);
        long uniqueCode = ReadLineLong(sr);
        long scriptVersion = ReadLineLong(sr);
        string saveText = UnescapeTextLine(ReadRequiredLine(sr));

        string? fourthLine = sr.ReadLine();
        var characters = new List<EraCharacterSaveData>();
        var variables = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        var varExt = new Dictionary<string, EraSaveValue>(StringComparer.OrdinalIgnoreCase);
        EraSaveFileType fileType = EraSaveFileType.Normal;

        if (fourthLine is not null && IsEmueraStartMarker(fourthLine))
        {
            // Global save text layout
            fileType = EraSaveFileType.Global;
            ReadTextExtendedSection(sr, variables, stopOnSeparator: true);
            ReadTextExtendedSection(sr, varExt, stopOnSeparator: false);
        }
        else if (fourthLine is not null && long.TryParse(fourthLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long charaCount))
        {
            if (charaCount < 0)
            {
                throw new InvalidDataException($"Invalid character count: {charaCount}.");
            }

            for (long i = 0; i < charaCount; i++)
            {
                sr.Arrays.BeginCharacter();
                var chara = new EraCharacterSaveData
                {
                    No = ReadLineLong(sr),
                    Name = UnescapeTextLine(ReadRequiredLine(sr)),
                    CallName = UnescapeTextLine(ReadRequiredLine(sr)),
                    NickName = UnescapeTextLine(ReadRequiredLine(sr)),
                    MasterName = UnescapeTextLine(ReadRequiredLine(sr)),
                    IsAssi = ReadLineLong(sr),
                };

                ReadTextExtendedSection(sr, chara.BuiltinVariables, stopOnSeparator: true);
                ReadTextExtendedSection(sr, chara.UserVariables, stopOnSeparator: false);
                characters.Add(chara);
            }

            // Advance to Emuera start marker if present
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (IsEmueraStartMarker(line))
                {
                    ReadTextExtendedSection(sr, variables, stopOnSeparator: true);
                    ReadTextExtendedSection(sr, varExt, stopOnSeparator: false);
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
                    w.WriteLine($"DT:{key}:");
                    w.WriteLine(EscapeTextLine(schemaXml));
                    w.WriteLine(EscapeTextLine(dataXml));
                    w.WriteLine(Finisher);
                    break;
                }
            }
        }
    }

    private static void ReadTextExtendedSection(
        StringReader sr,
        Dictionary<string, EraSaveValue> target,
        bool stopOnSeparator)
    {
        string? line;
        string? last = null;
        while ((line = sr.ReadLine()) is not null)
        {
            last = line;
            if (line == Finisher)
            {
                break;
            }

            if (stopOnSeparator && line == EmuSeparator)
            {
                break;
            }

            int firstColon = line.IndexOf(':');
            if (firstColon <= 0)
            {
                continue;
            }

            int secondColon = line.IndexOf(':', firstColon + 1);
            if (secondColon <= firstColon)
            {
                continue;
            }

            string kind = line[..firstColon];
            string key = line[(firstColon + 1)..secondColon];
            string rest = line[(secondColon + 1)..];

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
                    target[key] = EraSaveValue.FromStr(UnescapeTextLine(rest));
                    break;
                case "IA":
                {
                    int len = ParseDim1(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(len);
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
                    int len = ParseDim1(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(len);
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
                    int len = ParseDim1(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(len);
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
                    (int d0, int d1) = ParseDim2(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(d0, d1);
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
                case "FA2":
                {
                    (int d0, int d1) = ParseDim2(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(d0, d1);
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
                case "IA3":
                {
                    (int d0, int d1, int d2) = ParseDim3(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(d0, d1, d2);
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
                case "FA3":
                {
                    (int d0, int d1, int d2) = ParseDim3(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(d0, d1, d2);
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
                    (int d0, int d1) = ParseDim2(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(d0, d1);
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
                    (int d0, int d1, int d2) = ParseDim3(rest, kind);
                    ((SaveTextReader)sr).Arrays.Claim(d0, d1, d2);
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

                    target[key] = EraSaveValue.FromMap(map);
                    break;
                }
                case "XML":
                    target[key] = EraSaveValue.FromXml(UnescapeTextLine(rest));
                    break;
                case "DT":
                {
                    string? schemaLine = sr.ReadLine();
                    string? dataLine = sr.ReadLine();
                    string? endLine = sr.ReadLine();
                    if (schemaLine is null || dataLine is null || endLine != Finisher)
                    {
                        throw CutShort();
                    }

                    target[key] = EraSaveValue.FromDataTable(
                        DeserializeDataTableXml(UnescapeTextLine(schemaLine), UnescapeTextLine(dataLine)));
                    break;
                }
            }
        }

        if (line is null && last != EmuSeparator)
        {
            throw CutShort();
        }
    }

    private static int ParseDim1(string rest, string kind)
    {
        if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d0) || d0 < 0)
        {
            throw new InvalidDataException($"Invalid {kind} dimension: '{rest}'.");
        }

        return d0;
    }

    private static (int D0, int D1) ParseDim2(string rest, string kind)
    {
        string[] dims = rest.Split(',');
        if (dims.Length != 2 ||
            !int.TryParse(dims[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d0) ||
            !int.TryParse(dims[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d1) ||
            d0 < 0 || d1 < 0)
        {
            throw new InvalidDataException($"Invalid {kind} dimensions: '{rest}'.");
        }

        return (d0, d1);
    }

    private static (int D0, int D1, int D2) ParseDim3(string rest, string kind)
    {
        string[] dims = rest.Split(',');
        if (dims.Length != 3 ||
            !int.TryParse(dims[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d0) ||
            !int.TryParse(dims[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d1) ||
            !int.TryParse(dims[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d2) ||
            d0 < 0 || d1 < 0 || d2 < 0)
        {
            throw new InvalidDataException($"Invalid {kind} dimensions: '{rest}'.");
        }

        return (d0, d1, d2);
    }

    private static InvalidDataException CutShort() => new("The save data ends before its end mark.");

    private static long ReadLineLong(StringReader sr)
    {
        string? line = sr.ReadLine() ?? throw CutShort();
        if (!long.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
        {
            throw new InvalidDataException($"Invalid integer line in save header: '{line}'.");
        }

        return value;
    }

    private static string ReadRequiredLine(StringReader sr) =>
        sr.ReadLine() ?? throw CutShort();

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
                char next = value[++i];
                sb.Append(next switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    '\\' => '\\',
                    _ => next,
                });
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}
