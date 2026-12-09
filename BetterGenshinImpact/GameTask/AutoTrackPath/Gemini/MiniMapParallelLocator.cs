using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal sealed record MiniMapLocateResult(
    Point2f GenshinPos,
    Point2f ImagePos,
    bool UsedNavPrior,
    double? NavCacheAgeMs,
    bool NearEdge,
    double ElapsedMs,
    bool UsedGlobalMatch = false);

internal static class MiniMapParallelLocator
{
    private const double NavPriorMaxAgeMs = 10000.0;
    private const double EdgeMarginRatio = 0.08;
    private const double BlankMiniMapMinStdDev = 12.0;
    private const double LastLandingMaxDriftGenshin = 65.0;

    public static Task<MiniMapLocateResult?>? TryStartBeforeOpenMap(
        GeminiTeleportAssets assets,
        string mapName,
        string mapMatchingMethod,
        ILogger logger,
        out bool alreadyInBigMap)
    {
        alreadyInBigMap = false;
        Mat? capturedMini = null;
        try
        {
            NavigationPositionCache.InvalidateIfRuntimeChanged(TaskContext.Instance().GameHandle);
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(assets.MapScaleButtonRo);
            if (scaleBtn.IsExist())
            {
                alreadyInBigMap = true;
                return null;
            }

            if (!Bv.IsInMainUi(ra))
            {
                return null;
            }

            var miniRect = MapAssets.Get(ra).MimiMapRect;
            var x = Math.Clamp(miniRect.X, 0, Math.Max(0, ra.SrcMat.Cols - 1));
            var y = Math.Clamp(miniRect.Y, 0, Math.Max(0, ra.SrcMat.Rows - 1));
            var w = Math.Clamp(miniRect.Width, 0, ra.SrcMat.Cols - x);
            var h = Math.Clamp(miniRect.Height, 0, ra.SrcMat.Rows - y);
            if (w < 32 || h < 32)
            {
                return null;
            }

            using var cropped = new Mat(ra.SrcMat, new Rect(x, y, w, h));
            capturedMini = cropped.Clone();
        }
        catch (Exception ex)
        {
            capturedMini?.Dispose();
            logger.LogDebug(ex, "[GeminiLocate] 开图前小地图截图失败，跳过 L1 并行定位");
            return null;
        }

        var miniMat = capturedMini;
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using (miniMat)
                {
                    Cv2.MeanStdDev(miniMat, out _, out var stdDev);
                    if ((stdDev.Val0 + stdDev.Val1 + stdDev.Val2) / 3.0 < BlankMiniMapMinStdDev)
                    {
                        return null;
                    }

                    var map = MapManager.GetMap(mapName, mapMatchingMethod);
                    if (map is not SceneBaseMapByTemplateMatch templateMap)
                    {
                        return null;
                    }

                    var scene = map as SceneBaseMap;
                    var usedNavPrior = false;
                    double? navCacheAgeMs = null;
                    Point2f? lastLandingPrior = null;
                    Point2f imgPos = default;

                    if (NavigationPositionCache.TryGetNavImagePrior(NavPriorMaxAgeMs, out var navImgPos, out var ageMs))
                    {
                        if (scene != null && IsPointWithinMapBounds(navImgPos, scene.MapSize) && navImgPos.X > 1f && navImgPos.Y > 1f)
                        {
                            usedNavPrior = true;
                            navCacheAgeMs = ageMs;
                            imgPos = templateMap.GetMiniMapPosition(miniMat, navImgPos.X, navImgPos.Y, rank: 0);
                            if (imgPos != default
                                && (!IsPointWithinMapBounds(imgPos, scene.MapSize)
                                    || !IsLocalMatchDisplacementPlausible(navImgPos, imgPos, ageMs)))
                            {
                                logger.LogDebug(
                                    "[GeminiLocate] L1 局部匹配位移过大，先验={Prior}、命中={Match}、缓存年龄={AgeMs:0}ms、位移上限={MaxJump:0}px",
                                    navImgPos, imgPos, ageMs, GetMaxLocalJumpImagePx(ageMs));
                                return null;
                            }
                        }
                    }

                    if (imgPos == default && scene != null && NavigationPositionCache.TryGetLastLandingGenshinPrior(mapName, out var genshinPrior))
                    {
                        var priorImg = scene.ConvertGenshinMapCoordinatesToImageCoordinates(genshinPrior);
                        if (float.IsFinite(priorImg.X) && float.IsFinite(priorImg.Y) && priorImg.X > 1f && priorImg.Y > 1f && IsPointWithinMapBounds(priorImg, scene.MapSize))
                        {
                            usedNavPrior = false;
                            navCacheAgeMs = null;
                            lastLandingPrior = genshinPrior;
                            imgPos = templateMap.GetMiniMapPosition(miniMat, priorImg.X, priorImg.Y, rank: 0);
                        }
                    }

                    if (imgPos == default || !float.IsFinite(imgPos.X) || !float.IsFinite(imgPos.Y))
                    {
                        return null;
                    }

                    if (scene != null && !IsPointWithinMapBounds(imgPos, scene.MapSize))
                    {
                        return null;
                    }

                    var genshinOpt = map.ConvertImageCoordinatesToGenshinMapCoordinates(imgPos);
                    if (genshinOpt is not { } genshinPos || !float.IsFinite(genshinPos.X) || !float.IsFinite(genshinPos.Y))
                    {
                        return null;
                    }

                    if (lastLandingPrior is { } landing)
                    {
                        var dx = genshinPos.X - landing.X;
                        var dy = genshinPos.Y - landing.Y;
                        if (Math.Sqrt(dx * dx + dy * dy) > LastLandingMaxDriftGenshin)
                        {
                            return null;
                        }
                    }

                    var nearEdge = scene != null && IsNearMapEdge(scene, imgPos);
                    return new MiniMapLocateResult(genshinPos, imgPos, usedNavPrior, navCacheAgeMs, nearEdge, sw.Elapsed.TotalMilliseconds);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[GeminiLocate] L1 小地图并行定位异常");
                return null;
            }
        });
    }

    public static async Task<MiniMapLocateResult?> AwaitSafelyAsync(
        Task<MiniMapLocateResult?>? task,
        int extraWaitBudgetMs,
        ILogger logger,
        CancellationToken ct)
    {
        if (task == null)
        {
            return null;
        }

        if (!task.IsCompleted && extraWaitBudgetMs > 0)
        {
            var delay = Task.Delay(extraWaitBudgetMs, ct);
            if (await Task.WhenAny(task, delay) == delay)
            {
                try
                {
                    await delay;
                }
                catch (OperationCanceledException)
                {
                    // 取消只结束宽限等待，下面仍需等定位任务退出。
                }
            }
        }

        if (!task.IsCompleted)
        {
            logger.LogDebug("[GeminiLocate] L1 小地图仍在收尾，同步等待其安全退出避免状态竞争");
        }

        return await task;
    }

    internal static double GetMaxLocalJumpImagePx(double navAgeMs)
        => Math.Clamp(120.0 + Math.Max(0.0, navAgeMs) * 0.02, 120.0, 240.0);

    internal static bool IsLocalMatchDisplacementPlausible(Point2f navImg, Point2f matchedImg, double navAgeMs)
    {
        var dx = matchedImg.X - navImg.X;
        var dy = matchedImg.Y - navImg.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        return double.IsFinite(dist) && dist <= GetMaxLocalJumpImagePx(navAgeMs);
    }

    private static bool IsPointWithinMapBounds(Point2f imgPos, Size mapSize)
    {
        return mapSize.Width > 0 && mapSize.Height > 0
            && imgPos.X > 0f && imgPos.Y > 0f
            && imgPos.X < mapSize.Width && imgPos.Y < mapSize.Height;
    }

    private static bool IsNearMapEdge(SceneBaseMap map, Point2f imgPos)
    {
        if (map.MapSize.Width <= 0 || map.MapSize.Height <= 0)
        {
            return false;
        }

        var marginX = map.MapSize.Width * EdgeMarginRatio;
        var marginY = map.MapSize.Height * EdgeMarginRatio;
        return imgPos.X < marginX
            || imgPos.X > map.MapSize.Width - marginX
            || imgPos.Y < marginY
            || imgPos.Y > map.MapSize.Height - marginY;
    }
}
