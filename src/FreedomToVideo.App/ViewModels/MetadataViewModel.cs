using System.IO;
using System.Windows;
using System.Windows.Controls;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.ViewModels;

public sealed class MetadataViewModel : ObservableObject
{
    private MediaMetadata? _metadata;
    private string _hashVerificationStatusText = string.Empty;
    private bool _hasHashVerificationResult;
    private bool _isHashVerifiedMatch;

    public MetadataViewModel()
    {
        CopyAllCommand = new RelayCommand(CopyAll, () => Metadata is not null);
        CopyHashCommand = new RelayCommand<string>(CopyHash);
        VerifyHashCommand = new RelayCommand(VerifyHash, () => Metadata is not null);
        SaveTextCommand = new RelayCommand(SaveText, () => Metadata is not null);
        SavePdfCommand = new AsyncRelayCommand(SavePdfAsync, () => Metadata is not null);
        OpenFileCommand = new RelayCommand(OpenFile, () => Metadata is not null);
    }

    public MediaMetadata? Metadata
    {
        get => _metadata;
        set
        {
            if (Set(ref _metadata, value))
            {
                ClearVerificationStatus();
                OnPropertyChanged(nameof(HasMetadata));
                RefreshCommands();
            }
        }
    }

    public bool HasMetadata => Metadata is not null;

    public string HashVerificationStatusText
    {
        get => _hashVerificationStatusText;
        private set => Set(ref _hashVerificationStatusText, value);
    }

    public bool HasHashVerificationResult
    {
        get => _hasHashVerificationResult;
        private set => Set(ref _hasHashVerificationResult, value);
    }

    public bool IsHashVerifiedMatch
    {
        get => _isHashVerifiedMatch;
        private set => Set(ref _isHashVerifiedMatch, value);
    }

    public string Title => LanguageManager.Instance.Get("L.MetadataTitle");

    public RelayCommand CopyAllCommand { get; }
    public RelayCommand<string> CopyHashCommand { get; }
    public RelayCommand VerifyHashCommand { get; }
    public RelayCommand SaveTextCommand { get; }
    public AsyncRelayCommand SavePdfCommand { get; }
    public RelayCommand OpenFileCommand { get; }

    private void ClearVerificationStatus()
    {
        HasHashVerificationResult = false;
        IsHashVerifiedMatch = false;
        HashVerificationStatusText = string.Empty;
    }

    private void RefreshCommands()
    {
        CopyAllCommand.RaiseCanExecuteChanged();
        VerifyHashCommand.RaiseCanExecuteChanged();
        SaveTextCommand.RaiseCanExecuteChanged();
        SavePdfCommand.RaiseCanExecuteChanged();
        OpenFileCommand.RaiseCanExecuteChanged();
    }

    private void CopyAll()
    {
        if (Metadata is null) return;
        if (SafeClipboard.TrySetText(Metadata.ToPlainText()))
            ToastService.Instance.ShowLocalized("L.Copied", ToastKind.Success);
        else
            ShowError("Clipboard unavailable.");
    }

    private void CopyHash(string? kind)
    {
        if (Metadata is null) return;
        string text = string.Equals(kind, "md5", StringComparison.OrdinalIgnoreCase) ? Metadata.Md5 : Metadata.Sha256;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (SafeClipboard.TrySetText(text))
            ToastService.Instance.ShowLocalized("L.Copied", ToastKind.Success);
        else
            ShowError("Clipboard unavailable.");
    }

    private static string SafeFileBaseName(string rawName)
    {
        string baseName = Path.GetFileNameWithoutExtension(rawName);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "metadata";
        foreach (char c in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(c, '_');
        return baseName.Length > 80 ? baseName[..80] : baseName;
    }

    private void SaveText()
    {
        if (Metadata is null) return;
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Instance.Get("L.SaveTxt"),
            Filter = "Text (*.txt)|*.txt|All files (*.*)|*.*",
            FileName = SafeFileBaseName(Metadata.FileName) + "_metadata.txt"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, Metadata.ToPlainText(), new System.Text.UTF8Encoding(true));
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private async Task SavePdfAsync()
    {
        MediaMetadata? snapshot = Metadata;
        if (snapshot is null) return;
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Instance.Get("L.SavePdf"),
            Filter = "PDF (*.pdf)|*.pdf",
            FileName = SafeFileBaseName(snapshot.FileName) + "_metadata.pdf"
        };
        if (dialog.ShowDialog() != true) return;
        string targetPath = dialog.FileName;
        try
        {
            await Task.Run(() => MetadataPdfExporter.Export(snapshot, targetPath)).ConfigureAwait(true);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, targetPath);
        }
        catch (Exception ex)
        {
            AppLog.Error("Metadata PDF export failed", ex);
            ShowError(ex.Message);
        }
    }

    private void OpenFile()
    {
        if (Metadata is null || string.IsNullOrWhiteSpace(Metadata.FilePath)) return;
        AppPaths.OpenInExplorer(Metadata.FilePath);
    }

    private void VerifyHash()
    {
        if (Metadata is null) return;
        if (!Metadata.HashesReady)
        {
            ToastService.Instance.Show(LanguageManager.Pick("해시 계산이 진행 중입니다. 완료 후 다시 시도하세요.", "Hashes are still being calculated. Try again when done."), ToastKind.Info);
            return;
        }
        var actual = new FileHashes(Metadata.Md5, Metadata.Sha256, Metadata.FileSize);

        string? autoSidecar = FileHashService.FindSidecarForMedia(Metadata.FilePath);
        string? input = PromptExpectedHashOrSidecar(autoSidecar);
        if (string.IsNullOrWhiteSpace(input)) return;

        HashVerificationResult res = FileHashService.VerifyAgainstExpected(actual, input);
        IsHashVerifiedMatch = res.IsMatch;
        HasHashVerificationResult = true;
        HashVerificationStatusText = res.IsMatch
            ? LanguageManager.Pick($"✓ 검증 일치: {res.Summary} ({res.SourceDescription})", $"✓ Match: {res.Summary} ({res.SourceDescription})")
            : LanguageManager.Pick($"✕ 검증 불일치: {res.Summary} ({res.SourceDescription})", $"✕ Mismatch: {res.Summary} ({res.SourceDescription})");

        ToastService.Instance.Show(
            HashVerificationStatusText,
            res.IsMatch ? ToastKind.Success : ToastKind.Warning);
    }

    private static string? PromptExpectedHashOrSidecar(string? initialPathOrHex)
    {
        var inputBox = new TextBox
        {
            Text = initialPathOrHex ?? string.Empty,
            Margin = new Thickness(0, 8, 0, 10),
            Padding = new Thickness(6, 5, 6, 5),
            FontFamily = new System.Windows.Media.FontFamily("Consolas")
        };

        var browseBtn = new Button { Content = LanguageManager.Pick("확인서 파일 선택...", "Choose file…"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        var okBtn = new Button { Content = LanguageManager.Pick("검증 실행", "Verify"), IsDefault = true, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = LanguageManager.Pick("취소", "Cancel"), IsCancel = true, Padding = new Thickness(10, 4, 10, 4) };

        var dialog = new Window
        {
            Title = LanguageManager.Pick("무결성 해시 대조 검증 (SHA-256 / MD5)", "Verify integrity hash (SHA-256 / MD5)"),
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        if (Application.Current is { } app)
        {
            if (app.TryFindResource("PoliceBackgroundBrush") is System.Windows.Media.Brush bg) dialog.Background = bg;
            if (app.TryFindResource("PoliceTextBrush") is System.Windows.Media.Brush fg) dialog.Foreground = fg;
            if (app.TryFindResource("PoliceFontFamily") is System.Windows.Media.FontFamily ff) dialog.FontFamily = ff;
            if (app.TryFindResource("PoliceSurfaceBrush") is System.Windows.Media.Brush sbg) inputBox.Background = sbg;
            if (app.TryFindResource("PoliceTextBrush") is System.Windows.Media.Brush sfg) inputBox.Foreground = sfg;
            if (app.TryFindResource("PoliceSecondaryButtonStyle") is Style s1) browseBtn.Style = s1;
            if (app.TryFindResource("PoliceAccentButtonStyle") is Style s2) okBtn.Style = s2;
            if (app.TryFindResource("PoliceToolButtonStyle") is Style s3) cancelBtn.Style = s3;
        }
        dialog.Loaded += (_, _) => ThemeService.ApplyWindowChrome(dialog);

        browseBtn.Click += (_, _) =>
        {
            var ofd = new OpenFileDialog
            {
                Title = LanguageManager.Pick("무결성 확인서 또는 해시 파일 선택", "Choose an integrity record or hash file"),
                Filter = LanguageManager.Pick("무결성/해시 파일 (*.txt;*.sha256;*.md5)|*.txt;*.sha256;*.md5|모든 파일 (*.*)|*.*", "Integrity/hash files (*.txt;*.sha256;*.md5)|*.txt;*.sha256;*.md5|All files (*.*)|*.*"),
                CheckFileExists = true
            };
            if (ofd.ShowDialog(dialog) == true)
                inputBox.Text = ofd.FileName;
        };
        okBtn.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };

        var btnBar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btnBar.Children.Add(browseBtn);
        btnBar.Children.Add(okBtn);
        btnBar.Children.Add(cancelBtn);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(initialPathOrHex)
                ? LanguageManager.Pick("예상 SHA-256(64자리) 또는 MD5(32자리)를 붙여넣거나 무결성 확인서(.txt/.sha256) 파일을 선택하세요.", "Paste the expected SHA-256 (64 characters) or MD5 (32 characters), or choose an integrity record (.txt/.sha256).")
                : LanguageManager.Pick("동일 폴더에서 무결성 확인서가 자동 감지되었습니다. 그대로 검증하거나 다른 해시값/파일을 입력하세요.", "An integrity record was found in the same folder. Verify with it, or enter another hash or file."),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(inputBox);
        root.Children.Add(btnBar);
        dialog.Content = root;

        return WindowHelper.ShowDialogSafe(dialog) == true ? inputBox.Text : null;
    }

    private static void ShowError(string message)
    {
        ToastService.Instance.Show(LanguageManager.Instance.Format("L.Failed", message), ToastKind.Error);
    }
}
