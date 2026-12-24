using Hypera.Localization;
using Hypera.Persistence;
using SkiaSharp;

namespace Hypera.Rendering;

public sealed partial class GraphicsManager
{
    /// <summary>
    /// Pre-materialized graphics restore payload decoded/cloned prior to mutating live engine state
    /// so any corrupt PNG fails atomically without tearing down existing surfaces or leaking bitmaps.
    /// </summary>
    internal sealed class PreparedGraphicsRestore : IDisposable
    {
        private bool _disposed;
        private bool _committed;

        internal PreparedGraphicsRestore(
            List<(int Id, GraphicsSurface Surface)> surfaces,
            KeyValuePair<int, byte[]>[] memorySavedImages)
        {
            Surfaces = surfaces;
            MemorySavedImages = memorySavedImages;
        }

        internal List<(int Id, GraphicsSurface Surface)> Surfaces { get; }
        internal KeyValuePair<int, byte[]>[] MemorySavedImages { get; }

        internal void MarkCommitted() => _committed = true;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_committed)
            {
                for (int i = 0; i < Surfaces.Count; i++)
                {
                    Surfaces[i].Surface.Dispose();
                }

                Surfaces.Clear();
            }
        }
    }

    /// <summary>
    /// Captures an immutable, self-contained snapshot of all live offscreen <see cref="GraphicsSurface"/> instances
    /// (cloned directly in memory with zero PNG encoding overhead until serialized to <c>.hss</c>) plus
    /// <c>_memorySavedImages</c> (<c>GSAVE</c>/<c>GLOAD</c> memory cache).
    /// </summary>
    internal GraphicsSaveStateSnapshot CaptureSaveStateSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var surfaces = new List<GraphicsSurfaceSaveStateEntry>(_surfaces.Count);
        foreach (KeyValuePair<int, GraphicsSurface> kv in _surfaces.OrderBy(static p => p.Key))
        {
            GraphicsSurface s = kv.Value;
            if (s.IsDisposed)
            {
                continue;
            }

            surfaces.Add(new GraphicsSurfaceSaveStateEntry
            {
                Id = kv.Key,
                Width = s.Width,
                Height = s.Height,
                InstanceToken = s.InstanceToken,
                MutationVersion = s.MutationVersion,
                BrushColorArgb = RenderingColor.ToArgb(s.BrushColor),
                PenColorArgb = RenderingColor.ToArgb(s.PenColor),
                PenWidth = s.PenWidth,
                DashStyle = s.DashStyle,
                DashCap = s.DashCap,
                FontFamily = s.Font.FamilyName,
                FontSize = s.Font.Size,
                FontStyle = s.Font.Style,
                OwnedSurface = s.Clone(),
            });
        }

        var memImages = new List<KeyValuePair<int, byte[]>>(_memorySavedImages.Count);
        foreach (KeyValuePair<int, byte[]> kv in _memorySavedImages.OrderBy(static p => p.Key))
        {
            memImages.Add(new KeyValuePair<int, byte[]>(kv.Key, [.. kv.Value]));
        }

        return new GraphicsSaveStateSnapshot
        {
            Surfaces = [.. surfaces],
            MemorySavedImages = [.. memImages],
        };
    }

    /// <summary>
    /// Phase 1 (atomic prepare): clones or decodes all surfaces from <paramref name="snapshot"/> without touching
    /// live <see cref="GraphicsManager"/> state. Disposes all partial allocations if any surface fails to decode.
    /// </summary>
    internal PreparedGraphicsRestore PrepareSaveStateRestore(GraphicsSaveStateSnapshot snapshot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(snapshot);

        var rebuilt = new List<(int Id, GraphicsSurface Surface)>(snapshot.Surfaces.Length);
        try
        {
            for (int i = 0; i < snapshot.Surfaces.Length; i++)
            {
                GraphicsSurfaceSaveStateEntry entry = snapshot.Surfaces[i];
                GraphicsSurface restored = MaterializeSurfaceFromEntry(entry);
                rebuilt.Add((entry.Id, restored));
            }
        }
        catch
        {
            for (int i = 0; i < rebuilt.Count; i++)
            {
                rebuilt[i].Surface.Dispose();
            }

            throw;
        }

        return new PreparedGraphicsRestore(rebuilt, snapshot.MemorySavedImages);
    }

    /// <summary>
    /// Phase 2 (atomic commit): swaps live surfaces with <paramref name="prepared"/>, transferring evicted live
    /// surfaces into any active pre-load undo delta so accidental F4 Load State remains cleanly undoable.
    /// </summary>
    internal void CommitPreparedRestore(PreparedGraphicsRestore prepared)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(prepared);

        if (_surfaces.Count > 0)
        {
            foreach (KeyValuePair<int, GraphicsSurface> kv in _surfaces)
            {
                if (_activeUndoDelta is not null && !_activeUndoDelta.OriginalSurfaces.ContainsKey(kv.Key))
                {
                    _activeUndoDelta.OriginalSurfaces[kv.Key] = kv.Value;
                }
                else
                {
                    kv.Value.Dispose();
                }
            }

            _surfaces.Clear();
        }

        for (int i = 0; i < prepared.Surfaces.Count; i++)
        {
            (int id, GraphicsSurface surface) = prepared.Surfaces[i];
            _activeUndoDelta?.OriginalSurfaces.TryAdd(id, null);
            surface.InstanceToken = ++_nextSurfaceToken;
            _surfaces[id] = surface;
        }

        prepared.MarkCommitted();

        _memorySavedImages.Clear();
        for (int i = 0; i < prepared.MemorySavedImages.Length; i++)
        {
            KeyValuePair<int, byte[]> kv = prepared.MemorySavedImages[i];
            _memorySavedImages[kv.Key] = [.. kv.Value];
        }

        BumpGlobalMutationVersion();
    }

    /// <summary>
    /// Replaces all live offscreen graphics surfaces and memory-saved images from <paramref name="snapshot"/>.
    /// </summary>
    internal void RestoreSaveStateSnapshot(GraphicsSaveStateSnapshot snapshot)
    {
        using PreparedGraphicsRestore prepared = PrepareSaveStateRestore(snapshot);
        CommitPreparedRestore(prepared);
    }

    private GraphicsSurface MaterializeSurfaceFromEntry(GraphicsSurfaceSaveStateEntry entry)
    {
        GraphicsSurface surface;
        if (entry.OwnedSurface is { IsDisposed: false } owned)
        {
            surface = owned.Clone();
        }
        else
        {
            byte[] png = entry.GetOrEncodePng();
            using var ms = new MemoryStream(png, writable: false);
            IReadOnlyList<DecodedImageFrame> frames = ImageCodecDecoder.DecodeFrames(ms);
            if (frames.Count == 0)
            {
                throw new InvalidDataException(EngineText.Of("diag.runtime.surface_png_damaged", entry.Id));
            }

            SKBitmap chosen = frames[0].Bitmap;
            for (int i = 1; i < frames.Count; i++)
            {
                frames[i].Bitmap.Dispose();
            }

            surface = new GraphicsSurface(entry.Id, chosen, DefaultForeColor, DefaultFontName, DefaultFontSize);
        }

        surface.SetBrush(entry.BrushColorArgb);
        surface.SetPen(entry.PenColorArgb, entry.PenWidth);
        surface.SetDashStyle(entry.DashStyle, entry.DashCap);
        surface.SetFont(entry.FontFamily, entry.FontSize, entry.FontStyle);
        return surface;
    }
}
