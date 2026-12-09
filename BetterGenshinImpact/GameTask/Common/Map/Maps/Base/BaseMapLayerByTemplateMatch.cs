using System;
using System.Collections.Generic;
//using System.Diagnostics;
using System.IO;
//using System.Linq;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using OpenCvSharp;
using System.Text.Json.Serialization;
using BetterGenshinImpact.Core.Recognition.OpenCv.TemplateMatch;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.Common.Map.Maps.Base;

using static MiniMapMatchConfig;
public class BaseMapLayerByTemplateMatch
{
    public string LayerGroupId { get; set; } = string.Empty;
    public string LayerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public float Scale { get; set; } = 1;
    public int Floor { get; set; } = 0;
    public float Top { get; set; } = 0;
    public float Left { get; set; } = 0;
    public bool IsOverSize  { get; set; } = false;
    [JsonIgnore]
    public required FastSqDiffMatcher CoarseColorMatcher; // 小尺寸彩图
    [JsonIgnore]
    public Mat FineGrayMap = new Mat(); // 大尺寸灰度图
    
    /// <summary>
    /// 加载本层的贴图资源
    /// </summary>
    /// <returns>两张贴图都加载成功返回 true；任一缺失返回 false，由调用方跳过该层</returns>
    public bool LoadLayer(string layerDir)
    {
        SpeedTimer speedTimer = new($"加载 {LayerId} 地图图片");
        var colorMapFileName = LayerId + "_color" + ".webp";
        var colorMapPath = Path.Combine(layerDir, colorMapFileName);
        var coarseColorMap = Bv.ImRead(colorMapPath);
        if (coarseColorMap is null)
        {
            Warn("彩色分层地图 {LayerId} 缺失（{File}），跳过该层", LayerId, colorMapFileName);
            return false;
        }
        try
        {
            CoarseColorMatcher = new FastSqDiffMatcher(coarseColorMap, new Size(52, 52));
            speedTimer.Record("粗匹配用彩图");
            var grayMapFileName = LayerId + "_gray" + (IsOverSize ? ".png" : ".webp");
            var grayMapPath = Path.Combine(layerDir, grayMapFileName);
            FineGrayMap = Bv.ImRead(grayMapPath, ImreadModes.Grayscale);
            if (FineGrayMap is null || FineGrayMap.Empty())
            {
                Warn("灰度分层地图 {LayerId} 缺失（{File}），跳过该层", LayerId, grayMapFileName);
                return false;
            }
            speedTimer.Record("精确匹配用灰度图");
            speedTimer.DebugPrint();
            return true;
        }
        catch (Exception e)
        {
            // 贴图损坏、尺寸不合法等情况不应该让整张地图的所有图层一起失效
            Warn(e, "分层地图 {LayerId} 加载失败，跳过该层", LayerId);
            FineGrayMap = new Mat();
            return false;
        }
        finally
        {
            // FastSqDiffMatcher 内部已 Split 出自己的副本，原始彩图在匹配器创建后即可释放
            coarseColorMap.Dispose();
        }
    }

    /// <summary>
    /// 安全取用日志器：地图加载有可能发生在 App 宿主之外（离线校验/测试），此时 TaskControl.Logger 会抛空引用。
    /// </summary>
    private static ILogger? SafeLogger
    {
        get
        {
            try
            {
                return TaskControl.Logger;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private static void Warn(string message, params object?[] args)
    {
        var logger = SafeLogger;
        if (logger is null)
        {
            System.Diagnostics.Debug.WriteLine("[MapLayer] " + message);
            Console.WriteLine("[MapLayer] " + message);
            return;
        }
        logger.LogWarning(message, args);
    }

    private static void Warn(Exception e, string message, params object?[] args)
    {
        var logger = SafeLogger;
        if (logger is null)
        {
            System.Diagnostics.Debug.WriteLine("[MapLayer] " + message + " :: " + e.Message);
            Console.WriteLine("[MapLayer] " + message + " :: " + e.Message);
            return;
        }
        logger.LogWarning(e, message, args);
    }

    public static List<BaseMapLayerByTemplateMatch> LoadLayers(SceneBaseMapByTemplateMatch sceneBaseMap)
    {
        var layers = new List<BaseMapLayerByTemplateMatch>();
        var layerDir = Path.Combine(Global.Absolute(@"Assets\Map\"), sceneBaseMap.Type.ToString());
        if (!Directory.Exists(layerDir))
        {
            return layers;
        }
        // TemplateMatch 描述文件统一放在场景目录顶层；子目录可能包含 SIFT 等其他格式的 JSON 清单。
        var jsonFiles = Directory.GetFiles(layerDir, "*.json", SearchOption.TopDirectoryOnly);
        foreach (var jsonFile in jsonFiles)
        {
            List<BaseMapLayerByTemplateMatch>? tempLayers;
            try
            {
                var json = File.ReadAllText(jsonFile);
                // 缺字段按默认值处理即可，这里只关心整份清单解析失败（例如手改坏了）
                tempLayers = JsonSerializer.Deserialize<List<BaseMapLayerByTemplateMatch>>(json);
            }
            catch (Exception e)
            {
                Warn(e, "分层地图清单 {File} 解析失败，已跳过", Path.GetFileName(jsonFile));
                continue;
            }
            if (tempLayers is null)
            {
                Warn("分层地图清单 {File} 内容为空，已跳过", Path.GetFileName(jsonFile));
                continue;
            }
            layers.AddRange(tempLayers);
        }

        var usable = new List<BaseMapLayerByTemplateMatch>(layers.Count);
        foreach (var layer in layers)
        {
            if (layer.LoadLayer(layerDir))
            {
                usable.Add(layer);
            }
        }
        var skipped = layers.Count - usable.Count;
        if (skipped > 0)
        {
            Warn("地图 {Type}: 共 {Total} 个分层，跳过 {Skipped} 个（缺少贴图或加载失败），实际参与匹配 {Usable} 个",
                sceneBaseMap.Type, layers.Count, skipped, usable.Count);
        }
        return usable;
    }
    
    public (Point2f, double) RoughMatch(Mat[] maskedMiniMaps, Mat maskF)
    {
        var (pos, val) = CoarseColorMatcher.Match(maskedMiniMaps, maskF);
        return (MapToWorld(pos, RoughZoom, RoughSize), val);
    }

    public (Point2f, double) RoughMatch(Mat[] maskedMiniMaps, Mat maskF, Point2f preLoc, int[]? channels = null)
    {
        var rect = GetLocalRoughRect(preLoc);
        if (rect.Width < RoughSize || rect.Height < RoughSize)
        {
            return (default, -1);
        }
        var (pos, val) = CoarseColorMatcher.Match(maskedMiniMaps, maskF, rect, channels);
        return (MapToWorld(rect.TopLeft + pos, RoughZoom, RoughSize), val);
    }
    
    // 精确匹配直接返回世界坐标
    public (Point2f, double) ExactMatch(Mat miniMap, Mat mask, Point2f preLoc, TemplateMatchModes mode = TemplateMatchModes.SqDiff)
    {
        var (worldPos, _, value) = ExactMatchWithLoc(miniMap, mask, preLoc, mode);
        return (worldPos, value);
    }

    /// <summary>返回原精匹配的世界坐标、底图整数峰左上角和 SqDiff 值。</summary>
    internal (Point2f WorldPos, Point IntOrigin, double Value) ExactMatchWithLoc(
        Mat miniMap, Mat mask, Point2f preLoc, TemplateMatchModes mode = TemplateMatchModes.SqDiff)
    {
        var rect = GetLocalFineRect(preLoc);
        if (rect.Width < ExactSize || rect.Height < ExactSize)
        {
            return (default, default, -1);
        }

        using var bigMap = new Mat(FineGrayMap, rect);
        var (pos, intLoc, val) = TemplateMatchHelper.MatchTemplateSubPixWithLoc(bigMap, miniMap, mode, mask);
        return (MapToWorld(rect.TopLeft + pos, ExactZoom, ExactSize), rect.TopLeft + intLoc, val);
    }

    /// <summary>从精匹配的真实整数峰读取补丁，核对掩膜内灰度结构。</summary>
    internal StructuralGateResult EvaluateExactStructuralGate(Mat miniMapExact, Mat maskExact, Point intOrigin)
    {
        using var patch = new Mat(FineGrayMap, new Rect(intOrigin, miniMapExact.Size()));
        return HighPassZnccMatcher.ComputeMaskedPearson(patch, miniMapExact, maskExact);
    }

    /// <summary>检查锚点附近的粗图搜索框是否能容纳模板。</summary>
    internal bool CoversLocalSearch(Point2f worldPos)
    {
        var rect = GetLocalRoughRect(worldPos);
        return rect.Width >= RoughSize && rect.Height >= RoughSize;
    }

    /// <summary>仅对锚点附近的粗图窗口转灰和高通，返回粗定位及同层峰差。</summary>
    internal (Point2f WorldPos, float Score, float IntraMargin) RoughMatchHighPassZncc(
        Mat tplRoughHp, Mat maskRoughF, Point2f anchorWorld)
    {
        var rect = GetLocalRoughRect(anchorWorld);
        if (rect.Width < RoughSize || rect.Height < RoughSize)
        {
            return default;
        }

        int pad = RoughHighPassKernelSize / 2;
        var padded = new Rect(rect.X - pad, rect.Y - pad, rect.Width + 2 * pad, rect.Height + 2 * pad)
            .Intersect(new Rect(0, 0, CoarseColorMatcher.Source[0].Width, CoarseColorMatcher.Source[0].Height));
        using var color = ReadCoarseColor(padded);
        using var gray = new Mat();
        Cv2.CvtColor(color, gray, ColorConversionCodes.BGR2GRAY);
        using var highPass = HighPassZnccMatcher.ComputeHighPassFloat(gray, RoughHighPassKernelSize);
        SuppressCoarsePaddingSeams(gray, highPass, pad);
        using var source = new Mat(highPass, new Rect(rect.TopLeft - padded.TopLeft, rect.Size));
        var (pos, score, margin) = HighPassZnccMatcher.MatchMaskedZncc(source, tplRoughHp, maskRoughF, 2f, 6, out _);
        return score > 0f ? (MapToWorld(rect.TopLeft + pos, RoughZoom, RoughSize), score, margin) : default;
    }

    /// <summary>在精图局部窗口中降采样匹配，恢复原始精图像素坐标后转成世界坐标。</summary>
    internal (Point2f WorldPos, float Score) ExactMatchHighPassZncc(
        Mat tplFine2Hp, Mat maskFine2F, Point2f roughWorldPos)
    {
        var rect = GetLocalFineRect(roughWorldPos);
        if (rect.Width < ExactSize || rect.Height < ExactSize)
        {
            return default;
        }

        const int step = FineHighPassDownsample;
        int pad = FineHighPassKernelSize / 2 * step;
        int left = Math.Min(pad, rect.X) / step * step;
        int top = Math.Min(pad, rect.Y) / step * step;
        // 两端沿用同一个 2×2 采样网格，边缘不足一格时舍弃该格。
        int width = (left + rect.Width + Math.Min(pad, FineGrayMap.Width - rect.Right)) / step;
        int height = (top + rect.Height + Math.Min(pad, FineGrayMap.Height - rect.Bottom)) / step;
        using var source = new Mat(FineGrayMap, new Rect(rect.X - left, rect.Y - top, width * step, height * step));
        using var gray = new Mat();
        Cv2.Resize(source, gray, new Size(width, height), interpolation: InterpolationFlags.Area);
        using var highPass = HighPassZnccMatcher.ComputeHighPassFloat(gray, FineHighPassKernelSize);
        using var search = new Mat(highPass, new Rect(left / step, top / step, rect.Width / step, rect.Height / step));
        var (pos, score, _) = HighPassZnccMatcher.MatchMaskedZncc(search, tplFine2Hp, maskFine2F, 2f, 6, out _);

        // 底图与模板的 2×2 采样中心都偏移半像素，换算左上角时恰好抵消。
        var origin = rect.TopLeft + new Point2f(pos.X * step, pos.Y * step);
        return score > 0f ? (MapToWorld(origin, ExactZoom, ExactSize), score) : default;
    }

    /// <summary>比较粗图对齐补丁的掩膜内通道均值，去掉三个通道共享的亮度偏移。</summary>
    internal double GetRoughChromaDifference(Point2f worldPos, Mat mask, Scalar templateMean)
    {
        var center = WorldToMap(worldPos, RoughZoom);
        var rect = GetRect(center, 0, RoughSize);
        if (rect.X < 0 || rect.Y < 0 || rect.Right > CoarseColorMatcher.Source[0].Width ||
            rect.Bottom > CoarseColorMatcher.Source[0].Height)
        {
            return double.PositiveInfinity;
        }

        using var patch = ReadCoarseColor(rect);
        var mean = Cv2.Mean(patch, mask);
        double b = mean.Val0 - templateMean.Val0;
        double g = mean.Val1 - templateMean.Val1;
        double r = mean.Val2 - templateMean.Val2;
        double offset = (b + g + r) / 3;
        return Math.Sqrt(((b - offset) * (b - offset) + (g - offset) * (g - offset) + (r - offset) * (r - offset)) / 3);
    }

    /// <summary>从已经拆分的三通道粗图中读取局部 BGR 块。</summary>
    private Mat ReadCoarseColor(Rect rect)
    {
        using var blue = new Mat(CoarseColorMatcher.Source[0], rect);
        using var green = new Mat(CoarseColorMatcher.Source[1], rect);
        using var red = new Mat(CoarseColorMatcher.Source[2], rect);
        var color = new Mat();
        try
        {
            Cv2.Merge([blue, green, red], color);
            return color;
        }
        catch
        {
            color.Dispose();
            throw;
        }
    }

    /// <summary>屏蔽贴着粗搜窗口边缘的大片纯色填充及其高通接缝。</summary>
    private static void SuppressCoarsePaddingSeams(Mat gray, Mat highPass, int pad)
    {
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var plateau = new Mat();
        Cv2.MorphologyEx(gray, plateau, MorphTypes.Gradient, kernel);
        Cv2.Compare(plateau, Scalar.All(0), plateau, CmpType.EQ);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(plateau, labels, stats, centroids);
        using var fill = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.All(0));
        using var component = new Mat();
        bool hasFill = false;
        for (int i = 1; i < count; i++)
        {
            // 连通域统计依次为左、上、宽、高和面积。
            int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1);
            int width = stats.At<int>(i, 2), height = stats.At<int>(i, 3);
            if (width < 8 || height < 8 || stats.At<int>(i, 4) < 64 ||
                (x > 0 && y > 0 && x + width < gray.Width && y + height < gray.Height))
            {
                continue;
            }

            Cv2.Compare(labels, Scalar.All(i), component, CmpType.EQ);
            Cv2.BitwiseOr(fill, component, fill);
            hasFill = true;
        }

        if (hasFill)
        {
            // 连通域少一像素过渡带，扩展一圈再加高斯半核以覆盖整条假边。
            using var seamKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2 * pad + 3, 2 * pad + 3));
            Cv2.Dilate(fill, fill, seamKernel);
            highPass.SetTo(Scalar.All(0), fill);
        }
    }

    /// <summary>生成和原局部 SqDiff 使用的同一粗搜窗口。</summary>
    private Rect GetLocalRoughRect(Point2f worldPos)
    {
        return GetRect(WorldToMap(worldPos, RoughZoom), (int)(RoughSearchRadius * Scale), RoughSize)
            .Intersect(new Rect(0, 0, CoarseColorMatcher.Source[0].Width, CoarseColorMatcher.Source[0].Height));
    }

    /// <summary>生成精图的 300×300 局部搜索窗口，并裁到实际底图内。</summary>
    private Rect GetLocalFineRect(Point2f worldPos)
    {
        return GetRect(WorldToMap(worldPos, ExactZoom), ExactSearchRadius, ExactSize)
            .Intersect(new Rect(0, 0, FineGrayMap.Width, FineGrayMap.Height));
    }

    private static Rect GetRect(Point loc, int halfSide, int miniMapSize)
    {
        return new Rect(loc.X - halfSide - miniMapSize / 2, loc.Y - halfSide - miniMapSize / 2, halfSide * 2 + miniMapSize, halfSide * 2 + miniMapSize);
    }

    private Point WorldToMap(Point2f pos, float zoom)
    {
        return new Point((int)Math.Round((Left - pos.X) * Scale / zoom), (int)Math.Round((Top - pos.Y) * Scale / zoom));
    }
    private Point2f MapToWorld(Point2f pos, float zoom, int miniMapSize)
    {
        return new Point2f(Left - (pos.X + miniMapSize / 2.0f) * zoom / Scale ,  Top - (pos.Y + miniMapSize / 2.0f ) * zoom / Scale);
    }
}
