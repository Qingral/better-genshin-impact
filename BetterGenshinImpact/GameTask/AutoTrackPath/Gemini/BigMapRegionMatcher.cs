using System;
using System.Collections.Generic;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Recognition.OpenCv.FeatureMatch;
using BetterGenshinImpact.Core.Recognition.OpenCv.Model;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Layer;
using BetterGenshinImpact.Helpers.Extensions;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal static class BigMapRegionMatcher
{
    internal const int MinReliableTeyvatViewportKeyPoints = 260;
    internal const int CriticalLowTeyvatViewportKeyPoints = 160;

    public static bool TryCountTeyvatViewportKeyPoints(
        SceneBaseMap? teyvat, Point2f centerGenshin, double zoomLevel, double mapScaleFactor, out int keyPointCount)
    {
        keyPointCount = 0;
        if (teyvat is null || !float.IsFinite(centerGenshin.X) || !float.IsFinite(centerGenshin.Y)
            || !(zoomLevel >= 1.0 && zoomLevel <= 6.0) || !double.IsFinite(mapScaleFactor) || mapScaleFactor <= 0)
        {
            return false;
        }

        try
        {
            var blocks = BigMapTeyvat256Layer.GetInstance(teyvat).SplitBlocks;
            const int scaleTo2048 = 8;
            var mapSize = new Size(teyvat.MapSize.Width / scaleTo2048, teyvat.MapSize.Height / scaleTo2048);
            var center = teyvat.ConvertGenshinMapCoordinatesToImageCoordinates(centerGenshin);
            var imageScale = GetMapImageBlockWidthScale(teyvat);
            if (blocks is null || blocks.Length == 0 || blocks[0].Length == 0 || imageScale <= 0
                || !float.IsFinite(center.X) || !float.IsFinite(center.Y))
            {
                return false;
            }

            // 提瓦特的有效缩放即滑块档位。先按 1080p 视口求浮点边界，再用整数外接框选区块。
            var worldPixelTo256 = zoomLevel * imageScale / scaleTo2048 / mapScaleFactor;
            var left = center.X / scaleTo2048 - 960.0 * worldPixelTo256;
            var right = center.X / scaleTo2048 + 960.0 * worldPixelTo256;
            var top = center.Y / scaleTo2048 - 540.0 * worldPixelTo256;
            var bottom = center.Y / scaleTo2048 + 540.0 * worldPixelTo256;
            var x0 = (int)Math.Clamp(Math.Floor(left), 0, mapSize.Width);
            var x1 = (int)Math.Clamp(Math.Ceiling(right), 0, mapSize.Width);
            var y0 = (int)Math.Clamp(Math.Floor(top), 0, mapSize.Height);
            var y1 = (int)Math.Clamp(Math.Ceiling(bottom), 0, mapSize.Height);
            var (rowStart, rowEnd, colStart, colEnd) = KeyPointFeatureBlockHelper.GetCellRange(
                mapSize, blocks.Length, blocks[0].Length, new Rect(x0, y0, x1 - x0, y1 - y0));

            var count = 0;
            for (var row = rowStart; row <= rowEnd; row++)
            {
                for (var col = colStart; col <= colEnd; col++)
                {
                    if (blocks[row][col] is not { } block)
                    {
                        continue;
                    }

                    foreach (var kp in block.KeyPointList)
                    {
                        if (kp.Pt.X >= left && kp.Pt.X <= right && kp.Pt.Y >= top && kp.Pt.Y <= bottom)
                        {
                            count++;
                        }
                    }
                }
            }

            keyPointCount = count;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static double GetMapImageBlockWidthScale(SceneBaseMap? scene)
    {
        if (scene == null)
        {
            return 0.0;
        }

        var p0 = scene.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(0f, 0f));
        var p1 = scene.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(100f, 0f));
        var scale = Math.Abs(p0.X - p1.X) / 100.0;
        return double.IsFinite(scale) && scale > 0.0 ? scale : 0.0;
    }

    public static Point2f TryTeyvatFullKnnPosition(SceneBaseMap teyvat, Mat greyBigMapMat)
    {
        if (teyvat == null || greyBigMapMat == null || greyBigMapMat.Empty())
        {
            return default;
        }

        var layer = BigMapTeyvat256Layer.GetInstance(teyvat);
        if (layer.TrainKeyPoints.Length < 7 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        using var resized = ResizeHelper.Resize(greyBigMapMat, 0.25, InterpolationFlags.Linear);
        var pos = teyvat.SiftMatcher.KnnMatch(layer.TrainKeyPoints, layer.TrainDescriptors, resized, null, DescriptorMatcherType.FlannBased);
        return float.IsFinite(pos.X) && float.IsFinite(pos.Y) && !pos.IsEmpty() ? pos : default;
    }

    public static Point2f GetBigMapPositionInRange(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        double currentZoom = 4.4,
        bool allowOneNnFallback = false)
    {
        return GetBigMapPositionInRange(teyvat, greyBigMapMat, genshinCenter, genshinRadius, currentZoom, allowOneNnFallback, out _);
    }

    public static Point2f GetBigMapPositionInRange(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        double currentZoom,
        bool allowOneNnFallback,
        out bool usedOneNn)
    {
        usedOneNn = false;
        var zoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
        var effectiveRadius = genshinRadius > 0.0 ? Math.Max(genshinRadius, 450.0 * zoom) : 0.0;
        if (!TryBuildTeyvatMergedBlock(teyvat, greyBigMapMat, genshinCenter, effectiveRadius, out var merged, out _))
        {
            return default;
        }

        using var descriptor = merged.Descriptor;
        if (descriptor == null || descriptor.Empty() || merged.KeyPointArray.Length < 7)
        {
            return default;
        }

        using var resized = ResizeHelper.Resize(greyBigMapMat, 0.25, InterpolationFlags.Linear);
        var pos = teyvat.SiftMatcher.KnnMatch(merged.KeyPointArray, descriptor, resized, null, DescriptorMatcherType.FlannBased);
        if (!pos.IsEmpty() || !allowOneNnFallback)
        {
            return pos;
        }

        try
        {
            var fallback = teyvat.SiftMatcher.Match(merged.KeyPointArray, descriptor, resized, null, DescriptorMatcherType.FlannBased);
            if (float.IsFinite(fallback.X) && float.IsFinite(fallback.Y) && !fallback.IsEmpty())
            {
                usedOneNn = true;
                return fallback;
            }
        }
        catch
        {
            // Ignore fallback failure
        }

        return default;
    }

    public static Rect GetBigMapRectInRange(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        double currentZoom)
    {
        var zoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
        var effectiveRadius = Math.Max(genshinRadius, 480.0 * zoom);
        if (!TryBuildTeyvatMergedBlock(teyvat, greyBigMapMat, genshinCenter, effectiveRadius, out var merged, out _))
        {
            return default;
        }

        using var descriptor = merged.Descriptor;
        if (descriptor == null || descriptor.Empty() || merged.KeyPointArray.Length < 7)
        {
            return default;
        }

        using var resized = ResizeHelper.Resize(greyBigMapMat, 0.25, InterpolationFlags.Linear);
        var rect = teyvat.SiftMatcher.KnnMatchRect(merged.KeyPointArray, descriptor, resized, null);
        if (!IsRectGeometricallyValid(rect, 20, 12, greyBigMapMat.Width, greyBigMapMat.Height, 8, teyvat, genshinCenter, effectiveRadius * 1.25, 0.8, 1.25))
        {
            return default;
        }

        return rect;
    }

    public static Point2f TryNonTeyvatLocalPosition(
        SceneBaseMap scene,
        Mat greyBigMapMat,
        Point2f priorGenshin,
        double radiusGenshin,
        double currentZoom = 4.4)
    {
        var zoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
        var effectiveRadius = radiusGenshin > 0.0 ? Math.Max(radiusGenshin, 450.0 * zoom) : 0.0;
        if (!TryBuildNonTeyvatSubFeatures(scene, priorGenshin, effectiveRadius, 7, out var subKps, out var subDesc))
        {
            return default;
        }

        using (subDesc)
        {
            return MatchPositionWithDownscaleFallback(scene, subKps, subDesc!, greyBigMapMat, scene is not SeaOfBygoneErasMap);
        }
    }

    public static Point2f TryNonTeyvatFullKnnPosition(SceneBaseMap scene, Mat greyBigMapMat)
    {
        if (scene == null || greyBigMapMat == null || greyBigMapMat.Empty() || scene.Layers.Count == 0)
        {
            return default;
        }

        var layer = scene.Layers[0];
        if (layer.TrainKeyPoints.Length < 7 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        return MatchPositionWithDownscaleFallback(scene, layer.TrainKeyPoints, layer.TrainDescriptors, greyBigMapMat, scene is not SeaOfBygoneErasMap);
    }

    public static Rect TryNonTeyvatFullKnnRect(SceneBaseMap scene, Mat greyBigMapMat)
    {
        if (scene == null || greyBigMapMat == null || greyBigMapMat.Empty() || scene.Layers.Count == 0)
        {
            return default;
        }

        var layer = scene.Layers[0];
        if (layer.TrainKeyPoints.Length < 10 || layer.TrainDescriptors.Empty())
        {
            return default;
        }

        return MatchRectWithDownscaleFallback(
            scene,
            layer.TrainKeyPoints,
            layer.TrainDescriptors,
            greyBigMapMat,
            rect => IsRectSizeAndAspectValid(rect, 40, 25, greyBigMapMat.Width, greyBigMapMat.Height),
            scene is not SeaOfBygoneErasMap);
    }

    public static Rect TryNonTeyvatLocalRect(
        SceneBaseMap scene,
        Mat greyBigMapMat,
        Point2f priorGenshin,
        double radiusGenshin,
        double currentZoom)
    {
        var zoom = double.IsFinite(currentZoom) ? Math.Clamp(currentZoom, 1.5, 6.0) : 4.4;
        var effectiveRadius = Math.Max(radiusGenshin, 480.0 * zoom);
        if (!TryBuildNonTeyvatSubFeatures(scene, priorGenshin, effectiveRadius, 10, out var subKps, out var subDesc))
        {
            return default;
        }

        using (subDesc)
        {
            return MatchRectWithDownscaleFallback(
                scene,
                subKps,
                subDesc!,
                greyBigMapMat,
                rect => IsRectGeometricallyValid(rect, 40, 25, greyBigMapMat.Width, greyBigMapMat.Height, 1, scene, priorGenshin, effectiveRadius * 1.25),
                scene is not SeaOfBygoneErasMap);
        }
    }

    private static Point2f MatchPositionWithDownscaleFallback(
        SceneBaseMap scene,
        KeyPoint[] kps,
        Mat desc,
        Mat greyBigMapMat,
        bool allowFullResFallback)
    {
        if (greyBigMapMat.Width > 1000)
        {
            using var resized = ResizeHelper.Resize(greyBigMapMat, 0.5, InterpolationFlags.Linear);
            var pos = scene.SiftMatcher.KnnMatch(kps, desc, resized, null, DescriptorMatcherType.FlannBased);
            if (!pos.IsEmpty())
            {
                return pos;
            }
        }

        if (!allowFullResFallback)
        {
            return default;
        }

        return scene.SiftMatcher.KnnMatch(kps, desc, greyBigMapMat, null, DescriptorMatcherType.FlannBased);
    }

    private static Rect MatchRectWithDownscaleFallback(
        SceneBaseMap scene,
        KeyPoint[] kps,
        Mat desc,
        Mat greyBigMapMat,
        Func<Rect, bool> validator,
        bool allowFullResFallback)
    {
        if (greyBigMapMat.Width > 1000)
        {
            using var resized = ResizeHelper.Resize(greyBigMapMat, 0.5, InterpolationFlags.Linear);
            var rect = scene.SiftMatcher.KnnMatchRect(kps, desc, resized, null);
            if (validator(rect))
            {
                return rect;
            }
        }

        if (!allowFullResFallback)
        {
            return default;
        }

        var fullRect = scene.SiftMatcher.KnnMatchRect(kps, desc, greyBigMapMat, null);
        return validator(fullRect) ? fullRect : default;
    }

    private static bool TryBuildTeyvatMergedBlock(
        SceneBaseMap teyvat,
        Mat greyBigMapMat,
        Point2f genshinCenter,
        double genshinRadius,
        out KeyPointFeatureBlock merged,
        out double blockWidthScale)
    {
        merged = null!;
        blockWidthScale = 0.0;
        if (teyvat == null || greyBigMapMat == null || greyBigMapMat.Empty() || genshinRadius <= 0.0
            || !float.IsFinite(genshinCenter.X) || !float.IsFinite(genshinCenter.Y))
        {
            return false;
        }

        var layer = BigMapTeyvat256Layer.GetInstance(teyvat);
        var splitBlocks = layer.SplitBlocks;
        if (splitBlocks == null || splitBlocks.Length == 0 || splitBlocks[0].Length == 0 || layer.TrainDescriptors.Empty())
        {
            return false;
        }

        var rows = splitBlocks.Length;
        var cols = splitBlocks[0].Length;
        var mapSize256 = new Size(teyvat.MapSize.Width / 8, teyvat.MapSize.Height / 8);
        if (mapSize256.Width <= 0 || mapSize256.Height <= 0)
        {
            return false;
        }

        var img2048 = teyvat.ConvertGenshinMapCoordinatesToImageCoordinates(genshinCenter);
        if (!float.IsFinite(img2048.X) || !float.IsFinite(img2048.Y))
        {
            return false;
        }

        var cx256 = img2048.X / 8.0;
        var cy256 = img2048.Y / 8.0;
        blockWidthScale = GetMapImageBlockWidthScale(teyvat);
        if (blockWidthScale <= 0.0)
        {
            return false;
        }

        var r256 = genshinRadius * blockWidthScale / 8.0;
        if (cx256 + r256 < 0.0 || cy256 + r256 < 0.0 || cx256 - r256 >= mapSize256.Width || cy256 - r256 >= mapSize256.Height)
        {
            return false;
        }

        var priorRect = new Rect(
            (int)Math.Floor(cx256 - r256),
            (int)Math.Floor(cy256 - r256),
            Math.Max(1, (int)Math.Ceiling(r256 * 2.0)),
            Math.Max(1, (int)Math.Ceiling(r256 * 2.0)));
        var (r0, r1, c0, c1) = KeyPointFeatureBlockHelper.GetCellRange(mapSize256, rows, cols, priorRect);
        merged = KeyPointFeatureBlockHelper.MergeFeaturesInRange(splitBlocks, layer.TrainDescriptors, r0 - 1, r1 + 1, c0 - 1, c1 + 1);
        return true;
    }

    private static bool TryBuildNonTeyvatSubFeatures(
        SceneBaseMap scene,
        Point2f priorGenshin,
        double radiusGenshin,
        int minKeyPoints,
        out KeyPoint[] subKps,
        out Mat? subDesc)
    {
        subKps = Array.Empty<KeyPoint>();
        subDesc = null;
        if (scene == null || scene.Layers.Count == 0 || !float.IsFinite(priorGenshin.X) || !float.IsFinite(priorGenshin.Y) || radiusGenshin <= 0.0)
        {
            return false;
        }

        var layer = scene.Layers[0];
        if (layer.TrainKeyPoints.Length == 0 || layer.TrainDescriptors.Empty())
        {
            return false;
        }

        var imgPos = scene.ConvertGenshinMapCoordinatesToImageCoordinates(priorGenshin);
        if (!float.IsFinite(imgPos.X) || !float.IsFinite(imgPos.Y))
        {
            return false;
        }

        var scale = GetMapImageBlockWidthScale(scene);
        if (scale <= 0.0)
        {
            return false;
        }

        var imgRadius = radiusGenshin * scale;
        if (imgPos.X + imgRadius < 0.0 || imgPos.Y + imgRadius < 0.0
            || imgPos.X - imgRadius > scene.MapSize.Width || imgPos.Y - imgRadius > scene.MapSize.Height)
        {
            return false;
        }

        var indices = new List<int>();
        for (var i = 0; i < layer.TrainKeyPoints.Length; i++)
        {
            var pt = layer.TrainKeyPoints[i].Pt;
            if (Math.Abs(pt.X - imgPos.X) <= imgRadius && Math.Abs(pt.Y - imgPos.Y) <= imgRadius)
            {
                indices.Add(i);
            }
        }

        if (indices.Count < minKeyPoints)
        {
            return false;
        }

        subKps = new KeyPoint[indices.Count];
        subDesc = new Mat(indices.Count, layer.TrainDescriptors.Cols, MatType.CV_32FC1);
        for (var j = 0; j < indices.Count; j++)
        {
            subKps[j] = layer.TrainKeyPoints[indices[j]];
            layer.TrainDescriptors.Row(indices[j]).CopyTo(subDesc.Row(j));
        }

        return true;
    }

    internal static bool IsBigMapRectPlausible(
        Rect rect,
        bool isTeyvat,
        int captureWidth,
        int captureHeight,
        double zoomOutMax1080PRatio,
        double currentZoom,
        double mapScaleFactor,
        SceneBaseMap scene,
        Point2f? expectedCenterGenshin,
        double maxCenterDistGenshin)
    {
        if (!IsRectSizeAndAspectValid(
                rect,
                isTeyvat ? 20 : 40,
                isTeyvat ? 12 : 25,
                captureWidth,
                captureHeight,
                isTeyvat ? 0.8 : 0.65,
                isTeyvat ? 1.25 : 1.45))
        {
            return false;
        }

        var scaleTo2048 = isTeyvat ? 8 : 1;
        var scaledRect = new Rect(rect.X * scaleTo2048, rect.Y * scaleTo2048, rect.Width * scaleTo2048, rect.Height * scaleTo2048);
        var genshinOpt = scene.ConvertImageCoordinatesToGenshinMapCoordinates(scaledRect);
        if (genshinOpt is not { } genshinRect || genshinRect.Width <= 0 || genshinRect.Height <= 0)
        {
            return false;
        }

        if (isTeyvat && currentZoom >= 1.0 && currentZoom <= 6.0 && mapScaleFactor > 0.0 && zoomOutMax1080PRatio > 0.0)
        {
            var expectedWidth = captureWidth / zoomOutMax1080PRatio * currentZoom / mapScaleFactor;
            if (genshinRect.Width < expectedWidth * 0.65 || genshinRect.Width > expectedWidth * 1.5)
            {
                return false;
            }
        }

        if (expectedCenterGenshin is { } expected && maxCenterDistGenshin > 0.0)
        {
            var center = new Point2f(genshinRect.X + genshinRect.Width / 2f, genshinRect.Y + genshinRect.Height / 2f);
            return Math.Sqrt(Math.Pow(center.X - expected.X, 2.0) + Math.Pow(center.Y - expected.Y, 2.0)) <= maxCenterDistGenshin;
        }

        return true;
    }

    private static bool IsRectSizeAndAspectValid(
        Rect rect,
        int minWidth,
        int minHeight,
        int captureWidth,
        int captureHeight,
        double minAspectRatio = 0.65,
        double maxAspectRatio = 1.45)
    {
        if (rect == default || rect.Width <= minWidth || rect.Height <= minHeight)
        {
            return false;
        }

        var capAspect = (double)captureWidth / Math.Max(1, captureHeight);
        var ratio = (double)rect.Width / rect.Height / capAspect;
        return double.IsFinite(ratio) && ratio >= minAspectRatio && ratio <= maxAspectRatio;
    }

    private static bool IsRectGeometricallyValid(
        Rect rect,
        int minWidth,
        int minHeight,
        int captureWidth,
        int captureHeight,
        int scaleTo2048,
        SceneBaseMap scene,
        Point2f expectedCenterGenshin,
        double maxCenterDistGenshin,
        double minAspectRatio = 0.65,
        double maxAspectRatio = 1.45)
    {
        if (!IsRectSizeAndAspectValid(rect, minWidth, minHeight, captureWidth, captureHeight, minAspectRatio, maxAspectRatio))
        {
            return false;
        }

        var centerImg = new Point2f((rect.X + rect.Width / 2f) * scaleTo2048, (rect.Y + rect.Height / 2f) * scaleTo2048);
        var centerOpt = scene.ConvertImageCoordinatesToGenshinMapCoordinates(centerImg);
        if (centerOpt is not { } centerGenshin)
        {
            return false;
        }

        var dist = Math.Sqrt(Math.Pow(centerGenshin.X - expectedCenterGenshin.X, 2.0) + Math.Pow(centerGenshin.Y - expectedCenterGenshin.Y, 2.0));
        return double.IsFinite(dist) && dist <= maxCenterDistGenshin;
    }
}
