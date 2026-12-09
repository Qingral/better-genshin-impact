using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Helpers.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal enum AreaSwitchKind
{
    StandaloneOrRecovery,
    TeyvatSameMap,
    CrossToIndependentMap,
    IndependentToTeyvat
}

internal readonly record struct AreaSwitchResult(
    double ZoomAfter,
    long ClickDownTick,
    AreaSwitchKind Kind,
    bool UsedSpringboard = false);

internal sealed class AreaSwitchExecutor
{
    public const double IndependentToTeyvatResetZoom = 2.46;
    private const int MoonCanonHudPollIntervalMs = 50;
    private const int MoonCanonHudTimeoutMs = 10_000;
    private const double SelectedAreaMinBrightness = 145.0;
    private static readonly string MoonCanonAreaName = MapTypes.MoonCanon.GetDescription();

    private readonly GeminiDelayProfile _delays;
    private readonly GeminiTeleportAssets _assets;
    private readonly SwitchAreaRegionAssets _switchAssets;
    private readonly CultureInfo _cultureInfo;
    private readonly IStringLocalizer _stringLocalizer;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly Rect _captureRect;

    public AreaSwitchExecutor(
        GeminiDelayProfile delays,
        GeminiTeleportAssets assets,
        SwitchAreaRegionAssets switchAssets,
        CultureInfo cultureInfo,
        IStringLocalizer stringLocalizer,
        ILogger logger,
        CancellationToken ct)
    {
        _delays = delays;
        _assets = assets;
        _switchAssets = switchAssets;
        _cultureInfo = cultureInfo;
        _stringLocalizer = stringLocalizer;
        _logger = logger;
        _ct = ct;
        _captureRect = TaskContext.Instance().SystemInfo.ScaleMax1080PCaptureRect;
    }

    public async Task<AreaSwitchResult> SwitchAreaAsync(
        string areaName,
        Func<double> measureZoom,
        Func<int, Task> waitMapStableAsync,
        TeleportProbeSession? probe = null,
        double? knownZoomBefore = null,
        AreaSwitchKind switchKind = AreaSwitchKind.StandaloneOrRecovery,
        bool resetIfAlreadySelected = false)
    {
        var ratio = TaskContext.Instance().SystemInfo.ZoomOutMax1080PRatio;
        var openBtnX = _captureRect.Width - 80.0 * ratio;
        var openBtnY = _captureRect.Height - 62.0 * ratio;

        await FastInputHelper.FastClickCaptureAsync(
            _captureRect.Width, _captureRect.Height, openBtnX, openBtnY, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);
        await PreciseDelayHelper.DelayAsync(_delays.AreaDrawerOpenInitialDelayMs, _ct);

        var isMoonCanon = string.Equals(areaName, MoonCanonAreaName, StringComparison.Ordinal);
        var detectSelection = resetIfAlreadySelected && isMoonCanon;
        var target = await FindAreaInOpenDrawerAsync(areaName, detectSelection);

        if (detectSelection && target.IsSelected)
        {
            const string springboardArea = "蒙德";
            _logger.LogInformation("[GeminiSwitch] 霜月已选中，经蒙德重置地图中心");
            var springboard = await FindAreaInOpenDrawerAsync(springboardArea);
            var springboardClickDownTick = await ClickAreaAndWaitForDrawerCloseAsync(springboardArea, springboard);
            var springboardResult = new AreaSwitchResult(0.0, springboardClickDownTick, AreaSwitchKind.IndependentToTeyvat);
            await EnsureDirectClickOrLocateReadyAsync(springboardResult);
            probe?.RecordSwitchArea();

            var finalResult = await SwitchAreaAsync(
                areaName,
                measureZoom,
                waitMapStableAsync,
                probe,
                knownZoomBefore: IndependentToTeyvatResetZoom,
                switchKind: AreaSwitchKind.CrossToIndependentMap,
                resetIfAlreadySelected: false);
            return finalResult with { UsedSpringboard = true };
        }

        var clickDownTick = await ClickAreaAndWaitForDrawerCloseAsync(areaName, target);

        switch (switchKind)
        {
            case AreaSwitchKind.TeyvatSameMap:
                await PreciseDelayHelper.DelayAsync(_delays.TeyvatPostDrawerCloseSettleMs, _ct);
                break;
            case AreaSwitchKind.StandaloneOrRecovery:
                await waitMapStableAsync(_delays.AreaStandaloneStableTimeoutMs);
                break;
        }

        var result = new AreaSwitchResult(0.0, clickDownTick, switchKind);
        var requiredPostClickMs = switchKind switch
        {
            AreaSwitchKind.StandaloneOrRecovery => _delays.TeyvatDragReadyAfterClickMs,
            AreaSwitchKind.TeyvatSameMap => _delays.TeyvatDirectClickOrZoomReadyAfterClickMs,
            _ => _delays.CrossMapDragOrZoomReadyAfterClickMs
        };
        if (isMoonCanon)
        {
            requiredPostClickMs = Math.Max(requiredPostClickMs, _delays.CrossMapDirectClickOrLocateReadyAfterClickMs);
        }

        await EnsurePostSwitchReadyAsync(result, requiredPostClickMs);

        var waitedMoonCanonLongAnim = isMoonCanon && await WaitForMoonCanonReadyIfNeededAsync();
        if (waitedMoonCanonLongAnim)
        {
            await waitMapStableAsync(Math.Max(_delays.AreaStandaloneStableTimeoutMs, 600));
            result = result with { ClickDownTick = Stopwatch.GetTimestamp() };
        }

        var fallbackZoom = knownZoomBefore ?? IndependentToTeyvatResetZoom;
        var zoomAfter = (switchKind, waitedMoonCanonLongAnim) switch
        {
            (AreaSwitchKind.IndependentToTeyvat, _) => IndependentToTeyvatResetZoom,
            (_, true) => TryMeasureZoom(measureZoom, fallbackZoom),
            (AreaSwitchKind.StandaloneOrRecovery, _) => TryMeasureZoom(measureZoom, fallbackZoom),
            _ => knownZoomBefore is > 0.0 ? knownZoomBefore.Value : TryMeasureZoom(measureZoom, IndependentToTeyvatResetZoom)
        };
        if (switchKind == AreaSwitchKind.IndependentToTeyvat
            && knownZoomBefore is double prev
            && Math.Abs(prev - zoomAfter) > 0.15)
        {
            _logger.LogDebug(
                "[GeminiSwitch] 切回提瓦特时缩放从旧图读数 {Prev:0.00} 重置为 {Reset:0.00}",
                prev, zoomAfter);
        }

        probe?.RecordSwitchArea();
        return result with { ZoomAfter = zoomAfter };
    }

    private async Task<(Rect Rect, int CapWidth, int CapHeight, bool IsSelected, bool UsedOcr)> FindAreaInOpenDrawerAsync(
        string areaName,
        bool detectSelection = false)
    {
        long? whiteCloseSeenTick = null;
        var pollDeadline = Environment.TickCount64 + _delays.AreaDrawerPollTimeoutMs;

        while (Environment.TickCount64 < pollDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            using var ra = TaskControl.CaptureToRectArea();
            if (detectSelection)
            {
                if (MatchInAllCellsWithSelection(ra, areaName) is { } hit)
                {
                    return (hit.Rect, ra.Width, ra.Height, hit.IsSelected, false);
                }
            }
            else if (_switchAssets.MatchInAllCells(ra, areaName) is { } rect)
            {
                return (rect, ra.Width, ra.Height, false, false);
            }

            using var closeBtn = ra.Find(_assets.MapCloseButtonWhiteRo);
            if (closeBtn.IsExist())
            {
                whiteCloseSeenTick ??= Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(whiteCloseSeenTick.Value).TotalMilliseconds >= _delays.AreaDrawerOcrFallbackDelayMs
                    && TryFindAreaByOcr(ra, areaName, detectSelection) is { } hit)
                {
                    return (hit.Rect, ra.Width, ra.Height, hit.IsSelected, true);
                }
            }

            await PreciseDelayHelper.DelayAsync(15, _ct);
        }

        using var raOcr = TaskControl.CaptureToRectArea();
        if (TryFindAreaByOcr(raOcr, areaName, detectSelection) is { } fallbackHit)
        {
            return (fallbackHit.Rect, raOcr.Width, raOcr.Height, fallbackHit.IsSelected, true);
        }

        _logger.LogWarning("切换区域失败：{Country}", areaName);
        throw new Exception($"切换区域[{areaName}]失败");
    }

    private (Rect Rect, bool IsSelected)? MatchInAllCellsWithSelection(ImageRegion ra, string areaName)
    {
        var unselected = TryMatchTemplate(ra, _switchAssets.Get(areaName));
        var selected = TryMatchTemplate(ra, _switchAssets.GetB(areaName));
        if (selected is { } selectedHit && (unselected is null || selectedHit.Score > unselected.Value.Score))
        {
            return (selectedHit.Rect, true);
        }

        return unselected is { } unselectedHit ? (unselectedHit.Rect, false) : null;
    }

    private static (Rect Rect, double Score)? TryMatchTemplate(ImageRegion ra, RecognitionObject? templateRo)
    {
        if (templateRo == null)
        {
            return null;
        }

        using var hit = ra.Find(templateRo);
        var score = hit.MatchScore ?? 0.0;
        return hit.IsExist() && score >= templateRo.Threshold
            ? (new Rect(hit.X, hit.Y, hit.Width, hit.Height), score)
            : null;
    }

    private async Task<long> ClickAreaAndWaitForDrawerCloseAsync(
        string areaName,
        (Rect Rect, int CapWidth, int CapHeight, bool IsSelected, bool UsedOcr) target)
    {
        _logger.LogInformation(target.UsedOcr ? "切换区域（OCR）：{Country}" : "切换区域（模板匹配）：{Country}", areaName);
        var rect = target.Rect;
        var clickDownTick = await FastInputHelper.FastClickCaptureAsync(
            target.CapWidth,
            target.CapHeight,
            rect.X + rect.Width / 2.0,
            rect.Y + rect.Height / 2.0,
            _delays.ClickPreDownMs,
            _delays.ClickHoldMs,
            _ct);
        _logger.LogInformation("切换到区域：{Country}", areaName);

        await PreciseDelayHelper.DelayAsync(_delays.AreaDrawerCloseInitialDelayMs, _ct);
        await WaitMenuCloseButtonDisappearAsync(_delays.AreaDrawerCloseTimeoutMs);
        return clickDownTick;
    }

    public Task EnsureDirectClickOrLocateReadyAsync(AreaSwitchResult? lastSwitch)
    {
        if (lastSwitch is { } sw)
        {
            return EnsurePostSwitchReadyAsync(sw, _delays.GetDirectClickOrLocateReadyAfterClickMs(sw.Kind));
        }

        return Task.CompletedTask;
    }

    public Task EnsureDragReadyAsync(AreaSwitchResult? lastSwitch)
    {
        if (lastSwitch is { } sw)
        {
            return EnsurePostSwitchReadyAsync(sw, _delays.GetDragReadyAfterClickMs(sw.Kind));
        }

        return Task.CompletedTask;
    }

    public async Task EnsurePostSwitchReadyAsync(AreaSwitchResult? lastSwitch, int targetPostClickMs)
    {
        if (lastSwitch is not { ClickDownTick: > 0 } sw)
        {
            return;
        }

        var elapsedMs = Stopwatch.GetElapsedTime(sw.ClickDownTick).TotalMilliseconds;
        if (elapsedMs < targetPostClickMs)
        {
            await PreciseDelayHelper.DelayAsync((int)Math.Ceiling(targetPostClickMs - elapsedMs), _ct);
        }
    }

    private double TryMeasureZoom(Func<double> measureZoom, double fallback)
    {
        try
        {
            var zoom = measureZoom();
            return zoom >= 1.0 && zoom <= 6.0 ? zoom : fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[GeminiSwitch] 切区后读取缩放失败，使用 {Zoom:0.00}", fallback);
            return fallback;
        }
    }

    private bool IsBigMapHudReady(ImageRegion ra)
    {
        using var scaleButton = ra.Find(_assets.MapScaleButtonRo);
        if (!scaleButton.IsExist())
        {
            return false;
        }

        using var closeButton = ra.Find(_assets.MapCloseButtonWhiteRo);
        return !closeButton.IsExist();
    }

    private bool IsMoonCanonAreaReady(ImageRegion ra)
    {
        if (!BigMapBottomRightAreaReader.IsSimplifiedChinese(_cultureInfo))
        {
            return true;
        }

        var area = BigMapBottomRightAreaReader.TryRead(ra, _cultureInfo, _logger);
        return area.Kind == BottomRightAreaKind.MatchedKnownArea
            && string.Equals(area.MapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// 切到霜月后连续做 3 次就绪检查（HUD + 右下角归属霜月，间隔 70ms），防止短暂闪现霜月名后立即被加载动画覆盖；
    /// 任意一次未命中即进入长加载动画等待：一旦观测到 HUD 隐藏，后续退出等待仅用轻量缩放条 HUD 轮询（不再 OCR）。
    /// </summary>
    private async Task<bool> WaitForMoonCanonReadyIfNeededAsync()
    {
        const int entryConfirmPolls = 3;
        const int entryPollIntervalMs = 70;

        for (var i = 0; i < entryConfirmPolls; i++)
        {
            _ct.ThrowIfCancellationRequested();
            if (i > 0)
            {
                await PreciseDelayHelper.DelayAsync(entryPollIntervalMs, _ct);
            }

            var hudReady = false;
            var areaReady = false;
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                hudReady = IsBigMapHudReady(ra);
                areaReady = hudReady && IsMoonCanonAreaReady(ra);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "[GeminiSwitch] 检测霜月地图 HUD 失败");
            }

            if (!hudReady || !areaReady)
            {
                _logger.LogInformation(
                    "[GeminiSwitch] 检测到霜月未稳定就绪（第 {Poll}/{Total} 次, hud={Hud}），等待首次切换长加载动画结束",
                    i + 1, entryConfirmPolls, hudReady);
                await WaitForMoonCanonAnimationEndAsync(sawHudHidden: !hudReady);
                return true;
            }
        }

        return false;
    }

    private async Task WaitForMoonCanonAnimationEndAsync(bool sawHudHidden)
    {
        const int hudReappearConsecutive = 2;
        const int delayedAreaConsecutive = 3;

        var deadline = Environment.TickCount64 + MoonCanonHudTimeoutMs;
        var consecutiveReady = 0;
        while (Environment.TickCount64 < deadline)
        {
            await PreciseDelayHelper.DelayAsync(MoonCanonHudPollIntervalMs, _ct);
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                if (!IsBigMapHudReady(ra))
                {
                    sawHudHidden = true;
                    consecutiveReady = 0;
                    continue;
                }

                // 动画确实已隐藏过 HUD 后，仅靠轻量缩放条 HUD 连续复现即可判定动画结束，无需再跑 OCR。
                if (sawHudHidden)
                {
                    if (++consecutiveReady >= hudReappearConsecutive)
                    {
                        return;
                    }

                    continue;
                }

                // 尚未观测到 HUD 隐藏（如旧区“苍晶区”仍在淡出，或非首次切换右下角文字延迟刷新）：
                // 不能仅凭旧 HUD 提前退出，需等到 HUD 真正隐藏或连续 3 次确认已切至霜月。
                if (IsMoonCanonAreaReady(ra))
                {
                    if (++consecutiveReady >= delayedAreaConsecutive)
                    {
                        return;
                    }
                }
                else
                {
                    consecutiveReady = 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "[GeminiSwitch] 检测霜月地图 HUD 失败");
                consecutiveReady = 0;
            }
        }

        throw new TimeoutException("等待霜月地图 HUD 恢复超时");
    }

    private (Rect Rect, bool IsSelected)? TryFindAreaByOcr(ImageRegion ra, string areaName, bool detectSelection)
    {
        var ro = new RecognitionObject
        {
            RecognitionType = RecognitionTypes.Ocr,
            RegionOfInterest = new Rect(ra.Width * 2 / 3, 0, ra.Width / 3, ra.Height),
            ReplaceDictionary = new Dictionary<string, string[]> { ["渊下宫"] = ["渊下宮"] }
        };
        var results = ra.FindMulti(ro);
        try
        {
            var localized = _stringLocalizer.WithCultureGet(_cultureInfo, areaName);
            var match = results.OrderByDescending(r => r.Y).FirstOrDefault(r => r.Text.Contains(localized));
            if (match == null)
            {
                return null;
            }

            var rect = new Rect(match.X, match.Y, match.Width, match.Height);
            return (rect, detectSelection && IsSelectedAreaPatch(ra, rect));
        }
        finally
        {
            results.ForEach(static r => r.Dispose());
        }
    }

    private static bool IsSelectedAreaPatch(ImageRegion ra, Rect rect)
    {
        var clamped = rect.Intersect(new Rect(0, 0, ra.SrcMat.Cols, ra.SrcMat.Rows));
        if (clamped.Width <= 0 || clamped.Height <= 0)
        {
            return false;
        }

        using var patch = new Mat(ra.SrcMat, clamped);
        var mean = Cv2.Mean(patch);
        var brightness = 0.114 * mean.Val0 + 0.587 * mean.Val1 + 0.299 * mean.Val2;
        return brightness >= SelectedAreaMinBrightness;
    }

    private async Task WaitMenuCloseButtonDisappearAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                using var closeBtn = ra.Find(_assets.MapCloseButtonWhiteRo);
                if (!closeBtn.IsExist())
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiSwitch] 检测地区菜单关闭按钮异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(15, _ct);
        }
    }
}
