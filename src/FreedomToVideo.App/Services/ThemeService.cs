using System.Windows;

namespace FreedomToVideo.Services;

/// <summary>
/// Swaps the KRDS light/dark token dictionary at runtime. The control styles and all
/// view brushes use DynamicResource, so open windows update without being recreated.
/// </summary>
public static class ThemeService
{
    private const string DarkColorsUri =
        "pack://application:,,,/FreedomToVideo;component/Themes/KrdsDarkColors.xaml";

    private static ResourceDictionary? _darkDictionary;

    public static event EventHandler? ThemeChanged;
    public static AppTheme Current { get; private set; } = AppTheme.Light;

    public static void Apply(AppTheme theme)
    {
        Current = theme;
        Application? app = Application.Current;
        if (app is null) return;

        var merged = app.Resources.MergedDictionaries;
        ResourceDictionary? existing = merged.FirstOrDefault(d =>
            d.Source is not null &&
            d.Source.OriginalString.Contains("KrdsDarkColors.xaml", StringComparison.OrdinalIgnoreCase));

        if (theme == AppTheme.Dark)
        {
            if (existing is null)
            {
                _darkDictionary = new ResourceDictionary { Source = new Uri(DarkColorsUri, UriKind.Absolute) };
                merged.Add(_darkDictionary);
            }
        }
        else if (existing is not null)
        {
            merged.Remove(existing);
            _darkDictionary = null;
        }

        foreach (Window window in app.Windows)
            ApplyWindowChrome(window);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Applies the Windows 10/11 dark title bar when available. Older builds
    /// simply ignore the DWM attribute, leaving the standard title bar intact.</summary>
    public static void ApplyWindowChrome(Window window)
    {
        try
        {
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            int dark = Current == AppTheme.Dark ? 1 : 0;
            // DWMWA_USE_IMMERSIVE_DARK_MODE: 20 on current Windows 10/11,
            // 19 on older Windows 10 builds.
            if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
        }
        catch
        {
            // A non-DWM window or an older OS is fine; the content theme still applies.
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
