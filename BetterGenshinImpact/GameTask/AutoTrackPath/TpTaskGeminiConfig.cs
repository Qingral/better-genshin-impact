using System;
using System.ComponentModel.DataAnnotations;
using CommunityToolkit.Mvvm.ComponentModel;
using BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

namespace BetterGenshinImpact.GameTask.AutoTrackPath;

/// <summary>
/// 基米传送引擎（TpTaskGemini）的独立参数命名空间。
/// 保存于 AllConfig.TpTaskGeminiConfig，与 TpConfig、TpTaskFastDragConfig 完全隔离，兼容旧版 config.json 反序列化。
/// </summary>
public partial class TpTaskGeminiConfig : ObservableValidator
{
    public const double DefaultMaxZoomLevel = 6.0;
    public const double DefaultMinZoomLevel = 1.0;
    public const double MinDelayScale = 0.2;
    public const double DefaultDelayScale = 1.0;
    public const double MaxDelayScale = 3.0;
    public const double DefaultWheelZoomMaxDelta = 1.1;

    public const double DefaultCostSwitchAreaMs = 595.0;
    public const double DefaultCostZoomSliderBaseMs = 280.0;
    public const double DefaultCostZoomWheelBaseMs = 80.0;
    public const double DefaultCostDragFixedMs = 215.0;
    public const double DefaultCostDragMsPer100Px = 10.0;
    public const double DefaultCostLocalLocateMs = 55.0;
    public const double DefaultCostSecondarySelectMs = 595.0;
    public const int DefaultCompletionPollIntervalMilliseconds = 200;

    internal object CalibrationLock { get; } = new();
    internal int ResetVersion { get; private set; }

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(0.2, 3.0, ErrorMessage = "操作延时倍率范围：0.2 ~ 3.0")]
    private double _operationDelayScale = DefaultDelayScale;

    partial void OnOperationDelayScaleChanged(double value)
    {
        var normalized = NormalizeDelayScale(value);
        if (Math.Abs(normalized - value) > 1e-6)
        {
            OperationDelayScale = normalized;
        }
    }

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(0.2, 3.0, ErrorMessage = "识别延时倍率范围：0.2 ~ 3.0")]
    private double _recognitionDelayScale = DefaultDelayScale;

    partial void OnRecognitionDelayScaleChanged(double value)
    {
        var normalized = NormalizeDelayScale(value);
        if (Math.Abs(normalized - value) > 1e-6)
        {
            RecognitionDelayScale = normalized;
        }
    }

    [ObservableProperty]
    private bool _mapZoomEnabled = true;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1.0, 6.0)]
    private double _maxZoomLevel = DefaultMaxZoomLevel;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1.0, 6.0)]
    private double _minZoomLevel = DefaultMinZoomLevel;

    [ObservableProperty]
    private bool _enableWheelZoom = true;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(0.1, 2.5)]
    private double _wheelZoomMaxDelta = DefaultWheelZoomMaxDelta;

    [ObservableProperty]
    private bool _allowDragOutsideWindow = true;

    [ObservableProperty]
    private bool _enableParallelMiniMapLocate = true;

    [ObservableProperty]
    private bool _useFastOpenMap = false;

    [ObservableProperty]
    private bool _useLandmarkPositioning = true;

    [ObservableProperty]
    private bool _debugProbeMode = false;

    [ObservableProperty]
    private bool _verboseLogEnabled = false;

    [ObservableProperty]
    private double _costSwitchAreaMs = DefaultCostSwitchAreaMs;

    [ObservableProperty]
    private double _costZoomSliderBaseMs = DefaultCostZoomSliderBaseMs;

    [ObservableProperty]
    private double _costZoomWheelBaseMs = DefaultCostZoomWheelBaseMs;

    [ObservableProperty]
    private double _costDragFixedMs = DefaultCostDragFixedMs;

    [ObservableProperty]
    private double _costDragMsPer100Px = DefaultCostDragMsPer100Px;

    [ObservableProperty]
    private double _costLocalLocateMs = DefaultCostLocalLocateMs;

    [ObservableProperty]
    private double _costSecondarySelectMs = DefaultCostSecondarySelectMs;

    public static double NormalizeDelayScale(double value)
    {
        var clamped = ClampFinite(value, MinDelayScale, MaxDelayScale, DefaultDelayScale);
        return Math.Round(Math.Round(clamped * 5.0, MidpointRounding.AwayFromZero) * 0.2, 1, MidpointRounding.AwayFromZero);
    }

    internal GeminiDelayProfile CreateDelayProfile()
    {
        return GeminiDelayProfile.Create(OperationDelayScale, RecognitionDelayScale);
    }

    public TpTaskGeminiConfig CreateNormalizedSnapshot()
    {
        lock (CalibrationLock)
        {
            var minZoom = ClampFinite(MinZoomLevel, 1.0, 6.0, DefaultMinZoomLevel);
            var maxZoom = Math.Max(minZoom, ClampFinite(MaxZoomLevel, 1.0, 6.0, DefaultMaxZoomLevel));
            return new TpTaskGeminiConfig
            {
                OperationDelayScale = NormalizeDelayScale(OperationDelayScale),
                RecognitionDelayScale = NormalizeDelayScale(RecognitionDelayScale),
                MapZoomEnabled = MapZoomEnabled,
                MinZoomLevel = minZoom,
                MaxZoomLevel = maxZoom,
                EnableWheelZoom = EnableWheelZoom,
                WheelZoomMaxDelta = ClampFinite(WheelZoomMaxDelta, 0.1, 2.5, DefaultWheelZoomMaxDelta),
                AllowDragOutsideWindow = AllowDragOutsideWindow,
                EnableParallelMiniMapLocate = EnableParallelMiniMapLocate,
                UseFastOpenMap = UseFastOpenMap,
                UseLandmarkPositioning = UseLandmarkPositioning,
                DebugProbeMode = DebugProbeMode,
                VerboseLogEnabled = VerboseLogEnabled,
                CostSwitchAreaMs = ClampFinite(CostSwitchAreaMs, 50.0, 5000.0, DefaultCostSwitchAreaMs),
                CostZoomSliderBaseMs = ClampFinite(CostZoomSliderBaseMs, 30.0, 3000.0, DefaultCostZoomSliderBaseMs),
                CostZoomWheelBaseMs = ClampFinite(CostZoomWheelBaseMs, 20.0, 2000.0, DefaultCostZoomWheelBaseMs),
                CostDragFixedMs = ClampFinite(CostDragFixedMs, 20.0, 3000.0, DefaultCostDragFixedMs),
                CostDragMsPer100Px = ClampFinite(CostDragMsPer100Px, 1.0, 500.0, DefaultCostDragMsPer100Px),
                CostLocalLocateMs = ClampFinite(CostLocalLocateMs, 5.0, 1000.0, DefaultCostLocalLocateMs),
                CostSecondarySelectMs = CostSecondarySelectMs <= 0.0
                    ? DefaultCostSecondarySelectMs
                    : ClampFinite(CostSecondarySelectMs, 50.0, 3000.0, DefaultCostSecondarySelectMs),
                ResetVersion = ResetVersion,
            };
        }
    }

    public void ResetToDefaults()
    {
        lock (CalibrationLock)
        {
            ResetVersion++;
            OperationDelayScale = DefaultDelayScale;
            RecognitionDelayScale = DefaultDelayScale;
            MapZoomEnabled = true;
            MaxZoomLevel = DefaultMaxZoomLevel;
            MinZoomLevel = DefaultMinZoomLevel;
            EnableWheelZoom = true;
            WheelZoomMaxDelta = DefaultWheelZoomMaxDelta;
            AllowDragOutsideWindow = true;
            EnableParallelMiniMapLocate = true;
            UseFastOpenMap = false;
            UseLandmarkPositioning = true;
            DebugProbeMode = false;
            VerboseLogEnabled = false;
            CostSwitchAreaMs = DefaultCostSwitchAreaMs;
            CostZoomSliderBaseMs = DefaultCostZoomSliderBaseMs;
            CostZoomWheelBaseMs = DefaultCostZoomWheelBaseMs;
            CostDragFixedMs = DefaultCostDragFixedMs;
            CostDragMsPer100Px = DefaultCostDragMsPer100Px;
            CostLocalLocateMs = DefaultCostLocalLocateMs;
            CostSecondarySelectMs = DefaultCostSecondarySelectMs;
        }
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
    {
        return double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
    }
}
