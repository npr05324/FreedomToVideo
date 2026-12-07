using System.Windows;
using FreedomToVideo.Services;

namespace FreedomToVideo.Views;

public partial class BeginnerGuideWindow : Window
{
    private readonly Action<bool>? _onShowHintsChanged;
    private readonly Action? _onLaunchInteractiveTour;
    private bool _initializing = true;

    public BeginnerGuideWindow(
        bool showBeginnerTips,
        Action<bool>? onShowHintsChanged = null,
        Action? onLaunchInteractiveTour = null)
    {
        InitializeComponent();
        _onShowHintsChanged = onShowHintsChanged;
        _onLaunchInteractiveTour = onLaunchInteractiveTour;
        ShowHintsCheckBox.IsChecked = showBeginnerTips;
        LaunchOverlayTourButton.Visibility = onLaunchInteractiveTour is not null ? Visibility.Visible : Visibility.Collapsed;
        _initializing = false;
        UpdateStepNavigationUi();
        Loaded += (_, _) => ThemeService.ApplyWindowChrome(this);
    }

    private void StepsTabControl_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateStepNavigationUi();

    private void UpdateStepNavigationUi()
    {
        if (!IsInitialized) return;
        int idx = Math.Max(0, StepsTabControl.SelectedIndex);
        int count = Math.Max(1, StepsTabControl.Items.Count);
        StepProgressText.Text = $"{idx + 1} / {count}";
        PrevStepButton.IsEnabled = idx > 0;
        NextStepButton.IsEnabled = idx < count - 1;
    }

    private void LaunchOverlayTour_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _onLaunchInteractiveTour?.Invoke();
    }

    private void ShowHints_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _onShowHintsChanged?.Invoke(ShowHintsCheckBox.IsChecked == true);
    }

    private void PrevStep_Click(object sender, RoutedEventArgs e)
    {
        if (StepsTabControl.SelectedIndex > 0)
            StepsTabControl.SelectedIndex--;
    }

    private void NextStep_Click(object sender, RoutedEventArgs e)
    {
        if (StepsTabControl.SelectedIndex < StepsTabControl.Items.Count - 1)
            StepsTabControl.SelectedIndex++;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
