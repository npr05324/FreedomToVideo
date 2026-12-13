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

        var assemblyVersion = typeof(AboutWindow).Assembly.GetName().Version;
        string process = Environment.Is64BitProcess ? "x64" : "x86";
        VersionText.Text = LanguageManager.Pick($"v{AppPaths.Version} (빌드 {assemblyVersion})", $"v{AppPaths.Version} (assembly {assemblyVersion})");
        ArchitectureText.Text = LanguageManager.Pick($"{AppPaths.ProcessArchitecture} · 앱 실행 환경 {process}", $"{AppPaths.ProcessArchitecture} · App process {process}");
        OsText.Text = LanguageManager.Pick($"{AppPaths.OsDescription} · 실행 환경 {RuntimeInformation.FrameworkDescription}",
            $"{AppPaths.OsDescription} · {RuntimeInformation.FrameworkDescription} runtime");
        VersionBadge.Text = $"v{AppPaths.Version} · {(Environment.Is64BitProcess ? "x64" : "x86")}";

        Components = new List<OpenSourceComponent>
        {
            new() { Name = "FFmpeg (GPL full shared)", Version = "n9.0.2 (x64)", License = "GPL-3.0-or-later", Purpose = LanguageManager.Pick("정밀 디코딩·리먹싱·NAL 카빙", "Decoding, remuxing, NAL carving"), Url = "https://ffmpeg.org" },
            new() { Name = "FlyleafLib", Version = "3.11.13", License = "LGPL-3.0-or-later", Purpose = LanguageManager.Pick("Engine A 정밀 프레임 엔진", "Engine A: frame-accurate player"), Url = "https://github.com/SuRGeoNix/Flyleaf" },
            new() { Name = "Flyleaf.FFmpeg.ABI", Version = "9.0.0", License = "MIT", Purpose = LanguageManager.Pick("FFmpeg P/Invoke 바인딩", "FFmpeg P/Invoke bindings"), Url = "https://github.com/SuRGeoNix/Flyleaf.FFmpeg.ABI" },
            new() { Name = "LibVLCSharp", Version = "3.10.2", License = "LGPL-2.1-or-later", Purpose = LanguageManager.Pick("Engine B .NET VLC 바인딩", "Engine B: .NET bindings for VLC"), Url = "https://code.videolan.org/videolan/LibVLCSharp" },
            new() { Name = "LibVLCSharp.WPF", Version = "3.10.2", License = "LGPL-2.1-or-later", Purpose = LanguageManager.Pick("WPF 통합 지원", "WPF integration"), Url = "https://code.videolan.org/videolan/LibVLCSharp" },
            new() { Name = "LibVLC (VideoLAN)", Version = "3.0.24", License = LanguageManager.Pick("LGPL-2.1+ (일부 GPL)", "LGPL-2.1+ (partly GPL)"), Purpose = LanguageManager.Pick("만능 호환/복구 엔진 코어", "Compatibility/recovery core"), Url = "https://www.videolan.org/vlc/" },
            new() { Name = "MediaInfo.Wrapper.Core", Version = "26.10.0", License = "BSD-2-Clause", Purpose = LanguageManager.Pick("미디어 메타데이터 분석", "Media metadata analysis"), Url = "https://github.com/yartat/MP-MediaInfo" },
            new() { Name = "MediaInfoLib", Version = "26.10", License = "BSD-2-Clause", Purpose = LanguageManager.Pick("네이티브 MediaInfo", "Native MediaInfo"), Url = "https://github.com/MediaArea/MediaInfoLib" },
            new() { Name = "MaterialDesignThemes", Version = "5.4.0", License = "MIT", Purpose = "Material Design UI", Url = "https://github.com/MaterialDesignInXAML/MaterialDesignInXamlToolkit" },
            new() { Name = "MaterialDesignColors", Version = "5.4.0", License = "MIT", Purpose = LanguageManager.Pick("Material 색상 팔레트", "Material color palette"), Url = "https://github.com/MaterialDesignInXAML/MaterialDesignInXamlToolkit" },
            new() { Name = "OpenSSL (libcrypto-4)", Version = "4.0.3", License = "Apache-2.0", Purpose = LanguageManager.Pick("MediaInfo 네이티브 암호 라이브러리", "Native crypto library for MediaInfo"), Url = "https://www.openssl.org" },
            new() { Name = "Brotli", Version = "1.1.0", License = "MIT", Purpose = LanguageManager.Pick("OpenSSL 압축 종속 라이브러리", "Compression dependency of OpenSSL"), Url = "https://github.com/google/brotli" },
            new() { Name = "Vortice.Windows", Version = "3.8.3", License = "MIT", Purpose = "Direct3D11/DirectComposition interop", Url = "https://github.com/amerkoleci/Vortice.Windows" },
            new() { Name = "SharpGen.Runtime", Version = "2.4.2-beta", License = "MIT", Purpose = LanguageManager.Pick("C++/COM 상호 운용 런타임", "C++/COM interop runtime"), Url = "https://github.com/SharpGenTools/SharpGenTools" },
            new() { Name = "Microsoft.Xaml.Behaviors.Wpf", Version = "1.1.142", License = "MIT", Purpose = LanguageManager.Pick("WPF XAML 동작 유틸리티", "WPF XAML behaviors"), Url = "https://github.com/microsoft/XamlBehaviorsWpf" },
            new() { Name = "PDFsharp", Version = "6.2.4", License = "MIT", Purpose = LanguageManager.Pick("메타데이터/참고자료/SBOM PDF 생성", "Metadata, reference and SBOM PDF output"), Url = "https://github.com/empira/PDFsharp" },
            new() { Name = ".NET 10 Desktop Runtime", Version = "10.0.13", License = "MIT", Purpose = LanguageManager.Pick("앱에 포함된 오프라인 실행 환경", "Self-contained offline runtime"), Url = "https://dotnet.microsoft.com" },
            new() { Name = "ONNX Runtime DirectML", Version = "1.20.1", License = "MIT", Purpose = LanguageManager.Pick("오프라인 GPU/NPU/CPU AI 추론 엔진 (Windows System32 DirectML OS 내장 사용)", "Offline AI inference on GPU, NPU or CPU (uses DirectML built into Windows)"), Url = "https://onnxruntime.ai" },
            new() { Name = "open-image-models (YOLOv9t-LP)", Version = "0.6.0", License = "MIT", Purpose = LanguageManager.Pick("경량 차량/이륜차 번호판 객체 감지 모델 (공개 번호판 데이터셋 가중치)", "Lightweight plate detector for cars and motorcycles (open plate dataset weights)"), Url = "https://github.com/ankandrew/open-image-models" },
            new() { Name = "Real-ESRGAN Compact (x4v3)", Version = "x4v3", License = "BSD-3-Clause", Purpose = LanguageManager.Pick("번호판 AI 초해상도 화질 보정 (DF2K/OST 배포 가중치)", "AI super-resolution for plates (DF2K/OST upstream weights)"), Url = "https://github.com/xinntao/Real-ESRGAN" },
            new() { Name = "PaddleOCR (korean_PP-OCRv5_mobile_rec)", Version = "PP-OCRv5", License = "Apache-2.0", Purpose = LanguageManager.Pick("오프라인 한국어 번호판 문자 인식(OCR, 한국어 문자 데이터셋 가중치)", "Offline Korean plate text recognition (OCR, Korean text dataset weights)"), Url = "https://github.com/PaddlePaddle/PaddleOCR" },
            new() { Name = "YOLOX-Nano (Megvii)", Version = "0.1.1rc0", License = "Apache-2.0", Purpose = LanguageManager.Pick("오프라인 보행자·차량 도로 객체 감지 (MS COCO 2017 가중치)", "Offline pedestrian and vehicle detection (MS COCO 2017 weights)"), Url = "https://github.com/Megvii-BaseDetection/YOLOX" },
            new() { Name = "YuNet (OpenCV Zoo)", Version = "2023mar", License = "MIT", Purpose = LanguageManager.Pick("초경량 오프라인 얼굴 탐지 (비식별용, WIDER FACE 가중치)", "Tiny offline face detector (for privacy masking, WIDER FACE weights)"), Url = "https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet" },
            new() { Name = LanguageManager.Pick("한국 도로 신호·객체 모델 (ftv_kr_road.onnx)", "Korean Road Signal & Object Model (ftv_kr_road.onnx)"), Version = "v3 (960)", License = "Apache-2.0 / GPL-3.0", Purpose = LanguageManager.Pick("신호등·차량·보행자·속도표지 감지 (YOLOX 기반, AI Hub 188 학습·187 검증). 본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.", "Traffic lights, vehicles, pedestrians & speed signs (YOLOX-based, AI Hub 188 train / 187 val, NIA)."), Url = "https://aihub.or.kr/aihubdata/data/view.do?dataSetSn=188" },
            new() { Name = LanguageManager.Pick("한국 도로 차선·횡단보도 모델 (ftv_kr_road_scene.onnx)", "Korean Road Lane & Crosswalk Model (ftv_kr_road_scene.onnx)"), Version = "v6 (512x288, MobileNetV3, 2-teacher distilled)", License = "GPL-3.0", Purpose = LanguageManager.Pick("차선 색상·실선/점선·정지선·횡단보도 분할 (AI Hub 196·197 학습). 본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.", "Lane color/type, stop-line & crosswalk segmentation (AI Hub 196/197, NIA)."), Url = "https://aihub.or.kr/aihubdata/data/view.do?dataSetSn=196" },
            new() { Name = LanguageManager.Pick("한국 도로 차선·횡단보도 모델 경량판 (ftv_kr_road_scene_int8.onnx)", "Korean Road Lane & Crosswalk Model, INT8 (ftv_kr_road_scene_int8.onnx)"), Version = "v6 INT8 (low-core / CPU-only PCs)", License = "GPL-3.0", Purpose = LanguageManager.Pick("차선 색상·실선/점선·정지선·횡단보도 분할 (AI Hub 196·197 학습). 본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.", "Lane color/type, stop-line & crosswalk segmentation (AI Hub 196/197, NIA)."), Url = "https://aihub.or.kr/aihubdata/data/view.do?dataSetSn=196" },
            new() { Name = LanguageManager.Pick("도로 장애물·낙하물 모델 (ftv_kr_road_debris.onnx)", "Road Debris & Obstacle Model (ftv_kr_road_debris.onnx)"), Version = "v3 (640)", License = "Apache-2.0 / GPL-3.0", Purpose = LanguageManager.Pick("도로 위 정적 장애물·낙하물 감지 (YOLOX 기반, AI Hub 178·179 학습). 본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.", "Static road debris and obstacle detection (YOLOX-based, AI Hub 178/179, NIA)."), Url = "https://aihub.or.kr/aihubdata/data/view.do?dataSetSn=178" },
            new() { Name = LanguageManager.Pick("도로 로드마크·보호구역 모델 (ftv_kr_road_landmark.onnx)", "Road Landmark & School-Zone Model (ftv_kr_road_landmark.onnx)"), Version = "v3 (640)", License = "Apache-2.0 / GPL-3.0", Purpose = LanguageManager.Pick("어린이보호구역·속도제한·진로변경제한선·유턴 노면표시 감지 (YOLOX 기반, AI Hub 654 학습). 본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.", "School-zone, speed-limit, no-lane-change & U-turn markings (YOLOX-based, AI Hub 654, NIA)."), Url = "https://aihub.or.kr/aihubdata/data/view.do?dataSetSn=654" },
            new() { Name = LanguageManager.Pick("화물 적재불량·과적 모델 (ftv_kr_cargo_hazard.onnx)", "Cargo Hazard & Overload Model (ftv_kr_cargo_hazard.onnx)"), Version = "v3 (640)", License = "Apache-2.0 / GPL-3.0", Purpose = LanguageManager.Pick("적재불량·과적 화물차 감지 (YOLOX 기반, AI Hub 530 학습). 본 모델은 한국지능정보사회진흥원의 Aihub 의 데이터셋을 학습한 결과물임을 고지합니다.", "Unsecured and overloaded truck cargo detection (YOLOX-based, AI Hub 530, NIA)."), Url = "https://aihub.or.kr/aihubdata/data/view.do?dataSetSn=530" },
            new() { Name = "Pretendard GOV", Version = "1.3.9", License = "SIL Open Font License 1.1", Purpose = LanguageManager.Pick("KRDS 공식 서체 (단독 OFL-1.1 적용)", "Official KRDS typeface (OFL-1.1 only)"), Url = "https://github.com/orioncactus/pretendard" },
            new() { Name = "Microsoft VC++ Redistributable", Version = "14.44", License = "MS VC++ Redistributable (Aggregate)", Purpose = LanguageManager.Pick("설치 시 별도 실행되는 네이티브 C/C++ 런타임", "Native C/C++ runtime installed separately"), Url = "https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist" }
        };
        ComponentsList.ItemsSource = Components;
        References = AcademicReferences.All;
        ReferencesList.ItemsSource = References;
        SelectAiComboBySettings();
        AiHardwareText.Text = LanguageManager.Pick("하드웨어(NPU/GPU) 검색 중...", "Looking for NPU/GPU hardware…");
        AiActiveProviderText.Text = LanguageManager.Pick($"활성 상태: {AI.AiAcceleratorService.Instance.ActiveSummary}", $"Active: {AI.AiAcceleratorService.Instance.ActiveSummary}");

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
            AiActiveProviderText.Text = LanguageManager.Pick($"활성 상태: {AI.AiAcceleratorService.Instance.ActiveSummary}", $"Active: {AI.AiAcceleratorService.Instance.ActiveSummary}");
        }
        catch (Exception ex)
        {
            AiHardwareText.Text = LanguageManager.Pick($"하드웨어 확인 실패 ({ex.Message})", $"Couldn't check hardware ({ex.Message})");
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
            AI.KoreanRoadDetectorService.Instance.ResetSession();
            AI.FaceDetectorService.Instance.ResetSession();
            AI.PlateEnhancementService.Instance.ResetSession();
            AI.KoreanPlateOcrService.Instance.ResetSession();
            AiActiveProviderText.Text = LanguageManager.Pick($"활성 상태: {AI.AiAcceleratorService.Instance.ActiveSummary} (다음 AI 실행부터 적용)", $"Active: {AI.AiAcceleratorService.Instance.ActiveSummary} (applies from the next AI run)");
            ToastService.Instance.Show(LanguageManager.Pick($"AI 가속 모드를 [{mode}]로 변경했습니다.", $"AI acceleration set to [{mode}]."), ToastKind.Info);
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
