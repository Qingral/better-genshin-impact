using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Helpers.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

/// <summary>
/// 基米传送引擎（重构自 GeminiTeleport）：
/// 支持开图前小地图并行定位、耗时代价最短路规划、滚轮微调+滑块回退缩放、
/// 物理模型在线校准与避障跑道拖拽、局部区块 SIFT 合并匹配与智能二次选点确认。
/// </summary>
public sealed class TpTaskGemini
{
    private const double DisplayTpPointZoomLevel = 4.4;
    private const double MoonCanonDisplayTpPointZoomLevel = 3.6;
    private const double AlwaysVisibleTpPointZoomLevel = 6.0;
    private const int MoonCanonExtraBigMapRenderMs = 4600;
    private const string BigMapUiMissingMessage = "当前不在地图界面";

    private static readonly object SpecialListLock = new();
    private static readonly ConcurrentDictionary<string, Point2f> LearnedSwitchCenters = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, double[]> CalibratedTeyvatCountryPositions =
        new Dictionary<string, double[]>(StringComparer.Ordinal)
        {
            ["蒙德"] = [-876.53, 2277.53],
            ["璃月"] = [270.11, -665.78],
            ["稻妻"] = [-4400.35, -3050.01],
            ["须弥"] = [2876.45, -374.13],
            ["枫丹"] = [4514.59, 3630.81],
            ["纳塔"] = [8973.89, -1879.04],
            ["挪德卡莱"] = [9451.96, 1661.70],
            ["至冬"] = [6754.45, 9480.74],
        };

    private static readonly IReadOnlyDictionary<string, Point2f> IndependentMapSwitchCenters = new Dictionary<string, Point2f>(StringComparer.Ordinal)
    {
        [MapTypes.Enkanomiya.ToString()] = new Point2f(291.59f, 278.25f),
        [MapTypes.AncientSacredMountain.ToString()] = new Point2f(-151.04f, 309.03f),
        [MapTypes.SeaOfBygoneEras.ToString()] = new Point2f(4525.29f, 1548.03f),
        [MapTypes.TempleOfSpace.ToString()] = new Point2f(422.99f, -54.62f),
        [MapTypes.TheChasm.ToString()] = new Point2f(900.43f, 1018.18f),
        [MapTypes.MoonCanon.ToString()] = new Point2f(-2574.78f, -1565.36f)
    };

    private static IReadOnlyList<SpecialAdjacentTpPoint>? _userSpecialListCache;
    private static bool _userSpecialListLoaded;

    private readonly AllConfig _config;
    private readonly TpConfig _tpConfig;
    private readonly TpTaskGeminiConfig _settings;
    private readonly ILogger _logger;
    private readonly string _dataDirectory;
    private readonly CancellationToken _ct;
    private readonly Rect _captureRect;
    private readonly double _zoomOutMax1080PRatio;
    private readonly double _effectiveMapScaleFactor;
    private readonly string _mapMatchingMethod;
    private readonly GeminiDelayProfile _delays;
    private readonly CultureInfo _cultureInfo;
    private readonly IStringLocalizer _stringLocalizer;
    private readonly GeminiTeleportAssets _assets;
    private readonly SwitchAreaRegionAssets _switchAreaAssets;
    private readonly BlessingOfTheWelkinMoonTask _welkinTask;
    private readonly MapZoomExecutor _zoomExecutor;
    private readonly MapDragExecutor _dragExecutor;
    private readonly AreaSwitchExecutor _areaSwitchExecutor;
    private readonly TeleportConfirmExecutor _confirmExecutor;

    public TpTaskGemini(CancellationToken ct)
    {
        NavigationPositionCache.InvalidateIfRuntimeChanged(TaskContext.Instance().GameHandle);
        _config = TaskContext.Instance().Config;
        _tpConfig = _config.TpConfig;
        _settings = _config.TpTaskGeminiConfig.CreateNormalizedSnapshot();
        _delays = _settings.CreateDelayProfile();
        _logger = TaskControl.Logger;
        _dataDirectory = Global.Absolute("User/GeminiTeleport");
        _ct = ct;
        _captureRect = TaskContext.Instance().SystemInfo.ScaleMax1080PCaptureRect;
        _zoomOutMax1080PRatio = TaskContext.Instance().SystemInfo.ZoomOutMax1080PRatio;
        _effectiveMapScaleFactor = GeminiClickSafeZone.ResolveCalibratedMapScaleFactor(_tpConfig.MapScaleFactor);
        _mapMatchingMethod = _config.PathingConditionConfig.MapMatchingMethod;

        var param = new TpTaskParam();
        _cultureInfo = param.GameCultureInfo;
        _stringLocalizer = param.StringLocalizer;

        _assets = GeminiTeleportAssets.Get(_captureRect.Width, _captureRect.Height);
        _switchAreaAssets = SwitchAreaRegionAssets.Get(_captureRect.Width, _captureRect.Height);
        _welkinTask = new BlessingOfTheWelkinMoonTask();
        _zoomExecutor = new MapZoomExecutor(_tpConfig, _settings, _delays, _logger, _ct);
        _dragExecutor = new MapDragExecutor(_effectiveMapScaleFactor, _settings, _delays, _assets, _logger, _ct);
        _areaSwitchExecutor = new AreaSwitchExecutor(_delays, _assets, _switchAreaAssets, _cultureInfo, _stringLocalizer, _logger, _ct);
        _confirmExecutor = new TeleportConfirmExecutor(_config, _delays, _assets, _welkinTask, _logger, _ct);

        InputHub.Foreground.Mouse.LeftButtonUp();
    }

    public async Task TpToStatueOfTheSeven(bool requireLoadingScreen = false)
    {
        await CheckInBigMapUi();

        var country = _tpConfig.ReviveStatueOfTheSevenCountry;
        var area = _tpConfig.ReviveStatueOfTheSevenArea;
        var x = _tpConfig.ReviveStatueOfTheSevenPointX;
        var y = _tpConfig.ReviveStatueOfTheSevenPointY;
        var revivePoint = _tpConfig.ReviveStatueOfTheSeven ?? GetNearestGoddess(x, y);

        if (_tpConfig.IsReviveInNearestStatueOfTheSeven)
        {
            var center = GetBigMapCenterPoint(MapTypes.Teyvat.ToString());
            var nearest = GetNearestGoddess(center.X, center.Y);
            country = nearest.Country;
            area = nearest.Level1Area;
            x = nearest.X;
            y = nearest.Y;
            revivePoint = nearest;
        }

        _logger.LogInformation("将传送至 {Country} {Area} 七天神像", country, area);
        await Tp(x, y, MapTypes.Teyvat.ToString(), false, requireLoadingScreen);

        if (_tpConfig.ShouldMove || _tpConfig.IsReviveInNearestStatueOfTheSeven)
        {
            (x, y) = GetClosestPoint(revivePoint.TranX, revivePoint.TranY, x, y, 5.0);
            var waypoint = new WaypointForTrack(new Waypoint
            {
                X = x,
                Y = y,
                Type = WaypointType.Path.Code,
                MoveMode = MoveModeEnum.Walk.Code
            }, nameof(MapTypes.Teyvat), _mapMatchingMethod);
            await new PathExecutor(_ct).MoveTo(waypoint);
            InputHub.Foreground.SimulateAction(GIActions.Drop);
        }

        await TaskControl.Delay((int)(_tpConfig.HpRestoreDuration * 1000.0), _ct);
    }

    public async Task OpenBigMapUi(int retryCount = 3, string? mapName = null)
    {
        for (var i = 0; i < retryCount; i++)
        {
            try
            {
                InputHub.ReleaseAll();
                await PreciseDelayHelper.DelayAsync(5, _ct);
                await CheckInBigMapUiInternal(i, mapName);
                break;
            }
            catch (Exception ex) when (ex is NormalEndException or TaskCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (retryCount > 1)
                {
                    _logger.LogError("打开大地图失败，重试 {I} 次", i + 1);
                    _logger.LogDebug(ex, "打开大地图失败详情");
                    await _welkinTask.Start(_ct);
                }

                if (i + 1 >= retryCount)
                {
                    throw;
                }
            }
        }
    }

    public Task CheckInBigMapUi(int retryCount = 0, string? mapName = null)
    {
        return CheckInBigMapUiInternal(retryCount, mapName);
    }

    public async Task<(double, double)> Tp(
        double tpX,
        double tpY,
        string mapName = "Teyvat",
        bool force = false,
        bool requireLoadingScreen = false)
    {
        var lastWasTpPointNotActivate = false;
        for (var i = 0; i < 3; i++)
        {
            try
            {
                return await TpOnceAsync(tpX, tpY, mapName, force, i, requireLoadingScreen, lastWasTpPointNotActivate);
            }
            catch (TpPointNotActivate e)
            {
                lastWasTpPointNotActivate = true;
                await DismissNonMapOverlaySafelyAsync();
                _logger.LogWarning("{Msg} 重试（{Attempt}/3）", e.Message, i + 1);
            }
            catch (Exception ex) when (ex is NormalEndException or TaskCanceledException)
            {
                NavigationPositionCache.Invalidate();
                throw;
            }
            catch (Exception ex)
            {
                lastWasTpPointNotActivate = false;
                _logger.LogError("传送失败，重试 {Attempt}/3 次，原因：{Msg}", i + 1, ex.Message);
                _logger.LogDebug(ex, "传送失败异常详情");
                try
                {
                    InputHub.Foreground.Mouse.LeftButtonUp();
                    await new ReturnMainUiTask().Start(_ct);
                }
                finally
                {
                    NavigationPositionCache.Invalidate();
                }
            }
        }

        throw new InvalidOperationException("传送失败");
    }

    public async Task MoveMapTo(double x, double y, string mapName, double finalZoomLevel = 2.0)
    {
        var currentZoom = ReadCurrentZoomLevel();
        var center = GetBigMapCenterPoint(mapName);
        var targetZoom = Math.Clamp(finalZoomLevel, 1.0, 6.0);

        if (_settings.MapZoomEnabled && Math.Abs(currentZoom - targetZoom) > _tpConfig.PrecisionThreshold)
        {
            var effectiveZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            if (_effectiveMapScaleFactor * Math.Sqrt(Math.Pow(x - center.X, 2.0) + Math.Pow(y - center.Y, 2.0)) / effectiveZoom > 900.0
                && _settings.MaxZoomLevel > currentZoom + 0.2)
            {
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, _settings.MaxZoomLevel, ReadCurrentZoomLevel);
            }
        }

        var failedStarts = new List<Point2d>();
        var maxIter = Math.Max(8, _tpConfig.MaxIterations);
        var zeroMoveCount = 0;
        for (var iter = 0; iter < maxIter; iter++)
        {
            var effectiveZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            if (_effectiveMapScaleFactor * Math.Sqrt(Math.Pow(x - center.X, 2.0) + Math.Pow(y - center.Y, 2.0)) / effectiveZoom < 200.0)
            {
                break;
            }

            var outcome = await _dragExecutor.ExecuteDragStepAsync(
                iter,
                mapName,
                null,
                center,
                currentZoom,
                x - center.X,
                y - center.Y,
                failedStarts,
                LocateCenterForDrag,
                WaitMapStableOrTimeoutAsync);
            if (outcome.ZeroMoveDetected)
            {
                failedStarts.Add(outcome.Start1080P);
                if (++zeroMoveCount > 3)
                {
                    throw new Exception("多次拖动地图未生效，移动失败");
                }
            }
            else
            {
                zeroMoveCount = 0;
                center = outcome.NewCenter;
            }
        }

        if (_settings.MapZoomEnabled && Math.Abs(currentZoom - targetZoom) > _tpConfig.PrecisionThreshold)
        {
            await _zoomExecutor.AdjustZoomAsync(currentZoom, targetZoom, ReadCurrentZoomLevel);
        }
    }

    public async Task ClickMapPoint(double x, double y, string mapName)
    {
        await MoveMapTo(x, y, mapName);
        int width, height;
        using (var ra = TaskControl.CaptureToRectArea())
        {
            width = ra.Width;
            height = ra.Height;
        }

        await FastInputHelper.FastClickCaptureAsync(width, height, width / 2.0, height / 2.0, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);
    }

    public async Task MouseClickAndMove(int x1, int y1, int x2, int y2)
    {
        var opDelay = _delays.OperationStepDelayMs;
        _zoomExecutor.MoveTo1080P(x1, y1);
        await PreciseDelayHelper.DelayAsync(opDelay, _ct);
        try
        {
            InputHub.Foreground.Mouse.LeftButtonDown();
            await PreciseDelayHelper.DelayAsync(opDelay, _ct);
            _zoomExecutor.MoveTo1080P(x2, y2);
            await PreciseDelayHelper.DelayAsync(opDelay, _ct);
        }
        finally
        {
            InputHub.Foreground.Mouse.LeftButtonUp();
        }

        await PreciseDelayHelper.DelayAsync(opDelay, _ct);
        _zoomExecutor.MoveTo1080P(960.0, 540.0);
    }

    public async Task AdjustMapZoomLevel(double zoomLevel, double targetZoomLevel)
    {
        await _zoomExecutor.AdjustZoomAsync(zoomLevel, targetZoomLevel, ReadCurrentZoomLevel);
    }

    public Point2f GetPositionFromBigMap(string mapName) => GetBigMapCenterPoint(mapName);

    public Point2f? GetPositionFromBigMapNullable(string mapName)
    {
        try
        {
            return GetBigMapCenterPoint(mapName);
        }
        catch
        {
            return null;
        }
    }

    public Rect GetBigMapRect(string mapName) => GetBigMapRectInternal(mapName, null, double.NaN, out _);

    public Point2f GetBigMapCenterPoint(string mapName) => LocateBigMapCenter(mapName, null, 0.0);

    public List<GiTpPosition> GetNearestNTpPoints(double x, double y, string mapName, int n = 1)
    {
        if (n < 1)
        {
            throw new ArgumentException("The value of n must be greater than or equal to 1.", nameof(n));
        }

        return MapLazyAssets.Get().ScenesDic[mapName].Points
            .OrderBy(tp => Math.Pow(tp.X - x, 2.0) + Math.Pow(tp.Y - y, 2.0))
            .Take(n)
            .ToList();
    }

    public async Task<bool> SwitchRecentlyCountryMap(double x, double y, string? forceCountry = null)
    {
        await EnsureGroundLayerAsync();
        var curPos = GetPositionFromBigMapNullable(MapTypes.Teyvat.ToString());
        if (!curPos.HasValue)
        {
            for (var i = 0; i < 3 && !curPos.HasValue; i++)
            {
                await TaskControl.Delay(150, _ct);
                curPos = GetPositionFromBigMapNullable(MapTypes.Teyvat.ToString());
            }
        }

        var minDist = double.MaxValue;
        if (curPos is { } pos)
        {
            minDist = Math.Sqrt(Math.Pow(pos.X - x, 2.0) + Math.Pow(pos.Y - y, 2.0));
            if (minDist < 50.0)
            {
                return false;
            }
        }

        var bestCountry = "当前位置";
        foreach (var (countryName, coord) in GetCalibratedCountryPositions())
        {
            var dist = Math.Sqrt(Math.Pow(coord[0] - x, 2.0) + Math.Pow(coord[1] - y, 2.0));
            if (dist < minDist)
            {
                minDist = dist;
                bestCountry = countryName;
            }
        }

        if (bestCountry != "当前位置")
        {
            await SwitchArea(forceCountry ?? bestCountry);
            return true;
        }

        return false;
    }

    public async Task SwitchArea(string areaName)
    {
        await _areaSwitchExecutor.SwitchAreaAsync(areaName, ReadAreaSwitchZoomLevel, WaitMapStableOrTimeoutAsync);
    }

    public double GetBigMapZoomLevel(ImageRegion region)
    {
        if (region != null)
        {
            try
            {
                return -5.0 * GetBigMapScaleViaAssets(region) + 6.0;
            }
            catch
            {
                // Fallback below
            }
        }

        return ReadCurrentZoomLevel();
    }

    private async Task<(double, double)> TpOnceAsync(
        double tpX,
        double tpY,
        string mapName,
        bool force,
        int retryTimes,
        bool requireLoadingScreen,
        bool pullZoomForEdgeRecognition)
    {
        var nearestPoints = GetNearestNTpPoints(tpX, tpY, mapName, 2);
        var targetTp = nearestPoints[0];
        var x = force ? tpX : targetTp.X;
        var y = force ? tpY : targetTp.Y;
        var country = force ? null : targetTp.Country;
        var disBetweenTp = nearestPoints.Count >= 2
            ? Math.Sqrt(Math.Pow(nearestPoints[0].X - nearestPoints[1].X, 2.0) + Math.Pow(nearestPoints[0].Y - nearestPoints[1].Y, 2.0))
            : 10000.0;

        var probe = new TeleportProbeSession(_settings.DebugProbeMode, _logger, mapName);
        try
        {
            var singleClickMaxZoom = ComputeClickMaxZoom(mapName, targetTp.X, targetTp.Y, disBetweenTp, retryTimes, force ? null : targetTp.Type);
            var (canUseSecondarySelect, secondarySelectMaxZoom) = ComputeSecondarySelectOption(mapName, targetTp, force, retryTimes, singleClickMaxZoom);

            var isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            var isTempleOfSpace = string.Equals(mapName, nameof(MapTypes.TempleOfSpace), StringComparison.Ordinal);
            AreaSwitchResult? lastAreaSwitch = null;

            Task<MiniMapLocateResult?>? miniMapTask = null;
            var alreadyInBigMap = false;
            if (_settings.EnableParallelMiniMapLocate)
            {
                miniMapTask = MiniMapParallelLocator.TryStartBeforeOpenMap(_assets, mapName, _mapMatchingMethod, _logger, out alreadyInBigMap);
            }

            double currentZoom;
            (Rect ButtonRect, int CapWidth, int CapHeight)? pendingGroundSwitch;
            BottomRightAreaResult bottomRight;
            MiniMapLocateResult? miniResult;
            DynamicBigMapOcclusions? latestOcclusions;
            try
            {
                if (!alreadyInBigMap)
                {
                    if (retryTimes <= 0)
                    {
                        await OpenBigMapUi(1, mapName);
                    }
                    else
                    {
                        await OpenBigMapUiUntilAppearAsync(mapName);
                    }
                }

                (currentZoom, pendingGroundSwitch, bottomRight, latestOcclusions) = await ReadZoomAndDetectUndergroundAsync(mapName);
            }
            finally
            {
                miniResult = await MiniMapParallelLocator.AwaitSafelyAsync(miniMapTask, 120, _logger, _ct);
            }

            probe.SetInitialAreaInfo(bottomRight);
            probe.MarkBigMapReady();
            LogBottomRightAreaRead(bottomRight, mapName);

            var matchesTargetMap = bottomRight.Kind == BottomRightAreaKind.MatchedKnownArea
                && string.Equals(bottomRight.MapName, mapName, StringComparison.Ordinal);
            var willForceCrossMapSwitch = WillForceCrossMapSwitch(bottomRight, mapName);
            var returningToTeyvat = willForceCrossMapSwitch && isTeyvat;
            Point2f? areaPriorCenter = matchesTargetMap ? bottomRight.PriorCenter : null;
            var areaPriorRadius = matchesTargetMap ? bottomRight.PriorRadius : 0.0;
            var miniMapConflictsWithArea = false;
            void UpdateOcclusions(DynamicBigMapOcclusions? occlusions) => latestOcclusions = occlusions;

            if (willForceCrossMapSwitch)
            {
                miniResult = null;
                pendingGroundSwitch = null;
                latestOcclusions = null;
                _logger.LogInformation("[GeminiSwitch] 右下角地区 {RawArea}（{MatchedArea}），切换到 {TargetMap}",
                    bottomRight.RawText, bottomRight.AreaName, mapName);
            }
            else if (miniResult is not null && areaPriorCenter is Point2f areaCenter)
            {
                var crossDist = Distance(miniResult.GenshinPos, areaCenter);
                var crossLimit = Math.Max(areaPriorRadius * 1.5, 1800.0);
                if (crossDist > crossLimit)
                {
                    _logger.LogWarning(
                        "[GeminiLocate] L1 小地图坐标({Lx:0},{Ly:0})与右下角地区先验({Ax:0},{Ay:0})冲突(dist={Dist:0}>limit={Limit:0})，回退 L2 地区局部定位",
                        miniResult.GenshinPos.X, miniResult.GenshinPos.Y, areaCenter.X, areaCenter.Y, crossDist, crossLimit);
                    miniResult = null;
                    miniMapConflictsWithArea = true;
                }
            }

            if (!willForceCrossMapSwitch)
            {
                currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
            }

            Rect? verifiedBigMapRect = null;
            var centerTrustedForGeomClick = false;
            var currentMap = mapName;
            Point2f currentCenter;
            Point2f? knownPlayerWorldPos = null;

            async Task EnsureGroundLayerBeforeSiftOrDragAsync(double? clickMaxZoom = null)
            {
                if (pendingGroundSwitch is not { } pending)
                {
                    return;
                }

                currentZoom = await ExecutePendingGroundSwitchAsync(pending);
                pendingGroundSwitch = null;
                verifiedBigMapRect = null;
                latestOcclusions = null;
                if (clickMaxZoom is double maxZoom && _settings.MapZoomEnabled
                    && currentZoom > maxZoom + _tpConfig.PrecisionThreshold)
                {
                    currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, maxZoom, ReadCurrentZoomLevel, probe);
                }
            }

            if (willForceCrossMapSwitch)
            {
                if (returningToTeyvat)
                {
                    var hasNearest = TryFindNearestTeyvatCountry(x, y, out var countryName, out var nearestCenter, preferredCountry: country);
                    var areaToSwitch = hasNearest ? countryName : (country ?? "蒙德");
                    var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                        areaToSwitch, ReadAreaSwitchZoomLevel, WaitMapStableOrTimeoutAsync, probe, currentZoom, AreaSwitchKind.IndependentToTeyvat);
                    lastAreaSwitch = swRes;
                    currentZoom = swRes.ZoomAfter;

                    currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
                    if (hasNearest && CalibratedTeyvatCountryPositions.ContainsKey(countryName))
                    {
                        currentCenter = nearestCenter;
                        centerTrustedForGeomClick = true;
                    }
                    else
                    {
                        await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                        lastAreaSwitch = null;
                        (currentCenter, _, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                            mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                        centerTrustedForGeomClick = !isTempleOfSpace;
                    }

                    probe.SetPositionInfo("CrossMapReturnSwitch");
                }
                else
                {
                    var description = MapTypesExtensions.ParseFromName(mapName).GetDescription();
                    var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                        description, ReadAreaSwitchZoomLevel, WaitMapStableOrTimeoutAsync, probe, currentZoom, AreaSwitchKind.CrossToIndependentMap, resetIfAlreadySelected: false);
                    lastAreaSwitch = swRes;
                    currentZoom = await PullZoomForEdgeRecognitionAsync(swRes.ZoomAfter);

                    centerTrustedForGeomClick = IndependentMapSwitchCenters.TryGetValue(mapName, out var knownCenter);
                    if (centerTrustedForGeomClick || LearnedSwitchCenters.TryGetValue(mapName, out knownCenter))
                    {
                        currentCenter = knownCenter;
                        verifiedBigMapRect = null;
                        probe.SetPositionInfo("CrossMapSwitchFixedCenter");
                    }
                    else
                    {
                        await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                        lastAreaSwitch = null;
                        if (TryLocateNonTeyvatRectWithLearnedPrior(mapName, x, y, currentZoom, out var rectGenshin, out var source, UpdateOcclusions))
                        {
                            verifiedBigMapRect = rectGenshin;
                            currentCenter = new Point2f(rectGenshin.X + rectGenshin.Width / 2f, rectGenshin.Y + rectGenshin.Height / 2f);
                        }
                        else
                        {
                            (currentCenter, source, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                                mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                            LearnedSwitchCenters[mapName] = currentCenter;
                        }

                        centerTrustedForGeomClick = !isTempleOfSpace;
                        probe.SetPositionInfo(source);
                    }
                }
            }
            else if (miniResult != null && !alreadyInBigMap)
            {
                currentCenter = miniResult.GenshinPos;
                knownPlayerWorldPos = currentCenter;
                centerTrustedForGeomClick = !isTempleOfSpace;
                var l1Name = miniResult.UsedGlobalMatch ? "L1_ParallelMiniMap_Global" : "L1_ParallelMiniMap";
                probe.SetPositionInfo(l1Name, miniResult.ElapsedMs);
            }
            else
            {
                await EnsureGroundLayerBeforeSiftOrDragAsync();
                string source;
                (currentCenter, source, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                    mapName, x, y, currentZoom, areaPriorCenter, areaPriorRadius,
                    skipNavPrior: miniMapConflictsWithArea, updateOcclusions: UpdateOcclusions);
                if (!alreadyInBigMap && source != "L3_RecoverySwitch")
                {
                    knownPlayerWorldPos = currentCenter;
                }

                centerTrustedForGeomClick = !isTempleOfSpace;
                probe.SetPositionInfo(alreadyInBigMap ? $"OpenedInBigMap+{source}" : source, miniResult?.ElapsedMs);
            }

            probe.MarkLocated();

            var costParams = new CostModelParams(
                _settings.CostSwitchAreaMs,
                _settings.CostZoomSliderBaseMs,
                _settings.CostZoomWheelBaseMs,
                _settings.CostDragFixedMs,
                _settings.CostDragMsPer100Px,
                _settings.CostLocalLocateMs,
                _settings.EnableWheelZoom,
                _settings.WheelZoomMaxDelta,
                MapZoomExecutor.CurrentWheelZoomPerNotch,
                _delays,
                MapDragExecutor.GetEfficiencyRatio(mapName, currentZoom),
                _settings.CostSecondarySelectMs);
            var (winRect, dragBoundsRect) = _dragExecutor.GetCurrentWindowAndDragBounds();
            var countryPositions = GetCalibratedCountryPositions();
            var planInput = new PlanInput(
                currentMap,
                mapName,
                currentCenter,
                currentZoom,
                x,
                y,
                country,
                singleClickMaxZoom,
                _settings.MaxZoomLevel,
                _effectiveMapScaleFactor,
                _tpConfig.PrecisionThreshold,
                _settings.MapZoomEnabled,
                countryPositions,
                costParams,
                winRect,
                dragBoundsRect,
                _settings.AllowDragOutsideWindow,
                secondarySelectMaxZoom,
                canUseSecondarySelect,
                latestOcclusions,
                knownPlayerWorldPos,
                EstimateViewportKeyPoints: isTeyvat ? EstimateTeyvatViewportKeyPoints : null);
            var planned = TeleportPathPlanner.PlanBestRoute(planInput);
            var effectiveClickMaxZoom = planned.Chosen.UseSecondarySelect ? secondarySelectMaxZoom : singleClickMaxZoom;
            probe.SetPlanningInfo(planned);
            _logger.LogDebug("[GeminiPlan] 选中={Desc} 预估={Est:0}ms (候选数={Count})",
                planned.Chosen.Description, planned.Chosen.EstimatedMs, planned.Candidates.Count);

            if (!willForceCrossMapSwitch && planned.Chosen.SwitchAreaName is { } switchArea)
            {
                pendingGroundSwitch = null;
                verifiedBigMapRect = null;
                latestOcclusions = null;
                var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                    switchArea, ReadCurrentZoomLevel, WaitMapStableOrTimeoutAsync, probe, currentZoom, AreaSwitchKind.TeyvatSameMap);
                lastAreaSwitch = swRes;
                currentZoom = swRes.ZoomAfter;

                if (countryPositions.TryGetValue(switchArea, out var areaPos)
                    && CalibratedTeyvatCountryPositions.ContainsKey(switchArea)
                    && areaPos.Length >= 2)
                {
                    currentCenter = new Point2f((float)areaPos[0], (float)areaPos[1]);
                    centerTrustedForGeomClick = true;
                }
                else
                {
                    await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                    (currentCenter, _, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                        mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                    centerTrustedForGeomClick = !isTempleOfSpace;
                }
            }

            if (_settings.MapZoomEnabled && planned.Chosen.FirstTravelZoom is { } travelZoom
                && Math.Abs(currentZoom - travelZoom) > _tpConfig.PrecisionThreshold)
            {
                verifiedBigMapRect = null;
                latestOcclusions = null;
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, travelZoom, ReadCurrentZoomLevel, probe);
            }

            var isNoDragPlanned = planned.Chosen.Strategy is RouteStrategyKind.DirectClick or RouteStrategyKind.ZoomOnly
                || (lastAreaSwitch is { Kind: AreaSwitchKind.TeyvatSameMap } && planned.Chosen.DragSegments == 0);
            var canSkipDragLoop = isNoDragPlanned && IsPredictedPointSafelyClickable(
                x, y, mapName, currentCenter, currentZoom, effectiveClickMaxZoom, country,
                GeminiClickSafeZone.DirectClickScreenEdgeMargin, GeminiClickSafeZone.DirectClickUiDangerMargin);
            var forceFirstDrag = false;
            if (canSkipDragLoop && (!_settings.MapZoomEnabled || currentZoom <= effectiveClickMaxZoom + _tpConfig.PrecisionThreshold))
            {
                var (sx, sy) = verifiedBigMapRect is Rect initialRect
                    ? NormalizeClick1080(ConvertToGameRegionPosition(mapName, initialRect, x, y))
                    : GeminiClickSafeZone.PredictScreenPoint1080(
                        x, y, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom, mapName);
                if (latestOcclusions is null && BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(sx, sy)
                    && GeminiClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
                {
                    await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                }

                canSkipDragLoop = IsClickOcclusionClear1080((sx, sy), ref latestOcclusions);
                forceFirstDrag = !canSkipDragLoop && latestOcclusions is not null;
            }

            if (!canSkipDragLoop)
            {
                await EnsureGroundLayerBeforeSiftOrDragAsync();
                centerTrustedForGeomClick = false;
                verifiedBigMapRect = null;
                (currentCenter, currentZoom, verifiedBigMapRect, latestOcclusions) = await RunDragLoopAsync(
                    x, y, mapName, country, currentCenter, currentZoom, effectiveClickMaxZoom,
                    planned.Chosen.DragSegments, probe, lastAreaSwitch, latestOcclusions, forceFirstDrag);
                if (lastAreaSwitch is { Kind: AreaSwitchKind.CrossToIndependentMap or AreaSwitchKind.IndependentToTeyvat } crossSw
                    && Stopwatch.GetElapsedTime(crossSw.ClickDownTick).TotalMilliseconds < _delays.CrossMapDirectClickOrLocateReadyAfterClickMs)
                {
                    verifiedBigMapRect = null;
                    latestOcclusions = null;
                }
                else if (verifiedBigMapRect.HasValue)
                {
                    lastAreaSwitch = null;
                }
            }

            if (_settings.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
            {
                verifiedBigMapRect = null;
                latestOcclusions = null;
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, probe);
            }

            Rect bigMapRect = default;
            var usedGeometricClick = false;
            double geomX = 0, geomY = 0;
            var switchBeforeFinalVerify = lastAreaSwitch;
            await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
            lastAreaSwitch = null;

            for (var guard = 0; guard < 3; guard++)
            {
                if (verifiedBigMapRect is { } cachedRect && IsPointInBigMapWindow(mapName, cachedRect, x, y, country, ref latestOcclusions))
                {
                    bigMapRect = cachedRect;
                    _logger.LogDebug("[GeminiRect] source=\"reuse\" zoom={Z:0.00} ms=0", currentZoom);
                    break;
                }

                if (guard == 0 && verifiedBigMapRect is null && centerTrustedForGeomClick
                    && GeminiClickSafeZone.TryComputeGeometricClick(
                        x, y, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom,
                        mapName, _captureRect.Width, _captureRect.Height, _zoomOutMax1080PRatio, country,
                        out geomX, out geomY, latestOcclusions)
                    && (latestOcclusions is not null
                        || IsClickOcclusionClear1080(NormalizeClick1080((geomX, geomY)), ref latestOcclusions)))
                {
                    usedGeometricClick = true;
                    _logger.LogDebug("[GeminiRect] source=\"geom\" zoom={Z:0.00} ms=0", currentZoom);
                    break;
                }

                centerTrustedForGeomClick = false;
                if (guard > 0 && await EnsureBigMapOpenAsync(mapName, "终检纠偏"))
                {
                    latestOcclusions = null;
                    verifiedBigMapRect = null;
                    currentZoom = ReadCurrentZoomLevel();
                }

                await EnsureGroundLayerBeforeSiftOrDragAsync(effectiveClickMaxZoom);
                if (verifiedBigMapRect is Rect rectForCorrection)
                {
                    bigMapRect = rectForCorrection;
                }
                else
                {
                    try
                    {
                        bigMapRect = GetBigMapRectInternal(mapName, currentCenter, currentZoom, out latestOcclusions);
                    }
                    catch (RetryException ex) when (guard < 2 && ex.Message == BigMapUiMissingMessage)
                    {
                        latestOcclusions = null;
                        await EnsureBigMapOpenAsync(mapName, "终检Rect大地图丢失");
                        currentZoom = ReadCurrentZoomLevel();
                        continue;
                    }

                    if (IsPointInBigMapWindow(mapName, bigMapRect, x, y, country, ref latestOcclusions, captureIfMissing: false))
                    {
                        break;
                    }
                }

                verifiedBigMapRect = null;
                if (guard >= 2)
                {
                    _logger.LogWarning("点击前校验：传送点多次未能拖入可点击窗口");
                    throw new RetryException("传送点不在可点击窗口内，重新传送");
                }

                if (guard >= 1 && IsMapScreenTooDark(mapName, null, out var brightness))
                {
                    _logger.LogWarning("[GeminiGuard] 点击前地图过暗({B:0.0})，触发切区自救", brightness);
                    latestOcclusions = null;
                    var (jumpedCenter, zoomAfterJump) = await ForceJumpToTargetAreaAsync(x, y, mapName, probe, currentZoom, preferredCountry: country);
                    currentZoom = zoomAfterJump;
                    if (jumpedCenter.HasValue)
                    {
                        currentCenter = jumpedCenter.Value;
                    }

                    continue;
                }

                currentCenter = new Point2f(bigMapRect.X + bigMapRect.Width / 2f, bigMapRect.Y + bigMapRect.Height / 2f);
                currentZoom = ReadCurrentZoomLevel(DisplayTpPointZoomLevel, UpdateOcclusions);
                if (_settings.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
                {
                    latestOcclusions = null;
                    currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, probe);
                }

                try
                {
                    if (switchBeforeFinalVerify is not null)
                    {
                        await _areaSwitchExecutor.EnsureDragReadyAsync(switchBeforeFinalVerify);
                        switchBeforeFinalVerify = null;
                    }

                    var outcome = await _dragExecutor.ExecuteDragStepAsync(
                        100 + guard,
                        mapName,
                        country,
                        currentCenter,
                        currentZoom,
                        x - currentCenter.X,
                        y - currentCenter.Y,
                        Array.Empty<Point2d>(),
                        LocateCenterForDrag,
                        WaitMapStableOrTimeoutAsync,
                        probe,
                        new Point2f((float)x, (float)y),
                        canDeadReckon: false,
                        preferRectOnEnd: true,
                        currentOcclusions: latestOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));
                    latestOcclusions = outcome.Occlusions;
                    if (outcome.Succeeded)
                    {
                        currentCenter = outcome.NewCenter;
                        verifiedBigMapRect = outcome.VerifiedRect != default ? outcome.VerifiedRect : null;
                    }
                }
                catch (MapPositionNotRecognizedException ex)
                {
                    latestOcclusions = null;
                    _logger.LogDebug("[GeminiGuard] 点击前纠偏拖动识别异常，继续复核Rect: {Msg}", ex.Message);
                }
            }

            var (clickX, clickY) = usedGeometricClick
                ? (geomX, geomY)
                : ConvertToGameRegionPosition(mapName, bigMapRect, x, y);
            var latestRect = bigMapRect;
            var latestZoom = currentZoom;

            await _confirmExecutor.ClickPointAndConfirmAsync(
                clickX,
                clickY,
                requireLoadingScreen,
                isFallbackClickSafe: (fx, fy) =>
                {
                    DynamicBigMapOcclusions? curOcclusions = null;
                    return IsClickInSafeZone(fx, fy, country, ref curOcclusions, captureIfMissing: true);
                },
                probe,
                force ? null : targetTp,
                prioritizeRecomputeOnMiss: usedGeometricClick,
                recenterAndRecomputeClickAsync: async () =>
                {
                    try
                    {
                        if (!IsCurrentlyInBigMapUi())
                        {
                            return null;
                        }

                        await EnsureGroundLayerBeforeSiftOrDragAsync(effectiveClickMaxZoom);
                        if (latestRect == default)
                        {
                            var fallbackRect = GetBigMapRectInternal(mapName, currentCenter, latestZoom, out latestOcclusions);
                            latestRect = fallbackRect;
                            if (IsPointInBigMapWindow(mapName, fallbackRect, x, y, country, ref latestOcclusions, captureIfMissing: false))
                            {
                                _logger.LogDebug("[GeminiConfirm] 几何直点未命中，已回退局部Rect精定位补点");
                                return ConvertToGameRegionPosition(mapName, fallbackRect, x, y);
                            }

                            latestZoom = ReadCurrentZoomLevel(DisplayTpPointZoomLevel, UpdateOcclusions);
                        }

                        await _areaSwitchExecutor.EnsureDragReadyAsync(switchBeforeFinalVerify);
                        var recCenter = new Point2f(latestRect.X + latestRect.Width / 2f, latestRect.Y + latestRect.Height / 2f);
                        var failedStarts = new List<Point2d>();
                        Rect recRect = default;
                        for (var recAttempt = 0; recAttempt < 2; recAttempt++)
                        {
                            if (!IsCurrentlyInBigMapUi())
                            {
                                return null;
                            }

                            var outcome = await _dragExecutor.ExecuteDragStepAsync(
                                200 + recAttempt,
                                mapName,
                                country,
                                recCenter,
                                latestZoom,
                                x - recCenter.X,
                                y - recCenter.Y,
                                failedStarts,
                                LocateCenterForDrag,
                                WaitMapStableOrTimeoutAsync,
                                probe,
                                new Point2f((float)x, (float)y),
                                canDeadReckon: false,
                                preferRectOnEnd: true,
                                currentOcclusions: latestOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));
                            latestOcclusions = outcome.Occlusions;
                            recCenter = outcome.NewCenter;
                            if (outcome.Succeeded)
                            {
                                recRect = outcome.VerifiedRect;
                                break;
                            }

                            if (!outcome.ZeroMoveDetected || recAttempt != 0)
                            {
                                return null;
                            }

                            failedStarts.Add(outcome.Start1080P);
                        }

                        if (_settings.MapZoomEnabled && latestZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
                        {
                            latestOcclusions = null;
                            latestZoom = await _zoomExecutor.AdjustZoomAsync(latestZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, probe);
                            recRect = default;
                        }

                        if (recRect == default)
                        {
                            recRect = GetBigMapRectInternal(mapName, recCenter, latestZoom, out latestOcclusions);
                        }

                        if (!IsPointInBigMapWindow(mapName, recRect, x, y, country, ref latestOcclusions, captureIfMissing: false))
                        {
                            return null;
                        }

                        latestRect = recRect;
                        return ConvertToGameRegionPosition(mapName, recRect, x, y);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug("[GeminiConfirm] 边缘回中补点异常: {Msg}", ex.Message);
                        return null;
                    }
                });

            NavigationPositionCache.Invalidate();
            NavigationPositionCache.RecordTeleportSuccess(mapName, new Point2f((float)targetTp.TranX, (float)targetTp.TranY));
            probe.CompleteAndLog(true);
            return (x, y);
        }
        catch
        {
            probe.CompleteAndLog(false);
            throw;
        }

        async Task<double> PullZoomForEdgeRecognitionAsync(double zoom)
        {
            if (!pullZoomForEdgeRecognition)
            {
                return zoom;
            }

            if (await EnsureBigMapOpenAsync(mapName, "重试边缘拉远缩放"))
            {
                zoom = ReadCurrentZoomLevel();
            }

            if (Math.Abs(zoom - 5.5) > _tpConfig.PrecisionThreshold)
            {
                zoom = await _zoomExecutor.AdjustZoomAsync(zoom, 5.5, ReadCurrentZoomLevel, probe);
                await PreciseDelayHelper.DelayAsync(_delays.EdgeZoomSettleMs, _ct);
                if (!IsCurrentlyInBigMapUi())
                {
                    await EnsureBigMapOpenAsync(mapName, "边缘拉远缩放后大地图丢失");
                    zoom = ReadCurrentZoomLevel();
                }
            }

            return zoom;
        }
    }

    private async Task<(Point2f Center, double Zoom, Rect? VerifiedRect, DynamicBigMapOcclusions? Occlusions)> RunDragLoopAsync(
        double targetX,
        double targetY,
        string mapName,
        string? country,
        Point2f currentCenter,
        double currentZoom,
        double clickMaxZoom,
        int plannedDragSegments,
        TeleportProbeSession probe,
        AreaSwitchResult? lastAreaSwitch,
        DynamicBigMapOcclusions? currentOcclusions,
        bool forceFirstDrag)
    {
        var failedStarts = new List<Point2d>();
        var triedRecoveryAreas = new HashSet<string>(StringComparer.Ordinal);
        var isTeyvatMap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        var targetSegments = Math.Max(1, plannedDragSegments);
        var maxEffectiveDrags = Math.Clamp(targetSegments + 2, 4, 7);
        var maxIters = Math.Min(Math.Max(8, _tpConfig.MaxIterations), maxEffectiveDrags + 4);
        var effectiveDragCount = 0;
        var totalAnomalyCount = 0;
        var zeroMoveStreak = 0;
        var anomalyStreak = 0;
        var darkStreak = 0;
        var deadReckonStreak = 0;
        var zoomResyncedAfterScaleMismatch = false;
        Rect? verifiedRect = null;
        var finalTargetWorld = new Point2f((float)targetX, (float)targetY);
        void UpdateOcclusions(DynamicBigMapOcclusions? occlusions) => currentOcclusions = occlusions;
        bool IsTargetSafe() => IsPredictedPointSafelyClickable(
            targetX, targetY, mapName, currentCenter, currentZoom, clickMaxZoom, country,
            dynamicOcclusions: currentOcclusions, requireDynamicSnapshot: true);

        bool TryRelocateForRecovery(out bool targetSafe)
        {
            targetSafe = false;
            if (TryLocateCenterFull(mapName, UpdateOcclusions) is not Point2f center)
            {
                return false;
            }

            currentCenter = center;
            targetSafe = IsTargetSafe();
            return true;
        }

        async Task<bool> SwitchRecoveryAreaAsync()
        {
            var (jumpedCenter, jumpedZoom) = await ForceJumpToTargetAreaAsync(
                targetX, targetY, mapName, probe, currentZoom, preferredCountry: country, triedAreas: triedRecoveryAreas);
            currentOcclusions = null;
            currentZoom = jumpedZoom;

            var recoveryZoom = Math.Min(DisplayTpPointZoomLevel, _settings.MaxZoomLevel);
            if (isTeyvatMap && currentZoom < 3.8 && _settings.MapZoomEnabled
                && recoveryZoom > currentZoom + _tpConfig.PrecisionThreshold
                && EstimateTeyvatViewportKeyPoints(finalTargetWorld, currentZoom) is < BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints)
            {
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, recoveryZoom, ReadCurrentZoomLevel, probe);
            }

            if (jumpedCenter is not Point2f center)
            {
                return false;
            }

            currentCenter = TryLocateCenterLocal(mapName, center, 350.0, currentZoom, UpdateOcclusions) ?? center;
            return true;
        }

        for (var iter = 0; iter < maxIters; iter++)
        {
            var canEarlyStop = deadReckonStreak == 0 && (iter > 0 || !forceFirstDrag);
            if (canEarlyStop && IsTargetSafe())
            {
                break;
            }

            if (effectiveDragCount >= maxEffectiveDrags)
            {
                _logger.LogWarning("[GeminiDrag] 有效拖动已达计划上限({Count}/{Max})，退出循环交由终检Rect校验", effectiveDragCount, maxEffectiveDrags);
                break;
            }

            if (lastAreaSwitch.HasValue)
            {
                await _areaSwitchExecutor.EnsureDragReadyAsync(lastAreaSwitch);
                lastAreaSwitch = null;
            }

            if (currentOcclusions is null)
            {
                currentOcclusions = _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height);
                if (canEarlyStop && IsTargetSafe())
                {
                    break;
                }
            }

            verifiedRect = null;
            var effCurrentZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            var effClickZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, clickMaxZoom);
            var postZoomScale = _settings.MapZoomEnabled && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold && effClickZoom > 0.0
                ? Math.Max(1.0, effCurrentZoom / effClickZoom)
                : 1.0;
            var rawDx = _effectiveMapScaleFactor * (targetX - currentCenter.X) / effCurrentZoom;
            var rawDy = _effectiveMapScaleFactor * (targetY - currentCenter.Y) / effCurrentZoom;
            var rawDist1080 = Math.Sqrt(rawDx * rawDx + rawDy * rawDy);
            var needWorldDx = targetX - currentCenter.X;
            var needWorldDy = targetY - currentCenter.Y;

            if (rawDist1080 > 240.0)
            {
                var (realCapRect, dragBoundsRect) = _dragExecutor.GetCurrentWindowAndDragBounds();
                var (dragSlope, dragDeadzone) = MapDragExecutor.GetDragPhysics(mapName, currentZoom);
                var clampedSlope = Math.Clamp(dragSlope, 0.55, 1.15);
                var physProbeScale = (rawDist1080 / clampedSlope + dragDeadzone) / rawDist1080;
                var runwayProbe = DragRunwayPlanner.SelectBestDragRunway(
                    rawDx * physProbeScale,
                    rawDy * physProbeScale,
                    country,
                    iconCenters1080P: null,
                    failedStarts1080P: failedStarts,
                    realCaptureRect: realCapRect,
                    dragBoundsRect: dragBoundsRect,
                    zoomOutMax1080PRatio: _zoomOutMax1080PRatio,
                    dpiAmplify: 1.0,
                    allowRandomizeTopCandidates: false,
                    allowDragOutsideWindow: _settings.AllowDragOutsideWindow,
                    dynamicOcclusions: currentOcclusions,
                    useConservativeFallbackWhenNoOcclusions: true);
                var maxSingleRunwayPx = runwayProbe.Found ? runwayProbe.MaxAvailableRunwayPx1080 : 0.0;

                bool FitsSingleDrag(double targetPx, double factor = 1.0)
                    => maxSingleRunwayPx > 150.0
                       && (targetPx / clampedSlope + dragDeadzone) <= maxSingleRunwayPx * factor;

                double chosenOffset = 0.0;
                if (iter == 0)
                {
                    var comfortOffset = GeminiClickSafeZone.ComputeDragTargetOffset(
                        rawDx, rawDy, safeMarginPx: 165.0, country: country,
                        postZoomScale: postZoomScale, dynamicOcclusions: currentOcclusions);
                    var comfortNeed = Math.Max(120.0, rawDist1080 - comfortOffset);
                    chosenOffset = FitsSingleDrag(comfortNeed, 0.96)
                        ? comfortOffset
                        : GeminiClickSafeZone.ComputeDragTargetOffset(
                            rawDx, rawDy, safeMarginPx: 90.0, country: country,
                            postZoomScale: postZoomScale, dynamicOcclusions: currentOcclusions);
                }
                else if (!FitsSingleDrag(rawDist1080, 0.96))
                {
                    chosenOffset = GeminiClickSafeZone.ComputeDragTargetOffset(
                        rawDx, rawDy, safeMarginPx: 140.0, country: country,
                        postZoomScale: postZoomScale, dynamicOcclusions: currentOcclusions);
                }

                if (chosenOffset > 40.0 && rawDist1080 - chosenOffset >= 120.0)
                {
                    if (isTeyvatMap)
                    {
                        (chosenOffset, _) = TeleportPathPlanner.SelectDragLandingOffset(
                            currentCenter, targetX, targetY, currentZoom, rawDist1080, chosenOffset,
                            EstimateTeyvatViewportKeyPoints);
                    }

                    var ratio = (rawDist1080 - chosenOffset) / rawDist1080;
                    needWorldDx *= ratio;
                    needWorldDy *= ratio;
                }
            }

            try
            {
                var preferRectOnEnd = effectiveDragCount + 1 >= targetSegments || rawDist1080 < 1200.0;
                var canDeadReckon = deadReckonStreak == 0 && totalAnomalyCount == 0 && effectiveDragCount < targetSegments - 1;
                var outcome = await _dragExecutor.ExecuteDragStepAsync(
                    iter,
                    mapName,
                    country,
                    currentCenter,
                    currentZoom,
                    needWorldDx,
                    needWorldDy,
                    failedStarts,
                    LocateCenterForDrag,
                    WaitMapStableOrTimeoutAsync,
                    probe,
                    finalTargetWorld,
                    canDeadReckon,
                    preferRectOnEnd,
                    currentOcclusions);
                currentOcclusions = outcome.Occlusions;

                if (outcome.ZeroMoveDetected)
                {
                    if (outcome.NewCenter != currentCenter)
                    {
                        currentCenter = outcome.NewCenter;
                    }

                    failedStarts.Add(outcome.Start1080P);
                    if (++zeroMoveStreak > 3)
                    {
                        throw new RetryException("多次拖动地图未生效，重新传送");
                    }

                    continue;
                }

                zeroMoveStreak = 0;
                effectiveDragCount++;
                currentCenter = outcome.NewCenter;

                if (outcome.UsedDeadReckon)
                {
                    deadReckonStreak++;
                    continue;
                }

                deadReckonStreak = 0;
                anomalyStreak = 0;
                darkStreak = 0;

                if (!zoomResyncedAfterScaleMismatch
                    && outcome.Cosine >= 0.90
                    && outcome.ExpectedWorldDist >= 150.0
                    && (outcome.Ratio < 0.78 || outcome.Ratio > 1.28))
                {
                    zoomResyncedAfterScaleMismatch = true;
                    var liveZoom = ReadCurrentZoomLevel(currentZoom, UpdateOcclusions);
                    if (Math.Abs(liveZoom - currentZoom) > 0.15)
                    {
                        _logger.LogDebug(
                            "[GeminiDrag] 拖动比例异常(ratio={Ratio:0.00},cos={Cos:0.00})，校正缩放 {Old:0.00}->{New:0.00}",
                            outcome.Ratio, outcome.Cosine, currentZoom, liveZoom);
                        currentZoom = liveZoom;
                        effCurrentZoom = GeminiClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
                    }
                }

                if (outcome.VerifiedRect != default)
                {
                    var quickCenter = new Point2f(outcome.VerifiedRect.X + outcome.VerifiedRect.Width / 2f, outcome.VerifiedRect.Y + outcome.VerifiedRect.Height / 2f);
                    if (IsQuickRectSafelyClickableAfterPostZoom(mapName, outcome.VerifiedRect, quickCenter, targetX, targetY, currentZoom, clickMaxZoom, country, currentOcclusions))
                    {
                        currentCenter = quickCenter;
                        verifiedRect = outcome.VerifiedRect;
                        _logger.LogDebug("[GeminiDrag] 刹车定位兼得Rect命中可点击区，直接跳出并免重复精定位");
                        break;
                    }
                }
                else
                {
                    var remDx = _effectiveMapScaleFactor * (targetX - currentCenter.X) / effCurrentZoom;
                    var remDy = _effectiveMapScaleFactor * (targetY - currentCenter.Y) / effCurrentZoom;
                    var remDist = Math.Sqrt(remDx * remDx + remDy * remDy);
                    if ((outcome.Ratio < 0.48 && outcome.Cosine > 0.3) || (!isTeyvatMap && remDist < 980.0))
                    {
                        var quickRect = TryGetBigMapRectQuick(mapName, currentCenter, currentZoom, out currentOcclusions);
                        if (quickRect != default)
                        {
                            var quickCenter = new Point2f(quickRect.X + quickRect.Width / 2f, quickRect.Y + quickRect.Height / 2f);
                            if (outcome.Ratio < 0.48)
                            {
                                currentCenter = quickCenter;
                            }

                            if (IsQuickRectSafelyClickableAfterPostZoom(mapName, quickRect, quickCenter, targetX, targetY, currentZoom, clickMaxZoom, country, currentOcclusions))
                            {
                                currentCenter = quickCenter;
                                verifiedRect = quickRect;
                                _logger.LogDebug("[GeminiDrag] 边界视口直检命中可点击区，提前结束拖动(map={Map})", mapName);
                                break;
                            }
                        }
                    }
                }
            }
            catch (MapPositionNotRecognizedException ex)
            {
                currentOcclusions = null;
                anomalyStreak++;
                totalAnomalyCount++;
                deadReckonStreak = 0;
                _logger.LogDebug("[GeminiDrag] 拖动后识别异常(连续{Streak}/累计{Total}): {Msg}", anomalyStreak, totalAnomalyCount, ex.Message);
                if (totalAnomalyCount >= 3)
                {
                    throw new RetryException("多次拖动定位异常，重新传送");
                }

                if (!isTeyvatMap)
                {
                    var quickRect = TryGetBigMapRectQuick(mapName, currentCenter, currentZoom, out currentOcclusions);
                    if (quickRect != default)
                    {
                        var quickCenter = new Point2f(quickRect.X + quickRect.Width / 2f, quickRect.Y + quickRect.Height / 2f);
                        if (IsQuickRectSafelyClickableAfterPostZoom(mapName, quickRect, quickCenter, targetX, targetY, currentZoom, clickMaxZoom, country, currentOcclusions))
                        {
                            currentCenter = quickCenter;
                            verifiedRect = quickRect;
                            _logger.LogDebug("[GeminiDrag] 独立地图异常后 Rect 直检命中可点击区，跳出拖动循环");
                            break;
                        }
                    }
                }

                if (anomalyStreak == 1 && _settings.MapZoomEnabled && currentZoom < (isTeyvatMap ? 5.2 : 3.8))
                {
                    // 拉远视口，让周边地形进入画面补足定位特征。
                    var recoveryZoom = isTeyvatMap
                        ? Math.Min(currentZoom < 3.8 ? DisplayTpPointZoomLevel : 5.5, _settings.MaxZoomLevel)
                        : DisplayTpPointZoomLevel;
                    if (recoveryZoom > currentZoom + _tpConfig.PrecisionThreshold)
                    {
                        currentOcclusions = null;
                        currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, recoveryZoom, ReadCurrentZoomLevel, probe);
                        if (TryRelocateForRecovery(out var targetSafe))
                        {
                            if (targetSafe)
                            {
                                break;
                            }

                            anomalyStreak = 0;
                            continue;
                        }
                    }
                }

                var tooDark = IsMapScreenTooDark(mapName, null, out var brightness);
                if (tooDark || totalAnomalyCount == 2)
                {
                    if (tooDark && ++darkStreak > 1)
                    {
                        throw new RetryException("地图亮度过低，重新传送");
                    }

                    _logger.LogWarning(tooDark
                        ? $"[GeminiDrag] 识别异常且地图极暗({brightness:0.0})，触发切区恢复"
                        : $"[GeminiDrag] 累计第 {totalAnomalyCount} 次拖动识别异常，强制切区恢复");
                    if (!await SwitchRecoveryAreaAsync() && TryRelocateForRecovery(out var targetSafe) && targetSafe)
                    {
                        break;
                    }

                    anomalyStreak = 0;
                    continue;
                }

                if (TryRelocateForRecovery(out var recoveredTargetSafe))
                {
                    if (recoveredTargetSafe)
                    {
                        break;
                    }
                }
                else
                {
                    _logger.LogWarning("[GeminiDrag] 全图 Knn 匹配未命中，立即切区恢复至目标区域");
                    await SwitchRecoveryAreaAsync();
                }

                anomalyStreak = 0;
            }

            if (iter >= 2
                && !IsTargetSafe()
                && IsMapScreenTooDark(mapName, null, out var darkBrightness))
            {
                if (++darkStreak > 1)
                {
                    throw new RetryException("地图亮度过低，重新传送");
                }

                _logger.LogWarning("[GeminiDrag] 多段拖动后仍处极暗区域({B:0.0})，触发切区恢复", darkBrightness);
                if (!await SwitchRecoveryAreaAsync())
                {
                    (currentCenter, _, currentZoom) = await LocateInitialBigMapCenterWithRecoveryAsync(
                        mapName, targetX, targetY, currentZoom, updateOcclusions: UpdateOcclusions);
                }
            }
        }

        return (currentCenter, currentZoom, verifiedRect, currentOcclusions);
    }

    private bool IsMapScreenTooDark(string mapName, double? customThreshold, out double brightness)
    {
        brightness = 255.0;
        try
        {
            using var ra = TaskControl.CaptureToRectArea();
            var mean = Cv2.Mean(ra.SrcMat);
            brightness = 0.114 * mean.Val0 + 0.587 * mean.Val1 + 0.299 * mean.Val2;
            var isDarkMap = string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal)
                || string.Equals(mapName, MapTypes.Enkanomiya.ToString(), StringComparison.Ordinal);
            var threshold = customThreshold ?? (isDarkMap ? 24.0 : 36.0);
            return brightness < threshold;
        }
        catch
        {
            return false;
        }
    }

    private bool IsQuickRectSafelyClickableAfterPostZoom(
        string mapName,
        Rect quickRect,
        Point2f quickCenter,
        double targetX,
        double targetY,
        double currentZoom,
        double clickMaxZoom,
        string? country,
        DynamicBigMapOcclusions? currentOcclusions)
    {
        if (!quickRect.Contains(targetX, targetY))
        {
            return false;
        }

        var (clickX, clickY) = ConvertToGameRegionPosition(mapName, quickRect, targetX, targetY);
        if (!GeminiClickSafeZone.IsSafelyClickable(clickX, clickY, _zoomOutMax1080PRatio, GeminiClickSafeZone.DragEarlyStopScreenEdgeMargin, GeminiClickSafeZone.DragEarlyStopUiDangerMargin, country))
        {
            return false;
        }

        if (!IsClickOcclusionClear1080(NormalizeClick1080((clickX, clickY)), ref currentOcclusions, captureIfMissing: false))
        {
            return false;
        }

        if (_settings.MapZoomEnabled && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold)
        {
            return IsPredictedPointSafelyClickable(targetX, targetY, mapName, quickCenter, currentZoom, clickMaxZoom, country,
                dynamicOcclusions: currentOcclusions, requireDynamicSnapshot: true);
        }

        return true;
    }

    private bool IsPredictedPointSafelyClickable(
        double targetX,
        double targetY,
        string mapName,
        Point2f currentCenter,
        double currentZoom,
        double clickMaxZoom,
        string? country,
        double? screenEdgeMargin = null,
        double? uiDangerMargin = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null,
        bool requireDynamicSnapshot = false)
    {
        var effCur = GeminiClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
        var effClick = GeminiClickSafeZone.GetEffectiveZoom(mapName, clickMaxZoom);
        if (effCur <= 0.0 || !double.IsFinite(effCur))
        {
            return false;
        }

        var postScale = _settings.MapZoomEnabled && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold && effClick > 0.0
            ? Math.Max(1.0, effCur / effClick)
            : 1.0;
        var (predX, predY) = GeminiClickSafeZone.PredictScreenPoint1080(targetX, targetY, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom, mapName);
        var clickX = 960.0 + (predX - 960.0) * postScale;
        var clickY = 540.0 + (predY - 540.0) * postScale;
        return GeminiClickSafeZone.IsSafelyClickable(
            clickX,
            clickY,
            1.0,
            screenEdgeMargin ?? GeminiClickSafeZone.DragEarlyStopScreenEdgeMargin,
            uiDangerMargin ?? GeminiClickSafeZone.DragEarlyStopUiDangerMargin,
            country)
            && (!requireDynamicSnapshot || IsClickOcclusionClear1080((clickX, clickY), ref dynamicOcclusions, captureIfMissing: false));
    }

    private bool TryLocateNonTeyvatRectWithLearnedPrior(
        string mapName,
        double targetX,
        double targetY,
        double currentZoom,
        out Rect rectGenshin,
        out string source,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        rectGenshin = default;
        source = string.Empty;
        try
        {
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return false;
            }

            updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            if (MapManager.GetMap(mapName, _mapMatchingMethod) is not SceneBaseMap scene)
            {
                return false;
            }

            Rect rect = default;
            if (LearnedSwitchCenters.TryGetValue(mapName, out var learned))
            {
                rect = BigMapRegionMatcher.TryNonTeyvatLocalRect(scene, ra.CacheGreyMat, learned, 450.0, currentZoom);
                if (rect != default) source = "L2_BigMapLocal_LearnedSwitch";
            }

            if (rect == default)
            {
                rect = BigMapRegionMatcher.TryNonTeyvatLocalRect(scene, ra.CacheGreyMat, new Point2f((float)targetX, (float)targetY), 500.0, currentZoom);
                if (rect != default) source = "L2_BigMapLocal_Target";
            }

            if (rect == default)
            {
                rect = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(scene, ra.CacheGreyMat);
                if (rect != default) source = "L3_BigMapFullRect";
            }

            if (rect == default && scene is SeaOfBygoneErasMap)
            {
                rect = scene.GetBigMapRect(ra.CacheGreyMat);
                if (rect != default) source = "L3_SeaOfBygoneErasNative";
            }

            if (rect == default)
            {
                return false;
            }

            if ((source is "L3_BigMapFullRect" or "L3_SeaOfBygoneErasNative")
                && !ValidateFullBigMapRect(rect, mapName, scene, ra.Width, ra.Height, currentZoom, priorCenter: null, maxCenterDistGenshin: null))
            {
                return false;
            }

            if (scene.ConvertImageCoordinatesToGenshinMapCoordinates(rect) is { Width: > 0, Height: > 0 } converted)
            {
                rectGenshin = converted;
                LearnedSwitchCenters[mapName] = new Point2f(converted.X + converted.Width / 2f, converted.Y + converted.Height / 2f);
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private void LogBottomRightAreaRead(BottomRightAreaResult area, string targetMap)
    {
        if (area.OcrPath == "SkipCulture")
        {
            return;
        }

        var level = _settings.DebugProbeMode
            ? Microsoft.Extensions.Logging.LogLevel.Information
            : Microsoft.Extensions.Logging.LogLevel.Debug;
        if (area.Kind == BottomRightAreaKind.MatchedKnownArea)
        {
            var priorText = area.PriorCenter is Point2f c ? $"({c.X:0},{c.Y:0},r={area.PriorRadius:0})" : "-";
            _logger.Log(
                level,
                "[GeminiArea] OCR原始={Raw} -> 地区={Area} 地图={Map} 目标={TargetMap} 匹配={Mode} 通道={Path} 先验={Prior} 耗时={Ms:0}ms",
                area.RawText ?? string.Empty,
                area.AreaName,
                area.MapName,
                targetMap,
                area.MatchMode ?? "-",
                area.OcrPath ?? "-",
                priorText,
                area.ElapsedMs);
        }
        else
        {
            _logger.Log(
                level,
                "[GeminiArea] OCR原始={Raw} -> 状态={Kind} 地区={Area} 目标={TargetMap} 匹配={Mode} 通道={Path} 耗时={Ms:0}ms",
                area.RawText ?? string.Empty,
                area.Kind,
                area.AreaName ?? "-",
                targetMap,
                area.MatchMode ?? "-",
                area.OcrPath ?? "-",
                area.ElapsedMs);
        }
    }

    private async Task<(Point2f Center, string Source, double ZoomAfter)> LocateInitialBigMapCenterWithRecoveryAsync(
        string mapName,
        double targetX,
        double targetY,
        double currentZoom,
        Point2f? areaPriorCenter = null,
        double areaPriorRadius = 0.0,
        bool skipNavPrior = false,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        if (TryLocateStandard(currentZoom) is { } located)
        {
            return (located.Center, located.Source, currentZoom);
        }

        var zoomNow = currentZoom;
        if (await EnsureBigMapOpenAsync(mapName, "初始定位失败自救"))
        {
            updateOcclusions?.Invoke(null);
            zoomNow = ReadCurrentZoomLevel();
            if (TryLocateStandard(zoomNow) is { } located2)
            {
                return (located2.Center, located2.Source, zoomNow);
            }
        }

        var displayZoom = GetDisplayTpPointZoomLevel(mapName);
        if (Math.Abs(zoomNow - displayZoom) > 0.3 && IsCurrentlyInBigMapUi())
        {
            updateOcclusions?.Invoke(null);
            zoomNow = await _zoomExecutor.AdjustZoomAsync(zoomNow, displayZoom, ReadCurrentZoomLevel);
            await PreciseDelayHelper.DelayAsync(140, _ct);
            if (IsCurrentlyInBigMapUi() && TryLocateCenterFull(mapName, updateOcclusions) is { } fullCenter)
            {
                return (fullCenter, "L3_RecoveryZoom", zoomNow);
            }
        }

        if (await EnsureBigMapOpenAsync(mapName, "强制切区自救"))
        {
            updateOcclusions?.Invoke(null);
            zoomNow = ReadCurrentZoomLevel();
            if (TryLocateStandard(zoomNow) is { } located3)
            {
                return (located3.Center, located3.Source, zoomNow);
            }
        }

        updateOcclusions?.Invoke(null);
        var (jumpedCenter, zoomAfter) = await ForceJumpToTargetAreaAsync(targetX, targetY, mapName, null, zoomNow);
        Point2f? refined = jumpedCenter.HasValue ? TryLocateCenterLocal(mapName, jumpedCenter.Value, 350.0, zoomAfter, updateOcclusions) : null;
        if ((refined ?? TryLocateCenterFull(mapName, updateOcclusions) ?? jumpedCenter) is { } recovered)
        {
            return (recovered, "L3_RecoverySwitch", zoomAfter);
        }

        throw new MapPositionNotRecognizedException("大地图初始位置定位与脱困均失败");

        (Point2f Center, string Source)? TryLocateStandard(double zoomForLocal)
        {
            var map = MapManager.GetMap(mapName, _mapMatchingMethod);
            if (!skipNavPrior
                && NavigationPositionCache.TryGetNavImagePrior(5000.0, out var imagePos, out _)
                && map is SceneBaseMap scene
                && scene.ConvertImageCoordinatesToGenshinMapCoordinates(imagePos) is { } navGenshin
                && TryLocateCenterLocal(mapName, navGenshin, 250.0, zoomForLocal, updateOcclusions) is { } navLocal)
            {
                return (navLocal, "L2_BigMapLocal_NavPrior");
            }

            if (areaPriorCenter is Point2f areaCenter
                && TryLocateCenterLocal(mapName, areaCenter, areaPriorRadius, zoomForLocal, updateOcclusions) is { } areaLocal)
            {
                return (areaLocal, "L2_BigMapLocal_AreaPrior");
            }

            if (NavigationPositionCache.TryGetLastLandingGenshinPrior(mapName, out var lastLanding)
                && TryLocateCenterLocal(mapName, lastLanding, 1200.0, zoomForLocal, updateOcclusions) is { } landingLocal)
            {
                return (landingLocal, "L2_BigMapLocal_LastLanding");
            }

            if (TryLocateCenterLocal(mapName, new Point2f((float)targetX, (float)targetY), 500.0, zoomForLocal, updateOcclusions) is { } targetLocal)
            {
                return (targetLocal, "L2_BigMapLocal_Target");
            }

            if (TryLocateCenterFull(mapName, updateOcclusions) is { } fullPos)
            {
                return (fullPos, "L3_BigMapFull");
            }

            return null;
        }
    }

    private DragLocateResult LocateCenterForDrag(
        string mapName,
        Point2f priorCenter,
        double priorRadius,
        double currentZoom,
        double strictOneNnMaxDist,
        bool allowDeadReckon,
        bool preferRect)
    {
        return TryLocateBigMapCenterCore(mapName, priorCenter, priorRadius, currentZoom, strictOneNnMaxDist, allowDeadReckon, preferRect, false);
    }

    private Point2f LocateBigMapCenter(string mapName, Point2f? priorCenter, double priorRadius, double currentZoom = DisplayTpPointZoomLevel)
    {
        return TryLocateBigMapCenterCore(mapName, priorCenter, priorRadius, currentZoom, null, false, false, true).Center;
    }

    private DragLocateResult TryLocateBigMapCenterCore(
        string mapName,
        Point2f? priorCenter,
        double priorRadius,
        double currentZoom,
        double? strictOneNnMaxDist,
        bool allowDeadReckon,
        bool preferRect,
        bool throwIfNotFound)
    {
        Point2f p = default;
        DynamicBigMapOcclusions? occlusions = null;
        var seenBigMap = false;
        var isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);

        for (var i = 0; i < 2; i++)
        {
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            occlusions = null;
            if (!scaleBtn.IsExist())
            {
                if (i + 1 < 2) Thread.Sleep(40);
                continue;
            }

            seenBigMap = true;
            occlusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
            try
            {
                var map = MapManager.GetMap(mapName, _mapMatchingMethod);
                if (priorCenter is { } prior && priorRadius > 0.0 && map is SceneBaseMap scene)
                {
                    if (preferRect)
                    {
                        var rectRadius = Math.Max(priorRadius, 600.0);
                        var rawRect = isTeyvat
                            ? BigMapRegionMatcher.GetBigMapRectInRange(scene, ra.CacheGreyMat, prior, rectRadius, currentZoom)
                            : BigMapRegionMatcher.TryNonTeyvatLocalRect(scene, ra.CacheGreyMat, prior, rectRadius, currentZoom);
                        if (rawRect != default)
                        {
                            var scale = isTeyvat ? 8 : 1;
                            var scaledRect = isTeyvat ? new Rect(rawRect.X * scale, rawRect.Y * scale, rawRect.Width * scale, rawRect.Height * scale) : rawRect;
                            if (scene.ConvertImageCoordinatesToGenshinMapCoordinates(scaledRect) is { Width: > 0, Height: > 0 } genshinRect)
                            {
                                var rectCenter = new Point2f(genshinRect.X + genshinRect.Width / 2f, genshinRect.Y + genshinRect.Height / 2f);
                                if (Distance(rectCenter, prior) <= rectRadius * 1.25)
                                {
                                    return new DragLocateResult(true, rectCenter, false, genshinRect, occlusions);
                                }
                            }
                        }
                    }

                    if (isTeyvat)
                    {
                        var pos256 = BigMapRegionMatcher.GetBigMapPositionInRange(scene, ra.CacheGreyMat, prior, priorRadius, currentZoom, true, out var usedOneNn);
                        if (!pos256.IsEmpty())
                        {
                            var genshinOpt = ToGenshinFrom256(scene, pos256);
                            var maxDist = usedOneNn && strictOneNnMaxDist.HasValue ? Math.Min(priorRadius, strictOneNnMaxDist.Value) : priorRadius;
                            if (genshinOpt is { } g && Distance(g, prior) <= maxDist)
                            {
                                p = pos256;
                            }
                        }
                    }
                    else
                    {
                        p = BigMapRegionMatcher.TryNonTeyvatLocalPosition(scene, ra.CacheGreyMat, prior, priorRadius, currentZoom);
                    }
                }

                if (p.IsEmpty() && !allowDeadReckon && i == 1)
                {
                    if (map is SceneBaseMap sceneFull)
                    {
                        p = isTeyvat
                            ? BigMapRegionMatcher.TryTeyvatFullKnnPosition(sceneFull, ra.CacheGreyMat)
                            : BigMapRegionMatcher.TryNonTeyvatFullKnnPosition(sceneFull, ra.CacheGreyMat);
                    }

                    if (p.IsEmpty() && ((!isTeyvat && !priorCenter.HasValue) || map is SeaOfBygoneErasMap))
                    {
                        p = map.GetBigMapPosition(ra.CacheGreyMat);
                    }
                }
            }
            catch (Exception ex)
            {
                if (throwIfNotFound)
                {
                    throw new MapPositionNotRecognizedException("大地图特征点匹配异常：" + ex.Message, ex);
                }

                return new DragLocateResult(false, default, false, Occlusions: occlusions);
            }

            if (!p.IsEmpty())
            {
                break;
            }

            if (i + 1 < 2)
            {
                Thread.Sleep(40);
            }
        }

        if (!seenBigMap)
        {
            throw new InvalidOperationException(BigMapUiMissingMessage);
        }

        if (p.IsEmpty())
        {
            if (allowDeadReckon && priorCenter is { } prior)
            {
                return new DragLocateResult(true, prior, true, Occlusions: occlusions);
            }

            if (throwIfNotFound)
            {
                throw new MapPositionNotRecognizedException("大地图特征点匹配识别位置失败");
            }

            return new DragLocateResult(false, default, false, Occlusions: occlusions);
        }

        var sceneMap = MapManager.GetMap(mapName, _mapMatchingMethod);
        if (isTeyvat)
        {
            p = new Point2f(p.X * 8f, p.Y * 8f);
        }

        var converted = sceneMap.ConvertImageCoordinatesToGenshinMapCoordinates(p);
        if (!converted.HasValue)
        {
            if (throwIfNotFound)
            {
                throw new MapPositionNotRecognizedException("大地图特征点坐标转换失败");
            }

            return new DragLocateResult(false, default, false, Occlusions: occlusions);
        }

        return new DragLocateResult(true, converted.Value, false, Occlusions: occlusions);
    }

    private Point2f? TryLocateCenterLocal(
        string mapName,
        Point2f centerGenshin,
        double radiusGenshin,
        double currentZoom = DisplayTpPointZoomLevel,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        try
        {
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                updateOcclusions?.Invoke(null);
                return null;
            }

            updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            if (MapManager.GetMap(mapName, _mapMatchingMethod) is not SceneBaseMap scene)
            {
                return null;
            }

            var clampedZoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
            var fetchRadius = scene is MoonCanonMap
                ? 480.0 * GeminiClickSafeZone.GetEffectiveZoom(MapTypes.MoonCanon.ToString(), clampedZoom)
                : 450.0 * clampedZoom;
            var acceptRadius = Math.Max(radiusGenshin, fetchRadius) * 1.15;

            if (string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
            {
                var pos256 = BigMapRegionMatcher.GetBigMapPositionInRange(scene, ra.CacheGreyMat, centerGenshin, radiusGenshin, currentZoom);
                if (ToGenshinFrom256(scene, pos256) is { } g && Distance(g, centerGenshin) <= acceptRadius)
                {
                    return g;
                }

                return null;
            }

            var pos = BigMapRegionMatcher.TryNonTeyvatLocalPosition(scene, ra.CacheGreyMat, centerGenshin, radiusGenshin, currentZoom);
            if (pos.IsEmpty())
            {
                return null;
            }

            if (scene.ConvertImageCoordinatesToGenshinMapCoordinates(pos) is { } converted && Distance(converted, centerGenshin) <= acceptRadius)
            {
                return converted;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private Point2f? TryLocateCenterFull(string mapName, Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        try
        {
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                updateOcclusions?.Invoke(null);
                return null;
            }

            updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            var map = MapManager.GetMap(mapName, _mapMatchingMethod);
            var isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            Point2f p = default;
            if (map is SceneBaseMap scene)
            {
                p = isTeyvat
                    ? BigMapRegionMatcher.TryTeyvatFullKnnPosition(scene, ra.CacheGreyMat)
                    : BigMapRegionMatcher.TryNonTeyvatFullKnnPosition(scene, ra.CacheGreyMat);
            }

            if (p.IsEmpty() && !isTeyvat && map is SeaOfBygoneErasMap)
            {
                p = map.GetBigMapPosition(ra.CacheGreyMat);
            }

            if (p.IsEmpty())
            {
                return null;
            }

            if (isTeyvat)
            {
                p = new Point2f(p.X * 8f, p.Y * 8f);
            }

            return map.ConvertImageCoordinatesToGenshinMapCoordinates(p);
        }
        catch
        {
            return null;
        }
    }

    private Rect TryGetBigMapRectQuick(string mapName, Point2f? priorCenter, double currentZoom, out DynamicBigMapOcclusions? occlusions)
    {
        occlusions = null;
        try
        {
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return default;
            }

            occlusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
            var isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            var map = MapManager.GetMap(mapName, _mapMatchingMethod);
            var scene = map as SceneBaseMap;
            Rect rect = default;

            if (priorCenter is { } prior && scene != null)
            {
                rect = isTeyvat
                    ? BigMapRegionMatcher.GetBigMapRectInRange(scene, ra.CacheGreyMat, prior, 600.0, currentZoom)
                    : BigMapRegionMatcher.TryNonTeyvatLocalRect(scene, ra.CacheGreyMat, prior, 600.0, currentZoom);
            }

            if (rect == default)
            {
                if (!isTeyvat && scene != null)
                {
                    rect = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(scene, ra.CacheGreyMat);
                }

                if (rect == default)
                {
                    rect = map.GetBigMapRect(ra.CacheGreyMat);
                }

                double? maxDist = priorCenter.HasValue ? GetFullRectMaxCenterDistance(isTeyvat, ra.Width, currentZoom) : null;
                if (!ValidateFullBigMapRect(rect, mapName, scene, ra.Width, ra.Height, currentZoom, priorCenter, maxDist))
                {
                    return default;
                }
            }

            if (isTeyvat)
            {
                rect = new Rect(rect.X * 8, rect.Y * 8, rect.Width * 8, rect.Height * 8);
            }

            return map.ConvertImageCoordinatesToGenshinMapCoordinates(rect) is { Width: > 0, Height: > 0 } converted
                ? converted
                : default;
        }
        catch
        {
            return default;
        }
    }

    private bool ValidateFullBigMapRect(
        Rect rawRect,
        string mapName,
        SceneBaseMap? scene,
        int captureWidth,
        int captureHeight,
        double zoomForCheck,
        Point2f? priorCenter,
        double? maxCenterDistGenshin)
    {
        return scene != null && BigMapRegionMatcher.IsBigMapRectPlausible(
            rawRect,
            string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal),
            captureWidth,
            captureHeight,
            _zoomOutMax1080PRatio,
            zoomForCheck,
            _effectiveMapScaleFactor,
            scene,
            priorCenter,
            maxCenterDistGenshin.GetValueOrDefault());
    }

    private double GetFullRectMaxCenterDistance(bool isTeyvat, int captureWidth, double zoom)
    {
        var widthGenshin = isTeyvat && double.IsFinite(zoom) && zoom > 0.0 && _effectiveMapScaleFactor > 0.0
            ? captureWidth / _zoomOutMax1080PRatio * zoom / _effectiveMapScaleFactor
            : 2000.0;
        return Math.Max(2400.0, widthGenshin * 1.5);
    }

    private Rect GetBigMapRectInternal(string mapName, Point2f? priorCenter, double currentZoom, out DynamicBigMapOcclusions? occlusions)
    {
        Rect rect = default;
        DynamicBigMapOcclusions? latestOcclusions = null;
        var layerSwitchedOnce = false;
        var zoomChangedForRecover = false;
        var savedZoomLevel = 0.0;
        var isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);

        NewRetry.Do(() =>
        {
            using var ra = TaskControl.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                latestOcclusions = null;
                throw new RetryException(BigMapUiMissingMessage);
            }

            latestOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
            var usedLocal = false;
            var zoomUsed = currentZoom;
            try
            {
                var map = MapManager.GetMap(mapName, _mapMatchingMethod);
                var scene = map as SceneBaseMap;
                if (!zoomChangedForRecover && priorCenter is { } prior && scene != null)
                {
                    rect = isTeyvat
                        ? BigMapRegionMatcher.GetBigMapRectInRange(scene, ra.CacheGreyMat, prior, 600.0, currentZoom)
                        : BigMapRegionMatcher.TryNonTeyvatLocalRect(scene, ra.CacheGreyMat, prior, 600.0, currentZoom);
                    usedLocal = rect != default;
                }

                if (rect == default && !isTeyvat && scene != null)
                {
                    rect = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(scene, ra.CacheGreyMat);
                }

                if (rect == default)
                {
                    rect = map.GetBigMapRect(ra.CacheGreyMat);
                }

                if (!usedLocal && rect != default)
                {
                    if (zoomChangedForRecover || !double.IsFinite(currentZoom))
                    {
                        zoomUsed = TryGetBigMapZoomLevel(ra) ?? currentZoom;
                    }

                    double? maxDist = !zoomChangedForRecover && priorCenter.HasValue
                        ? GetFullRectMaxCenterDistance(isTeyvat, ra.Width, zoomUsed)
                        : null;
                    if (!ValidateFullBigMapRect(rect, mapName, scene, ra.Width, ra.Height, zoomUsed, priorCenter, maxDist))
                    {
                        _logger.LogDebug("[GeminiRect] 拦截异常全图Rect(zoom={Z:0.00})，转入恢复流程", zoomUsed);
                        rect = default;
                    }
                }
            }
            catch
            {
                rect = default;
            }

            if (rect != default)
            {
                _logger.LogDebug("[GeminiRect] source={Src} zoom={Z:0.00}", usedLocal ? "local" : "full", zoomUsed);
                return;
            }

            if (!layerSwitchedOnce)
            {
                using var raLayer = TaskControl.CaptureToRectArea();
                if (IsBigMapUndergroundViaAssets(raLayer))
                {
                    using var raClick = TaskControl.CaptureToRectArea();
                    raClick.Find(_assets.MapUndergroundToGroundButtonRo, rg =>
                    {
                        FastInputHelper.FastClickRegionAsync(rg, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct).GetAwaiter().GetResult();
                    });
                    layerSwitchedOnce = true;
                    TaskControl.Sleep(_delays.UndergroundToGroundDelayMs);
                }
            }

            using var raCheck = TaskControl.CaptureToRectArea();
            if (!IsInBigMapUiViaAssets(raCheck))
            {
                throw new RetryException(BigMapUiMissingMessage);
            }

            var curZoom = GetBigMapZoomLevel(raCheck);
            var recoverZoom = curZoom < 5.0 ? 5.5 : DisplayTpPointZoomLevel;
            if (!zoomChangedForRecover && Math.Abs(curZoom - recoverZoom) > _tpConfig.PrecisionThreshold)
            {
                savedZoomLevel = curZoom;
                zoomChangedForRecover = true;
                latestOcclusions = null;
                _zoomExecutor.AdjustBySliderAsync(curZoom, recoverZoom, ReadCurrentZoomLevel).GetAwaiter().GetResult();
                TaskControl.Sleep(150);
            }

            throw new RetryException("识别大地图位置失败");
        }, TimeSpan.FromMilliseconds(50), 5);

        if (zoomChangedForRecover && savedZoomLevel > 0.0)
        {
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                if (!IsInBigMapUiViaAssets(ra))
                {
                    throw new RetryException(BigMapUiMissingMessage);
                }

                var curZoom = GetBigMapZoomLevel(ra);
                var displayZoom = GetDisplayTpPointZoomLevel(mapName);
                if (Math.Abs(curZoom - displayZoom) > _tpConfig.PrecisionThreshold)
                {
                    var prevRect = rect;
                    latestOcclusions = null;
                    _zoomExecutor.AdjustZoomAsync(curZoom, displayZoom, ReadCurrentZoomLevel).GetAwaiter().GetResult();
                    try
                    {
                        using var raAfter = TaskControl.CaptureToRectArea();
                        using var scaleAfter = raAfter.Find(_assets.MapScaleButtonRo);
                        if (scaleAfter.IsExist())
                        {
                            latestOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(raAfter.SrcMat);
                            var map = MapManager.GetMap(mapName, _mapMatchingMethod);
                            var priorAfter = ConvertRectToGenshin(mapName, prevRect);
                            Rect newRect = default;
                            if (priorAfter is { } pa && map is SceneBaseMap scene)
                            {
                                newRect = isTeyvat
                                    ? BigMapRegionMatcher.GetBigMapRectInRange(scene, raAfter.CacheGreyMat, pa, 600.0, displayZoom)
                                    : BigMapRegionMatcher.TryNonTeyvatLocalRect(scene, raAfter.CacheGreyMat, pa, 600.0, displayZoom);
                            }

                            if (newRect == default)
                            {
                                newRect = map.GetBigMapRect(raAfter.CacheGreyMat);
                                if (!ValidateFullBigMapRect(newRect, mapName, map as SceneBaseMap, raAfter.Width, raAfter.Height, displayZoom, priorAfter, 2400.0))
                                {
                                    newRect = prevRect;
                                }
                            }

                            rect = newRect;
                        }
                        else
                        {
                            rect = prevRect;
                        }
                    }
                    catch
                    {
                        rect = prevRect;
                    }
                }
            }
            catch (Exception ex) when (ex is not RetryException || ex.Message != BigMapUiMissingMessage)
            {
                _logger.LogWarning("识别后复原缩放失败：{Msg}", ex.Message);
            }
        }

        if (rect == default)
        {
            throw new InvalidOperationException("多次重试后，识别大地图位置失败");
        }

        if (isTeyvat)
        {
            rect = new Rect(rect.X * 8, rect.Y * 8, rect.Width * 8, rect.Height * 8);
        }

        occlusions = latestOcclusions;
        return MapManager.GetMap(mapName, _mapMatchingMethod).ConvertImageCoordinatesToGenshinMapCoordinates(rect)!.Value;
    }

    private async Task DismissNonMapOverlaySafelyAsync()
    {
        using (var ra = TaskControl.CaptureToRectArea())
        {
            if (!IsInBigMapUiViaAssets(ra))
            {
                return;
            }

            using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
            using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
            using var tpBtn = ra.Find(_assets.TeleportButtonRo);
            if (mapClose.IsExist() && !whiteClose.IsExist() && !tpBtn.IsExist())
            {
                _logger.LogDebug("[GeminiConfirm] 大地图已处于干净状态，跳过冗余 ESC 避免误关大地图");
                return;
            }
        }

        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
        await _confirmExecutor.WaitForMapOverlayDismissalAsync(100, Math.Max(_delays.PopupDismissAfterEscDelayMs + 150, 400), checkTeleportButton: true);
    }

    private bool IsCurrentlyInBigMapUi()
    {
        using var ra = TaskControl.CaptureToRectArea();
        return IsInBigMapUiViaAssets(ra);
    }

    private async Task<bool> EnsureBigMapOpenAsync(string mapName, string stageReason)
    {
        if (IsCurrentlyInBigMapUi())
        {
            return false;
        }

        _logger.LogWarning("[GeminiOpen] {Reason}前检测到大地图未开启（未检测到缩放条），先重新打开大地图", stageReason);
        await OpenBigMapUiUntilAppearAsync(mapName);
        return true;
    }

    private async Task CheckInBigMapUiInternal(int retryCount, string? mapName)
    {
        if (!await TryToOpenBigMapUiAsync(retryCount, mapName))
        {
            await new ReturnMainUiTask().Start(_ct);
            await TaskControl.Delay(_delays.ReturnMainUiPostDelayMs, _ct);
            if (!await TryToOpenBigMapUiAsync(retryCount, mapName))
            {
                throw new RetryException("打开大地图失败，请检查按键绑定中「打开地图」按键设置是否和原神游戏中一致！");
            }
        }
    }

    private async Task<bool> TryToOpenBigMapUiAsync(int retryCount, string? mapName)
    {
        using (var ra = TaskControl.CaptureToRectArea())
        {
            if (IsInBigMapUiViaAssets(ra))
            {
                return true;
            }
        }

        var swallowProbeMs = _delays.SwallowProbeMs;
        var renderToleranceMs = _delays.GetBigMapRenderToleranceMs(retryCount) + GetExtraBigMapRenderMs(mapName);
        var pressCount = 0;

        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            InputHub.Foreground.SimulateAction(GIActions.OpenMap);
            pressCount++;

            var leftMainUi = false;
            var probeDeadline = Environment.TickCount64 + swallowProbeMs;
            while (Environment.TickCount64 < probeDeadline)
            {
                _ct.ThrowIfCancellationRequested();
                using var raP = TaskControl.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(raP))
                {
                    return true;
                }

                if (!Bv.IsInMainUi(raP))
                {
                    leftMainUi = true;
                    break;
                }

                await PreciseDelayHelper.DelayAsync(12, _ct);
            }

            if (!leftMainUi)
            {
                if (pressCount >= 16)
                {
                    _logger.LogWarning("按 M {PressCount} 次仍在主界面，交回上层兜底", pressCount);
                    return false;
                }

                continue;
            }

            if (await WaitForBigMapUiOrTimeoutAsync(renderToleranceMs))
            {
                return true;
            }

            using var raAfter = TaskControl.CaptureToRectArea();
            if (IsInBigMapUiViaAssets(raAfter))
            {
                return true;
            }

            if (Bv.IsInMainUi(raAfter))
            {
                if (pressCount >= 16)
                {
                    return false;
                }

                continue;
            }

            return false;
        }
    }

    private async Task<bool> WaitForBigMapUiOrTimeoutAsync(int timeoutMs, int pollMs = 10)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(ra))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiOpen] OpenBigMapUi 探测异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(pollMs, _ct);
        }

        return false;
    }

    private async Task OpenBigMapUiUntilAppearAsync(string? mapName, int timeoutMs = 12000)
    {
        using (var ra = TaskControl.CaptureToRectArea())
        {
            if (IsInBigMapUiViaAssets(ra))
            {
                return;
            }
        }

        InputHub.ReleaseAll();
        await PreciseDelayHelper.DelayAsync(5, _ct);

        var sw = Stopwatch.StartNew();
        var totalDeadline = Environment.TickCount64 + _delays.GetRetryOpenTotalTimeoutMs(timeoutMs) + GetExtraBigMapRenderMs(mapName);
        var pressCount = 0;
        var escRecoveryCount = 0;
        var nonMainUiSinceTick = 0L;
        var triedMapInUnknownUi = false;
        var swallowProbeMs = _delays.SwallowProbeMs;
        var renderWaitMs = _delays.RetryOpenRenderWaitMs + GetExtraBigMapRenderMs(mapName);
        var unknownTryMapDelayMs = _delays.UnknownUiTryMapDelayMs;
        var unknownEscDelayMs = _delays.UnknownUiEscDelayMs;

        while (Environment.TickCount64 < totalDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            bool inBigMap, inMainUi, isLoading;
            using (var ra = TaskControl.CaptureToRectArea())
            {
                inBigMap = IsInBigMapUiViaAssets(ra);
                inMainUi = !inBigMap && Bv.IsInMainUi(ra);
                isLoading = !inBigMap && !inMainUi && TeleportLoadingDetector.IsLoadingScreen(ra.SrcMat);
            }

            if (inBigMap)
            {
                LogRetryOpenSuccessIfNeeded();
                return;
            }

            if (inMainUi)
            {
                nonMainUiSinceTick = 0L;
                triedMapInUnknownUi = false;
                InputHub.Foreground.SimulateAction(GIActions.OpenMap);
                pressCount++;

                var leftMainUi = false;
                var probeDeadline = Math.Min(Environment.TickCount64 + swallowProbeMs, totalDeadline);
                while (Environment.TickCount64 < probeDeadline)
                {
                    _ct.ThrowIfCancellationRequested();
                    bool mapNow, mainNow;
                    using (var ra = TaskControl.CaptureToRectArea())
                    {
                        mapNow = IsInBigMapUiViaAssets(ra);
                        mainNow = !mapNow && Bv.IsInMainUi(ra);
                    }

                    if (mapNow)
                    {
                        LogRetryOpenSuccessIfNeeded();
                        return;
                    }

                    if (!mainNow)
                    {
                        leftMainUi = true;
                        break;
                    }

                    await PreciseDelayHelper.DelayAsync(15, _ct);
                }

                if (!leftMainUi)
                {
                    continue;
                }

                var renderDeadline = Math.Min(Environment.TickCount64 + renderWaitMs, totalDeadline);
                while (Environment.TickCount64 < renderDeadline)
                {
                    _ct.ThrowIfCancellationRequested();
                    bool mapNow, mainNow;
                    using (var ra = TaskControl.CaptureToRectArea())
                    {
                        mapNow = IsInBigMapUiViaAssets(ra);
                        mainNow = !mapNow && Bv.IsInMainUi(ra);
                    }

                    if (mapNow)
                    {
                        LogRetryOpenSuccessIfNeeded();
                        return;
                    }

                    if (mainNow)
                    {
                        break;
                    }

                    await PreciseDelayHelper.DelayAsync(15, _ct);
                }

                continue;
            }

            if (isLoading)
            {
                nonMainUiSinceTick = 0L;
                triedMapInUnknownUi = false;
                await PreciseDelayHelper.DelayAsync(80, _ct);
                continue;
            }

            var now = Environment.TickCount64;
            if (nonMainUiSinceTick == 0L)
            {
                nonMainUiSinceTick = now;
            }

            var elapsedUnknown = now - nonMainUiSinceTick;
            if (!triedMapInUnknownUi && elapsedUnknown >= unknownTryMapDelayMs)
            {
                triedMapInUnknownUi = true;
                InputHub.Foreground.SimulateAction(GIActions.OpenMap);
                pressCount++;
                var probeDeadline = Math.Min(Environment.TickCount64 + _delays.UnknownUiPollTimeoutMs, totalDeadline);
                while (Environment.TickCount64 < probeDeadline)
                {
                    _ct.ThrowIfCancellationRequested();
                    bool mapNow, mainNow;
                    using (var ra = TaskControl.CaptureToRectArea())
                    {
                        mapNow = IsInBigMapUiViaAssets(ra);
                        mainNow = !mapNow && Bv.IsInMainUi(ra);
                    }

                    if (mapNow)
                    {
                        LogRetryOpenSuccessIfNeeded();
                        return;
                    }

                    if (mainNow)
                    {
                        nonMainUiSinceTick = 0L;
                        triedMapInUnknownUi = false;
                        break;
                    }

                    await PreciseDelayHelper.DelayAsync(20, _ct);
                }
            }
            else if (!triedMapInUnknownUi || elapsedUnknown < unknownEscDelayMs)
            {
                await PreciseDelayHelper.DelayAsync(40, _ct);
            }
            else
            {
                escRecoveryCount++;
                if (escRecoveryCount % 3 == 1)
                {
                    await _welkinTask.Start(_ct);
                }

                bool mapNow, mainNow;
                using (var ra = TaskControl.CaptureToRectArea())
                {
                    mapNow = IsInBigMapUiViaAssets(ra);
                    mainNow = !mapNow && Bv.IsInMainUi(ra);
                }

                if (mapNow)
                {
                    LogRetryOpenSuccessIfNeeded();
                    return;
                }

                if (mainNow)
                {
                    nonMainUiSinceTick = 0L;
                    triedMapInUnknownUi = false;
                    continue;
                }

                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                nonMainUiSinceTick = 0L;
                triedMapInUnknownUi = false;
                await PreciseDelayHelper.DelayAsync(_delays.UnknownUiPostEscDelayMs, _ct);
            }
        }

        using (var raFinal = TaskControl.CaptureToRectArea())
        {
            if (IsInBigMapUiViaAssets(raFinal))
            {
                LogRetryOpenSuccessIfNeeded();
                return;
            }
        }

        _logger.LogWarning("[GeminiOpen] 重试开图持续尝试 {Ms:0}ms（按 M {PressCount} 次，清障 {EscCount} 次）仍未进入大地图",
            sw.Elapsed.TotalMilliseconds, pressCount, escRecoveryCount);
        throw new RetryException("重试传送连续尝试打开大地图超时，请检查按键绑定中「打开地图」按键设置是否和原神游戏中一致！");

        void LogRetryOpenSuccessIfNeeded()
        {
            if (pressCount > 1 || escRecoveryCount > 0)
            {
                _logger.LogWarning("[GeminiOpen] 重试开图经 {PressCount} 次按 M（清障 {EscCount} 次，耗时 {Ms:0}ms）后成功进入大地图",
                    pressCount, escRecoveryCount, sw.Elapsed.TotalMilliseconds);
            }
        }
    }

    private async Task WaitMapStableOrTimeoutAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var prev = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var cur = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var hasPrev = false;
        var hits = 0;

        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = TaskControl.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(ra) && MapDragExecutor.TryCaptureCentralMapSamples(ra.SrcMat, cur))
                {
                    if (hasPrev && MapDragExecutor.AreMapSamplesClose(cur, prev, 2))
                    {
                        if (++hits >= 2)
                        {
                            break;
                        }
                    }
                    else
                    {
                        hits = 0;
                    }

                    Array.Copy(cur, prev, MapDragExecutor.MapSamplePointCount);
                    hasPrev = true;
                }
                else
                {
                    hits = 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                hits = 0;
            }

            await PreciseDelayHelper.DelayAsync(15, _ct);
        }
    }

    private async Task EnsureGroundLayerAsync()
    {
        Rect? buttonRect = null;
        var width = _captureRect.Width;
        var height = _captureRect.Height;
        using (var ra = TaskControl.CaptureToRectArea())
        {
            width = ra.Width;
            height = ra.Height;
            if (IsBigMapUndergroundViaAssets(ra))
            {
                using var btn = ra.Find(_assets.MapUndergroundToGroundButtonRo);
                if (btn.IsExist())
                {
                    buttonRect = new Rect(btn.X, btn.Y, btn.Width, btn.Height);
                }
            }
        }

        if (buttonRect is { } br)
        {
            await FastInputHelper.FastClickCaptureAsync(width, height, br.X + br.Width / 2.0, br.Y + br.Height / 2.0, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);
            await PreciseDelayHelper.DelayAsync(_delays.UndergroundToGroundDelayMs, _ct);
        }
    }

    private static bool WillForceCrossMapSwitch(BottomRightAreaResult bottomRight, string? targetMapName)
    {
        return !string.IsNullOrEmpty(targetMapName)
            && (bottomRight.Kind == BottomRightAreaKind.OtherNonStandardArea
                || (bottomRight.Kind == BottomRightAreaKind.MatchedKnownArea
                    && !string.Equals(bottomRight.MapName, targetMapName, StringComparison.Ordinal)));
    }

    private async Task<(double Zoom, (Rect ButtonRect, int CapWidth, int CapHeight)? PendingGroundSwitch,
        BottomRightAreaResult BottomRightArea, DynamicBigMapOcclusions? InitialOcclusions)> ReadZoomAndDetectUndergroundAsync(
        string? mapName = null)
    {
        double? zoom = null;
        (Rect ButtonRect, int CapWidth, int CapHeight)? pendingGroundSwitch = null;
        var bottomRight = BottomRightAreaResult.Unknown;
        DynamicBigMapOcclusions? initialOcclusions = null;

        bool inBigMap;
        using (var ra = TaskControl.CaptureToRectArea())
        {
            inBigMap = InspectFrame(ra);
        }

        if (!inBigMap)
        {
            _logger.LogWarning("[GeminiOpen] 检测到未处于大地图界面，持续重试打开大地图后再读取缩放");
            await OpenBigMapUiUntilAppearAsync(mapName);
            using var ra2 = TaskControl.CaptureToRectArea();
            if (!InspectFrame(ra2))
            {
                throw new RetryException("重新打开大地图后仍未处于大地图界面，中止后续操作");
            }
        }

        return (zoom ?? ReadCurrentZoomLevel(), pendingGroundSwitch, bottomRight, initialOcclusions);

        bool InspectFrame(ImageRegion frame)
        {
            if (!IsInBigMapUiViaAssets(frame))
            {
                return false;
            }

            zoom = TryGetBigMapZoomLevel(frame);
            initialOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat);
            bottomRight = BigMapBottomRightAreaReader.TryRead(frame, _cultureInfo, _logger);
            if (!WillForceCrossMapSwitch(bottomRight, mapName) && IsBigMapUndergroundViaAssets(frame))
            {
                using var btn = frame.Find(_assets.MapUndergroundToGroundButtonRo);
                if (btn.IsExist())
                {
                    pendingGroundSwitch = (new Rect(btn.X, btn.Y, btn.Width, btn.Height), frame.Width, frame.Height);
                }
            }

            return true;
        }
    }

    private async Task<double> ExecutePendingGroundSwitchAsync((Rect ButtonRect, int CapWidth, int CapHeight) pending)
    {
        var (br, capW, capH) = pending;
        using (var frame = TaskControl.CaptureToRectArea())
        {
            if (!IsBigMapUndergroundViaAssets(frame))
            {
                return GetBigMapZoomLevel(frame);
            }

            using var toGround = frame.Find(_assets.MapUndergroundToGroundButtonRo);
            if (toGround.IsExist())
            {
                br = new Rect(toGround.X, toGround.Y, toGround.Width, toGround.Height);
                capW = frame.Width;
                capH = frame.Height;
            }
        }

        await FastInputHelper.FastClickCaptureAsync(capW, capH, br.X + br.Width / 2.0, br.Y + br.Height / 2.0, _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);
        await PreciseDelayHelper.DelayAsync(_delays.UndergroundToGroundDelayMs, _ct);
        return ReadCurrentZoomLevel();
    }

    private double? TryGetBigMapZoomLevel(ImageRegion region)
    {
        try
        {
            return -5.0 * GetBigMapScaleViaAssets(region) + 6.0;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, double[]> GetCalibratedCountryPositions()
    {
        var positions = new Dictionary<string, double[]>(MapLazyAssets.Get().CountryPositions, StringComparer.Ordinal);
        foreach (var (country, center) in CalibratedTeyvatCountryPositions)
        {
            positions[country] = center;
        }

        return positions;
    }

    private int? EstimateTeyvatViewportKeyPoints(Point2f center, double zoom)
    {
        try
        {
            var teyvat = MapManager.GetMap(MapTypes.Teyvat.ToString(), _mapMatchingMethod) as SceneBaseMap;
            return BigMapRegionMatcher.TryCountTeyvatViewportKeyPoints(teyvat, center, zoom, _effectiveMapScaleFactor, out var count)
                ? count
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryFindNearestTeyvatCountry(
        double x,
        double y,
        out string countryName,
        out Point2f center,
        string? preferredCountry = null,
        IReadOnlySet<string>? excludedCountries = null)
    {
        countryName = string.Empty;
        center = default;
        var minDist = double.MaxValue;

        double DistanceTo(double[] pos) => Math.Sqrt(Math.Pow(pos[0] - x, 2.0) + Math.Pow(pos[1] - y, 2.0));

        foreach (var (name, pos) in CalibratedTeyvatCountryPositions)
        {
            if (excludedCountries?.Contains(name) == true)
            {
                continue;
            }

            var dist = DistanceTo(pos);
            if (dist < minDist)
            {
                minDist = dist;
                countryName = name;
                center = new Point2f((float)pos[0], (float)pos[1]);
            }
        }

        if (string.IsNullOrEmpty(countryName) && excludedCountries is { Count: > 0 })
        {
            return TryFindNearestTeyvatCountry(x, y, out countryName, out center);
        }

        if (preferredCountry is not null
            && excludedCountries?.Contains(preferredCountry) != true
            && CalibratedTeyvatCountryPositions.TryGetValue(preferredCountry, out var preferredCenter)
            && DistanceTo(preferredCenter) <= minDist * 1.25)
        {
            countryName = preferredCountry;
            center = new Point2f((float)preferredCenter[0], (float)preferredCenter[1]);
        }

        return !string.IsNullOrEmpty(countryName);
    }

    private async Task<(Point2f? Center, double ZoomAfter)> ForceJumpToTargetAreaAsync(
        double x,
        double y,
        string mapName,
        TeleportProbeSession? probe,
        double? knownZoomBefore = null,
        string? preferredCountry = null,
        ISet<string>? triedAreas = null)
    {
        if (await EnsureBigMapOpenAsync(mapName, "强制切区"))
        {
            knownZoomBefore = ReadAreaSwitchZoomLevel();
        }

        if (string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
        {
            var excludedCountries = triedAreas as IReadOnlySet<string>
                ?? (triedAreas is null ? null : new HashSet<string>(triedAreas, StringComparer.Ordinal));
            if (TryFindNearestTeyvatCountry(x, y, out var countryName, out var targetCenter, preferredCountry, excludedCountries))
            {
                var swRes = await _areaSwitchExecutor.SwitchAreaAsync(countryName, ReadAreaSwitchZoomLevel, WaitMapStableOrTimeoutAsync, probe, knownZoomBefore);
                triedAreas?.Add(countryName);
                return (targetCenter, swRes.ZoomAfter);
            }

            return (null, knownZoomBefore ?? ReadCurrentZoomLevel());
        }

        if (string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal))
        {
            var swResMoon = await _areaSwitchExecutor.SwitchAreaAsync(
                MapTypes.MoonCanon.GetDescription(),
                () => ReadCurrentZoomLevel(AreaSwitchExecutor.IndependentToTeyvatResetZoom),
                WaitMapStableOrTimeoutAsync,
                probe,
                knownZoomBefore,
                switchKind: AreaSwitchKind.StandaloneOrRecovery,
                resetIfAlreadySelected: true);
            return (IndependentMapSwitchCenters[mapName], swResMoon.ZoomAfter);
        }

        var swResIndep = await _areaSwitchExecutor.SwitchAreaAsync(
            MapTypesExtensions.ParseFromName(mapName).GetDescription(),
            ReadAreaSwitchZoomLevel,
            WaitMapStableOrTimeoutAsync,
            probe,
            knownZoomBefore);
        Point2f? knownCenter = IndependentMapSwitchCenters.TryGetValue(mapName, out var c1)
            ? c1
            : (LearnedSwitchCenters.TryGetValue(mapName, out var c2) ? c2 : null);
        return (knownCenter, swResIndep.ZoomAfter);
    }

    private double ReadCurrentZoomLevel() => ReadCurrentZoomLevel(DisplayTpPointZoomLevel);

    private double ReadAreaSwitchZoomLevel() => ReadCurrentZoomLevel(double.NaN);

    private double ReadCurrentZoomLevel(double fallbackZoom, Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        for (var i = 0; i < 3; i++)
        {
            using var ra = TaskControl.CaptureToRectArea();
            try
            {
                var scale = GetBigMapScaleViaAssets(ra);
                updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
                return -5.0 * scale + 6.0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("[GeminiZoom] 获取缩放失败（{Attempt}/3）: {Msg}", i + 1, ex.Message);
            }

            Thread.Sleep(60);
        }

        updateOcclusions?.Invoke(null);
        return fallbackZoom;
    }

    private double GetBigMapScaleViaAssets(ImageRegion region)
    {
        using var scaleBtn = region.Find(_assets.MapScaleButtonRo);
        if (scaleBtn.IsEmpty())
        {
            throw new Exception("当前未处于大地图界面，不能读取缩放滑块");
        }

        var zoomStartY = _tpConfig.ZoomStartY;
        var zoomEndY = _tpConfig.ZoomEndY;
        if (zoomEndY <= zoomStartY)
        {
            throw new InvalidOperationException($"缩放区间无效：start={zoomStartY}, end={zoomEndY}");
        }

        var currentY = (scaleBtn.Y + scaleBtn.Height / 2.0) * _zoomOutMax1080PRatio;
        var scale = (zoomEndY - currentY) / (zoomEndY - zoomStartY);
        if (!double.IsFinite(scale))
        {
            throw new InvalidOperationException($"大地图缩放结果无效：current={currentY}");
        }

        return Math.Clamp(scale, 0.0, 1.0);
    }

    private bool IsInBigMapUiViaAssets(ImageRegion region)
    {
        using var scaleBtn = region.Find(_assets.MapScaleButtonRo);
        return scaleBtn.IsExist();
    }

    private bool IsBigMapUndergroundViaAssets(ImageRegion region)
    {
        using var btn = region.Find(_assets.MapUndergroundSwitchButtonRo);
        return btn.IsExist();
    }

    private bool IsPointInBigMapWindow(
        string mapName,
        Rect bigMapRect,
        double x,
        double y,
        string? country,
        ref DynamicBigMapOcclusions? latestOcclusions,
        bool captureIfMissing = true)
    {
        if (!bigMapRect.Contains(x, y))
        {
            return false;
        }

        var (clickX, clickY) = ConvertToGameRegionPosition(mapName, bigMapRect, x, y);
        return IsClickInSafeZone(clickX, clickY, country, ref latestOcclusions, captureIfMissing);
    }

    private bool IsClickInSafeZone(
        double clickX,
        double clickY,
        string? country,
        ref DynamicBigMapOcclusions? latestOcclusions,
        bool captureIfMissing)
    {
        if (!GeminiClickSafeZone.IsSafelyClickable(
                clickX, clickY, _zoomOutMax1080PRatio,
                GeminiClickSafeZone.DirectClickScreenEdgeMargin,
                GeminiClickSafeZone.DirectClickUiDangerMargin,
                country))
        {
            return false;
        }

        return IsClickOcclusionClear1080(NormalizeClick1080((clickX, clickY)), ref latestOcclusions, captureIfMissing);
    }

    private (double X, double Y) NormalizeClick1080((double X, double Y) click)
    {
        return (click.X * GeminiClickSafeZone.ScreenWidth1080 / _captureRect.Width,
            click.Y * GeminiClickSafeZone.ScreenHeight1080 / _captureRect.Height);
    }

    private bool IsClickOcclusionClear1080(
        (double X, double Y) point1080,
        ref DynamicBigMapOcclusions? latestOcclusions,
        bool captureIfMissing = true)
    {
        if (!BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(point1080.X, point1080.Y)
            || !GeminiClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
        {
            return true;
        }

        if (captureIfMissing && latestOcclusions is null)
        {
            latestOcclusions = _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height);
        }

        return latestOcclusions is not null
            && !BigMapDynamicOcclusionDetector.IsPointOccluded1080(point1080.X, point1080.Y, latestOcclusions);
    }

    private (double ClickX, double ClickY) ConvertToGameRegionPosition(string mapName, Rect bigMapRect, double x, double y)
    {
        var map = MapManager.GetMap(mapName, _mapMatchingMethod);
        var (imgX, imgY) = map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f((float)x, (float)y));
        var rectImg = map.ConvertGenshinMapCoordinatesToImageCoordinates(bigMapRect);
        var clickX = (imgX - rectImg.X) / rectImg.Width * _captureRect.Width;
        var clickY = (imgY - rectImg.Y) / rectImg.Height * _captureRect.Height;
        return (clickX, clickY);
    }

    private double ComputeClickMaxZoom(string mapName, double tpX, double tpY, double disBetweenTp, int retryTimes, string? pointType = null)
    {
        var maxVisible = GetMaxVisibleZoomForTpPoint(mapName, pointType);
        var zoom = Math.Clamp(Math.Max(disBetweenTp / 30.0, _settings.MinZoomLevel), 1.0, maxVisible);
        try
        {
            var (hit, specialZoom) = SpecialAdjacentTpPointDecisions.IsSpecialAdjacentPoint(GetSpecialAdjacentTpPointList(), tpX, tpY, 50.0, 1.5);
            if (hit)
            {
                zoom = Math.Clamp(Math.Min(zoom, specialZoom), 1.0, maxVisible);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "白名单判定异常");
        }

        if (string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal))
        {
            zoom = Math.Max(zoom, 2.0);
        }

        if (retryTimes >= 2)
        {
            var cap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal) || disBetweenTp < 150.0 ? 2.0 : 3.0;
            zoom = Math.Min(zoom, cap);
        }

        return Math.Clamp(zoom, 1.0, maxVisible);
    }

    private (bool CanUseSecondarySelect, double SecondarySelectMaxZoom) ComputeSecondarySelectOption(
        string mapName,
        GiTpPosition targetTp,
        bool force,
        int retryTimes,
        double singleClickMaxZoom)
    {
        if (force || retryTimes > 0 || !TeleportConfirmExecutor.HasKnownChooseIconType(targetTp.Type))
        {
            return (false, singleClickMaxZoom);
        }

        var minIndistinguishableDist = 10000.0;
        if (MapLazyAssets.Get().ScenesDic.TryGetValue(mapName, out var scene))
        {
            foreach (var point in scene.Points)
            {
                if (!string.Equals(point.Id, targetTp.Id, StringComparison.Ordinal)
                    && TeleportConfirmExecutor.ArePointsIndistinguishableInOptionList(targetTp, point))
                {
                    var dist = Math.Sqrt(Math.Pow(point.X - targetTp.X, 2.0) + Math.Pow(point.Y - targetTp.Y, 2.0));
                    if (dist < minIndistinguishableDist)
                    {
                        minIndistinguishableDist = dist;
                    }
                }
            }
        }

        var maxVisible = GetMaxVisibleZoomForTpPoint(mapName, targetTp.Type);
        var secondaryZoom = Math.Clamp(Math.Max(minIndistinguishableDist / 30.0, _settings.MinZoomLevel), 1.0, maxVisible);
        if (string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal))
        {
            secondaryZoom = Math.Max(secondaryZoom, 2.0);
        }

        secondaryZoom = Math.Clamp(secondaryZoom, 1.0, maxVisible);
        return (secondaryZoom > singleClickMaxZoom + _tpConfig.PrecisionThreshold, secondaryZoom);
    }

    private IReadOnlyList<SpecialAdjacentTpPoint> GetSpecialAdjacentTpPointList()
    {
        var userList = GetUserSpecialAdjacentTpPointList();
        var builtins = SpecialAdjacentTpPointBuiltins.List;
        if (userList.Count == 0)
        {
            return builtins;
        }

        var merged = new List<SpecialAdjacentTpPoint>(builtins.Count + userList.Count);
        merged.AddRange(builtins);
        merged.AddRange(userList);
        return merged;
    }

    private IReadOnlyList<SpecialAdjacentTpPoint> GetUserSpecialAdjacentTpPointList()
    {
        lock (SpecialListLock)
        {
            if (_userSpecialListLoaded)
            {
                return _userSpecialListCache ?? Array.Empty<SpecialAdjacentTpPoint>();
            }

            _userSpecialListLoaded = true;
            try
            {
                var path = Path.Combine(_dataDirectory, "special_adjacent_tp_points.json");
                if (!File.Exists(path))
                {
                    _userSpecialListCache = Array.Empty<SpecialAdjacentTpPoint>();
                    return _userSpecialListCache;
                }

                _userSpecialListCache = JsonSerializer.Deserialize<List<SpecialAdjacentTpPoint>>(File.ReadAllText(path))
                    ?? new List<SpecialAdjacentTpPoint>();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "加载用户特殊相邻传送点清单失败，本次仅使用内置清单");
                _userSpecialListCache = Array.Empty<SpecialAdjacentTpPoint>();
            }

            return _userSpecialListCache;
        }
    }

    private Point2f? ConvertRectToGenshin(string mapName, Rect rect)
    {
        if (rect == default)
        {
            return null;
        }

        var scale = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal) ? 8 : 1;
        var centerImg = new Point2f((rect.X + rect.Width / 2f) * scale, (rect.Y + rect.Height / 2f) * scale);
        return MapManager.GetMap(mapName, _mapMatchingMethod).ConvertImageCoordinatesToGenshinMapCoordinates(centerImg);
    }

    private static Point2f? ToGenshinFrom256(SceneBaseMap teyvat, Point2f p256)
    {
        return p256.IsEmpty() ? null : teyvat.ConvertImageCoordinatesToGenshinMapCoordinates(new Point2f(p256.X * 8f, p256.Y * 8f));
    }

    private static double Distance(Point2f a, Point2f b)
    {
        return Math.Sqrt(Math.Pow(a.X - b.X, 2.0) + Math.Pow(a.Y - b.Y, 2.0));
    }

    private static double GetDisplayTpPointZoomLevel(string? mapName)
    {
        return string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal)
            ? MoonCanonDisplayTpPointZoomLevel
            : DisplayTpPointZoomLevel;
    }

    private static double GetMaxVisibleZoomForTpPoint(string? mapName, string? pointType)
    {
        if (string.Equals(mapName, MapTypes.Enkanomiya.ToString(), StringComparison.Ordinal)
            || string.Equals(mapName, MapTypes.TheChasm.ToString(), StringComparison.Ordinal)
            || string.Equals(mapName, MapTypes.AncientSacredMountain.ToString(), StringComparison.Ordinal))
        {
            return AlwaysVisibleTpPointZoomLevel;
        }

        return TeleportConfirmExecutor.GetCanonicalTargetType(pointType) is "Goddess" or "Domain" or "StygianOnslaught" or "Train"
            ? AlwaysVisibleTpPointZoomLevel
            : GetDisplayTpPointZoomLevel(mapName);
    }

    private static int GetExtraBigMapRenderMs(string? mapName)
    {
        return string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal) ? MoonCanonExtraBigMapRenderMs : 0;
    }

    private static GiTpPosition GetNearestGoddess(double x, double y)
    {
        GiTpPosition? best = null;
        var minDist = double.MaxValue;
        foreach (var (_, goddess) in MapLazyAssets.Get().GoddessPositions)
        {
            var dist = Math.Sqrt(Math.Pow(goddess.X - x, 2.0) + Math.Pow(goddess.Y - y, 2.0));
            if (dist < minDist)
            {
                minDist = dist;
                best = goddess;
            }
        }

        return best ?? throw new InvalidOperationException("没找到最近的七天神像");
    }

    private static (double X, double Y) GetClosestPoint(double tranX, double tranY, double x, double y, double d)
    {
        var dx = x - tranX;
        var dy = y - tranY;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        d = d > 0.0 ? d : 0.0;
        if (dist < d || dist <= 1e-6)
        {
            return (tranX, tranY);
        }

        var ratio = d / dist;
        return (x - dx * ratio, y - dy * ratio);
    }
}
