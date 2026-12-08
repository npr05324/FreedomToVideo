using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Navigation;
using FreedomToVideo.Services;

namespace FreedomToVideo.Views;

public sealed class OpenSourceComponent
{
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string License { get; init; } = string.Empty;
    public string Purpose { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
}

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        DataContext = this;
        EmailLink.Content = AppPaths.AuthorEmail;

        VersionText.Text = $"v{AppPaths.Version}  (Assembly {typeof(AboutWindow).Assembly.GetName().Version})";
        ArchitectureText.Text = $"{AppPaths.ProcessArchitecture}  ·  Process: {(Environment.Is64BitProcess ? "x64" : "x86")}";
        OsText.Text = $"{AppPaths.OsDescription}  ·  Runtime {RuntimeInformation.FrameworkDescription}";
        VersionBadge.Text = $"v{AppPaths.Version} · {(Environment.Is64BitProcess ? "x64" : "x86")}";

        Components = new List<OpenSourceComponent>
        {
            new() { Name = "FFmpeg (GPL full shared)", Version = "n9.0 x64 / n6.0 x86", License = "GPL-3.0-or-later", Purpose = "정밀 디코딩·리먹싱·NAL 카빙", Url = "https://ffmpeg.org" },
            new() { Name = "FlyleafLib", Version = "3.11.13", License = "LGPL-3.0-or-later", Purpose = "Engine A 정밀 프레임 엔진", Url = "https://github.com/SuRGeoNix/Flyleaf" },
            new() { Name = "Flyleaf.FFmpeg.ABI", Version = "9.0.0", License = "MIT", Purpose = "FFmpeg P/Invoke 바인딩", Url = "https://github.com/SuRGeoNix/Flyleaf.FFmpeg.ABI" },
            new() { Name = "LibVLCSharp", Version = "3.10.2", License = "LGPL-2.1-or-later", Purpose = "Engine B .NET VLC 바인딩", Url = "https://code.videolan.org/videolan/LibVLCSharp" },
            new() { Name = "LibVLCSharp.WPF", Version = "3.10.2", License = "LGPL-2.1-or-later", Purpose = "WPF 통합 지원", Url = "https://code.videolan.org/videolan/LibVLCSharp" },
            new() { Name = "LibVLC (VideoLAN)", Version = "3.0.24", License = "LGPL-2.1+ (일부 GPL)", Purpose = "만능 호환/복구 엔진 코어", Url = "https://www.videolan.org/vlc/" },
            new() { Name = "MediaInfo.Wrapper.Core", Version = "26.10.0", License = "BSD-2-Clause", Purpose = "미디어 메타데이터 분석", Url = "https://github.com/yartat/MP-MediaInfo" },
            new() { Name = "MediaInfoLib", Version = "26.10", License = "BSD-2-Clause", Purpose = "네이티브 MediaInfo", Url = "https://github.com/MediaArea/MediaInfoLib" },
            new() { Name = "MaterialDesignThemes", Version = "5.4.0", License = "MIT", Purpose = "Material Design UI", Url = "https://github.com/MaterialDesignInXAML/MaterialDesignInXamlToolkit" },
            new() { Name = "MaterialDesignColors", Version = "5.4.0", License = "MIT", Purpose = "Material 색상 팔레트", Url = "https://github.com/MaterialDesignInXAML/MaterialDesignInXamlToolkit" },
            new() { Name = "OpenSSL (libcrypto-4)", Version = "4.0.3", License = "Apache-2.0", Purpose = "MediaInfo 네이티브 암호 라이브러리", Url = "https://www.openssl.org" },
            new() { Name = "Brotli", Version = "1.1.0", License = "MIT", Purpose = "OpenSSL 압축 종속 라이브러리", Url = "https://github.com/google/brotli" },
            new() { Name = "Vortice.Windows", Version = "3.8.3", License = "MIT", Purpose = "Direct3D11/DirectComposition interop", Url = "https://github.com/amerkoleci/Vortice.Windows" },
            new() { Name = "SharpGen.Runtime", Version = "2.4.2-beta", License = "MIT", Purpose = "C++/COM 상호 운용 런타임", Url = "https://github.com/SharpGenTools/SharpGenTools" },
            new() { Name = "Microsoft.Xaml.Behaviors.Wpf", Version = "1.1.142", License = "MIT", Purpose = "WPF XAML 동작 유틸리티", Url = "https://github.com/microsoft/XamlBehaviorsWpf" },
            new() { Name = "PDFsharp", Version = "6.2.4", License = "MIT", Purpose = "메타데이터/참고자료/SBOM PDF 생성", Url = "https://github.com/empira/PDFsharp" },
            new() { Name = ".NET 10 Desktop Runtime", Version = "10.0.13", License = "MIT", Purpose = "Self-contained 오프라인 실행 런타임", Url = "https://dotnet.microsoft.com" },
            new() { Name = "ONNX Runtime DirectML", Version = "1.20.1", License = "MIT", Purpose = "오프라인 GPU/NPU/CPU AI 추론 엔진 (Windows System32 DirectML OS 내장 사용)", Url = "https://onnxruntime.ai" },
            new() { Name = "open-image-models (YOLOv9t-LP)", Version = "0.6.0", License = "MIT", Purpose = "경량 차량/이륜차 번호판 객체 감지 모델", Url = "https://github.com/ankandrew/open-image-models" },
            new() { Name = "Real-ESRGAN Compact (x4v3)", Version = "x4v3", License = "BSD-3-Clause", Purpose = "번호판 AI 초해상도 화질 보정", Url = "https://github.com/xinntao/Real-ESRGAN" },
            new() { Name = "PaddleOCR (korean_PP-OCRv5_mobile_rec)", Version = "PP-OCRv5", License = "Apache-2.0", Purpose = "오프라인 한국어 번호판 문자 인식(OCR)", Url = "https://github.com/PaddlePaddle/PaddleOCR" },
            new() { Name = "YOLOX-Nano (Megvii)", Version = "0.1.1rc0", License = "Apache-2.0", Purpose = "오프라인 보행자·차량 도로 객체 감지", Url = "https://github.com/Megvii-BaseDetection/YOLOX" },
            new() { Name = "YuNet (OpenCV Zoo)", Version = "2023mar", License = "MIT", Purpose = "초경량 오프라인 얼굴 탐지 (개인정보 비식별용)", Url = "https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet" },
            new() { Name = "Pretendard GOV", Version = "1.3.9", License = "SIL Open Font License 1.1", Purpose = "KRDS 공식 서체 (단독 OFL-1.1 적용)", Url = "https://github.com/orioncactus/pretendard" },
            new() { Name = "Microsoft VC++ Redistributable", Version = "14.44", License = "MS VC++ Redistributable (Aggregate)", Purpose = "설치 시 별도 실행되는 네이티브 C/C++ 런타임", Url = "https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist" }
        };
        ComponentsList.ItemsSource = Components;
        References = AcademicReferences.All;
        ReferencesList.ItemsSource = References;
        SelectAiComboBySettings();
        AiHardwareText.Text = "하드웨어(NPU/GPU) 검색 중...";
        AiActiveProviderText.Text = $"활성 상태: {AI.AiAcceleratorService.Instance.ActiveSummary}";

        Loaded += async (_, _) =>
        {
            Services.ThemeService.ApplyWindowChrome(this);
            LoadLicenseText();
            await RefreshAiHardwareUiAsync().ConfigureAwait(true);
        };
    }

    private void SelectAiComboBySettings()
    {
        string targetTag = App.Settings.Current.AiAccelerationMode.ToString();
        foreach (object item in AiAccelCombo.Items)
        {
            if (item is System.Windows.Controls.ComboBoxItem cbi &&
                string.Equals(cbi.Tag as string, targetTag, StringComparison.Ordinal))
            {
                AiAccelCombo.SelectedItem = cbi;
                break;
            }
        }
    }

    private async Task RefreshAiHardwareUiAsync()
    {
        try
        {
            AI.HardwareProbeSnapshot snap = await Task.Run(() => AI.AiAcceleratorService.Instance.GetHardwareSnapshot()).ConfigureAwait(true);
            AiHardwareText.Text = snap.DeviceSummaryText;
            AiActiveProviderText.Text = $"활성 상태: {AI.AiAcceleratorService.Instance.ActiveSummary}";
        }
        catch (Exception ex)
        {
            AiHardwareText.Text = $"하드웨어 확인 실패 ({ex.Message})";
        }
    }

    private void AiAccelCombo_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (AiAccelCombo.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<AI.AiAccelerationMode>(tag, out AI.AiAccelerationMode mode))
        {
            App.Settings.Current.AiAccelerationMode = mode;
            App.Settings.SaveDeferred();
            AI.AiAcceleratorService.Instance.Mode = mode;
            AI.AiAcceleratorService.Instance.ResetRuntimeFailureFlag();
            AI.LicensePlateDetectorService.Instance.ResetSession();
            AI.RoadObjectDetectorService.Instance.ResetSession();
            AI.FaceDetectorService.Instance.ResetSession();
            AI.PlateEnhancementService.Instance.ResetSession();
            AI.KoreanPlateOcrService.Instance.ResetSession();
            AiActiveProviderText.Text = $"활성 상태: {AI.AiAcceleratorService.Instance.ActiveSummary} (다음 AI 실행부터 적용)";
            ToastService.Instance.Show($"AI 가속 모드를 [{mode}]로 변경했습니다.", ToastKind.Info);
        }
    }

    public List<OpenSourceComponent> Components { get; }
    public IReadOnlyList<AcademicReference> References { get; }

    private void LoadLicenseText()
    {
        try
        {
            if (File.Exists(AppPaths.LicenseFile))
                LicenseTextBox.Text = File.ReadAllText(AppPaths.LicenseFile);
            else
                LicenseTextBox.Text = "GPL-3.0 license text was not found at:\n" + AppPaths.LicenseFile;
        }
        catch (Exception ex)
        {
            LicenseTextBox.Text = ex.Message;
        }
    }

    private void EmailLink_Click(object sender, RoutedEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            CopyEmail_Click(sender, e);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo($"mailto:{AppPaths.AuthorEmail}") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("mailto failed: " + ex.Message);
            CopyEmail_Click(sender, e);
        }
    }

    private void CopyEmail_Click(object sender, RoutedEventArgs e)
    {
        if (SafeClipboard.TrySetText(AppPaths.AuthorEmail))
            ToastService.Instance.ShowLocalized("L.EmailCopied", ToastKind.Success);
        else
            ToastService.Instance.ShowLocalized("L.ClipboardBusy", ToastKind.Warning);
    }

    private void DependencyLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (e.Uri is not { IsAbsoluteUri: true } || e.Uri.Scheme != Uri.UriSchemeHttps) return;

        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("Dependency link failed to open: " + ex.Message);
            ToastService.Instance.ShowLocalized("L.DependencyLinkOpenFailed", ToastKind.Warning);
        }
    }

    private void ViewThirdPartyNotices_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string notices = Path.Combine(AppContext.BaseDirectory, "licenses", "THIRD-PARTY-NOTICES.md");
            if (File.Exists(notices))
                Process.Start(new ProcessStartInfo(notices) { UseShellExecute = true });
            else
                ToastService.Instance.Show(LanguageManager.Instance.Get("L.FileNotFound"), ToastKind.Warning);
        }
        catch (Exception ex)
        {
            ToastService.Instance.Show(ex.Message, ToastKind.Error);
        }
    }

    private void ViewLicense_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(AppPaths.LicenseFile))
                Process.Start(new ProcessStartInfo(AppPaths.LicenseFile) { UseShellExecute = true });
            else
                ToastService.Instance.Show(LanguageManager.Instance.Get("L.FileNotFound"), ToastKind.Warning);
        }
        catch (Exception ex)
        {
            ToastService.Instance.Show(ex.Message, ToastKind.Error);
        }
    }

    private void CopySelectedCitation_Click(object sender, RoutedEventArgs e)
    {
        if (ReferencesList.SelectedItem is not AcademicReference item)
        {
            ToastService.Instance.ShowLocalized("L.SelectCitationPrompt", ToastKind.Info);
            return;
        }
        string text = $"[{item.FeatureName}] {item.Citation}";
        if (SafeClipboard.TrySetText(text))
            ToastService.Instance.ShowLocalized("L.CitationCopied", ToastKind.Success);
        else
            ToastService.Instance.ShowLocalized("L.ClipboardBusy", ToastKind.Warning);
    }

    private void CopyAllCitations_Click(object sender, RoutedEventArgs e)
    {
        if (SafeClipboard.TrySetText(AcademicReferences.FormatAllCitations()))
            ToastService.Instance.ShowLocalized("L.AllCitationsCopied", ToastKind.Success);
        else
            ToastService.Instance.ShowLocalized("L.ClipboardBusy", ToastKind.Warning);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppPaths.OpenInExplorer(AppPaths.LogDirectory);
        }
        catch (Exception ex)
        {
            AppLog.Warn("OpenLogs_Click failed: " + ex.Message);
        }
    }
}
