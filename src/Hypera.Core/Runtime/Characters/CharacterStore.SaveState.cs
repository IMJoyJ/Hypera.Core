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
