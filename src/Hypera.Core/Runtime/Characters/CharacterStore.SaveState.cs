using Hypera.Persistence;

namespace Hypera.Runtime;

public sealed partial class CharacterStore
{
    /// <summary>
    /// Captures a complete, self-contained, immutable save state snapshot of all character schemas and
    /// per-character variable arrays without mutating live CoW epochs or sharing live backing arrays.
    /// </summary>
    internal CharacterStoreSaveStateSnapshot CaptureSaveStateSnapshot()
    {
        var intSchemas = new CharacterSlotSchema[_intSchemas.Count];
        for (int i = 0; i < _intSchemas.Count; i++)
        {
            intSchemas[i] = _intSchemas[i];
        }

        var strSchemas = new CharacterSlotSchema[_strSchemas.Count];
        for (int i = 0; i < _strSchemas.Count; i++)
        {
            strSchemas[i] = _strSchemas[i];
        }

        var characters = new CharacterRecordSaveState[_characters.Count];
        for (int c = 0; c < _characters.Count; c++)
        {
            CharacterRecord rec = _characters[c];

            int nonNullInts = 0;
            for (int i = 0; i < rec.IntSlots.Length; i++)
            {
                if (rec.IntSlots[i] is not null)
                {
                    nonNullInts++;
                }
            }

            var savedInts = nonNullInts > 0 ? new CharacterIntSlotSaveState[nonNullInts] : [];
            int wi = 0;
            for (int i = 0; i < rec.IntSlots.Length; i++)
            {
                long[]? arr = rec.IntSlots[i];
                if (arr is not null)
                {
                    savedInts[wi++] = new CharacterIntSlotSaveState(i, [.. arr]);
                }
            }

            int nonNullStrs = 0;
            for (int i = 0; i < rec.StrSlots.Length; i++)
            {
                if (rec.StrSlots[i] is not null)
                {
                    nonNullStrs++;
                }
            }

            var savedStrs = nonNullStrs > 0 ? new CharacterStrSlotSaveState[nonNullStrs] : [];
            int ws = 0;
            for (int i = 0; i < rec.StrSlots.Length; i++)
            {
                string?[]? arr = rec.StrSlots[i];
                if (arr is not null)
                {
                    savedStrs[ws++] = new CharacterStrSlotSaveState(i, [.. arr]);
                }
            }

            characters[c] = new CharacterRecordSaveState(rec.IsSp, savedInts, savedStrs);
        }

        return new CharacterStoreSaveStateSnapshot(intSchemas, strSchemas, characters);
    }

    /// <summary>
    /// Restores all character schemas and character records from <paramref name="snapshot"/> into fresh live arrays
    /// so <paramref name="snapshot"/> stays immutable and reusable across repeated restores, and any prior CoW undo
    /// snapshot records remain untouched.
    /// </summary>
    internal void RestoreSaveStateSnapshot(CharacterStoreSaveStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // 1. Restore schemas (handles dynamic ResizeCharacterSlot or user-defined character dimensions).
        _intSchemas.Clear();
        _intSchemas.AddRange(snapshot.IntSchemas);
        _strSchemas.Clear();
        _strSchemas.AddRange(snapshot.StrSchemas);

        _schemasByName.Clear();
        Array.Clear(_slotLookup);
        for (int i = 0; i < _intSchemas.Count; i++)
        {
            CharacterSlotSchema s = _intSchemas[i];
            _schemasByName[s.Name] = s;
            EnsureSlotLookupCapacity(s.GlobalSlotId);
            _slotLookup[s.GlobalSlotId] = s;
            CacheBuiltinSlotId(s.Name, s.GlobalSlotId);
        }

        for (int i = 0; i < _strSchemas.Count; i++)
        {
            CharacterSlotSchema s = _strSchemas[i];
            _schemasByName[s.Name] = s;
            EnsureSlotLookupCapacity(s.GlobalSlotId);
            _slotLookup[s.GlobalSlotId] = s;
            CacheBuiltinSlotId(s.Name, s.GlobalSlotId);
        }

        // 2. Rebuild brand-new CharacterRecord instances stamped with the current _cowEpoch.
        _characters.Clear();
        int intCount = _intSchemas.Count;
        int strCount = _strSchemas.Count;

        for (int c = 0; c < snapshot.Characters.Length; c++)
        {
            CharacterRecordSaveState saved = snapshot.Characters[c];
            var intSlots = new long[]?[intCount];
            var intEpochs = new uint[intCount];
            for (int i = 0; i < saved.IntSlots.Length; i++)
            {
                CharacterIntSlotSaveState entry = saved.IntSlots[i];
                if ((uint)entry.DenseIndex < (uint)intCount)
                {
                    intSlots[entry.DenseIndex] = [.. entry.Values];
                    intEpochs[entry.DenseIndex] = _cowEpoch;
                }
            }

            var strSlots = new string?[]?[strCount];
            var strEpochs = new uint[strCount];
            for (int i = 0; i < saved.StrSlots.Length; i++)
            {
                CharacterStrSlotSaveState entry = saved.StrSlots[i];
                if ((uint)entry.DenseIndex < (uint)strCount)
                {
                    strSlots[entry.DenseIndex] = [.. entry.Values];
                    strEpochs[entry.DenseIndex] = _cowEpoch;
                }
            }

            _characters.Add(new CharacterRecord
            {
                IntSlots = intSlots,
                StrSlots = strSlots,
                IntSlotEpochs = intEpochs,
                StrSlotEpochs = strEpochs,
                IsSp = saved.IsSp,
                CowEpoch = _cowEpoch,
            });
        }
    }

    /// <summary>
    /// Registers every live per-character array reference into <paramref name="liveArrayToTarget"/> so active
    /// <c>#DIM REF</c> / <c>#DIMS REF</c> frame bindings pointing into a character slot can be encoded as
    /// canonical <see cref="BoundRefTargetKind.CharacterSlot"/> handles.
    /// </summary>
    internal void RegisterLiveArraysForBoundRefLookup(Dictionary<object, BoundRefTargetSaveState> liveArrayToTarget)
    {
        for (int c = 0; c < _characters.Count; c++)
        {
            CharacterRecord rec = _characters[c];
            int intLim = Math.Min(rec.IntSlots.Length, _intSchemas.Count);
            for (int i = 0; i < intLim; i++)
            {
                long[]? arr = rec.IntSlots[i];
                if (arr is not null)
                {
                    liveArrayToTarget.TryAdd(
                        arr,
                        new BoundRefTargetSaveState(
                            BoundRefTargetKind.CharacterSlot,
                            SlotId: _intSchemas[i].GlobalSlotId,
                            SlotName: _intSchemas[i].Name,
                            CharacterIndex: c));
                }
            }

            int strLim = Math.Min(rec.StrSlots.Length, _strSchemas.Count);
            for (int i = 0; i < strLim; i++)
            {
                string?[]? arr = rec.StrSlots[i];
                if (arr is not null)
                {
                    liveArrayToTarget.TryAdd(
                        arr,
                        new BoundRefTargetSaveState(
                            BoundRefTargetKind.CharacterSlot,
                            SlotId: _strSchemas[i].GlobalSlotId,
                            SlotName: _strSchemas[i].Name,
                            CharacterIndex: c));
                }
            }
        }
    }
}
