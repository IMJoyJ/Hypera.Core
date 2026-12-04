namespace Hypera.Runtime;

public sealed partial class VariableStore
{
    private static readonly DataTableStore s_emptyDataTables = new();
    private static readonly XmlStore s_emptyXmls = new();
    private static readonly MapStore s_emptyMaps = new();

    private readonly VariableUndoContext _undoContext = new();

    internal VariableUndoDelta? ActiveUndoDelta => _undoContext.ActiveDelta;

    internal sealed record VariableStoreUndoSnapshot(
        VariableUndoDelta Delta,
        CharacterStore.CharacterStoreUndoSnapshot Characters,
        SfmtRandomSnapshot SfmtRandom,
        DataTableStore? DataTables,
        XmlStore? Xmls,
        MapStore? Maps,
        long ContextLineCount,
        bool LastInputWasTimeout,
        string WindowTitle,
        long LastLoadNo,
        long LastLoadVersion,
        string LastLoadText);

    /// <summary>
    /// Begins a new dirty-slot undo delta without eagerly cloning any unmodified non-character slots.
    /// Subsequent mutations to any <see cref="VariableSlotStorage"/> lazily record their pre-mutation state
    /// once per active turn into <see cref="VariableStoreUndoSnapshot.Delta"/>.
    /// </summary>
    internal VariableStoreUndoSnapshot CaptureUndoSnapshot()
    {
        var delta = new VariableUndoDelta();
        _undoContext.ActiveDelta = delta;

        return new VariableStoreUndoSnapshot(
            Delta: delta,
            Characters: _characters.CaptureCowSnapshot(),
            SfmtRandom: Random.CaptureSfmtSnapshot(),
            DataTables: DataTables.Count > 0 ? DataTables.CloneSnapshot() : null,
            Xmls: Xmls.Count > 0 ? Xmls.CloneSnapshot() : null,
            Maps: Maps.Count > 0 ? Maps.CloneSnapshot() : null,
            ContextLineCount: ContextLineCount,
            LastInputWasTimeout: LastInputWasTimeout,
            WindowTitle: WindowTitle,
            LastLoadNo: LastLoadNo,
            LastLoadVersion: LastLoadVersion,
            LastLoadText: LastLoadText);
    }

    internal void DetachUndoDelta() => _undoContext.ActiveDelta = null;

    /// <summary>
    /// Detaches an uncommitted undo delta (e.g. rejected <c>BINPUT</c>) and re-attaches the previous
    /// checkpoint's delta if one remains on the undo stack, preserving any pre-mutation snapshots recorded
    /// during the aborted input transition.
    /// </summary>
    internal void DiscardUndoDelta(VariableUndoDelta? discarded, VariableUndoDelta? nextActiveDelta)
    {
        if (discarded is not null)
        {
            if (nextActiveDelta is not null)
            {
                foreach (KeyValuePair<int, VariableSlotStorage.SlotUndoSnapshot> kv in discarded.OriginalSlots)
                {
                    nextActiveDelta.OriginalSlots.TryAdd(kv.Key, kv.Value);
                }
            }

            discarded.OriginalSlots.Clear();
        }

        _undoContext.ActiveDelta = nextActiveDelta;
    }

    /// <summary>
    /// Reverts all dirty non-character slots recorded in <paramref name="snapshot"/>, restores CoW characters,
    /// SFMT RNG, DataTable/Xml/Map containers, and scalar metadata, then re-attaches
    /// <paramref name="nextActiveDelta"/> (the new top of the undo stack, or null when empty).
    /// </summary>
    internal void RestoreUndoSnapshot(VariableStoreUndoSnapshot snapshot, VariableUndoDelta? nextActiveDelta = null)
    {
        // Detach before mutating slots so restoration never records into any delta.
        _undoContext.ActiveDelta = null;

        foreach (KeyValuePair<int, VariableSlotStorage.SlotUndoSnapshot> kv in snapshot.Delta.OriginalSlots)
        {
            if (TryGetSlot(kv.Key) is { } targetSlot)
            {
                targetSlot.RestoreUndoSnapshot(kv.Value);
            }
        }

        snapshot.Delta.OriginalSlots.Clear();

        _characters.RestoreCowSnapshot(snapshot.Characters);

        // Restore SFMT-19937 deterministic RNG state ONLY; intentionally leaves System.Random (UseNewRandom / RandNew) untouched.
        Random.RestoreSfmtSnapshot(snapshot.SfmtRandom);

        if (snapshot.DataTables is not null)
        {
            DataTables.RestoreFrom(snapshot.DataTables);
        }
        else if (DataTables.Count > 0)
        {
            DataTables.RestoreFrom(s_emptyDataTables);
        }

        if (snapshot.Xmls is not null)
        {
            Xmls.RestoreFrom(snapshot.Xmls);
        }
        else if (Xmls.Count > 0)
        {
            Xmls.RestoreFrom(s_emptyXmls);
        }

        if (snapshot.Maps is not null)
        {
            Maps.RestoreFrom(snapshot.Maps);
        }
        else if (Maps.Count > 0)
        {
            Maps.RestoreFrom(s_emptyMaps);
        }

        ContextLineCount = snapshot.ContextLineCount;
        LastInputWasTimeout = snapshot.LastInputWasTimeout;
        WindowTitle = snapshot.WindowTitle;
        LastLoadNo = snapshot.LastLoadNo;
        LastLoadVersion = snapshot.LastLoadVersion;
        LastLoadText = snapshot.LastLoadText;

        _undoContext.ActiveDelta = nextActiveDelta;
    }

    internal VariableSlotStorage? FindSlotOwningDenseIntArray(long[] array)
    {
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is not null && slot.OwnsDenseIntArray(array))
            {
                return slot;
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            if (slot.OwnsDenseIntArray(array))
            {
                return slot;
            }
        }

        return null;
    }

    internal VariableSlotStorage? FindSlotOwningDenseStrArray(string[] array)
    {
        for (int i = 0; i < _hotSlots.Length; i++)
        {
            VariableSlotStorage? slot = _hotSlots[i];
            if (slot is not null && slot.OwnsDenseStrArray(array))
            {
                return slot;
            }
        }

        foreach (VariableSlotStorage slot in _coldSlots.Values)
        {
            if (slot.OwnsDenseStrArray(array))
            {
                return slot;
            }
        }

        return null;
    }

    internal bool TrySplitLiveSlotForIntRef(VariableUndoDelta delta, long[] arrayRef, out long[]? newLiveArray)
    {
        if (FindSlotOwningDenseIntArray(arrayRef) is { } slot)
        {
            newLiveArray = slot.SplitLiveDenseIntForUndoRef(delta);
            return true;
        }

        newLiveArray = null;
        return false;
    }

    internal bool TrySplitLiveSlotForStrRef(VariableUndoDelta delta, string[] arrayRef, out string[]? newLiveArray)
    {
        if (FindSlotOwningDenseStrArray(arrayRef) is { } slot)
        {
            newLiveArray = slot.SplitLiveDenseStrForUndoRef(delta);
            return true;
        }

        newLiveArray = null;
        return false;
    }
}
