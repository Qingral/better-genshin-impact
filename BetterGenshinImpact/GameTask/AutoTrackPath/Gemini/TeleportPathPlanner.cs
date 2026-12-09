using System;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.Helpers.Extensions;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal enum RouteStrategyKind
{
    DirectClick,
    ZoomOnly,
    DirectDrag,
    ZoomAndDrag,
    SwitchAreaThenPlan
}

internal sealed record CostModelParams(
    double CostSwitchAreaMs,
    double CostZoomSliderBaseMs,
    double CostZoomWheelBaseMs,
    double CostDragFixedMs,
    double CostDragMsPer100Px,
    double CostLocalLocateMs,
    bool EnableWheelZoom,
    double WheelZoomMaxDelta,
    double WheelZoomPerNotch,
    GeminiDelayProfile DelayProfile,
    double DragEfficiencyRatio,
    double CostSecondarySelectMs = 260.0);

internal sealed record PlanInput(
    string CurrentMapName,
    string TargetMapName,
    Point2f CurrentCenter,
    double CurrentZoom,
    double TargetX,
    double TargetY,
    string? TargetCountry,
    double ClickMaxZoom,
    double MaxAllowedZoom,
    double MapScaleFactor,
    double PrecisionThreshold,
    bool MapZoomEnabled,
    IReadOnlyDictionary<string, double[]> CountryPositions,
    CostModelParams CostParams,
    RECT? RealCaptureRect = null,
    RECT? DragBoundsRect = null,
    bool AllowDragOutsideWindow = true,
    double SecondarySelectMaxZoom = 0.0,
    bool CanUseSecondarySelect = false,
    DynamicBigMapOcclusions? InitialOcclusions = null,
    Point2f? KnownPlayerWorldPos = null,
    Func<Point2f, double, int?>? EstimateViewportKeyPoints = null);

internal sealed record PlanCandidate(
    RouteStrategyKind Strategy,
    double EstimatedMs,
    int DragSegments,
    int ZoomCount,
    string? SwitchAreaName,
    double? FirstTravelZoom,
    double FinalZoom,
    string Description,
    bool UseSecondarySelect = false);

internal sealed record PlannedRoute(PlanCandidate Chosen, IReadOnlyList<PlanCandidate> Candidates);

internal static class TeleportPathPlanner
{
    public static PlannedRoute PlanBestRoute(PlanInput input)
    {
        var candidates = new List<PlanCandidate>(16);
        var costParams = input.CostParams;
        var delayProfile = costParams.DelayProfile;
        var defaultDelay = GeminiDelayProfile.Default;

        var switchBaseMs = Math.Max(
            50.0,
            costParams.CostSwitchAreaMs
            + (delayProfile.TeyvatDragReadyAfterClickMs - defaultDelay.TeyvatDragReadyAfterClickMs)
            + (delayProfile.AreaDrawerOpenInitialDelayMs - defaultDelay.AreaDrawerOpenInitialDelayMs)
            + (delayProfile.AreaDrawerCloseInitialDelayMs - defaultDelay.AreaDrawerCloseInitialDelayMs)
            + 2.0 * (delayProfile.ClickPreDownMs + delayProfile.ClickHoldMs - (defaultDelay.ClickPreDownMs + defaultDelay.ClickHoldMs)));

        if (!string.Equals(input.TargetMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
            && !string.Equals(input.CurrentMapName, input.TargetMapName, StringComparison.Ordinal))
        {
            var description = MapTypesExtensions.ParseFromName(input.TargetMapName).GetDescription();
            var crossMap = new PlanCandidate(
                RouteStrategyKind.SwitchAreaThenPlan,
                switchBaseMs + 500.0,
                1,
                0,
                description,
                null,
                input.ClickMaxZoom,
                "跨图切换至 " + description);
            candidates.Add(crossMap);
            return new PlannedRoute(crossMap, candidates);
        }

        CollectSingleMapCandidates(input, input.CurrentCenter, input.CurrentZoom, input.ClickMaxZoom, 0.0, false, null, 0.0, candidates);

        var allowSecondary = input.CanUseSecondarySelect && input.SecondarySelectMaxZoom > input.ClickMaxZoom + input.PrecisionThreshold;
        var secondaryExtraMs = allowSecondary
            ? Math.Max(
                50.0,
                costParams.CostSecondarySelectMs
                + (delayProfile.OptionListPopupDelayMs - defaultDelay.OptionListPopupDelayMs)
                + (delayProfile.OptionListClickPreDownMs + delayProfile.ClickHoldMs - (defaultDelay.OptionListClickPreDownMs + defaultDelay.ClickHoldMs)))
            : 0.0;

        if (allowSecondary)
        {
            CollectSingleMapCandidates(input, input.CurrentCenter, input.CurrentZoom, input.SecondarySelectMaxZoom, secondaryExtraMs, true, null, 0.0, candidates);
        }

        if (string.Equals(input.TargetMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal) && input.CountryPositions.Count > 0)
        {
            PlanCandidate? bestPrimarySwitch = null;
            PlanCandidate? bestSecondarySwitch = null;
            var startZoom = string.Equals(input.CurrentMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
                ? input.CurrentZoom
                : AreaSwitchExecutor.IndependentToTeyvatResetZoom;

            foreach (var (areaName, pos) in input.CountryPositions)
            {
                if (pos == null || pos.Length < 2)
                {
                    continue;
                }

                var startCenter = new Point2f((float)pos[0], (float)pos[1]);
                var primaryList = new List<PlanCandidate>(6);
                CollectSingleMapCandidates(input, startCenter, startZoom, input.ClickMaxZoom, 0.0, false, areaName, switchBaseMs, primaryList);
                foreach (var item in primaryList)
                {
                    if (bestPrimarySwitch == null || item.EstimatedMs < bestPrimarySwitch.EstimatedMs)
                    {
                        bestPrimarySwitch = item;
                    }
                }

                if (!allowSecondary)
                {
                    continue;
                }

                var secondaryList = new List<PlanCandidate>(6);
                CollectSingleMapCandidates(input, startCenter, startZoom, input.SecondarySelectMaxZoom, secondaryExtraMs, true, areaName, switchBaseMs, secondaryList);
                foreach (var item in secondaryList)
                {
                    if (bestSecondarySwitch == null || item.EstimatedMs < bestSecondarySwitch.EstimatedMs)
                    {
                        bestSecondarySwitch = item;
                    }
                }
            }

            if (bestPrimarySwitch != null)
            {
                candidates.Add(bestPrimarySwitch);
            }

            if (bestSecondarySwitch != null)
            {
                candidates.Add(bestSecondarySwitch);
            }
        }

        if (candidates.Count == 0)
        {
            var fallback = new PlanCandidate(RouteStrategyKind.DirectDrag, 1000.0, 1, 0, null, null, input.ClickMaxZoom, "兜底拖动");
            candidates.Add(fallback);
            return new PlannedRoute(fallback, candidates);
        }

        candidates.Sort(static (a, b) => a.EstimatedMs.CompareTo(b.EstimatedMs));
        return new PlannedRoute(candidates[0], candidates);
    }

    private static void CollectSingleMapCandidates(
        PlanInput input,
        Point2f startCenter,
        double startZoom,
        double clickMaxZoom,
        double clickExtraMs,
        bool useSecondarySelect,
        string? switchPrefixArea,
        double switchPrefixMs,
        List<PlanCandidate> sink)
    {
        var costParams = input.CostParams;
        var delayProfile = costParams.DelayProfile;
        var localLocateMs = costParams.CostLocalLocateMs;
        var prefixDesc = switchPrefixArea == null ? string.Empty : $"切区[{switchPrefixArea}]→";
        var secondaryDesc = useSecondarySelect ? "[二次选点]" : string.Empty;

        var directClickOverlapSavings = switchPrefixArea != null
            && string.Equals(input.CurrentMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
            && string.Equals(input.TargetMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
            ? Math.Min(Math.Max(0, delayProfile.TeyvatDragReadyAfterClickMs - delayProfile.TeyvatDirectClickOrZoomReadyAfterClickMs), switchPrefixMs * 0.55)
            : 0.0;
        var effectiveSwitchPrefixMs = switchPrefixMs - directClickOverlapSavings;

        var alreadyZoomedEnough = startZoom <= clickMaxZoom + input.PrecisionThreshold;
        var (clickX, clickY) = GeminiClickSafeZone.PredictScreenPoint1080(
            input.TargetX, input.TargetY, startCenter.X, startCenter.Y, input.MapScaleFactor, startZoom, input.TargetMapName);
        var currentClickOcclusions = GetClickOcclusions(clickX, clickY, startZoom);
        var clickZoomOcclusions = currentClickOcclusions;

        if (alreadyZoomedEnough && GeminiClickSafeZone.IsSafelyClickable(
                clickX, clickY, 1.0,
                GeminiClickSafeZone.DirectClickScreenEdgeMargin,
                GeminiClickSafeZone.DirectClickUiDangerMargin,
                input.TargetCountry,
                currentClickOcclusions))
        {
            sink.Add(new PlanCandidate(
                WrapKind(RouteStrategyKind.DirectClick),
                effectiveSwitchPrefixMs + localLocateMs + clickExtraMs,
                0,
                0,
                switchPrefixArea,
                null,
                startZoom,
                $"{prefixDesc}原地直点(z={startZoom:0.00}){secondaryDesc}",
                useSecondarySelect));
        }

        if (input.MapZoomEnabled && Math.Abs(startZoom - clickMaxZoom) > input.PrecisionThreshold)
        {
            var (clickX2, clickY2) = GeminiClickSafeZone.PredictScreenPoint1080(
                input.TargetX, input.TargetY, startCenter.X, startCenter.Y, input.MapScaleFactor, clickMaxZoom, input.TargetMapName);
            clickZoomOcclusions = GetClickOcclusions(clickX2, clickY2, clickMaxZoom);
            if (GeminiClickSafeZone.IsSafelyClickable(
                    clickX2, clickY2, 1.0,
                    GeminiClickSafeZone.DirectClickScreenEdgeMargin,
                    GeminiClickSafeZone.DirectClickUiDangerMargin,
                    input.TargetCountry,
                    clickZoomOcclusions))
            {
                sink.Add(new PlanCandidate(
                    WrapKind(RouteStrategyKind.ZoomOnly),
                    effectiveSwitchPrefixMs + EstimateZoomCostMs(startZoom, clickMaxZoom, costParams) + localLocateMs + clickExtraMs,
                    0,
                    1,
                    switchPrefixArea,
                    clickMaxZoom,
                    clickMaxZoom,
                    $"{prefixDesc}单缩放直点({startZoom:0.00}→{clickMaxZoom:0.00}){secondaryDesc}",
                    useSecondarySelect));
            }
        }

        DynamicBigMapOcclusions? GetClickOcclusions(double cx, double cy, double zoom)
        {
            if (!BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(cx, cy))
            {
                return null;
            }

            if (switchPrefixArea is null)
            {
                return input.InitialOcclusions;
            }

            if (input.KnownPlayerWorldPos is Point2f player
                && BigMapDynamicOcclusionDetector.PredictOwnPlayerIndicator1080(
                    player, startCenter, input.MapScaleFactor, zoom, input.TargetMapName) is { } indicator)
            {
                return new DynamicBigMapOcclusions([indicator], HasJoinWorldBanner: false);
            }

            return null;
        }

        var needPostZoom = !alreadyZoomedEnough && input.MapZoomEnabled ? 1 : 0;
        var effStartZoom = GeminiClickSafeZone.GetEffectiveZoom(input.TargetMapName, startZoom);
        var effClickZoom = GeminiClickSafeZone.GetEffectiveZoom(input.TargetMapName, clickMaxZoom);
        var postZoomScale = needPostZoom > 0 && effClickZoom > 0.0 ? Math.Max(1.0, effStartZoom / effClickZoom) : 1.0;
        var (directDragMs, directDragSegs) = EstimateDragPhaseCostMs(
            input, startCenter, startZoom, postZoomScale, costParams,
            needPostZoom > 0 ? clickZoomOcclusions : currentClickOcclusions);
        var postZoomCost = needPostZoom > 0 ? EstimateZoomCostMs(startZoom, clickMaxZoom, costParams) : 0.0;
        var directFinalZoom = needPostZoom > 0 ? clickMaxZoom : startZoom;
        var directLocateCost = directDragSegs > 0 && needPostZoom == 0 ? 0.0 : localLocateMs;
        sink.Add(new PlanCandidate(
            WrapKind(RouteStrategyKind.DirectDrag),
            switchPrefixMs + directDragMs + postZoomCost + directLocateCost + clickExtraMs,
            directDragSegs,
            needPostZoom,
            switchPrefixArea,
            null,
            directFinalZoom,
            $"{prefixDesc}直拖{directDragSegs}段(z={startZoom:0.00}){secondaryDesc}",
            useSecondarySelect));

        if (input.MapZoomEnabled)
        {
            if (startZoom < clickMaxZoom - 0.15)
            {
                var preZoomMs = EstimateZoomCostMs(startZoom, clickMaxZoom, costParams);
                var overlap = Math.Min(preZoomMs, directClickOverlapSavings);
                var (dragMs, dragSegs) = EstimateDragPhaseCostMs(input, startCenter, clickMaxZoom, 1.0, costParams, clickZoomOcclusions);
                var locateCost = dragSegs > 0 ? 0.0 : localLocateMs;
                sink.Add(new PlanCandidate(
                    WrapKind(RouteStrategyKind.ZoomAndDrag),
                    switchPrefixMs + preZoomMs - overlap + dragMs + locateCost + clickExtraMs,
                    dragSegs,
                    1,
                    switchPrefixArea,
                    clickMaxZoom,
                    clickMaxZoom,
                    $"{prefixDesc}缩至{clickMaxZoom:0.00}拖{dragSegs}段(不回放){secondaryDesc}",
                    useSecondarySelect));
            }

            if (input.MaxAllowedZoom > clickMaxZoom + 0.25 && Math.Abs(startZoom - input.MaxAllowedZoom) > input.PrecisionThreshold)
            {
                var maxZoom = input.MaxAllowedZoom;
                var preZoomMs = EstimateZoomCostMs(startZoom, maxZoom, costParams);
                var overlap = Math.Min(preZoomMs, directClickOverlapSavings);
                var effMaxZoom = GeminiClickSafeZone.GetEffectiveZoom(input.TargetMapName, maxZoom);
                var postScale = effClickZoom > 0.0 ? Math.Max(1.0, effMaxZoom / effClickZoom) : 1.0;
                var (dragMs, dragSegs) = EstimateDragPhaseCostMs(input, startCenter, maxZoom, postScale, costParams, clickZoomOcclusions);
                var backZoomMs = EstimateZoomCostMs(maxZoom, clickMaxZoom, costParams);
                sink.Add(new PlanCandidate(
                    WrapKind(RouteStrategyKind.ZoomAndDrag),
                    switchPrefixMs + preZoomMs - overlap + dragMs + backZoomMs + localLocateMs + clickExtraMs,
                    dragSegs,
                    2,
                    switchPrefixArea,
                    maxZoom,
                    clickMaxZoom,
                    $"{prefixDesc}缩至{maxZoom:0.00}拖{dragSegs}段→回{clickMaxZoom:0.00}{secondaryDesc}",
                    useSecondarySelect));
            }
        }

        RouteStrategyKind WrapKind(RouteStrategyKind inner)
        {
            return switchPrefixArea != null ? RouteStrategyKind.SwitchAreaThenPlan : inner;
        }
    }

    private static (double TotalMs, int Segments) EstimateDragPhaseCostMs(
        PlanInput input,
        Point2f startCenter,
        double travelZoom,
        double postZoomScale,
        CostModelParams cp,
        DynamicBigMapOcclusions? dynamicOcclusions)
    {
        var effZoom = GeminiClickSafeZone.GetEffectiveZoom(input.TargetMapName, travelZoom);
        var rawDx = input.MapScaleFactor * (input.TargetX - startCenter.X) / effZoom;
        var rawDy = input.MapScaleFactor * (input.TargetY - startCenter.Y) / effZoom;
        var rawDist = Math.Sqrt(rawDx * rawDx + rawDy * rawDy);
        if (rawDist <= 5.0)
        {
            return (0.0, 0);
        }

        var earlyOffset = GeminiClickSafeZone.ComputeDragTargetOffset(
            rawDx, rawDy, 90.0, input.TargetCountry, postZoomScale, dynamicOcclusions);
        int? landingKeyPoints = null;
        if (input.EstimateViewportKeyPoints is { } estimate)
        {
            (earlyOffset, landingKeyPoints) = SelectDragLandingOffset(
                startCenter, input.TargetX, input.TargetY, travelZoom, rawDist, earlyOffset, estimate);
        }

        var needDist = Math.Max(0.0, rawDist - earlyOffset);
        if (needDist <= 5.0)
        {
            return (0.0, 0);
        }

        var scale = needDist / rawDist;
        var (slope, deadzonePx) = MapDragExecutor.GetDragPhysics(input.TargetMapName, travelZoom);
        var (segments, avgSegmentPx) = DragRunwayPlanner.EstimateDragSegments(
            rawDx * scale,
            rawDy * scale,
            input.TargetCountry,
            slope,
            deadzonePx,
            input.RealCaptureRect,
            input.DragBoundsRect,
            input.AllowDragOutsideWindow);
        if (segments <= 0)
        {
            return (0.0, 0);
        }

        var delay = cp.DelayProfile;
        var def = GeminiDelayProfile.Default;
        var fixedDelta = 2.0 * (delay.DragPreHoldMs - def.DragPreHoldMs)
            + (delay.DragStep0HoldMs - def.DragStep0HoldMs)
            + (delay.DragMinBrakeHoldMs - def.DragMinBrakeHoldMs);
        var fixedMs = Math.Max(40.0, cp.CostDragFixedMs + fixedDelta);
        var per100Ratio = cp.CostDragMsPer100Px / TpTaskGeminiConfig.DefaultCostDragMsPer100Px;
        var per100Ms = (2.5 * delay.DragStepIntervalMs + 5.0) * per100Ratio;
        var effectiveSteps = Math.Clamp(
            avgSegmentPx / MapDragExecutor.MoveStepDivisorPx,
            3.0,
            MapDragExecutor.MaxMoveSteps);
        var effectivePxForStepCost = effectiveSteps * MapDragExecutor.MoveStepDivisorPx;
        var segMs = fixedMs + effectivePxForStepCost / 100.0 * per100Ms;
        // 拆成多段短拖会产生额外的停稳/定位与回位换手开销；计入段间惩罚使规划器在一步可行时明确倾向单步长拖。
        var multiSegmentPenaltyMs = segments > 1 ? (segments - 1) * (cp.CostLocalLocateMs + 35.0) : 0.0;
        var lowFeaturePenaltyMs = landingKeyPoints switch
        {
            < BigMapRegionMatcher.CriticalLowTeyvatViewportKeyPoints => 1200.0,
            < BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints => 600.0,
            _ => 0.0
        };
        return (segments * segMs + multiSegmentPenaltyMs + lowFeaturePenaltyMs, segments);
    }

    internal static (double Offset, int? LandingKeyPoints) SelectDragLandingOffset(
        Point2f startCenter, double targetX, double targetY, double zoom, double rawDist, double safeOffset,
        Func<Point2f, double, int?> estimate)
    {
        int? CountAtOffset(double offset)
        {
            var stopRatio = offset / rawDist;
            var landing = new Point2f(
                (float)(targetX - (targetX - startCenter.X) * stopRatio),
                (float)(targetY - (targetY - startCenter.Y) * stopRatio));
            return estimate(landing, zoom);
        }

        var landingKeyPoints = CountAtOffset(safeOffset);
        if (safeOffset > 0.0 && landingKeyPoints is < BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints)
        {
            for (var divisor = 2; divisor <= 4; divisor *= 2)
            {
                var offset = safeOffset / divisor;
                var count = CountAtOffset(offset);
                if (count is >= BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints)
                {
                    return (offset, count);
                }
            }

            return (0.0, CountAtOffset(0.0));
        }

        return (safeOffset, landingKeyPoints);
    }

    public static double EstimateZoomCostMs(double fromZoom, double toZoom, CostModelParams cp)
    {
        var delta = Math.Abs(toZoom - fromZoom);
        if (delta <= 0.05)
        {
            return 0.0;
        }

        var delay = cp.DelayProfile;
        var def = GeminiDelayProfile.Default;
        if (cp.EnableWheelZoom && delta <= cp.WheelZoomMaxDelta)
        {
            var notches = Math.Max(1, (int)Math.Round(delta / Math.Max(0.02, cp.WheelZoomPerNotch)));
            if (notches <= MapZoomExecutor.MaxWheelNotchesSingleShot)
            {
                return Math.Max(
                    20.0,
                    cp.CostZoomWheelBaseMs
                    + (delay.WheelPreScrollDelayMs - def.WheelPreScrollDelayMs)
                    + (delay.WheelSettleMs - def.WheelSettleMs))
                    + notches * (delay.WheelNotchIntervalMs + 1.0);
            }
        }

        return Math.Max(
            30.0,
            cp.CostZoomSliderBaseMs
            + 4.0 * (delay.OperationStepDelayMs - def.OperationStepDelayMs)
            + (delay.SliderPostMoveSettleMs - def.SliderPostMoveSettleMs)
            + 0.5 * (delay.SliderZoomStableTimeoutLongMs - def.SliderZoomStableTimeoutLongMs));
    }
}
