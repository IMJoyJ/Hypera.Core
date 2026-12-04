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
    /// Validates DataTable schema/data XML and XmlStore XML documents without mutating live stores,
    /// ensuring <see cref="RestoreSaveStateSnapshot"/> cannot throw mid-commit on corrupt container XML.
    /// </summary>
    internal bool ValidateContainersForRestore(VariableStoreSaveStateSnapshot snapshot, out string? error)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.DataTables.Length > 0)
        {
            var probe = new DataTableStore();
            for (int i = 0; i < snapshot.DataTables.Length; i++)
            {
                DataTableSaveStateEntry e = snapshot.DataTables[i];
                if (probe.FromXml(e.Name, e.SchemaXml, e.DataXml) == 0L)
                {
                    error = $"Corrupt DataTable XML payload for table '{e.Name}'.";
                    return false;
                }

                probe.Release(e.Name);
            }
        }

        for (int i = 0; i < snapshot.Xmls.Length; i++)
        {
            XmlSaveStateEntry e = snapshot.Xmls[i];
            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(e.OuterXml ?? string.Empty);
            }
            catch (Exception ex)
            {
                error = $"Corrupt XML document payload for key '{e.Key}': {ex.Message}";
                return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Checks whether a global/static target referenced by a <c>#DIM REF</c> handle can be resolved cleanly
    /// (against either existing/module slots or incoming dynamic slots in <paramref name="incomingVariables"/>)
    /// without mutating this store.
    /// </summary>
    internal bool CanResolveGlobalRefTarget(
        int slotId,
        string? slotName,
        VariableValueKind expectedKind,
        VariableStoreSaveStateSnapshot incomingVariables)
    {
        bool expectStr = expectedKind == VariableValueKind.Str;

        // 1. Check live/module slot by ID (only when name matches, if slotName was provided).
        VariableSlotStorage? byId = TryGetMaterializedSlot(slotId);
        if (byId is not null && (string.IsNullOrEmpty(slotName) || _identComparer.Equals(byId.Name, slotName)))
        {
            return byId.IsUndoTrackable && (byId.ValueKind == VariableValueKind.Str) == expectStr;
        }

        if (_module?.TryGetStaticDescriptor(slotId) is { } descById &&
            (string.IsNullOrEmpty(slotName) || _identComparer.Equals(descById.Name, slotName)))
        {
            bool isChara = descById.IsCharaData || descById.Scope == VariableScopeKind.CharacterDim;
            return !isChara && !descById.IsConst && ResolveCalcKind(descById.Name) == BuiltinCalcKind.None &&
                   (descById.ValueKind == VariableValueKind.Str) == expectStr;
        }

        // 2. Check by name across live/module slots.
        if (!string.IsNullOrEmpty(slotName))
        {
            if (TryResolveExistingSlot(slotName, out int existingId))
            {
                VariableSlotStorage? existing = TryGetMaterializedSlot(existingId);
                if (existing is not null)
                {
                    return existing.IsUndoTrackable && (existing.ValueKind == VariableValueKind.Str) == expectStr;
                }

                if (_module?.TryGetStaticDescriptor(existingId) is { } descByName)
                {
                    bool isChara = descByName.IsCharaData || descByName.Scope == VariableScopeKind.CharacterDim;
                    return !isChara && !descByName.IsConst && ResolveCalcKind(descByName.Name) == BuiltinCalcKind.None &&
                           (descByName.ValueKind == VariableValueKind.Str) == expectStr;
                }
            }

            // 3. Check incoming dynamic/function-static slots that will be created during restore.
            for (int i = 0; i < incomingVariables.AllocatedSlots.Length; i++)
            {
                VariableSlotSaveStateEntry entry = incomingVariables.AllocatedSlots[i];
                if (_identComparer.Equals(entry.Name, slotName))
                {
                    return (entry.ValueKind == VariableValueKind.Str) == expectStr;
                }
            }

            // 4. Check auto-provisionable LOCAL@FUNC / ARG@FUNC / LOCALS@FUNC / ARGS@FUNC names.
            int atIdx = slotName.IndexOf('@');
            if (atIdx > 0)
            {
                string prefix = slotName[..atIdx];
                if (!expectStr && (prefix.Equals("LOCAL", StringComparison.OrdinalIgnoreCase) ||
                                   prefix.Equals("ARG", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                if (expectStr && (prefix.Equals("LOCALS", StringComparison.OrdinalIgnoreCase) ||
                                  prefix.Equals("ARGS", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                if (!expectStr && _compilerOptions.SkiaRealNumericProfile &&
                    (prefix.Equals("LOCALF", StringComparison.OrdinalIgnoreCase) ||
                     prefix.Equals("ARGF", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Restores all variable slots, SFMT-19937 RNG state, DataTables, XMLs, Maps, and runtime scalars from
    /// <paramref name="snapshot"/> without mutating <paramref name="snapshot"/> (reusable across multiple restores).
    /// Resolves all target slots by name/ID BEFORE building the active-slot set so dynamic <c>LOCAL@FUNC</c>
    /// slot ID shifts across engines never skip resetting stale live slots.
    /// </summary>
    internal void RestoreSaveStateSnapshot(VariableStoreSaveStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // 1. Resolve/create all target slots FIRST so resolvedTargetSlotIds reflects actual live SlotIds (not raw saved IDs).
        var resolvedEntries = new List<(VariableSlotStorage Target, VariableSlotSaveStateEntry Entry)>(snapshot.AllocatedSlots.Length);
        var resolvedTargetSlotIds = new HashSet<int>(snapshot.AllocatedSlots.Length);

        for (int i = 0; i < snapshot.AllocatedSlots.Length; i++)
        {
            VariableSlotSaveStateEntry entry = snapshot.AllocatedSlots[i];
            VariableSlotStorage? target = ResolveOrCreateSlotForRestore(entry);
            if (target is null || !target.IsUndoTrackable)
            {
                continue;
            }

            resolvedEntries.Add((target, entry));
            resolvedTargetSlotIds.Add(target.SlotId);
        }

        // 2. Reset every currently live trackable slot whose actual SlotId is NOT in resolvedTargetSlotIds.
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is not null && slot.IsUndoTrackable && slot.HasLiveState && !resolvedTargetSlotIds.Contains(slot.SlotId))
            {
                slot.ResetToUnallocatedForStateRestore();
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            if (slot.IsUndoTrackable && slot.HasLiveState && !resolvedTargetSlotIds.Contains(slot.SlotId))
            {
                slot.ResetToUnallocatedForStateRestore();
            }
        }

        // 3. Restore each resolved slot with freshly cloned arrays so EngineSaveState remains immutable & reusable.
        for (int i = 0; i < resolvedEntries.Count; i++)
        {
            (VariableSlotStorage target, VariableSlotSaveStateEntry entry) = resolvedEntries[i];
            RestoreSlotEntry(target, entry);
        }

        // 4. Restore SFMT-19937 RNG state cleanly (leaving System.Random live stream intact).
        if (snapshot.SfmtState.Length == SfmtRandom.N32)
        {
            Random.RestoreSfmtSnapshot(new SfmtRandomSnapshot([.. snapshot.SfmtState], snapshot.SfmtIndex));
        }

        // 5. Restore DataTables, XMLs, and Maps while preserving existing VarExt registrations.
        RestoreDataTables(snapshot.DataTables);
        RestoreXmls(snapshot.Xmls);
        RestoreMaps(snapshot.Maps);

        // 6. Restore runtime metadata scalars.
        ContextLineCount = snapshot.ContextLineCount;
        LastInputWasTimeout = snapshot.LastInputWasTimeout;
        WindowTitle = snapshot.WindowTitle;
        LastLoadNo = snapshot.LastLoadNo;
        LastLoadVersion = snapshot.LastLoadVersion;
        LastLoadText = snapshot.LastLoadText;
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
            StrPages: strPages);
    }

    private VariableSlotStorage? ResolveOrCreateSlotForRestore(VariableSlotSaveStateEntry entry)
    {
        VariableSlotStorage? existing = TryGetSlot(entry.SlotId);
        if (existing is not null && _identComparer.Equals(existing.Name, entry.Name))
        {
            return existing;
        }

        if (TryResolveExistingSlot(entry.Name, out int byNameId) && TryGetSlot(byNameId) is { } byNameSlot)
        {
            return byNameSlot;
        }

        if (entry.IsDynamicSlot || entry.Scope == VariableScopeKind.FunctionStatic)
        {
            int targetId = existing is null ? entry.SlotId : _maxSlotId + 1;
            var storage = new VariableSlotStorage
            {
                SlotId = targetId,
                Name = entry.Name,
                ValueKind = entry.ValueKind,
                Scope = entry.Scope,
                Rank = entry.Rank,
                Dim0 = entry.Dim0,
                Dim1 = entry.Dim1,
                Dim2 = entry.Dim2,
                TotalLength = entry.TotalLength,
                IsSavedata = entry.IsSavedata,
                IsGlobal = entry.IsGlobal,
            };

            StoreSlotAt(targetId, storage, registerLocalName: true);
            _dynamicSlotVersion++;
            return storage;
        }

        return existing;
    }

    private static void RestoreSlotEntry(VariableSlotStorage target, VariableSlotSaveStateEntry entry)
    {
        long[]? denseInt = null;
        long[]?[]? intPages = null;
        string?[]? denseStr = null;
        string?[]?[]? strPages = null;

        switch (entry.Encoding)
        {
            case VariableSlotStorageEncoding.DenseInt when entry.DenseInt is not null:
                denseInt = [.. entry.DenseInt];
                break;

            case VariableSlotStorageEncoding.PagedInt:
                intPages = new long[]?[entry.IntPageCount];
                if (entry.IntPages is not null)
                {
                    for (int p = 0; p < entry.IntPages.Length; p++)
                    {
                        PagedIntEntry pe = entry.IntPages[p];
                        if ((uint)pe.PageIndex < (uint)intPages.Length)
                        {
                            intPages[pe.PageIndex] = [.. pe.Values];
                        }
                    }
                }

                break;

            case VariableSlotStorageEncoding.DenseStr when entry.DenseStr is not null:
                denseStr = [.. entry.DenseStr];
                break;

            case VariableSlotStorageEncoding.PagedStr:
                strPages = new string?[]?[entry.StrPageCount];
                if (entry.StrPages is not null)
                {
                    for (int p = 0; p < entry.StrPages.Length; p++)
                    {
                        PagedStrEntry pe = entry.StrPages[p];
                        if ((uint)pe.PageIndex < (uint)strPages.Length)
                        {
                            strPages[pe.PageIndex] = [.. pe.Values];
                        }
                    }
                }

                break;
        }

        target.RestoreFromRawBacking(
            entry.Rank,
            entry.Dim0,
            entry.Dim1,
            entry.Dim2,
            entry.TotalLength,
            entry.BackingInitialized,
            denseInt,
            intPages,
            denseStr,
            strPages);
    }

    private void RestoreDataTables(DataTableSaveStateEntry[] entries)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++) keep.Add(entries[i].Name);

        var existingNames = new List<string>(DataTables.TableNames);
        for (int i = 0; i < existingNames.Count; i++)
        {
            if (!keep.Contains(existingNames[i]))
            {
                DataTables.Release(existingNames[i]);
            }
        }

        for (int i = 0; i < entries.Length; i++)
        {
            DataTableSaveStateEntry e = entries[i];
            if (DataTables.FromXml(e.Name, e.SchemaXml, e.DataXml) == 0L)
            {
                throw new InvalidDataException($"Failed to restore DataTable '{e.Name}' from save state XML.");
            }

            if (DataTables.TryGetTable(e.Name) is { } dt)
            {
                dt.CaseSensitive = e.CaseSensitive;
            }

            if (e.IsSavedata || e.IsGlobal || e.IsStatic)
            {
                DataTables.RegisterVarExt(e.Name, e.IsSavedata, e.IsGlobal, e.IsStatic);
            }
        }
    }

    private void RestoreXmls(XmlSaveStateEntry[] entries)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++) keep.Add(entries[i].Key);

        var existingKeys = new List<string>(Xmls.DocumentKeys);
        for (int i = 0; i < existingKeys.Count; i++)
        {
            if (!keep.Contains(existingKeys[i]))
            {
                Xmls.Release(existingKeys[i]);
            }
        }

        for (int i = 0; i < entries.Length; i++)
        {
            XmlSaveStateEntry e = entries[i];
            Xmls.SetDocumentFromSnapshot(e.Key, e.OuterXml);
            if (e.IsSavedata || e.IsGlobal || e.IsStatic)
            {
                Xmls.RegisterVarExt(e.Key, e.IsSavedata, e.IsGlobal, initialXml: null, isStatic: e.IsStatic);
            }
        }
    }

    private void RestoreMaps(MapSaveStateEntry[] entries)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++) keep.Add(entries[i].Name);

        var existingNames = new List<string>(Maps.MapNames);
        for (int i = 0; i < existingNames.Count; i++)
        {
            if (!keep.Contains(existingNames[i]))
            {
                Maps.Release(existingNames[i]);
            }
        }

        for (int i = 0; i < entries.Length; i++)
        {
            MapSaveStateEntry e = entries[i];
            var dict = new Dictionary<string, string>(e.Entries.Length, StringComparer.Ordinal);
            for (int k = 0; k < e.Entries.Length; k++)
            {
                dict[e.Entries[k].Key] = e.Entries[k].Value;
            }

            Maps.SetMapFromSnapshot(e.Name, dict);
            if (e.IsSavedata || e.IsGlobal || e.IsStatic)
            {
                Maps.RegisterVarExt(e.Name, e.IsSavedata, e.IsGlobal, e.IsStatic);
            }
        }
    }
}
