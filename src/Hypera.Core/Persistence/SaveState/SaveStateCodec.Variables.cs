using Hypera.Bytecode;
using Hypera.Runtime;

namespace Hypera.Persistence;

public static partial class SaveStateCodec
{
    private static ReadOnlySpan<byte> VarsTag => "VARS"u8;
    private static ReadOnlySpan<byte> CharTag => "CHAR"u8;

    private static void WriteVariablesSection(BinaryWriter w, VariableStoreSaveStateSnapshot vars)
    {
        WriteTag(w, VarsTag);

        w.Write(vars.ContextLineCount);
        w.Write(vars.LastInputWasTimeout);
        WriteString(w, vars.WindowTitle);
        w.Write(vars.LastLoadNo);
        w.Write(vars.LastLoadVersion);
        WriteString(w, vars.LastLoadText);

        // SFMT-19937 state (624 uints + index)
        w.Write(vars.SfmtState.Length);
        for (int i = 0; i < vars.SfmtState.Length; i++)
        {
            w.Write(vars.SfmtState[i]);
        }

        w.Write(vars.SfmtIndex);

        // Allocated variable slots
        w.Write(vars.AllocatedSlots.Length);
        for (int i = 0; i < vars.AllocatedSlots.Length; i++)
        {
            WriteVariableSlotEntry(w, vars.AllocatedSlots[i]);
        }

        // DataTables
        w.Write(vars.DataTables.Length);
        for (int i = 0; i < vars.DataTables.Length; i++)
        {
            DataTableSaveStateEntry dt = vars.DataTables[i];
            WriteString(w, dt.Name);
            WriteString(w, dt.SchemaXml);
            WriteString(w, dt.DataXml);
            w.Write(dt.CaseSensitive);
            w.Write(dt.IsSavedata);
            w.Write(dt.IsGlobal);
            w.Write(dt.IsStatic);
        }

        // Xmls
        w.Write(vars.Xmls.Length);
        for (int i = 0; i < vars.Xmls.Length; i++)
        {
            XmlSaveStateEntry xml = vars.Xmls[i];
            WriteString(w, xml.Key);
            WriteString(w, xml.OuterXml);
            w.Write(xml.IsSavedata);
            w.Write(xml.IsGlobal);
            w.Write(xml.IsStatic);
        }

        // Maps
        w.Write(vars.Maps.Length);
        for (int i = 0; i < vars.Maps.Length; i++)
        {
            MapSaveStateEntry map = vars.Maps[i];
            WriteString(w, map.Name);
            w.Write(map.IsSavedata);
            w.Write(map.IsGlobal);
            w.Write(map.IsStatic);
            w.Write(map.Entries.Length);
            for (int e = 0; e < map.Entries.Length; e++)
            {
                WriteString(w, map.Entries[e].Key);
                WriteString(w, map.Entries[e].Value);
            }
        }
    }

    private static VariableStoreSaveStateSnapshot ReadVariablesSection(BinaryReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, VarsTag, "Variables");

        long contextLineCount = r.ReadInt64();
        bool lastInputWasTimeout = r.ReadBoolean();
        string windowTitle = ReadString(r, opts);
        long lastLoadNo = r.ReadInt64();
        long lastLoadVersion = r.ReadInt64();
        string lastLoadText = ReadString(r, opts);

        int sfmtLen = ReadBoundedCount(r, 4096, "SFMT state length");
        var sfmtState = new uint[sfmtLen];
        for (int i = 0; i < sfmtLen; i++)
        {
            sfmtState[i] = r.ReadUInt32();
        }

        int sfmtIndex = r.ReadInt32();

        int slotCount = ReadBoundedCount(r, opts.MaxCollectionCount, "variable slot count");
        var slots = new VariableSlotSaveStateEntry[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            slots[i] = ReadVariableSlotEntry(r, opts);
        }

        int dtCount = ReadBoundedCount(r, opts.MaxCollectionCount, "DataTable count");
        var dataTables = new DataTableSaveStateEntry[dtCount];
        for (int i = 0; i < dtCount; i++)
        {
            string name = ReadString(r, opts);
            string schemaXml = ReadString(r, opts);
            string dataXml = ReadString(r, opts);
            bool caseSensitive = r.ReadBoolean();
            bool isSavedata = r.ReadBoolean();
            bool isGlobal = r.ReadBoolean();
            bool isStatic = r.ReadBoolean();
            dataTables[i] = new DataTableSaveStateEntry(name, schemaXml, dataXml, caseSensitive, isSavedata, isGlobal, isStatic);
        }

        int xmlCount = ReadBoundedCount(r, opts.MaxCollectionCount, "Xml count");
        var xmls = new XmlSaveStateEntry[xmlCount];
        for (int i = 0; i < xmlCount; i++)
        {
            string key = ReadString(r, opts);
            string outerXml = ReadString(r, opts);
            bool isSavedata = r.ReadBoolean();
            bool isGlobal = r.ReadBoolean();
            bool isStatic = r.ReadBoolean();
            xmls[i] = new XmlSaveStateEntry(key, outerXml, isSavedata, isGlobal, isStatic);
        }

        int mapCount = ReadBoundedCount(r, opts.MaxCollectionCount, "Map count");
        var maps = new MapSaveStateEntry[mapCount];
        for (int i = 0; i < mapCount; i++)
        {
            string name = ReadString(r, opts);
            bool isSavedata = r.ReadBoolean();
            bool isGlobal = r.ReadBoolean();
            bool isStatic = r.ReadBoolean();
            int entryCount = ReadBoundedCount(r, opts.MaxCollectionCount, "Map entry count");
            var entries = new KeyValuePair<string, string>[entryCount];
            for (int e = 0; e < entryCount; e++)
            {
                string k = ReadString(r, opts);
                string v = ReadString(r, opts);
                entries[e] = new KeyValuePair<string, string>(k, v);
            }

            maps[i] = new MapSaveStateEntry(name, entries, isSavedata, isGlobal, isStatic);
        }

        return new VariableStoreSaveStateSnapshot(
            AllocatedSlots: slots,
            SfmtState: sfmtState,
            SfmtIndex: sfmtIndex,
            DataTables: dataTables,
            Xmls: xmls,
            Maps: maps,
            ContextLineCount: contextLineCount,
            LastInputWasTimeout: lastInputWasTimeout,
            WindowTitle: windowTitle,
            LastLoadNo: lastLoadNo,
            LastLoadVersion: lastLoadVersion,
            LastLoadText: lastLoadText);
    }

    private static void WriteVariableSlotEntry(BinaryWriter w, VariableSlotSaveStateEntry s)
    {
        w.Write(s.Owner);
        w.Write(s.SlotId);
        WriteString(w, s.Name);
        w.Write((byte)s.ValueKind);
        w.Write((byte)s.Scope);
        w.Write(s.Rank);
        w.Write(s.Dim0);
        w.Write(s.Dim1);
        w.Write(s.Dim2);
        w.Write(s.TotalLength);

        byte flags = 0;
        if (s.IsSavedata) flags |= 1 << 0;
        if (s.IsGlobal) flags |= 1 << 1;
        if (s.IsDynamicSlot) flags |= 1 << 2;
        if (s.BackingInitialized) flags |= 1 << 3;
        w.Write(flags);

        w.Write((byte)s.Encoding);
        switch (s.Encoding)
        {
            case VariableSlotStorageEncoding.Unallocated:
                break;

            case VariableSlotStorageEncoding.DenseInt:
            {
                long[] arr = s.DenseInt ?? [];
                w.Write(arr.Length);
                for (int i = 0; i < arr.Length; i++) w.Write(arr[i]);
                break;
            }

            case VariableSlotStorageEncoding.PagedInt:
            {
                PagedIntEntry[] pages = s.IntPages ?? [];
                w.Write(s.IntPageCount);
                w.Write(pages.Length);
                for (int p = 0; p < pages.Length; p++)
                {
                    w.Write(pages[p].PageIndex);
                    long[] vals = pages[p].Values;
                    w.Write(vals.Length);
                    for (int k = 0; k < vals.Length; k++) w.Write(vals[k]);
                }

                break;
            }

            case VariableSlotStorageEncoding.DenseStr:
            {
                string?[] arr = s.DenseStr ?? [];
                w.Write(arr.Length);
                for (int i = 0; i < arr.Length; i++) WriteNullableString(w, arr[i]);
                break;
            }

            case VariableSlotStorageEncoding.PagedStr:
            {
                PagedStrEntry[] pages = s.StrPages ?? [];
                w.Write(s.StrPageCount);
                w.Write(pages.Length);
                for (int p = 0; p < pages.Length; p++)
                {
                    w.Write(pages[p].PageIndex);
                    string?[] vals = pages[p].Values;
                    w.Write(vals.Length);
                    for (int k = 0; k < vals.Length; k++) WriteNullableString(w, vals[k]);
                }

                break;
            }
        }
    }

    private static VariableSlotSaveStateEntry ReadVariableSlotEntry(BinaryReader r, SaveStateReadOptions opts)
    {
        int owner = r.ReadInt32();
        int slotId = r.ReadInt32();
        string name = ReadString(r, opts);
        var valueKind = (VariableValueKind)r.ReadByte();
        var scope = (VariableScopeKind)r.ReadByte();
        int rank = r.ReadInt32();
        int dim0 = r.ReadInt32();
        int dim1 = r.ReadInt32();
        int dim2 = r.ReadInt32();
        int totalLength = r.ReadInt32();

        byte flags = r.ReadByte();
        bool isSavedata = (flags & (1 << 0)) != 0;
        bool isGlobal = (flags & (1 << 1)) != 0;
        bool isDynamicSlot = (flags & (1 << 2)) != 0;
        bool backingInitialized = (flags & (1 << 3)) != 0;

        var encoding = (VariableSlotStorageEncoding)r.ReadByte();
        long[]? denseInt = null;
        int intPageCount = 0;
        PagedIntEntry[]? intPages = null;
        string?[]? denseStr = null;
        int strPageCount = 0;
        PagedStrEntry[]? strPages = null;

        switch (encoding)
        {
            case VariableSlotStorageEncoding.Unallocated:
                break;

            case VariableSlotStorageEncoding.DenseInt:
            {
                int len = ReadBoundedCount(r, opts.MaxCollectionCount, "DenseInt length");
                denseInt = new long[len];
                for (int i = 0; i < len; i++) denseInt[i] = r.ReadInt64();
                break;
            }

            case VariableSlotStorageEncoding.PagedInt:
            {
                intPageCount = ReadBoundedSize(r, opts.MaxCollectionCount, "IntPage table size");
                int nonNullCount = ReadBoundedCount(r, intPageCount, "IntPage entry count");
                intPages = new PagedIntEntry[nonNullCount];
                for (int p = 0; p < nonNullCount; p++)
                {
                    int pageIdx = r.ReadInt32();
                    if ((uint)pageIdx >= (uint)intPageCount)
                    {
                        throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, $"Invalid IntPage index {pageIdx}.");
                    }

                    int pageLen = ReadBoundedCount(r, opts.MaxCollectionCount, "IntPage length");
                    var vals = new long[pageLen];
                    for (int k = 0; k < pageLen; k++) vals[k] = r.ReadInt64();
                    intPages[p] = new PagedIntEntry(pageIdx, vals);
                }

                break;
            }

            case VariableSlotStorageEncoding.DenseStr:
            {
                int len = ReadBoundedCount(r, opts.MaxCollectionCount, "DenseStr length");
                denseStr = new string?[len];
                for (int i = 0; i < len; i++) denseStr[i] = ReadNullableString(r, opts);
                break;
            }

            case VariableSlotStorageEncoding.PagedStr:
            {
                strPageCount = ReadBoundedSize(r, opts.MaxCollectionCount, "StrPage table size");
                int nonNullCount = ReadBoundedCount(r, strPageCount, "StrPage entry count");
                strPages = new PagedStrEntry[nonNullCount];
                for (int p = 0; p < nonNullCount; p++)
                {
                    int pageIdx = r.ReadInt32();
                    if ((uint)pageIdx >= (uint)strPageCount)
                    {
                        throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, $"Invalid StrPage index {pageIdx}.");
                    }

                    int pageLen = ReadBoundedCount(r, opts.MaxCollectionCount, "StrPage length");
                    var vals = new string?[pageLen];
                    for (int k = 0; k < pageLen; k++) vals[k] = ReadNullableString(r, opts);
                    strPages[p] = new PagedStrEntry(pageIdx, vals);
                }

                break;
            }

            default:
                throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, $"Unknown variable slot encoding {(byte)encoding}.");
        }

        return new VariableSlotSaveStateEntry(
            SlotId: slotId,
            Name: name,
            ValueKind: valueKind,
            Scope: scope,
            Rank: rank,
            Dim0: dim0,
            Dim1: dim1,
            Dim2: dim2,
            TotalLength: totalLength,
            IsSavedata: isSavedata,
            IsGlobal: isGlobal,
            IsDynamicSlot: isDynamicSlot,
            BackingInitialized: backingInitialized,
            Encoding: encoding,
            DenseInt: denseInt,
            IntPageCount: intPageCount,
            IntPages: intPages,
            DenseStr: denseStr,
            StrPageCount: strPageCount,
            StrPages: strPages,
            Owner: owner);
    }

    private static void WriteCharactersSection(BinaryWriter w, CharacterStoreSaveStateSnapshot chars)
    {
        WriteTag(w, CharTag);

        WriteCharaSchemas(w, chars.IntSchemas);
        WriteCharaSchemas(w, chars.StrSchemas);

        w.Write(chars.Characters.Length);
        for (int c = 0; c < chars.Characters.Length; c++)
        {
            CharacterRecordSaveState rec = chars.Characters[c];
            w.Write(rec.IsSp);

            w.Write(rec.IntSlots.Length);
            for (int i = 0; i < rec.IntSlots.Length; i++)
            {
                w.Write(rec.IntSlots[i].DenseIndex);
                long[] vals = rec.IntSlots[i].Values;
                w.Write(vals.Length);
                for (int k = 0; k < vals.Length; k++) w.Write(vals[k]);
            }

            w.Write(rec.StrSlots.Length);
            for (int i = 0; i < rec.StrSlots.Length; i++)
            {
                w.Write(rec.StrSlots[i].DenseIndex);
                string?[] vals = rec.StrSlots[i].Values;
                w.Write(vals.Length);
                for (int k = 0; k < vals.Length; k++) WriteNullableString(w, vals[k]);
            }
        }
    }

    private static CharacterStoreSaveStateSnapshot ReadCharactersSection(BinaryReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, CharTag, "Characters");

        CharacterSlotSchema[] intSchemas = ReadCharaSchemas(r, opts);
        CharacterSlotSchema[] strSchemas = ReadCharaSchemas(r, opts);

        int charaCount = ReadBoundedCount(r, opts.MaxCollectionCount, "character count");
        var characters = new CharacterRecordSaveState[charaCount];
        for (int c = 0; c < charaCount; c++)
        {
            bool isSp = r.ReadBoolean();

            int intSlotCount = ReadBoundedCount(r, opts.MaxCollectionCount, "character int slot count");
            var intSlots = new CharacterIntSlotSaveState[intSlotCount];
            for (int i = 0; i < intSlotCount; i++)
            {
                int denseIdx = r.ReadInt32();
                int len = ReadBoundedCount(r, opts.MaxCollectionCount, "character int slot length");
                var vals = new long[len];
                for (int k = 0; k < len; k++) vals[k] = r.ReadInt64();
                intSlots[i] = new CharacterIntSlotSaveState(denseIdx, vals);
            }

            int strSlotCount = ReadBoundedCount(r, opts.MaxCollectionCount, "character str slot count");
            var strSlots = new CharacterStrSlotSaveState[strSlotCount];
            for (int i = 0; i < strSlotCount; i++)
            {
                int denseIdx = r.ReadInt32();
                int len = ReadBoundedCount(r, opts.MaxCollectionCount, "character str slot length");
                var vals = new string?[len];
                for (int k = 0; k < len; k++) vals[k] = ReadNullableString(r, opts);
                strSlots[i] = new CharacterStrSlotSaveState(denseIdx, vals);
            }

            characters[c] = new CharacterRecordSaveState(isSp, intSlots, strSlots);
        }

        return new CharacterStoreSaveStateSnapshot(intSchemas, strSchemas, characters);
    }

    private static void WriteCharaSchemas(BinaryWriter w, CharacterSlotSchema[] schemas)
    {
        w.Write(schemas.Length);
        for (int i = 0; i < schemas.Length; i++)
        {
            CharacterSlotSchema s = schemas[i];
            w.Write(s.GlobalSlotId);
            w.Write(s.DenseCharaVarIndex);
            WriteString(w, s.Name);
            w.Write((byte)s.ValueKind);
            w.Write(s.SubRank);
            w.Write(s.Dim0);
            w.Write(s.Dim1);
            w.Write(s.Dim2);
            w.Write(s.IsSavedata);
            w.Write(s.IsUserDefined);
        }
    }

    private static CharacterSlotSchema[] ReadCharaSchemas(BinaryReader r, SaveStateReadOptions opts)
    {
        int count = ReadBoundedCount(r, opts.MaxCollectionCount, "character schema count");
        var schemas = new CharacterSlotSchema[count];
        for (int i = 0; i < count; i++)
        {
            int globalSlotId = r.ReadInt32();
            int denseIdx = r.ReadInt32();
            string name = ReadString(r, opts);
            var valueKind = (VariableValueKind)r.ReadByte();
            int subRank = r.ReadInt32();
            int dim0 = r.ReadInt32();
            int dim1 = r.ReadInt32();
            int dim2 = r.ReadInt32();
            bool isSavedata = r.ReadBoolean();
            bool isUserDefined = r.ReadBoolean();
            schemas[i] = new CharacterSlotSchema(globalSlotId, denseIdx, name, valueKind, subRank, dim0, dim1, dim2, isSavedata, isUserDefined);
        }

        return schemas;
    }
}
