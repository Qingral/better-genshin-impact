using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Core.Mask;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using AutoFightParam = BetterGenshinImpact.GameTask.AutoFight.AutoFightParam;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战斗中视觉识别配置（从 AutoFightParam 或全局配置集中获取）
/// </summary>
public sealed record VisualRecognitionConfig(
    int TargetingDetectionInterval = 50,
    bool DrawRecognitionResults = true,
    double LockLostWaitTime = 0.5,
    // 合并冲突提示：恰斯卡特化 PR (#11) 同样在此 record 的 LockLostWaitTime 后插入 ChascaStableTime 等 4 个参数，
    // 若与本参数 EndFightWhenNoTargetSeconds 冲突，保留两侧新增参数即可（本参数 + 恰斯卡 4 参数，顺序无关）
    double EndFightWhenNoTargetSeconds = 0,
    double ChascaStableTime = 0.5,
    bool ChascaAutoSaveScreenshot = false,
    double ChascaNoRotateBeforeSeconds = 1,
    double ChascaPressStrength = 1,
    double ChascaInitialRotateX = 1000,
    double ChascaBulletThreshold = 0.8,
    int ChascaSequenceSlotCount = 2,
    bool ChascaSmoothRotateEnabled = false,
    double ChascaSmoothRotateSpeed = 80,
    double ChascaRotateStepAngle = 50,
    double ChascaAimForceX = 0.2625,
    double ChascaAimForceY = 0.1875,
    double ChascaSprayPressForce = 100,
    double ChascaRollbackAngle = 15,
    int ChascaDownArrowPressThreshold = 20,
    bool ArlecchinoC2Enabled = true,
    double ArlecchinoRefreshEBondThreshold = 40,
    double ArlecchinoRefreshEMinCd = 8,
    int ArlecchinoBondChargeThreshold = 55,
    string ArlecchinoNormalAttackLoop = "",
    bool ArlecchinoDebugLogEnabled = false,
    int ArlecchinoFightEndCheckRound = 0,
    DamageNumberRecognitionMode DamageNumberRecognitionMode = DamageNumberRecognitionMode.Color);

/// <summary>
/// 战斗识别相关的通用工具函数
/// </summary>
public static class AvatarRecognition
{
    /// <summary>
    /// 当前战斗的 AutoFightParam（由 AutoFightTask/AutoFightJsonTask 在 Start 开头设置），
    /// 用于让 <see cref="GetVisualRecognitionConfig"/> 优先读取逐队伍配置而非全局配置。
    /// AsyncLocal 会沿 async 调用链自动传递，包括 <see cref="Task.Run"/> 创建的后台任务。
    /// </summary>
    private static readonly AsyncLocal<AutoFightParam?> _currentAutoFightParam = new();

    /// <summary>
    /// 索敌叠加层目标框共享画笔（避免每帧新建 Pen 导致 GDI+ 句柄抖动）
    /// </summary>
    private static readonly System.Drawing.Pen _targetPen = new(System.Drawing.Color.LimeGreen, 2);

    /// <summary>
    /// 设置当前战斗参数，后续的视觉配置读取将优先使用此参数中的值而非全局配置。
    /// 应在 Start 开头调用，并在 Start 的 finally 中调用 <see cref="ClearCurrentAutoFightParam"/> 清理。
    /// </summary>
    public static void SetCurrentAutoFightParam(AutoFightParam? param) => _currentAutoFightParam.Value = param;

    /// <summary>
    /// 清除当前战斗参数，后续视觉配置回退到全局配置。
    /// </summary>
    public static void ClearCurrentAutoFightParam() => _currentAutoFightParam.Value = null;

    /// <summary>
    /// 当前战斗的 AutoFightParam（可能为 null，表示无逐队伍配置）。
    /// 供特化逻辑访问战斗内保留的可变状态（如阿蕾奇诺的最近放 E 时刻）。
    /// </summary>
    public static AutoFightParam? CurrentAutoFightParam => _currentAutoFightParam.Value;

    /// <summary>
    /// 清除传奇血条追踪状态。每次新战斗开始时应调用，避免上一场战斗
    /// 已累积的阈值在新战斗的普通血条上被误判为传奇血条。
    /// </summary>
    public static void ClearLegendaryBarTracker()
    {
        lock (_legendaryBarLock)
        {
            _legendaryBarTracker.Clear();
        }
    }

    /// <summary>
    /// 排他锁：保护持续索敌的"检查+MoveMouseBy"与独占操作的 BeginExclusiveOperation/Dispose 互斥，
    /// 解决 volatile bool 的 check-then-act 竞态。
    /// </summary>
    private static readonly object _seekLock = new();

    /// <summary>
    /// 持续索敌跳过引用计数：&gt;0 表示至少有一个独占视角操作正在进行，
    /// 持续索敌循环应跳过本帧。使用引用计数支持嵌套独占操作。
    /// </summary>
    private static int _skipSeekCount;

    /// <summary>
    /// 开始独占视角操作（引用计数 +1，含锁保证互斥）。
    /// 返回的 <see cref="SkipSeekScope"/> 在 Dispose 时自动递减计数。
    /// 使用方应通过 using 语句确保异常安全。
    /// </summary>
    internal static SkipSeekScope BeginExclusiveOperation()
    {
        lock (_seekLock)
        {
            _skipSeekCount++;
        }
        return new SkipSeekScope();
    }

    /// <summary>
    /// 独占操作作用域。Dispose 时自动递减排他计数（锁内递减保证互斥）。
    /// </summary>
    internal readonly struct SkipSeekScope : IDisposable
    {
        public void Dispose()
        {
            lock (_seekLock)
            {
                _skipSeekCount--;
            }
        }
    }

    /// <summary>
    /// 资源缩放比例
    /// </summary>
    private static double AssetScale => TaskContext.Instance().SystemInfo.AssetScale;

    /// <summary>
    /// 传奇血条动态追踪字典：(xBin, yBin) → 连续出现计数。
    /// x 以 5px 粒度分箱（传奇血条左侧坐标相对稳定），y 以 2px 粒度分箱。
    /// 按 y 分层使用不同阈值判定传奇：
    ///   y &lt; 100 → 连续 2 帧判传奇
    ///   y 100-200 → 连续 4 帧判传奇
    ///   y ≥ 200 → 连续 10 帧判传奇
    /// </summary>
    private static readonly Dictionary<(int xBin, int yBin), int> _legendaryBarTracker = new();
    private static readonly object _legendaryBarLock = new();
    private const int LegendaryBarMaxCount = 10;

    /// <summary>
    /// 更新传奇血条动态追踪状态。
    /// 对全部血条的 (x, y) 进行帧间连续性追踪，连续出现达到对应阈值后标记为传奇。
    /// 允许1帧容错：某帧未出现时计数递减而非直接清零。
    /// </summary>
    private static void UpdateLegendaryBarTracker(IEnumerable<(int x, int y)> bars)
    {
        lock (_legendaryBarLock)
        {
            var currentBins = bars.Select(b => (xBin: b.x / 5 * 5, yBin: b.y / 2 * 2))
                                  .ToHashSet();

            // 存在：递增（上限为最大阈值）
            foreach (var bin in currentBins)
            {
                if (_legendaryBarTracker.TryGetValue(bin, out var cnt))
                    _legendaryBarTracker[bin] = Math.Min(cnt + 1, LegendaryBarMaxCount);
                else
                    _legendaryBarTracker[bin] = 1;
            }

            // 不存在：递减（1帧容错），归零则移除
            foreach (var bin in _legendaryBarTracker.Keys.ToArray())
            {
                if (!currentBins.Contains(bin))
                {
                    _legendaryBarTracker[bin]--;
                    if (_legendaryBarTracker[bin] <= 0)
                        _legendaryBarTracker.Remove(bin);
                }
            }
        }
    }

    /// <summary>
    /// 判断指定 (x, y) 坐标的血条是否为传奇血条。
    /// y &lt; 100 连续 2 帧判传奇；y 100-200 连续 4 帧判传奇；y ≥ 200 连续 10 帧判传奇。
    /// </summary>
    public static bool IsLegendaryBar(int x, int y)
    {
        lock (_legendaryBarLock)
        {
            if (!_legendaryBarTracker.TryGetValue((x / 5 * 5, y / 2 * 2), out var cnt))
                return false;

            int threshold = y < (int)(100 * AssetScale) ? 2
                          : y < (int)(200 * AssetScale) ? 4
                          : 10;
            return cnt >= threshold;
        }
    }

    /// <summary>
    /// 检测屏幕中的红色血条（连通域分析）
    /// </summary>
    public static List<(int x, int y, int width, int height)> FindBloodBars(ImageRegion? existingCapture = null)
    {
        var results = new List<(int x, int y, int width, int height)>();

        var selfCapture = existingCapture == null ? CaptureToRectArea() : null;
        using (selfCapture)
        {
            var image = existingCapture ?? selfCapture!;
            var bloodLower = new Scalar(255, 90, 90); // BGR 红色

            using var cropped = image.DeriveCrop(0, 0, (int)(1500 * AssetScale), (int)(900 * AssetScale));
            using Mat mask = OpenCvCommonHelper.Threshold(
                cropped.SrcMat, bloodLower);

            using Mat labels = new Mat();
            using Mat stats = new Mat();
            using Mat centroids = new Mat();

            int numLabels = Cv2.ConnectedComponentsWithStats(
                mask, labels, stats, centroids,
                connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);

            for (int i = 1; i < numLabels; i++)
            {
                using Mat row = stats.Row(i);
                if (row.GetArray(out int[] arr))
                {
                    int x = arr[0], y = arr[1], width = arr[2], height = arr[3];
                    results.Add((x, y, width, height));
                }
            }

            // 自动更新传奇血条动态追踪（排除左侧 UI 区域 x<=200，避免队伍头像等红色元素被误计为传奇血条）
            UpdateLegendaryBarTracker(results.Where(r => r.x > (int)(200 * AssetScale)).Select(r => (r.x, r.y)));

            return results;
        }
    }

    /// <summary>
    /// 获取视觉识别相关配置项。
    /// 调用方通过此方法获取配置，而非直接读取全局 config，确保配置访问集中管理。
    /// </summary>
    public static VisualRecognitionConfig GetVisualRecognitionConfig()
    {
        var param = _currentAutoFightParam.Value;
        if (param != null)
        {
            return new VisualRecognitionConfig(
                Math.Clamp(param.TargetingDetectionInterval, 1, 200),
                param.DrawRecognitionResults,
                param.LockLostWaitTime,
                // 合并冲突提示：恰斯卡特化 PR (#11) 同样在此处（LockLostWaitTime 参数后）插入 4 个 Chasca 参数，
                // 若与本参数 EndFightWhenNoTargetSeconds 冲突，保留两侧新增参数即可
                param.EndFightWhenNoTargetSeconds,
                param.ChascaStableTime,
                param.ChascaAutoSaveScreenshot,
                param.ChascaNoRotateBeforeSeconds,
                param.ChascaPressStrength,
                param.ChascaInitialRotateX,
                param.ChascaBulletThreshold,
                param.ChascaSequenceSlotCount,
                param.ChascaSmoothRotateEnabled,
                param.ChascaSmoothRotateSpeed,
                param.ChascaRotateStepAngle,
                param.ChascaAimForceX,
                param.ChascaAimForceY,
                param.ChascaSprayPressForce,
                param.ChascaRollbackAngle,
                param.ChascaDownArrowPressThreshold,
                param.ArlecchinoC2Enabled,
                param.ArlecchinoRefreshEBondThreshold,
                param.ArlecchinoRefreshEMinCd,
                param.ArlecchinoBondChargeThreshold,
                param.ArlecchinoNormalAttackLoop,
                param.ArlecchinoDebugLogEnabled,
                param.ArlecchinoFightEndCheckRound,
                param.DamageNumberRecognitionMode);
        }

        var config = TaskContext.Instance().Config.AutoFightConfig;
        return new VisualRecognitionConfig(
            Math.Clamp(config.TargetingDetectionInterval, 1, 200),
            config.DrawRecognitionResults,
            config.LockLostWaitTime,
            // 合并冲突提示：恰斯卡特化 PR (#11) 同样在此处（LockLostWaitTime 参数后）插入 4 个 Chasca 参数，
            // 若与本参数 EndFightWhenNoTargetSeconds 冲突，保留两侧新增参数即可
            config.EndFightWhenNoTargetSeconds,
            config.ChascaStableTime,
            config.ChascaAutoSaveScreenshot,
            config.ChascaNoRotateBeforeSeconds,
            config.ChascaPressStrength,
            config.ChascaInitialRotateX,
            config.ChascaBulletThreshold,
            config.ChascaSequenceSlotCount,
            config.ChascaSmoothRotateEnabled,
            config.ChascaSmoothRotateSpeed,
            config.ChascaRotateStepAngle,
            config.ChascaAimForceX,
            config.ChascaAimForceY,
            config.ChascaSprayPressForce,
            config.ChascaRollbackAngle,
            config.ChascaDownArrowPressThreshold,
            config.ArlecchinoC2Enabled,
            config.ArlecchinoRefreshEBondThreshold,
            config.ArlecchinoRefreshEMinCd,
            config.ArlecchinoBondChargeThreshold,
            config.ArlecchinoNormalAttackLoop,
            config.ArlecchinoDebugLogEnabled,
            config.ArlecchinoFightEndCheckRound,
            config.DamageNumberRecognitionMode);
    }

    /// <summary>
    /// 根据配置的伤害数字识别模式寻找伤害数字/反应文字。
    ///   - Disabled：直接返回 null
    ///   - Ocr：使用 OCR 识别
    ///   - Color：使用颜色分析识别
    /// 配置来源：<see cref="GetVisualRecognitionConfig"/>
    /// </summary>
    /// <param name="existingCapture">已有截图（避免二次截图）</param>
    /// <param name="excludeRects">可选：需要排除的区域（1080p 基准，如恰斯卡子弹槽位），内部按 AssetScale 缩放</param>
    public static (int centerX, int centerY, string text, int x, int y, int width, int height)? FindDamageNumber(
        ImageRegion? existingCapture = null, IReadOnlyList<Rect>? excludeRects = null)
    {
        var mode = GetVisualRecognitionConfig().DamageNumberRecognitionMode;
        switch (mode)
        {
            case DamageNumberRecognitionMode.Disabled:
                return null;
            case DamageNumberRecognitionMode.Color:
                return FindDamageNumberByColor(existingCapture, excludeRects);
            case DamageNumberRecognitionMode.Ocr:
            default:
                return FindDamageNumberByOcr(existingCapture, excludeRects);
        }
    }

    /// <summary>
    /// 将 1080p 基准的排除区域按 AssetScale 缩放到截图坐标系
    /// </summary>
    private static Rect[]? ScaleExcludeRects(IReadOnlyList<Rect>? excludeRects)
    {
        if (excludeRects == null || excludeRects.Count == 0) return null;
        var scaled = new Rect[excludeRects.Count];
        for (int i = 0; i < excludeRects.Count; i++)
        {
            var r = excludeRects[i];
            scaled[i] = new Rect(
                (int)(r.X * AssetScale), (int)(r.Y * AssetScale),
                (int)(r.Width * AssetScale), (int)(r.Height * AssetScale));
        }
        return scaled;
    }

    /// <summary>
    /// 判断矩形是否与任一排除区域相交
    /// </summary>
    private static bool IsExcluded(Rect rect, Rect[]? excludeRects)
    {
        if (excludeRects == null) return false;
        foreach (var r in excludeRects)
        {
            var inter = Rect.Intersect(rect, r);
            if (inter.Width > 0 && inter.Height > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// OCR 寻找伤害数字/反应文字作为追踪目标（备用寻敌）。
    /// 在 450,240-1600,900 区域 OCR，过滤条件：
    ///   - 有效项1：排除首位 '+'，去除非数字后纯数字 ≥4 位
    ///   - 有效项2：文本包含反应关键词（免疫/蒸发/感电/结晶/扩散/绽放/冻结/超载/融化/燃烧/超导/激化），跳过数字过滤
    /// 按 h²×文本字数 加权得到中心坐标，返回离加权中心最近的有效项。
    /// </summary>
    private static (int centerX, int centerY, string text, int x, int y, int width, int height)? FindDamageNumberByOcr(
        ImageRegion? existingCapture = null, IReadOnlyList<Rect>? excludeRects = null)
    {
        var selfCapture = existingCapture == null ? CaptureToRectArea() : null;
        using (selfCapture)
        {
            var ra = existingCapture ?? selfCapture!;
            var scaled = ScaleExcludeRects(excludeRects);
            var ocrResults = ra.FindMulti(RecognitionObject.Ocr((int)(450 * AssetScale), (int)(240 * AssetScale), (int)(1150 * AssetScale), (int)(660 * AssetScale)));

            string[] reactionKeywords = ["免疫", "蒸发", "感电", "结晶", "扩散", "绽放", "冻结", "超载", "融化", "燃烧", "超导", "激化"];
            var validItems = new List<(int cx, int cy, int area, string text, int x, int y, int w, int h)>();

            foreach (var r in ocrResults)
            {
                // 排除指定区域（如恰斯卡子弹槽位）内的 OCR 结果
                if (IsExcluded(new Rect(r.X, r.Y, r.Width, r.Height), scaled)) continue;

                var text = r.Text?.Trim();
                if (string.IsNullOrEmpty(text)) continue;

                // 有效项2：反应关键词（跳过所有过滤）
                if (reactionKeywords.Any(k => text.Contains(k)))
                {
                    validItems.Add((r.X + r.Width / 2, r.Y + r.Height / 2, r.Height * r.Height * text.Length, text, r.X, r.Y, r.Width, r.Height));
                    continue;
                }

                // 有效项1：排除 '+' 开头
                if (text[0] == '+') continue;

                // 去除非数字，纯数字 ≥4 位
                var digits = new string(text.Where(char.IsDigit).ToArray());
                if (digits.Length >= 4)
                {
                    validItems.Add((r.X + r.Width / 2, r.Y + r.Height / 2, r.Height * r.Height * text.Length, text, r.X, r.Y, r.Width, r.Height));
                }
            }

            if (validItems.Count == 0) return null;

            int totalArea = validItems.Sum(i => i.area);
            if (totalArea == 0) return null;

            double avgX = (double)validItems.Sum(i => i.cx * i.area) / totalArea;
            double avgY = (double)validItems.Sum(i => i.cy * i.area) / totalArea;

            var closest = validItems.OrderBy(i => Math.Abs(i.cx - avgX) + Math.Abs(i.cy - avgY)).First();

            return (closest.cx, closest.cy, closest.text, closest.x, closest.y, closest.w, closest.h);
        }
    }

    /// <summary>
    /// 颜色分析模式：在 450,240-1600,900 区域内查找固定颜色的像素，
    /// 经连通域分析后舍弃高度小于20的区域，返回加权中心。
    /// </summary>
    private static (int centerX, int centerY, string text, int x, int y, int width, int height)? FindDamageNumberByColor(
        ImageRegion? existingCapture = null, IReadOnlyList<Rect>? excludeRects = null)
    {
        var selfCapture = existingCapture == null ? CaptureToRectArea() : null;
        using (selfCapture)
        {
            var ra = existingCapture ?? selfCapture!;
            var scaled = ScaleExcludeRects(excludeRects);

            // 目标颜色 (RGB)
            Scalar[] targetColors =
            [
                new(225, 155, 255), // 雷 #E19BFF
                new(153, 255, 255), // 冰 #99FFFF
                new(51, 204, 255),  // 水 #33CCFF
                new(102, 255, 204), // 风 #66FFCC
                new(255, 155, 0),   // 火 #FF9B00
                new(0, 234, 82),    // 草 #00EA52
                new(255, 204, 102), // 岩 #FFCC66
            ];

            int roiX = (int)(450 * AssetScale);
            int roiY = (int)(240 * AssetScale);
            int roiW = (int)(1150 * AssetScale);
            int roiH = (int)(660 * AssetScale);

            using var cropped = ra.DeriveCrop(roiX, roiY, roiW, roiH);
            using var rgbMat = new Mat();
            Cv2.CvtColor(cropped.SrcMat, rgbMat, ColorConversionCodes.BGR2RGB);

            using var combinedMask = new Mat(cropped.SrcMat.Size(), MatType.CV_8UC1, Scalar.All(0));

            foreach (var color in targetColors)
            {
                using var mask = new Mat();
                Cv2.InRange(rgbMat, color, color, mask);
                Cv2.BitwiseOr(combinedMask, mask, combinedMask);
            }

            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            var numLabels = Cv2.ConnectedComponentsWithStats(combinedMask, labels, stats, centroids,
                connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);

            if (numLabels <= 1) return null;

            var validItems = new List<(int cx, int cy, int area, int x, int y, int w, int h)>();
            for (int i = 1; i < numLabels; i++)
            {
                int x = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                int y = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                int width = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                int height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);

                if (height < (int)(20 * AssetScale)) continue;

                // 排除指定区域（如恰斯卡子弹槽位）内的连通域（全局坐标判定）
                if (IsExcluded(new Rect(x + roiX, y + roiY, width, height), scaled)) continue;

                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                validItems.Add((x + width / 2 + roiX, y + height / 2 + roiY, area, x + roiX, y + roiY, width, height));
            }

            if (validItems.Count == 0) return null;

            int totalArea = validItems.Sum(i => i.area);
            if (totalArea == 0) return null;

            double avgX = (double)validItems.Sum(i => i.cx * i.area) / totalArea;
            double avgY = (double)validItems.Sum(i => i.cy * i.area) / totalArea;

            var closest = validItems.OrderBy(i => Math.Abs(i.cx - avgX) + Math.Abs(i.cy - avgY)).First();

            return (closest.cx, closest.cy, "", closest.x, closest.y, closest.w, closest.h);
        }
    }

    /// <summary>
    /// 战斗中持续索敌循环：在战斗过程中持续尝试面朝敌人。
    /// 受 EnableCombatTargeting 配置项控制总开关。
    /// 当 SkipSeek 为 true 时（如部分角色重击索敌期间）跳过本帧。
    /// </summary>
    /// <param name="ct">取消令牌</param>
    /// <param name="isFightEnd">战斗是否已结束（外部标志，为 true 时退出循环）</param>
    public static async Task ContinuousTargetingLoopAsync(
        CancellationToken ct,
        Func<bool>? isFightEnd = null)
    {
        var dpi = TaskContext.Instance().DpiScale;
        var visConfig = GetVisualRecognitionConfig();
        var frameIntervalMs = visConfig.TargetingDetectionInterval;
        var drawResults = visConfig.DrawRecognitionResults;
        var lockLostWaitTime = visConfig.LockLostWaitTime;
        var endFightWhenNoTargetSeconds = visConfig.EndFightWhenNoTargetSeconds;  // 无目标自动结束战斗（秒），0 不生效
        DateTime? lastSeenTargetTime = null;  // 最后找到目标（血条或伤害数字）的时间（null = 从未找到）
        // 取自截图区域，收尾清理时截图已释放，所以单独保存
        IMaskWindowDrawingBoard drawingBoard = NullMaskWindowDrawingBoard.Instance;

        try
        {
            while (!ct.IsCancellationRequested && !(isFightEnd?.Invoke() ?? false))
            {
                // 快速路径：排他计数 > 0 时跳过本轮，避免不必要的截图开销
                if (Volatile.Read(ref _skipSeekCount) > 0)
                {
                    await Task.Delay(frameIntervalMs, ct);
                    continue;
                }

                using (var capture = CaptureToRectArea())
                {
                    drawingBoard = capture.DrawingBoard;
                    int preAimX = (int)(capture.Width * 0.5);
                    int preAimY = (int)(capture.Height * (480.0 / 1080.0));

                    // 不在主界面时跳过本轮（避免菜单/地图/对话等界面下误操作；秘境中左上角没有派蒙图标不算主界面）
                    if (!Bv.IsInMainUi(capture) && !Bv.IsInDomain(capture))
                    {
                        await Task.Delay(frameIntervalMs, ct);
                        continue;
                    }

                    // 1. 血条识别：检测红色血条并过滤左侧 UI 区域 (x > 200)
                    var bars = FindBloodBars(capture);
                    var valid = bars.Where(b => b.x > (int)(200 * AssetScale)).ToList();

                    var drawList = new List<MaskWindowDrawingShape>();

                    bool hasLegendaryBar = valid.Any(b => IsLegendaryBar(b.x, b.y));

                    // 传奇血条（固定位置大血条）存在视为战斗进行中，刷新"目标最后可见时间"，
                    // 避免"无目标自动结束战斗"在传奇血条仍可见时误触发
                    if (hasLegendaryBar) lastSeenTargetTime = DateTime.UtcNow;

                    // 2. 血条追踪：存在有效普通血条且无传奇时，朝最近血条方向移动鼠标
                    if (valid.Count > 0 && !hasLegendaryBar)
                    {
                        lastSeenTargetTime = DateTime.UtcNow;
                        var nearest = valid.OrderBy(b =>
                            Math.Abs((b.x + b.width / 2) - preAimX) +
                            Math.Abs((b.y + b.height / 2) - preAimY)).First();
                        var offsetX = (nearest.x + nearest.width / 2) - preAimX;
                        var offsetY = (nearest.y + nearest.height / 2) - preAimY;
                        lock (_seekLock)
                        {
                            if (_skipSeekCount > 0) continue;
                            InputHub.Foreground.Mouse.MoveMouseBy(
                                (int)(offsetX * 0.35 * dpi), (int)(offsetY * 0.25 * dpi));
                        }

                        // 叠加层：最近血条绿色粗框，其余红色细框
                        if (drawResults)
                        {
                            foreach (var b in valid)
                            {
                                var rect = new OpenCvSharp.Rect(b.x, b.y, b.width, b.height);
                                bool isTarget = b.x == nearest.x && b.y == nearest.y &&
                                                b.width == nearest.width && b.height == nearest.height;
                                drawList.Add(capture.ToMaskWindowDrawingRect(rect,
                                    isTarget
                                        ? _targetPen
                                        : null));
                            }
                        }
                    }
                    else
                    {
                        // 3. 伤害数字追踪：血条无效时尝试通过伤害数字/反应文字定位
                        var damageResult = FindDamageNumber(capture);
                        if (damageResult.HasValue)
                        {
                            var (dcx, dcy, _, dx, dy, dw, dh) = damageResult.Value;
                            lastSeenTargetTime = DateTime.UtcNow;
                            var offsetX = dcx - preAimX;
                            var offsetY = dcy - preAimY;
                            lock (_seekLock)
                            {
                                if (_skipSeekCount > 0) continue;
                                InputHub.Foreground.Mouse.MoveMouseBy(
                                    (int)(offsetX * 0.35 * dpi), (int)(offsetY * 0.25 * dpi));
                            }

                            // 叠加层：伤害数字区域绿色框
                            if (drawResults)
                            {
                                drawList.Add(capture.ToMaskWindowDrawingRect(
                                    new OpenCvSharp.Rect(dx, dy, dw, dh),
                                    _targetPen));
                            }
                        }

                        // 4. 脱锁旋转：血条和伤害数字都找不到时，脱锁等待后旋转视角
                        if (!damageResult.HasValue)
                        {
                            // 从未找到过目标，或距离上次找到已超过脱锁等待时间 → 开始旋转
                            if (!lastSeenTargetTime.HasValue ||
                                (DateTime.UtcNow - lastSeenTargetTime.Value).TotalSeconds >= lockLostWaitTime)
                            {
                                lock (_seekLock)
                                {
                                    if (_skipSeekCount > 0) continue;
                                    InputHub.Foreground.Mouse.MoveMouseBy((int)(250 * dpi), 0);
                                }
                            }
                        }
                    }

                    // 5. 无目标自动结束战斗：连续 endFightWhenNoTargetSeconds 秒未检测到敌人血条或伤害数字时主动结束
                    // 仅在曾识别到目标后开始计时（lastSeenTargetTime.HasValue），避免战斗刚开打、尚未识别到目标时误结束
                    if (endFightWhenNoTargetSeconds > 0 && lastSeenTargetTime.HasValue &&
                        (DateTime.UtcNow - lastSeenTargetTime.Value).TotalSeconds >= endFightWhenNoTargetSeconds)
                    {
                        if (!AutoFightTask.NoTargetEndRequested)
                        {
                            Logger.LogInformation("持续索敌：连续{Seconds}秒未检测到敌人血条或伤害数字，主动结束战斗",
                                endFightWhenNoTargetSeconds);
                        }
                        if (FightExecutionContext.Current.Value is { UseAsyncFinishDetect: true } fight)
                            fight.TryRequestEnd(FightEndReason.NoTarget);
                        else
                            AutoFightTask.NoTargetEndRequested = true;
                        break;
                    }

                    // 提交叠加层
                    drawingBoard.Set("ContinuousTargeting", drawList);
                }

                // 按配置的索敌识别间隔等待
                await Task.Delay(frameIntervalMs, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try
            {
                // 单场策略的按键归输入作用域管理，避免释放宿主按键。
                if (FightExecutionContext.Current.Value == null) InputHub.ReleaseAll();
                await Task.Delay(50, CancellationToken.None);
                if (FightExecutionContext.Current.Value?.ExternalToken.IsCancellationRequested != true)
                    InputHub.Foreground.Mouse.MiddleButtonClick();
            }
            finally
            {
                drawingBoard.Clear("ContinuousTargeting");
            }
        }
    }

    // ============================================================
    /// <summary>
    /// 返回相对屏幕中心的箭头角度（右为 0°，图像 Y 轴向下，范围 (-180, 180]）。
    /// 可选的外接矩形按相同顺序追加，使用源图坐标。
    /// </summary>
    public static List<double> FindRedArrowAngles(ImageRegion? existingCapture = null, List<Rect>? arrowRects = null)
    {
        var selfCapture = existingCapture == null ? CaptureToRectArea() : null;
        using (selfCapture)
        {
            var image = existingCapture ?? selfCapture!;
            return AnalyzeRedArrows(image.SrcMat, arrowRects);
        }
    }

    private const double BaseWidth = 1920.0;
    private const double BaseHeight = 1080.0;
    private const double EllipseCx = 959.95;
    private const double EllipseCy = 515.57;
    private const double EllipseA = 508.23;
    private const double EllipseB = 423.47;
    private const double BandInnerOffset = -18.0;
    private const double BandOuterOffset = 22.0;

    // ==================== 形态判定阈值（1080p 逻辑坐标系，来源：ring_fit.json） ====================
    private const int MinComponentArea = 10;            // 排除孤立噪点（单箭头典型面积 269~397，半截裂开约 58~185）
    private const double InnerMinOffset = -18.0;        // 内尖最小允许径向偏移
    private const double InnerMaxOffset = -4.0;         // 内尖最大允许径向偏移
    private const double OuterMinOffset = 5.5;          // 外尖最小允许径向偏移（兼容正上方 -90° 倒计时轻压暗）
    private const double OuterMaxOffset = 20.5;         // 外尖最大允许径向偏移
    private const double MinWaistWidth = 18.0;          // 切向最小腰宽（单箭头实测 23.3~32.6px）
    private const int HpBarMaxHeight = 12;              // 水平怪物血条高度上限
    private const int HpBarMinWidth = 38;               // 水平怪物血条宽度下限
    private const double PairMaxAngleDiffRad = 0.105;   // innerOnly + outerOnly 配对最大角度差（约 6°）
    private const double HpBandAngleWindowRad = 0.07;   // 血条遮挡判定角度窗（约 4°）
    private const int HpBandMinPixels = 5;              // 血条遮挡判定最小血条像素数

    private static readonly Dictionary<(int Width, int Height), RingScanPlan> ScanPlanCache = new();
    private static readonly Lazy<(RowSpan[] BaseSpans, BandPixelGeo[] GeoLut)> Base1080pGeometry =
        new(BuildBase1080pGeometry);

    private readonly record struct RowSpan(int LogicalY, int SrcY, int LogicalXStart, int LogicalXEnd, int LutBaseOffset);
    private readonly record struct BandPixelGeo(float RadialOffset, float EllipseDist, float EllipsePhi);
    private sealed record RingScanPlan(double ScaleX, double ScaleY, RowSpan[] Spans, int[] LogicalToSrcX);

    // 只记录真实命中的 LUT 下标。同一游程内下标差即横坐标差，无需另租 X/Y 数组。
    private struct PixelRun
    {
        public int Y, X0, X1, HitStart, HitCount;
    }

    private struct ArrowCompStat
    {
        public double PhiScreen, PhiEllipse;
        public int MinX, MaxX, MinY, MaxY;
        public bool HasInner, HasOuter;
    }

    internal static unsafe List<double> AnalyzeRedArrows(Mat src, List<Rect>? arrowRects = null)
    {
        if (src == null || src.Empty() || src.Data == IntPtr.Zero || src.Depth() != MatType.CV_8U || src.Channels() < 3)
            return new List<double>();

        int channels = src.Channels();
        var plan = GetOrCreateScanPlan(src.Width, src.Height);
        var xMap = plan.LogicalToSrcX;
        var hits = System.Buffers.ArrayPool<int>.Shared.Rent(4096);
        var hp = System.Buffers.ArrayPool<int>.Shared.Rent(2048);
        var runs = System.Buffers.ArrayPool<PixelRun>.Shared.Rent(1024);
        int hitCount = 0, hpCount = 0, runCount = 0;
        try
        {
            byte* data = (byte*)src.Data;
            long step = src.Step();
            foreach (ref readonly var span in plan.Spans.AsSpan())
            {
                byte* row = data + span.SrcY * step;
                int start = hitCount, first = 0, last = -1;
                for (int x = span.LogicalXStart; x <= span.LogicalXEnd; x++)
                {
                    byte* p = row + (long)xMap[x] * channels;
                    byte b = p[0], g = p[1], r = p[2];
                    // 血条色域与箭头重叠，必须优先分流。
                    if (IsHpBarPixel(b, g, r))
                    {
                        if (hpCount == hp.Length) GrowIntArray(ref hp, hpCount);
                        hp[hpCount++] = span.LutBaseOffset + x - span.LogicalXStart;
                    }
                    else if (IsRedArrowPixel(b, g, r))
                    {
                        if (last >= 0 && x - last > 2)
                        {
                            AppendRun(ref runs, ref runCount, span.LogicalY, first, last, start, hitCount - start);
                            start = hitCount;
                        }
                        if (start == hitCount) first = x;
                        last = x;
                        EnsureHitCapacity(ref hits, hitCount);
                        hits[hitCount++] = span.LutBaseOffset + x - span.LogicalXStart;
                    }
                }
                if (start < hitCount)
                    AppendRun(ref runs, ref runCount, span.LogicalY, first, last, start, hitCount - start);
            }

            return runCount == 0 ? new List<double>() :
                GroupArrows(plan, runs, runCount, hits, hp, hpCount, arrowRects);
        }
        finally
        {
            GC.KeepAlive(src);
            System.Buffers.ArrayPool<int>.Shared.Return(hits);
            System.Buffers.ArrayPool<int>.Shared.Return(hp);
            System.Buffers.ArrayPool<PixelRun>.Shared.Return(runs);
        }
    }

    private static List<double> GroupArrows(RingScanPlan plan, PixelRun[] runs, int runCount,
        int[] hits, int[] hp, int hpCount, List<Rect>? arrowRects)
    {
        var geoLut = Base1080pGeometry.Value.GeoLut;
        var parent = System.Buffers.ArrayPool<int>.Shared.Rent(runCount);
        var head = System.Buffers.ArrayPool<int>.Shared.Rent(runCount);
        var next = System.Buffers.ArrayPool<int>.Shared.Rent(runCount);
        var halves = System.Buffers.ArrayPool<ArrowCompStat>.Shared.Rent(runCount);
        try
        {
            // 扫描线仅连接前两行内水平距离不超过 2 的游程。
            for (int i = 0; i < runCount; i++) parent[i] = i;

            int winStart = 0;
            for (int i = 0; i < runCount; i++)
            {
                int yi = runs[i].Y;
                int x0i = runs[i].X0;
                int x1i = runs[i].X1;

                while (winStart < i && runs[winStart].Y < yi - 2)
                {
                    winStart++;
                }

                for (int j = winStart; j < i; j++)
                {
                    if (x0i <= runs[j].X1 + 2 && runs[j].X0 <= x1i + 2)
                    {
                        int ri = FindRoot(parent, i);
                        int rj = FindRoot(parent, j);
                        if (ri != rj)
                        {
                            parent[ri] = rj;
                        }
                    }
                }
            }

            Array.Fill(head, -1, 0, runCount);
            for (int i = runCount - 1; i >= 0; i--)
            {
                int root = FindRoot(parent, i);
                next[i] = head[root];
                head[root] = i;
            }

            var result = new List<double>();
            int count = 0;
            for (int i = 0; i < runCount; i++)
            {
                if (head[i] < 0 || !TryMeasureArrow(head[i], next, runs, hits, geoLut, out var stat)) continue;
                if (stat.HasInner && stat.HasOuter)
                    EmitArrow(stat, stat, plan, result, arrowRects);
                else
                    halves[count++] = stat;
            }

            // 配对后清除对应标志，避免重复配对或再次触发遮挡兜底。
            for (int i = 0; i < count; i++)
            {
                ref var inner = ref halves[i];
                if (!inner.HasInner) continue;
                for (int j = 0; j < count; j++)
                {
                    ref var outer = ref halves[j];
                    if (!outer.HasOuter || Math.Abs(AngleDiff(inner.PhiEllipse, outer.PhiEllipse)) > PairMaxAngleDiffRad)
                        continue;
                    EmitArrow(inner, outer, plan, result, arrowRects);
                    inner.HasInner = outer.HasOuter = false;
                    break;
                }
            }

            for (int i = 0; hpCount >= HpBandMinPixels && i < count; i++)
            {
                ref var half = ref halves[i];
                if (!half.HasInner && !half.HasOuter) continue;
                if (HasHpInBandFast(hp, hpCount, geoLut, half.PhiEllipse,
                    half.HasInner ? 2 : (float)BandInnerOffset, half.HasInner ? (float)BandOuterOffset : -2))
                    EmitArrow(half, half, plan, result, arrowRects);
            }
            return result;
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(parent);
            System.Buffers.ArrayPool<int>.Shared.Return(head);
            System.Buffers.ArrayPool<int>.Shared.Return(next);
            System.Buffers.ArrayPool<ArrowCompStat>.Shared.Return(halves);
        }
    }

    private static bool TryMeasureArrow(int first, int[] next, PixelRun[] runs, int[] hits,
        BandPixelGeo[] geoLut, out ArrowCompStat stat)
    {
        stat = default;
        int area = 0;
        for (int k = first; k != -1; k = next[k]) area += runs[k].HitCount;
        if (area < MinComponentArea) return false;

        double sumX = 0, sumY = 0;
        int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
        float minOff = float.MaxValue, maxOff = float.MinValue;

        for (int k = first; k != -1; k = next[k])
        {
            PixelRun run = runs[k];
            int start = run.HitStart;
            int end = start + run.HitCount;
            for (int h = start; h < end; h++)
            {
                int px = run.X0 + hits[h] - hits[start];
                int py = run.Y;
                sumX += px;
                sumY += py;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;

                float off = geoLut[hits[h]].RadialOffset;
                if (off < minOff) minOff = off;
                if (off > maxOff) maxOff = off;
            }
        }

        int bw = maxX - minX + 1;
        int bh = maxY - minY + 1;
        // 排除落入环带正中的水平怪物血条（典型尺寸 40~85 × 4~11px）
        if (bh <= HpBarMaxHeight && bw >= HpBarMinWidth)
        {
            return false;
        }

        double meanX = sumX / area;
        double meanY = sumY / area;
        // 外部返回角度仍以屏幕中心 (960, 540) 为参考，100% 兼容原有下游逻辑
        double phiScreen = Math.Atan2(meanY - BaseHeight * 0.5, meanX - BaseWidth * 0.5);
        double phiEllipse = Math.Atan2(meanY - EllipseCy, meanX - EllipseCx);

        const int RadialBinCount = 24;
        Span<double> binMinDphi = stackalloc double[RadialBinCount];
        Span<double> binMaxDphi = stackalloc double[RadialBinCount];
        Span<double> binDistSum = stackalloc double[RadialBinCount];
        Span<int> binPixCnt = stackalloc int[RadialBinCount];

        // 计算 2px 径向分箱最大腰宽 MaxW
        for (int b = 0; b < RadialBinCount; b++)
        {
            binMinDphi[b] = double.MaxValue;
            binMaxDphi[b] = double.MinValue;
            binDistSum[b] = 0;
            binPixCnt[b] = 0;
        }

        for (int k = first; k != -1; k = next[k])
        {
            PixelRun run = runs[k];
            int start = run.HitStart;
            int end = start + run.HitCount;
            for (int h = start; h < end; h++)
            {
                BandPixelGeo geo = geoLut[hits[h]];
                double dphi = AngleDiff(geo.EllipsePhi, phiEllipse);
                int bin = (int)((geo.RadialOffset + 20.0f) * 0.5f);
                if ((uint)bin >= RadialBinCount) continue;

                if (dphi < binMinDphi[bin]) binMinDphi[bin] = dphi;
                if (dphi > binMaxDphi[bin]) binMaxDphi[bin] = dphi;
                binDistSum[bin] += geo.EllipseDist;
                binPixCnt[bin]++;
            }
        }

        double maxW = 0;
        for (int b = 0; b < RadialBinCount; b++)
        {
            if (binPixCnt[b] >= 2)
            {
                double meanD = binDistSum[b] / binPixCnt[b];
                double wVal = (binMaxDphi[b] - binMinDphi[b]) * meanD;
                if (wVal > maxW) maxW = wVal;
            }
        }

        bool hasInner = minOff >= InnerMinOffset && minOff <= InnerMaxOffset && maxW >= MinWaistWidth;
        bool hasOuter = maxOff >= OuterMinOffset && maxOff <= OuterMaxOffset && maxW >= MinWaistWidth;

        if (!hasInner && !hasOuter)
        {
            return false;
        }

        stat = new ArrowCompStat
        {
            PhiScreen = phiScreen,
            PhiEllipse = phiEllipse,
            MinX = minX,
            MaxX = maxX,
            MinY = minY,
            MaxY = maxY,
            HasInner = hasInner,
            HasOuter = hasOuter
        };

        return true;
    }

    private static bool IsHpBarPixel(byte b, byte g, byte r) =>
        Math.Abs(r - 255) <= 5 && Math.Abs(g - 90) <= 5 && Math.Abs(b - 90) <= 5;

    private static bool IsRedArrowPixel(byte b, byte g, byte r) =>
        r > 240 && g >= 40 && g <= 115 && b >= 70 && b <= 138 &&
        b - g >= -15 && r - g >= 110 && r - b >= 110;

    private static bool HasHpInBandFast(
        int[] hpLutIdx, int hpCount, BandPixelGeo[] geoLut,
        double targetPhiEllipse, float minOff, float maxOff)
    {
        int matched = 0;
        for (int i = 0; i < hpCount; i++)
        {
            BandPixelGeo geo = geoLut[hpLutIdx[i]];
            if (geo.RadialOffset < minOff || geo.RadialOffset > maxOff) continue;
            if (Math.Abs(AngleDiff(geo.EllipsePhi, targetPhiEllipse)) <= HpBandAngleWindowRad)
            {
                if (++matched >= HpBandMinPixels) return true;
            }
        }
        return false;
    }

    private static void EmitArrow(
        in ArrowCompStat primary, in ArrowCompStat secondary,
        RingScanPlan plan, List<double> angles, List<Rect>? arrowRects)
    {
        double degrees = primary.PhiScreen * (180.0 / Math.PI);
        angles.Add(degrees <= -180 ? 180 : degrees);
        if (arrowRects != null)
        {
            int lx0 = Math.Min(primary.MinX, secondary.MinX);
            int ly0 = Math.Min(primary.MinY, secondary.MinY);
            int lx1 = Math.Max(primary.MaxX, secondary.MaxX);
            int ly1 = Math.Max(primary.MaxY, secondary.MaxY);

            int sx0 = (int)Math.Round(lx0 * plan.ScaleX);
            int sy0 = (int)Math.Round(ly0 * plan.ScaleY);
            int sw = Math.Max(1, (int)Math.Round((lx1 - lx0 + 1) * plan.ScaleX));
            int sh = Math.Max(1, (int)Math.Round((ly1 - ly0 + 1) * plan.ScaleY));
            arrowRects.Add(new Rect(sx0, sy0, sw, sh));
        }
    }

    private static int FindRoot(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static double AngleDiff(double a, double b)
    {
        double d = a - b;
        if (d > Math.PI) d -= 2.0 * Math.PI;
        else if (d < -Math.PI) d += 2.0 * Math.PI;
        return d;
    }

    private static RingScanPlan GetOrCreateScanPlan(int w, int h)
    {
        lock (ScanPlanCache)
        {
            if (ScanPlanCache.TryGetValue((w, h), out var cached)) return cached;
            var baseSpans = Base1080pGeometry.Value.BaseSpans;
            double scaleX = w / BaseWidth;
            double scaleY = h / BaseHeight;

            var xMap = new int[(int)BaseWidth];
            for (int lx = 0; lx < xMap.Length; lx++)
            {
                int sx = (int)Math.Round(lx * scaleX);
                if (sx >= w) sx = w - 1;
                xMap[lx] = sx;
            }

            var spans = new RowSpan[baseSpans.Length];
            for (int i = 0; i < baseSpans.Length; i++)
            {
                RowSpan bs = baseSpans[i];
                int sy = (int)Math.Round(bs.LogicalY * scaleY);
                if (sy >= h) sy = h - 1;
                spans[i] = new RowSpan(bs.LogicalY, sy, bs.LogicalXStart, bs.LogicalXEnd, bs.LutBaseOffset);
            }

            var plan = new RingScanPlan(scaleX, scaleY, spans, xMap);
            if (ScanPlanCache.Count >= 16) ScanPlanCache.Clear();
            ScanPlanCache.Add((w, h), plan);
            return plan;
        }
    }

    private static (RowSpan[] BaseSpans, BandPixelGeo[] GeoLut) BuildBase1080pGeometry()
    {
        const int w = 1920;
        const int h = 1080;
        var spanList = new List<RowSpan>(1800);
        var geoList = new List<BandPixelGeo>(120000);

        int yMin = Math.Max(0, (int)Math.Floor(EllipseCy - EllipseB - BandOuterOffset - 2));
        int yMax = Math.Min(h - 1, (int)Math.Ceiling(EllipseCy + EllipseB + BandOuterOffset + 2));

        for (int y = yMin; y <= yMax; y++)
        {
            double dy = y - EllipseCy;
            bool inSeg = false;
            int segStart = 0;
            int lutStart = 0;

            for (int x = 0; x < w; x++)
            {
                double dx = x - EllipseCx;
                double d = Math.Sqrt(dx * dx + dy * dy);
                // 同一射线上，椭圆交点距离为 d / sqrt((dx/a)^2 + (dy/b)^2)。
                double norm = Math.Sqrt(dx * dx / (EllipseA * EllipseA) + dy * dy / (EllipseB * EllipseB));
                double off = d - d / norm;

                bool inside = off >= BandInnerOffset && off <= BandOuterOffset;
                if (inside)
                {
                    if (!inSeg)
                    {
                        inSeg = true;
                        segStart = x;
                        lutStart = geoList.Count;
                    }
                    geoList.Add(new BandPixelGeo((float)off, (float)d, (float)Math.Atan2(dy, dx)));
                }
                else if (inSeg)
                {
                    spanList.Add(new RowSpan(y, y, segStart, x - 1, lutStart));
                    inSeg = false;
                }
            }

            if (inSeg)
            {
                spanList.Add(new RowSpan(y, y, segStart, w - 1, lutStart));
            }
        }

        return (spanList.ToArray(), geoList.ToArray());
    }

    private static void AppendRun(
        ref PixelRun[] runs, ref int runCount,
        int y, int x0, int x1, int hitStart, int hitCount)
    {
        if (runCount >= runs.Length)
        {
            var next = System.Buffers.ArrayPool<PixelRun>.Shared.Rent(runs.Length * 2);
            Array.Copy(runs, next, runCount);
            System.Buffers.ArrayPool<PixelRun>.Shared.Return(runs);
            runs = next;
        }
        runs[runCount++] = new PixelRun
        {
            Y = y,
            X0 = x0,
            X1 = x1,
            HitStart = hitStart,
            HitCount = hitCount
        };
    }

    private static void EnsureHitCapacity(ref int[] hits, int hitCount)
    {
        if (hitCount == hits.Length) GrowIntArray(ref hits, hitCount);
    }

    private static void GrowIntArray(ref int[] buffer, int count)
    {
        var larger = System.Buffers.ArrayPool<int>.Shared.Rent(buffer.Length * 2);
        Array.Copy(buffer, larger, count);
        System.Buffers.ArrayPool<int>.Shared.Return(buffer);
        buffer = larger;
    }
}
