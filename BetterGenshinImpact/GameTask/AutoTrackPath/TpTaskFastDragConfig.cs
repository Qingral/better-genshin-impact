using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;

namespace BetterGenshinImpact.GameTask.AutoTrackPath;

/// <summary>
/// 茶包版快速拖动传送引擎（TpTaskFastDrag）的独立参数命名空间。
///
/// 设计：与 <see cref="TpConfig"/>（莫版标准引擎参数）完全隔离——
/// - 保存于 AllConfig.TpTaskFastDragConfig，与 TpConfig 是 config.json 中的两个独立节点；
/// - 莫版老用户的 TpConfig 数值不会流入茶包引擎，茶包引擎也不会改写莫版参数；
/// - 字段名与茶包版 TpConfig 中快速拖动所需的成员保持一致，因此 TpTaskFastDrag 只需
///   把 _tpConfig 指向本对象即可，无需改动引擎主体逻辑。
///
/// 默认值逐项取自茶包版 TpConfig / TpTaskFastDragConfig 的原始默认值。
/// </summary>
public partial class TpTaskFastDragConfig : ObservableValidator
{
    // ===== 与标准引擎语义一致、但独立存放的共享项 =====

    [ObservableProperty]
    private bool _mapZoomEnabled = true; // 地图缩放开关

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(600, int.MaxValue, ErrorMessage = "恰当的地图缩小的最小距离：>= 600")]
    private int _mapZoomOutDistance = 1000;

    partial void OnMapZoomOutDistanceChanged(int value)
    {
        if (value < 600)
        {
            MapZoomOutDistance = 1000;
        }
    }

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(200, 600, ErrorMessage = "恰当的地图缩小的最小距离:200-600")]
    private int _mapZoomInDistance = 400;

    partial void OnMapZoomInDistanceChanged(int value)
    {
        if (value is < 200 or > 600)
        {
            MapZoomInDistance = 400;
        }
    }

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1.0, 6.0)]
    private double _maxZoomLevel = 5.0; // 最大缩放等级

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(50, 500)]
    private double _tolerance = 200; // 允许的移动误差（茶包引擎未消费，保留以对齐字段集）

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(10, 500)]
    private int _maxIterations = 30; // 移动最大次数

    [ObservableProperty]
    private double _mapScaleFactor = 2.361; // 游戏坐标和 mapZoomLevel=1 时的像素比例因子

    [ObservableProperty]
    [property: JsonIgnore]
    private double _precisionThreshold = 0.05;

    // ===== 七天神像 / 回血 =====

    [ObservableProperty]
    private double _reviveStatueOfTheSevenPointX = 2296.4;

    [ObservableProperty]
    private double _reviveStatueOfTheSevenPointY = -824.4;

    [ObservableProperty]
    private string _reviveStatueOfTheSevenArea = "道成林";

    [ObservableProperty]
    private string _reviveStatueOfTheSevenCountry = "须弥";

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isReviveInNearestStatueOfTheSeven = false;

    [ObservableProperty]
    private GiTpPosition? _reviveStatueOfTheSeven;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _shouldMove = false;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1.0, 30.0, ErrorMessage = "恰当的回血等待时间：1.0-30.0")]
    private double _hpRestoreDuration = 5.0;

    partial void OnHpRestoreDurationChanged(double value)
    {
        if (value is < 1.0 or > 30.0)
        {
            HpRestoreDuration = 5.0;
        }
    }

    // ===== 快速拖动专属项 =====

    /// <summary>
    /// 拖动额外延时系数控制值：&gt;0 时 TpTaskFastDrag 的 _extraDelayFactor =
    /// 1.0 + MapZoomDistanceForce * 0.2；==0 时动态跑道模式（无额外延时）。
    /// </summary>
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(0, 5, ErrorMessage = "移动参数：0~5")]
    private double _mapZoomDistanceForce = 0;

    /// <summary>
    /// 最小缩放等级：目标传送点附近用于"拉开相邻传送点"的最放大下限。
    /// </summary>
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1.0, 6.0)]
    private double _minZoomLevel = 2.0;

    /// <summary>
    /// 缩放比例按钮的 x 坐标（1080p 配置坐标）。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private int _zoomButtonX = 47;

    /// <summary>
    /// 鼠标移动的时间间隔（毫秒）。1-100，数字越小移动鼠标越快；1 为最低（几乎无间隔）。
    /// </summary>
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1, 100, ErrorMessage = "鼠标移动的时间间隔：1-100")]
    private int _stepIntervalMilliseconds = 10;

    partial void OnStepIntervalMillisecondsChanged(int value)
    {
        if (value is < 1 or > 100)
        {
            StepIntervalMilliseconds = 10;
        }
    }

    /// <summary>
    /// 缩放比例按钮的最上 y 坐标（地图最大化时、且坐标是按钮中心）。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private int _zoomStartY = 468;

    /// <summary>
    /// 缩放比例按钮的最下 y 坐标（地图最小化时、且坐标是按钮中心）。
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore]
    private int _zoomEndY = 612;

    /// <summary>
    /// 传送操作整体延时（毫秒），茶包引擎用于点击/拖动之间的等待。1-100，1 为最低。
    /// </summary>
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1, 100, ErrorMessage = "传送操作延时：1-100")]
    private int _teleportOperationDelayMilliseconds = DefaultTeleportOperationDelayMilliseconds;

    public const int DefaultTeleportOperationDelayMilliseconds = 20;

    partial void OnTeleportOperationDelayMillisecondsChanged(int value)
    {
        if (value is < 1 or > 100)
        {
            TeleportOperationDelayMilliseconds = DefaultTeleportOperationDelayMilliseconds;
        }
    }

    // ===== 确认传送方式 =====

    /// <summary>
    /// 用 F 键代替鼠标点击来"确认传送"（默认开启）。
    ///
    /// 传送是两步：先在大地图上点击传送锚点选中它，锚点点开后会弹出「传送」按钮，
    /// 点这个按钮才真正开始传送。本开关只改第二步：
    /// 关闭 → 鼠标点击「传送」按钮（茶包原版行为）；
    /// 开启 → 不点击，直接发送一次 VK_F 完成确认。
    /// 第一步（选中锚点）始终是鼠标点击，不受本开关影响。
    /// </summary>
    [ObservableProperty]
    private bool _useFKeyForTeleportConfirm = true;

    /// <summary>
    /// 恢复茶包快速拖动引擎参数的出厂默认值。只影响本引擎参数，不触碰莫版标准引擎参数。
    /// </summary>
    public void ResetToDefaults()
    {
        MapZoomEnabled = true;
        MapZoomOutDistance = 1000;
        MapZoomInDistance = 400;
        MaxZoomLevel = 5.0;
        MinZoomLevel = 2.0;
        MapZoomDistanceForce = 0;
        StepIntervalMilliseconds = 10;
        TeleportOperationDelayMilliseconds = DefaultTeleportOperationDelayMilliseconds;
        Tolerance = 200;
        MaxIterations = 30;
        MapScaleFactor = 2.361;
        ReviveStatueOfTheSevenCountry = "须弥";
        ReviveStatueOfTheSevenArea = "道成林";
        ReviveStatueOfTheSevenPointX = 2296.4;
        ReviveStatueOfTheSevenPointY = -824.4;
        HpRestoreDuration = 5.0;
        UseFKeyForTeleportConfirm = true;
    }
}
