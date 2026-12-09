using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.Helpers;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal sealed class MapDragExecutor
{
    internal const int MapSamplePointCount = 12;
    internal const double HighZoomThreshold = 5.2;
    internal const int MoveStepDivisorPx = 40;
    internal const int MaxMoveSteps = 40;
    private const int LongDragThresholdPx = 950;

    private static readonly object EfficiencyLock = new();
    private static readonly Dictionary<string, double> MapSlopeRatios = new(StringComparer.Ordinal);

    private readonly double _effectiveMapScaleFactor;
    private readonly TpTaskGeminiConfig _settings;
    private readonly GeminiDelayProfile _delays;
    private readonly GeminiTeleportAssets _assets;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;

    public MapDragExecutor(
        double effectiveMapScaleFactor,
        TpTaskGeminiConfig settings,
        GeminiDelayProfile delays,
        GeminiTeleportAssets assets,
        ILogger logger,
        CancellationToken ct)
    {
        _effectiveMapScaleFactor = effectiveMapScaleFactor;
        _settings = settings;
        _delays = delays;
        _assets = assets;
        _logger = logger;
        _ct = ct;
    }

    internal static bool IsHighZoomDrag(double zoomLevel) => zoomLevel >= HighZoomThreshold;

    public static double GetEfficiencyRatio(string mapName, double zoomLevel = 4.4)
    {
        return GetDragPhysics(mapName, zoomLevel).Slope;
    }

    public static (double Slope, double DeadzonePx) GetDragPhysics(string mapName, double zoomLevel = 4.4)
    {
        var (key, defaultSlope, deadzonePx, _, _) = GetPhysicsProfile(mapName, zoomLevel);
        lock (EfficiencyLock)
        {
            var slope = !string.IsNullOrEmpty(key) && MapSlopeRatios.TryGetValue(key, out var calibrated)
                ? calibrated
                : defaultSlope;
            return (slope, deadzonePx);
        }
    }

    private static (string Key, double DefaultSlope, double DeadzonePx, double MinClamp, double MaxClamp) GetPhysicsProfile(string mapName, double zoomLevel)
    {
        if (string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
        {
            return IsHighZoomDrag(zoomLevel)
                ? ("Teyvat:high", 1.0, 63.0, 0.86, 1.12)
                : ("Teyvat", 0.94, 63.0, 0.78, 1.08);
        }

        return (mapName, 0.96, 63.0, 0.65, 1.1);
    }

    public async Task<DragStepOutcome> ExecuteDragStepAsync(
        int iteration,
        string mapName,
        string? country,
        Point2f currentCenter,
        double currentZoom,
        double needWorldDx,
        double needWorldDy,
        IReadOnlyList<Point2d> failedStarts1080P,
        Func<string, Point2f, double, double, double, bool, bool, DragLocateResult> locateCenterWithPrior,
        Func<int, Task> waitMapStableAsync,
        TeleportProbeSession? probe = null,
        Point2f? finalTargetWorld = null,
        bool canDeadReckon = false,
        bool preferRectOnEnd = false,
        DynamicBigMapOcclusions? currentOcclusions = null)
    {
        var sw = Stopwatch.StartNew();
        var isTeyvatMap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        var effectiveZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
        var rawPxDx = _effectiveMapScaleFactor * needWorldDx / effectiveZoom;
        var rawPxDy = _effectiveMapScaleFactor * needWorldDy / effectiveZoom;
        var rawPxDist = Math.Sqrt(rawPxDx * rawPxDx + rawPxDy * rawPxDy);

        var (slope, deadzonePx) = GetDragPhysics(mapName, currentZoom);
        var intentLen = rawPxDist > 0.001 ? rawPxDist / slope + deadzonePx : 0.0;
        var intentScale = rawPxDist > 0.001 ? intentLen / rawPxDist : 1.0;
        var intentDx = rawPxDx * intentScale;
        var intentDy = rawPxDy * intentScale;

        IReadOnlyList<Point2d> iconCenters1080P = Array.Empty<Point2d>();
        if (MapLazyAssets.Get().ScenesDic.TryGetValue(mapName, out var sceneInfo))
        {
            iconCenters1080P = DragRunwayPlanner.ProjectVisibleIconsTo1080P(
                sceneInfo.Points, currentCenter, currentZoom, _effectiveMapScaleFactor, mapName);
        }

        var (realRect, dragBoundsRect) = GetCurrentWindowAndDragBounds();
        var runway = DragRunwayPlanner.SelectBestDragRunway(
            intentDx,
            intentDy,
            country,
            iconCenters1080P,
            failedStarts1080P,
            realRect,
            dragBoundsRect,
            TaskContext.Instance().SystemInfo.ZoomOutMax1080PRatio,
            1.0,
            true,
            _settings.AllowDragOutsideWindow,
            dynamicOcclusions: GeminiClickSafeZone.IsStandard16By9(realRect.Width, realRect.Height) ? currentOcclusions : null,
            useConservativeFallbackWhenNoOcclusions: true);
        if (!runway.Found)
        {
            return new DragStepOutcome(false, true, false, currentCenter, 0.0, 0.0, 0.0, 1.0, new Point2d(960.0, 540.0),
                Occlusions: currentOcclusions);
        }

        var dragDx1080 = runway.ClampedDx1080;
        var dragDy1080 = runway.ClampedDy1080;
        var dragLenPx = Math.Sqrt(dragDx1080 * dragDx1080 + dragDy1080 * dragDy1080);
        var steps = Math.Clamp((int)(dragLenPx / MoveStepDivisorPx), 3, MaxMoveSteps);
        var startPt = new Point2d(runway.StartX1080, runway.StartY1080);

        var rawExpectedWorldDx = dragDx1080 * effectiveZoom / _effectiveMapScaleFactor;
        var rawExpectedWorldDy = dragDy1080 * effectiveZoom / _effectiveMapScaleFactor;
        var rawExpectedWorldDist = Math.Sqrt(rawExpectedWorldDx * rawExpectedWorldDx + rawExpectedWorldDy * rawExpectedWorldDy);
        var expectedNetPx = Math.Max(dragLenPx * 0.25, (dragLenPx - deadzonePx) * slope);
        var expectedRatio = dragLenPx > 0.001 ? Math.Min(1.05, expectedNetPx / dragLenPx) : 0.0;
        var predictedCenter = currentCenter + new Point2f((float)(rawExpectedWorldDx * expectedRatio), (float)(rawExpectedWorldDy * expectedRatio));
        var priorRadius = Math.Clamp(rawExpectedWorldDist * 1.5 + 450.0, 450.0, 2200.0);

        var blockedByPopup = false;
        var midCheckZeroMove = false;
        var noMotionAfterDrag = false;
        var isMouseDown = false;
        var locateFailed = false;
        var usedDeadReckon = false;
        var recognizedCenter = currentCenter;
        Rect verifiedRect = default;
        DynamicBigMapOcclusions? settledOcclusions = null;

        var stepInterval = _delays.DragStepIntervalMs;
        var preHold = _delays.DragPreHoldMs;
        var step0Hold = _delays.DragStep0HoldMs;

        MoveTo1080P(startPt.X, startPt.Y, realRect);
        await PreciseDelayHelper.DelayAsync(preHold, _ct);

        var sampleBefore = new Vec3b[MapSamplePointCount];
        var sampleMid = new Vec3b[MapSamplePointCount];
        var hasSample = false;
        var sampleIsFlat = false;

        try
        {
            InputHub.Foreground.Mouse.LeftButtonDown();
            isMouseDown = true;
            await PreciseDelayHelper.DelayAsync(preHold, _ct);

            using (var beforeRa = TaskControl.CaptureToRectArea())
            {
                hasSample = TryCaptureCentralMapSamples(beforeRa.SrcMat, sampleBefore);
                sampleIsFlat = hasSample && IsMapSampleFlat(sampleBefore);
            }

            var stepWeights = GenerateCosineStepWeights(steps);
            var accRatio = 0.0;
            var midChecked = false;
            for (var i = 0; i < steps; i++)
            {
                _ct.ThrowIfCancellationRequested();
                accRatio = i == steps - 1 ? 1.0 : accRatio + stepWeights[i];
                var x = startPt.X + dragDx1080 * accRatio;
                var y = startPt.Y + dragDy1080 * accRatio;
                MoveTo1080P(x, y, realRect);
                if (i == 0)
                {
                    await PreciseDelayHelper.DelayAsync(step0Hold, _ct);
                }

                await PreciseDelayHelper.DelayAsync(stepInterval, _ct);

                if (midChecked || !hasSample || steps <= 3 || i < steps / 2)
                {
                    continue;
                }

                midChecked = true;
                using var snapMid = TaskControl.CaptureToRectArea();
                if (!TryCaptureCentralMapSamples(snapMid.SrcMat, sampleMid) || !AreMapSamplesClose(sampleMid, sampleBefore, 2))
                {
                    continue;
                }

                using var scaleBtn = snapMid.Find(_assets.MapScaleButtonRo);
                using var escBtn = snapMid.Find(_assets.MapCloseButtonWhiteRo);
                if (scaleBtn.IsExist() && escBtn.IsExist())
                {
                    blockedByPopup = true;
                    InputHub.Foreground.Mouse.LeftButtonUp();
                    isMouseDown = false;
                    await PreciseDelayHelper.DelayAsync(_delays.WhitePanelDismissDelayMs, _ct);
                    using var snapBeforeEsc = TaskControl.CaptureToRectArea();
                    using var scaleBeforeEsc = snapBeforeEsc.Find(_assets.MapScaleButtonRo);
                    using var whiteBeforeEsc = snapBeforeEsc.Find(_assets.MapCloseButtonWhiteRo);
                    if (scaleBeforeEsc.IsExist() && whiteBeforeEsc.IsExist())
                    {
                        _logger.LogWarning("[GeminiDrag] 检测到弹层遮挡拖动，按 ESC 关闭后重试");
                        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                        await PreciseDelayHelper.DelayAsync(_delays.PopupDismissAfterEscDelayMs, _ct);
                    }

                    break;
                }

                if (!sampleIsFlat && dragLenPx >= 120.0 && stepInterval > 6)
                {
                    midCheckZeroMove = true;
                    break;
                }
            }

            if (!blockedByPopup && !midCheckZeroMove)
            {
                var dragEndTick = Stopwatch.GetTimestamp();
                var isLongDrag = dragLenPx > LongDragThresholdPx;
                var isHighZoom = IsHighZoomDrag(currentZoom);
                var dragMinSettleMs = _delays.GetDragMinSettleMs(isLongDrag, isHighZoom);
                var dragStableTimeoutMs = _delays.GetDragStableTimeoutMs(isLongDrag, isHighZoom);
                var settledSamples = new Vec3b[MapSamplePointCount];
                var (confirmedMotion, hasSettledSamples) = await WaitDragSettleAsync(
                    hasSample ? sampleBefore : null,
                    expectMotion: rawExpectedWorldDist > 180.0 && !sampleIsFlat,
                    minSettleMs: dragMinSettleMs,
                    stableTimeoutMs: dragStableTimeoutMs,
                    settledSamplesOut: settledSamples);
                if (!confirmedMotion)
                {
                    noMotionAfterDrag = true;
                    midCheckZeroMove = true;
                }
                else
                {
                    var strictOneNnMaxDist = Math.Max(220.0, rawExpectedWorldDist * 0.25);
                    var remainingPx = double.PositiveInfinity;
                    if (finalTargetWorld is { } ft)
                    {
                        var rdx = (ft.X - predictedCenter.X) * _effectiveMapScaleFactor / effectiveZoom;
                        var rdy = (ft.Y - predictedCenter.Y) * _effectiveMapScaleFactor / effectiveZoom;
                        remainingPx = Math.Sqrt(rdx * rdx + rdy * rdy);
                    }

                    var allowDeadReckon = canDeadReckon
                        && isTeyvatMap
                        && finalTargetWorld is { } ft2
                        && Math.Sqrt(Math.Pow(predictedCenter.X - ft2.X, 2.0) + Math.Pow(predictedCenter.Y - ft2.Y, 2.0)) > 450.0;
                    var preferRect = !allowDeadReckon && (preferRectOnEnd || remainingPx < 1150.0);

                    var locateResult = locateCenterWithPrior(
                        mapName,
                        predictedCenter,
                        priorRadius,
                        currentZoom,
                        strictOneNnMaxDist,
                        allowDeadReckon,
                        preferRect);

                    if (!locateResult.UsedDeadReckon && hasSettledSamples && !sampleIsFlat)
                    {
                        var postLocateSamples = sampleMid;
                        var mapMoved = false;
                        try
                        {
                            using var snapAfterLocate = TaskControl.CaptureToRectArea();
                            mapMoved = TryCaptureCentralMapSamples(snapAfterLocate.SrcMat, postLocateSamples)
                                       && DidMapMoveBetweenSamples(settledSamples, postLocateSamples);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogDebug("[GeminiDrag] 定位后画布复检异常: {Msg}", ex.Message);
                        }

                        if (mapMoved)
                        {
                            _logger.LogDebug(
                                "[GeminiDrag] 定位期间画布仍在移动(close={Close}/12)，等待彻底停稳后重定位",
                                CountCloseMapSamples(settledSamples, postLocateSamples, maxChannelDiff: 3));
                            await WaitDragSettleAsync(
                                sampleBefore: null,
                                expectMotion: false,
                                minSettleMs: _delays.DragMinSettleShortMs,
                                stableTimeoutMs: dragStableTimeoutMs,
                                settledSamplesOut: settledSamples,
                                initialPrevSamples: postLocateSamples);
                            locateResult = locateCenterWithPrior(
                                mapName,
                                predictedCenter,
                                priorRadius,
                                currentZoom,
                                strictOneNnMaxDist,
                                false,
                                preferRect);
                        }
                    }

                    locateFailed = !locateResult.Found;
                    usedDeadReckon = locateResult.UsedDeadReckon;
                    recognizedCenter = usedDeadReckon ? predictedCenter : locateResult.Center;
                    verifiedRect = usedDeadReckon ? default : locateResult.VerifiedRect;
                    settledOcclusions = locateResult.Occlusions;

                    var elapsedSinceEnd = Stopwatch.GetElapsedTime(dragEndTick).TotalMilliseconds;
                    var minBrakeHoldMs = _delays.DragMinBrakeHoldMs;
                    if (elapsedSinceEnd < minBrakeHoldMs)
                    {
                        await PreciseDelayHelper.DelayAsync((int)Math.Ceiling(minBrakeHoldMs - elapsedSinceEnd), _ct);
                    }
                }
            }
        }
        finally
        {
            if (isMouseDown)
            {
                InputHub.Foreground.Mouse.LeftButtonUp();
            }
        }

        if (blockedByPopup || midCheckZeroMove)
        {
            sw.Stop();
            if (noMotionAfterDrag)
            {
                _logger.LogWarning("[GeminiDrag] 拖后画面无变化（12点采样未动），跳过识别并拉黑起点({SX:0},{SY:0})重选跑道", startPt.X, startPt.Y);
            }

            probe?.RecordDrag();
            return new DragStepOutcome(false, true, blockedByPopup, currentCenter, dragLenPx * effectiveZoom / _effectiveMapScaleFactor, 0.0, 0.0, 1.0, startPt);
        }

        if (locateFailed)
        {
            throw new MapPositionNotRecognizedException("大地图特征点匹配识别位置失败");
        }

        if (usedDeadReckon)
        {
            var ddx = predictedCenter.X - currentCenter.X;
            var ddy = predictedCenter.Y - currentCenter.Y;
            var dDist = Math.Sqrt(ddx * ddx + ddy * ddy);
            var dRatio = rawExpectedWorldDist > 0.001 ? dDist / rawExpectedWorldDist : 0.0;
            sw.Stop();
            probe?.RecordDrag();
            return new DragStepOutcome(true, false, false, predictedCenter, rawExpectedWorldDist, dDist, dRatio, 1.0, startPt,
                UsedDeadReckon: true, Occlusions: settledOcclusions);
        }

        var actualDx = recognizedCenter.X - currentCenter.X;
        var actualDy = recognizedCenter.Y - currentCenter.Y;
        var actualDist = Math.Sqrt(actualDx * actualDx + actualDy * actualDy);
        var ratio = rawExpectedWorldDist > 0.001 ? actualDist / rawExpectedWorldDist : 0.0;
        var cosine = rawExpectedWorldDist <= 1.0 || actualDist <= 1.0
            ? 1.0
            : (rawExpectedWorldDx * actualDx + rawExpectedWorldDy * actualDy) / (rawExpectedWorldDist * actualDist);

        if ((actualDist < 35.0 && rawExpectedWorldDist > 180.0) || (rawExpectedWorldDist > 600.0 && ratio < 0.05 && actualDist < 120.0))
        {
            sw.Stop();
            _logger.LogWarning("[GeminiDrag] 拖动未生效（实测位移 {Actual:0}, ratio={Ratio:0.000}, 期望 {Exp:0}），拉黑起点({SX:0},{SY:0})重选跑道",
                actualDist, ratio, rawExpectedWorldDist, startPt.X, startPt.Y);
            probe?.RecordDrag();
            return new DragStepOutcome(false, true, false, actualDist >= 35.0 ? recognizedCenter : currentCenter, rawExpectedWorldDist, actualDist, ratio, cosine, startPt,
                Occlusions: settledOcclusions);
        }

        var jumpErr = Math.Sqrt(Math.Pow(recognizedCenter.X - predictedCenter.X, 2.0) + Math.Pow(recognizedCenter.Y - predictedCenter.Y, 2.0));
        var maxJumpErr = isTeyvatMap ? Math.Max(350.0, rawExpectedWorldDist * 0.45) : Math.Max(350.0, rawExpectedWorldDist * 0.85);
        var maxRatio = isTeyvatMap ? 1.25 : 1.65;
        if (jumpErr > maxJumpErr || (rawExpectedWorldDist > 600.0 && (ratio > maxRatio || (actualDist > 120.0 && cosine < 0.65))))
        {
            sw.Stop();
            probe?.RecordDrag();
            throw new MapPositionNotRecognizedException($"拖动后定位坐标异常跳跃(dist={jumpErr:0}, ratio={ratio:0.00}, cos={cosine:0.00})");
        }

        var (profileKey, defSlope, profDeadzone, minClamp, maxClamp) = GetPhysicsProfile(mapName, currentZoom);
        if (!string.IsNullOrEmpty(profileKey) && dragLenPx >= profDeadzone + 120.0 && cosine >= 0.88)
        {
            var measuredSlope = actualDist * _effectiveMapScaleFactor / effectiveZoom / Math.Max(80.0, dragLenPx - profDeadzone);
            if (measuredSlope >= minClamp && measuredSlope <= maxClamp)
            {
                lock (EfficiencyLock)
                {
                    var existed = MapSlopeRatios.TryGetValue(profileKey, out var existing);
                    var alpha = !existed && dragLenPx > 350.0 ? 0.5 : 0.25;
                    var prev = existed ? existing : defSlope;
                    MapSlopeRatios[profileKey] = Math.Clamp(prev * (1.0 - alpha) + measuredSlope * alpha, minClamp, maxClamp);
                }
            }
        }

        sw.Stop();
        probe?.RecordDrag();
        _logger.LogDebug(
            "[GeminiDrag] step={Iter} zoom={Zoom:0.00} start=({Sx:0},{Sy:0}) needPx={Need:0} dragPx={Drag:0}/{MaxR:0} actualW={ActW:0} ratio={Ratio:0.00} cos={Cos:0.00}",
            iteration + 1,
            currentZoom,
            startPt.X,
            startPt.Y,
            rawPxDist,
            dragLenPx,
            runway.MaxAvailableRunwayPx1080,
            actualDist,
            ratio,
            cosine);

        return new DragStepOutcome(true, false, false, recognizedCenter, rawExpectedWorldDist, actualDist, ratio, cosine, startPt,
            UsedDeadReckon: false, VerifiedRect: verifiedRect, Occlusions: settledOcclusions);
    }

    private static double[] GenerateCosineStepWeights(int steps)
    {
        var weights = new double[steps];
        var sum = 0.0;
        for (var i = 0; i < steps; i++)
        {
            weights[i] = Math.Cos(i * Math.PI / (2.0 * steps));
            sum += weights[i];
        }

        for (var i = 0; i < steps; i++)
        {
            weights[i] /= sum;
        }

        return weights;
    }

    public DynamicBigMapOcclusions? CaptureCurrentOcclusions(int captureWidth, int captureHeight)
    {
        if (!GeminiClickSafeZone.IsStandard16By9(captureWidth, captureHeight))
        {
            return null;
        }

        try
        {
            using var frame = TaskControl.CaptureToRectArea();
            using var scaleButton = frame.Find(_assets.MapScaleButtonRo);
            return scaleButton.IsExist() ? BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("[GeminiDrag] 读取动态遮挡帧失败: {Msg}", ex.Message);
            return null;
        }
    }

    public (RECT CaptureRect, RECT? DragBoundsRect) GetCurrentWindowAndDragBounds()
    {
        var realCaptureRect = GetRealCaptureRect();
        var effectiveDragBounds = GetEffectiveDragBounds(realCaptureRect);
        return (realCaptureRect, effectiveDragBounds);
    }

    private static RECT GetRealCaptureRect()
    {
        var captureRect = SystemControl.GetCaptureRect(TaskContext.Instance().GameHandle);
        if (captureRect.Width <= 0 || captureRect.Height <= 0)
        {
            return TaskContext.Instance().SystemInfo.CaptureAreaRect;
        }

        return captureRect;
    }

    private static RECT? GetEffectiveDragBounds(RECT realRect)
    {
        var monitor = User32.MonitorFromWindow(TaskContext.Instance().GameHandle, User32.MonitorFlags.MONITOR_DEFAULTTONEAREST);
        var info = new User32.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<User32.MONITORINFO>()
        };
        if (!User32.GetMonitorInfo(monitor, ref info))
        {
            return null;
        }

        return DragRunwayPlanner.ComputeEffectiveDragBounds(realRect, info.rcMonitor, info.rcWork);
    }

    private static void MoveTo1080P(double x1080, double y1080, RECT realRect)
    {
        var scaleX = Math.Max(1e-6, realRect.Width / 1920.0);
        var scaleY = Math.Max(1e-6, realRect.Height / 1080.0);
        var screenX = realRect.X + x1080 * scaleX;
        var screenY = realRect.Y + y1080 * scaleY;
        var workingArea = PrimaryScreen.WorkingArea;
        var absX = screenX * 65535.0 / Math.Max(1, workingArea.Width);
        var absY = screenY * 65535.0 / Math.Max(1, workingArea.Height);
        InputHub.Foreground.Mouse.MoveMouseTo(absX, absY);
    }

    internal static bool TryCaptureCentralMapSamples(Mat srcMat, Span<Vec3b> dst)
    {
        if (srcMat == null || srcMat.Empty() || srcMat.Cols < 200 || srcMat.Rows < 200 || dst.Length < MapSamplePointCount)
        {
            return false;
        }

        var c0 = (int)(srcMat.Cols * 0.2);
        var c1 = (int)(srcMat.Cols * 0.4);
        var c2 = (int)(srcMat.Cols * 0.6);
        var c3 = (int)(srcMat.Cols * 0.8);
        var r0 = (int)(srcMat.Rows * 0.28);
        var r1 = (int)(srcMat.Rows * 0.5);
        var r2 = (int)(srcMat.Rows * 0.72);

        dst[0] = srcMat.At<Vec3b>(r0, c0);
        dst[1] = srcMat.At<Vec3b>(r0, c1);
        dst[2] = srcMat.At<Vec3b>(r0, c2);
        dst[3] = srcMat.At<Vec3b>(r0, c3);
        dst[4] = srcMat.At<Vec3b>(r1, c0);
        dst[5] = srcMat.At<Vec3b>(r1, c1);
        dst[6] = srcMat.At<Vec3b>(r1, c2);
        dst[7] = srcMat.At<Vec3b>(r1, c3);
        dst[8] = srcMat.At<Vec3b>(r2, c0);
        dst[9] = srcMat.At<Vec3b>(r2, c1);
        dst[10] = srcMat.At<Vec3b>(r2, c2);
        dst[11] = srcMat.At<Vec3b>(r2, c3);
        return true;
    }

    internal static bool IsMapSampleFlat(ReadOnlySpan<Vec3b> samples, int maxRange = 10)
    {
        if (samples.Length < MapSamplePointCount)
        {
            return false;
        }

        byte min0 = byte.MaxValue, min1 = byte.MaxValue, min2 = byte.MaxValue;
        byte max0 = 0, max1 = 0, max2 = 0;
        for (var i = 0; i < MapSamplePointCount; i++)
        {
            var s = samples[i];
            if (s.Item0 < min0) min0 = s.Item0;
            if (s.Item0 > max0) max0 = s.Item0;
            if (s.Item1 < min1) min1 = s.Item1;
            if (s.Item1 > max1) max1 = s.Item1;
            if (s.Item2 < min2) min2 = s.Item2;
            if (s.Item2 > max2) max2 = s.Item2;
        }

        return max0 - min0 <= maxRange && max1 - min1 <= maxRange && max2 - min2 <= maxRange;
    }

    internal static bool AreMapSamplesClose(ReadOnlySpan<Vec3b> a, ReadOnlySpan<Vec3b> b, int maxChannelDiff)
    {
        return CountCloseMapSamples(a, b, maxChannelDiff) == MapSamplePointCount;
    }

    internal static bool DidMapMoveBetweenSamples(
        ReadOnlySpan<Vec3b> before,
        ReadOnlySpan<Vec3b> after,
        int maxChannelDiff = 3,
        int maxCloseSamplesForMotion = 9)
    {
        return before.Length >= MapSamplePointCount
            && after.Length >= MapSamplePointCount
            && CountCloseMapSamples(before, after, maxChannelDiff) <= maxCloseSamplesForMotion;
    }

    internal static int CountCloseMapSamples(ReadOnlySpan<Vec3b> a, ReadOnlySpan<Vec3b> b, int maxChannelDiff)
    {
        if (a.Length < MapSamplePointCount || b.Length < MapSamplePointCount)
        {
            return 0;
        }

        var count = 0;
        for (var i = 0; i < MapSamplePointCount; i++)
        {
            if (Math.Abs(a[i].Item0 - b[i].Item0) <= maxChannelDiff
                && Math.Abs(a[i].Item1 - b[i].Item1) <= maxChannelDiff
                && Math.Abs(a[i].Item2 - b[i].Item2) <= maxChannelDiff)
            {
                count++;
            }
        }

        return count;
    }

    private async Task<(bool ConfirmedMotion, bool HasSettledSamples)> WaitDragSettleAsync(
        Vec3b[]? sampleBefore,
        bool expectMotion,
        int minSettleMs,
        int stableTimeoutMs,
        Vec3b[] settledSamplesOut,
        Vec3b[]? initialPrevSamples = null)
    {
        var lastMotionTick = Stopwatch.GetTimestamp();
        var curSamples = new Vec3b[MapSamplePointCount];
        var prevSamples = new Vec3b[MapSamplePointCount];
        var hasPrev = false;
        if (initialPrevSamples is { Length: >= MapSamplePointCount })
        {
            Array.Copy(initialPrevSamples, prevSamples, MapSamplePointCount);
            hasPrev = true;
        }

        if (expectMotion && sampleBefore != null)
        {
            var motionDetected = false;
            var motionDeadline = Environment.TickCount64 + _delays.DragMotionWaitMs;
            while (Environment.TickCount64 < motionDeadline)
            {
                _ct.ThrowIfCancellationRequested();
                try
                {
                    using var ra = TaskControl.CaptureToRectArea();
                    if (TryCaptureCentralMapSamples(ra.SrcMat, curSamples) && !AreMapSamplesClose(curSamples, sampleBefore, 3))
                    {
                        lastMotionTick = Stopwatch.GetTimestamp();
                        Array.Copy(curSamples, prevSamples, MapSamplePointCount);
                        hasPrev = true;
                        motionDetected = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("[GeminiDrag] 阶段A运动检测异常: {Msg}", ex.Message);
                }

                await PreciseDelayHelper.DelayAsync(15, _ct);
            }

            if (!motionDetected)
            {
                return (false, false);
            }
        }

        if (hasPrev)
        {
            await PreciseDelayHelper.DelayAsync(20, _ct);
        }

        var stableDeadline = Environment.TickCount64 + stableTimeoutMs;
        var hits = 0;
        while (Environment.TickCount64 < stableDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
                if (scaleBtn.IsExist() && TryCaptureCentralMapSamples(ra.SrcMat, curSamples))
                {
                    if (hasPrev && AreMapSamplesClose(curSamples, prevSamples, 2))
                    {
                        if (++hits >= 2 && Stopwatch.GetElapsedTime(lastMotionTick).TotalMilliseconds >= minSettleMs)
                        {
                            Array.Copy(curSamples, settledSamplesOut, MapSamplePointCount);
                            return (true, true);
                        }
                    }
                    else
                    {
                        hits = 0;
                        lastMotionTick = Stopwatch.GetTimestamp();
                    }

                    Array.Copy(curSamples, prevSamples, MapSamplePointCount);
                    hasPrev = true;
                }
                else
                {
                    hits = 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiDrag] 阶段B稳定检测异常: {Msg}", ex.Message);
                hits = 0;
            }

            await PreciseDelayHelper.DelayAsync(20, _ct);
        }

        if (hasPrev)
        {
            Array.Copy(prevSamples, settledSamplesOut, MapSamplePointCount);
        }

        return (true, hasPrev);
    }
}
