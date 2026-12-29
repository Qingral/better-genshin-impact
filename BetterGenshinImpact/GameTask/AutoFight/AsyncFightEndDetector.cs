using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight;

public sealed class AsyncFightEndDetector(FightExecutionContext context, AutoFightTask.TaskFightFinishDetectConfig config)
{
    public readonly record struct DiamondMatchInfo(bool Matched, double Cx, double Cy, double W, double H,
        double Area, double FillRatio, int OuterNonWhiteCount, int CandidateCount, double MaxCandidateArea, string Reason);

    private static int Index(double coordinate, int size) => Math.Clamp((int)Math.Round(coordinate), 0, size - 1);

    private static Vec3b Sample(Mat src, int x, int y)
    {
        var col = Index(x * (src.Cols / 1920.0), src.Cols);
        var row = Index(y * (src.Rows / 1080.0), src.Rows);
        if (src.Channels() == 3) return src.At<Vec3b>(row, col);
        var pixel = src.At<Vec4b>(row, col);
        return new Vec3b(pixel.Item0, pixel.Item1, pixel.Item2);
    }

    private static bool IsColorFrame(Mat src) =>
        !src.Empty() && (src.Type() == MatType.CV_8UC3 || src.Type() == MatType.CV_8UC4);

    public static bool IsPaimonVisible(Mat srcMat, out Vec3b sampledBgr)
    {
        sampledBgr = IsColorFrame(srcMat) ? Sample(srcMat, 67, 32) : default;
        return Math.Abs(sampledBgr.Item0 - 143) <= 10 && Math.Abs(sampledBgr.Item1 - 196) <= 10 &&
               Math.Abs(sampledBgr.Item2 - 233) <= 10;
    }

    public static bool HasTraditionalLoadingBar(Mat srcMat)
    {
        if (!IsColorFrame(srcMat)) return false;
        var white = Sample(srcMat, 768, 50);
        if (white.Item0 < 240 || white.Item1 < 240 || white.Item2 < 240) return false;
        for (var x = 786; x <= 820; x += 4)
        {
            var p = Sample(srcMat, x, 50);
            if (p.Item2 >= 200 && p.Item1 >= 200 && p.Item0 <= 100) return true;
        }
        return false;
    }

    public static DiamondMatchInfo DetectPartyLoadingDiamond(Mat srcMat)
    {
        if (!IsColorFrame(srcMat)) return new(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, "无效帧");
        var sx = srcMat.Cols / 1920.0;
        var sy = srcMat.Rows / 1080.0;
        var x = Index(755 * sx, srcMat.Cols);
        var y = Index(41 * sy, srcMat.Rows);
        var rect = new Rect(x, y, Math.Clamp((int)Math.Round(205 * sx), 1, srcMat.Cols - x),
            Math.Clamp((int)Math.Round(19 * sy), 1, srcMat.Rows - y));
        using var crop = new Mat(srcMat, rect);
        using var bgr = crop.Channels() == 4 ? crop.CvtColor(ColorConversionCodes.BGRA2BGR) : null;
        var roi = bgr ?? crop;
        using var mask = new Mat();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        Cv2.InRange(roi, new Scalar(242, 242, 242), new Scalar(255, 255, 255), mask);
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity4) - 1;
        var best = new DiamondMatchInfo(false, 0, 0, 0, 0, 0, 0, 0, count, 0,
            count == 0 ? "无白色连通域" : "几何不符");
        double maxArea = 0;
        for (var i = 1; i <= count; i++)
        {
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area) / (sx * sy);
            maxArea = Math.Max(maxArea, area);
            if (best.Matched || area is < 22 or > 75) continue;

            var w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            var h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            var nw = w / sx;
            var nh = h / sy;
            var fill = area / (nw * nh);
            var cx = centroids.At<double>(i, 0);
            var cy = centroids.At<double>(i, 1);
            var ny = 41 + cy / sy;
            if (nw is < 6 or > 14 || nh is < 6 or > 14 || Math.Abs(nw - nh) > 4 ||
                fill is < 0.35 or > 0.75 || Math.Abs(ny - 50) > 3) continue;

            var contrast = 0;
            for (int dx = -1; dx <= 1; dx += 2)
            for (int dy = -1; dy <= 1; dy += 2)
            {
                var p = roi.At<Vec3b>(Index(cy + dy * (h / 2.0 + 1), roi.Rows),
                    Index(cx + dx * (w / 2.0 + 1), roi.Cols));
                if (p.Item0 < 238 || p.Item1 < 238 || p.Item2 < 238) contrast++;
            }
            best = new(contrast >= 3, 755 + cx / sx, ny, nw, nh, area, fill, contrast, count, maxArea,
                contrast >= 3 ? "命中" : "外围反差不足");
        }
        return best with { MaxCandidateArea = maxArea };
    }

    private void LogVerbose(string message, params object?[] args)
    {
        if (config.AsyncFightEndVerboseLog) Logger.LogInformation(message, args);
        else Logger.LogDebug(message, args);
    }

    public async Task RunAsync(int waveIndex = 1)
    {
        var ct = context.BackgroundToken;
        var interval = config.AsyncDetectIntervalMs;
        var delay = config.AsyncDetectDelayMs;
        var block = waveIndex == 1 ? config.AsyncBlockCheckBeforeBattleSeconds : 0;
        try
        {
            LogVerbose("异步战斗结束检测 {StrategyKind} 间隔={IntervalMs}ms 延迟={DelayMs}ms 阻断={BlockSeconds}s",
                context.StrategyKind, interval, delay, block);
            if (block > 0)
            {
                LogVerbose("开战阻断开始，等待 {BlockSeconds}s", block);
                await Task.Delay(TimeSpan.FromSeconds(block), ct);
                LogVerbose("开战阻断结束");
            }

            bool? wasVisible = null;
            while (!ct.IsCancellationRequested)
            {
                TrySuspend(ct);
                ct.ThrowIfCancellationRequested();
                var start = Stopwatch.GetTimestamp();
                var round = ++context.ProbeRounds;
                bool visible;
                Vec3b preBgr;
                using (var pre = CaptureToRectArea())
                {
                    visible = IsPaimonVisible(pre.SrcMat, out preBgr);
                    if (!visible)
                    {
                        context.PreHiddenCount++;
                        if (!context.IsInBurstSuppressWindow())
                        {
                            var diamond = DetectPartyLoadingDiamond(pre.SrcMat);
                            if (diamond.Matched)
                            {
                                context.PreHiddenDiamondHitCount++;
                                context.DiamondHitCount++;
                                LogVerbose("pre帧白菱形命中 round={Round} preBgr={PreBgr} diamond={Diamond}",
                                    round, preBgr, diamond.ToString());
                                InterruptLoading(ct);
                                return;
                            }
                        }
                    }
                }
                context.TotalSampleCostMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                if (visible != wasVisible && wasVisible.HasValue)
                    LogVerbose("探测前派蒙{State} elapsedMs={ElapsedMs} preBgr={PreBgr} msSinceLastBurst={BurstMs}",
                        visible ? "恢复" : "消失", context.FightStopwatch.ElapsedMilliseconds, preBgr, context.GetMsSinceLastBurst());
                wasVisible = visible;
                if (!visible)
                {
                    await Task.Delay(interval, ct);
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.SimulateAction(GIActions.OpenPartySetupScreen);
                var pressTicks = Stopwatch.GetTimestamp();
                if (await CheckPostAsync(pressTicks, ct)) return;
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                await Task.Delay((int)Math.Max(10, interval - elapsed), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (AutoGeniusInvokation.Exception.NormalEndException) when (ct.IsCancellationRequested)
        {
            // TaskControl.Delay 在任务取消时也可能抛出 NormalEndException。
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{StrategyKind} 异步结束检测退出，策略继续运行 round={Round}", context.StrategyKind, context.ProbeRounds);
        }
    }

    public async Task<bool> VerifyStillOutOfCombatAsync(CancellationToken externalCt)
    {
        externalCt.ThrowIfCancellationRequested();
        using (var pre = CaptureToRectArea())
        {
            if (!IsPaimonVisible(pre.SrcMat, out var bgr))
            {
                LogVerbose("分波终检前派蒙不可见，恢复战斗探测 preBgr={PreBgr}", bgr);
                return false;
            }
        }

        externalCt.ThrowIfCancellationRequested();
        InputHub.Foreground.SimulateAction(GIActions.OpenPartySetupScreen);
        return await CheckPostAsync(Stopwatch.GetTimestamp(), externalCt, isFinalRecheck: true);
    }

    private async Task<bool> CheckPostAsync(long pressTicks, CancellationToken ct, bool isFinalRecheck = false)
    {
        var round = context.ProbeRounds;
        var delay = isFinalRecheck ? Math.Min(config.AsyncDetectDelayMs, 120) : config.AsyncDetectDelayMs;
        // 派蒙仍在时只给终检补帧。派蒙消失后，两种探测共用三步读条复查。
        var step = 0;
        while (true)
        {
            await Task.Delay(delay, ct);
            using var post = CaptureToRectArea();
            var actualDelay = Stopwatch.GetElapsedTime(pressTicks).TotalMilliseconds;
            if (IsPaimonVisible(post.SrcMat, out var postBgr))
            {
                if (step > 0)
                    LogVerbose("复查派蒙恢复，继续战斗 step={Step} actualDelayMs={Delay:F1}", step, actualDelay);
                else if (isFinalRecheck)
                {
                    if (actualDelay < 120)
                    {
                        delay = Math.Min(40, (int)Math.Ceiling(120 - actualDelay));
                        continue;
                    }
                    LogVerbose("分波终检换队被拒，判定为新波次重新进战 actualDelayMs={Delay:F1} postBgr={Bgr}", actualDelay, postBgr);
                }
                else if (round % 20 == 0)
                    LogVerbose("异步探测 round={Round} preHidden={PreHidden} 平均前帧采样={AverageMs:F2}ms msSinceLastBurst={BurstMs}",
                        round, context.PreHiddenCount, context.TotalSampleCostMs / round, context.GetMsSinceLastBurst());
                return false;
            }

            if (step == 0) context.VanishHitCount++;
            if (step > 0 && await HandleReviveAsync(post, ct)) return false;
            var diamond = DetectPartyLoadingDiamond(post.SrcMat);
            if (diamond.Matched || (step == 3 && HasTraditionalLoadingBar(post.SrcMat)))
            {
                if (diamond.Matched) context.DiamondHitCount++;
                if (step > 0) context.FallbackHitCount++;
                if (isFinalRecheck)
                    LogVerbose("分波终检确认脱战 actualDelayMs={Delay:F1} diamond={Diamond} step={Step}", actualDelay, diamond.ToString(), step);
                else
                    LogVerbose("读条命中 round={Round} step={Step} actualDelayMs={Delay:F1} postBgr={PostBgr} diamond={Diamond}",
                        round, step, actualDelay, postBgr, diamond.ToString());
                return InterruptLoading(ct, isFinalRecheck);
            }

            if (step == 0)
            {
                LogVerbose("派蒙消失但菱形未命中 round={Round} actualDelayMs={Delay:F1} postBgr={PostBgr} diamond={Diamond} msSinceLastBurst={BurstMs}",
                    round, actualDelay, postBgr, diamond.ToString(), context.GetMsSinceLastBurst());
                if (await HandleReviveAsync(post, ct)) return false;
                if (!isFinalRecheck && context.IsInBurstSuppressWindow())
                {
                    context.BurstFilteredCount++;
                    LogVerbose("命中大招保护窗，判定为五星元素爆发特写，忽略");
                    return false;
                }
            }
            if (step == 3)
            {
                LogVerbose("180ms 兜底无读条特征，按非战斗界面/未知动画忽略");
                return false;
            }
            step++;
            delay = 60;
        }
    }

    private async Task<bool> HandleReviveAsync(ImageRegion frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await AutoFightTask.TryHandleRevivePopupAsync(frame, ct)) return false;
        context.ReviveHandledCount++;
        return true;
    }

    private bool InterruptLoading(CancellationToken ct, bool isFinalRecheck = false)
    {
        ct.ThrowIfCancellationRequested();
        InputHub.Foreground.SimulateAction(GIActions.OpenPartySetupScreen);
        if (!isFinalRecheck) context.TryRequestEnd(FightEndReason.Detected);
        return true;
    }

    public async Task EnsureReturnedToMainUiAsync(CancellationToken externalCt, bool isFinalRecheck = false)
    {
        if (context.EndReason != FightEndReason.Detected || externalCt.IsCancellationRequested) return;
        var start = Stopwatch.GetTimestamp();
        var recovered = false;
        try
        {
            recovered = await WaitForPaimonAsync(800, externalCt);
            if (!recovered)
            {
                externalCt.ThrowIfCancellationRequested();
                Logger.LogWarning("800ms 后派蒙仍未恢复，按一次 ESC 退出队伍配置");
                context.UsedEscFallback = true;
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                recovered = await WaitForPaimonAsync(600, externalCt);
            }
        }
        catch (OperationCanceledException) when (externalCt.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.LogError(ex, "战斗后主界面归位失败");
        }
        finally
        {
            context.RecoverElapsedMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            LogVerbose("战后派蒙恢复={Recovered} 分波终检={Final} recoverMs={Ms}", recovered, isFinalRecheck, context.RecoverElapsedMs);
        }
    }

    private static async Task<bool> WaitForPaimonAsync(int timeoutMs, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay((int)Math.Clamp(timeoutMs - timer.ElapsedMilliseconds, 1, 30), ct);
            ct.ThrowIfCancellationRequested();
            using var frame = CaptureToRectArea();
            if (IsPaimonVisible(frame.SrcMat, out _)) return true;
        }
        return false;
    }
}
