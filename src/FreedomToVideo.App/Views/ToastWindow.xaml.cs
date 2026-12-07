using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;

namespace FreedomToVideo.Views;

public partial class ToastWindow : Window
{
    public bool AllowClose { get; set; }

    public ToastWindow()
    {
        InitializeComponent();
        Opacity = 0;
        Loaded += (_, _) => BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        Closing += OnToastClosing;
    }

    private void OnToastClosing(object? sender, CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    public void SetItemsSource(System.Collections.IEnumerable source) => ToastItems.ItemsSource = source;
}
