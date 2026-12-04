using System.Runtime.CompilerServices;

namespace Hypera.Runtime;

/// <summary>
/// Per-turn dirty-slot reverse diff recording the original pre-mutation snapshot of each
/// <see cref="VariableSlotStorage"/> modified after an undo checkpoint was established.
/// Unmodified slots are never cloned or recorded.
/// </summary>
internal sealed class VariableUndoDelta
{
    internal Dictionary<int, VariableSlotStorage.SlotUndoSnapshot> OriginalSlots { get; } = [];

    internal int DirtySlotCount => OriginalSlots.Count;
}

/// <summary>
/// Shared mutable indirection owned by a <see cref="VariableStore"/> so every materialized
/// <see cref="VariableSlotStorage"/> can test whether an undo delta is active in a single field read.
/// </summary>
internal sealed class VariableUndoContext
{
    internal VariableUndoDelta? ActiveDelta;
}

public sealed partial class VariableSlotStorage
{
    private VariableUndoContext? _undoContext;
    private VariableUndoDelta? _lastRecordedUndoDelta;

    internal sealed record SlotUndoSnapshot(
        int SlotId,
        int Rank,
        int Dim0,
        int Dim1,
        int Dim2,
        int TotalLength,
        bool BackingInitialized,
        long[]? DenseInt,
        long[]?[]? IntPages,
        string?[]? DenseStr,
        string?[]?[]? StrPages);

    internal bool IsUndoTrackable => !IsCharaData && CalcKind == BuiltinCalcKind.None && !IsConst;

    /// <summary>
    /// True when the slot has diverged from its pristine uninitialized descriptor state
    /// (either backing arrays/pages are allocated, or the slot was explicitly cleared to zero/empty).
    /// </summary>
    internal bool HasLiveState => _backingInitialized || HasAllocatedStorage;

    internal bool BackingInitialized => _backingInitialized;
    internal int PageSizeElements => PageSize;
    internal long[]? RawDenseInt => _denseInt;
    internal long[]?[]? RawIntPages => _intPages;
    internal string?[]? RawDenseStr => _denseStr;
    internal string?[]?[]? RawStrPages => _strPages;

    internal bool OwnsDenseIntArray(long[] array) => ReferenceEquals(_denseInt, array);
    internal bool OwnsDenseStrArray(string[] array) => ReferenceEquals(_denseStr, array);

    internal void AttachUndoContext(VariableUndoContext? context) => _undoContext = context;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void NotifyBeforeMutation()
    {
        VariableUndoDelta? delta = _undoContext?.ActiveDelta;
        if (delta is not null && !ReferenceEquals(_lastRecordedUndoDelta, delta))
        {
            RecordBeforeMutationSlow(delta);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RecordBeforeMutationSlow(VariableUndoDelta delta)
    {
        _lastRecordedUndoDelta = delta;
        if (!IsUndoTrackable)
        {
            return;
        }

        if (!delta.OriginalSlots.ContainsKey(SlotId))
        {
            delta.OriginalSlots[SlotId] = CaptureUndoSnapshot();
        }
    }

    internal SlotUndoSnapshot CaptureUndoSnapshot() =>
        new(
            SlotId,
            Rank,
            Dim0,
            Dim1,
            Dim2,
            TotalLength,
            _backingInitialized,
            CloneIntArray(_denseInt),
            CloneIntPages(_intPages),
            CloneStrArray(_denseStr),
            CloneStrPages(_strPages));

    /// <summary>
    /// Captures an immutable deep snapshot of this slot's live storage for SaveState persistence
    /// without materializing sparse/paged buffers or triggering undo dirty tracking.
    /// </summary>
    internal SlotUndoSnapshot CaptureSaveStateSnapshot() => CaptureUndoSnapshot();

    /// <summary>
    /// Restores a popped undo delta snapshot directly (transferring array ownership back to this slot).
    /// Callers must detach the active undo delta before invoking this method.
    /// </summary>
    internal void RestoreUndoSnapshot(SlotUndoSnapshot snap)
    {
        Rank = snap.Rank;
        Dim0 = snap.Dim0;
        Dim1 = snap.Dim1;
        Dim2 = snap.Dim2;
        TotalLength = snap.TotalLength;
        _backingInitialized = snap.BackingInitialized;
        _denseInt = snap.DenseInt;
        _intPages = snap.IntPages;
        _denseStr = snap.DenseStr;
        _strPages = snap.StrPages;
        _lastRecordedUndoDelta = null;
    }

    /// <summary>
    /// Restores from a reusable immutable <see cref="SlotUndoSnapshot"/> (such as an in-memory SaveState),
    /// deep-cloning its backing arrays so the snapshot remains reusable across multiple restores and
    /// notifying any active pre-load undo delta before mutating.
    /// </summary>
    internal void RestoreSaveStateSnapshot(SlotUndoSnapshot snap)
    {
        NotifyBeforeMutation();
        Rank = snap.Rank;
        Dim0 = snap.Dim0;
        Dim1 = snap.Dim1;
        Dim2 = snap.Dim2;
        TotalLength = snap.TotalLength;
        _backingInitialized = snap.BackingInitialized;
        _denseInt = CloneIntArray(snap.DenseInt);
        _intPages = CloneIntPages(snap.IntPages);
        _denseStr = CloneStrArray(snap.DenseStr);
        _strPages = CloneStrPages(snap.StrPages);
    }

    /// <summary>
    /// Restores freshly deserialized raw backing buffers directly into this slot (zero double-copy),
    /// notifying any active pre-load undo delta before mutating.
    /// </summary>
    internal void RestoreFromRawBacking(
        int rank,
        int dim0,
        int dim1,
        int dim2,
        int totalLength,
        bool backingInitialized,
        long[]? denseInt,
        long[]?[]? intPages,
        string?[]? denseStr,
        string?[]?[]? strPages)
    {
        NotifyBeforeMutation();
        Rank = rank;
        Dim0 = dim0;
        Dim1 = dim1;
        Dim2 = dim2;
        TotalLength = totalLength;
        _backingInitialized = backingInitialized;
        _denseInt = denseInt;
        _intPages = intPages;
        _denseStr = denseStr;
        _strPages = strPages;
    }

    internal void ResetToUnallocated()
    {
        _denseInt = null;
        _intPages = null;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = false;
        _lastRecordedUndoDelta = null;
    }

    /// <summary>
    /// Resets this slot back to unallocated state during SaveState restore, recording its prior state
    /// into any active pre-load undo delta first. No-op when already unallocated and uninitialized.
    /// </summary>
    internal void ResetToUnallocatedForStateRestore()
    {
        if (!_backingInitialized && !HasAllocatedStorage)
        {
            return;
        }

        NotifyBeforeMutation();
        _denseInt = null;
        _intPages = null;
        _denseStr = null;
        _strPages = null;
        _backingInitialized = false;
    }

    /// <summary>
    /// CoW-splits this slot's live contiguous <see cref="long"/> array when an active <c>#DIM REF</c>
    /// aliases it at checkpoint capture time. The original array is preserved in <paramref name="delta"/>
    /// (matching the captured call frame's bound reference), while the live slot and live bound references
    /// advance to the returned clone.
    /// </summary>
    internal long[] SplitLiveDenseIntForUndoRef(VariableUndoDelta delta)
    {
        long[] original = _denseInt!;
        var liveCopy = new long[original.Length];
        original.AsSpan().CopyTo(liveCopy);

        if (IsUndoTrackable && !delta.OriginalSlots.ContainsKey(SlotId))
        {
            delta.OriginalSlots[SlotId] = new SlotUndoSnapshot(
                SlotId,
                Rank,
                Dim0,
                Dim1,
                Dim2,
                TotalLength,
                _backingInitialized,
                DenseInt: original,
                IntPages: null,
                DenseStr: null,
                StrPages: null);
        }

        _denseInt = liveCopy;
        _lastRecordedUndoDelta = delta;
        return liveCopy;
    }

    /// <summary>
    /// CoW-splits this slot's live contiguous <see cref="string"/> array when an active <c>#DIMS REF</c>
    /// aliases it at checkpoint capture time.
    /// </summary>
    internal string[] SplitLiveDenseStrForUndoRef(VariableUndoDelta delta)
    {
        string?[] original = _denseStr!;
        var liveCopy = new string[original.Length];
        for (int i = 0; i < original.Length; i++)
        {
            liveCopy[i] = original[i] ?? string.Empty;
        }

        if (IsUndoTrackable && !delta.OriginalSlots.ContainsKey(SlotId))
        {
            delta.OriginalSlots[SlotId] = new SlotUndoSnapshot(
                SlotId,
                Rank,
                Dim0,
                Dim1,
                Dim2,
                TotalLength,
                _backingInitialized,
                DenseInt: null,
                IntPages: null,
                DenseStr: original,
                StrPages: null);
        }

        _denseStr = liveCopy;
        _lastRecordedUndoDelta = delta;
        return liveCopy;
    }

    private static long[]? CloneIntArray(long[]? src)
    {
        if (src is null)
        {
            return null;
        }

        var copy = new long[src.Length];
        src.AsSpan().CopyTo(copy);
        return copy;
    }

    private static long[]?[]? CloneIntPages(long[]?[]? src)
    {
        if (src is null)
        {
            return null;
        }

        var pagesCopy = new long[]?[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            long[]? page = src[i];
            if (page is not null)
            {
                var pageCopy = new long[page.Length];
                page.AsSpan().CopyTo(pageCopy);
                pagesCopy[i] = pageCopy;
            }
        }

        return pagesCopy;
    }

    private static string?[]? CloneStrArray(string?[]? src)
    {
        if (src is null)
        {
            return null;
        }

        var copy = new string?[src.Length];
        src.AsSpan().CopyTo(copy);
        return copy;
    }

    private static string?[]?[]? CloneStrPages(string?[]?[]? src)
    {
        if (src is null)
        {
            return null;
        }

        var pagesCopy = new string?[]?[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            string?[]? page = src[i];
            if (page is not null)
            {
                var pageCopy = new string?[page.Length];
                page.AsSpan().CopyTo(pageCopy);
                pagesCopy[i] = pageCopy;
            }
        }

        return pagesCopy;
    }
}
