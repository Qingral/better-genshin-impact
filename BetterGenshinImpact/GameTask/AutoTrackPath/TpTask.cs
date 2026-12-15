using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoTrackPath;

/// <summary>
/// 传送任务分发器：根据 TeleportEngine 配置，在茶包快速拖动传送、莫版标准传送与基米传送（Gemini）之间切换。
/// 莫版标准传送：TpTaskOfficial；若开启"启用实验性传送"，则改走 TpTaskLegacy 的实验传送路径。
/// 快速拖动传送（TpTaskFastDrag）：茶包版快速拖动模式。
/// 基米传送（TpTaskGemini）：智能规划传送引擎。
/// 切换开关：设置 → 大地图传送设置 → 选择传送引擎。
/// </summary>
public class TpTask
{
    private readonly CancellationToken _ct;
    private readonly TpTaskOfficial _official;
    private readonly TpTaskFastDrag _fastDrag;
    private readonly TpConfig _tpConfig = TaskContext.Instance().Config.TpConfig;
    private TpTaskLegacy? _legacy;
    private TpTaskGemini? _gemini;

    public TpTask(CancellationToken ct)
    {
        _ct = ct;
        _official = new TpTaskOfficial(ct);
        _fastDrag = new TpTaskFastDrag(ct);
    }

    private bool UseOfficial => _tpConfig.UseOfficialTeleport;

    private bool UseGemini => _tpConfig.UseGeminiTeleport;

    /// <summary>
    /// 实验性传送需要 TpTaskLegacy 承载，按需创建（关闭时不产生任何开销）。
    /// </summary>
    private TpTaskLegacy Legacy => _legacy ??= new TpTaskLegacy(_ct);

    /// <summary>
    /// 基米传送引擎按需创建（未选中时不产生任何开销）。
    /// </summary>
    private TpTaskGemini Gemini => _gemini ??= new TpTaskGemini(_ct);

    /// <summary>
    /// 多世界传送抑制复活弹窗点击（联机专用）。
    /// TpTaskFastDrag 在传送期间设为 true，传送完成后恢复 false。
    /// 详见 multiplayer-tp-revive-prompt-detection spec。
    /// </summary>
    public static volatile bool SuppressAutoRevivalClick = false;

    // ===== 公共入口方法 =====

    public async Task TpToStatueOfTheSeven(bool requireLoadingScreen = false)
    {
        if (UseGemini)
        {
            await Gemini.TpToStatueOfTheSeven(requireLoadingScreen);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.TpToStatueOfTheSeven();
            }
            else
            {
                await _official.TpToStatueOfTheSeven();
            }
        }
        else
        {
            await _fastDrag.TpToStatueOfTheSeven(requireLoadingScreen);
        }
    }

    public async Task OpenBigMapUi(int retryCount = 3, string? mapName = null)
    {
        if (UseGemini)
        {
            await Gemini.OpenBigMapUi(retryCount, mapName);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.OpenBigMapUi(retryCount, mapName);
            }
            else
            {
                await _official.OpenBigMapUi(retryCount, mapName);
            }
        }
        else
        {
            await _fastDrag.OpenBigMapUi(retryCount, mapName);
        }
    }

    public async Task CheckInBigMapUi(int retryCount = 0, string? mapName = null)
    {
        if (UseGemini)
        {
            await Gemini.CheckInBigMapUi(retryCount, mapName);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.CheckInBigMapUi(mapName);
            }
            else
            {
                await _official.CheckInBigMapUi(mapName);
            }
        }
        else
        {
            await _fastDrag.CheckInBigMapUi(retryCount, mapName);
        }
    }

    public async Task<(double, double)> Tp(double tpX, double tpY, string mapName = "Teyvat", bool force = false, bool requireLoadingScreen = false, string? fastSyncId = null)
    {
        // 传送冻结 CD 补偿：记录开始时刻 → 转发 → 成功后单机补偿（联机不补偿）。
        // 语义与内联实现逐字节一致，详见 TeleportCdCompensation。
        var cdCompensation = new TeleportCdCompensation();
        cdCompensation.Start();
        (double, double) result;
        if (UseGemini)
        {
            result = await Gemini.Tp(tpX, tpY, mapName, force, requireLoadingScreen);
        }
        else if (UseOfficial)
        {
            result = _tpConfig.UseExperimentalTeleport
                ? await Legacy.Tp(tpX, tpY, mapName, force)
                : await _official.Tp(tpX, tpY, mapName, force);
        }
        else
        {
            result = await _fastDrag.Tp(tpX, tpY, mapName, force, requireLoadingScreen, fastSyncId);
        }
        cdCompensation.CompensateIfSolo();
        return result;
    }

    public async Task MoveMapTo(double x, double y, string mapName, double finalZoomLevel = 2, string? country = null, int retryTimes = 0, bool enableEarlyStop = true)
    {
        if (UseGemini)
        {
            await Gemini.MoveMapTo(x, y, mapName, finalZoomLevel);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.MoveMapTo(x, y, mapName, finalZoomLevel);
            }
            else
            {
                await _official.MoveMapTo(x, y, mapName, finalZoomLevel);
            }
        }
        else
        {
            await _fastDrag.MoveMapTo(x, y, mapName, finalZoomLevel, country, retryTimes, enableEarlyStop);
        }
    }

    /// <summary>
    /// 点击大地图上的指定坐标。
    /// </summary>
    /// <param name="x">目标 x 坐标。</param>
    /// <param name="y">目标 y 坐标。</param>
    /// <param name="mapName">大地图名称。</param>
    public async Task ClickMapPoint(double x, double y, string mapName)
    {
        if (UseGemini)
        {
            await Gemini.ClickMapPoint(x, y, mapName);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.ClickMapPoint(x, y, mapName);
            }
            else
            {
                await _official.ClickMapPoint(x, y, mapName);
            }
        }
        else
        {
            await _fastDrag.MoveMapTo(x, y, mapName);
            using var clickCapture = CaptureToRectArea();
            clickCapture.ClickTo(clickCapture.Width / 2, clickCapture.Height / 2);
        }
    }

    public async Task MouseClickAndMove(int x1, int y1, int x2, int y2)
    {
        if (UseGemini)
        {
            await Gemini.MouseClickAndMove(x1, y1, x2, y2);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.MouseClickAndMove(x1, y1, x2, y2);
            }
            else
            {
                await _official.MouseClickAndMove(x1, y1, x2, y2);
            }
        }
        else
        {
            await _fastDrag.MouseClickAndMove(x1, y1, x2, y2);
        }
    }

    public async Task AdjustMapZoomLevel(double zoomLevel, double targetZoomLevel)
    {
        if (UseGemini)
        {
            await Gemini.AdjustMapZoomLevel(zoomLevel, targetZoomLevel);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.AdjustMapZoomLevel(zoomLevel, targetZoomLevel);
            }
            else
            {
                await _official.AdjustMapZoomLevel(zoomLevel, targetZoomLevel);
            }
        }
        else
        {
            await _fastDrag.AdjustMapZoomLevel(zoomLevel, targetZoomLevel);
        }
    }

    public Point2f GetPositionFromBigMap(string mapName, bool usePrior = true)
    {
        if (UseGemini)
        {
            return Gemini.GetPositionFromBigMap(mapName);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? Legacy.GetPositionFromBigMap(mapName)
                : _official.GetPositionFromBigMap(mapName);
        }
        else
        {
            return _fastDrag.GetPositionFromBigMap(mapName, usePrior);
        }
    }

    public Point2f? GetPositionFromBigMapNullable(string mapName, bool usePrior = true)
    {
        if (UseGemini)
        {
            return Gemini.GetPositionFromBigMapNullable(mapName);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? Legacy.GetPositionFromBigMapNullable(mapName)
                : _official.GetPositionFromBigMapNullable(mapName);
        }
        else
        {
            return _fastDrag.GetPositionFromBigMapNullable(mapName, usePrior);
        }
    }

    public Rect GetBigMapRect(string mapName)
    {
        if (UseGemini)
        {
            return Gemini.GetBigMapRect(mapName);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? Legacy.GetBigMapRect(mapName)
                : _official.GetBigMapRect(mapName);
        }
        else
        {
            return _fastDrag.GetBigMapRect(mapName);
        }
    }

    public Point2f GetBigMapCenterPoint(string mapName, bool usePrior = true)
    {
        if (UseGemini)
        {
            return Gemini.GetBigMapCenterPoint(mapName);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? Legacy.GetBigMapCenterPoint(mapName)
                : _official.GetBigMapCenterPoint(mapName);
        }
        else
        {
            return _fastDrag.GetBigMapCenterPoint(mapName, usePrior);
        }
    }

    public List<GiTpPosition> GetNearestNTpPoints(double x, double y, string mapName, int n = 1)
    {
        if (UseGemini)
        {
            return Gemini.GetNearestNTpPoints(x, y, mapName, n);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? Legacy.GetNearestNTpPoints(x, y, mapName, n)
                : _official.GetNearestNTpPoints(x, y, mapName, n);
        }
        else
        {
            return _fastDrag.GetNearestNTpPoints(x, y, mapName, n);
        }
    }

    public async Task<bool> SwitchRecentlyCountryMap(double x, double y, string? forceCountry = null)
    {
        if (UseGemini)
        {
            return await Gemini.SwitchRecentlyCountryMap(x, y, forceCountry);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? await Legacy.SwitchRecentlyCountryMap(x, y, forceCountry)
                : await _official.SwitchRecentlyCountryMap(x, y, forceCountry);
        }
        else
        {
            return await _fastDrag.SwitchRecentlyCountryMap(x, y, forceCountry);
        }
    }

    internal async Task SwitchArea(string areaName)
    {
        if (UseGemini)
        {
            await Gemini.SwitchArea(areaName);
        }
        else if (UseOfficial)
        {
            if (_tpConfig.UseExperimentalTeleport)
            {
                await Legacy.SwitchArea(areaName);
            }
            else
            {
                await _official.SwitchArea(areaName);
            }
        }
        else
        {
            await _fastDrag.SwitchArea(areaName);
        }
    }

    public double GetBigMapZoomLevel(ImageRegion region)
    {
        if (UseGemini)
        {
            return Gemini.GetBigMapZoomLevel(region);
        }
        if (UseOfficial)
        {
            return _tpConfig.UseExperimentalTeleport
                ? Legacy.GetBigMapZoomLevel(region)
                : _official.GetBigMapZoomLevel(region);
        }
        else
        {
            return _fastDrag.GetBigMapZoomLevel(region);
        }
    }

// ===== 实验性传送入口（供脚本 API 使用，见 Genshin.MoveMapTo/ClickMapPoint/MoveIndependentMapTo） =====

    /// <summary>实验传送大地图操作包裹：先进入地图主界面，再执行传入的操作。</summary>
    internal Task RunExperimentalMapOperation(string mapName, Func<Task> operation) => Legacy.RunExperimentalMapOperation(mapName, operation);

    /// <summary>移动大地图并把目标停在地图中心（实验传送专用）。</summary>
    internal Task MoveMapToCentered(double x, double y, string mapName, double finalZoomLevel = 2) => Legacy.MoveMapToCentered(x, y, mapName, finalZoomLevel);

    /// <summary>移动大地图并把目标停在地图中心后点击（实验传送专用）。</summary>
    internal Task ClickMapPointCentered(double x, double y, string mapName) => Legacy.ClickMapPointCentered(x, y, mapName);

    public static double ComputeClickZoomCandidate(int attempt, double displayZoom, double minZoom)
    {
        return TpTaskFastDrag.ComputeClickZoomCandidate(attempt, displayZoom, minZoom);
    }

    public static bool ShouldCollapseZoomBeforeClick(double currentZoom, double displayZoom, double precisionThreshold)
    {
        return TpTaskFastDrag.ShouldCollapseZoomBeforeClick(currentZoom, displayZoom, precisionThreshold);
    }
}
