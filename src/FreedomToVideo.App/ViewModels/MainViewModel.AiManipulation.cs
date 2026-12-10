using System.IO;
using System.Text;
using System.Windows;
using FreedomToVideo.Forensics;
using FreedomToVideo.Services;

namespace FreedomToVideo.ViewModels;

/// <summary>
/// Runs the offline AI generation / manipulation check right after a file is opened and,
/// when the risk is "caution" or higher, warns the user with a dialog and a banner above the video.
/// The result is a reference signal only, never a finding of forgery.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Risk score (0-100) from which the user is warned. Matches the detector's "주의" band.</summary>
    internal const int AiManipulationWarnThreshold = 42;
    private const int AiManipulationHighThreshold = 70;

    private CancellationTokenSource? _aiManipulationCts;
    private AiManipulationResult? _aiManipulationResult;
    private bool _hasAiManipulationWarning;
    private bool _isAiManipulationHigh;
    private string _aiManipulationBannerText = string.Empty;
    private RelayCommand? _showAiManipulationDetailsCommand;
    private RelayCommand? _dismissAiManipulationWarningCommand;

    /// <summary>
    /// Whether the modal warning dialog may be shown (the banner and toast are always shown).
    /// Defaults to interactive use only: automation that skips/overrides the pre-open prompt
    /// (<c>--no-analysis-prompt</c>, <c>FTV_SKIP_ANALYSIS_PROMPT=1</c> or a non-Prompt mode) never gets a blocking dialog.
    /// </summary>
    internal bool? ShowAiManipulationDialogOverride { get; set; }

    private bool ShowAiManipulationDialog =>
        ShowAiManipulationDialogOverride ?? DefaultPreOpenAnalysisMode == PreOpenAnalysisMode.Prompt;

    /// <summary>Raised on the UI thread when a check finishes (warning or not). Used by tests.</summary>
    internal event EventHandler<AiManipulationResult>? AiManipulationChecked;

    public AiManipulationResult? AiManipulationResult => _aiManipulationResult;

    public bool HasAiManipulationWarning
    {
        get => _hasAiManipulationWarning;
        private set => Set(ref _hasAiManipulationWarning, value);
    }

    public bool IsAiManipulationHigh
    {
        get => _isAiManipulationHigh;
        private set => Set(ref _isAiManipulationHigh, value);
    }

    public string AiManipulationBannerText
    {
        get => _aiManipulationBannerText;
        private set => Set(ref _aiManipulationBannerText, value);
    }

    public RelayCommand ShowAiManipulationDetailsCommand =>
        _showAiManipulationDetailsCommand ??= new RelayCommand(() => ShowAiManipulationDetails(), () => _aiManipulationResult is not null);

    public RelayCommand DismissAiManipulationWarningCommand =>
        _dismissAiManipulationWarningCommand ??= new RelayCommand(() => HasAiManipulationWarning = false);

    private async Task StartAiManipulationCheckAsync(string originalPath, string playbackPath)
    {
        CancellationTokenSource cts = ReplaceCts(ref _aiManipulationCts);
        CancellationToken ct = cts.Token;
        ResetAiManipulationWarning();

        AiManipulationResult? result = null;
        try
        {
            // The original file carries the C2PA manifest and encoder tags; fall back to the
            // (repaired/remuxed) playback copy only when the original cannot be decoded.
            try
            {
                result = await Task.Run(() => AiManipulationDetectorService.AnalyzeAsync(originalPath, null, ct), ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException &&
                                       !string.Equals(originalPath, playbackPath, StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warn("AI manipulation check on original failed, retrying playback copy: " + ex.Message);
                result = await Task.Run(() => AiManipulationDetectorService.AnalyzeAsync(playbackPath, null, ct), ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLog.Warn("AI manipulation check failed: " + ex.Message);
            return;
        }

        if (ct.IsCancellationRequested || result is null ||
            !string.Equals(_originalPath, originalPath, StringComparison.OrdinalIgnoreCase))
            return;

        _aiManipulationResult = result;
        ShowAiManipulationDetailsCommand.RaiseCanExecuteChanged();
        AppLog.Info($"AI manipulation check: risk={result.RiskScore} c2paAi={result.C2paAiDeclared} tools={result.DetectedAiTools.Count} {result.ProcessingMs:0}ms");

        if (result.RiskScore >= AiManipulationWarnThreshold)
        {
            IsAiManipulationHigh = result.RiskScore >= AiManipulationHighThreshold;
            AiManipulationBannerText = BuildAiManipulationBannerText(result);
            HasAiManipulationWarning = true;
            ToastService.Instance.Show(AiManipulationBannerText, ToastKind.Warning);
            if (ShowAiManipulationDialog)
                ShowAiManipulationDetails();
        }

        AiManipulationChecked?.Invoke(this, result);
    }

    private void ResetAiManipulationWarning()
    {
        _aiManipulationResult = null;
        HasAiManipulationWarning = false;
        IsAiManipulationHigh = false;
        AiManipulationBannerText = string.Empty;
        _showAiManipulationDetailsCommand?.RaiseCanExecuteChanged();
    }

    private void CancelAiManipulationCheck()
    {
        CancelAndDispose(ref _aiManipulationCts);
        ResetAiManipulationWarning();
    }

    private static IEnumerable<AiManipulationFinding> ScoredFindings(AiManipulationResult r) =>
        r.Findings.Where(f => f.ScoreImpact > 0).OrderByDescending(f => f.ScoreImpact);

    private static string BuildAiManipulationBannerText(AiManipulationResult r)
    {
        string tools = r.DetectedAiTools.Count > 0 ? " · " + string.Join(", ", r.DetectedAiTools.Take(3)) : string.Empty;
        string basis = string.Join(", ", ScoredFindings(r).Select(f => ShortLayerName(f.Layer)).Distinct().Take(3));
        string basisText = basis.Length > 0 ? LanguageManager.Pick($" · 근거: {basis}", $" · Basis: {basis}") : string.Empty;
        return r.RiskScore >= AiManipulationHighThreshold
            ? LanguageManager.Pick(
                $"⚠ AI 생성·조작 영상일 가능성이 높습니다 (위험도 {r.RiskScore}/100{tools}){basisText}. 최종 판단은 사용자 본인이 해야 합니다.",
                $"⚠ This video may well be AI-generated or manipulated (risk {r.RiskScore}/100{tools}){basisText}. The final judgement is yours.")
            : LanguageManager.Pick(
                $"⚠ AI 생성·조작 의심 신호가 감지되었습니다 (위험도 {r.RiskScore}/100{tools}){basisText}. 최종 판단은 사용자 본인이 해야 합니다.",
                $"⚠ Signs of AI generation or manipulation were found (risk {r.RiskScore}/100{tools}){basisText}. The final judgement is yours.");
    }

    /// <summary>Compact layer label for the one-line banner (the detector's layer names can be long).</summary>
    private static string ShortLayerName(string layer) => LayerKey(layer) switch
    {
        "c2pa" => LanguageManager.Pick("C2PA 출처 정보", "C2PA provenance"),
        "aitool" => LanguageManager.Pick("AI 도구 기록", "AI tool tag"),
        "editor" => LanguageManager.Pick("편집 도구 기록", "editor tag"),
        "spectrum" => LanguageManager.Pick("주파수 무늬", "frequency pattern"),
        "noise" => LanguageManager.Pick("잡음 불일치", "noise mismatch"),
        "shimmer" => LanguageManager.Pick("미세 떨림", "texture shimmer"),
        "face" => LanguageManager.Pick("얼굴 경계", "face edge"),
        _ => layer
    };

    private static string LayerKey(string layer)
    {
        bool Has(string ko, string en) =>
            layer.Contains(ko, StringComparison.Ordinal) || layer.Contains(en, StringComparison.OrdinalIgnoreCase);
        if (Has("C2PA", "C2PA")) return "c2pa";
        if (Has("AI 도구", "AI tool")) return "aitool";
        if (Has("편집 도구", "Editing tool")) return "editor";
        if (Has("주파수", "Frequency")) return "spectrum";
        if (Has("노이즈", "Noise")) return "noise";
        if (Has("떨림", "shimmer")) return "shimmer";
        if (Has("얼굴", "Face")) return "face";
        return string.Empty;
    }

    /// <summary>Plain-language meaning of each signal and what else can cause it, so the user can weigh it.</summary>
    private static string ExplainLayer(string layer, AiManipulationResult r) => LayerKey(layer) switch
    {
        "c2pa" when r.C2paAiDeclared => LanguageManager.Pick(
            "영상 파일 안의 출처 증명 정보(C2PA)에 'AI로 생성·합성됨' 선언이 들어 있습니다. 생성 도구가 스스로 남기는 표시라 가장 강한 근거지만, 서명은 검증하지 않았으므로 정보가 위조·복사되었을 가능성도 있습니다.",
            "The file's provenance record (C2PA) declares the content as AI-generated or composited. Generators add this themselves, so it is the strongest signal, but the signature was not verified and the record could be copied or forged."),
        "c2pa" => LanguageManager.Pick(
            "출처 증명 정보(C2PA)는 있지만 AI 생성 선언은 없습니다. 편집·내보내기 이력이 있다는 참고 정보입니다.",
            "A provenance record (C2PA) exists but does not declare AI generation. It only shows the file went through some editing or export."),
        "aitool" => LanguageManager.Pick(
            "파일 정보(제작·인코더 태그)에 AI 영상 생성·편집 프로그램 이름이 기록되어 있습니다. 해당 프로그램을 거쳤다는 뜻이지만, 태그는 다른 프로그램으로 쉽게 추가·삭제할 수 있습니다.",
            "The file's tags name an AI video generation or editing program. This suggests the file passed through it, but tags are easy to add or remove."),
        "editor" => LanguageManager.Pick(
            "일반 편집 프로그램을 거친 흔적입니다. 자르기·변환만 해도 남으므로 편집 자체가 조작을 뜻하지는 않습니다.",
            "The file went through ordinary editing software. Simple trimming or conversion also leaves this, so it does not mean manipulation by itself."),
        "spectrum" => LanguageManager.Pick(
            "AI 생성 모델이 화면을 만들거나 확대할 때 생기는 규칙적인 무늬 성분이 보입니다. 확대(업스케일)·재압축한 일반 영상에서도 나타날 수 있습니다.",
            "Regular patterns typical of AI generation or upscaling were found. Ordinary upscaled or re-compressed video can show them too."),
        "noise" => LanguageManager.Pick(
            "화면 일부의 잡음 패턴이 주변과 다릅니다. 지우기·합성 흔적일 수 있으나 하늘·벽 같은 밋밋한 면, 번짐, 렌즈 얼룩에서도 생길 수 있습니다.",
            "Part of the picture has noise unlike its surroundings. This can be erasing or compositing, but also flat areas like sky or walls, blur or lens smudges."),
        "shimmer" => LanguageManager.Pick(
            "움직임이 없는 부분의 미세한 질감이 프레임마다 흔들립니다. 생성 영상의 특징이지만 야간 잡음·강한 압축으로도 생길 수 있습니다.",
            "Fine texture in still areas changes from frame to frame. Typical of generated video, but night-time noise or heavy compression can also cause it."),
        "face" => LanguageManager.Pick(
            "얼굴 안쪽과 주변 배경의 잡음 수준이 다릅니다. 얼굴 합성(딥페이크) 흔적일 수 있으나 초점·조명·보정 필터로도 생길 수 있습니다.",
            "Noise inside a face differs from its surroundings. This can indicate a face swap (deepfake), but focus, lighting or beauty filters can also cause it."),
        _ => string.Empty
    };

    private void ShowAiManipulationDetails()
    {
        if (_aiManipulationResult is not { } r) return;
        ShowAiManipulationDialogCore(r, BuildAiManipulationDetailsText(r));
    }

    /// <summary>Dialog body: what was found, what each signal means, how the score works, and that the user decides.</summary>
    internal static string BuildAiManipulationDetailsText(AiManipulationResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.RiskScore >= AiManipulationHighThreshold
            ? LanguageManager.Pick($"AI 생성·조작 영상일 가능성이 높은 신호가 감지되었습니다 (위험도 {r.RiskScore}/100, 높음).",
                                   $"Strong signs of AI generation or manipulation were found (risk {r.RiskScore}/100, high).")
            : LanguageManager.Pick($"AI 생성·조작이 의심되는 신호가 감지되었습니다 (위험도 {r.RiskScore}/100, 주의).",
                                   $"Possible signs of AI generation or manipulation were found (risk {r.RiskScore}/100, caution)."));
        sb.AppendLine();

        sb.AppendLine(LanguageManager.Pick("■ 판정 근거 (이 영상에서 발견된 신호)", "■ Basis (signals found in this video)"));
        int n = 0;
        foreach (AiManipulationFinding f in ScoredFindings(r).Take(6))
        {
            string at = f.TimestampSec is double ts ? LanguageManager.Pick($", {ts:0.0}초 부근", $", around {ts:0.0}s") : string.Empty;
            sb.AppendLine($"{++n}. {ShortLayerName(f.Layer)} (+{f.ScoreImpact}{LanguageManager.Pick("점", " pts")}{at})");
            sb.AppendLine($"   - {LanguageManager.Pick("검출 내용", "Found")}: {f.Detail}");
            string meaning = ExplainLayer(f.Layer, r);
            if (meaning.Length > 0)
                sb.AppendLine($"   - {LanguageManager.Pick("의미", "Meaning")}: {meaning}");
        }
        if (r.DetectedAiTools.Count > 0)
            sb.AppendLine(LanguageManager.Pick($" · 기록된 AI 도구: {string.Join(", ", r.DetectedAiTools)}", $" · AI tools named: {string.Join(", ", r.DetectedAiTools)}"));
        sb.AppendLine(LanguageManager.Pick($" · 분석 범위: {r.AnalyzedWindowText}", $" · Analyzed: {r.AnalyzedWindowText}"));
        sb.AppendLine();

        sb.AppendLine(LanguageManager.Pick("■ 판정 방법", "■ How this is judged"));
        sb.AppendLine(LanguageManager.Pick(
            "파일의 출처 증명 정보(C2PA)·제작 도구 기록과 화면의 주파수·잡음·떨림·얼굴 경계 신호를 오프라인으로 검사해, 발견된 신호마다 점수를 더합니다(최대 100점). " +
            $"{AiManipulationWarnThreshold}점 이상이면 '주의', {AiManipulationHighThreshold}점 이상이면 '높음'으로 경고합니다. 영상 앞부분 일부 프레임만 표본으로 분석합니다.",
            "The file's provenance record (C2PA) and tool tags, and the picture's frequency, noise, shimmer and face-edge signals, are checked offline; each signal adds points (max 100). " +
            $"{AiManipulationWarnThreshold}+ is shown as 'caution' and {AiManipulationHighThreshold}+ as 'high'. Only a few sample frames near the start are analyzed."));
        sb.AppendLine();

        sb.AppendLine(LanguageManager.Pick("■ 최종 판단은 사용자 본인이 해야 합니다", "■ The final judgement is yours"));
        sb.AppendLine(LanguageManager.Pick(
            "이 결과는 자동 분석이 찾은 참고 신호일 뿐이며, AI 생성·조작 여부를 판정하거나 증명하지 않습니다. 위 근거마다 다른 원인이 있을 수 있고, 근거가 없더라도 조작되지 않았다는 보증이 아닙니다.\n" +
            "영상의 증거 사용 여부 등 최종 판단은 사용자 본인이 원본 파일·촬영 기기·촬영 경위를 직접 확인한 뒤 내려야 하며, 필요하면 전문 감정을 의뢰하세요. " +
            "자세한 분석은 '전문 분석 워크벤치 → 4. 무결성 점검' 탭에서 볼 수 있습니다.",
            "This is only a reference signal from automatic analysis; it neither decides nor proves AI generation or manipulation. Each signal above can have other causes, and a lack of signals is no guarantee the video is untouched.\n" +
            "You must make the final judgement, including whether to use the video as evidence, after checking the original file, recording device and circumstances yourself; request an expert examination if needed. " +
            "See 'Forensic workbench → 4. Integrity' for the detailed analysis."));
        return sb.ToString();
    }

    private static void ShowAiManipulationDialogCore(AiManipulationResult r, string body)
    {
        string title = LanguageManager.Pick("AI 생성·조작 의심 경고", "Possible AI generation or manipulation");
        MessageBoxImage icon = r.RiskScore >= AiManipulationHighThreshold ? MessageBoxImage.Error : MessageBoxImage.Warning;
        try
        {
            Window? owner = WindowHelper.ResolveValidOwner();
            if (owner is not null)
                MessageBox.Show(owner, body, title, MessageBoxButton.OK, icon);
            else
                MessageBox.Show(body, title, MessageBoxButton.OK, icon);
        }
        catch (Exception ex)
        {
            AppLog.Warn("AI manipulation dialog failed: " + ex.Message);
        }
    }
}
