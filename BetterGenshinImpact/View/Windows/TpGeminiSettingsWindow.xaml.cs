using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.Helpers.Ui;

namespace BetterGenshinImpact.View.Windows;

public partial class TpGeminiSettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly TpTaskGeminiConfig _config;
    private readonly TpConfig _tpConfig;

    public TpConfig SharedTpConfig => _tpConfig;

    public ObservableCollection<string> StatueCountryList { get; } = new();

    public ObservableCollection<string> StatueAreaList { get; } = new();

    public TpGeminiSettingsWindow(TpTaskGeminiConfig config, TpConfig tpConfig)
    {
        _config = config;
        _tpConfig = tpConfig;
        DataContext = _config;
        InitializeStatueLists();
        InitializeComponent();
        SourceInitialized += (_, _) => WindowHelper.TryApplySystemBackdrop(this);
    }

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

        RebuildStatueAreas(_tpConfig.ReviveStatueOfTheSevenCountry);
        UpdateRevivePoint(_tpConfig.ReviveStatueOfTheSevenCountry, _tpConfig.ReviveStatueOfTheSevenArea);
    }

    private void RebuildStatueAreas(string country)
    {
        var savedArea = _tpConfig.ReviveStatueOfTheSevenArea;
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

        if (string.IsNullOrEmpty(savedArea) || !StatueAreaList.Contains(savedArea))
        {
            _tpConfig.ReviveStatueOfTheSevenArea = StatueAreaList.FirstOrDefault() ?? string.Empty;
        }
        else
        {
            _tpConfig.ReviveStatueOfTheSevenArea = savedArea;
        }
    }

    private void OnStatueCountryChanged(object sender, SelectionChangedEventArgs e)
    {
        var country = (sender as ComboBox)?.SelectedItem as string;
        if (string.IsNullOrEmpty(country))
        {
            country = _tpConfig.ReviveStatueOfTheSevenCountry;
        }
        if (string.IsNullOrEmpty(country)) return;

        if (_tpConfig.ReviveStatueOfTheSevenCountry != country)
        {
            _tpConfig.ReviveStatueOfTheSevenCountry = country;
        }

        RebuildStatueAreas(country);
        UpdateRevivePoint(country, _tpConfig.ReviveStatueOfTheSevenArea);
    }

    private void OnStatueAreaChanged(object sender, SelectionChangedEventArgs e)
    {
        var area = (sender as ComboBox)?.SelectedItem as string;
        if (string.IsNullOrEmpty(area)) return;
        UpdateRevivePoint(_tpConfig.ReviveStatueOfTheSevenCountry, area);
    }

    private void UpdateRevivePoint(string country, string area)
    {
        if (string.IsNullOrEmpty(country) || string.IsNullOrEmpty(area)) return;

        var goddess = MapLazyAssets.Get().GoddessPositions.Values
            .FirstOrDefault(g => g.Country == country && g.Level1Area == area);
        if (goddess == null) return;

        _tpConfig.ReviveStatueOfTheSevenCountry = country;
        _tpConfig.ReviveStatueOfTheSevenArea = area;
        _tpConfig.ReviveStatueOfTheSevenPointX = goddess.X;
        _tpConfig.ReviveStatueOfTheSevenPointY = goddess.Y;
        _tpConfig.ReviveStatueOfTheSeven = goddess;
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
