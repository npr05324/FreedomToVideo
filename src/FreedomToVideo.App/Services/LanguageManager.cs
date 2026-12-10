using System.ComponentModel;
using System.Globalization;
using System.Windows;

namespace FreedomToVideo.Services;

public enum AppLanguage
{
    Korean,
    English
}

/// <summary>
/// Runtime language switching using merged ResourceDictionaries. All views bind with
/// <c>DynamicResource</c>, so changing the dictionary updates the UI immediately without a restart.
/// </summary>
public sealed class LanguageManager : INotifyPropertyChanged
{
    private static readonly Lazy<LanguageManager> Lazy = new(() => new LanguageManager());
    public static LanguageManager Instance => Lazy.Value;

    private ResourceDictionary? _currentDictionary;
    private volatile IReadOnlyDictionary<string, string> _snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
    private AppLanguage _current = AppLanguage.Korean;

    public event EventHandler? LanguageChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    private LanguageManager()
    {
    }

    public AppLanguage Current => _current;

    public bool IsKorean => _current == AppLanguage.Korean;

    public string CurrentLabel => _current == AppLanguage.Korean ? "KOR" : "ENG";

    public string OtherLabel => _current == AppLanguage.Korean ? "ENG" : "KOR";

    public string CurrentCultureName => _current == AppLanguage.Korean ? "ko-KR" : "en-US";

    public void Initialize(AppLanguage language)
    {
        _current = language;
        ApplyDictionary(language);
        ApplyCulture(language);
    }

    public void Toggle()
    {
        SetLanguage(_current == AppLanguage.Korean ? AppLanguage.English : AppLanguage.Korean);
    }

    public void SetLanguage(AppLanguage language)
    {
        if (_current == language && _currentDictionary is not null) return;
        _current = language;
        ApplyDictionary(language);
        ApplyCulture(language);

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsKorean)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OtherLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentCultureName)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void ApplyCulture(AppLanguage language)
    {
        string name = language == AppLanguage.Korean ? "ko-KR" : "en-US";
        try
        {
            var culture = CultureInfo.GetCultureInfo(name);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            if (Application.Current?.Dispatcher is { } dispatcher)
            {
                dispatcher.Invoke(() =>
                {
                    CultureInfo.CurrentUICulture = culture;
                    CultureInfo.CurrentCulture = culture;
                });
            }
            else
            {
                CultureInfo.CurrentUICulture = culture;
                CultureInfo.CurrentCulture = culture;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Unable to apply culture " + name + ": " + ex.Message);
        }
    }

    private void ApplyDictionary(AppLanguage language)
    {
        Application? app = Application.Current;
        if (app is null)
        {
            _currentDictionary = new ResourceDictionary
            {
                Source = BuildUri(language)
            };
            UpdateSnapshot(_currentDictionary);
            return;
        }

        void Swap()
        {
            var dictionaries = app.Resources.MergedDictionaries;
            ResourceDictionary? old = dictionaries.FirstOrDefault(d =>
                d.Source is not null &&
                d.Source.OriginalString.Contains("Strings.", StringComparison.OrdinalIgnoreCase));

            var replacement = new ResourceDictionary { Source = BuildUri(language) };
            int index = old is null ? dictionaries.Count : dictionaries.IndexOf(old);
            if (old is not null) dictionaries.Remove(old);
            dictionaries.Insert(Math.Min(index, dictionaries.Count), replacement);
            _currentDictionary = replacement;
            UpdateSnapshot(replacement);
        }

        if (app.Dispatcher.CheckAccess()) Swap();
        else app.Dispatcher.Invoke(Swap);
    }

    private void UpdateSnapshot(ResourceDictionary dictionary)
    {
        var map = new Dictionary<string, string>(dictionary.Count, StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in dictionary)
        {
            if (entry.Key is string key && entry.Value is string val)
                map[key] = val;
        }
        _snapshot = map;
    }

    private static Uri BuildUri(AppLanguage language)
    {
        string file = language == AppLanguage.Korean ? "Strings.ko-KR.xaml" : "Strings.en-US.xaml";
        return new Uri($"pack://application:,,,/FreedomToVideo;component/Resources/{file}", UriKind.Absolute);
    }

    /// <summary>Returns a localized string. Safe from any thread without touching WPF resources on background threads.</summary>
    public string Get(string key)
    {
        if (_snapshot.TryGetValue(key, out string? cached)) return cached;
        try
        {
            Application? app = Application.Current;
            if (app is not null && app.Dispatcher.CheckAccess())
            {
                object? value = app.TryFindResource(key);
                if (value is string s) return s;
            }
            if (_currentDictionary is not null && _currentDictionary.Contains(key))
                return _currentDictionary[key] as string ?? key;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Language resource lookup failed for '{key}': {ex.Message}");
        }
        return key;
    }

    /// <summary>
    /// Chooses between a Korean and an English message built in code (for sentences with runtime values).
    /// Fixed UI labels belong in Strings.*.xaml instead.
    /// </summary>
    public static string Pick(string korean, string english) => _forceKorean > 0 || Instance.IsKorean ? korean : english;

    [ThreadStatic] private static int _forceKorean;

    /// <summary>
    /// Makes <see cref="Pick"/> return Korean on this thread until disposed. Used while building
    /// Korean-only documents (reference PDF) so their content does not follow the UI language.
    /// </summary>
    public static IDisposable UseKorean()
    {
        _forceKorean++;
        return new KoreanScope();
    }

    private sealed class KoreanScope : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _forceKorean--;
        }
    }

    public string Format(string key, params object?[] args)
    {
        string template = Get(key);
        try { return string.Format(CultureInfo.CurrentCulture, template, args); }
        catch { return template; }
    }
}
