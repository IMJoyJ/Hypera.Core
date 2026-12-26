using System.Globalization;

namespace Hypera.Rendering;

/// <summary>
/// Cardinal spatial navigation directions for keyboard/gamepad focus traversal.
/// </summary>
public enum NavigationDirection : byte
{
    Up = 0,
    Down = 1,
    Left = 2,
    Right = 3,
}

/// <summary>
/// Kind of focusable target represented by <see cref="ConsoleFocusableTarget"/>.
/// </summary>
public enum FocusableTargetKind : byte
{
    HtmlButton = 0,
    CbgButton = 1,
}

/// <summary>
/// Spatial focusable button target extracted from a <see cref="ConsoleScene"/> (and optionally a
/// <see cref="VirtualConsoleBuffer"/> via <see cref="ConsoleButtonNavigator.CollectActiveTargets"/>).
/// Preserves the exact <see cref="HtmlButtonContext"/> reference for hover/render parity.
/// </summary>
/// <param name="Kind">Whether this target is an HTML button or a CBG button.</param>
/// <param name="Bounds">
/// Viewport-clipped logical bounds when <paramref name="IsVisible"/> is <see langword="true"/>,
/// or continuous unclipped viewport-relative bounds when <paramref name="IsVisible"/> is <see langword="false"/>
/// (<c>Bounds.Y &gt;= viewportHeight</c> below the bottom edge; <c>Bounds.Bottom &lt;= 0</c> above the top edge).
/// </param>
/// <param name="ActivationPoint">
/// Representative logical hit-test point inside the visible portion (or center of <paramref name="Bounds"/> when off-screen).
/// </param>
/// <param name="HtmlButton">Underlying active <see cref="HtmlButtonContext"/> for HTML button targets.</param>
/// <param name="CbgButton">Underlying <see cref="CbgLayer"/> for CBG button targets.</param>
/// <param name="TooltipText">Optional tooltip text associated with the target.</param>
/// <param name="IsVisible">
/// <see langword="true"/> when the target intersects the logical viewport <c>[0, vpWidth) x [0, vpHeight)</c>
/// within <see cref="ConsoleScene.VisibleLines"/> (or a fixed overlay layer) and passes occlusion filtering if requested.
/// </param>
/// <param name="PreferredScrollOffsetLines">
/// Minimal <see cref="VirtualConsoleBuffer.ScrollOffsetLines"/> value in <c>[0, MaxScrollOffsetLines]</c> that brings
/// an off-screen or vertically clipped console target comfortably into view; <see langword="null"/> when already fully
/// visible, fixed on an Island/CBG overlay layer, or when no scroll offset change can improve visibility.
/// </param>
/// <param name="UnclippedBounds">
/// Full container-clipped (but viewport-unclipped) logical rectangle when populated by
/// <see cref="ConsoleButtonNavigator.CollectActiveTargets"/>, allowing renderers to clip rounded focus outlines
/// naturally at the viewport edge. <see langword="null"/> when not separately tracked (see <see cref="EffectiveDrawBounds"/>).
/// </param>
public sealed record ConsoleFocusableTarget(
    FocusableTargetKind Kind,
    LogicalRect Bounds,
    LogicalPoint ActivationPoint,
    HtmlButtonContext? HtmlButton = null,
    CbgLayer? CbgButton = null,
    string? TooltipText = null,
    bool IsVisible = true,
    int? PreferredScrollOffsetLines = null,
    LogicalRect? UnclippedBounds = null)
{
    /// <summary>
    /// Full bounds suitable for drawing focus indicators under a viewport clip rect.
    /// </summary>
    public LogicalRect EffectiveDrawBounds => UnclippedBounds ?? Bounds;

    public int? CbgButtonValue => Kind == FocusableTargetKind.CbgButton ? CbgButton?.ButtonValue : null;

    public string DisplayValue =>
        Kind == FocusableTargetKind.HtmlButton
            ? (HtmlButton?.StringValue ?? string.Empty)
            : (CbgButton is not null ? CbgButton.ButtonValue.ToString(CultureInfo.InvariantCulture) : string.Empty);

    public bool Matches(ConsoleFocusableTarget? other)
    {
        if (other is null || Kind != other.Kind)
        {
            return false;
        }

        return Kind == FocusableTargetKind.HtmlButton
            ? ReferenceEquals(HtmlButton, other.HtmlButton)
            : CbgButton is not null && other.CbgButton is not null && CbgButton.ButtonValue == other.CbgButton.ButtonValue;
    }

    public bool MatchesHover(HtmlButtonContext? hoveredButton, int? hoveredCbgButtonValue) =>
        Kind == FocusableTargetKind.HtmlButton
            ? hoveredButton is not null && ReferenceEquals(HtmlButton, hoveredButton)
            : hoveredCbgButtonValue.HasValue && CbgButton is not null && CbgButton.ButtonValue == hoveredCbgButtonValue.Value;
}

/// <summary>
/// Stateless spatial focus navigator for active HTML and CBG buttons in a <see cref="ConsoleScene"/>.
/// </summary>
public static class ConsoleButtonNavigator
{
    private const float RowBandQuantum = 4f;
    private const float MinForwardDelta = 0.5f;
    private const float SameRowOverlapThreshold = 0.5f;
    private const int RevealMarginLines = 2;

    /// <summary>
    /// Collects active HTML and CBG button targets visible in <paramref name="scene"/>,
    /// optionally filtering out buttons that are completely occluded in hit-testing.
    /// </summary>
    public static IReadOnlyList<ConsoleFocusableTarget> CollectTargets(
        ConsoleScene scene,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null,
        bool filterOccluded = true)
    {
        ArgumentNullException.ThrowIfNull(scene);

        float vpWidth = MathF.Max(0f, scene.Viewport.LogicalWidth);
        float vpHeight = MathF.Max(0f, scene.Viewport.LogicalHeight);
        if (vpWidth <= 0f || vpHeight <= 0f)
        {
            return [];
        }

        var viewportRect = new LogicalRect(0f, 0f, vpWidth, vpHeight);
        ConsoleHitTestIndex? hitTestIndex = filterOccluded
            ? ConsoleHitTester.CreateIndex(scene)
            : null;
        var htmlGroups = new List<(HtmlButtonContext Button, List<LogicalRect> ClippedParts)>();
        var htmlGroupIndices = new Dictionary<HtmlButtonContext, int>(ReferenceEqualityComparer.Instance);

        // 1. HTML_PRINT_ISLAND layers (ordered by Depth ascending)
        if (scene.IslandLayers.Count > 0)
        {
            IReadOnlyList<HtmlIslandLayer> sortedIslands;
            if (hitTestIndex is not null)
            {
                sortedIslands = hitTestIndex.SortedIslands;
            }
            else
            {
                var islandList = new List<HtmlIslandLayer>(scene.IslandLayers);
                islandList.Sort(static (a, b) => a.Depth.CompareTo(b.Depth));
                sortedIslands = islandList;
            }

            for (int i = 0; i < sortedIslands.Count; i++)
            {
                CollectLineList(
                    sortedIslands[i].Lines,
                    startTopY: 0f,
                    originOffsetX: 0f,
                    clipRect: viewportRect,
                    scene,
                    htmlGroups,
                    htmlGroupIndices);
            }
        }

        // 2. Visible console lines (bottom-anchored)
        if (scene.VisibleLines.Count > 0)
        {
            float[] lineTops = hitTestIndex is not null
                ? hitTestIndex.VisibleLineTops
                : ConsoleHitTester.ComputeVisibleLineTops(scene);
            for (int i = 0; i < scene.VisibleLines.Count; i++)
            {
                CollectLineParts(
                    scene.VisibleLines[i],
                    lineTopY: lineTops[i],
                    originOffsetX: 0f,
                    clipRect: viewportRect,
                    scene,
                    htmlGroups,
                    htmlGroupIndices);
            }
        }

        var targets = new List<ConsoleFocusableTarget>(htmlGroups.Count + scene.CbgLayers.Count);

        // Materialize HTML button targets
        for (int i = 0; i < htmlGroups.Count; i++)
        {
            (HtmlButtonContext button, List<LogicalRect> parts) = htmlGroups[i];
            parts.Sort(static (a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));

            LogicalRect unionBounds = ComputeUnion(parts);
            LogicalPoint? activationPoint = hitTestIndex is not null
                ? FindHtmlActivationPoint(hitTestIndex, button, parts, graphics, sprites)
                : GetRectCenter(parts[0]);

            if (activationPoint.HasValue)
            {
                targets.Add(new ConsoleFocusableTarget(
                    Kind: FocusableTargetKind.HtmlButton,
                    Bounds: unionBounds,
                    ActivationPoint: activationPoint.Value,
                    HtmlButton: button,
                    CbgButton: null,
                    TooltipText: button.Title));
            }
        }

        // 3. CBG button layers (deduplicated by ButtonValue; reverse iteration / smallest Depth wins)
        CollectCbgTargets(scene, viewportRect, graphics, sprites, hitTestIndex, targets);

        targets.Sort(CompareTargetsDeterministic);
        return targets;
    }

    /// <summary>
    /// Collects all active HTML and CBG button targets across fixed viewport layers (<see cref="ConsoleScene.IslandLayers"/>,
    /// <see cref="ConsoleScene.CbgLayers"/>) and every console line in <paramref name="buffer"/> (including lines currently
    /// scrolled above or below the viewport). Visible console targets keep clipped <see cref="ConsoleFocusableTarget.Bounds"/>
    /// with full <see cref="ConsoleFocusableTarget.UnclippedBounds"/>; off-screen console targets carry continuous
    /// viewport-relative bounds with <see cref="ConsoleFocusableTarget.IsVisible"/> set to <see langword="false"/> and a
    /// <see cref="ConsoleFocusableTarget.PreferredScrollOffsetLines"/> value that brings them comfortably into view.
    /// </summary>
    public static IReadOnlyList<ConsoleFocusableTarget> CollectActiveTargets(
        VirtualConsoleBuffer buffer,
        ConsoleScene scene,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null,
        bool filterOccluded = true)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(scene);

        float vpWidth = MathF.Max(0f, scene.Viewport.LogicalWidth);
        float vpHeight = MathF.Max(0f, scene.Viewport.LogicalHeight);
        if (vpWidth <= 0f || vpHeight <= 0f)
        {
            return [];
        }

        var viewportRect = new LogicalRect(0f, 0f, vpWidth, vpHeight);
        ConsoleHitTestIndex? hitTestIndex = filterOccluded
            ? ConsoleHitTester.CreateIndex(scene)
            : null;
        var targets = new List<ConsoleFocusableTarget>();

        // 1. Fixed HTML_PRINT_ISLAND layers (ordered by Depth ascending)
        if (scene.IslandLayers.Count > 0)
        {
            var islandGroups = new List<(HtmlButtonContext Button, List<LogicalRect> ClippedParts)>();
            var islandGroupIndices = new Dictionary<HtmlButtonContext, int>(ReferenceEqualityComparer.Instance);
            IReadOnlyList<HtmlIslandLayer> sortedIslands;
            if (hitTestIndex is not null)
            {
                sortedIslands = hitTestIndex.SortedIslands;
            }
            else
            {
                var islandList = new List<HtmlIslandLayer>(scene.IslandLayers);
                islandList.Sort(static (a, b) => a.Depth.CompareTo(b.Depth));
                sortedIslands = islandList;
            }

            for (int i = 0; i < sortedIslands.Count; i++)
            {
                CollectLineList(
                    sortedIslands[i].Lines,
                    startTopY: 0f,
                    originOffsetX: 0f,
                    clipRect: viewportRect,
                    scene,
                    islandGroups,
                    islandGroupIndices);
            }

            for (int i = 0; i < islandGroups.Count; i++)
            {
                (HtmlButtonContext button, List<LogicalRect> parts) = islandGroups[i];
                parts.Sort(static (a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));

                LogicalRect unionBounds = ComputeUnion(parts);
                LogicalPoint? activationPoint = hitTestIndex is not null
                    ? FindHtmlActivationPoint(hitTestIndex, button, parts, graphics, sprites)
                    : GetRectCenter(parts[0]);

                if (activationPoint.HasValue)
                {
                    targets.Add(new ConsoleFocusableTarget(
                        Kind: FocusableTargetKind.HtmlButton,
                        Bounds: unionBounds,
                        ActivationPoint: activationPoint.Value,
                        HtmlButton: button,
                        CbgButton: null,
                        TooltipText: button.Title,
                        IsVisible: true,
                        PreferredScrollOffsetLines: null));
                }
            }
        }

        // 2. All console lines in buffer (physical lines + optional pending line)
        CollectBufferConsoleTargets(buffer, scene, viewportRect, vpHeight, graphics, sprites, hitTestIndex, targets);

        // 3. Fixed CBG button layers (deduplicated by ButtonValue; reverse iteration / smallest Depth wins)
        CollectCbgTargets(scene, viewportRect, graphics, sprites, hitTestIndex, targets);

        targets.Sort(CompareTargetsDeterministic);
        return targets;
    }

    /// <summary>
    /// Finds the target containing (<paramref name="logicalX"/>, <paramref name="logicalY"/>) with smallest area,
    /// or the target with minimum squared Euclidean distance to the clamped point on its bounds.
    /// </summary>
    public static ConsoleFocusableTarget? FindNearestToPoint(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        float logicalX,
        float logicalY)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return null;
        }

        ConsoleFocusableTarget? bestContaining = null;
        float bestContainingArea = float.PositiveInfinity;

        ConsoleFocusableTarget? bestOutside = null;
        float bestEdgeDistSq = float.PositiveInfinity;
        float bestCenterDistSq = float.PositiveInfinity;

        for (int i = 0; i < targets.Count; i++)
        {
            ConsoleFocusableTarget target = targets[i];
            LogicalRect b = target.Bounds;

            if (b.Contains(logicalX, logicalY))
            {
                float area = b.Width * b.Height;
                if (area < bestContainingArea)
                {
                    bestContainingArea = area;
                    bestContaining = target;
                }

                continue;
            }

            if (bestContaining is not null)
            {
                continue;
            }

            float clampedX = Math.Clamp(logicalX, b.X, b.Right);
            float clampedY = Math.Clamp(logicalY, b.Y, b.Bottom);
            float dx = logicalX - clampedX;
            float dy = logicalY - clampedY;
            float edgeDistSq = (dx * dx) + (dy * dy);

            float cx = b.X + (b.Width * 0.5f);
            float cy = b.Y + (b.Height * 0.5f);
            float cdx = logicalX - cx;
            float cdy = logicalY - cy;
            float centerDistSq = (cdx * cdx) + (cdy * cdy);

            if (edgeDistSq < bestEdgeDistSq ||
                (edgeDistSq == bestEdgeDistSq && centerDistSq < bestCenterDistSq))
            {
                bestEdgeDistSq = edgeDistSq;
                bestCenterDistSq = centerDistSq;
                bestOutside = target;
            }
        }

        return bestContaining ?? bestOutside;
    }

    /// <summary>
    /// Selects a default entry target from <paramref name="targets"/> when no current focus exists.
    /// </summary>
    public static ConsoleFocusableTarget? FindDefaultTarget(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        NavigationDirection? initialDirection = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return null;
        }

        if (initialDirection == NavigationDirection.Up)
        {
            ConsoleFocusableTarget best = targets[0];
            int bestRow = GetRowBand(best.Bounds);

            for (int i = 1; i < targets.Count; i++)
            {
                ConsoleFocusableTarget cand = targets[i];
                int candRow = GetRowBand(cand.Bounds);
                if (candRow > bestRow ||
                    (candRow == bestRow && cand.Bounds.X < best.Bounds.X) ||
                    (candRow == bestRow && cand.Bounds.X == best.Bounds.X && cand.Bounds.Y < best.Bounds.Y))
                {
                    best = cand;
                    bestRow = candRow;
                }
            }

            return best;
        }

        if (initialDirection == NavigationDirection.Left)
        {
            ConsoleFocusableTarget best = targets[0];
            int bestRow = GetRowBand(best.Bounds);

            for (int i = 1; i < targets.Count; i++)
            {
                ConsoleFocusableTarget cand = targets[i];
                int candRow = GetRowBand(cand.Bounds);
                if (candRow < bestRow ||
                    (candRow == bestRow && cand.Bounds.Right > best.Bounds.Right) ||
                    (candRow == bestRow && cand.Bounds.Right == best.Bounds.Right && cand.Bounds.X > best.Bounds.X))
                {
                    best = cand;
                    bestRow = candRow;
                }
            }

            return best;
        }

        return targets[0];
    }

    /// <summary>
    /// Moves focus from <paramref name="current"/> in <paramref name="direction"/> across <paramref name="targets"/>.
    /// </summary>
    public static ConsoleFocusableTarget? MoveFocus(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        ConsoleFocusableTarget? current,
        NavigationDirection direction,
        bool wrapAround = true)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return null;
        }

        int matchedIndex = -1;
        if (current is not null)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].Matches(current))
                {
                    matchedIndex = i;
                    break;
                }
            }
        }

        if (matchedIndex < 0)
        {
            return FindDefaultTarget(targets, direction);
        }

        ConsoleFocusableTarget matched = targets[matchedIndex];
        if (targets.Count == 1)
        {
            return matched;
        }

        return direction is NavigationDirection.Left or NavigationDirection.Right
            ? MoveHorizontal(targets, matchedIndex, matched, direction == NavigationDirection.Right, wrapAround)
            : MoveVertical(targets, matchedIndex, matched, direction == NavigationDirection.Down, wrapAround);
    }

    /// <summary>
    /// Convenience overload that collects targets from <paramref name="scene"/>, resolves the currently hovered target,
    /// and advances focus in <paramref name="direction"/>.
    /// </summary>
    public static ConsoleFocusableTarget? MoveFocus(
        ConsoleScene scene,
        HtmlButtonContext? currentHoveredButton,
        int? currentHoveredCbgButtonValue,
        NavigationDirection direction,
        GraphicsManager? graphics = null,
        SpriteRegistry? sprites = null,
        bool wrapAround = true)
    {
        ArgumentNullException.ThrowIfNull(scene);

        IReadOnlyList<ConsoleFocusableTarget> targets = CollectTargets(scene, graphics, sprites, filterOccluded: true);
        if (targets.Count == 0)
        {
            return null;
        }

        ConsoleFocusableTarget? current = null;
        if (currentHoveredButton is not null)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].MatchesHover(currentHoveredButton, hoveredCbgButtonValue: null))
                {
                    current = targets[i];
                    break;
                }
            }
        }

        if (current is null && currentHoveredCbgButtonValue.HasValue)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].MatchesHover(hoveredButton: null, currentHoveredCbgButtonValue))
                {
                    current = targets[i];
                    break;
                }
            }
        }

        return MoveFocus(targets, current, direction, wrapAround);
    }

    private static ConsoleFocusableTarget MoveHorizontal(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        int matchedIndex,
        ConsoleFocusableTarget matched,
        bool isRight,
        bool wrapAround)
    {
        LogicalRect curr = matched.Bounds;
        float cx = curr.X + (curr.Width * 0.5f);
        float cy = curr.Y + (curr.Height * 0.5f);

        ConsoleFocusableTarget? tier1Best = null;
        float tier1BestScore = float.PositiveInfinity;

        ConsoleFocusableTarget? tier2Best = null;
        float tier2BestScore = float.PositiveInfinity;

        for (int i = 0; i < targets.Count; i++)
        {
            if (i == matchedIndex)
            {
                continue;
            }

            ConsoleFocusableTarget candTarget = targets[i];
            if (candTarget.Matches(matched))
            {
                continue;
            }

            LogicalRect cand = candTarget.Bounds;
            float tx = cand.X + (cand.Width * 0.5f);
            float ty = cand.Y + (cand.Height * 0.5f);

            float primaryCenterDelta = isRight ? (tx - cx) : (cx - tx);
            if (primaryCenterDelta <= MinForwardDelta)
            {
                continue;
            }

            float primaryEdgeGap = ComputePrimaryEdgeGap(curr, cand, isRight ? NavigationDirection.Right : NavigationDirection.Left);
            float perpEdgeGap = ComputePerpEdgeGap(curr, cand, isHorizontal: true);

            if (IsSameRow(curr, cand, cy, ty))
            {
                float score = primaryEdgeGap + (MathF.Abs(cy - ty) * 0.25f);
                if (score < tier1BestScore)
                {
                    tier1BestScore = score;
                    tier1Best = candTarget;
                }
            }
            else if (tier1Best is null && perpEdgeGap <= primaryEdgeGap)
            {
                float score = primaryEdgeGap + (perpEdgeGap * 2.5f) + (MathF.Abs(cy - ty) * 0.2f);
                if (score < tier2BestScore)
                {
                    tier2BestScore = score;
                    tier2Best = candTarget;
                }
            }
        }

        if (tier1Best is not null)
        {
            return tier1Best;
        }

        if (wrapAround)
        {
            var sameRowTargets = new List<ConsoleFocusableTarget>();
            for (int i = 0; i < targets.Count; i++)
            {
                ConsoleFocusableTarget candTarget = targets[i];
                LogicalRect cand = candTarget.Bounds;
                float ty = cand.Y + (cand.Height * 0.5f);
                if (i == matchedIndex || IsSameRow(curr, cand, cy, ty))
                {
                    sameRowTargets.Add(candTarget);
                }
            }

            if (sameRowTargets.Count >= 2)
            {
                ConsoleFocusableTarget extreme = sameRowTargets[0];
                for (int i = 1; i < sameRowTargets.Count; i++)
                {
                    ConsoleFocusableTarget cand = sameRowTargets[i];
                    if (isRight)
                    {
                        if (cand.Bounds.X < extreme.Bounds.X ||
                            (cand.Bounds.X == extreme.Bounds.X && cand.Bounds.Y < extreme.Bounds.Y))
                        {
                            extreme = cand;
                        }
                    }
                    else
                    {
                        if (cand.Bounds.X > extreme.Bounds.X ||
                            (cand.Bounds.X == extreme.Bounds.X && cand.Bounds.Y < extreme.Bounds.Y))
                        {
                            extreme = cand;
                        }
                    }
                }

                return extreme;
            }
        }

        if (tier2Best is not null)
        {
            return tier2Best;
        }

        return matched;
    }

    private static ConsoleFocusableTarget MoveVertical(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        int matchedIndex,
        ConsoleFocusableTarget matched,
        bool isDown,
        bool wrapAround)
    {
        LogicalRect curr = matched.Bounds;
        float cx = curr.X + (curr.Width * 0.5f);
        float cy = curr.Y + (curr.Height * 0.5f);

        ConsoleFocusableTarget? tier1Best = null;
        float tier1BestScore = float.PositiveInfinity;

        ConsoleFocusableTarget? tier2Best = null;
        float tier2BestScore = float.PositiveInfinity;

        NavigationDirection dir = isDown ? NavigationDirection.Down : NavigationDirection.Up;

        for (int i = 0; i < targets.Count; i++)
        {
            if (i == matchedIndex)
            {
                continue;
            }

            ConsoleFocusableTarget candTarget = targets[i];
            if (candTarget.Matches(matched))
            {
                continue;
            }

            LogicalRect cand = candTarget.Bounds;
            float tx = cand.X + (cand.Width * 0.5f);
            float ty = cand.Y + (cand.Height * 0.5f);

            float primaryCenterDelta = isDown ? (ty - cy) : (cy - ty);
            if (primaryCenterDelta <= MinForwardDelta)
            {
                continue;
            }

            float primaryEdgeGap = ComputePrimaryEdgeGap(curr, cand, dir);
            float perpEdgeGap = ComputePerpEdgeGap(curr, cand, isHorizontal: false);
            float score = primaryEdgeGap + (perpEdgeGap * 2.0f) + (MathF.Abs(cx - tx) * 0.15f);

            if (perpEdgeGap <= MathF.Max(primaryCenterDelta * 2.5f, 120f))
            {
                if (score < tier1BestScore)
                {
                    tier1BestScore = score;
                    tier1Best = candTarget;
                }
            }
            else if (tier1Best is null)
            {
                if (score < tier2BestScore)
                {
                    tier2BestScore = score;
                    tier2Best = candTarget;
                }
            }
        }

        if (tier1Best is not null)
        {
            return tier1Best;
        }

        if (tier2Best is not null)
        {
            return tier2Best;
        }

        if (wrapAround)
        {
            ConsoleFocusableTarget extreme = targets[0];
            for (int i = 1; i < targets.Count; i++)
            {
                ConsoleFocusableTarget cand = targets[i];
                if (isDown)
                {
                    if (cand.Bounds.Y < extreme.Bounds.Y ||
                        (cand.Bounds.Y == extreme.Bounds.Y && cand.Bounds.Height < extreme.Bounds.Height))
                    {
                        extreme = cand;
                    }
                }
                else
                {
                    if (cand.Bounds.Bottom > extreme.Bounds.Bottom ||
                        (cand.Bounds.Bottom == extreme.Bounds.Bottom && cand.Bounds.Height < extreme.Bounds.Height))
                    {
                        extreme = cand;
                    }
                }
            }

            ConsoleFocusableTarget? wrapBest = null;
            float bestXDist = float.PositiveInfinity;

            for (int i = 0; i < targets.Count; i++)
            {
                ConsoleFocusableTarget cand = targets[i];
                bool inExtremeBand = isDown
                    ? MathF.Abs(cand.Bounds.Y - extreme.Bounds.Y) <= RowBandQuantum
                    : MathF.Abs(cand.Bounds.Bottom - extreme.Bounds.Bottom) <= RowBandQuantum;

                if (!inExtremeBand && VerticalOverlap(cand.Bounds, extreme.Bounds) <= SameRowOverlapThreshold)
                {
                    continue;
                }

                float tx = cand.Bounds.X + (cand.Bounds.Width * 0.5f);
                float xDist = MathF.Abs(cx - tx);
                if (xDist < bestXDist)
                {
                    bestXDist = xDist;
                    wrapBest = cand;
                }
            }

            if (wrapBest is not null)
            {
                return wrapBest;
            }
        }

        return matched;
    }

    private static void CollectLineList(
        IReadOnlyList<ConsoleLine> lines,
        float startTopY,
        float originOffsetX,
        LogicalRect clipRect,
        ConsoleScene scene,
        List<(HtmlButtonContext Button, List<LogicalRect> ClippedParts)> htmlGroups,
        Dictionary<HtmlButtonContext, int> htmlGroupIndices)
    {
        float y = startTopY;
        for (int i = 0; i < lines.Count; i++)
        {
            ConsoleLine line = lines[i];
            CollectLineParts(line, y, originOffsetX, clipRect, scene, htmlGroups, htmlGroupIndices);
            y += Math.Max(1, line.LineHeight);
        }
    }

    private static void CollectLineParts(
        ConsoleLine line,
        float lineTopY,
        float originOffsetX,
        LogicalRect clipRect,
        ConsoleScene scene,
        List<(HtmlButtonContext Button, List<LogicalRect> ClippedParts)> htmlGroups,
        Dictionary<HtmlButtonContext, int> htmlGroupIndices)
    {
        for (int p = 0; p < line.Parts.Count; p++)
        {
            ConsoleRenderPart part = line.Parts[p];
            if (part.Kind == ConsolePartKind.Div && part.Div is not null)
            {
                LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(
                    part with { X = part.X + originOffsetX },
                    part.Div,
                    lineTopY,
                    scene.Viewport);
                LogicalRect content = ConsoleHitTester.ComputeDivContentRect(outer, part.Div);
                LogicalRect childClip = IntersectRects(clipRect, IntersectRects(outer, content));
                if (childClip.Width > 0f && childClip.Height > 0f && part.Div.Children.Count > 0)
                {
                    CollectLineList(
                        part.Div.Children,
                        startTopY: content.Y,
                        originOffsetX: content.X,
                        clipRect: childClip,
                        scene,
                        htmlGroups,
                        htmlGroupIndices);
                }

                continue;
            }

            if (part.Button is { IsButton: true } btn && btn.GenerationId == scene.ActiveButtonGeneration)
            {
                var partRect = new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height);
                LogicalRect clipped = IntersectRects(partRect, clipRect);
                if (clipped.Width <= 0f || clipped.Height <= 0f)
                {
                    continue;
                }

                if (!htmlGroupIndices.TryGetValue(btn, out int groupIdx))
                {
                    groupIdx = htmlGroups.Count;
                    htmlGroupIndices[btn] = groupIdx;
                    htmlGroups.Add((btn, [clipped]));
                }
                else
                {
                    htmlGroups[groupIdx].ClippedParts.Add(clipped);
                }
            }
        }
    }

    private sealed class ActiveHtmlGroup(HtmlButtonContext button)
    {
        public HtmlButtonContext Button { get; } = button;
        public List<LogicalRect> UnclippedParts { get; } = [];
        public List<LogicalRect>? ClippedParts { get; set; }
        public int MinLineIdx { get; set; } = int.MaxValue;
        public int MaxLineIdx { get; set; } = -1;
        public bool HasRelativeConsolePart { get; set; }
        public bool HasEscapedConsolePart { get; set; }
    }

    private static void CollectCbgTargets(
        ConsoleScene scene,
        LogicalRect viewportRect,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        ConsoleHitTestIndex? hitTestIndex,
        List<ConsoleFocusableTarget> targets)
    {
        if (scene.CbgLayers.Count == 0)
        {
            return;
        }

        var dedupedCbg = new Dictionary<int, CbgLayer>();
        var cbgOrder = new List<int>();

        for (int i = scene.CbgLayers.Count - 1; i >= 0; i--)
        {
            CbgLayer layer = scene.CbgLayers[i];
            if (!layer.IsButton)
            {
                continue;
            }

            if (!dedupedCbg.TryGetValue(layer.ButtonValue, out CbgLayer? existing))
            {
                dedupedCbg[layer.ButtonValue] = layer;
                cbgOrder.Add(layer.ButtonValue);
            }
            else if (layer.Depth < existing.Depth)
            {
                dedupedCbg[layer.ButtonValue] = layer;
            }
        }

        for (int i = 0; i < cbgOrder.Count; i++)
        {
            CbgLayer cbg = dedupedCbg[cbgOrder[i]];
            if (!TryComputeCbgBounds(cbg, scene, graphics, sprites, out LogicalRect rawBounds))
            {
                continue;
            }

            LogicalRect clipped = IntersectRects(rawBounds, viewportRect);
            if (clipped.Width <= 0f || clipped.Height <= 0f)
            {
                continue;
            }

            LogicalPoint? activationPoint = hitTestIndex is not null
                ? FindCbgActivationPoint(hitTestIndex, cbg, clipped, graphics, sprites)
                : GetRectCenter(clipped);

            if (activationPoint.HasValue)
            {
                targets.Add(new ConsoleFocusableTarget(
                    Kind: FocusableTargetKind.CbgButton,
                    Bounds: clipped,
                    ActivationPoint: activationPoint.Value,
                    HtmlButton: null,
                    CbgButton: cbg,
                    TooltipText: cbg.Tooltip));
            }
        }
    }

    private static void CollectBufferConsoleTargets(
        VirtualConsoleBuffer buffer,
        ConsoleScene scene,
        LogicalRect viewportRect,
        float vpHeight,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        ConsoleHitTestIndex? hitTestIndex,
        List<ConsoleFocusableTarget> targets)
    {
        IReadOnlyList<ConsoleLine> physicalLines = buffer.PhysicalLines;
        IReadOnlyList<ConsoleLine> pendingLines = buffer.GetOrBuildPendingLines();
        int physicalCount = physicalLines.Count;
        int totalCount = physicalCount + pendingLines.Count;
        if (totalCount == 0)
        {
            return;
        }

        long[] prefix = new long[totalCount + 1];
        for (int i = 0; i < totalCount; i++)
        {
            ConsoleLine line = i < physicalCount ? physicalLines[i] : pendingLines[i - physicalCount];
            prefix[i + 1] = prefix[i] + Math.Max(1, line.LineHeight);
        }

        int currentScroll = Math.Clamp(buffer.ScrollOffsetLines, 0, totalCount);
        int endExclusive = Math.Clamp(totalCount - currentScroll, 0, totalCount);
        int sceneStart = Math.Max(0, endExclusive - scene.VisibleLines.Count);
        long anchorBottom = prefix[endExclusive];

        var consoleGroups = new List<ActiveHtmlGroup>();
        var consoleGroupIndices = new Dictionary<HtmlButtonContext, int>(ReferenceEqualityComparer.Instance);
        long activeGen = scene.ActiveButtonGeneration;

        for (int i = 0; i < totalCount; i++)
        {
            ConsoleLine line = i < physicalCount ? physicalLines[i] : pendingLines[i - physicalCount];
            if (!MayContainActiveButton(line, activeGen))
            {
                continue;
            }

            float lineTopY = vpHeight - (float)(anchorBottom - prefix[i]);
            bool isInVisibleScene = i >= sceneStart && i < endExclusive;
            CollectConsoleLineParts(
                line,
                lineIndex: i,
                lineTopY: lineTopY,
                originOffsetX: 0f,
                containerClip: null,
                viewportRect: viewportRect,
                isInVisibleScene: isInVisibleScene,
                isInsideAbsoluteDiv: false,
                isEscapedAncestor: false,
                scene: scene,
                groups: consoleGroups,
                groupIndices: consoleGroupIndices);
        }

        if (consoleGroups.Count == 0)
        {
            return;
        }

        int maxScroll = buffer.MaxScrollOffsetLines;
        int baseMaxVisible = buffer.GetBaseMaxVisibleLines();

        for (int i = 0; i < consoleGroups.Count; i++)
        {
            ActiveHtmlGroup group = consoleGroups[i];
            LogicalRect unclippedUnion = ComputeUnion(group.UnclippedParts);

            if (group.ClippedParts is { Count: > 0 } clippedParts)
            {
                clippedParts.Sort(static (a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));
                LogicalRect clippedUnion = ComputeUnion(clippedParts);

                LogicalPoint? activationPoint = hitTestIndex is not null
                    ? FindHtmlActivationPoint(hitTestIndex, group.Button, clippedParts, graphics, sprites)
                    : GetRectCenter(clippedParts[0]);

                if (!activationPoint.HasValue)
                {
                    continue;
                }

                bool needsReveal = group.HasRelativeConsolePart
                    ? (unclippedUnion.Y < 0f || unclippedUnion.Bottom > vpHeight ||
                       group.MinLineIdx < sceneStart || group.MaxLineIdx >= endExclusive)
                    : (group.MinLineIdx < sceneStart || group.MaxLineIdx >= endExclusive);

                int? preferredScroll = needsReveal
                    ? ComputeScrollOffsetToReveal(
                        prefix,
                        totalCount,
                        currentScroll,
                        maxScroll,
                        baseMaxVisible,
                        vpHeight,
                        unclippedUnion,
                        group.MinLineIdx,
                        group.MaxLineIdx,
                        group.HasRelativeConsolePart,
                        group.HasEscapedConsolePart)
                    : null;

                targets.Add(new ConsoleFocusableTarget(
                    Kind: FocusableTargetKind.HtmlButton,
                    Bounds: clippedUnion,
                    ActivationPoint: activationPoint.Value,
                    HtmlButton: group.Button,
                    CbgButton: null,
                    TooltipText: group.Button.Title,
                    IsVisible: true,
                    PreferredScrollOffsetLines: preferredScroll,
                    UnclippedBounds: unclippedUnion));
            }
            else
            {
                int? preferredScroll = ComputeScrollOffsetToReveal(
                    prefix,
                    totalCount,
                    currentScroll,
                    maxScroll,
                    baseMaxVisible,
                    vpHeight,
                    unclippedUnion,
                    group.MinLineIdx,
                    group.MaxLineIdx,
                    group.HasRelativeConsolePart,
                    group.HasEscapedConsolePart);

                targets.Add(new ConsoleFocusableTarget(
                    Kind: FocusableTargetKind.HtmlButton,
                    Bounds: unclippedUnion,
                    ActivationPoint: GetRectCenter(unclippedUnion),
                    HtmlButton: group.Button,
                    CbgButton: null,
                    TooltipText: group.Button.Title,
                    IsVisible: false,
                    PreferredScrollOffsetLines: preferredScroll,
                    UnclippedBounds: unclippedUnion));
            }
        }
    }

    private static bool MayContainActiveButton(ConsoleLine line, long activeGeneration)
    {
        IReadOnlyList<ConsoleRenderPart> parts = line.Parts;
        for (int p = 0; p < parts.Count; p++)
        {
            ConsoleRenderPart part = parts[p];
            if (part.Kind == ConsolePartKind.Div && part.Div is { Children.Count: > 0 })
            {
                return true;
            }

            if (part.Button is { IsButton: true } btn && btn.GenerationId == activeGeneration)
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectConsoleLineParts(
        ConsoleLine line,
        int lineIndex,
        float lineTopY,
        float originOffsetX,
        LogicalRect? containerClip,
        LogicalRect viewportRect,
        bool isInVisibleScene,
        bool isInsideAbsoluteDiv,
        bool isEscapedAncestor,
        ConsoleScene scene,
        List<ActiveHtmlGroup> groups,
        Dictionary<HtmlButtonContext, int> groupIndices)
    {
        for (int p = 0; p < line.Parts.Count; p++)
        {
            ConsoleRenderPart part = line.Parts[p];
            if (part.Kind == ConsolePartKind.Div && part.Div is not null)
            {
                LogicalRect outer = ConsoleHitTester.ComputeDivOuterRect(
                    part with { X = part.X + originOffsetX },
                    part.Div,
                    lineTopY,
                    scene.Viewport);
                LogicalRect content = ConsoleHitTester.ComputeDivContentRect(outer, part.Div);
                LogicalRect divBounds = IntersectRects(outer, content);
                LogicalRect childContainerClip = containerClip.HasValue
                    ? IntersectRects(containerClip.Value, divBounds)
                    : divBounds;

                if (childContainerClip.Width > 0f && childContainerClip.Height > 0f && part.Div.Children.Count > 0)
                {
                    bool childIsAbsolute = isInsideAbsoluteDiv || part.Div.DisplayMode == DivDisplayMode.Absolute;
                    bool childIsEscaped = isEscapedAncestor ||
                        (part.Div.DisplayMode == DivDisplayMode.Relative && part.IsEscapedFromLine(line.LineHeight));
                    float childY = content.Y;
                    for (int c = 0; c < part.Div.Children.Count; c++)
                    {
                        ConsoleLine childLine = part.Div.Children[c];
                        CollectConsoleLineParts(
                            childLine,
                            lineIndex: lineIndex,
                            lineTopY: childY,
                            originOffsetX: content.X,
                            containerClip: childContainerClip,
                            viewportRect: viewportRect,
                            isInVisibleScene: isInVisibleScene,
                            isInsideAbsoluteDiv: childIsAbsolute,
                            isEscapedAncestor: childIsEscaped,
                            scene: scene,
                            groups: groups,
                            groupIndices: groupIndices);
                        childY += Math.Max(1, childLine.LineHeight);
                    }
                }

                continue;
            }

            if (part.Button is { IsButton: true } btn && btn.GenerationId == scene.ActiveButtonGeneration)
            {
                var rawRect = new LogicalRect(originOffsetX + part.X, lineTopY + part.YOffset, part.Width, part.Height);
                LogicalRect unclipped = containerClip.HasValue
                    ? IntersectRects(rawRect, containerClip.Value)
                    : rawRect;
                if (unclipped.Width <= 0f || unclipped.Height <= 0f)
                {
                    continue;
                }

                // Vertical scrolling cannot bring strictly horizontally off-viewport parts into [0, vpWidth).
                if (unclipped.Right <= 0f || unclipped.X >= viewportRect.Width)
                {
                    continue;
                }

                if (!groupIndices.TryGetValue(btn, out int groupIdx))
                {
                    groupIdx = groups.Count;
                    groupIndices[btn] = groupIdx;
                    groups.Add(new ActiveHtmlGroup(btn));
                }

                ActiveHtmlGroup group = groups[groupIdx];
                group.UnclippedParts.Add(unclipped);
                if (lineIndex < group.MinLineIdx) group.MinLineIdx = lineIndex;
                if (lineIndex > group.MaxLineIdx) group.MaxLineIdx = lineIndex;
                if (!isInsideAbsoluteDiv) group.HasRelativeConsolePart = true;
                if (isEscapedAncestor || part.IsEscapedFromLine(line.LineHeight)) group.HasEscapedConsolePart = true;

                if (isInVisibleScene)
                {
                    LogicalRect clipped = IntersectRects(unclipped, viewportRect);
                    if (clipped.Width > 0f &&
                        clipped.Height > 0f &&
                        clipped.X + (clipped.Width * 0.5f) < viewportRect.Width &&
                        clipped.Y + (clipped.Height * 0.5f) < viewportRect.Height)
                    {
                        (group.ClippedParts ??= []).Add(clipped);
                    }
                }
            }
        }
    }

    private static int? ComputeScrollOffsetToReveal(
        long[] prefix,
        int totalCount,
        int currentScroll,
        int maxScroll,
        int baseMaxVisible,
        float vpHeight,
        LogicalRect unclippedUnion,
        int minLineIdx,
        int maxLineIdx,
        bool hasRelativeConsolePart,
        bool hasEscapedConsolePart)
    {
        if (totalCount <= 0 || vpHeight <= 0f)
        {
            return null;
        }

        int clampedMaxScroll = Math.Clamp(maxScroll, 0, totalCount);
        int endLo = totalCount - clampedMaxScroll;
        int endHi = totalCount;
        if (endLo > endHi)
        {
            return null;
        }

        int currentEnd = Math.Clamp(totalCount - currentScroll, 0, totalCount);

        // Purely absolute <div> button: Y is fixed in viewport space, so only its owning lines must enter [start, endExclusive).
        if (!hasRelativeConsolePart)
        {
            int absLo = Math.Max(endLo, maxLineIdx + 1);
            int absHi = Math.Min(endHi, minLineIdx + baseMaxVisible);
            int chosenEnd;
            if (absLo <= absHi)
            {
                int prefLo = Math.Min(absHi, absLo + RevealMarginLines);
                int prefHi = Math.Max(absLo, absHi - RevealMarginLines);
                chosenEnd = currentEnd < absLo
                    ? prefLo
                    : (currentEnd > absHi ? prefHi : currentEnd);
            }
            else
            {
                int minLo = Math.Max(endLo, minLineIdx + 1);
                int minHi = Math.Min(endHi, minLineIdx + baseMaxVisible);
                if (minLo > minHi)
                {
                    return null;
                }

                chosenEnd = Math.Clamp(currentEnd, minLo, minHi);
            }

            int absScroll = Math.Clamp(totalCount - chosenEnd, 0, clampedMaxScroll);
            return absScroll == currentScroll ? null : absScroll;
        }

        double anchorBottom = prefix[currentEnd];
        double rawTop = unclippedUnion.Y;
        double rawBottom = unclippedUnion.Bottom;
        double btnHeight = unclippedUnion.Height;
        double viewportH = vpHeight;

        int baseWinLo = Math.Max(endLo, maxLineIdx + 1);
        int baseWinHi = Math.Min(endHi, minLineIdx + baseMaxVisible);
        int overWinHi = hasEscapedConsolePart
            ? Math.Min(endHi, minLineIdx + baseMaxVisible + VirtualConsoleBuffer.MaxTopOverscanLines)
            : baseWinHi;

        int? bestEnd;
        if (btnHeight >= viewportH)
        {
            int tallWinLo = Math.Max(endLo, minLineIdx + 1);
            bestEnd = FindBestEndForTallButton(prefix, tallWinLo, overWinHi, anchorBottom, rawTop, rawBottom, viewportH, currentEnd);
        }
        else
        {
            bool scrollDown = rawBottom > viewportH || (rawTop >= 0d && maxLineIdx >= currentEnd);
            double rawMargin;
            if (scrollDown)
            {
                int marginEnd = Math.Min(totalCount, maxLineIdx + 1 + RevealMarginLines);
                rawMargin = prefix[marginEnd] - prefix[maxLineIdx + 1];
            }
            else
            {
                int marginStart = Math.Max(0, minLineIdx - RevealMarginLines);
                rawMargin = prefix[minLineIdx] - prefix[marginStart];
            }

            double marginPx = Math.Max(0d, Math.Min(rawMargin, (viewportH - btnHeight) * 0.5d));

            bestEnd = FindFullViewEnd(prefix, baseWinLo, baseWinHi, anchorBottom, rawTop, rawBottom, viewportH, marginPx, scrollDown);

            if (!bestEnd.HasValue && overWinHi > baseWinHi)
            {
                bestEnd = FindFullViewEnd(prefix, baseWinLo, overWinHi, anchorBottom, rawTop, rawBottom, viewportH, marginPx, scrollDown);
            }

            if (!bestEnd.HasValue)
            {
                int fallbackLo = Math.Max(endLo, minLineIdx + 1);
                bestEnd = FindMaxOverlapEnd(prefix, fallbackLo, overWinHi, anchorBottom, rawTop, rawBottom, viewportH, currentEnd);
            }
        }

        if (!bestEnd.HasValue)
        {
            return null;
        }

        int targetScroll = Math.Clamp(totalCount - bestEnd.Value, 0, clampedMaxScroll);
        return targetScroll == currentScroll ? null : targetScroll;
    }

    private static int? FindFullViewEnd(
        long[] prefix,
        int winLo,
        int winHi,
        double anchorBottom,
        double rawTop,
        double rawBottom,
        double viewportH,
        double marginPx,
        bool scrollDown)
    {
        if (winLo > winHi)
        {
            return null;
        }

        double minFullAnchor = anchorBottom + rawBottom - viewportH;
        double maxFullAnchor = anchorBottom + rawTop;

        int fullLo = FindFirstPrefixAtLeast(prefix, winLo, winHi, minFullAnchor);
        int fullHi = FindLastPrefixAtMost(prefix, winLo, winHi, maxFullAnchor);
        if (fullLo > fullHi)
        {
            return null;
        }

        if (scrollDown)
        {
            int desired = FindFirstPrefixAtLeast(prefix, fullLo, fullHi, minFullAnchor + marginPx);
            return desired <= fullHi ? desired : fullHi;
        }

        int desiredUp = FindLastPrefixAtMost(prefix, fullLo, fullHi, maxFullAnchor - marginPx);
        return desiredUp >= fullLo ? desiredUp : fullLo;
    }

    private static int? FindBestEndForTallButton(
        long[] prefix,
        int winLo,
        int winHi,
        double anchorBottom,
        double rawTop,
        double rawBottom,
        double viewportH,
        int currentEnd)
    {
        if (winLo > winHi)
        {
            return null;
        }

        // Prioritize showing the top edge near Y = 0 (smallest non-negative Y inside [0, viewportH)).
        double topZeroAnchor = anchorBottom + rawTop;
        int topAtOrBelowZero = FindLastPrefixAtMost(prefix, winLo, winHi, topZeroAnchor);
        if (topAtOrBelowZero >= winLo)
        {
            double top = rawTop + (anchorBottom - prefix[topAtOrBelowZero]);
            if (top < viewportH)
            {
                return topAtOrBelowZero;
            }
        }
        else if (rawBottom + (anchorBottom - prefix[winLo]) > 0d)
        {
            return winLo;
        }

        return FindMaxOverlapEnd(prefix, winLo, winHi, anchorBottom, rawTop, rawBottom, viewportH, currentEnd);
    }

    private static int? FindMaxOverlapEnd(
        long[] prefix,
        int winLo,
        int winHi,
        double anchorBottom,
        double rawTop,
        double rawBottom,
        double viewportH,
        int currentEnd)
    {
        if (winLo > winHi)
        {
            return null;
        }

        double topZeroAnchor = anchorBottom + rawTop;
        double bottomVpAnchor = anchorBottom + rawBottom - viewportH;

        int idxTop = FindLastPrefixAtMost(prefix, winLo, winHi, topZeroAnchor);
        int idxBot = FindLastPrefixAtMost(prefix, winLo, winHi, bottomVpAnchor);

        ReadOnlySpan<int> candidates =
        [
            winLo,
            winHi,
            Math.Clamp(currentEnd, winLo, winHi),
            Math.Clamp(idxTop, winLo, winHi),
            Math.Clamp(idxTop + 1, winLo, winHi),
            Math.Clamp(idxBot, winLo, winHi),
            Math.Clamp(idxBot + 1, winLo, winHi),
        ];

        int best = -1;
        double bestOverlap = -1d;
        double bestDistToViewport = double.PositiveInfinity;
        int bestMove = int.MaxValue;

        for (int i = 0; i < candidates.Length; i++)
        {
            int cand = candidates[i];
            double shift = anchorBottom - prefix[cand];
            double newTop = rawTop + shift;
            double newBottom = rawBottom + shift;
            double overlap = Math.Max(0d, Math.Min(newBottom, viewportH) - Math.Max(newTop, 0d));
            double distToViewport = overlap > 0d
                ? 0d
                : (newBottom <= 0d ? -newBottom : newTop - viewportH);
            int move = Math.Abs(cand - currentEnd);

            if (overlap > bestOverlap ||
                (overlap == bestOverlap && distToViewport < bestDistToViewport) ||
                (overlap == bestOverlap && distToViewport == bestDistToViewport && move < bestMove))
            {
                bestOverlap = overlap;
                bestDistToViewport = distToViewport;
                bestMove = move;
                best = cand;
            }
        }

        return best >= 0 ? best : null;
    }

    private static int FindFirstPrefixAtLeast(long[] prefix, int lo, int hi, double target)
    {
        int left = lo;
        int right = hi + 1;
        while (left < right)
        {
            int mid = left + ((right - left) >> 1);
            if (prefix[mid] < target)
            {
                left = mid + 1;
            }
            else
            {
                right = mid;
            }
        }

        return left;
    }

    private static int FindLastPrefixAtMost(long[] prefix, int lo, int hi, double target)
    {
        int left = lo - 1;
        int right = hi;
        while (left < right)
        {
            int mid = left + ((right - left + 1) >> 1);
            if (prefix[mid] <= target)
            {
                left = mid;
            }
            else
            {
                right = mid - 1;
            }
        }

        return left;
    }

    private static LogicalPoint? FindHtmlActivationPoint(
        ConsoleHitTestIndex hitTestIndex,
        HtmlButtonContext button,
        List<LogicalRect> partsOrderedByAreaDesc,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        // Pass 1: probe each clipped part's center first (largest area first)
        for (int i = 0; i < partsOrderedByAreaDesc.Count; i++)
        {
            LogicalPoint center = GetRectCenter(partsOrderedByAreaDesc[i]);
            ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(hitTestIndex, center.X, center.Y, graphics, sprites);
            if (ReferenceEquals(hit.ActiveButton, button))
            {
                return center;
            }
        }

        // Pass 2: probe 4 inset points (0.25 / 0.75 horizontal/vertical offsets) per clipped part (largest area first)
        for (int i = 0; i < partsOrderedByAreaDesc.Count; i++)
        {
            LogicalRect r = partsOrderedByAreaDesc[i];
            float x25 = r.X + (r.Width * 0.25f);
            float x75 = r.X + (r.Width * 0.75f);
            float y25 = r.Y + (r.Height * 0.25f);
            float y75 = r.Y + (r.Height * 0.75f);

            if (TryProbeHtmlPoint(hitTestIndex, button, x25, y25, graphics, sprites, out LogicalPoint pt) ||
                TryProbeHtmlPoint(hitTestIndex, button, x75, y25, graphics, sprites, out pt) ||
                TryProbeHtmlPoint(hitTestIndex, button, x25, y75, graphics, sprites, out pt) ||
                TryProbeHtmlPoint(hitTestIndex, button, x75, y75, graphics, sprites, out pt))
            {
                return pt;
            }
        }

        return null;
    }

    private static bool TryProbeHtmlPoint(
        ConsoleHitTestIndex hitTestIndex,
        HtmlButtonContext button,
        float px,
        float py,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        out LogicalPoint point)
    {
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(hitTestIndex, px, py, graphics, sprites);
        if (ReferenceEquals(hit.ActiveButton, button))
        {
            point = new LogicalPoint(px, py);
            return true;
        }

        point = default;
        return false;
    }

    private static LogicalPoint? FindCbgActivationPoint(
        ConsoleHitTestIndex hitTestIndex,
        CbgLayer cbg,
        LogicalRect clipped,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        bool hasBmap = hitTestIndex.Scene.CbgButtonMapGraphicsId.HasValue;

        LogicalPoint center = GetRectCenter(clipped);
        if (IsCbgPointValid(hitTestIndex, cbg, hasBmap, center.X, center.Y, graphics, sprites))
        {
            return center;
        }

        for (int iy = 0; iy < 5; iy++)
        {
            float py = clipped.Y + (clipped.Height * ((iy + 0.5f) / 5f));
            for (int ix = 0; ix < 5; ix++)
            {
                if (ix == 2 && iy == 2)
                {
                    continue;
                }

                float px = clipped.X + (clipped.Width * ((ix + 0.5f) / 5f));
                if (IsCbgPointValid(hitTestIndex, cbg, hasBmap, px, py, graphics, sprites))
                {
                    return new LogicalPoint(px, py);
                }
            }
        }

        return null;
    }

    private static bool IsCbgPointValid(
        ConsoleHitTestIndex hitTestIndex,
        CbgLayer cbg,
        bool hasBmap,
        float px,
        float py,
        GraphicsManager? graphics,
        SpriteRegistry? sprites)
    {
        ConsoleHitTestResult hit = ConsoleHitTester.HitTestLogicalPoint(hitTestIndex, px, py, graphics, sprites);
        return hasBmap
            ? hit.ActiveCbgButton?.ButtonValue == cbg.ButtonValue && hit.ActiveButton is null
            : hit.ActiveButton is null;
    }

    private static bool TryComputeCbgBounds(
        CbgLayer cbg,
        ConsoleScene scene,
        GraphicsManager? graphics,
        SpriteRegistry? sprites,
        out LogicalRect bounds)
    {
        if (cbg.GraphicsId.HasValue &&
            graphics is not null &&
            graphics.TryGetSurface(cbg.GraphicsId.Value, out GraphicsSurface surface))
        {
            float drawX = cbg.X;
            float drawY = cbg.Y + scene.Viewport.LogicalHeight - surface.Height;
            bounds = new LogicalRect(drawX, drawY, surface.Width, surface.Height);
            return true;
        }

        if (sprites is not null &&
            !string.IsNullOrEmpty(cbg.SpriteName) &&
            sprites.TryResolveFrame(cbg.SpriteName, graphics, scene.ElapsedAnimationMs, out SpriteResolvedFrame frame))
        {
            float x = cbg.X + frame.PosX;
            float y = cbg.Y + frame.PosY + scene.Viewport.LogicalHeight - frame.LogicalHeight;
            bounds = new LogicalRect(x, y, frame.LogicalWidth, frame.LogicalHeight);
            return true;
        }

        bounds = default;
        return false;
    }

    private static int CompareTargetsDeterministic(ConsoleFocusableTarget a, ConsoleFocusableTarget b)
    {
        int cmp = GetRowBand(a.Bounds).CompareTo(GetRowBand(b.Bounds));
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Bounds.X.CompareTo(b.Bounds.X);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Bounds.Y.CompareTo(b.Bounds.Y);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Bounds.Width.CompareTo(b.Bounds.Width);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = ((byte)a.Kind).CompareTo((byte)b.Kind);
        if (cmp != 0)
        {
            return cmp;
        }

        return StringComparer.Ordinal.Compare(a.DisplayValue, b.DisplayValue);
    }

    private static int GetRowBand(LogicalRect rect) =>
        (int)MathF.Round(rect.Y / RowBandQuantum);

    private static bool IsSameRow(LogicalRect curr, LogicalRect cand, float cy, float ty) =>
        VerticalOverlap(curr, cand) > SameRowOverlapThreshold ||
        MathF.Abs(cy - ty) <= MathF.Max(MathF.Min(curr.Height, cand.Height) * 0.6f, 2f);

    private static float VerticalOverlap(LogicalRect a, LogicalRect b) =>
        MathF.Min(a.Bottom, b.Bottom) - MathF.Max(a.Y, b.Y);

    private static float ComputePrimaryEdgeGap(LogicalRect curr, LogicalRect cand, NavigationDirection direction) =>
        direction switch
        {
            NavigationDirection.Right => MathF.Max(0f, cand.X - curr.Right),
            NavigationDirection.Left => MathF.Max(0f, curr.X - cand.Right),
            NavigationDirection.Down => MathF.Max(0f, cand.Y - curr.Bottom),
            NavigationDirection.Up => MathF.Max(0f, curr.Y - cand.Bottom),
            _ => 0f,
        };

    private static float ComputePerpEdgeGap(LogicalRect curr, LogicalRect cand, bool isHorizontal) =>
        isHorizontal
            ? MathF.Max(0f, MathF.Max(cand.Y - curr.Bottom, curr.Y - cand.Bottom))
            : MathF.Max(0f, MathF.Max(cand.X - curr.Right, curr.X - cand.Right));

    private static LogicalRect IntersectRects(LogicalRect a, LogicalRect b)
    {
        float x = MathF.Max(a.X, b.X);
        float y = MathF.Max(a.Y, b.Y);
        float right = MathF.Min(a.Right, b.Right);
        float bottom = MathF.Min(a.Bottom, b.Bottom);
        return new LogicalRect(x, y, MathF.Max(0f, right - x), MathF.Max(0f, bottom - y));
    }

    private static LogicalRect ComputeUnion(List<LogicalRect> rects)
    {
        float minX = rects[0].X;
        float minY = rects[0].Y;
        float maxRight = rects[0].Right;
        float maxBottom = rects[0].Bottom;

        for (int i = 1; i < rects.Count; i++)
        {
            LogicalRect r = rects[i];
            if (r.X < minX) minX = r.X;
            if (r.Y < minY) minY = r.Y;
            if (r.Right > maxRight) maxRight = r.Right;
            if (r.Bottom > maxBottom) maxBottom = r.Bottom;
        }

        return new LogicalRect(minX, minY, maxRight - minX, maxBottom - minY);
    }

    private static LogicalPoint GetRectCenter(LogicalRect rect) =>
        new(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
}
