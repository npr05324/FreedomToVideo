using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FreedomToVideo.Engines;
using FreedomToVideo.Models;

namespace FreedomToVideo.Services;

public enum AppTheme
{
    Light,
    Dark
}

public sealed class AppSettings
{
    public AppLanguage Language { get; set; } = AppLanguage.Korean;
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    /// <summary>Set once the editor-style layout (v1.0.3) has switched existing installs to the dark theme.</summary>
    public bool EditorLayoutThemeApplied { get; set; }
    public bool ShowNavigator { get; set; } = true;
    public CaptureImageFormat CaptureFormat { get; set; } = CaptureImageFormat.Png;
    public CaptureMode CaptureMode { get; set; } = CaptureMode.Both;
    public int JumpSeconds { get; set; } = 5;
    public EngineKind PreferredEngine { get; set; } = EngineKind.Auto;
    public bool ShowMetadataDrawer { get; set; }
    public string LastDirectory { get; set; } = string.Empty;
    public List<string> RecentFiles { get; set; } = new();
    public double PlaybackRate { get; set; } = 1.0;
    public bool ShowCaptureConfirmation { get; set; } = true;
    public bool CaptureIncludeInfoBar { get; set; } = false;
    public bool CaptureWithRedaction { get; set; } = false;
    public MultiChannelCaptureScope MultiChannelCaptureScope { get; set; } = MultiChannelCaptureScope.CompositeGrid;
    public bool ExportWriteIntegrityFile { get; set; } = true;
    public bool ShowBeginnerTips { get; set; } = true;
    public bool IsExpertMode { get; set; }
    public bool HasCompletedTutorial { get; set; } = false;
    public AI.AiAccelerationMode AiAccelerationMode { get; set; } = AI.AiAccelerationMode.Auto;
}

/// <summary>Persists UI preferences locally. No cloud, no telemetry, no network.</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _saveLock = new();
    private readonly string? _settingsFile;

    public SettingsService() { }

    internal SettingsService(string settingsFile) => _settingsFile = settingsFile;

    private string SettingsFile => _settingsFile ?? AppPaths.SettingsFile;
    private CancellationTokenSource? _deferredSaveCts;

    public AppSettings Current { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                string json = File.ReadAllText(SettingsFile);
                Current = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings load failed, using defaults: " + ex.Message);
            Current = new AppSettings();
        }

        // The editor-style layout is designed dark-first: move existing installs to dark once.
        // A later choice of the light theme (Ctrl+D) is kept, because the flag is then already set.
        if (!Current.EditorLayoutThemeApplied)
        {
            Current.Theme = AppTheme.Dark;
            Current.EditorLayoutThemeApplied = true;
        }

        Current.JumpSeconds = Math.Clamp(Current.JumpSeconds, 1, 5);
        Current.PlaybackRate = Math.Clamp(Current.PlaybackRate, 0.1, 4.0);
    }

    /// <summary>Debounces frequent UI preference changes (400 ms) and writes on a background thread.</summary>
    public void SaveDeferred()
    {
        CancellationToken token;
        lock (_saveLock)
        {
            _deferredSaveCts?.Cancel();
            _deferredSaveCts?.Dispose();
            _deferredSaveCts = new CancellationTokenSource();
            token = _deferredSaveCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, token).ConfigureAwait(false);
                Save();
            }
            catch (OperationCanceledException) { }
        });
    }

    public void Save()
    {
        try
        {
            lock (_saveLock)
            {
                string json = JsonSerializer.Serialize(Current, JsonOptions);
                string temp = $"{SettingsFile}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, SettingsFile, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings save failed: " + ex.Message);
        }
    }
}
