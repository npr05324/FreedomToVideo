using System.Windows;
using FreedomToVideo.ViewModels;

namespace FreedomToVideo.Views;

public partial class MetadataWindow : Window
{
    public MetadataWindow(MetadataViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        MetadataViewControl.DataContext = viewModel;
        Loaded += (_, _) => Services.ThemeService.ApplyWindowChrome(this);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
