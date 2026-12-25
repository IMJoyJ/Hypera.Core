using System.Xml;
using Hypera.Bytecode;
using Hypera.Localization;
using Hypera.Persistence;

namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    /// <summary>
    /// Reads, checks and builds everything a save state holds for this store, without changing anything a script can
    /// see. <see cref="PreparedRestore.Commit"/> then exchanges it and cannot fail.
    /// </summary>
    /// <exception cref="InvalidDataException">The state is damaged.</exception>
    internal PreparedRestore PrepareSaveStateRestore(VariableStoreSaveStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var prepared = new PreparedRestore(this, snapshot);
        prepared.Build();
        return prepared;
    }

    private const int ReusedSlotCeiling = 1 << 24;

    internal sealed class PreparedRestore(VariableStore store, VariableStoreSaveStateSnapshot snapshot)
    {
        private sealed class Planned
        {
            public required VariableSlotStorage Target { get; init; }
            public bool IsNew { get; init; }
            public bool ShapeChanged { get; set; }
            public int Rank, Dim0, Dim1, Dim2, TotalLength;
            public bool Initialized;
            public long[]? DenseInt;
            public long[]?[]? IntPages;
            public string?[]? DenseStr;
            public string?[]?[]? StrPages;
        }

        private readonly Dictionary<VariableSlotStorage, Planned> _bySlot = new(snapshot.AllocatedSlots.Length, ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, Planned> _created = new(store._identComparer);
        private readonly HashSet<int> _takenIds = [];
        private readonly DataTableStore _tables = new();
        private readonly List<(XmlSaveStateEntry Entry, XmlDocument Document)> _xmls = [];
        private readonly List<(MapSaveStateEntry Entry, Dictionary<string, string> Values)> _maps = [];
        private int _nextSlotId = store._maxSlotId + 1;
        private int _nextPluginSlotId = store._maxPluginSlotId + 1;

        public void Build()
        {
            foreach (VariableSlotSaveStateEntry entry in snapshot.AllocatedSlots)
            {
                if (PlanEntry(entry) is not { } planned)
                {
                    continue;
                }

                Check(entry, planned.Target);
                planned.ShapeChanged = entry.Owner >= 0 && (planned.Target.Dim0 != entry.Dim0
                    || planned.Target.Dim1 != entry.Dim1 || planned.Target.Dim2 != entry.Dim2);
                if (planned.ShapeChanged)
                {
                    CopyIntoNewShape(planned, entry);
                }
                else
                {
                    SetBacking(planned, entry);
                }
            }

            foreach (DataTableSaveStateEntry e in snapshot.DataTables)
            {
                if (_tables.FromXml(e.Name, e.SchemaXml, e.DataXml) == 0L || _tables.TryGetTable(e.Name) is not { } table)
                {
                    throw new InvalidDataException(EngineText.Of("diag.runtime.datatable_restore", e.Name));
                }

                table.CaseSensitive = e.CaseSensitive;
            }

            foreach (XmlSaveStateEntry e in snapshot.Xmls)
            {
                _xmls.Add((e, XmlStore.ParseXml(e.OuterXml)));
            }

            foreach (MapSaveStateEntry e in snapshot.Maps)
            {
                var values = new Dictionary<string, string>(e.Entries.Length, StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> pair in e.Entries)
                {
                    values[pair.Key] = pair.Value;
                }

                _maps.Add((e, values));
            }

            if (snapshot.SfmtState.Length == SfmtRandom.N32 && (uint)snapshot.SfmtIndex > SfmtRandom.N32)
            {
                throw new InvalidDataException($"Random number position {snapshot.SfmtIndex} is out of range.");
            }
        }

        /// <summary>
        /// The array that a <c>#DIM REF</c> parameter is bound to once this has been committed. A variable of a plugin
        /// is only given when it is linked with the kind and shape that the saved frame knew.
        /// </summary>
        public bool TryGetReference(
            string name, VariableValueKind kind, bool ofPlugin, int length, out long[]? ints, out string[]? strs)
        {
            ints = null;
            strs = null;
            bool isStr = kind == VariableValueKind.Str;
            if (FindTarget(name) is not { } planned
                || !planned.Target.IsUndoTrackable
                || (planned.Target.ValueKind == VariableValueKind.Str) != isStr
                || ofPlugin != (planned.Target.SlotId >= Plugins.LinkedPlugins.FirstPluginSlot)
                || ofPlugin && (planned.ShapeChanged || planned.TotalLength != length))
            {
                return false;
            }

            VariableSlotStorage scratch = Scratch(planned.Target);
            Apply(planned, scratch);
            if (isStr)
            {
                strs = scratch.StrData!;
                planned.DenseStr = strs;
                planned.StrPages = null;
            }
            else
            {
                ints = scratch.IntData!;
                planned.DenseInt = ints;
                planned.IntPages = null;
            }

            planned.Initialized = true;
            return true;
        }

        public void Commit()
        {
            foreach (Planned planned in _created.Values)
            {
                store.StoreSlotAt(planned.Target.SlotId, planned.Target, registerLocalName: true);
                store._dynamicSlotVersion++;
            }

            foreach (VariableSlotStorage? slot in store._hotSlots)
            {
                Reset(slot);
            }

            foreach (VariableSlotStorage slot in store._coldSlots.Values)
            {
                Reset(slot);
            }

            foreach (Planned planned in _bySlot.Values)
            {
                Apply(planned, planned.Target);
            }

            if (snapshot.SfmtState.Length == SfmtRandom.N32)
            {
                store.Random.RestoreSfmtSnapshot(new SfmtRandomSnapshot([.. snapshot.SfmtState], snapshot.SfmtIndex));
            }

            CommitContainers();
            store.ContextLineCount = snapshot.ContextLineCount;
            store.LastInputWasTimeout = snapshot.LastInputWasTimeout;
            store.WindowTitle = snapshot.WindowTitle;
            store.LastLoadNo = snapshot.LastLoadNo;
            store.LastLoadVersion = snapshot.LastLoadVersion;
            store.LastLoadText = snapshot.LastLoadText;

            void Reset(VariableSlotStorage? slot)
            {
                if (slot is not null && slot.IsUndoTrackable && slot.HasLiveState && !_bySlot.ContainsKey(slot))
                {
                    slot.ResetToUnallocatedForStateRestore();
                }
            }
        }

        private void CommitContainers()
        {
            foreach (string name in store.DataTables.TableNames.ToArray())
            {
                if (_tables.TryGetTable(name) is null)
                {
                    store.DataTables.Release(name);
                }
            }

            foreach (DataTableSaveStateEntry e in snapshot.DataTables)
            {
                store.DataTables.Adopt(e.Name, _tables);
                if (e.IsSavedata || e.IsGlobal || e.IsStatic)
                {
                    store.DataTables.RegisterVarExt(e.Name, e.IsSavedata, e.IsGlobal, e.IsStatic);
                }
            }

            var keep = new HashSet<string>(_xmls.Select(static x => x.Entry.Key), StringComparer.Ordinal);
            foreach (string key in store.Xmls.DocumentKeys.ToArray())
            {
                if (!keep.Contains(key))
                {
                    store.Xmls.Release(key);
                }
            }

            foreach ((XmlSaveStateEntry e, XmlDocument document) in _xmls)
            {
                store.Xmls.SetDocument(e.Key, document);
                if (e.IsSavedata || e.IsGlobal || e.IsStatic)
                {
                    store.Xmls.RegisterVarExt(e.Key, e.IsSavedata, e.IsGlobal, initialXml: null, isStatic: e.IsStatic);
                }
            }

            keep = new HashSet<string>(_maps.Select(static m => m.Entry.Name), StringComparer.Ordinal);
            foreach (string name in store.Maps.MapNames.ToArray())
            {
                if (!keep.Contains(name))
                {
                    store.Maps.Release(name);
                }
            }

            foreach ((MapSaveStateEntry e, Dictionary<string, string> values) in _maps)
            {
                store.Maps.SetMapFromSnapshot(e.Name, values);
                if (e.IsSavedata || e.IsGlobal || e.IsStatic)
                {
                    store.Maps.RegisterVarExt(e.Name, e.IsSavedata, e.IsGlobal, e.IsStatic);
                }
            }
        }

        // Names alone say which variable a saved value belongs to. The saved number only places a slot that has to be
        // created, so that the game numbers its run-time slots the same way again.
        private Planned? PlanEntry(VariableSlotSaveStateEntry entry)
        {
            bool ofPlugin = entry.Owner >= 0;
            if (_created.TryGetValue(entry.Name, out Planned? created))
            {
                return Matches(created.Target, entry, ofPlugin) ? created : null;
            }

            if (store.TryResolveExistingSlot(entry.Name, out int id) && store.TryGetSlot(id) is { } slot)
            {
                return Matches(slot, entry, ofPlugin) && slot.IsUndoTrackable ? Plan(slot) : null;
            }

            // A variable of a plugin that is not linked is dropped.
            if (!entry.IsDynamicSlot && entry.Scope != VariableScopeKind.FunctionStatic
                || ofPlugin != (store._module?.Linked?.OwnerOfFunctionStatic(entry.Name) is not null))
            {
                return null;
            }

            int targetId = ofPlugin ? _nextPluginSlotId
                : (uint)entry.SlotId < ReusedSlotCeiling && store.TryGetSlot(entry.SlotId) is null
                    && !_takenIds.Contains(entry.SlotId) ? entry.SlotId
                : _nextSlotId;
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
            return storage.IsUndoTrackable ? Create(storage) : null;

            static bool Matches(VariableSlotStorage target, VariableSlotSaveStateEntry entry, bool ofPlugin) =>
                ofPlugin == (target.SlotId >= Plugins.LinkedPlugins.FirstPluginSlot)
                && target.ValueKind == entry.ValueKind && target.Rank == entry.Rank;
        }

        // A referenced variable that the state holds no values for has its declared ones after the load.
        private Planned? FindTarget(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            if (_created.TryGetValue(name, out Planned? created))
            {
                return created;
            }

            if (store.TryResolveExistingSlot(name, out int id) && store.TryGetSlot(id) is { } slot)
            {
                return slot.IsUndoTrackable ? Plan(slot) : null;
            }

            if (!store.TryMatchDefaultFunctionStatic(name, out VariableValueKind kind, out int length))
            {
                return null;
            }

            bool ofPlugin = store._module?.Linked?.OwnerOfFunctionStatic(name) is not null;
            return Create(new VariableSlotStorage
            {
                SlotId = ofPlugin ? _nextPluginSlotId : _nextSlotId,
                Name = name,
                ValueKind = kind,
                Scope = VariableScopeKind.FunctionStatic,
                Rank = 1,
                Dim0 = length,
                Dim1 = 1,
                Dim2 = 1,
                TotalLength = length,
            });
        }

        private Planned Plan(VariableSlotStorage target)
        {
            if (!_bySlot.TryGetValue(target, out Planned? planned))
            {
                planned = new Planned
                {
                    Target = target,
                    Rank = target.Rank,
                    Dim0 = target.Dim0,
                    Dim1 = target.Dim1,
                    Dim2 = target.Dim2,
                    TotalLength = target.TotalLength,
                };
                _bySlot.Add(target, planned);
            }

            return planned;
        }

        private Planned Create(VariableSlotStorage storage)
        {
            var planned = new Planned
            {
                Target = storage,
                IsNew = true,
                Rank = storage.Rank,
                Dim0 = storage.Dim0,
                Dim1 = storage.Dim1,
                Dim2 = storage.Dim2,
                TotalLength = storage.TotalLength,
            };
            _created.Add(storage.Name, planned);
            _takenIds.Add(storage.SlotId);
            _bySlot.Add(storage, planned);
            if (storage.SlotId >= Plugins.LinkedPlugins.FirstPluginSlot)
            {
                _nextPluginSlotId = Math.Max(_nextPluginSlotId, storage.SlotId + 1);
            }
            else
            {
                _nextSlotId = Math.Max(_nextSlotId, storage.SlotId + 1);
            }

            return planned;
        }

        // A damaged file must not leave an array that its shape does not describe.
        private static void Check(VariableSlotSaveStateEntry entry, VariableSlotStorage target)
        {
            int length = entry.TotalLength;
            bool sound = entry.Dim0 >= 0 && entry.Dim1 >= 0 && entry.Dim2 >= 0 && length >= 0
                && (length <= target.TotalLength || length <= SaveStateReadOptions.Default.MaxCollectionCount);
            int pageSize = target.PageSizeElements;
            int pageCount = sound ? (int)(((long)length + pageSize - 1) / pageSize) : 0;

            if (sound && entry.Encoding is VariableSlotStorageEncoding.PagedInt or VariableSlotStorageEncoding.PagedStr)
            {
                sound = PagesFit(entry, length, pageSize, pageCount);
            }

            if (!sound)
            {
                throw new InvalidDataException($"Variable '{entry.Name}' has a shape that its values do not have.");
            }
        }

        private static bool PagesFit(VariableSlotSaveStateEntry entry, int length, int pageSize, int pageCount)
        {
            return entry.Encoding == VariableSlotStorageEncoding.PagedInt
                ? entry.IntPageCount == pageCount && (entry.IntPages ?? []).All(p =>
                    (uint)p.PageIndex < (uint)pageCount && Fits(p.PageIndex, p.Values.Length))
                : entry.StrPageCount == pageCount && (entry.StrPages ?? []).All(p =>
                    (uint)p.PageIndex < (uint)pageCount && Fits(p.PageIndex, p.Values.Length));

            bool Fits(int page, int values) => values <= pageSize && values >= Math.Min(pageSize, length - (page * pageSize));
        }

        private static void SetBacking(Planned planned, VariableSlotSaveStateEntry entry)
        {
            planned.Rank = entry.Rank;
            planned.Dim0 = entry.Dim0;
            planned.Dim1 = entry.Dim1;
            planned.Dim2 = entry.Dim2;
            planned.TotalLength = entry.TotalLength;
            planned.Initialized = entry.BackingInitialized;
            planned.DenseInt = null;
            planned.IntPages = null;
            planned.DenseStr = null;
            planned.StrPages = null;

            // The arrays are copied, so that the state can be restored again.
            switch (entry.Encoding)
            {
                case VariableSlotStorageEncoding.DenseInt when entry.DenseInt is not null:
                    planned.DenseInt = [.. entry.DenseInt];
                    break;

                case VariableSlotStorageEncoding.PagedInt:
                    planned.IntPages = new long[]?[entry.IntPageCount];
                    foreach (PagedIntEntry page in entry.IntPages ?? [])
                    {
                        planned.IntPages[page.PageIndex] = [.. page.Values];
                    }

                    break;

                case VariableSlotStorageEncoding.DenseStr when entry.DenseStr is not null:
                    planned.DenseStr = [.. entry.DenseStr];
                    break;

                case VariableSlotStorageEncoding.PagedStr:
                    planned.StrPages = new string?[]?[entry.StrPageCount];
                    foreach (PagedStrEntry page in entry.StrPages ?? [])
                    {
                        planned.StrPages[page.PageIndex] = [.. page.Values];
                    }

                    break;
            }
        }

        private static void Apply(Planned planned, VariableSlotStorage target) =>
            target.RestoreFromRawBacking(
                planned.Rank,
                planned.Dim0,
                planned.Dim1,
                planned.Dim2,
                planned.TotalLength,
                planned.Initialized,
                planned.DenseInt,
                planned.IntPages,
                planned.DenseStr,
                planned.StrPages);

        // A slot of no store, to read and build values with.
        private static VariableSlotStorage Scratch(VariableSlotStorage like) => new()
        {
            SlotId = like.SlotId,
            Name = like.Name,
            ValueKind = like.ValueKind,
            Scope = like.Scope,
            InitialIntValues = like.InitialIntValues,
            InitialStrValues = like.InitialStrValues,
        };

        // An updated plugin keeps the shape it declares now, and takes the old values where the indexes still exist.
        private static void CopyIntoNewShape(Planned planned, VariableSlotSaveStateEntry entry)
        {
            var saved = new Planned { Target = planned.Target };
            SetBacking(saved, entry);
            var old = new VariableSlotStorage
            {
                SlotId = planned.Target.SlotId,
                Name = entry.Name,
                ValueKind = entry.ValueKind,
                Scope = entry.Scope,
            };
            Apply(saved, old);

            VariableSlotStorage now = Scratch(planned.Target);
            now.RestoreFromRawBacking(
                planned.Target.Rank, planned.Target.Dim0, planned.Target.Dim1, planned.Target.Dim2,
                planned.Target.TotalLength, false, null, null, null, null);
            if (entry.BackingInitialized)
            {
                for (int i = 0; i < Math.Min(entry.Dim0, now.Dim0); i++)
                {
                    for (int j = 0; j < Math.Min(entry.Dim1, now.Dim1); j++)
                    {
                        for (int k = 0; k < Math.Min(entry.Dim2, now.Dim2); k++)
                        {
                            int from = (((i * entry.Dim1) + j) * entry.Dim2) + k;
                            int to = (((i * now.Dim1) + j) * now.Dim2) + k;
                            if (entry.ValueKind == VariableValueKind.Str)
                            {
                                now.WriteStrFlat(to, old.ReadStrFlat(from));
                            }
                            else
                            {
                                now.WriteIntFlat(to, old.ReadIntFlat(from));
                            }
                        }
                    }
                }
            }

            VariableSlotStorage.SlotUndoSnapshot built = now.CaptureSaveStateSnapshot();
            planned.Rank = built.Rank;
            planned.Dim0 = built.Dim0;
            planned.Dim1 = built.Dim1;
            planned.Dim2 = built.Dim2;
            planned.TotalLength = built.TotalLength;
            planned.Initialized = built.BackingInitialized;
            planned.DenseInt = built.DenseInt;
            planned.IntPages = built.IntPages;
            planned.DenseStr = built.DenseStr;
            planned.StrPages = built.StrPages;
        }
    }
}
