using System.Windows;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Helpers.Ui;

namespace BetterGenshinImpact.View.Windows;

public partial class TpGeminiSettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly TpTaskGeminiConfig _config;

    public TpGeminiSettingsWindow(TpTaskGeminiConfig config)
    {
        _config = config;
        DataContext = _config;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowHelper.TryApplySystemBackdrop(this);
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
