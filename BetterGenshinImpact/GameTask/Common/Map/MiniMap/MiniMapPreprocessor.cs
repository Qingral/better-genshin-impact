using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common.Map.MiniMap;

public class MiniMapPreprocessor : IDisposable
{
    private readonly MaskCalculator _maskCalculator = new();
    private readonly CameraOrientationCalculator _coCalculator = new();
    // 保护预处理共享的掩膜和输出缓冲区，以及释放过程。
    private readonly object _bufferLock = new();
    private bool _disposed;

    // 1080p 截图中完整小地图的边长，中心裁剪在归一化之后执行。
    private const int StandardMiniMapSize = 212;
    
    public (float, float) PredictRotationWithConfidence(Mat miniMap)
    {
        lock (_bufferLock)
        {
            bool useNew = CameraOrientationCalculator.UseNewAlgorithm;
            using var resized = ResizeForNewAlgorithm(miniMap, useNew);
            var (src, mask) = _maskCalculator.Process1(resized ?? miniMap, recoverBrightTerrain: useNew);
            using (src)
            {
                return _coCalculator.PredictRotation(src, mask, useNew);
            }
        }
    }

    public float PredictRotation(Mat miniMap)
    {
        return PredictRotationWithConfidence(miniMap).Item1;
    }

    public (Mat, Mat) GetMiniMapAndMask(Mat miniMap)
    {
        return GetMiniMapAndMask(miniMap, recoverBrightTerrain: false);
    }

    /// <summary>生成坐标模板及有效区，天气重试可恢复大块浅色地形。</summary>
    internal (Mat, Mat) GetMiniMapAndMask(Mat miniMap, bool recoverBrightTerrain)
    {
        //Debug.WriteLine($"输入图片尺寸为{miniMap.Size()} 类型为 {miniMap.Type()}");
        lock (_bufferLock)
        {
            bool useNew = CameraOrientationCalculator.UseNewAlgorithm;
            using var resized = ResizeForNewAlgorithm(miniMap, useNew);
            var (src, mask) = _maskCalculator.Process1(resized ?? miniMap, recoverBrightTerrain);
            using (src)
            {
                var (angle, confidence) = _coCalculator.PredictRotation(src, mask, useNew);
                return _maskCalculator.Process2(confidence > 0.001f ? angle : null);
            }
        }
    }

    /// <summary>仅新版按 1080p 的小地图尺寸归一化。</summary>
    private static Mat? ResizeForNewAlgorithm(Mat miniMap, bool useNew)
    {
        if (!useNew || (miniMap.Width == StandardMiniMapSize && miniMap.Height == StandardMiniMapSize))
        {
            return null;
        }

        var resized = new Mat();
        try
        {
            Cv2.Resize(miniMap, resized, new Size(StandardMiniMapSize, StandardMiniMapSize), 0, 0, InterpolationFlags.Linear);
            return resized;
        }
        catch
        {
            resized.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_bufferLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _coCalculator.Dispose();
            _maskCalculator.Dispose();
        }
    }
}
