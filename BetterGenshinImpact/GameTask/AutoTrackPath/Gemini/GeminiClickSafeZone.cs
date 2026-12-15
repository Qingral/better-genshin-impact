using System;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal static class GeminiClickSafeZone
{
    public readonly struct DangerRect
    {
        public readonly double X0;
        public readonly double Y0;
        public readonly double W;
        public readonly double H;

        public DangerRect(double x0, double y0, double w, double h)
        {
            X0 = x0;
            Y0 = y0;
            W = w;
            H = h;
        }
    }

    public const double ScreenWidth1080 = 1920.0;
    public const double ScreenHeight1080 = 1080.0;
    public const double CalibratedMapScaleFactor = 2.3386d;
    public const double DefaultEarlyStopMargin = 40.0;
    public const double DirectClickScreenEdgeMargin = 25.0;
    public const double DirectClickUiDangerMargin = 8.0;
    public const double DragEarlyStopScreenEdgeMargin = 35.0;
    public const double DragEarlyStopUiDangerMargin = 18.0;

    /// <summary>六个通用静态界面 UI 危险矩形（1080p 基准）。</summary>
    public static readonly DangerRect[] DangerRects =
    [
        new DangerRect(8.0, 8.0, 392.0, 422.0),       // 左上：任务/派蒙栏
        new DangerRect(930.0, 8.0, 982.0, 92.0),      // 右上：树脂显示
        new DangerRect(8.0, 422.0, 65.0, 234.0),      // 左中：缩放滑块与加减按钮
        new DangerRect(1780.0, 350.0, 132.0, 374.0),  // 右中：图层按钮竖条
        new DangerRect(8.0, 975.0, 99.0, 97.0),       // 左下：设置与分层地图按钮
        new DangerRect(1457.0, 975.0, 455.0, 97.0)    // 右下：地区、探索度与切区按钮
    ];

    /// <summary>至冬地图底部额外覆盖层危险矩形。</summary>
    public static readonly DangerRect[] DangerRectsSnezhnaya =
    [
        new DangerRect(799.0, 984.0, 329.0, 88.0)
    ];

    public static bool IsInDangerZone(double clickX, double clickY, double ratio, string? country = null)
    {
        foreach (var rect in DangerRects)
        {
            if (clickX >= rect.X0 * ratio && clickX < (rect.X0 + rect.W) * ratio
                && clickY >= rect.Y0 * ratio && clickY < (rect.Y0 + rect.H) * ratio)
            {
                return true;
            }
        }

        if (string.Equals(country, "至冬", StringComparison.Ordinal))
        {
            foreach (var rect in DangerRectsSnezhnaya)
            {
                if (clickX >= rect.X0 * ratio && clickX < (rect.X0 + rect.W) * ratio
                    && clickY >= rect.Y0 * ratio && clickY < (rect.Y0 + rect.H) * ratio)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsWithinScreen(double clickX, double clickY, double ratio)
    {
        return clickX >= 0.0 && clickX <= ScreenWidth1080 * ratio
            && clickY >= 0.0 && clickY <= ScreenHeight1080 * ratio;
    }

    public static bool IsClickable(
        double clickX,
        double clickY,
        double ratio,
        string? country = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        return IsWithinScreen(clickX, clickY, ratio)
            && !IsInDangerZone(clickX, clickY, ratio, country)
            && !IsDynamicallyOccluded(clickX, clickY, ratio, dynamicOcclusions);
    }

    public static bool IsInDangerZoneWithMargin(
        double clickX,
        double clickY,
        double ratio,
        double margin,
        string? country = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        return IsInDangerZoneWithMargins(clickX, clickY, ratio, margin, margin, country, dynamicOcclusions);
    }

    public static bool IsInDangerZoneWithMargins(
        double clickX,
        double clickY,
        double ratio,
        double screenEdgeMargin,
        double uiDangerMargin,
        string? country = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        if (clickX < screenEdgeMargin * ratio
            || clickY < screenEdgeMargin * ratio
            || clickX > (ScreenWidth1080 - screenEdgeMargin) * ratio
            || clickY > (ScreenHeight1080 - screenEdgeMargin) * ratio)
        {
            return true;
        }

        foreach (var rect in DangerRects)
        {
            if (clickX >= (rect.X0 - uiDangerMargin) * ratio && clickX < (rect.X0 + rect.W + uiDangerMargin) * ratio
                && clickY >= (rect.Y0 - uiDangerMargin) * ratio && clickY < (rect.Y0 + rect.H + uiDangerMargin) * ratio)
            {
                return true;
            }
        }

        if (string.Equals(country, "至冬", StringComparison.Ordinal))
        {
            foreach (var rect in DangerRectsSnezhnaya)
            {
                if (clickX >= (rect.X0 - uiDangerMargin) * ratio && clickX < (rect.X0 + rect.W + uiDangerMargin) * ratio
                    && clickY >= (rect.Y0 - uiDangerMargin) * ratio && clickY < (rect.Y0 + rect.H + uiDangerMargin) * ratio)
                {
                    return true;
                }
            }
        }

        return IsDynamicallyOccluded(clickX, clickY, ratio, dynamicOcclusions);
    }

    private static bool IsDynamicallyOccluded(
        double clickX,
        double clickY,
        double ratio,
        DynamicBigMapOcclusions? dynamicOcclusions)
    {
        return dynamicOcclusions is not null
            && dynamicOcclusions != DynamicBigMapOcclusions.Empty
            && BigMapDynamicOcclusionDetector.IsPointOccluded1080(clickX / ratio, clickY / ratio, dynamicOcclusions);
    }

    public static bool IsSafelyClickable(
        double clickX,
        double clickY,
        double ratio,
        double margin,
        string? country = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        return !IsInDangerZoneWithMargin(clickX, clickY, ratio, margin, country, dynamicOcclusions);
    }

    public static bool IsSafelyClickable(
        double clickX,
        double clickY,
        double ratio,
        double screenEdgeMargin,
        double uiDangerMargin,
        string? country = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        return !IsInDangerZoneWithMargins(clickX, clickY, ratio, screenEdgeMargin, uiDangerMargin, country, dynamicOcclusions);
    }

    public static double ResolveCalibratedMapScaleFactor(double configuredScaleFactor)
    {
        return !double.IsFinite(configuredScaleFactor) || configuredScaleFactor <= 0.0
            || Math.Abs(configuredScaleFactor - 2.361d) <= 0.01d
            ? CalibratedMapScaleFactor
            : configuredScaleFactor;
    }

    /// <summary>将缩放滑块读数换算为各地图实测的等效缩放倍率。</summary>
    public static double GetEffectiveZoom(string? mapName, double zoomLevel)
    {
        if (!double.IsFinite(zoomLevel) || zoomLevel <= 0.0)
        {
            return zoomLevel;
        }

        if (string.IsNullOrEmpty(mapName) || string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
        {
            return zoomLevel;
        }

        if (string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal))
        {
            return Math.Max(0.5, 1.6 * zoomLevel - 0.6);
        }

        return 0.6 * zoomLevel + 0.4;
    }

    public static (double ClickX1080, double ClickY1080) PredictScreenPoint1080(
        double targetX,
        double targetY,
        double centerX,
        double centerY,
        double mapScaleFactor,
        double zoomLevel,
        string? mapName = null)
    {
        var effectiveZoom = GetEffectiveZoom(mapName, zoomLevel);
        var clickX = 960.0 - mapScaleFactor * (targetX - centerX) / effectiveZoom;
        var clickY = 540.0 - mapScaleFactor * (targetY - centerY) / effectiveZoom;
        return (clickX, clickY);
    }

    public static bool IsStandard16By9(int width, int height)
    {
        return width > 0 && height > 0 && Math.Abs((double)width / height - 16.0 / 9.0) <= 0.02;
    }

    public static bool TryComputeGeometricClick(
        double targetX,
        double targetY,
        double centerX,
        double centerY,
        double mapScaleFactor,
        double zoomLevel,
        string? mapName,
        int captureWidth,
        int captureHeight,
        double zoomOutMax1080PRatio,
        string? country,
        out double clickX,
        out double clickY,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        clickX = clickY = 0;
        if (!IsStandard16By9(captureWidth, captureHeight)
            || !double.IsFinite(zoomLevel) || zoomLevel is < 1.0 or > 6.0
            || !double.IsFinite(targetX) || !double.IsFinite(targetY)
            || !double.IsFinite(centerX) || !double.IsFinite(centerY)
            || !double.IsFinite(mapScaleFactor) || mapScaleFactor <= 0
            || !double.IsFinite(zoomOutMax1080PRatio) || zoomOutMax1080PRatio <= 0)
        {
            return false;
        }

        var (x1080, y1080) = PredictScreenPoint1080(targetX, targetY, centerX, centerY, mapScaleFactor, zoomLevel, mapName);
        double projectedX = x1080 * (captureWidth / ScreenWidth1080);
        double projectedY = y1080 * (captureHeight / ScreenHeight1080);
        if (!double.IsFinite(projectedX) || !double.IsFinite(projectedY)
            || !IsSafelyClickable(projectedX, projectedY, zoomOutMax1080PRatio,
                DirectClickScreenEdgeMargin, DirectClickUiDangerMargin, country)
            || IsDynamicallyOccluded(x1080, y1080, 1.0, dynamicOcclusions))
        {
            return false;
        }

        clickX = projectedX;
        clickY = projectedY;
        return true;
    }

    public static double ComputeDragTargetOffset(
        double rawDxPx,
        double rawDyPx,
        double safeMarginPx = 90.0,
        string? country = null,
        double postZoomScale = 1.0,
        DynamicBigMapOcclusions? dynamicOcclusions = null)
    {
        var dist = Math.Sqrt(rawDxPx * rawDxPx + rawDyPx * rawDyPx);
        if (!double.IsFinite(dist) || dist <= 1e-6)
        {
            return 0.0;
        }

        var ux = rawDxPx / dist;
        var uy = rawDyPx / dist;
        var scale = double.IsFinite(postZoomScale) && postZoomScale > 1.0 ? postZoomScale : 1.0;
        var result = 0.0;
        var maxOffset = Math.Min(dist, 920.0);
        for (double offset = 20.0; offset <= maxOffset; offset += 20.0)
        {
            var scaled = offset * scale;
            var clickX = 960.0 - ux * scaled;
            var clickY = 540.0 - uy * scaled;
            var lookaheadX = 960.0 - ux * (scaled + 60.0 * scale);
            var lookaheadY = 540.0 - uy * (scaled + 60.0 * scale);
            if (!IsSafelyClickable(clickX, clickY, 1.0, safeMarginPx, country, dynamicOcclusions)
                || !IsSafelyClickable(lookaheadX, lookaheadY, 1.0, Math.Max(45.0, safeMarginPx - 35.0), country, dynamicOcclusions))
            {
                break;
            }

            result = offset;
        }

        return result;
    }
}
