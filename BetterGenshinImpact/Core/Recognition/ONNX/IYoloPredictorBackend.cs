using System;
using Compunet.YoloSharp.Data;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace BetterGenshinImpact.Core.Recognition.ONNX;

/// <summary>
///     可替换 YoloSharp（ORT）直推路径的图像预测器后端抽象，当前实现为 ncnn（NcnnYoloPredictor）。
///     实现者须自行串行化 Detect / Classify（调用方可能从多线程进入）。
///     声明为 public 是因为它出现在 public 类 BgiYoloPredictor 的构造函数签名里，
///     internal 会触发 CS0051（参数类型可访问性低于方法）；后端选型仍属装配细节，外部不应直接实现。
/// </summary>
public interface IYoloPredictorBackend : IDisposable
{
    /// <summary>是否为分类模型（输出类别分数）；否则为检测模型（输出边界框）。</summary>
    bool IsClassifier { get; }

    /// <summary>后端与模型的描述名（日志与诊断展示用）。</summary>
    string ConfigName { get; }

    YoloResult<Detection> Detect(Image<Rgb24> image);

    YoloResult<Classification> Classify(Image<Rgb24> image);
}
