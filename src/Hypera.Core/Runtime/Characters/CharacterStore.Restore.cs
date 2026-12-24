using Hypera.Bytecode;
using Hypera.Localization;
using Hypera.Persistence;

namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    /// <summary>
    /// Builds the characters of a save state without changing the live ones. <see cref="PreparedRestore.Commit"/> then
    /// exchanges them and cannot fail.
    /// </summary>
    /// <exception cref="InvalidDataException">The state is damaged.</exception>
    internal PreparedRestore PrepareSaveStateRestore(CharacterStoreSaveStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new PreparedRestore(this, snapshot);
    }

    internal sealed class PreparedRestore
    {
        private readonly CharacterStore _store;
        private readonly Dictionary<string, CharacterSlotSchema> _resized = new(StringComparer.Ordinal);
        private readonly CharacterRecord[] _records;

        public PreparedRestore(CharacterStore store, CharacterStoreSaveStateSnapshot snapshot)
        {
            _store = store;

            // The saved arrays are matched to live ones by name, kind and rank. The saved numbers are not used.
            int[] intPlaces = MatchSchemas(snapshot.IntSchemas);
            int[] strPlaces = MatchSchemas(snapshot.StrSchemas);
            int intCount = store._intSchemas.Count;
            int strCount = store._strSchemas.Count;

            _records = new CharacterRecord[snapshot.Characters.Length];
            for (int c = 0; c < _records.Length; c++)
            {
                CharacterRecordSaveState saved = snapshot.Characters[c];
                var intSlots = new long[]?[intCount];
                foreach (CharacterIntSlotSaveState entry in saved.IntSlots)
                {
                    if ((uint)entry.DenseIndex < (uint)intPlaces.Length && intPlaces[entry.DenseIndex] is int place && place >= 0)
                    {
                        intSlots[place] = [.. entry.Values];
                    }
                }

                var strSlots = new string?[]?[strCount];
                foreach (CharacterStrSlotSaveState entry in saved.StrSlots)
                {
                    if ((uint)entry.DenseIndex < (uint)strPlaces.Length && strPlaces[entry.DenseIndex] is int place && place >= 0)
                    {
                        strSlots[place] = [.. entry.Values];
                    }
                }

                _records[c] = new CharacterRecord
                {
                    IntSlots = intSlots,
                    StrSlots = strSlots,
                    IntSlotEpochs = new uint[intCount],
                    StrSlotEpochs = new uint[strCount],
                    IsSp = saved.IsSp,
                };
            }
        }

        /// <summary>The array of a character that a <c>#DIM REF</c> parameter is bound to after the commit.</summary>
        public int Count => _records.Length;

        public bool TryGetReference(
            string name, VariableValueKind kind, int characterIndex, out long[]? ints, out string[]? strs)
        {
            ints = null;
            strs = null;
            if (!_store._schemasByName.TryGetValue(name, out CharacterSlotSchema? live)
                || (live.ValueKind == VariableValueKind.Str) != (kind == VariableValueKind.Str)
                || (uint)characterIndex >= (uint)_records.Length)
            {
                return false;
            }

            CharacterSlotSchema schema = _resized.GetValueOrDefault(live.Name, live);
            if (kind == VariableValueKind.Str)
            {
                strs = _store.EnsureFullStrArray(_records[characterIndex], schema);
            }
            else
            {
                ints = _store.EnsureFullIntArray(_records[characterIndex], schema);
            }

            return true;
        }

        public void Commit()
        {
            foreach (CharacterSlotSchema schema in _resized.Values)
            {
                (schema.ValueKind == VariableValueKind.Str ? _store._strSchemas : _store._intSchemas)[schema.DenseCharaVarIndex] = schema;
                _store._schemasByName[schema.Name] = schema;
                _store._slotLookup[schema.GlobalSlotId] = schema;
            }

            _store._characters.Clear();
            foreach (CharacterRecord record in _records)
            {
                // Stamped now, so that the next write does not copy an array that a reference holds.
                record.CowEpoch = _store._cowEpoch;
                Array.Fill(record.IntSlotEpochs, _store._cowEpoch);
                Array.Fill(record.StrSlotEpochs, _store._cowEpoch);
                _store._characters.Add(record);
            }
        }

        // For each saved array, its place among the live ones, or -1. A saved size that a script set at run time is
        // taken over.
        private int[] MatchSchemas(CharacterSlotSchema[] saved)
        {
            var places = new int[saved.Length];
            for (int i = 0; i < saved.Length; i++)
            {
                CharacterSlotSchema old = saved[i];
                places[i] = -1;
                if (!_store._schemasByName.TryGetValue(old.Name, out CharacterSlotSchema? now)
                    || now.ValueKind != old.ValueKind || now.SubRank != old.SubRank)
                {
                    continue;
                }

                places[i] = now.DenseCharaVarIndex;
                if (now.Dim0 != old.Dim0 || now.Dim1 != old.Dim1 || now.Dim2 != old.Dim2)
                {
                    int limit = SaveStateReadOptions.Default.MaxCollectionCount;
                    if (old.Dim0 < 0 || old.Dim1 < 0 || old.Dim2 < 0
                        || (double)old.Dim0 * old.Dim1 * old.Dim2 > limit)
                    {
                        throw new InvalidDataException($"Character variable '{old.Name}' has a size out of range.");
                    }

                    _resized[now.Name] = now with { Dim0 = old.Dim0, Dim1 = old.Dim1, Dim2 = old.Dim2 };
                }
            }

            return places;
        }
    }
}
