using Hypera.Localization;
using Hypera.Persistence;
using SkiaSharp;

namespace Hypera.Rendering;

public sealed partial class SpriteRegistry
{
    /// <summary>
    /// Pre-materialized dynamic sprite restore payload decoded prior to mutating live registry state
    /// so corrupt PNG frames fail atomically without leaving live sprites partially modified or leaking bitmaps.
    /// </summary>
    internal sealed class PreparedSpritesRestore : IDisposable
    {
        private bool _disposed;
        private bool _committed;

        internal PreparedSpritesRestore(List<(string Key, SpriteDefinition Def, List<DecodedImageFrame>? PinnedFrames)> entries)
        {
            Entries = entries;
        }

        internal List<(string Key, SpriteDefinition Def, List<DecodedImageFrame>? PinnedFrames)> Entries { get; }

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
                for (int i = 0; i < Entries.Count; i++)
                {
                    if (Entries[i].PinnedFrames is { } frames)
                    {
                        DisposeFrames(frames);
                    }
                }

                Entries.Clear();
            }
        }
    }

    /// <summary>
    /// Captures all dynamically created sprites (<c>SPRITECREATE</c> / <c>SPRITEANIMECREATE</c> /
    /// <c>SPRITEANIMEADDFRAME</c> / <see cref="RegisterDecodedFrames"/>) including frame lists,
    /// graphics/file references, offsets, delays, and optional PNG-encoded memory frame bitmaps.
    /// Static CSV resource sprites loaded from VFS are omitted to keep save states compact.
    /// </summary>
    internal SpriteSaveStateSnapshot CaptureSaveStateSnapshot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var dynamicEntries = new List<DynamicSpriteSaveStateEntry>();
        foreach (KeyValuePair<string, SpriteDefinition> kv in _sprites.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            SpriteDefinition def = kv.Value;
            if (!def.IsDynamic)
            {
                continue;
            }

            var frames = new SpriteFrameSaveStateEntry[def.Frames.Count];
            for (int i = 0; i < def.Frames.Count; i++)
            {
                SpriteFrameSpec f = def.Frames[i];
                byte[]? staticPng = f.StaticBitmap is not null
                    ? ImageCodecDecoder.EncodeToPng(f.StaticBitmap)
                    : null;

                frames[i] = new SpriteFrameSaveStateEntry(
                    GraphicsId: f.GraphicsId,
                    SrcLeft: f.SourceRect.Left,
                    SrcTop: f.SourceRect.Top,
                    SrcRight: f.SourceRect.Right,
                    SrcBottom: f.SourceRect.Bottom,
                    PosX: f.PosX,
                    PosY: f.PosY,
                    DelayMs: f.DelayMs,
                    ImageFilePath: f.ImageFilePath,
                    ImageFrameIndex: f.ImageFrameIndex,
                    StaticBitmapPng: staticPng);
            }

            dynamicEntries.Add(new DynamicSpriteSaveStateEntry(
                Name: def.Name,
                Width: def.Width,
                Height: def.Height,
                PosX: def.PosX,
                PosY: def.PosY,
                IsAnimated: def.IsAnimated,
                Frames: frames));
        }

        return new SpriteSaveStateSnapshot([.. dynamicEntries]);
    }

    /// <summary>
    /// Phase 1 (atomic prepare): decodes any embedded static-bitmap PNG frames and builds replacement
    /// <see cref="SpriteDefinition"/>s without touching live <see cref="SpriteRegistry"/> state.
    /// </summary>
    internal PreparedSpritesRestore PrepareSaveStateRestore(SpriteSaveStateSnapshot snapshot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(snapshot);

        var rebuilt = new List<(string Key, SpriteDefinition Def, List<DecodedImageFrame>? PinnedFrames)>(snapshot.DynamicSprites.Length);
        try
        {
            for (int i = 0; i < snapshot.DynamicSprites.Length; i++)
            {
                DynamicSpriteSaveStateEntry entry = snapshot.DynamicSprites[i];
                var def = new SpriteDefinition(
                    entry.Name,
                    entry.Width,
                    entry.Height,
                    entry.PosX,
                    entry.PosY,
                    entry.IsAnimated,
                    isDynamic: true);

                List<DecodedImageFrame>? pinnedFrames = null;
                for (int f = 0; f < entry.Frames.Length; f++)
                {
                    SpriteFrameSaveStateEntry fs = entry.Frames[f];
                    SKBitmap? staticBitmap = null;
                    if (fs.StaticBitmapPng is { Length: > 0 } pngBytes)
                    {
                        using var ms = new MemoryStream(pngBytes, writable: false);
                        IReadOnlyList<DecodedImageFrame> decoded = ImageCodecDecoder.DecodeFrames(ms);
                        if (decoded.Count == 0)
                        {
                            throw new InvalidDataException(EngineText.Of("diag.runtime.sprite_png_damaged", f, entry.Name));
                        }

                        staticBitmap = decoded[0].Bitmap;
                        for (int k = 1; k < decoded.Count; k++)
                        {
                            decoded[k].Bitmap.Dispose();
                        }

                        pinnedFrames ??= [];
                        pinnedFrames.Add(new DecodedImageFrame(staticBitmap, fs.DelayMs));
                    }

                    def.AddFrame(new SpriteFrameSpec(
                        StaticBitmap: staticBitmap,
                        GraphicsId: fs.GraphicsId,
                        SourceRect: new SKRectI(fs.SrcLeft, fs.SrcTop, fs.SrcRight, fs.SrcBottom),
                        PosX: fs.PosX,
                        PosY: fs.PosY,
                        DelayMs: fs.DelayMs,
                        ImageFilePath: fs.ImageFilePath,
                        ImageFrameIndex: fs.ImageFrameIndex));
                }

                rebuilt.Add((entry.Name, def, pinnedFrames));
            }
        }
        catch
        {
            for (int i = 0; i < rebuilt.Count; i++)
            {
                if (rebuilt[i].PinnedFrames is { } frames)
                {
                    DisposeFrames(frames);
                }
            }

            throw;
        }

        return new PreparedSpritesRestore(rebuilt);
    }

    /// <summary>
    /// Phase 2 (atomic commit): replaces live dynamic sprites from <paramref name="prepared"/> while preserving
    /// static CSV resource sprites and recording mutations into any active pre-load undo delta.
    /// </summary>
    internal void CommitPreparedRestore(PreparedSpritesRestore prepared)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(prepared);

        var targetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < prepared.Entries.Count; i++)
        {
            targetKeys.Add(prepared.Entries[i].Key);
        }

        var toRemove = new List<string>();
        foreach (KeyValuePair<string, SpriteDefinition> kv in _sprites)
        {
            if (kv.Value.IsDynamic && !targetKeys.Contains(kv.Key))
            {
                toRemove.Add(kv.Key);
            }
        }

        for (int i = 0; i < toRemove.Count; i++)
        {
            RemoveSpriteInternal(toRemove[i]);
        }

        for (int i = 0; i < prepared.Entries.Count; i++)
        {
            (string key, SpriteDefinition def, List<DecodedImageFrame>? pinned) = prepared.Entries[i];
            if (pinned is not null)
            {
                string memKey = $"__mem__/{key}";
                lock (_cacheSync)
                {
                    if (_pinnedMemoryFrames.TryGetValue(memKey, out IReadOnlyList<DecodedImageFrame>? previous) &&
                        _activeUndoDelta is null)
                    {
                        DisposeFrames(previous);
                    }

                    _pinnedMemoryFrames[memKey] = pinned;
                }
            }

            SetSpriteInternal(key, def);
        }

        prepared.MarkCommitted();
    }

    /// <summary>
    /// Restores all dynamic sprites from <paramref name="snapshot"/>.
    /// </summary>
    internal void RestoreSaveStateSnapshot(SpriteSaveStateSnapshot snapshot)
    {
        using PreparedSpritesRestore prepared = PrepareSaveStateRestore(snapshot);
        CommitPreparedRestore(prepared);
    }
}
