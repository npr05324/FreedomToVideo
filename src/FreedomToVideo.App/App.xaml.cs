using System.Windows;
using System.Windows.Threading;
using FreedomToVideo.Services;

namespace FreedomToVideo;

public partial class App : Application
{
    public static SettingsService Settings { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        base.OnStartup(e);

        AppPaths.EnsureDirectories();
        Settings.Load();
        AI.AiAcceleratorService.Instance.Mode = Settings.Current.AiAccelerationMode;
        ThemeService.Apply(Settings.Current.Theme);
        LanguageManager.Instance.Initialize(Settings.Current.Language);
        NativeBootstrap.Initialize();
        if (NativeBootstrap.VlcAvailable)
        {
            // Warm VLC's plugin tree in the background so the first file opens quickly.
            _ = Engines.VlcRuntime.WarmupAsync();
        }
        _ = AppPaths.CleanupOldCacheAsync(TimeSpan.FromHours(24), 4L * 1024 * 1024 * 1024);
        _ = OpsecCleanupService.CleanupOrphanedTempArtifactsAsync(TimeSpan.FromHours(1));

        AppLog.Info($"===== Application started v{AppPaths.Version} | {AppPaths.ProcessArchitecture} | PID {Environment.ProcessId} =====");
        AppLog.Info("Log directory: " + AppPaths.LogDirectory);
        AppLog.Info("Install directory: " + AppPaths.BaseDirectory);
        AppLog.Info("OS: " + AppPaths.OsDescription);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { AI.LicensePlateDetectorService.Instance.Dispose(); } catch { /* ignore */ }
        try { AI.PlateEnhancementService.Instance.Dispose(); } catch { /* ignore */ }
        try { AI.KoreanPlateOcrService.Instance.Dispose(); } catch { /* ignore */ }
        try { AI.RoadObjectDetectorService.Instance.Dispose(); } catch { /* ignore */ }
        try { AI.FaceDetectorService.Instance.Dispose(); } catch { /* ignore */ }
        try { Settings.Save(); } catch { /* ignore */ }
        AppLog.Info("Shutdown: exit");
        base.OnExit(e);
    }

    /// <summary>
    /// Last line of defence for shutdown: if the process is still alive after
    /// <paramref name="timeout"/> (a native engine is stuck while being stopped), end it.
    /// Settings are saved before this is armed and source videos are only ever opened
    /// read-only, so nothing can be lost.
    /// </summary>
    public static void ArmExitWatchdog(TimeSpan timeout)
    {
        // Only the real application process exits with its main window. Hosts that embed MainWindow
        // (the window regression runners) keep running after closing it.
        if (Current is not App) return;
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(timeout);
            AppLog.Warn($"Shutdown did not finish within {timeout.TotalSeconds:0}s; forcing process exit.");
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "ExitWatchdog"
        };
        watchdog.Start();
    }

    private static long _lastDispatcherAlertTick;

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex) AppLog.Error("Unhandled exception", ex);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Dispatcher exception", e.Exception);
        e.Handled = true;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastDispatcherAlertTick) < 3000) return;
        Volatile.Write(ref _lastDispatcherAlertTick, now);

        try
        {
            if (MainWindow is { IsLoaded: true, IsVisible: true })
            {
                ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, e.Exception.Message);
                return;
            }
        }
        catch { /* fall back to MessageBox if toast itself failed at startup */ }

        try
        {
            MessageBox.Show(
                LanguageManager.Instance.Format("L.Failed", e.Exception.Message),
                LanguageManager.Instance.Get("L.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { /* ignore */ }
    }
}
