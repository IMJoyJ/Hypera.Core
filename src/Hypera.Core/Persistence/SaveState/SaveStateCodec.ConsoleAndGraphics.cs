using Hypera.Rendering;

namespace Hypera.Persistence;

public static partial class SaveStateCodec
{
    private static ReadOnlySpan<byte> ConsoleTag => "CONS"u8;
    private static ReadOnlySpan<byte> GraphicsTag => "GRFX"u8;
    private static ReadOnlySpan<byte> SpritesTag => "SPRT"u8;

    private static void WriteConsoleSection(PayloadWriter w, VirtualConsoleBuffer.ConsoleBufferUndoSnapshot c)
    {
        WriteTag(w, ConsoleTag);

        WriteConsoleLines(w, c.PhysicalLines);

        w.Write(c.BackgroundImages.Length);
        for (int i = 0; i < c.BackgroundImages.Length; i++)
        {
            BackgroundImageLayer bg = c.BackgroundImages[i];
            WriteString(w, bg.SpriteName);
            w.Write(bg.Depth);
            w.Write(bg.Opacity);
            w.Write(bg.OffsetX);
            w.Write(bg.OffsetY);
            w.Write(bg.ScalePercent);
            w.Write(bg.RotationDegrees);
            w.Write(bg.TransformOpacity);
        }

        w.Write(c.CbgLayers.Length);
        for (int i = 0; i < c.CbgLayers.Length; i++)
        {
            CbgLayer layer = c.CbgLayers[i];
            w.Write(layer.Depth);
            w.Write(layer.X);
            w.Write(layer.Y);
            w.Write(layer.GraphicsId.HasValue);
            if (layer.GraphicsId.HasValue) w.Write(layer.GraphicsId.Value);
            WriteNullableString(w, layer.SpriteName);
            WriteNullableString(w, layer.HoverSpriteName);
            w.Write(layer.IsButton);
            w.Write(layer.ButtonValue);
            WriteNullableString(w, layer.Tooltip);
        }

        w.Write(c.IslandLayers.Length);
        for (int i = 0; i < c.IslandLayers.Length; i++)
        {
            HtmlIslandLayer island = c.IslandLayers[i];
            w.Write(island.Depth);
            WriteConsoleLines(w, island.Lines);
        }

        WriteString(w, c.PendingHtml);
        w.Write(c.PendingEffects?.Length ?? 0);
        foreach (HtmlEffectSpan span in c.PendingEffects ?? [])
        {
            w.Write(span.Start);
            w.Write(span.End);
            w.Write(span.OutlineRgba);
            w.Write(span.OutlineWidth);
            w.Write(span.BackgroundRgba);
        }

        w.Write(c.PendingStyledRuns.Length);
        for (int i = 0; i < c.PendingStyledRuns.Length; i++)
        {
            VirtualConsoleBuffer.PendingStyledRun run = c.PendingStyledRuns[i];
            WriteString(w, run.Text);
            WriteString(w, run.FontFamily);
            w.Write(run.ForeColorRgba);
            w.Write(run.FocusColorRgba);
            w.Write((byte)run.FontStyle);
            w.Write(run.OutlineRgba);
            w.Write(run.OutlineWidth);
            w.Write(run.BackgroundRgba);
        }

        w.Write(c.NextLogicalLineId);
        w.Write(c.ButtonGeneration);
        w.Write(c.LogicalLineCount);
        w.Write(c.TotalPhysicalLineNo);
        w.Write(c.ScrollOffsetLines);
        w.Write(c.PendingInPlaceReplacement);
        w.Write(c.CbgButtonMapGraphicsId.HasValue);
        if (c.CbgButtonMapGraphicsId.HasValue) w.Write(c.CbgButtonMapGraphicsId.Value);

        // TooltipState
        TooltipState tt = c.Tooltip;
        WriteNullableString(w, tt.ActiveText);
        w.Write(tt.AnchorX);
        w.Write(tt.AnchorY);
        w.Write(tt.ForeColorRgba);
        w.Write(tt.BackColorRgba);
        WriteNullableString(w, tt.FontFamily);
        w.Write(tt.FontSize);
        w.Write(tt.DelayMs);
        w.Write(tt.DurationMs);
        w.Write(tt.CustomEnabled);
        w.Write(tt.Format);
        w.Write(tt.ImageEnabled);

        // Viewport & Style
        w.Write(c.Viewport.LogicalWidth);
        w.Write(c.Viewport.LogicalHeight);
        w.Write(c.Viewport.FontSize);
        w.Write(c.Viewport.LineHeight);
        WriteString(w, c.CurrentFontFamily);
        w.Write(c.CurrentForeColorRgba);
        w.Write(c.CurrentBackColorRgba);
        w.Write(c.FocusColorRgba);
        w.Write((byte)c.Alignment);
        w.Write((byte)c.FontStyle);
        w.Write((byte)c.SamplingMode);
        w.Write(c.ReplaceBackslashWithYen);
        w.Write(c.ButtonWrap);
        w.Write(c.ExpandTabs);
        w.Write(c.LastOutputWasInPlaceReplacement);

        // Only the target of a transition is saved: the host's animation clock starts over in another session.
        w.Write(c.Overlay is not null);
        if (c.Overlay is { } overlay) w.Write(overlay.ToRgba);
        w.Write(c.TextOutlineRgba);
        w.Write(c.TextOutlineWidth);
        w.Write(c.TextBackgroundRgba);
    }

    private static int ReadOutlineWidth(PayloadReader r)
    {
        int width = r.ReadInt32();
        if (width is < 0 or > VirtualConsoleBuffer.MaxTextOutlineWidth)
        {
            throw new SaveStateFormatException(SaveStateRestoreFailureReason.CorruptPayload, $"Invalid outline width: {width}.");
        }

        return width;
    }

    private static VirtualConsoleBuffer.ConsoleBufferUndoSnapshot ReadConsoleSection(PayloadReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, ConsoleTag, "Console");

        ConsoleLine[] physicalLines = ReadConsoleLines(r, opts, depth: 0);

        int bgCount = ReadBoundedCount(r, opts.MaxCollectionCount, "BackgroundImages count");
        var bgImages = new BackgroundImageLayer[bgCount];
        for (int i = 0; i < bgCount; i++)
        {
            bgImages[i] = new BackgroundImageLayer(
                ReadString(r, opts),
                r.ReadInt32(),
                r.ReadSingle(),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadInt32(),
                r.ReadByte());
        }

        int cbgCount = ReadBoundedCount(r, opts.MaxCollectionCount, "CbgLayers count");
        var cbgLayers = new CbgLayer[cbgCount];
        for (int i = 0; i < cbgCount; i++)
        {
            int depth = r.ReadInt32();
            int x = r.ReadInt32();
            int y = r.ReadInt32();
            int? gId = r.ReadBoolean() ? r.ReadInt32() : null;
            string? sprite = ReadNullableString(r, opts);
            string? hover = ReadNullableString(r, opts);
            bool isBtn = r.ReadBoolean();
            int btnVal = r.ReadInt32();
            string? tooltip = ReadNullableString(r, opts);
            cbgLayers[i] = new CbgLayer(depth, x, y, gId, sprite, hover, isBtn, btnVal, tooltip);
        }

        int islandCount = ReadBoundedCount(r, opts.MaxCollectionCount, "IslandLayers count");
        var islands = new HtmlIslandLayer[islandCount];
        for (int i = 0; i < islandCount; i++)
        {
            int depth = r.ReadInt32();
            ConsoleLine[] lines = ReadConsoleLines(r, opts, depth: 0);
            islands[i] = new HtmlIslandLayer(depth, lines);
        }

        string pendingHtml = ReadString(r, opts);
        var pendingEffects = new HtmlEffectSpan[ReadBoundedCount(r, opts.MaxCollectionCount, "PendingEffects count")];
        for (int i = 0; i < pendingEffects.Length; i++)
        {
            var span = new HtmlEffectSpan(r.ReadInt32(), r.ReadInt32(), r.ReadUInt32(), ReadOutlineWidth(r), r.ReadUInt32());
            if (span.Start < 0 || span.End < span.Start || span.End > pendingHtml.Length)
            {
                throw new SaveStateFormatException(
                    SaveStateRestoreFailureReason.CorruptPayload,
                    $"Effect span {span.Start}..{span.End} is not inside the pending text of {pendingHtml.Length} characters.");
            }

            pendingEffects[i] = span;
        }

        int runCount = ReadBoundedCount(r, opts.MaxCollectionCount, "PendingStyledRuns count");
        var runs = new VirtualConsoleBuffer.PendingStyledRun[runCount];
        for (int i = 0; i < runCount; i++)
        {
            runs[i] = new VirtualConsoleBuffer.PendingStyledRun(
                Text: ReadString(r, opts),
                FontFamily: ReadString(r, opts),
                ForeColorRgba: r.ReadUInt32(),
                FocusColorRgba: r.ReadUInt32(),
                FontStyle: (FontStyleFlags)r.ReadByte(),
                OutlineRgba: r.ReadUInt32(),
                OutlineWidth: ReadOutlineWidth(r),
                BackgroundRgba: r.ReadUInt32());
        }

        long nextLogicalId = r.ReadInt64();
        long buttonGen = r.ReadInt64();
        int logicalCount = r.ReadInt32();
        long totalPhysicalNo = r.ReadInt64();
        int scrollOffset = r.ReadInt32();
        bool pendingInPlace = r.ReadBoolean();
        int? cbgMapGid = r.ReadBoolean() ? r.ReadInt32() : null;

        var tooltipState = new TooltipState(
            ActiveText: ReadNullableString(r, opts),
            AnchorX: r.ReadSingle(),
            AnchorY: r.ReadSingle(),
            ForeColorRgba: r.ReadUInt32(),
            BackColorRgba: r.ReadUInt32(),
            FontFamily: ReadNullableString(r, opts),
            FontSize: r.ReadInt32(),
            DelayMs: r.ReadInt32(),
            DurationMs: r.ReadInt32(),
            CustomEnabled: r.ReadBoolean(),
            Format: r.ReadInt32(),
            ImageEnabled: r.ReadBoolean());

        var viewport = new LogicalViewport(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        string currentFont = ReadString(r, opts);
        uint foreRgba = r.ReadUInt32();
        uint backRgba = r.ReadUInt32();
        uint focusRgba = r.ReadUInt32();
        var alignment = (TextAlignment)r.ReadByte();
        var fontStyle = (FontStyleFlags)r.ReadByte();
        var sampling = (PixelSamplingMode)r.ReadByte();
        bool replaceYen = r.ReadBoolean();
        bool buttonWrap = r.ReadBoolean();
        bool expandTabs = r.ReadBoolean();
        bool lastWasInPlace = r.ReadBoolean();
        ColorTransition? overlayState = null;
        if (r.ReadBoolean())
        {
            uint overlayRgba = r.ReadUInt32();
            overlayState = new ColorTransition(overlayRgba, overlayRgba, 0L, 0);
        }

        uint outlineRgba = r.ReadUInt32();
        int outlineWidth = ReadOutlineWidth(r);
        uint textBackgroundRgba = r.ReadUInt32();

        return new VirtualConsoleBuffer.ConsoleBufferUndoSnapshot(
            PhysicalLines: physicalLines,
            BackgroundImages: bgImages,
            CbgLayers: cbgLayers,
            IslandLayers: islands,
            PendingHtml: pendingHtml,
            PendingStyledRuns: runs,
            NextLogicalLineId: nextLogicalId,
            ButtonGeneration: buttonGen,
            LogicalLineCount: logicalCount,
            TotalPhysicalLineNo: totalPhysicalNo,
            ScrollOffsetLines: scrollOffset,
            PendingInPlaceReplacement: pendingInPlace,
            CbgButtonMapGraphicsId: cbgMapGid,
            Tooltip: tooltipState,
            Viewport: viewport,
            CurrentFontFamily: currentFont,
            CurrentForeColorRgba: foreRgba,
            CurrentBackColorRgba: backRgba,
            FocusColorRgba: focusRgba,
            Alignment: alignment,
            FontStyle: fontStyle,
            SamplingMode: sampling,
            ReplaceBackslashWithYen: replaceYen,
            ButtonWrap: buttonWrap,
            ExpandTabs: expandTabs,
            LastOutputWasInPlaceReplacement: lastWasInPlace,
            Overlay: overlayState,
            TextOutlineRgba: outlineRgba,
            TextOutlineWidth: outlineWidth,
            PendingEffects: pendingEffects,
            TextBackgroundRgba: textBackgroundRgba);
    }

    private static void WriteConsoleLines(PayloadWriter w, IReadOnlyList<ConsoleLine> lines)
    {
        w.Write(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            ConsoleLine line = lines[i];
            w.Write(line.LogicalLineId);
            w.Write(line.IsLogicalLine);
            w.Write((byte)line.Alignment);
            w.Write(line.NoWrap);
            WriteString(w, line.RawHtml);
            WriteString(w, line.PlainText);
            w.Write(line.ContentWidth);
            w.Write(line.LineHeight);
            w.Write(line.ReplacedInPlace);
            w.Write(line.IsTemporary);

            w.Write(line.Parts.Count);
            for (int p = 0; p < line.Parts.Count; p++)
            {
                WriteConsolePart(w, line.Parts[p]);
            }
        }
    }

    private static ConsoleLine[] ReadConsoleLines(PayloadReader r, SaveStateReadOptions opts, int depth)
    {
        if (depth > opts.MaxDivNestingDepth)
        {
            throw new SaveStateFormatException(
                SaveStateRestoreFailureReason.CorruptPayload,
                $"HTML div nesting depth exceeded limit ({opts.MaxDivNestingDepth}).");
        }

        int count = ReadBoundedCount(r, opts.MaxCollectionCount, "ConsoleLine count");
        var lines = new ConsoleLine[count];
        for (int i = 0; i < count; i++)
        {
            long logicalId = r.ReadInt64();
            bool isLogical = r.ReadBoolean();
            var alignment = (TextAlignment)r.ReadByte();
            bool noWrap = r.ReadBoolean();
            string rawHtml = ReadString(r, opts);
            string plainText = ReadString(r, opts);
            float contentW = r.ReadSingle();
            int lineH = r.ReadInt32();
            bool replaced = r.ReadBoolean();
            bool temp = r.ReadBoolean();

            int partCount = ReadBoundedCount(r, opts.MaxCollectionCount, "ConsoleRenderPart count");
            var parts = new ConsoleRenderPart[partCount];
            for (int p = 0; p < partCount; p++)
            {
                parts[p] = ReadConsolePart(r, opts, depth);
            }

            lines[i] = new ConsoleLine(logicalId, isLogical, alignment, noWrap, rawHtml, plainText, contentW, lineH, parts, replaced, temp);
        }

        return lines;
    }

    private static void WriteConsolePart(PayloadWriter w, ConsoleRenderPart part)
    {
        w.Write((byte)part.Kind);
        w.Write(part.X);
        w.Write(part.YOffset);
        w.Write(part.Width);
        w.Write(part.Height);
        w.Write(part.Depth);
        WriteNullableString(w, part.Text);
        w.Write(part.ColorRgba);
        w.Write(part.FocusColorRgba);
        WriteNullableString(w, part.FontFamily);
        w.Write(part.FontSize);
        w.Write((byte)part.FontStyle);
        w.Write((byte)part.SamplingMode);

        w.Write(part.Button is not null);
        if (part.Button is { } btn)
        {
            w.Write(btn.GenerationId);
            w.Write(btn.IsButton);
            w.Write(btn.IsClearButton);
            w.Write(btn.IsInteger);
            w.Write(btn.IntValue);
            WriteString(w, btn.StringValue);
            WriteNullableString(w, btn.Title);
            w.Write(btn.FocusColorRgba);
        }

        WriteNullableString(w, part.ImageSrc);
        WriteNullableString(w, part.ImageSrcHover);
        WriteNullableString(w, part.ImageSrcMap);
        w.Write(part.FlipX);
        w.Write(part.FlipY);
        w.Write(part.OutlineColorRgba);
        w.Write(part.OutlineWidth);
        w.Write(part.BackgroundRgba);

        w.Write(part.Div is not null);
        if (part.Div is { } div)
        {
            w.Write((byte)div.DisplayMode);
            w.Write(div.Depth);
            w.Write(div.XPos);
            w.Write(div.YPos);
            w.Write(div.Width);
            w.Write(div.Height);
            w.Write(div.BackgroundColorRgba.HasValue);
            if (div.BackgroundColorRgba.HasValue) w.Write(div.BackgroundColorRgba.Value);
            WriteBoxEdges(w, div.Margin);
            WriteBoxEdges(w, div.Border);
            WriteBoxEdges(w, div.Padding);
            WriteBoxEdges(w, div.Radius);
            w.Write(div.BorderColors.HasValue);
            if (div.BorderColors is { } bc)
            {
                w.Write(bc.TopRgba);
                w.Write(bc.RightRgba);
                w.Write(bc.BottomRgba);
                w.Write(bc.LeftRgba);
            }

            WriteConsoleLines(w, div.Children);
        }
    }

    private static ConsoleRenderPart ReadConsolePart(PayloadReader r, SaveStateReadOptions opts, int depth)
    {
        var kind = (ConsolePartKind)r.ReadByte();
        float x = r.ReadSingle();
        float yOffset = r.ReadSingle();
        float width = r.ReadSingle();
        float height = r.ReadSingle();
        int partDepth = r.ReadInt32();
        string? text = ReadNullableString(r, opts);
        uint colorRgba = r.ReadUInt32();
        uint focusRgba = r.ReadUInt32();
        string? fontFamily = ReadNullableString(r, opts);
        int fontSize = r.ReadInt32();
        var fontStyle = (FontStyleFlags)r.ReadByte();
        var sampling = (PixelSamplingMode)r.ReadByte();

        HtmlButtonContext? button = null;
        if (r.ReadBoolean())
        {
            button = new HtmlButtonContext(
                GenerationId: r.ReadInt64(),
                IsButton: r.ReadBoolean(),
                IsClearButton: r.ReadBoolean(),
                IsInteger: r.ReadBoolean(),
                IntValue: r.ReadInt64(),
                StringValue: ReadString(r, opts),
                Title: ReadNullableString(r, opts),
                FocusColorRgba: r.ReadUInt32());
        }

        string? imgSrc = ReadNullableString(r, opts);
        string? imgHover = ReadNullableString(r, opts);
        string? imgMap = ReadNullableString(r, opts);
        bool flipX = r.ReadBoolean();
        bool flipY = r.ReadBoolean();
        uint partOutlineRgba = r.ReadUInt32();
        int partOutlineWidth = ReadOutlineWidth(r);
        uint partBackgroundRgba = r.ReadUInt32();

        DivBoxStyle? div = null;
        if (r.ReadBoolean())
        {
            var displayMode = (DivDisplayMode)r.ReadByte();
            int divDepth = r.ReadInt32();
            float xPos = r.ReadSingle();
            float yPos = r.ReadSingle();
            float divW = r.ReadSingle();
            float divH = r.ReadSingle();
            uint? bgRgba = r.ReadBoolean() ? r.ReadUInt32() : null;
            BoxEdges margin = ReadBoxEdges(r);
            BoxEdges border = ReadBoxEdges(r);
            BoxEdges padding = ReadBoxEdges(r);
            BoxEdges radius = ReadBoxEdges(r);
            BoxBorderColors? borderColors = r.ReadBoolean()
                ? new BoxBorderColors(r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32())
                : null;
            ConsoleLine[] children = ReadConsoleLines(r, opts, depth + 1);
            div = new DivBoxStyle(displayMode, divDepth, xPos, yPos, divW, divH, bgRgba, margin, border, padding, radius, borderColors, children);
        }

        return new ConsoleRenderPart(
            Kind: kind,
            X: x,
            YOffset: yOffset,
            Width: width,
            Height: height,
            Depth: partDepth,
            Text: text,
            ColorRgba: colorRgba,
            FocusColorRgba: focusRgba,
            FontFamily: fontFamily,
            FontSize: fontSize,
            FontStyle: fontStyle,
            SamplingMode: sampling,
            Button: button,
            ImageSrc: imgSrc,
            ImageSrcHover: imgHover,
            ImageSrcMap: imgMap,
            FlipX: flipX,
            FlipY: flipY,
            OutlineColorRgba: partOutlineRgba,
            OutlineWidth: partOutlineWidth,
            BackgroundRgba: partBackgroundRgba,
            Div: div);
    }

    private static void WriteBoxEdges(PayloadWriter w, BoxEdges e)
    {
        w.Write(e.Top);
        w.Write(e.Right);
        w.Write(e.Bottom);
        w.Write(e.Left);
    }

    private static BoxEdges ReadBoxEdges(PayloadReader r) =>
        new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    private static void WriteGraphicsSection(PayloadWriter w, GraphicsSaveStateSnapshot graphics)
    {
        WriteTag(w, GraphicsTag);

        w.Write(graphics.Surfaces.Length);
        for (int i = 0; i < graphics.Surfaces.Length; i++)
        {
            GraphicsSurfaceSaveStateEntry s = graphics.Surfaces[i];
            w.Write(s.Id);
            w.Write(s.Width);
            w.Write(s.Height);
            w.Write(s.InstanceToken);
            w.Write(s.MutationVersion);
            w.Write(s.BrushColorArgb);
            w.Write(s.PenColorArgb);
            w.Write(s.PenWidth);
            w.Write((byte)s.DashStyle);
            w.Write((byte)s.DashCap);
            WriteString(w, s.FontFamily);
            w.Write(s.FontSize);
            w.Write((byte)s.FontStyle);
            byte[] png = s.GetOrEncodePng();
            WriteBytes(w, png);
        }

        w.Write(graphics.MemorySavedImages.Length);
        for (int i = 0; i < graphics.MemorySavedImages.Length; i++)
        {
            w.Write(graphics.MemorySavedImages[i].Key);
            WriteBytes(w, graphics.MemorySavedImages[i].Value);
        }
    }

    private static GraphicsSaveStateSnapshot ReadGraphicsSection(PayloadReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, GraphicsTag, "Graphics");

        int surfaceCount = ReadBoundedCount(r, opts.MaxCollectionCount, "Graphics surface count");
        var surfaces = new GraphicsSurfaceSaveStateEntry[surfaceCount];
        for (int i = 0; i < surfaceCount; i++)
        {
            int id = r.ReadInt32();
            int width = r.ReadInt32();
            int height = r.ReadInt32();
            long token = r.ReadInt64();
            long mutationVer = r.ReadInt64();
            uint brushArgb = r.ReadUInt32();
            uint penArgb = r.ReadUInt32();
            float penWidth = r.ReadSingle();
            var dashStyle = (GraphicsDashStyle)r.ReadByte();
            var dashCap = (GraphicsDashCap)r.ReadByte();
            string fontFamily = ReadString(r, opts);
            float fontSize = r.ReadSingle();
            var fontStyle = (FontStyleFlags)r.ReadByte();
            byte[] png = ReadBytes(r, opts, "graphics PNG payload");

            surfaces[i] = new GraphicsSurfaceSaveStateEntry
            {
                Id = id,
                Width = width,
                Height = height,
                InstanceToken = token,
                MutationVersion = mutationVer,
                BrushColorArgb = brushArgb,
                PenColorArgb = penArgb,
                PenWidth = penWidth,
                DashStyle = dashStyle,
                DashCap = dashCap,
                FontFamily = fontFamily,
                FontSize = fontSize,
                FontStyle = fontStyle,
                EncodedPng = png,
            };
        }

        int memCount = ReadBoundedCount(r, opts.MaxCollectionCount, "MemorySavedImages count");
        var memImages = new KeyValuePair<int, byte[]>[memCount];
        for (int i = 0; i < memCount; i++)
        {
            int saveIdx = r.ReadInt32();
            byte[] png = ReadBytes(r, opts, "memory saved image PNG");
            memImages[i] = new KeyValuePair<int, byte[]>(saveIdx, png);
        }

        return new GraphicsSaveStateSnapshot
        {
            Surfaces = surfaces,
            MemorySavedImages = memImages,
        };
    }

    private static void WriteSpritesSection(PayloadWriter w, SpriteSaveStateSnapshot sprites)
    {
        WriteTag(w, SpritesTag);

        w.Write(sprites.DynamicSprites.Length);
        for (int i = 0; i < sprites.DynamicSprites.Length; i++)
        {
            DynamicSpriteSaveStateEntry s = sprites.DynamicSprites[i];
            WriteString(w, s.Name);
            w.Write(s.Width);
            w.Write(s.Height);
            w.Write(s.PosX);
            w.Write(s.PosY);
            w.Write(s.IsAnimated);

            w.Write(s.Frames.Length);
            for (int f = 0; f < s.Frames.Length; f++)
            {
                SpriteFrameSaveStateEntry frame = s.Frames[f];
                w.Write(frame.GraphicsId.HasValue);
                if (frame.GraphicsId.HasValue) w.Write(frame.GraphicsId.Value);
                w.Write(frame.SrcLeft);
                w.Write(frame.SrcTop);
                w.Write(frame.SrcRight);
                w.Write(frame.SrcBottom);
                w.Write(frame.PosX);
                w.Write(frame.PosY);
                w.Write(frame.DelayMs);
                WriteNullableString(w, frame.ImageFilePath);
                w.Write(frame.ImageFrameIndex);
                w.Write(frame.StaticBitmapPng is not null);
                if (frame.StaticBitmapPng is not null)
                {
                    WriteBytes(w, frame.StaticBitmapPng);
                }
            }
        }
    }

    private static SpriteSaveStateSnapshot ReadSpritesSection(PayloadReader r, SaveStateReadOptions opts)
    {
        ExpectTag(r, SpritesTag, "Sprites");

        int count = ReadBoundedCount(r, opts.MaxCollectionCount, "DynamicSprites count");
        var sprites = new DynamicSpriteSaveStateEntry[count];
        for (int i = 0; i < count; i++)
        {
            string name = ReadString(r, opts);
            int width = r.ReadInt32();
            int height = r.ReadInt32();
            int posX = r.ReadInt32();
            int posY = r.ReadInt32();
            bool isAnimated = r.ReadBoolean();

            int frameCount = ReadBoundedCount(r, opts.MaxCollectionCount, "Sprite frames count");
            var frames = new SpriteFrameSaveStateEntry[frameCount];
            for (int f = 0; f < frameCount; f++)
            {
                int? gid = r.ReadBoolean() ? r.ReadInt32() : null;
                int left = r.ReadInt32();
                int top = r.ReadInt32();
                int right = r.ReadInt32();
                int bottom = r.ReadInt32();
                int fPosX = r.ReadInt32();
                int fPosY = r.ReadInt32();
                int delay = r.ReadInt32();
                string? imgPath = ReadNullableString(r, opts);
                int imgFrame = r.ReadInt32();
                byte[]? png = r.ReadBoolean() ? ReadBytes(r, opts, "sprite static frame PNG") : null;
                frames[f] = new SpriteFrameSaveStateEntry(gid, left, top, right, bottom, fPosX, fPosY, delay, imgPath, imgFrame, png);
            }

            sprites[i] = new DynamicSpriteSaveStateEntry(name, width, height, posX, posY, isAnimated, frames);
        }

        return new SpriteSaveStateSnapshot(sprites);
    }
}
