using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using FreedomToVideo.Services;

namespace FreedomToVideo.Views;

public partial class JumpToTimeWindow : Window
{
    private readonly long _durationMs;
    private readonly double _fps;

    public JumpToTimeWindow(long currentMs, long durationMs, double fps)
    {
        InitializeComponent();
        _durationMs = Math.Max(0, durationMs);
        _fps = fps > 0 ? fps : 30.0;

        var ts = TimeSpan.FromMilliseconds(Math.Max(0, currentMs));
        InputBox.Text = $"{(long)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
        Loaded += (_, _) =>
        {
            ThemeService.ApplyWindowChrome(this);
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    public long TargetMs { get; private set; }

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseTarget(InputBox.Text, out long ms))
        {
            InputError.Text = LanguageManager.Instance.Get("L.JumpInvalid");
            InputError.Visibility = Visibility.Visible;
            UIElementAutomationPeer.CreatePeerForElement(InputError)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            InputBox.Focus();
            InputBox.SelectAll();
            return;
        }
        TargetMs = _durationMs > 0 ? Math.Clamp(ms, 0, _durationMs) : Math.Max(0, ms);
        DialogResult = true;
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (InputError is not null) InputError.Visibility = Visibility.Collapsed;
    }

    private bool TryParseTarget(string? raw, out long ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string text = raw.Trim();

        // Frame index: F1234 or f1234 or #1234
        if ((text.StartsWith('F') || text.StartsWith('f') || text.StartsWith('#')) &&
            long.TryParse(text[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long frame) &&
            frame >= 0)
        {
            return TryMilliseconds(frame / _fps, out ms);
        }

        // Plain seconds: 125 or 125.5
        if (!text.Contains(':') &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
            seconds >= 0)
        {
            return TryMilliseconds(seconds, out ms);
        }

        // MM:SS(.fff) or HH:MM:SS(.fff)
        string[] parts = text.Split(':');
        if (parts.Length is 2 or 3)
        {
            int offset = parts.Length == 3 ? 0 : -1;
            long hours = 0;
            if (offset == 0 && (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out hours) || hours < 0))
                return false;
            if (!int.TryParse(parts[offset + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) || minutes < 0 || minutes >= 60)
                return false;
            if (!double.TryParse(parts[offset + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out double secs) || secs < 0 || secs >= 60)
                return false;

            double totalSeconds = hours * 3600.0 + minutes * 60.0 + secs;
            return TryMilliseconds(totalSeconds, out ms);
        }

        return false;
    }

    private static bool TryMilliseconds(double seconds, out long milliseconds)
    {
        double rounded = Math.Round(seconds * 1000.0);
        if (rounded >= 0 && rounded < (double)long.MaxValue)
        {
            milliseconds = (long)rounded;
            return true;
        }
        milliseconds = 0;
        return false;
    }
}
