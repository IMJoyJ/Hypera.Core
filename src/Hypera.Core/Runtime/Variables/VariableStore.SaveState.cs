using Hypera.Localization;
using System.Data;
using System.Xml;
using Hypera.Bytecode;
using Hypera.Persistence;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    /// <summary>
    /// Captures an immutable, self-contained save state snapshot of all live mutable non-const non-calc non-chara
    /// slots (preserving sparse/paged representations without dirtying active undo deltas), SFMT-19937 RNG state,
    /// DataTables, XML documents, Maps, and runtime metadata scalars.
    /// </summary>
    internal VariableStoreSaveStateSnapshot CaptureSaveStateSnapshot()
    {
        var capturedSlots = new List<VariableSlotSaveStateEntry>(128);

        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is not null && slot.IsUndoTrackable && slot.HasLiveState)
            {
                capturedSlots.Add(CaptureSlotEntry(slot));
            }
        }

        if (_coldSlots.Count > 0)
        {
            foreach (KeyValuePair<int, VariableSlotStorage> kv in _coldSlots.OrderBy(static p => p.Key))
            {
                VariableSlotStorage slot = kv.Value;
                if (slot.IsUndoTrackable && slot.HasLiveState)
                {
                    capturedSlots.Add(CaptureSlotEntry(slot));
                }
            }
        }

        SfmtRandomSnapshot sfmt = Random.CaptureSfmtSnapshot();

        // DataTables
        var dataTables = new List<DataTableSaveStateEntry>(DataTables.Count);
        foreach (string tableName in DataTables.TableNames.OrderBy(static n => n, StringComparer.Ordinal))
        {
            DataTable? dt = DataTables.TryGetTable(tableName);
            if (dt is null)
            {
                continue;
            }

            string dataXml = DataTables.ToXml(tableName, out string schemaXml);
            dataTables.Add(new DataTableSaveStateEntry(
                Name: tableName,
                SchemaXml: schemaXml,
                DataXml: dataXml,
                CaseSensitive: dt.CaseSensitive,
                IsSavedata: DataTables.IsSavedata(tableName),
                IsGlobal: DataTables.IsGlobal(tableName),
                IsStatic: DataTables.IsStatic(tableName)));
        }

        // Xmls
        var xmls = new List<XmlSaveStateEntry>(Xmls.Count);
        foreach (string key in Xmls.DocumentKeys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            string outerXml = Xmls.ToStr(key);
            if (string.IsNullOrEmpty(outerXml))
            {
                continue;
            }

            xmls.Add(new XmlSaveStateEntry(
                Key: key,
                OuterXml: outerXml,
                IsSavedata: Xmls.IsSavedata(key),
                IsGlobal: Xmls.IsGlobal(key),
                IsStatic: Xmls.IsStatic(key)));
        }

        // Maps
        var maps = new List<MapSaveStateEntry>(Maps.Count);
        foreach (string mapName in Maps.MapNames.OrderBy(static n => n, StringComparer.Ordinal))
        {
            Dictionary<string, string>? dict = Maps.TryGetMap(mapName);
            if (dict is null)
            {
                continue;
            }

            var entries = new KeyValuePair<string, string>[dict.Count];
            int idx = 0;
            foreach (KeyValuePair<string, string> kv in dict)
            {
                entries[idx++] = kv;
            }

            maps.Add(new MapSaveStateEntry(
                Name: mapName,
                Entries: entries,
                IsSavedata: Maps.IsSavedata(mapName),
                IsGlobal: Maps.IsGlobal(mapName),
                IsStatic: Maps.IsStatic(mapName)));
        }

        return new VariableStoreSaveStateSnapshot(
            AllocatedSlots: [.. capturedSlots],
            SfmtState: sfmt.State,
            SfmtIndex: sfmt.Index,
            DataTables: [.. dataTables],
            Xmls: [.. xmls],
            Maps: [.. maps],
            ContextLineCount: ContextLineCount,
            LastInputWasTimeout: LastInputWasTimeout,
            WindowTitle: WindowTitle,
            LastLoadNo: LastLoadNo,
            LastLoadVersion: LastLoadVersion,
            LastLoadText: LastLoadText);
    }

    /// <summary>
    /// Registers every live contiguous global/static slot array into <paramref name="liveArrayToTarget"/> so
    /// <c>#DIM REF</c> / <c>#DIMS REF</c> frame locals pointing at globals or function-statics can be encoded as
    /// canonical <see cref="BoundRefTargetKind.GlobalSlot"/> handles.
    /// </summary>
    internal void RegisterLiveArraysForBoundRefLookup(Dictionary<object, BoundRefTargetSaveState> liveArrayToTarget)
    {
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            RegisterSlotLiveArray(_hotSlots[i], liveArrayToTarget);
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            RegisterSlotLiveArray(slot, liveArrayToTarget);
        }
    }

    private static void RegisterSlotLiveArray(
        VariableSlotStorage? slot,
        Dictionary<object, BoundRefTargetSaveState> liveArrayToTarget)
    {
        if (slot is null || !slot.IsUndoTrackable)
        {
            return;
        }

        if (slot.RawDenseInt is { } denseInt)
        {
            liveArrayToTarget.TryAdd(
                denseInt,
                new BoundRefTargetSaveState(BoundRefTargetKind.GlobalSlot, SlotId: slot.SlotId, SlotName: slot.Name));
        }

        if (slot.RawDenseStr is { } denseStr)
        {
            liveArrayToTarget.TryAdd(
                denseStr,
                new BoundRefTargetSaveState(BoundRefTargetKind.GlobalSlot, SlotId: slot.SlotId, SlotName: slot.Name));
        }
    }

    private VariableSlotSaveStateEntry CaptureSlotEntry(VariableSlotStorage slot)
    {
        VariableSlotStorage.SlotUndoSnapshot snap = slot.CaptureSaveStateSnapshot();
        bool isDynamic = _localNameToSlot.ContainsKey(slot.Name) && _module?.TryGetStaticDescriptor(slot.SlotId) is null;

        VariableSlotStorageEncoding encoding = VariableSlotStorageEncoding.Unallocated;
        long[]? denseInt = null;
        int intPageCount = 0;
        PagedIntEntry[]? intPages = null;
        string?[]? denseStr = null;
        int strPageCount = 0;
        PagedStrEntry[]? strPages = null;

        if (snap.DenseInt is not null)
        {
            encoding = VariableSlotStorageEncoding.DenseInt;
            denseInt = snap.DenseInt;
        }
        else if (snap.IntPages is not null)
        {
            encoding = VariableSlotStorageEncoding.PagedInt;
            intPageCount = snap.IntPages.Length;
            int nonNull = 0;
            for (int p = 0; p < snap.IntPages.Length; p++)
            {
                if (snap.IntPages[p] is not null) nonNull++;
            }

            intPages = nonNull > 0 ? new PagedIntEntry[nonNull] : [];
            int w = 0;
            for (int p = 0; p < snap.IntPages.Length; p++)
            {
                if (snap.IntPages[p] is { } page)
                {
                    intPages[w++] = new PagedIntEntry(p, page);
                }
            }
        }
        else if (snap.DenseStr is not null)
        {
            encoding = VariableSlotStorageEncoding.DenseStr;
            denseStr = snap.DenseStr;
        }
        else if (snap.StrPages is not null)
        {
            encoding = VariableSlotStorageEncoding.PagedStr;
            strPageCount = snap.StrPages.Length;
            int nonNull = 0;
            for (int p = 0; p < snap.StrPages.Length; p++)
            {
                if (snap.StrPages[p] is not null) nonNull++;
            }

            strPages = nonNull > 0 ? new PagedStrEntry[nonNull] : [];
            int w = 0;
            for (int p = 0; p < snap.StrPages.Length; p++)
            {
                if (snap.StrPages[p] is { } page)
                {
                    strPages[w++] = new PagedStrEntry(p, page);
                }
            }
        }

        return new VariableSlotSaveStateEntry(
            SlotId: slot.SlotId,
            Name: slot.Name,
            ValueKind: slot.ValueKind,
            Scope: slot.Scope,
            Rank: snap.Rank,
            Dim0: snap.Dim0,
            Dim1: snap.Dim1,
            Dim2: snap.Dim2,
            TotalLength: snap.TotalLength,
            IsSavedata: slot.IsSavedata,
            IsGlobal: slot.IsGlobal,
            IsDynamicSlot: isDynamic,
            BackingInitialized: snap.BackingInitialized,
            Encoding: encoding,
            DenseInt: denseInt,
            IntPageCount: intPageCount,
            IntPages: intPages,
            DenseStr: denseStr,
            StrPageCount: strPageCount,
            StrPages: strPages,
            Owner: slot.SlotId < Plugins.LinkedPlugins.FirstPluginSlot ? -1
                : (_module!.Linked!.TryGetDescriptor(slot.SlotId)?.Owner ?? _module.Linked.OwnerOfFunctionStatic(slot.Name))!.Index);
    }

}
