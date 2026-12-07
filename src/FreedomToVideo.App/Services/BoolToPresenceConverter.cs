using System.Windows.Data;
using System.Globalization;
using FreedomToVideo.Services;

namespace FreedomToVideo.Services;

public sealed class BoolToPresenceConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => LanguageManager.Instance.Get(value is true ? "L.Yes" : "L.No");

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
