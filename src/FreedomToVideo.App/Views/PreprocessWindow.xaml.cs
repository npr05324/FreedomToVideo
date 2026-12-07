using System.IO;
using System.Windows;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.Views;

public partial class PreprocessWindow : Window
{
    private readonly ProprietaryFormatProcessor _processor;
    private readonly string _inputPath;
    private CancellationTokenSource? _cts;
    private bool _running;

    public PreprocessWindow(ProprietaryFormatProcessor processor, string inputPath)
    {
        InitializeComponent();
        _processor = processor;
        _inputPath = inputPath;
        FileNameText.Text = Path.GetFileName(inputPath);
        Loaded += async (_, _) =>
        {
            Services.ThemeService.ApplyWindowChrome(this);
            await StartAsync();
        };
        Closing += (_, _) => _cts?.Cancel();
    }

    public ProcessingResult? Result { get; private set; }

    private async Task StartAsync()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        CancelButton.IsEnabled = true;
        SaveCopyButton.IsEnabled = false;
        OpenButton.IsEnabled = false;
        ResultCard.Visibility = Visibility.Collapsed;
        StatusText.Text = LanguageManager.Instance.Get("L.FormatProbing");

        try
        {
            FormatProbeResult probe = await _processor.ProbeAsync(_inputPath, _cts.Token);
            FormatText.Text = $"{probe.Description} · {probe.Extension} · {probe.MagicHex}";
            StatusText.Text = LanguageManager.Instance.Get("L.Carving");

            var progress = new Progress<ProcessingProgress>(p =>
            {
                Progress.Value = p.Percent;
                StatusText.Text = LanguageManager.Instance.Get(p.StatusKey);
                DetailText.Text = p.Detail;
            });

            Result = await _processor.ProcessAsync(_inputPath, progress, cancellationToken: _cts.Token);
            if (Result.Success)
            {
                Progress.Value = 100;
                StatusText.Text = LanguageManager.Instance.Get("L.PreprocessComplete");
                OutputText.Text = Result.OutputPath;
                DetailText.Text = Result.Message;
                ResultCard.Visibility = Visibility.Visible;
                SaveCopyButton.IsEnabled = true;
                OpenButton.IsEnabled = true;
                CancelButton.Content = LanguageManager.Instance.Get("L.Close");
            }
            else
            {
                StatusText.Text = LanguageManager.Instance.Get("L.PreprocessFailed");
                DetailText.Text = Result.Message;
                CancelButton.Content = LanguageManager.Instance.Get("L.Close");
                AppLog.Warn("Preprocessing failed: " + Result.Message);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = LanguageManager.Instance.Get("L.PreprocessCancelled");
            DetailText.Text = string.Empty;
        }
        catch (Exception ex)
        {
            AppLog.Error("Preprocessing exception", ex);
            StatusText.Text = LanguageManager.Instance.Get("L.PreprocessFailed");
            DetailText.Text = ex.Message;
        }
        finally
        {
            _running = false;
            CancelButton.IsEnabled = true;
        }
    }

    private void SaveCopy_Click(object sender, RoutedEventArgs e)
    {
        if (Result is null || !Result.Success) return;
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Instance.Get("L.ChooseSavePath"),
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = Path.GetFileNameWithoutExtension(_inputPath) + "_standard.mp4"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            File.Copy(Result.OutputPath, dialog.FileName, overwrite: true);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
            DetailText.Text = LanguageManager.Instance.Format("L.Saved", dialog.FileName);
        }
        catch (Exception ex)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Format("L.Failed", ex.Message), ToastKind.Error);
            DetailText.Text = ex.Message;
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Result is { Success: true }) DialogResult = true;
        else Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _cts?.Cancel();
            return;
        }
        DialogResult = false;
    }
}
