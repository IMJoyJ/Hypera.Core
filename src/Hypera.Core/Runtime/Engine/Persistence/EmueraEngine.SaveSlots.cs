using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Xml;
using Hypera.Bytecode;
using Hypera.Data;
using Hypera.Persistence;

namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    internal void SaveToSlot(int slotNo, string? description = null)
    {
        VariableStore vars = RequireVariableStore();
        KeepMemorySlot(vars, slotNo);
        EngineSaveSlotSnapshot memSnap = vars.SaveToMemorySlot(slotNo, description);

        if (_writableStorage is not null)
        {
            EraSaveFormat fmt = Options.ZipSaveData
                ? EraSaveFormat.GZipBinary
                : Options.SystemSaveInBinary ? EraSaveFormat.Binary : EraSaveFormat.Text;
            var eraSnap = BuildEraSaveSnapshot(vars, memSnap.SaveText, EraSaveFileType.Normal, fmt);
            KeepUnlinkedValues(vars.UnlinkedSaveValues, eraSnap);
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            KeepSaveFile(relPath);
            _writableStorage.WriteAllBytes(relPath, EraSaveSerializer.Save(eraSnap, fmt));
            RecordDiagnostic("IO", $"SAVEDATA slot {slotNo} -> '{relPath}'");
        }

        ClearUndoHistory();
    }

    internal bool LoadFromSlot(int slotNo)
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            if (_writableStorage.FileExists(relPath))
            {
                if (!TryLoadSaveData(_writableStorage.ReadAllBytes(relPath), relPath, out EraSaveSnapshot? loaded)
                    || !TryValidateSaveHeader(loaded.Header, vars.GameBase, EraSaveFileType.Normal, relPath)
                    || !TryParseVarExt(vars, loaded, isGlobal: false, relPath, out ParsedVarExt? parsed))
                {
                    return false;
                }

                ApplyEraSaveSnapshot(vars, loaded, parsed, slotNo);
                vars.UnlinkedSaveValues = UnlinkedValues(loaded);
                ClearUndoHistory();
                return true;
            }
        }

        if (vars.TryLoadFromMemorySlot(slotNo))
        {
            ClearUndoHistory();
            return true;
        }

        return false;
    }

    internal long CheckSaveSlot(int slotNo, out string summary)
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            if (_writableStorage.FileExists(relPath))
            {
                return ValidateSaveHeaderBytes(_writableStorage.ReadAllBytes(relPath), vars.GameBase, EraSaveFileType.Normal, out summary);
            }
        }

        if (vars.HasMemorySaveSlot(slotNo, out EngineSaveSlotSnapshot? mem) && mem is not null)
        {
            summary = mem.SaveText;
            return 0L;
        }

        summary = "No save data";
        return 1L;
    }

    internal bool CheckSaveSlotExists(int slotNo, out string summary)
    {
        long code = CheckSaveSlot(slotNo, out summary);
        if (code != 0L)
        {
            summary = string.Empty;
            return false;
        }

        return true;
    }

    internal void DeleteSaveSlot(int slotNo)
    {
        if (FastVariables is { } memory)
        {
            KeepMemorySlot(memory, slotNo);
            memory.DeleteMemorySaveSlot(slotNo);
        }

        if (_writableStorage is not null)
        {
            string relPath = _writableStorage.GetSaveSlotVirtualPath(slotNo, Options.UseSaveFolder);
            if (_writableStorage.FileExists(relPath))
            {
                KeepSaveFile(relPath);
                _writableStorage.DeleteFile(relPath);
                RecordDiagnostic("IO", $"DELDATA slot {slotNo} -> '{relPath}'");
            }
        }

        ClearUndoHistory();
    }

    internal void SaveGlobal()
    {
        VariableStore vars = RequireVariableStore();
        EraSaveFormat fmt = Options.ZipSaveData
            ? EraSaveFormat.GZipBinary
            : Options.SystemSaveInBinary ? EraSaveFormat.Binary : EraSaveFormat.Text;
        KeepMemoryGlobal();
        string? rel = _writableStorage?.GetGlobalSaveVirtualPath(Options.UseSaveFolder);
        EraSaveSnapshot? replaced = _memoryGlobalSnapshot;
        if (rel is not null && _writableStorage!.FileExists(rel))
        {
            TryLoadSaveData(_writableStorage.ReadAllBytes(rel), rel, out replaced);
        }

        _memoryGlobalSnapshot = BuildEraSaveSnapshot(vars, string.Empty, EraSaveFileType.Global, fmt);
        if (replaced is not null && !vars.UnlinkedGlobalsDropped)
        {
            KeepUnlinkedValues(UnlinkedValues(replaced), _memoryGlobalSnapshot);
        }

        vars.UnlinkedGlobalsDropped = false;
        if (_writableStorage is not null && rel is not null)
        {
            KeepSaveFile(rel);
            _writableStorage.WriteAllBytes(rel, EraSaveSerializer.Save(_memoryGlobalSnapshot, fmt));
            RecordDiagnostic("IO", $"SAVEGLOBAL -> '{rel}'");
        }
    }

    internal bool LoadGlobal()
    {
        VariableStore vars = RequireVariableStore();
        if (_writableStorage is not null)
        {
            string rel = _writableStorage.GetGlobalSaveVirtualPath(Options.UseSaveFolder);
            if (_writableStorage.FileExists(rel))
            {
                if (!TryLoadSaveData(_writableStorage.ReadAllBytes(rel), rel, out EraSaveSnapshot? loaded)
                    || !TryValidateSaveHeader(loaded.Header, vars.GameBase, EraSaveFileType.Global, rel)
                    || !TryParseVarExt(vars, loaded, isGlobal: true, rel, out ParsedVarExt? parsed))
                {
                    return false;
                }

                ApplyGlobalSnapshot(vars, loaded, parsed);
                vars.UnlinkedGlobalsDropped = false;
                return true;
            }
        }

        if (_memoryGlobalSnapshot is not null
            && TryValidateSaveHeader(_memoryGlobalSnapshot.Header, vars.GameBase, EraSaveFileType.Global, "global")
            && TryParseVarExt(vars, _memoryGlobalSnapshot, isGlobal: true, "global", out ParsedVarExt? kept))
        {
            ApplyGlobalSnapshot(vars, _memoryGlobalSnapshot, kept);
            vars.UnlinkedGlobalsDropped = false;
            return true;
        }

        return false;
    }

    private Dictionary<string, EraSaveValue> UnlinkedValues(EraSaveSnapshot snap)
    {
        var unlinked = new Dictionary<string, EraSaveValue>(StringComparer.Ordinal);
        foreach ((string name, EraSaveValue val) in snap.Variables)
        {
            int end = name.IndexOf('!');
            if (end < 0)
            {
                continue;
            }

            int start = name.LastIndexOf('@', end) + 1;
            string state = name[start..end];
            if (Module.Linked?.Units.Any(u => u.Id == state && u.State == state) != true && Module.Linked?.SlotsByName.ContainsKey(name) != true)
            {
                unlinked[name] = val;
            }
        }

        return unlinked;
    }

    private static void KeepUnlinkedValues(IReadOnlyDictionary<string, EraSaveValue> unlinked, EraSaveSnapshot snap)
    {
        foreach ((string name, EraSaveValue val) in unlinked)
        {
            snap.Variables.TryAdd(name, val);
        }
    }

    private static EraSaveSnapshot BuildEraSaveSnapshot(VariableStore vars, string saveText, EraSaveFileType fileType, EraSaveFormat fmt)
    {
        var snap = new EraSaveSnapshot
        {
            Header = new EraSaveHeader(vars.GameBase.Code, vars.GameBase.Version, saveText, fileType, EraSaveSerializer.CurrentBinaryVersion, fmt),
        };

        // 1. Characters (for normal game saves)
        if (fileType == EraSaveFileType.Normal)
        {
            CharacterStore chars = vars.Characters;
            for (int c = 0; c < chars.Count; c++)
            {
                snap.Characters.Add(BuildCharacterSaveData(chars, c));
            }
        }

        // 2. Non-character SAVEDATA / GLOBAL variables (1D, 2D, 3D) — iterate only non-default materialized slots
        bool includeGlobal = fileType == EraSaveFileType.Global;
        foreach (VariableSlotStorage slot in vars.EnumerateSaveableSlots(includeGlobal))
        {
            snap.Variables[slot.Name] = PackSlotToSaveValue(slot);
        }

        // 3. VarExt containers: Map, Xml, DataTable (save strictly GLOBAL_* to global.sav and SAVE_* to save*.sav)
        bool wantGlobal = fileType == EraSaveFileType.Global;
        foreach (string mapName in vars.Maps.MapNames)
        {
            bool shouldSave = wantGlobal ? vars.Maps.IsGlobal(mapName) : vars.Maps.IsSavedata(mapName);
            if (!shouldSave) continue;
            if (vars.Maps.TryGetMap(mapName) is { } map)
            {
                snap.VarExtVariables[mapName] = EraSaveValue.FromMap(new Dictionary<string, string>(map, StringComparer.Ordinal));
            }
        }

        foreach (string xmlKey in vars.Xmls.DocumentKeys)
        {
            bool shouldSave = wantGlobal ? vars.Xmls.IsGlobal(xmlKey) : vars.Xmls.IsSavedata(xmlKey);
            if (!shouldSave) continue;
            string outerXml = vars.Xmls.ToStr(xmlKey);
            if (!string.IsNullOrEmpty(outerXml))
            {
                snap.VarExtVariables[xmlKey] = EraSaveValue.FromXml(outerXml);
            }
        }

        foreach (string dtName in vars.DataTables.TableNames)
        {
            bool shouldSave = wantGlobal ? vars.DataTables.IsGlobal(dtName) : vars.DataTables.IsSavedata(dtName);
            if (!shouldSave) continue;
            if (vars.DataTables.ExportSnapshot(dtName) is { } dtSnap)
            {
                snap.VarExtVariables[dtName] = EraSaveValue.FromDataTable(dtSnap);
            }
        }

        return snap;
    }

    private void ApplyEraSaveSnapshot(VariableStore vars, EraSaveSnapshot snap, ParsedVarExt parsed, int slotNo)
    {
        vars.ResetNonGlobalVariables();

        // 1. Restore character roster
        CharacterStore chars = vars.Characters;
        foreach (EraCharacterSaveData cData in snap.Characters)
        {
            int idx = chars.AddLoadedCharacter();
            if (chars.NoSlotId >= 0) chars.SetInt0D(idx, chars.NoSlotId, cData.No);
            if (chars.IsAssiSlotId >= 0) chars.SetInt0D(idx, chars.IsAssiSlotId, cData.IsAssi);
            if (chars.NameSlotId >= 0) chars.SetStr0D(idx, chars.NameSlotId, cData.Name);
            if (chars.CallNameSlotId >= 0) chars.SetStr0D(idx, chars.CallNameSlotId, cData.CallName);
            if (chars.NickNameSlotId >= 0) chars.SetStr0D(idx, chars.NickNameSlotId, cData.NickName);
            if (chars.MasterNameSlotId >= 0) chars.SetStr0D(idx, chars.MasterNameSlotId, cData.MasterName);

            ApplyCharacterVarDict(chars, idx, cData.BuiltinVariables);
            ApplyCharacterVarDict(chars, idx, cData.UserVariables);
        }

        // 2. Restore non-character SAVEDATA variables
        foreach ((string name, EraSaveValue val) in snap.Variables)
        {
            if (!vars.TryResolveSlot(name, out int slotId)) continue;
            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (slot.IsGlobal || slot.IsConst || slot.IsCharaData || !FitsSlot(slot, val)) continue;
            UnpackSaveValueIntoSlot(slot, val);
        }

        // 3. Restore VarExt containers (Map / Xml / DataTable)
        ApplyVarExtSnapshot(vars, snap.VarExtVariables, parsed, isGlobal: false);

        vars.LastLoadNo = slotNo;
        vars.LastLoadVersion = snap.Header.ScriptVersion;
        vars.LastLoadText = snap.Header.SaveDataText;
    }

    // An update can change a plugin's variable. A value of another kind or rank leaves it as the declaration has it.
    // A game's variable takes whatever its file holds.
    private bool FitsSlot(VariableSlotStorage slot, EraSaveValue val)
    {
        if (slot.SlotId < Plugins.LinkedPlugins.FirstPluginSlot)
        {
            return true;
        }

        VariableValueKind kind = val.DataType >= EraSaveDataType.Str ? VariableValueKind.Str
            : val.DataType >= EraSaveDataType.Float ? VariableValueKind.Real
            : VariableValueKind.Int;
        bool sameKind = kind == slot.ValueKind || (kind == VariableValueKind.Int && slot.ValueKind == VariableValueKind.Real);
        if (sameKind && Math.Max(1, (int)val.DataType & 3) == Math.Max(1, slot.Rank))
        {
            return true;
        }

        RecordDiagnostic("IO", $"'{slot.Name}' keeps its declared values, because the file has {val.DataType} for it.");
        return false;
    }

    private void ApplyGlobalSnapshot(VariableStore vars, EraSaveSnapshot snap, ParsedVarExt parsed)
    {
        vars.DataTables.ResetGlobal();
        vars.Xmls.ResetGlobal();
        vars.Maps.ResetGlobal();

        foreach ((string name, EraSaveValue val) in snap.Variables)
        {
            if (!vars.TryResolveSlot(name, out int slotId)) continue;
            VariableSlotStorage slot = vars.GetSlotOrThrow(slotId);
            if (!vars.IsSavedGlobal(slot)) continue;
            if (!FitsSlot(slot, val))
            {
                slot.ResetToInitialValues();
                continue;
            }

            UnpackSaveValueIntoSlot(slot, val);
        }

        ApplyVarExtSnapshot(vars, snap.VarExtVariables, parsed, isGlobal: true);
    }

    private static void ApplyCharacterVarDict(CharacterStore chars, int charaIdx, Dictionary<string, EraSaveValue> dict)
    {
        foreach ((string key, EraSaveValue val) in dict)
        {
            if (!chars.TryGetSchemaByName(key, out CharacterSlotSchema? schema) || schema is null)
            {
                continue;
            }

            if (schema.ValueKind == VariableValueKind.Int)
            {
                UnpackIntSaveValueIntoCharacter(val, chars, charaIdx, schema);
            }
            else if (schema.ValueKind == VariableValueKind.Real)
            {
                UnpackRealSaveValueIntoCharacter(val, chars, charaIdx, schema);
            }
            else
            {
                UnpackStrSaveValueIntoCharacter(val, chars, charaIdx, schema);
            }
        }
    }

    private static void UnpackRealSaveValueIntoCharacter(EraSaveValue val, CharacterStore chars, int charaIdx, CharacterSlotSchema schema)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Float:
                if (schema.TotalLength > 0) chars.WriteFlatInt(charaIdx, schema, 0, BitConverter.DoubleToInt64Bits(val.AsFloat()));
                break;
            case EraSaveDataType.FloatArray:
            {
                double[] src = val.AsFloatArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatInt(charaIdx, schema, i, BitConverter.DoubleToInt64Bits(src[i]));
                }

                break;
            }
            case EraSaveDataType.FloatArray2D:
            {
                double[,] src = val.AsFloatArray2D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * schema.Dim1) + j;
                        if ((uint)idx < (uint)schema.TotalLength)
                        {
                            chars.WriteFlatInt(charaIdx, schema, idx, BitConverter.DoubleToInt64Bits(src[i, j]));
                        }
                    }
                }

                break;
            }
            case EraSaveDataType.FloatArray3D:
            {
                double[,,] src = val.AsFloatArray3D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                int r2 = Math.Min(schema.Dim2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * schema.Dim1) + j) * schema.Dim2) + k;
                            if ((uint)idx < (uint)schema.TotalLength)
                            {
                                chars.WriteFlatInt(charaIdx, schema, idx, BitConverter.DoubleToInt64Bits(src[i, j, k]));
                            }
                        }
                    }
                }

                break;
            }
            case EraSaveDataType.Int:
                if (schema.TotalLength > 0) chars.WriteFlatInt(charaIdx, schema, 0, BitConverter.DoubleToInt64Bits((double)val.AsInt()));
                break;
            case EraSaveDataType.IntArray:
            {
                long[] src = val.AsIntArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatInt(charaIdx, schema, i, BitConverter.DoubleToInt64Bits((double)src[i]));
                }

                break;
            }
        }
    }

    private static void UnpackIntSaveValueIntoCharacter(EraSaveValue val, CharacterStore chars, int charaIdx, CharacterSlotSchema schema)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Int:
                if (schema.TotalLength > 0) chars.WriteFlatInt(charaIdx, schema, 0, val.AsInt());
                break;
            case EraSaveDataType.IntArray:
            {
                long[] src = val.AsIntArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatInt(charaIdx, schema, i, src[i]);
                }

                break;
            }
            case EraSaveDataType.IntArray2D:
            {
                long[,] src = val.AsIntArray2D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * schema.Dim1) + j;
                        if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatInt(charaIdx, schema, idx, src[i, j]);
                    }
                }

                break;
            }
            case EraSaveDataType.IntArray3D:
            {
                long[,,] src = val.AsIntArray3D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                int r2 = Math.Min(schema.Dim2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * schema.Dim1) + j) * schema.Dim2) + k;
                            if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatInt(charaIdx, schema, idx, src[i, j, k]);
                        }
                    }
                }

                break;
            }
        }
    }

    private static void UnpackStrSaveValueIntoCharacter(EraSaveValue val, CharacterStore chars, int charaIdx, CharacterSlotSchema schema)
    {
        switch (val.DataType)
        {
            case EraSaveDataType.Str:
                if (schema.TotalLength > 0) chars.WriteFlatStr(charaIdx, schema, 0, val.AsStr());
                break;
            case EraSaveDataType.StrArray:
            {
                string[] src = val.AsStrArray();
                int n = Math.Min(src.Length, schema.TotalLength);
                for (int i = 0; i < n; i++)
                {
                    chars.WriteFlatStr(charaIdx, schema, i, src[i]);
                }

                break;
            }
            case EraSaveDataType.StrArray2D:
            {
                string[,] src = val.AsStrArray2D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        int idx = (i * schema.Dim1) + j;
                        if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatStr(charaIdx, schema, idx, src[i, j]);
                    }
                }

                break;
            }
            case EraSaveDataType.StrArray3D:
            {
                string[,,] src = val.AsStrArray3D();
                int r0 = Math.Min(schema.Dim0, src.GetLength(0));
                int r1 = Math.Min(schema.Dim1, src.GetLength(1));
                int r2 = Math.Min(schema.Dim2, src.GetLength(2));
                for (int i = 0; i < r0; i++)
                {
                    for (int j = 0; j < r1; j++)
                    {
                        for (int k = 0; k < r2; k++)
                        {
                            int idx = (((i * schema.Dim1) + j) * schema.Dim2) + k;
                            if ((uint)idx < (uint)schema.TotalLength) chars.WriteFlatStr(charaIdx, schema, idx, src[i, j, k]);
                        }
                    }
                }

                break;
            }
        }
    }

    private sealed record ParsedVarExt(Dictionary<string, XmlDocument> Xmls, DataTableStore Tables);

    private bool TryParseVarExt(
        VariableStore vars, EraSaveSnapshot snap, bool isGlobal, string name, [NotNullWhen(true)] out ParsedVarExt? parsed)
    {
        var result = new ParsedVarExt(new Dictionary<string, XmlDocument>(StringComparer.Ordinal), new DataTableStore());
        foreach ((string key, EraSaveValue val) in snap.VarExtVariables)
        {
            try
            {
                if (val.DataType == EraSaveDataType.Xml && (isGlobal ? vars.Xmls.IsGlobal(key) : vars.Xmls.IsSavedata(key)))
                {
                    result.Xmls[key] = XmlStore.ParseXml(val.AsXml());
                }
                else if (val.DataType == EraSaveDataType.DataTable
                    && (isGlobal ? vars.DataTables.IsGlobal(key) : vars.DataTables.IsSavedata(key)))
                {
                    result.Tables.ImportSnapshot(key, val.AsDataTable());
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                RecordDiagnostic("IO", $"Cannot read '{name}': {ex.Message}");
                parsed = null;
                return false;
            }
        }

        parsed = result;
        return true;
    }

    private static void ApplyVarExtSnapshot(
        VariableStore vars, Dictionary<string, EraSaveValue> varExt, ParsedVarExt parsed, bool isGlobal)
    {
        foreach ((string key, EraSaveValue val) in varExt)
        {
            switch (val.DataType)
            {
                case EraSaveDataType.Map:
                    if (isGlobal ? vars.Maps.IsGlobal(key) : vars.Maps.IsSavedata(key))
                    {
                        vars.Maps.SetMapFromSnapshot(key, val.AsMap());
                    }

                    break;
                case EraSaveDataType.Xml:
                    if (isGlobal ? vars.Xmls.IsGlobal(key) : vars.Xmls.IsSavedata(key))
                    {
                        vars.Xmls.SetDocument(key, parsed.Xmls[key]);
                    }

                    break;
                case EraSaveDataType.DataTable:
                    if (isGlobal ? vars.DataTables.IsGlobal(key) : vars.DataTables.IsSavedata(key))
                    {
                        vars.DataTables.Adopt(key, parsed.Tables);
                    }

                    break;
            }
        }
    }
}
