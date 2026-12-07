using System.Windows;

namespace FreedomToVideo.Views;

public partial class ShortcutsWindow : Window
{
    public ShortcutsWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => Services.ThemeService.ApplyWindowChrome(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
