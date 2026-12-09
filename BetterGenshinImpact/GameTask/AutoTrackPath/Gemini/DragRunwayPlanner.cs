using System;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal readonly record struct DragRunwaySelection(
    bool Found,
    double StartX1080,
    double StartY1080,
    double ClampedDx1080,
    double ClampedDy1080,
    double RunwayScale,
    double MaxAvailableRunwayPx1080,
    int AvoidedIconCount);

internal sealed record DragStepOutcome(
    bool Succeeded,
    bool ZeroMoveDetected,
    bool BlockedByPopup,
    Point2f NewCenter,
    double ExpectedWorldDist,
    double ActualWorldDist,
    double Ratio,
    double Cosine,
    Point2d Start1080P,
    bool UsedDeadReckon = false,
    Rect VerifiedRect = default,
    DynamicBigMapOcclusions? Occlusions = null);

internal readonly record struct DragLocateResult(
    bool Found,
    Point2f Center,
    bool UsedDeadReckon,
    Rect VerifiedRect = default,
    DynamicBigMapOcclusions? Occlusions = null);

internal static class DragRunwayPlanner
{
    private const double RunwayScreenMargin1080 = 22.0;
    private const double IconAvoidRadius1080 = 45.0;
    private const double FailedStartAvoidRadius1080 = 55.0;
    private const double OuterEdgeSafeMinInset1080 = 4.0;
    private const double OuterEdgeSafeMaxInset1080 = 10.0;
    private const double OuterEdgeAnchorInset1080 = 6.0;
    private const double InteriorStartMinX1080 = 195.0;
    private const double InteriorStartMaxX1080 = 1724.0;
    private const double InteriorStartMinY1080 = 181.0;
    private const double InteriorStartMaxY1080 = 901.0;

    private static readonly double[] GridXs =
    [
        80.0, 180.0, 320.0, 480.0, 640.0, 800.0, 960.0,
        1120.0, 1280.0, 1440.0, 1600.0, 1740.0, 1840.0
    ];

    private static readonly double[] GridYs =
    [
        70.0, 180.0, 300.0, 420.0, 540.0, 660.0, 780.0, 900.0, 1005.0
    ];

    public static IReadOnlyList<Point2d> ProjectVisibleIconsTo1080P(
        IReadOnlyList<GiTpPosition>? points,
        Point2f centerGenshin,
        double zoomLevel,
        double mapScaleFactor,
        string? mapName = null)
    {
        var effectiveZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, zoomLevel);
        if (points == null || points.Count == 0 || effectiveZoom <= 0.0 || !double.IsFinite(effectiveZoom))
        {
            return Array.Empty<Point2d>();
        }

        var list = new List<Point2d>(32);
        foreach (var point in points)
        {
            var sx = 960.0 - mapScaleFactor * (point.X - centerGenshin.X) / effectiveZoom;
            var sy = 540.0 - mapScaleFactor * (point.Y - centerGenshin.Y) / effectiveZoom;
            if (sx >= -30.0 && sx <= 1950.0 && sy >= -30.0 && sy <= 1110.0)
            {
                list.Add(new Point2d(sx, sy));
            }
        }

        return list;
    }

    public static RECT ComputeEffectiveDragBounds(RECT captureRect, RECT monitorRect, RECT monitorWorkRect, int marginPx = 20)
    {
        var margin = Math.Max(10, marginPx);
        var left = Math.Max(monitorRect.Left + margin, Math.Min(captureRect.Left + margin, monitorWorkRect.Left + margin));
        var top = Math.Max(monitorRect.Top + margin, Math.Min(captureRect.Top + margin, monitorWorkRect.Top + margin));
        var right = Math.Min(monitorRect.Right - margin, Math.Max(captureRect.Right - margin, monitorWorkRect.Right - margin));
        var bottom = Math.Min(monitorRect.Bottom - margin, Math.Max(captureRect.Bottom - margin, monitorWorkRect.Bottom - margin));
        if (right <= left + 100 || bottom <= top + 100)
        {
            return new RECT(monitorRect.Left + margin, monitorRect.Top + margin, monitorRect.Right - margin, monitorRect.Bottom - margin);
        }

        return new RECT(left, top, right, bottom);
    }

    public static DragRunwaySelection SelectBestDragRunway(
        double intentDx1080,
        double intentDy1080,
        string? country,
        IReadOnlyList<Point2d>? iconCenters1080P = null,
        IReadOnlyList<Point2d>? failedStarts1080P = null,
        RECT? realCaptureRect = null,
        RECT? dragBoundsRect = null,
        double zoomOutMax1080PRatio = 1.0,
        double dpiAmplify = 1.0,
        bool allowRandomizeTopCandidates = true,
        bool allowDragOutsideWindow = true,
        DynamicBigMapOcclusions? dynamicOcclusions = null,
        bool useConservativeFallbackWhenNoOcclusions = false)
    {
        var intentLen = Math.Sqrt(intentDx1080 * intentDx1080 + intentDy1080 * intentDy1080);
        if (!double.IsFinite(intentLen) || intentLen < 0.001)
        {
            return new DragRunwaySelection(false, 960.0, 540.0, 0.0, 0.0, 1.0, 0.0, iconCenters1080P?.Count ?? 0);
        }

        var ux = intentDx1080 / intentLen;
        var uy = intentDy1080 / intentLen;
        var useConservativeInterior = useConservativeFallbackWhenNoOcclusions && dynamicOcclusions is null;
        var candidates = new HashSet<Point2d>(GridXs.Length * GridYs.Length + 50);

        foreach (var gx in GridXs)
        {
            foreach (var gy in GridYs)
            {
                candidates.Add(new Point2d(gx, gy));
            }
        }

        ReadOnlySpan<double> leftYs = [6.0, 120.0, 220.0, 340.0, 460.0, 540.0, 640.0, 760.0, 880.0, 960.0, 1015.0, 1074.0];
        ReadOnlySpan<double> topXs = [6.0, 150.0, 260.0, 420.0, 540.0, 680.0, 820.0, 960.0, 1120.0, 1300.0, 1500.0, 1680.0, 1840.0, 1914.0];
        ReadOnlySpan<double> rightYs = [6.0, 120.0, 220.0, 340.0, 460.0, 540.0, 640.0, 760.0, 880.0, 960.0, 1015.0, 1074.0];
        ReadOnlySpan<double> bottomXs = [6.0, 150.0, 260.0, 420.0, 620.0, 800.0, 960.0, 1120.0, 1300.0, 1500.0, 1680.0, 1840.0, 1914.0];

        foreach (var y in leftYs) candidates.Add(new Point2d(OuterEdgeAnchorInset1080, y));
        foreach (var x in topXs) candidates.Add(new Point2d(x, OuterEdgeAnchorInset1080));
        foreach (var y in rightYs) candidates.Add(new Point2d(1920.0 - OuterEdgeAnchorInset1080, y));
        foreach (var x in bottomXs) candidates.Add(new Point2d(x, 1080.0 - OuterEdgeAnchorInset1080));

        var scored = new List<(Point2d Start, double MaxRunway, double Slack)>();
        foreach (var pt in candidates)
        {
            if (IsSafeDragStart1080(pt.X, pt.Y, country, iconCenters1080P, failedStarts1080P, dynamicOcclusions, useConservativeInterior))
            {
                var maxRunway = ComputeMaxRunway1080(pt.X, pt.Y, ux, uy, realCaptureRect, dragBoundsRect, zoomOutMax1080PRatio, dpiAmplify, allowDragOutsideWindow);
                if (maxRunway >= 25.0)
                {
                    scored.Add((pt, maxRunway, maxRunway - intentLen));
                }
            }
        }

        if (scored.Count == 0)
        {
            foreach (var pt in candidates)
            {
                if (!IsInOuterEdgeSafeStrip1080(pt.X, pt.Y)
                    && IsSafeDragStart1080(pt.X, pt.Y, country, null, failedStarts1080P, dynamicOcclusions, useConservativeInterior))
                {
                    var maxRunway = ComputeMaxRunway1080(pt.X, pt.Y, ux, uy, realCaptureRect, dragBoundsRect, zoomOutMax1080PRatio, dpiAmplify, allowDragOutsideWindow);
                    if (maxRunway >= 25.0)
                    {
                        scored.Add((pt, maxRunway, maxRunway - intentLen));
                    }
                }
            }
        }

        if (scored.Count == 0)
        {
            return new DragRunwaySelection(false, 960.0, 540.0, 0.0, 0.0, 0.0, 0.0, iconCenters1080P?.Count ?? 0);
        }

        scored.Sort(static (a, b) =>
        {
            var aFull = a.Slack >= -1e-6;
            var bFull = b.Slack >= -1e-6;
            if (aFull != bFull)
            {
                return aFull ? -1 : 1;
            }

            if (aFull)
            {
                // 同样能一步拖到位时，优先画布内安全起点，避开 6px 极边缘触发窗口边栏无响应。
                var aEdge = IsInOuterEdgeSafeStrip1080(a.Start.X, a.Start.Y);
                var bEdge = IsInOuterEdgeSafeStrip1080(b.Start.X, b.Start.Y);
                if (aEdge != bEdge)
                {
                    return aEdge ? 1 : -1;
                }
            }

            return b.MaxRunway.CompareTo(a.MaxRunway);
        });

        var topLimit = allowRandomizeTopCandidates
            ? Math.Max(1, Math.Min(scored.Count, (int)Math.Ceiling(scored.Count * 0.15)))
            : 1;
        var bestFull = scored[0].Slack >= -1e-6;
        var topIsInterior = !IsInOuterEdgeSafeStrip1080(scored[0].Start.X, scored[0].Start.Y);
        var runwayFloor = scored[0].MaxRunway * 0.98;
        var poolCount = 1;
        for (var i = 1; i < topLimit; i++)
        {
            if (bestFull && (scored[i].Slack < 0.0
                || (topIsInterior && IsInOuterEdgeSafeStrip1080(scored[i].Start.X, scored[i].Start.Y))))
            {
                break;
            }

            if (!bestFull && scored[i].MaxRunway < runwayFloor)
            {
                break;
            }

            poolCount++;
        }

        var chosen = scored[allowRandomizeTopCandidates ? Random.Shared.Next(poolCount) : 0];
        var scale = Math.Clamp(chosen.MaxRunway / intentLen, 0.0, 1.0);
        return new DragRunwaySelection(
            true,
            chosen.Start.X,
            chosen.Start.Y,
            intentDx1080 * scale,
            intentDy1080 * scale,
            scale,
            chosen.MaxRunway,
            iconCenters1080P?.Count ?? 0);
    }

    public static (int Segments, double AvgSegmentPx) EstimateDragSegments(
        double needDx1080,
        double needDy1080,
        string? country,
        double dragSlope,
        double deadzonePx = 55.0,
        RECT? realCaptureRect = null,
        RECT? dragBoundsRect = null,
        bool allowDragOutsideWindow = true)
    {
        var dist = Math.Sqrt(needDx1080 * needDx1080 + needDy1080 * needDy1080);
        if (!double.IsFinite(dist) || dist <= 5.0)
        {
            return (0, 0.0);
        }

        var slope = Math.Clamp(dragSlope, 0.55, 1.15);
        var deadzone = Math.Clamp(deadzonePx, 0.0, 120.0);
        var physScale = (dist / slope + deadzone) / dist;
        var selection = SelectBestDragRunway(
            needDx1080 * physScale,
            needDy1080 * physScale,
            country,
            null,
            null,
            realCaptureRect,
            dragBoundsRect,
            1.0,
            1.0,
            false,
            allowDragOutsideWindow);
        var maxRunway = selection.Found && selection.MaxAvailableRunwayPx1080 > 150.0
            ? selection.MaxAvailableRunwayPx1080
            : 850.0;
        var effectivePerSeg = Math.Max(200.0, (maxRunway * 0.98 - deadzone) * slope);
        var segments = Math.Max(1, (int)Math.Ceiling(dist / effectivePerSeg));
        var totalDragPx = dist / slope + segments * deadzone;
        return (segments, totalDragPx / segments);
    }

    private static bool IsInOuterEdgeSafeStrip1080(double x, double y)
    {
        if (x < OuterEdgeSafeMinInset1080 || x > 1920.0 - OuterEdgeSafeMinInset1080
            || y < OuterEdgeSafeMinInset1080 || y > 1080.0 - OuterEdgeSafeMinInset1080)
        {
            return false;
        }

        return x < OuterEdgeSafeMaxInset1080
            || x > 1920.0 - OuterEdgeSafeMaxInset1080
            || y < OuterEdgeSafeMaxInset1080
            || y > 1080.0 - OuterEdgeSafeMaxInset1080;
    }

    private static bool IsSafeDragStart1080(
        double x,
        double y,
        string? country,
        IReadOnlyList<Point2d>? iconCenters1080P,
        IReadOnlyList<Point2d>? failedStarts1080P,
        DynamicBigMapOcclusions? dynamicOcclusions,
        bool useConservativeInterior)
    {
        if (!IsInOuterEdgeSafeStrip1080(x, y))
        {
            if ((useConservativeInterior
                    && (x < InteriorStartMinX1080 || x > InteriorStartMaxX1080
                        || y < InteriorStartMinY1080 || y > InteriorStartMaxY1080))
                || !GeminiClickSafeZone.IsSafelyClickable(x, y, 1.0, 45.0, 22.0, country, dynamicOcclusions))
            {
                return false;
            }
        }

        if (BigMapDynamicOcclusionDetector.IsPointOccluded1080(x, y, dynamicOcclusions,
                BigMapDynamicOcclusionDetector.DragIndicatorRadius1080))
        {
            return false;
        }

        if (iconCenters1080P != null)
        {
            const double iconRadiusSq = IconAvoidRadius1080 * IconAvoidRadius1080;
            foreach (var icon in iconCenters1080P)
            {
                var dx = x - icon.X;
                var dy = y - icon.Y;
                if (dx * dx + dy * dy <= iconRadiusSq)
                {
                    return false;
                }
            }
        }

        if (failedStarts1080P != null)
        {
            const double failedRadiusSq = FailedStartAvoidRadius1080 * FailedStartAvoidRadius1080;
            foreach (var failed in failedStarts1080P)
            {
                var dx = x - failed.X;
                var dy = y - failed.Y;
                if (dx * dx + dy * dy <= failedRadiusSq)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static double ComputeMaxRunway1080(
        double startX1080,
        double startY1080,
        double ux,
        double uy,
        RECT? realCaptureRect,
        RECT? dragBoundsRect,
        double zoomOutMax1080PRatio,
        double dpiAmplify,
        bool allowDragOutsideWindow)
    {
        var maxRunway = double.PositiveInfinity;
        var hasDragBounds = dragBoundsRect is { } db && db.Right > db.Left && db.Bottom > db.Top;
        var hasCaptureRect = realCaptureRect is { } cr && cr.Width > 0 && cr.Height > 0;
        var canUseOutside = allowDragOutsideWindow && hasCaptureRect && hasDragBounds;

        if (!canUseOutside)
        {
            const double minX = RunwayScreenMargin1080;
            const double maxX = 1920.0 - RunwayScreenMargin1080;
            const double minY = RunwayScreenMargin1080;
            const double maxY = 1080.0 - RunwayScreenMargin1080;
            if (ux > 1e-6) maxRunway = Math.Min(maxRunway, (maxX - startX1080) / ux);
            else if (ux < -1e-6) maxRunway = Math.Min(maxRunway, (minX - startX1080) / ux);
            if (uy > 1e-6) maxRunway = Math.Min(maxRunway, (maxY - startY1080) / uy);
            else if (uy < -1e-6) maxRunway = Math.Min(maxRunway, (minY - startY1080) / uy);
        }

        if (hasCaptureRect && hasDragBounds)
        {
            var cap = realCaptureRect!.Value;
            var bounds = dragBoundsRect!.Value;
            var scaleX = Math.Max(1e-6, cap.Width / 1920.0);
            var scaleY = Math.Max(1e-6, cap.Height / 1080.0);
            var screenX = cap.X + startX1080 * scaleX;
            var screenY = cap.Y + startY1080 * scaleY;
            var amp = Math.Max(1.0, dpiAmplify);
            if (ux > 1e-6) maxRunway = Math.Min(maxRunway, (bounds.Right - screenX) / (ux * scaleX * amp));
            else if (ux < -1e-6) maxRunway = Math.Min(maxRunway, (bounds.Left - screenX) / (ux * scaleX * amp));
            if (uy > 1e-6) maxRunway = Math.Min(maxRunway, (bounds.Bottom - screenY) / (uy * scaleY * amp));
            else if (uy < -1e-6) maxRunway = Math.Min(maxRunway, (bounds.Top - screenY) / (uy * scaleY * amp));
        }

        return double.IsFinite(maxRunway) ? Math.Max(0.0, maxRunway) : 0.0;
    }
}
