using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Model;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal sealed class TeleportConfirmExecutor
{
    private static readonly IReadOnlyList<string> ReviveKeywords = ["复苏", "復甦", "revival", "réanimation", "Rianima"];

    private enum FastConfirmStatus
    {
        Entered,
        OptionListDetected,
        NonTeleportPanelDetected,
        Timeout
    }

    private enum PointConfirmStatus
    {
        Missed,
        Confirmed,
        OptionListClosed
    }

    private sealed class OptionCandidate
    {
        public required string IconType { get; init; }
        public required string Text { get; init; }
        public required Rect IconRect { get; init; }
        public required Rect ClickRect { get; init; }
    }

    private readonly AllConfig _config;
    private readonly GeminiDelayProfile _delays;
    private readonly GeminiTeleportAssets _assets;
    private readonly BlessingOfTheWelkinMoonTask _welkinTask;
    private readonly ILogger _logger;
    private readonly CancellationToken _ct;
    private readonly Rect _captureRect;

    public TeleportConfirmExecutor(
        AllConfig config,
        GeminiDelayProfile delays,
        GeminiTeleportAssets assets,
        BlessingOfTheWelkinMoonTask welkinTask,
        ILogger logger,
        CancellationToken ct)
    {
        _config = config;
        _delays = delays;
        _assets = assets;
        _welkinTask = welkinTask;
        _logger = logger;
        _ct = ct;
        _captureRect = TaskContext.Instance().SystemInfo.ScaleMax1080PCaptureRect;
    }

    internal static double ComputeCenterLuminance(Mat bgr, double scale)
    {
        if (bgr == null || bgr.Empty())
        {
            return 0.0;
        }

        var x = Math.Clamp((int)(480.0 * scale), 0, Math.Max(0, bgr.Width - 1));
        var y = Math.Clamp((int)(80.0 * scale), 0, Math.Max(0, bgr.Height - 1));
        var w = Math.Min((int)(960.0 * scale), bgr.Width - x);
        var h = Math.Min((int)(540.0 * scale), bgr.Height - y);
        if (w <= 0 || h <= 0)
        {
            return 0.0;
        }

        using var roi = new Mat(bgr, new Rect(x, y, w, h));
        var mean = Cv2.Mean(roi);
        return roi.Channels() == 1 ? mean.Val0 : 0.114 * mean.Val0 + 0.587 * mean.Val1 + 0.299 * mean.Val2;
    }

    internal static bool IsInRevivePrompt(ImageRegion region)
    {
        using var confirm = region.Find(RecognitionAssets.Get("AutoFight", "Confirm", region));
        if (confirm.IsEmpty())
        {
            return false;
        }

        var ocrRegions = region.FindMulti(new RecognitionObject
        {
            RecognitionType = RecognitionTypes.Ocr,
            RegionOfInterest = new Rect(0, 0, region.Width, region.Height / 2)
        });
        try
        {
            return ocrRegions.Any(r => ReviveKeywords.Any(k => r.Text.Contains(k, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            ocrRegions.ForEach(static r => r.Dispose());
        }
    }

    internal static string GetCanonicalIconTypeFromFileName(string iconFileName)
    {
        return iconFileName switch
        {
            "TeleportWaypoint.png" or "MarkTransPointMoonTower.png" => "TeleportWaypoint",
            "StatueOfTheSeven.png" => "Goddess",
            "Domain.png" or "Domain2.png" => "Domain",
            "ObsidianTotemPole.png" => "NatlanObsidianTotemPole",
            "NodKraiMeetingPoint.png" => "NodKraiMeetingPoint",
            "SnezhnayaMeetingPoint.png" => "SnezhnayaMeetingPoint",
            "Train.png" => "Train",
            "TheCatsTail.png" => "TheCatsTail",
            "StygianOnslaught.png" => "StygianOnslaught",
            _ => iconFileName.Replace(".png", string.Empty, StringComparison.Ordinal)
        };
    }

    internal static string GetCanonicalTargetType(string? targetType)
    {
        return targetType switch
        {
            "OneTimeDomain" or "BlessDomain" or "ForgeryDomain" or "MasteryDomain" or "TrounceDomain" => "Domain",
            _ => targetType ?? string.Empty
        };
    }

    internal static bool HasKnownChooseIconType(string? targetType)
    {
        return GetCanonicalTargetType(targetType) is
            "StygianOnslaught" or "TeleportWaypoint" or "Goddess" or "Domain"
            or "NatlanObsidianTotemPole" or "NodKraiMeetingPoint" or "SnezhnayaMeetingPoint"
            or "Train" or "TheCatsTail";
    }

    internal static bool ArePointsIndistinguishableInOptionList(GiTpPosition a, GiTpPosition b)
    {
        if (!string.Equals(GetCanonicalTargetType(a.Type), GetCanonicalTargetType(b.Type), StringComparison.Ordinal))
        {
            return false;
        }

        var normA = NormalizeOptionText(a.Name);
        var normB = NormalizeOptionText(b.Name);
        if (!string.IsNullOrEmpty(normA) && !string.IsNullOrEmpty(normB) && !string.Equals(normA, normB, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string NormalizeOptionText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return new string(text.Where(static ch =>
            !char.IsWhiteSpace(ch)
            && ch is not ('(' or ')' or '-' or '>' or '[' or ']' or '·' or '•' or '「' or '」' or '『' or '』' or '（' or '）' or '－' or '＞')).ToArray());
    }

    private static bool IsStrongNameMatch(string normalizedCandidate, string normalizedTarget)
    {
        if (string.IsNullOrEmpty(normalizedCandidate) || string.IsNullOrEmpty(normalizedTarget))
        {
            return false;
        }

        var minLen = Math.Min(normalizedCandidate.Length, normalizedTarget.Length);
        if (minLen >= 2 && (string.Equals(normalizedCandidate, normalizedTarget, StringComparison.Ordinal)
                            || normalizedCandidate.Contains(normalizedTarget, StringComparison.Ordinal)
                            || normalizedTarget.Contains(normalizedCandidate, StringComparison.Ordinal)))
        {
            return true;
        }

        var overlap = normalizedCandidate.Count(ch => normalizedTarget.Contains(ch));
        return overlap >= 3 && overlap * 10 >= minLen * 6;
    }

    public void PressConfirmKey()
    {
        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_F);
    }

    public async Task ClickPointAndConfirmAsync(
        double clickX,
        double clickY,
        bool requireLoadingScreen,
        Func<double, double, bool> isFallbackClickSafe,
        TeleportProbeSession? probe = null,
        GiTpPosition? targetTp = null,
        bool prioritizeRecomputeOnMiss = false,
        Func<Task<(double ClickX, double ClickY)?>>? recenterAndRecomputeClickAsync = null)
    {
        var optionListReopened = false;

        async Task<bool> ClickAndTryConfirmAsync(double x, double y)
        {
            while (true)
            {
                await FastInputHelper.FastClickCaptureAsync(
                    _captureRect.Width, _captureRect.Height, x, y, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);

                var status = await TryConfirmAfterClickAsync(targetTp);
                if (status != PointConfirmStatus.OptionListClosed || optionListReopened)
                {
                    return status == PointConfirmStatus.Confirmed;
                }

                optionListReopened = true;
                _logger.LogDebug("[GeminiConfirm] 选项列表点击后关闭，原位重开 ({X:0},{Y:0})", x, y);
            }
        }

        if (!await ClickAndTryConfirmAsync(clickX, clickY))
        {
            var x1080 = clickX * 1920.0 / Math.Max(1, _captureRect.Width);
            var y1080 = clickY * 1080.0 / Math.Max(1, _captureRect.Height);
            var isNearEdge = x1080 < 420.0 || x1080 > 1500.0 || y1080 < 180.0 || y1080 > 900.0;
            var shiftedY = Math.Max(1.0, clickY - 10.0 * TaskContext.Instance().SystemInfo.ZoomOutMax1080PRatio);
            var useOffsetFallback = !isNearEdge && !prioritizeRecomputeOnMiss && isFallbackClickSafe(clickX, shiftedY);
            var confirmed = false;

            if (useOffsetFallback)
            {
                _logger.LogDebug("[GeminiConfirm] 精确中心点击未命中传送面板，改点微偏上方(-10px)({X:0},{Y:0})", clickX, shiftedY);
                confirmed = await ClickAndTryConfirmAsync(clickX, shiftedY);
            }

            if (!confirmed && recenterAndRecomputeClickAsync is not null)
            {
                _logger.LogDebug("[GeminiConfirm] 点击未命中({Reason})，尝试精定位补点",
                    prioritizeRecomputeOnMiss ? "几何直点" : isNearEdge ? "近屏幕边缘" : useOffsetFallback ? "已试-10px" : "偏移点受遮挡");
                await DismissWhitePanelIfOpenAsync();
                if (await recenterAndRecomputeClickAsync() is not (var rx, var ry))
                {
                    throw new TpPointNotActivate("原位回中重精定位未能将传送点拉入安全区");
                }

                confirmed = await ClickAndTryConfirmAsync(rx, ry);
            }

            if (!confirmed)
            {
                throw new TpPointNotActivate("点击未命中传送点或弹出非传送面板");
            }
        }

        probe?.MarkActionCompleted();
        await WaitForTeleportCompletionAsync(requireLoadingScreen);
    }

    private async Task<PointConfirmStatus> TryConfirmAfterClickAsync(GiTpPosition? targetTp)
    {
        var status = await FastConfirmByFKeyAsync();
        if (status == FastConfirmStatus.Entered)
        {
            return PointConfirmStatus.Confirmed;
        }

        if (status == FastConfirmStatus.NonTeleportPanelDetected)
        {
            await DismissWhitePanelIfOpenAsync(knownWhiteCloseOpen: true);
            return PointConfirmStatus.Missed;
        }

        var hasOptionList = status == FastConfirmStatus.OptionListDetected;
        if (!hasOptionList)
        {
            using var raCheck = TaskControl.CaptureToRectArea();
            using var tpBtn = raCheck.Find(_assets.TeleportButtonRo);
            if (tpBtn.IsExist())
            {
                return await ConfirmVisibleTeleportButtonAsync(raCheck);
            }

            using var whiteClose = raCheck.Find(_assets.MapCloseButtonWhiteRo);
            if (whiteClose.IsExist())
            {
                await DismissWhitePanelIfOpenAsync(knownWhiteCloseOpen: true);
                return PointConfirmStatus.Missed;
            }

            hasOptionList = HasAnyMapChooseIcon(raCheck);
            using var mapClose = raCheck.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", raCheck));
            if (!hasOptionList && mapClose.IsExist())
            {
                return await TryHandleOptionListOnceAsync(raCheck, targetTp);
            }
        }

        await PreciseDelayHelper.DelayAsync(_delays.OptionListPopupDelayMs, _ct);
        using var raOption = TaskControl.CaptureToRectArea();
        return hasOptionList
            ? await ClickTpPointFromUiAsync(raOption, targetTp, scanAttempts: 3)
            : await TryHandleOptionListOnceAsync(raOption, targetTp);
    }

    private async Task DismissWhitePanelIfOpenAsync(bool knownWhiteCloseOpen = false)
    {
        using (var ra = TaskControl.CaptureToRectArea())
        {
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return;
            }

            using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
            using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
            if (!whiteClose.IsExist() && (!knownWhiteCloseOpen || mapClose.IsExist()))
            {
                return;
            }
        }

        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
        await WaitForMapOverlayDismissalAsync(
            Math.Min(120, _delays.WhitePanelDismissDelayMs),
            Math.Max(_delays.WhitePanelDismissDelayMs + 160, 420));
    }

    internal async Task WaitForMapOverlayDismissalAsync(int initialWaitMs, int timeoutMs, bool checkTeleportButton = false)
    {
        var sw = Stopwatch.StartNew();
        await PreciseDelayHelper.DelayAsync(initialWaitMs, _ct);
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            using (var ra = TaskControl.CaptureToRectArea())
            {
                using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
                if (!scaleBtn.IsExist())
                {
                    break;
                }

                using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
                using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
                using var tpBtn = checkTeleportButton ? ra.Find(_assets.TeleportButtonRo) : null;
                if (!whiteClose.IsExist() && mapClose.IsExist() && (tpBtn == null || !tpBtn.IsExist())
                    && sw.ElapsedMilliseconds >= _delays.WhitePanelDismissDelayMs)
                {
                    break;
                }
            }

            await PreciseDelayHelper.DelayAsync(15, _ct);
        }
    }

    private Task<PointConfirmStatus> TryHandleOptionListOnceAsync(ImageRegion imageRegion, GiTpPosition? targetTp)
        => ClickTpPointFromUiAsync(imageRegion, targetTp, scanAttempts: 1);

    private async Task<PointConfirmStatus> ClickTpPointFromUiAsync(
        ImageRegion imageRegion,
        GiTpPosition? targetTp,
        int scanAttempts)
    {
        OptionCandidate? chosenCandidate = null;
        for (var attempt = 0; attempt < scanAttempts; attempt++)
        {
            _ct.ThrowIfCancellationRequested();
            if (attempt > 0)
            {
                await PreciseDelayHelper.DelayAsync(_delays.OptionListRetryDelayMs, _ct);
            }

            using var ownedCapture = attempt > 0 ? TaskControl.CaptureToRectArea() : null;
            var curRegion = ownedCapture ?? imageRegion;
            using var tpBtn = curRegion.Find(_assets.TeleportButtonRo);
            if (tpBtn.IsExist())
            {
                return await ConfirmVisibleTeleportButtonAsync(curRegion);
            }

            using var whiteClose = curRegion.Find(_assets.MapCloseButtonWhiteRo);
            if (whiteClose.IsExist())
            {
                await DismissWhitePanelIfOpenAsync(knownWhiteCloseOpen: true);
                return PointConfirmStatus.Missed;
            }

            chosenCandidate = await TryClickMapChooseCandidateAsync(curRegion, targetTp);
            if (chosenCandidate is not null)
            {
                break;
            }

            if (attempt + 1 < scanAttempts)
            {
                using var mapClose = curRegion.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", curRegion));
                if (mapClose.IsExist())
                {
                    return PointConfirmStatus.Missed;
                }
            }
        }

        if (chosenCandidate is null)
        {
            return PointConfirmStatus.Missed;
        }

        var lastClickAt = Environment.TickCount64;
        var appearDeadline = lastClickAt + _delays.OptionListAppearTimeoutMs;
        var reclickCount = 0;
        var reclickGapMs = _delays.OptionListReclickGapMs;
        var closedCheckDelayMs = Math.Min(180, reclickGapMs);
        while (Environment.TickCount64 < appearDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            using var ra = TaskControl.CaptureToRectArea();
            using var tpBtn = ra.Find(_assets.TeleportButtonRo);
            if (tpBtn.IsExist())
            {
                return await ConfirmVisibleTeleportButtonAsync(ra);
            }

            var elapsedSinceClick = Environment.TickCount64 - lastClickAt;
            if (elapsedSinceClick >= closedCheckDelayMs)
            {
                using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
                if (mapClose.IsExist())
                {
                    return PointConfirmStatus.OptionListClosed;
                }

                if (reclickCount < 2 && elapsedSinceClick >= reclickGapMs)
                {
                    using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
                    if (whiteClose.IsExist())
                    {
                        await DismissWhitePanelIfOpenAsync(knownWhiteCloseOpen: true);
                        return PointConfirmStatus.Missed;
                    }

                    reclickCount++;
                    var refreshed = await TryClickMapChooseCandidateAsync(ra, targetTp, _delays.OptionListReclickPreDownMs);
                    if (refreshed is not null)
                    {
                        chosenCandidate = refreshed;
                    }
                    else
                    {
                        var rc = chosenCandidate.ClickRect.ClampTo(ra.SrcMat);
                        if (rc.Width > 0 && rc.Height > 0)
                        {
                            _logger.LogDebug("[GeminiConfirm] 选项列表点击未响应，原地补点第 {N} 次: {Option}", reclickCount, chosenCandidate.Text);
                            await FastInputHelper.FastClickCaptureAsync(
                                _captureRect.Width,
                                _captureRect.Height,
                                rc.X + rc.Width / 2.0,
                                rc.Y + rc.Height / 2.0,
                                _delays.OptionListReclickPreDownMs,
                                _delays.ClickHoldMs,
                                _ct);
                        }
                    }

                    lastClickAt = Environment.TickCount64;
                }
            }

            await PreciseDelayHelper.DelayAsync(20, _ct);
        }

        return PointConfirmStatus.Missed;
    }

    private async Task<PointConfirmStatus> ConfirmVisibleTeleportButtonAsync(ImageRegion imageRegion)
    {
        var baseLum = ComputeCenterLuminance(imageRegion.SrcMat, TaskContext.Instance().SystemInfo.ScaleTo1080PRatio);
        PressConfirmKey();
        await WaitLoadingOrMapExitWithRepressAsync(baseLum, _delays.UiConfirmRepressTimeoutMs, 4, true);
        return PointConfirmStatus.Confirmed;
    }

    private async Task<FastConfirmStatus> FastConfirmByFKeyAsync()
    {
        var basePopupTimeoutMs = _delays.BasePopupTimeoutMs;
        var extendedPopupTimeoutMs = _delays.ExtendedPopupTimeoutMs;
        var loadingTimeoutMs = _delays.LoadingConfirmTimeoutMs;
        var nonTpDetectDelayMs = _delays.NonTpDetectDelayMs;
        var startTick = Stopwatch.GetTimestamp();
        var popupDeadline = Environment.TickCount64 + basePopupTimeoutMs;
        var extendedForLayerSwitch = false;
        var firstPressed = false;
        var baseLum = 0.0;
        var scale = TaskContext.Instance().SystemInfo.ScaleTo1080PRatio;

        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            var mapCloseGone = false;
            var whiteCloseSeen = false;
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                using var tpBtn = ra.Find(_assets.TeleportButtonRo);
                if (tpBtn.IsExist())
                {
                    baseLum = ComputeCenterLuminance(ra.SrcMat, scale);
                    PressConfirmKey();
                    firstPressed = true;
                    break;
                }

                var elapsedMs = Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;
                using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
                if (mapClose.IsEmpty())
                {
                    mapCloseGone = true;
                    using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
                    whiteCloseSeen = whiteClose.IsExist();
                    if (whiteCloseSeen)
                    {
                        if (elapsedMs >= nonTpDetectDelayMs)
                        {
                            return FastConfirmStatus.NonTeleportPanelDetected;
                        }
                    }
                    else if (HasAnyMapChooseIcon(ra))
                    {
                        return FastConfirmStatus.OptionListDetected;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiConfirm] 探测传送按钮异常: {Msg}", ex.Message);
            }

            if (Environment.TickCount64 >= popupDeadline)
            {
                if (!extendedForLayerSwitch && mapCloseGone && !whiteCloseSeen)
                {
                    extendedForLayerSwitch = true;
                    popupDeadline = Environment.TickCount64 + (extendedPopupTimeoutMs - basePopupTimeoutMs);
                    _logger.LogDebug("[GeminiConfirm] 疑似触发水下/地下跨层动画，宽限等待传送面板弹出");
                }
                else
                {
                    break;
                }
            }

            await PreciseDelayHelper.DelayAsync(20, _ct);
        }

        if (!firstPressed)
        {
            return FastConfirmStatus.Timeout;
        }

        var entered = await WaitLoadingOrMapExitWithRepressAsync(baseLum, loadingTimeoutMs, 3, false);
        return entered ? FastConfirmStatus.Entered : FastConfirmStatus.Timeout;
    }

    private async Task<bool> WaitLoadingOrMapExitWithRepressAsync(double baseLum, int timeoutMs, int maxRepress, bool stopWhenButtonDisappears)
    {
        var lastPressAt = Environment.TickCount64;
        var loadingDeadline = lastPressAt + timeoutMs;
        await PreciseDelayHelper.DelayAsync(_delays.FadeFirstDelayMs, _ct);
        var repressGapMs = _delays.RepressGapMs;
        var repressCount = 0;
        var scale = TaskContext.Instance().SystemInfo.ScaleTo1080PRatio;

        while (Environment.TickCount64 < loadingDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                var lumDiff = Math.Abs(ComputeCenterLuminance(ra.SrcMat, scale) - baseLum);
                if (lumDiff >= 20.0 || TeleportLoadingDetector.IsLoadingScreen(ra.SrcMat))
                {
                    return true;
                }

                using var tpBtn = ra.Find(_assets.TeleportButtonRo);
                if (stopWhenButtonDisappears && !tpBtn.IsExist())
                {
                    return true;
                }

                var now = Environment.TickCount64;
                if (tpBtn.IsExist() && lumDiff < 12.0 && repressCount < maxRepress && now - lastPressAt >= repressGapMs)
                {
                    PressConfirmKey();
                    repressCount++;
                    lastPressAt = now;
                    _logger.LogDebug("[GeminiConfirm] 阶段 2 亮度未变化，容错重按 F 键（第 {N} 次）", repressCount);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiConfirm] 阶段 2 异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(20, _ct);
        }

        return false;
    }

    private bool HasAnyMapChooseIcon(ImageRegion imageRegion)
    {
        var roi = _assets.MapChooseIconRoi;
        if (roi.Width <= 0 || roi.Height <= 0 || roi.X < 0 || roi.Y < 0
            || roi.X + roi.Width > imageRegion.CacheGreyMat.Cols
            || roi.Y + roi.Height > imageRegion.CacheGreyMat.Rows)
        {
            return false;
        }

        var isHdrCapture = _config.CaptureMode == "WindowsGraphicsCaptureHdr";
        var defaultThreshold = isHdrCapture ? 0.7 : 0.75;
        using var roiMat = imageRegion.CacheGreyMat[roi].Clone();
        var count = Math.Min(_assets.MapChooseIconGreyMatList.Count, _assets.MapChooseIconRoList.Count);
        for (var i = 0; i < count; i++)
        {
            var roThreshold = _assets.MapChooseIconRoList[i].Threshold;
            var threshold = roThreshold > 0.0 ? Math.Min(defaultThreshold, roThreshold) : defaultThreshold;
            var hits = MatchTemplateHelper.MatchOnePicForOnePic(roiMat, _assets.MapChooseIconGreyMatList[i], null, threshold);
            foreach (var relativeIconRect in hits)
            {
                var iconRect = relativeIconRect + roi.Location;
                if (BigMapBottomRightAreaReader.HasOptionRowVisualSignature(imageRegion.SrcMat, iconRect, isHdrCapture))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private async Task WaitForTeleportCompletionAsync(bool requireLoadingScreen)
    {
        if (!requireLoadingScreen)
        {
            await TaskControl.Delay(1200, _ct);
        }
        else if (!await WaitForLoadingScreenAsync(6000, 200))
        {
            _logger.LogWarning("[传送] 未观察到传送过渡页，疑似传送被打断");
            throw new TeleportLoadingTimeoutException("阶段 1 在 6s 内未观察到传送过渡页");
        }

        var waitSw = Stopwatch.StartNew();
        for (var i = 0; i < 300; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var checkTpBtn = i == 0 || i % 5 == 0;
            var shouldCheckWelkin = !requireLoadingScreen && waitSw.ElapsedMilliseconds >= 4000 && i % 8 == 0;
            var needRepress = false;

            using (var ra = TaskControl.CaptureToRectArea())
            {
                if (requireLoadingScreen && IsInRevivePrompt(ra))
                {
                    _logger.LogWarning("[传送] 传送过程中检测到复苏弹窗，疑似角色死亡");
                    throw new TeleportLoadingTimeoutException("传送中检测到复苏弹窗，传送失败");
                }

                if (Bv.IsInMainUi(ra))
                {
                    _logger.LogInformation("传送完成，返回主界面");
                    return;
                }

                if (checkTpBtn)
                {
                    using var tpBtn = ra.Find(_assets.TeleportButtonRo);
                    needRepress = tpBtn.IsExist();
                }
            }

            if (needRepress)
            {
                PressConfirmKey();
            }

            await TaskControl.Delay(200, _ct);
            if (shouldCheckWelkin)
            {
                await _welkinTask.Start(_ct);
            }
        }

        _logger.LogWarning("传送等待超时");
    }

    private async Task<bool> WaitForLoadingScreenAsync(int timeoutMs, int intervalMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            if (RunnerContext.Instance.IsSuspend)
            {
                return true;
            }

            using var capture = TaskControl.CaptureToRectArea();
            if (IsInRevivePrompt(capture))
            {
                throw new TeleportLoadingTimeoutException("传送中检测到复苏弹窗，传送失败");
            }

            if (TeleportLoadingDetector.IsLoadingScreen(capture.SrcMat))
            {
                return true;
            }

            await TaskControl.Delay(intervalMs, _ct);
        }

        return false;
    }

    private async Task<OptionCandidate?> TryClickMapChooseCandidateAsync(
        ImageRegion curRegion, GiTpPosition? targetTp, int? preDownMs = null)
    {
        OptionCandidate? chosen;
        try
        {
            chosen = FindMapChooseCandidate(curRegion, targetTp);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "[GeminiConfirm] 二次选点候选识别异常");
            return null;
        }

        if (chosen is null)
        {
            return null;
        }

        _logger.LogInformation("传送：点击 {Option} (type={Type})", chosen.Text, chosen.IconType);
        using var clickRa = curRegion.DeriveCrop(chosen.ClickRect);
        await FastInputHelper.FastClickRegionAsync(clickRa, preDownMs ?? _delays.OptionListClickPreDownMs, _delays.ClickHoldMs, _ct);
        return chosen;
    }

    private OptionCandidate? FindMapChooseCandidate(ImageRegion curRegion, GiTpPosition? targetTp)
    {
        var roi = _assets.MapChooseIconRoi;
        if (roi.Width <= 0 || roi.Height <= 0 || roi.X < 0 || roi.Y < 0
            || roi.X + roi.Width > curRegion.CacheGreyMat.Cols
            || roi.Y + roi.Height > curRegion.CacheGreyMat.Rows)
        {
            return null;
        }

        var isHdrCapture = _config.CaptureMode == "WindowsGraphicsCaptureHdr";
        var defaultThreshold = isHdrCapture ? 0.7 : 0.72;
        var assetScale = curRegion.Width / 1920.0;
        var candidates = new List<OptionCandidate>();
        var preferredCanonicalType = targetTp != null && HasKnownChooseIconType(targetTp.Type)
            ? GetCanonicalTargetType(targetTp.Type)
            : null;

        using var roiMat = curRegion.CacheGreyMat[roi].Clone();
        var count = Math.Min(_assets.MapChooseIconGreyMatList.Count, _assets.MapChooseIconRoList.Count);
        OptionCandidate? chosen = null;

        if (preferredCanonicalType != null)
        {
            CollectIcons(true);
            chosen = candidates.Count > 0 ? ChooseBestCandidate(candidates, targetTp) : null;
        }

        if (chosen == null)
        {
            CollectIcons(false);
            chosen = candidates.Count > 0 ? ChooseBestCandidate(candidates, targetTp) : null;
        }

        if (chosen == null && targetTp != null)
        {
            chosen = TryFindCandidateByTargetName(curRegion, targetTp, isHdrCapture);
        }

        return chosen;

        void CollectIcons(bool onlyMatchingPreferredType)
        {
            for (var i = 0; i < count; i++)
            {
                var ro = _assets.MapChooseIconRoList[i];
                var iconType = GetCanonicalIconTypeFromFileName((ro.Name ?? string.Empty).Replace("MapChooseIcon", string.Empty, StringComparison.Ordinal));
                var matchesPreferred = preferredCanonicalType != null && string.Equals(iconType, preferredCanonicalType, StringComparison.Ordinal);
                if (preferredCanonicalType != null && onlyMatchingPreferredType != matchesPreferred)
                {
                    continue;
                }

                var threshold = ro.Threshold > 0.0 ? Math.Min(defaultThreshold, ro.Threshold) : defaultThreshold;
                foreach (var hit in MatchTemplateHelper.MatchOnePicForOnePic(roiMat, _assets.MapChooseIconGreyMatList[i], null, threshold).OrderBy(r => r.Y))
                {
                    var iconRect = hit + roi.Location;
                    if (candidates.Any(c => Math.Abs(c.IconRect.X - iconRect.X) <= 6 && Math.Abs(c.IconRect.Y - iconRect.Y) <= 6)
                        || !BigMapBottomRightAreaReader.HasOptionRowVisualSignature(curRegion.SrcMat, iconRect, isHdrCapture))
                    {
                        continue;
                    }

                    var x = Math.Clamp(iconRect.Right + (int)Math.Round(4.0 * assetScale), 0, Math.Max(0, curRegion.SrcMat.Cols - 1));
                    var y = Math.Clamp(iconRect.Y - (int)Math.Round(6.0 * assetScale), 0, Math.Max(0, curRegion.SrcMat.Rows - 1));
                    var w = Math.Clamp((int)Math.Round(280.0 * assetScale), 0, curRegion.SrcMat.Cols - x);
                    var h = Math.Clamp(iconRect.Height + (int)Math.Round(12.0 * assetScale), 0, curRegion.SrcMat.Rows - y);
                    if (w <= 10 || h <= 8)
                    {
                        continue;
                    }

                    var text = TryReadOptionText(curRegion, x, y, w, h, isHdrCapture);
                    if (text.Length > 1)
                    {
                        candidates.Add(new OptionCandidate
                        {
                            IconType = iconType,
                            Text = text,
                            IconRect = iconRect,
                            ClickRect = new Rect(x, y, w, h)
                        });
                    }
                }
            }
        }
    }

    private OptionCandidate? TryFindCandidateByTargetName(ImageRegion curRegion, GiTpPosition targetTp, bool isHdrCapture)
    {
        var normalizedTarget = NormalizeOptionText(targetTp.Name);
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            return null;
        }

        var assetScale = curRegion.Width / 1920.0;
        var roi = _assets.MapChooseIconRoi;
        var textSearchRect = new Rect(
            roi.Right - (int)Math.Round(12.0 * assetScale),
            roi.Y,
            (int)Math.Round(280.0 * assetScale),
            roi.Height).ClampTo(curRegion.SrcMat);
        if (textSearchRect.Width <= 10 || textSearchRect.Height <= 8)
        {
            return null;
        }

        return TryMatchUniqueOptionInColumn(curRegion, targetTp, normalizedTarget, textSearchRect, assetScale, isHdrCapture, useLabFilter: !isHdrCapture)
            ?? TryMatchUniqueOptionInColumn(curRegion, targetTp, normalizedTarget, textSearchRect, assetScale, isHdrCapture, useLabFilter: isHdrCapture);
    }

    private OptionCandidate? TryMatchUniqueOptionInColumn(
        ImageRegion curRegion,
        GiTpPosition targetTp,
        string normalizedTargetName,
        Rect textSearchRect,
        double assetScale,
        bool isHdrCapture,
        bool useLabFilter)
    {
        bool HasPillBackground(Rect rect)
        {
            var pad = (int)Math.Round(4.0 * assetScale);
            var iconSize = Math.Max(rect.Height + pad * 2, (int)Math.Round(32.0 * assetScale));
            var iconRight = Math.Max(0, rect.X - pad);
            var syntheticIconRect = new Rect(
                Math.Max(0, iconRight - iconSize),
                Math.Max(0, rect.Y + rect.Height / 2 - iconSize / 2),
                Math.Max(1, Math.Min(iconSize, iconRight)),
                iconSize);
            return BigMapBottomRightAreaReader.HasOptionRowVisualSignature(curRegion.SrcMat, syntheticIconRect, isHdrCapture);
        }

        var matches = new List<(string Text, Rect Rect)>();
        if (!useLabFilter)
        {
            var ocrRegions = curRegion.FindMulti(RecognitionObject.Ocr(textSearchRect));
            try
            {
                foreach (var item in ocrRegions)
                {
                    var text = CleanOptionDisplayText(item.Text);
                    if (text.Length > 1 && text.Length <= 24 && IsStrongNameMatch(NormalizeOptionText(text), normalizedTargetName))
                    {
                        var rect = item.ToRect().ClampTo(curRegion.SrcMat);
                        if (rect.Width > 0 && rect.Height > 0 && HasPillBackground(rect))
                        {
                            matches.Add((text, rect));
                        }
                    }
                }
            }
            finally
            {
                ocrRegions.ForEach(static r => r.Dispose());
            }
        }
        else
        {
            using var labCol = BigMapBottomRightAreaReader.PreprocessOptionColumnForOcr(curRegion.SrcMat, textSearchRect);
            if (labCol is null)
            {
                return null;
            }

            foreach (var region in OcrFactory.Paddle.OcrResult(labCol).Regions)
            {
                var text = CleanOptionDisplayText(region.Text);
                if (text.Length > 1 && text.Length <= 24 && IsStrongNameMatch(NormalizeOptionText(text), normalizedTargetName))
                {
                    var bounding = region.Rect.BoundingRect().ClampTo(labCol);
                    if (bounding.Width > 0 && bounding.Height > 0)
                    {
                        var rect = (bounding + textSearchRect.Location).ClampTo(curRegion.SrcMat);
                        if (rect.Width > 0 && rect.Height > 0 && HasPillBackground(rect))
                        {
                            matches.Add((text, rect));
                        }
                    }
                }
            }
        }

        if (matches.Count != 1 || matches[0].Rect.Width <= 0 || matches[0].Rect.Height <= 0)
        {
            return null;
        }

        var matchRect = matches[0].Rect;
        var padX = (int)Math.Round(12.0 * assetScale);
        var padY = (int)Math.Round(8.0 * assetScale);
        var minW = (int)Math.Round(220.0 * assetScale);
        var clickRect = new Rect(matchRect.X - padX, matchRect.Y - padY, Math.Max(minW, matchRect.Width + padX * 2), matchRect.Height + padY * 2).ClampTo(curRegion.SrcMat);
        if (clickRect.Width <= 10 || clickRect.Height <= 8)
        {
            return null;
        }

        return new OptionCandidate
        {
            IconType = GetCanonicalTargetType(targetTp.Type),
            Text = matches[0].Text,
            IconRect = new Rect(_assets.MapChooseIconRoi.X, clickRect.Y, _assets.MapChooseIconRoi.Width, clickRect.Height),
            ClickRect = clickRect
        };
    }

    private static string TryReadOptionText(ImageRegion curRegion, int x, int y, int width, int height, bool isHdrCapture)
    {
        if (!isHdrCapture)
        {
            using var labMat = BigMapBottomRightAreaReader.PreprocessOptionRowText(curRegion.SrcMat, new Rect(x, y, width, height));
            if (labMat is not null)
            {
                var ocr = OcrFactory.Paddle;
                var clean = CleanOptionDisplayText(ocr.OcrWithoutDetector(labMat));
                if (clean.Length > 1)
                {
                    return clean;
                }

                clean = CleanOptionDisplayText(ocr.OcrResult(labMat).Text);
                if (clean.Length > 1)
                {
                    return clean;
                }
            }
        }

        using var crop = curRegion.DeriveCrop(x, y, width, height);
        using var ocrMatch = crop.Find(new RecognitionObject { RecognitionType = RecognitionTypes.Ocr });
        return CleanOptionDisplayText(ocrMatch.Text);
    }

    private static string CleanOptionDisplayText(string? text)
    {
        return string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace(">", string.Empty, StringComparison.Ordinal).Replace("＞", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static OptionCandidate? ChooseBestCandidate(List<OptionCandidate> candidates, GiTpPosition? targetTp)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var ordered = candidates.OrderBy(c => c.IconRect.Y).ToList();
        if (targetTp == null)
        {
            return ordered[0];
        }

        var canonicalTargetType = GetCanonicalTargetType(targetTp.Type);
        var hasKnownType = HasKnownChooseIconType(targetTp.Type);
        var normalizedTargetName = NormalizeOptionText(targetTp.Name);

        OptionCandidate? best = null;
        var bestScore = int.MinValue;
        foreach (var item in ordered)
        {
            var typeMatch = hasKnownType && string.Equals(item.IconType, canonicalTargetType, StringComparison.Ordinal);
            var normText = NormalizeOptionText(item.Text);
            var nameMatch = IsStrongNameMatch(normText, normalizedTargetName);
            if (typeMatch || nameMatch)
            {
                var charOverlap = string.IsNullOrEmpty(normalizedTargetName) ? 0 : normText.Count(ch => normalizedTargetName.Contains(ch));
                var score = (typeMatch ? 100 : 0) + (nameMatch ? 50 : 0) + charOverlap;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }
        }

        return best;
    }
}
