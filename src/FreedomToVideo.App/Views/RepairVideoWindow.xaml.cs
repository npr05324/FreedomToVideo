using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.Views;

public partial class RepairVideoWindow : Window
{
    private readonly string _inputPath;
    private readonly VideoRepairService _service = new();
    private CancellationTokenSource? _cts;
    private bool _running;

    public VideoRepairResult? Result { get; private set; }
    public bool OpenRepairedRequested { get; private set; }

    public RepairVideoWindow(string inputPath, bool autoStart = false)
    {
        InitializeComponent();
        _inputPath = inputPath;
        SourcePathText.Text = inputPath;
        Loaded += async (_, _) =>
        {
            ThemeService.ApplyWindowChrome(this);
            if (autoStart) await RunRepairAsync();
        };
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await RunRepairAsync();

    private async Task RunRepairAsync()
    {
        if (_running) return;
        _running = true;
        StartButton.IsEnabled = false;
        SaveCopyButton.IsEnabled = false;
        OpenRepairedButton.IsEnabled = false;
        Progress.IsIndeterminate = false;
        Progress.Value = 5;
        ReportBox.Text = string.Empty;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var progress = new Progress<ProcessingProgress>(p =>
        {
            Progress.Value = Math.Clamp(p.Percent, 0, 100);
            StatusText.Text = LanguageManager.Instance.Get(p.StatusKey);
            if (!string.IsNullOrWhiteSpace(p.Detail))
                DetailText.Text = p.Detail;
        });

        try
        {
            Result = await _service.RepairAsync(_inputPath, progress, _cts.Token).ConfigureAwait(true);
            ReportBox.Text = Result.DetailReport;
            if (Result.Success)
            {
                Progress.Value = 100;
                StatusText.Text = Result.Summary;
                SaveCopyButton.IsEnabled = true;
                OpenRepairedButton.IsEnabled = true;
            }
            else
            {
                StatusText.Text = LanguageManager.Instance.Get("L.RepairFailed");
                DetailText.Text = Result.Summary;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = LanguageManager.Instance.Get("L.PreprocessCancelled");
        }
        catch (Exception ex)
        {
            AppLog.Error("RepairVideoWindow error", ex);
            StatusText.Text = LanguageManager.Instance.Get("L.RepairFailed");
            DetailText.Text = ex.Message;
        }
        finally
        {
            _running = false;
            StartButton.IsEnabled = Result is not { Success: true };
        }
    }

    private void SaveCopy_Click(object sender, RoutedEventArgs e)
    {
        if (Result is not { Success: true } || !File.Exists(Result.RepairedPath)) return;

        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Instance.Get("L.RepairSaveCopy"),
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = Path.GetFileNameWithoutExtension(_inputPath) + "_repaired.mp4",
            InitialDirectory = Path.GetDirectoryName(_inputPath)
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            AppPaths.EnsureNotOverwritingSource(dialog.FileName, _inputPath);
            File.Copy(Result.RepairedPath, dialog.FileName, overwrite: true);
            string reportPath = Path.Combine(
                Path.GetDirectoryName(dialog.FileName) ?? string.Empty,
                Path.GetFileNameWithoutExtension(dialog.FileName) + "_repair_report.txt");
            string report = Result.DetailReport
                + $"{Environment.NewLine}최종 저장 사본 경로: {dialog.FileName}"
                + $"{Environment.NewLine}저장 사본 크기:      {new FileInfo(dialog.FileName).Length:N0} bytes";
            File.WriteAllText(reportPath, report, new UTF8Encoding(true));
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private void OpenRepaired_Click(object sender, RoutedEventArgs e)
    {
        if (Result is not { Success: true } || !File.Exists(Result.RepairedPath)) return;
        OpenRepairedRequested = true;
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
