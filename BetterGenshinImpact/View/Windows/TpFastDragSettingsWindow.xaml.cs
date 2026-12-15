using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.Helpers.Ui;

namespace BetterGenshinImpact.View.Windows;

public partial class TpFastDragSettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly TpTaskFastDragConfig _config;

    /// <summary>
    /// 七天神像国家候选列表（按 tp.json 中七天神像的点位顺序去重）
    /// </summary>
    public ObservableCollection<string> StatueCountryList { get; } = new();

    /// <summary>
    /// 当前国家下的七天神像区域候选列表
    /// </summary>
    public ObservableCollection<string> StatueAreaList { get; } = new();

    public TpFastDragSettingsWindow(TpTaskFastDragConfig config)
    {
        _config = config;
        DataContext = _config;
        InitializeStatueLists();
        InitializeComponent();
        SourceInitialized += (_, _) => WindowHelper.TryApplySystemBackdrop(this);
    }

    /// <summary>
    /// 初始化国家列表，并按当前配置回填区域列表与点位坐标。
    /// 必须在 InitializeComponent 之前执行，保证 ComboBox 首次绑定即有数据。
    /// </summary>
    private void InitializeStatueLists()
    {
        var countries = MapLazyAssets.Get().GoddessPositions.Values
            .OrderBy(g => int.TryParse(g.Id, out var id) ? id : int.MaxValue)
            .GroupBy(g => g.Country)
            .Select(grp => grp.Key);
        StatueCountryList.Clear();
        foreach (var country in countries)
        {
            if (!string.IsNullOrEmpty(country))
            {
                StatueCountryList.Add(country);
            }
        }

        // 用配置里已保存的国家/区域重建区域列表，避免依赖 SelectionChanged 的触发时机
        RebuildStatueAreas(_config.ReviveStatueOfTheSevenCountry);
        UpdateRevivePoint(_config.ReviveStatueOfTheSevenCountry, _config.ReviveStatueOfTheSevenArea);
    }

    /// <summary>
    /// 按国家重建区域列表，并尽量保持配置里记录的区域处于选中状态。
    /// </summary>
    private void RebuildStatueAreas(string country)
    {
        // 先保存当前区域：StatueAreaList.Clear() 会让区域 ComboBox 的 TwoWay 绑定把
        // ReviveStatueOfTheSevenArea 回写成 null，若在此之后才读配置就永远读不到原值，
        // 结果是每次打开窗口/切换国家都把用户已保存的区域悄悄改成第一个可用区域。
        var savedArea = _config.ReviveStatueOfTheSevenArea;

        StatueAreaList.Clear();
        if (string.IsNullOrEmpty(country)) return;

        var areas = MapLazyAssets.Get().GoddessPositions.Values
            .Where(g => g.Country == country)
            .OrderBy(g => int.TryParse(g.Id, out var id) ? id : int.MaxValue)
            .GroupBy(g => g.Level1Area)
            .Select(grp => grp.Key);
        foreach (var area in areas)
        {
            if (!string.IsNullOrEmpty(area))
            {
                StatueAreaList.Add(area);
            }
        }

        // 配置里的区域在当前国家下不存在时，退回第一个可用区域
        if (string.IsNullOrEmpty(savedArea) || !StatueAreaList.Contains(savedArea))
        {
            _config.ReviveStatueOfTheSevenArea = StatueAreaList.FirstOrDefault() ?? string.Empty;
        }
        else
        {
            _config.ReviveStatueOfTheSevenArea = savedArea;
        }
    }

    /// <summary>
    /// 国家变化时重建区域列表，并回填点位坐标。
    /// </summary>
    private void OnStatueCountryChanged(object sender, SelectionChangedEventArgs e)
    {
        var country = (sender as ComboBox)?.SelectedItem as string;
        if (string.IsNullOrEmpty(country))
        {
            country = _config.ReviveStatueOfTheSevenCountry;
        }
        if (string.IsNullOrEmpty(country)) return;

        if (_config.ReviveStatueOfTheSevenCountry != country)
        {
            _config.ReviveStatueOfTheSevenCountry = country;
        }

        RebuildStatueAreas(country);
        UpdateRevivePoint(country, _config.ReviveStatueOfTheSevenArea);
    }

    /// <summary>
    /// 按国家 + 一级区域找到七天神像点位，并把坐标写回配置（两个引擎各写各的配置）。
    /// </summary>
    private void UpdateRevivePoint(string country, string area)
    {
        if (string.IsNullOrEmpty(country) || string.IsNullOrEmpty(area)) return;

        var goddess = MapLazyAssets.Get().GoddessPositions.Values
            .FirstOrDefault(g => g.Country == country && g.Level1Area == area);
        if (goddess == null) return;

        _config.ReviveStatueOfTheSevenCountry = country;
        _config.ReviveStatueOfTheSevenArea = area;
        _config.ReviveStatueOfTheSevenPointX = goddess.X;
        _config.ReviveStatueOfTheSevenPointY = goddess.Y;
        _config.ReviveStatueOfTheSeven = goddess;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        _config.ResetToDefaults();
    }
}
