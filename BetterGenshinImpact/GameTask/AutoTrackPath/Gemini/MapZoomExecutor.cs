using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal sealed class MapZoomExecutor
{
    internal const int MaxWheelNotchesSingleShot = 10;

    private static readonly object CalibLock = new();
    private static double _wheelZoomPerNotch = 0.085;
    private static double _sliderBiasZoom = 0.0;

    private readonly TpConfig _tpConfig;
    private readonly TpTaskGeminiConfig _settings;
    private readonly GeminiDelayProfile _delays;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;

    public static double CurrentWheelZoomPerNotch
    {
        get
        {
            lock (CalibLock)
            {
                return _wheelZoomPerNotch;
            }
        }
    }

    private static double CurrentSliderBiasZoom
    {
        get
        {
            lock (CalibLock)
            {
                return _sliderBiasZoom;
            }
        }
    }

    public MapZoomExecutor(
        TpConfig tpConfig,
        TpTaskGeminiConfig settings,
        GeminiDelayProfile delays,
        ILogger logger,
        CancellationToken ct)
    {
        _tpConfig = tpConfig;
        _settings = settings;
        _delays = delays;
        _logger = logger;
        _ct = ct;
    }

    public async Task<double> AdjustZoomAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        TeleportProbeSession? probe = null)
    {
        targetZoom = Math.Clamp(targetZoom, 1.0, 6.0);
        if (!double.IsFinite(currentZoom) || currentZoom < 1.0 || currentZoom > 6.0)
        {
            currentZoom = measureZoom();
        }

        if (Math.Abs(currentZoom - targetZoom) <= _tpConfig.PrecisionThreshold)
        {
            return currentZoom;
        }

        var delta = Math.Abs(targetZoom - currentZoom);
        var estimatedNotches = (int)Math.Round(delta / Math.Max(0.02, CurrentWheelZoomPerNotch));
        if (_settings.EnableWheelZoom && delta <= _settings.WheelZoomMaxDelta && estimatedNotches <= MaxWheelNotchesSingleShot)
        {
            var zoom = await AdjustByWheelAsync(currentZoom, targetZoom, measureZoom, probe);
            var err = Math.Abs(zoom - targetZoom);
            if (err <= Math.Max(_tpConfig.PrecisionThreshold, 0.12))
            {
                return zoom;
            }

            if (err <= _settings.WheelZoomMaxDelta && Math.Abs(zoom - currentZoom) >= 0.03)
            {
                zoom = await AdjustByWheelAsync(zoom, targetZoom, measureZoom, probe);
                if (Math.Abs(zoom - targetZoom) <= Math.Max(_tpConfig.PrecisionThreshold, 0.12))
                {
                    return zoom;
                }
            }

            _logger.LogDebug("[GeminiZoom] 滚轮未完全到位({Cur:0.00}→{Target:0.00})，回退滑块补齐", zoom, targetZoom);
            return await AdjustBySliderAsync(zoom, targetZoom, measureZoom, probe);
        }

        return await AdjustBySliderAsync(currentZoom, targetZoom, measureZoom, probe);
    }

    private async Task<double> AdjustByWheelAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        TeleportProbeSession? probe)
    {
        var sw = Stopwatch.StartNew();
        MoveTo1080P(960.0, 540.0);
        await PreciseDelayHelper.DelayAsync(_delays.WheelPreScrollDelayMs, _ct);

        var sign = targetZoom > currentZoom ? -1 : 1;
        var notches = Math.Clamp(
            (int)Math.Round(Math.Abs(targetZoom - currentZoom) / Math.Max(0.02, CurrentWheelZoomPerNotch)),
            1,
            MaxWheelNotchesSingleShot);
        var intervalMs = _delays.WheelNotchIntervalMs;

        for (var i = 0; i < notches; i++)
        {
            _ct.ThrowIfCancellationRequested();
            InputHub.Foreground.Mouse.VerticalScroll(sign);
            if (i + 1 < notches)
            {
                await PreciseDelayHelper.DelayAsync(intervalMs, _ct);
            }
        }

        await PreciseDelayHelper.DelayAsync(_delays.WheelSettleMs, _ct);
        var actualZoom = measureZoom();
        var moved = actualZoom - currentZoom;
        if (moved * (targetZoom - currentZoom) > 0.0 && Math.Abs(moved) >= 0.03)
        {
            var measuredPerNotch = Math.Clamp(Math.Abs(moved) / notches, 0.02, 0.25);
            lock (CalibLock)
            {
                var alpha = Math.Abs(measuredPerNotch - _wheelZoomPerNotch) / Math.Max(0.02, _wheelZoomPerNotch) > 0.25 ? 0.7 : 0.3;
                _wheelZoomPerNotch = Math.Clamp(_wheelZoomPerNotch * (1.0 - alpha) + measuredPerNotch * alpha, 0.02, 0.25);
            }
        }

        sw.Stop();
        probe?.RecordZoom("wheel");
        return actualZoom;
    }

    public async Task<double> AdjustBySliderAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        TeleportProbeSession? probe = null)
    {
        var sw = Stopwatch.StartNew();
        currentZoom = Math.Clamp(currentZoom, 1.0, 6.0);
        targetZoom = Math.Clamp(targetZoom, 1.0, 6.0);

        var bias = targetZoom > 1.05 && targetZoom < 5.95 ? CurrentSliderBiasZoom : 0.0;
        var aimedZoom = Math.Clamp(targetZoom - bias, 1.0, 6.0);
        var startY = _tpConfig.ZoomStartY + (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY) * (currentZoom - 1.0) / 5.0;
        var targetY = _tpConfig.ZoomStartY + (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY) * (aimedZoom - 1.0) / 5.0;
        const double sliderX = 57.0;
        var zoomDelta = Math.Abs(currentZoom - targetZoom);

        var sampleBefore = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var hasSampleBefore = TryCaptureSliderCanvasSamples(sampleBefore);
        var sampleIsFlat = hasSampleBefore && MapDragExecutor.IsMapSampleFlat(sampleBefore);

        var opDelay = _delays.OperationStepDelayMs;
        MoveTo1080P(sliderX, startY);
        await PreciseDelayHelper.DelayAsync(opDelay, _ct);
        try
        {
            InputHub.Foreground.Mouse.LeftButtonDown();
            await PreciseDelayHelper.DelayAsync(opDelay, _ct);
            MoveTo1080P(sliderX, targetY);
            await PreciseDelayHelper.DelayAsync(opDelay, _ct);
        }
        finally
        {
            InputHub.Foreground.Mouse.LeftButtonUp();
        }

        await PreciseDelayHelper.DelayAsync(opDelay, _ct);
        MoveTo1080P(960.0, 540.0);
        await PreciseDelayHelper.DelayAsync(_delays.SliderPostMoveSettleMs, _ct);
        await WaitSliderCanvasSettleAsync(hasSampleBefore ? sampleBefore : null, sampleIsFlat, zoomDelta);

        var actualZoom = measureZoom();
        if (targetZoom > 1.15 && targetZoom < 5.85 && Math.Abs(actualZoom - targetZoom) <= 0.35)
        {
            var err = Math.Clamp(actualZoom - aimedZoom, -0.18, 0.18);
            lock (CalibLock)
            {
                _sliderBiasZoom = Math.Clamp(_sliderBiasZoom * 0.4 + err * 0.6, -0.18, 0.18);
            }
        }

        sw.Stop();
        probe?.RecordZoom("slider");
        return actualZoom;
    }

    private async Task WaitSliderCanvasSettleAsync(Vec3b[]? sampleBefore, bool sampleIsFlat, double zoomDelta)
    {
        if (zoomDelta < 0.15)
        {
            return;
        }

        var curSamples = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var prevSamples = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var hasPrev = false;

        if (sampleBefore != null && !sampleIsFlat && zoomDelta >= 0.25)
        {
            var motionStartTick = Stopwatch.GetTimestamp();
            var motionWaitMs = _delays.SliderZoomMotionWaitMs;
            while (Stopwatch.GetElapsedTime(motionStartTick).TotalMilliseconds < motionWaitMs)
            {
                if (TryCaptureSliderCanvasSamples(curSamples)
                    && MapDragExecutor.CountCloseMapSamples(curSamples, sampleBefore, 3) <= 9)
                {
                    (prevSamples, curSamples) = (curSamples, prevSamples);
                    hasPrev = true;
                    break;
                }

                await PreciseDelayHelper.DelayAsync(15, _ct);
            }

            if (!hasPrev)
            {
                return;
            }
        }

        var isLargeZoom = zoomDelta >= 1.2;
        var minSettleMs = _delays.GetSliderZoomMinSettleMs(isLargeZoom);
        var stableTimeoutMs = _delays.GetSliderZoomStableTimeoutMs(isLargeZoom);
        var hits = 0;
        var settleStartTick = Stopwatch.GetTimestamp();

        if (hasPrev)
        {
            await PreciseDelayHelper.DelayAsync(20, _ct);
        }

        while (Stopwatch.GetElapsedTime(settleStartTick).TotalMilliseconds < stableTimeoutMs)
        {
            if (TryCaptureSliderCanvasSamples(curSamples))
            {
                hits = hasPrev && MapDragExecutor.CountCloseMapSamples(curSamples, prevSamples, 3) >= 10
                    ? hits + 1
                    : 0;
                if (hits >= 2 && Stopwatch.GetElapsedTime(settleStartTick).TotalMilliseconds >= minSettleMs)
                {
                    break;
                }

                (prevSamples, curSamples) = (curSamples, prevSamples);
                hasPrev = true;
            }
            else
            {
                hits = 0;
                hasPrev = false;
            }

            await PreciseDelayHelper.DelayAsync(20, _ct);
        }
    }

    private bool TryCaptureSliderCanvasSamples(Span<Vec3b> samples)
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            using var region = TaskControl.CaptureToRectArea();
            return MapDragExecutor.TryCaptureCentralMapSamples(region.SrcMat, samples);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[GeminiZoom] 滑块缩放画布采样失败");
            return false;
        }
    }

    public void MoveTo1080P(double x1080, double y1080)
    {
        FastInputHelper.MoveTo1080P(x1080, y1080);
    }
}
