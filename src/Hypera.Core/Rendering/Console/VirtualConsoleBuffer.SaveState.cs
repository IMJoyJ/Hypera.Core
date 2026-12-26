namespace Hypera.Rendering;

public sealed partial class VirtualConsoleBuffer
{
    /// <summary>
    /// Captures a complete immutable save state snapshot of all physical lines, background/CBG/island layers,
    /// pending HTML/styled-run buffers, counters, viewport, style, and tooltip state.
    /// </summary>
    internal ConsoleBufferUndoSnapshot CaptureSaveStateSnapshot() =>
        CaptureStateSnapshotCore(physicalLines: _physicalLines.ToArray(), lineDelta: null);

    /// <summary>
    /// Restores the console buffer from an immutable save state snapshot without mutating the snapshot,
    /// invalidating pending layout caches and bumping visual mutation counters for immediate redraw.
    /// </summary>
    internal void RestoreSaveStateSnapshot(ConsoleBufferUndoSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _activeUndoDelta?.RecordFullReset(_physicalLines);
        _physicalLines.ReplaceAll(snapshot.PhysicalLines);
        RestoreStateMetadata(snapshot);
    }
}
