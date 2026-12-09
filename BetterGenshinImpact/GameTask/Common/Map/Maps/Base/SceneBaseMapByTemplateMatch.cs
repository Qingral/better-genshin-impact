using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BetterGenshinImpact.Core.Recognition.OpenCv.TemplateMatch;
using OpenCvSharp;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.Common.Map.Maps.Base;

using static MiniMapMatchConfig;

public abstract class SceneBaseMapByTemplateMatch : SceneBaseMap
{
    private readonly MiniMapPreprocessor _miniMapPreprocessor = new();
    
    private List<BaseMapLayerByTemplateMatch> _layers = [];
    private readonly object _layersLock = new();
    public new List<BaseMapLayerByTemplateMatch> Layers
    {
        get
        {
            if (_layers.Count == 0)
            {
                lock (_layersLock)
                {
                    if (_layers.Count == 0)
                    {
                        TaskControl.Logger.LogInformation("[TemplateMatch]提瓦特大陆地图模板加载中，可能耗时较久，请耐心等待...");
                        Layers = BaseMapLayerByTemplateMatch.LoadLayers(this);
                        TaskControl.Logger.LogInformation("地图特征点加载完成！");
                    }
                }
            }
            return _layers;
        }
        set => _layers = value ?? [];
    }
    
    public MatchResult PrevSuccessResult;

    /// <summary>同一次局部定位的坐标、图层、SqDiff 门控及天气兜底数据。</summary>
    /// <param name="ImagePos">接受的图像坐标。</param>
    /// <param name="WorldPos">接受的世界坐标。</param>
    /// <param name="LayerId">接受的图层标识。</param>
    /// <param name="Floor">接受的楼层。</param>
    /// <param name="SqDiffConf">快速路径的原置信度。</param>
    /// <param name="GateZ">快速路径整数峰的结构相关系数。</param>
    /// <param name="GateVerifiable">结构门控是否有足够的数据。</param>
    /// <param name="UsedFallback">是否进入天气兜底。</param>
    /// <param name="FallbackFineScore">最终接受或拒绝的候选精搜分数。</param>
    /// <param name="FallbackIntraMargin">同一候选的粗搜同层峰差。</param>
    internal readonly record struct LocalMatchDiagnostics(
        Point2f ImagePos, Point2f WorldPos, string? LayerId, int? Floor, double SqDiffConf,
        float GateZ, bool GateVerifiable, bool UsedFallback, float FallbackFineScore, float FallbackIntraMargin);

    /// <summary>天气兜底中完成精搜的图层候选。</summary>
    /// <param name="Layer">候选底图层。</param>
    /// <param name="WorldPos">精搜的世界坐标。</param>
    /// <param name="FineScore">精搜结构相似度。</param>
    /// <param name="RoughWorldPos">粗搜坐标，用于对齐色度补丁。</param>
    /// <param name="RoughIntraMargin">粗搜同层峰差。</param>
    private readonly record struct WeatherCandidate(
        BaseMapLayerByTemplateMatch Layer, Point2f WorldPos, float FineScore, Point2f RoughWorldPos, float RoughIntraMargin)
    {
        /// <summary>天气匹配独立于 SqDiff 置信度的联合验收门槛。</summary>
        public bool MeetsThresholds => FineScore >= 0.40f && RoughIntraMargin >= 0.15f;
    }
    
    public struct MatchResult
    {
        public BaseMapLayerByTemplateMatch? Layer = null; // 地图信息
        public Point2f MapPos = new Point2f(0, 0);        // 匹配位置
        public double Confidence = 0;

        public readonly bool IsSuccess(int rank)
        {
            var index = Math.Clamp(rank, 0, ConfidenceThresholds.Length - 1);
            return Confidence <= 1 && Confidence >= ConfidenceThresholds[index];
        }
        public MatchResult() {}
    }
    
    protected SceneBaseMapByTemplateMatch(
        MapTypes type, 
        Size mapSize, 
        Point2f mapOriginInImageCoordinate, 
        int mapImageBlockWidth, 
        int splitRow, 
        int splitCol)
        : base(type, mapSize, mapOriginInImageCoordinate, mapImageBlockWidth, splitRow, splitCol)
    {
    }
    
    public override void WarmUp()
    {
        Console.WriteLine("提前加载地图，层数：" + Layers.Count);
    }
    
    public override Point2f GetMiniMapPosition(Mat colorMiniMapMat)
    {
        var result= new MatchResult();
        var (miniMap, mask) = _miniMapPreprocessor.GetMiniMapAndMask(colorMiniMapMat);
        using (miniMap)
        using (mask)
        {
            GlobalMatch(miniMap, mask, ref result);
            return UpdateResult(result, 2);
        }
    }

    /// <summary>
    /// 小地图局部匹配，失败不进行全局匹配，若需要全局请用全局匹配
    /// </summary>
    /// <param name="colorMiniMapMat"></param>
    /// <param name="prevX"></param>
    /// <param name="prevY"></param>
    /// <returns></returns>
    public override Point2f GetMiniMapPosition(Mat colorMiniMapMat, float prevX, float prevY)
    {
        return GetMiniMapPosition(colorMiniMapMat, prevX, prevY, 2);
    }

    public Point2f GetMiniMapPosition(Mat colorMiniMapMat, float prevX, float prevY, int rank)
    {
        if (prevX <= 0 || prevY <= 0)
        {
            return GetMiniMapPosition(colorMiniMapMat);
        }
        bool enableWeatherFallback = ConfigService.Config?.PathingConditionConfig.UseWeatherResilientMiniMapMatch ?? true;
        return MatchLocalWithDiagnostics(colorMiniMapMat, new Point2f(prevX, prevY), rank, enableWeatherFallback).ImagePos;
    }

    /// <summary>用明确的锚点和天气开关回放同一条局部定位链路，执行 SqDiff 快速路径并按结构门控决定是否重搜。</summary>
    internal LocalMatchDiagnostics MatchLocalWithDiagnostics(
        Mat colorMiniMapMat, Point2f anchorImageCoord, int rank, bool enableWeatherFallback)
    {
        var anchorWorld = ConvertImageCoordinatesToGenshinMapCoordinates(anchorImageCoord)!.Value;
        var previous = PrevSuccessResult;
        var curResult = new MatchResult();
        var (miniMap, mask) = _miniMapPreprocessor.GetMiniMapAndMask(colorMiniMapMat);
        using (miniMap)
        using (mask)
        using (var context = new MatchContext(miniMap, mask))
        {
            LocalMatch(context, anchorWorld, ref curResult, out var exactOrigin);
            StructuralGateResult gate = default;
            if (enableWeatherFallback && curResult.IsSuccess(rank) && curResult.Layer is { } layer && exactOrigin.HasValue)
            {
                gate = layer.EvaluateExactStructuralGate(context.MiniMapExact, context.MaskExact, exactOrigin.Value);
            }

            // 结构通过时走原结果更新；低纹理只有同层且近距离时兼容放行。
            if (!enableWeatherFallback || (curResult.IsSuccess(rank) && curResult.Layer != null &&
                (gate.Verifiable
                    ? gate.Correlation >= 0.60f
                    : (previous.Layer == null || previous.Layer == curResult.Layer) && anchorWorld.DistanceTo(curResult.MapPos) <= 150f)))
            {
                Point2f imagePos = UpdateResult(curResult, rank);
                return new(imagePos, imagePos != default ? curResult.MapPos : default,
                    imagePos != default ? curResult.Layer?.LayerId : null,
                    imagePos != default ? curResult.Layer?.Floor : null, curResult.Confidence,
                    gate.Correlation, gate.Verifiable, false, 0f, 0f);
            }

            bool accepted;
            WeatherCandidate candidate;
            // 旧图标规则可能把雪白地形大面积遮掉。只在天气重试且覆盖不足时重新提取。
            float radius = mask.Width / 2f;
            if (Cv2.CountNonZero(mask) < 0.25f * MathF.PI * radius * radius)
            {
                var (recovered, recoveredMask) = _miniMapPreprocessor.GetMiniMapAndMask(colorMiniMapMat, recoverBrightTerrain: true);
                using (recovered)
                using (recoveredMask)
                using (var recoveredContext = new MatchContext(recovered, recoveredMask))
                {
                    accepted = LocalMatchHighPassZncc(recoveredContext, anchorWorld, previous, out candidate);
                }
            }
            else
            {
                accepted = LocalMatchHighPassZncc(context, anchorWorld, previous, out candidate);
            }

            Point2f fallbackPos = accepted ? ConvertGenshinMapCoordinatesToImageCoordinates(candidate.WorldPos) : default;
            if (fallbackPos == default)
            {
                return new(default, default, null, null, curResult.Confidence, gate.Correlation, gate.Verifiable,
                    true, candidate.FineScore, candidate.RoughIntraMargin);
            }

            // 兜底已经用独立的分数验收，成功后才更新锚点。
            PrevSuccessResult = new MatchResult { Layer = candidate.Layer, MapPos = candidate.WorldPos };
            return new(fallbackPos, candidate.WorldPos,
                candidate.Layer.LayerId, candidate.Layer.Floor, curResult.Confidence, gate.Correlation, gate.Verifiable,
                true, candidate.FineScore, candidate.RoughIntraMargin);
        }
    }

    /// <summary>从本次调用的原锚点重搜覆盖图层，对粗搜候选逐层精搜和消歧。</summary>
    private bool LocalMatchHighPassZncc(MatchContext context, Point2f anchorWorld, MatchResult previous, out WeatherCandidate best)
    {
        best = default;
        using var roughColor = new Mat();
        using var roughGray = new Mat();
        using var roughMask = new Mat();
        using var roughMaskF = new Mat();
        Cv2.Merge(context.MaskedMiniMapRoughs, roughColor);
        Cv2.CvtColor(roughColor, roughGray, ColorConversionCodes.BGR2GRAY);
        context.MaskRoughF.ConvertTo(roughMask, MatType.CV_8UC1, 255);
        using var roughHighPass = HighPassZnccMatcher.PrepareTemplate(roughGray, roughMask, RoughHighPassKernelSize, roughMaskF);

        // 每个覆盖锚点的图层均参与粗搜，精搜只处理前四名及上一成功图层。
        var roughMatches = new List<(BaseMapLayerByTemplateMatch Layer, Point2f WorldPos, float Score, float IntraMargin)>();
        foreach (var layer in Layers)
        {
            if (!layer.CoversLocalSearch(anchorWorld))
            {
                continue;
            }

            var (position, score, margin) = layer.RoughMatchHighPassZncc(roughHighPass, roughMaskF, anchorWorld);
            if (score > 0f)
            {
                roughMatches.Add((layer, position, score, margin));
            }
        }

        if (roughMatches.Count == 0)
        {
            return false;
        }

        var shortlisted = roughMatches.OrderByDescending(match => match.Score).Take(4).ToList();
        if (previous.Layer != null && shortlisted.All(match => match.Layer != previous.Layer))
        {
            var previousMatch = roughMatches.Find(match => match.Layer == previous.Layer);
            if (previousMatch.Layer != null)
            {
                shortlisted.Add(previousMatch);
            }
        }

        using var fineGray = new Mat();
        using var fineMask = new Mat();
        using var fineMaskF = new Mat();
        var fineSize = new Size(ExactSize / FineHighPassDownsample, ExactSize / FineHighPassDownsample);
        Cv2.Resize(context.MiniMapExact, fineGray, fineSize, interpolation: InterpolationFlags.Area);
        Cv2.Resize(context.MaskExact, fineMask, fineSize, interpolation: InterpolationFlags.Area);
        // 仅保留 2×2 原始像素全部有效的区域。
        Cv2.Compare(fineMask, Scalar.All(255), fineMask, CmpType.EQ);
        using var fineHighPass = HighPassZnccMatcher.PrepareTemplate(fineGray, fineMask, FineHighPassKernelSize, fineMaskF);

        var candidates = new List<WeatherCandidate>(shortlisted.Count);
        foreach (var match in shortlisted)
        {
            var (position, score) = match.Layer.ExactMatchHighPassZncc(fineHighPass, fineMaskF, match.WorldPos);
            candidates.Add(new(match.Layer, position, score, match.WorldPos, match.IntraMargin));
        }

        // OrderBy 保留同分时的粗搜顺序。
        var ranked = candidates.OrderByDescending(candidate => candidate.FineScore).ToArray();
        best = ranked[0];
        if (!best.MeetsThresholds)
        {
            return false;
        }

        if (ranked.Length > 1)
        {
            var runnerUp = ranked[1];
            float gap = best.FineScore - runnerUp.FineScore;
            if (runnerUp.Layer.Floor != best.Layer.Floor && gap < 0.08f)
            {
                // 图像坐标转回世界坐标可能存在微小的浮点舍入误差。
                bool previousMatchesAnchor = previous.Layer != null && previous.MapPos.DistanceTo(anchorWorld) <= 0.5f;
                if (previousMatchesAnchor && (previous.Layer == best.Layer || previous.Layer == runnerUp.Layer))
                {
                    if (previous.Layer == runnerUp.Layer)
                    {
                        best = runnerUp;
                    }
                }
                else
                {
                    var templateMean = Cv2.Mean(roughColor, roughMask);
                    double bestChroma = best.Layer.GetRoughChromaDifference(best.RoughWorldPos, roughMask, templateMean);
                    double otherChroma = runnerUp.Layer.GetRoughChromaDifference(runnerUp.RoughWorldPos, roughMask, templateMean);
                    // 小于三个通道灰度级的色差优势，不足以判断近乎同分的楼层。
                    const double chromaMargin = 3;
                    if (otherChroma + chromaMargin < bestChroma)
                    {
                        best = runnerUp;
                    }
                    else if (!(bestChroma + chromaMargin < otherChroma) && gap < 0.03f)
                    {
                        return false;
                    }
                }
            }
        }

        return best.MeetsThresholds;
    }
    
    private Point2f UpdateResult(in MatchResult result, int rank)
    {
        if (!result.IsSuccess(rank)) return default;
        PrevSuccessResult = result;
        return ConvertGenshinMapCoordinatesToImageCoordinates(PrevSuccessResult.MapPos);
    }
    
    [Conditional("DEBUG")]
    private static void LogMatchResult(string stage, in MatchResult result)
    {
        Debug.WriteLine($"{stage}: 坐标 ({result.MapPos.X:F4}, {result.MapPos.Y:F4}), 置信度 {result.Confidence:F4}");
    }

    #region 模板匹配
    
    public void GlobalMatch(Mat miniMap, Mat mask, ref MatchResult result)
    {
        SpeedTimer speedTimer = new SpeedTimer("全局匹配");
        using var context = new MatchContext(miniMap, mask);
        RoughMatchGlobal(context, ref result);
        speedTimer.Record("全局粗匹配"); 
        ExactMatch(context, ref result);
        speedTimer.Record("精确匹配");
        speedTimer.DebugPrint();
    }

    // 局部匹配：在上一次匹配位置附近进行搜索
    public void LocalMatch(Mat miniMap, Mat mask, Point2f pos, ref MatchResult result)
    {
        using var context = new MatchContext(miniMap, mask);
        LocalMatch(context, pos, ref result, out _);
    }

    /// <summary>复用一帧模板，获取快速路径精匹配的整数峰。</summary>
    private void LocalMatch(MatchContext context, Point2f pos, ref MatchResult result, out Point? exactOrigin)
    {
        SpeedTimer speedTimer = new SpeedTimer("局部匹配");
        RoughMatchLocal(context, pos, ref result);
        speedTimer.Record("局部粗匹配");
        ExactMatch(context, ref result, out exactOrigin);
        speedTimer.Record("精确匹配");
        speedTimer.DebugPrint();
    }
    
    public void RoughMatchGlobal(MatchContext context, ref MatchResult result)
    {
        foreach (var layer in Layers)
        {
            var (tempPos, tempVal) = layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF);
            if (!context.NormalizerRough.Update(tempVal + context.TplSumSq)) continue;
            result.Layer = layer;
            result.MapPos = tempPos;
        }
        result.Confidence = context.NormalizerRough.Confidence();
        LogMatchResult("全局粗匹配", result);
    }
    
    public void RoughMatchLocal(MatchContext context, Point2f pos, ref MatchResult result)
    {
        result.MapPos = pos;
        if (PrevSuccessResult.MapPos.Equals(pos))
        {
            result.Layer = PrevSuccessResult.Layer;
        }
        if (result.Layer != null)
        {
            var (tempPos, tempVal) = result.Layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF, pos);
            if (tempPos != default && context.NormalizerRough.Update(tempVal + context.TplSumSq))
            {
                result.MapPos = tempPos;
                result.Confidence = context.NormalizerRough.Confidence();
            }
        }

        if (result.IsSuccess(0))
        {
            LogMatchResult("局部粗匹配", result);
            return;
        }
        
        var flag = false;
        foreach (var layer in (result.Layer == null)? Layers : Layers.Where(layer => layer != PrevSuccessResult.Layer))
        {
            var (tempPos, tempVal) = layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF, pos);
            if (tempPos == default || !context.NormalizerRough.Update(tempVal + context.TplSumSq)) continue;
            result.Layer = layer;
            result.MapPos = tempPos;
            flag = true;
        }
        if (flag) result.Confidence = context.NormalizerRough.Confidence();
        LogMatchResult("局部粗匹配", result);
        //if (CurResult.IsSuccess) return;
        //RoughMatchLocalChan(context, pos);
        //if (CurResult.IsSuccess) return;
        //RoughMatchGlobal(context);
    }

    /// <summary>
    /// 指定通道匹配，用于边缘位置匹配，暂时不用，等后续优化
    /// </summary>
    /// <param name="context"></param>
    /// <param name="pos"></param>
    /// <param name="result"></param>
    public void RoughMatchLocalChan(MatchContext context, Point2f pos, ref MatchResult result)
    {
        result = default;
        var flag = false;
        foreach (var layer in Layers)
        {
            var (tempPos, tempVal) = layer.RoughMatch(context.MaskedMiniMapRoughs, context.MaskRoughF, pos, context.Channels);
            if (!context.NormalizerRoughChan.Update(tempVal + context.TplSumSqChan)) continue;
            result.Layer = layer;
            result.MapPos = tempPos;
            flag = true;
        }
        if (flag) result.Confidence = context.NormalizerRough.Confidence();
    }
    
    public void ExactMatch(MatchContext context, ref MatchResult result)
    {
        ExactMatch(context, ref result, out _);
    }

    /// <summary>应用原精匹配判定，同时保留实际命中的整数补丁位置。</summary>
    private static void ExactMatch(MatchContext context, ref MatchResult result, out Point? exactOrigin)
    {
        exactOrigin = null;
        if (result.Layer == null || !result.IsSuccess(2)) return;
        var (tempPos, patchOrigin, tempVal) = result.Layer.ExactMatchWithLoc(context.MiniMapExact, context.MaskExact, result.MapPos);
        if (tempPos != default && context.NormalizerExact.Update(tempVal))
        {
            exactOrigin = patchOrigin;
            result.MapPos = tempPos;
            result.Confidence = context.NormalizerExact.Confidence();
        }
        else
        {
            result.Confidence = 0;
        }
        LogMatchResult("精确匹配", result);
    }
    #endregion
    
}