using FreedomToVideo.Models;
using FreedomToVideo.Services;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Exports an informal reference summary PDF combining video hashes, bookmarks,
/// forensic assistive analysis summaries, and academic citations.
/// Explicitly states on every page that it is a reference document, NOT an official/expert certificate.
/// </summary>
public static class ForensicReferencePdfExporter
{
    private const string FooterNotice =
        "※ 본 자료는 공문서·공식 감정서가 아닌 영상 검토용 참고자료입니다. 최종 판단은 반드시 원본 영상을 확인하십시오.";

    public static string Export(ForensicReferenceReportRequest request, string outputPath)
    {
        MetadataPdfExporter.EnsureFont();

        using var document = new PdfDocument();
        document.Info.Title = "영상에 자유를 - 영상 분석 참고자료";
        document.Info.Author = AppPaths.AuthorName;
        document.Info.Subject = request.FileName;
        document.Info.Creator = "Freedom to Video v" + AppPaths.Version;

        double margin = 40;
        int pageNum = 0;
        PdfPage? page = null;
        XGraphics? gfx = null;
        double y = 0;

        var titleFont = new XFont("Malgun Gothic", 18, XFontStyleEx.Bold);
        var subFont = new XFont("Malgun Gothic", 9);
        var sectionFont = new XFont("Malgun Gothic", 11, XFontStyleEx.Bold);
        var labelFont = new XFont("Malgun Gothic", 8.5, XFontStyleEx.Bold);
        var bodyFont = new XFont("Malgun Gothic", 8.5);
        var smallFont = new XFont("Malgun Gothic", 7.5);

        void NewPage(bool firstPage)
        {
            gfx?.Dispose();
            page = document.AddPage();
            page.Size = PageSize.A4;
            pageNum++;
            gfx = XGraphics.FromPdfPage(page);

            if (firstPage)
            {
                DateTimeOffset utcNow = DateTimeOffset.UtcNow;
                DateTimeOffset kstNow = utcNow.ToOffset(TimeSpan.FromHours(9));
                string arch = Environment.Is64BitProcess ? "x64" : "x86";
                gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x00, 0x36, 0x75)), 0, 0, page.Width.Point, 118);
                gfx.DrawString("영상 검토용 참고자료 (Reference Material)", titleFont,
                    XBrushes.White, new XRect(margin, 14, page.Width.Point - margin * 2, 26), XStringFormats.TopLeft);
                gfx.DrawString($"영상에 자유를 (Freedom to Video v{AppPaths.Version} {arch}) · 비공식 분석 요약 · 공문서/감정서 아님",
                    new XFont("Malgun Gothic", 9, XFontStyleEx.Bold),
                    new XSolidBrush(XColor.FromArgb(0xFF, 0xD1, 0x3A)),
                    new XRect(margin, 42, page.Width.Point - margin * 2, 16), XStringFormats.TopLeft);
                gfx.DrawString($"대상 파일: {request.FileName}   |   KST: {kstNow:yyyy-MM-dd HH:mm:ss} (+09:00) · UTC: {utcNow:yyyy-MM-dd HH:mm:ss}Z",
                    subFont, XBrushes.White,
                    new XRect(margin, 62, page.Width.Point - margin * 2, 16), XStringFormats.TopLeft);
                string metaLine = (!string.IsNullOrWhiteSpace(request.CaseNumber) || !string.IsNullOrWhiteSpace(request.ReviewerName))
                    ? $"사건/관리번호: {(string.IsNullOrWhiteSpace(request.CaseNumber) ? "-" : request.CaseNumber)}   |   검토자: {(string.IsNullOrWhiteSpace(request.ReviewerName) ? "-" : request.ReviewerName)}   |   열람 대상 파일은 본 프로그램에서 읽기 전용으로만 열람되었으며 수정되지 않았습니다."
                    : "열람 대상 파일은 본 프로그램에서 읽기 전용으로만 열람되었으며 수정되지 않았습니다.";
                gfx.DrawString(metaLine,
                    smallFont, XBrushes.White,
                    new XRect(margin, 82, page.Width.Point - margin * 2, 28), XStringFormats.TopLeft);
                y = 130;
            }
            else
            {
                y = 42;
            }

            // Fixed footer disclaimer on every page
            double footerY = page.Height.Point - 28;
            gfx.DrawLine(new XPen(XColor.FromArgb(0xCC, 0xCC, 0xCC), 0.6), margin, footerY - 4, page.Width.Point - margin, footerY - 4);
            gfx.DrawString(FooterNotice, smallFont, new XSolidBrush(XColor.FromArgb(0x99, 0x22, 0x22)),
                new XRect(margin, footerY, page.Width.Point - margin * 2 - 40, 14), XStringFormats.TopLeft);
            gfx.DrawString($"p.{pageNum}", smallFont, XBrushes.Gray,
                new XRect(page.Width.Point - margin - 38, footerY, 38, 14), XStringFormats.TopRight);
        }

        void EnsureRoom(double needed)
        {
            if (page is null || y + needed > page.Height.Point - 46)
                NewPage(page is null);
        }

        void Section(string heading)
        {
            EnsureRoom(32);
            gfx!.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x25, 0x6E, 0xF4)), margin, y, page!.Width.Point - margin * 2, 1.5);
            y += 5;
            gfx.DrawString(heading, sectionFont, new XSolidBrush(XColor.FromArgb(0x00, 0x36, 0x75)),
                new XRect(margin, y, page.Width.Point - margin * 2, 16), XStringFormats.TopLeft);
            y += 20;
        }

        void WriteWrapped(string label, string text)
        {
            double maxW = page!.Width.Point - margin * 2 - (string.IsNullOrEmpty(label) ? 0 : 122);
            List<string> lines = WrapLines(gfx!, text, bodyFont, maxW);
            foreach (int i in Enumerable.Range(0, Math.Max(1, lines.Count)))
            {
                EnsureRoom(15);
                if (i == 0 && !string.IsNullOrEmpty(label))
                {
                    gfx!.DrawString(label, labelFont, new XSolidBrush(XColor.FromArgb(0x44, 0x4C, 0x56)),
                        new XRect(margin, y, 118, 14), XStringFormats.TopLeft);
                }
                string line = i < lines.Count ? lines[i] : string.Empty;
                double xStart = string.IsNullOrEmpty(label) ? margin : margin + 122;
                gfx!.DrawString(line, bodyFont, XBrushes.Black,
                    new XRect(xStart, y, page!.Width.Point - margin - xStart, 14), XStringFormats.TopLeft);
                y += 14;
            }
            y += 2;
        }

        try
        {
            NewPage(firstPage: true);

            // Mandatory non-official notice box (wrapped cleanly inside box bounds)
            List<string> noticeLines = WrapLines(gfx!, AcademicReferences.DisclaimerText, smallFont, page!.Width.Point - margin * 2 - 16);
            double boxH = 12 + noticeLines.Count * 11;
            gfx!.DrawRectangle(
                new XPen(XColor.FromArgb(0xE0, 0x90, 0x20), 0.8),
                new XSolidBrush(XColor.FromArgb(0xFF, 0xF4, 0xE5)),
                margin, y, page.Width.Point - margin * 2, boxH);
            double ny = y + 6;
            foreach (string nl in noticeLines)
            {
                gfx!.DrawString(nl, smallFont, new XSolidBrush(XColor.FromArgb(0x66, 0x3C, 0x00)),
                    new XRect(margin + 8, ny, page.Width.Point - margin * 2 - 16, 12), XStringFormats.TopLeft);
                ny += 11;
            }
            y += boxH + 10;

            if (request.IncludeMetadata)
            {
                Section("1. 대상 영상 기본 정보 및 무결성 해시 (참고)");
                WriteWrapped("파일 경로", request.FilePath);
                if (request.Metadata is { } md)
                {
                    WriteWrapped("파일 크기 / 시간", $"{md.FileSizeText} ({md.FileSize:N0} bytes) · {md.DurationText}");
                    WriteWrapped("파일 MAC 시각", $"생성 {md.Created:yyyy-MM-dd HH:mm:ss} (UTC {md.CreatedUtc:yyyy-MM-dd HH:mm:ss}Z) · 수정 {md.Modified:yyyy-MM-dd HH:mm:ss} (UTC {md.ModifiedUtc:yyyy-MM-dd HH:mm:ss}Z)");
                    if (!string.IsNullOrWhiteSpace(md.ContainerCreationTime))
                        WriteWrapped("컨테이너 생성시각", md.ContainerCreationTime);
                    if (request.FileStartKst is DateTime kstBase)
                        WriteWrapped("보정 기준시각(KST)", $"파일 시작 00:00:00 = {kstBase:yyyy-MM-dd HH:mm:ss.fff} (+09:00)");
                    WriteWrapped("SHA-256", string.IsNullOrWhiteSpace(md.Sha256) ? "미계산" : md.Sha256);
                    WriteWrapped("MD5", string.IsNullOrWhiteSpace(md.Md5) ? "미계산" : md.Md5);
                    if (md.VideoStreams.Count > 0)
                    {
                        var v = md.VideoStreams[0];
                        WriteWrapped("비디오 스트림", $"{v.Codec} · {v.ResolutionText} · {v.FpsText} ({v.FpsModeText})");
                    }
                }
            }

            if (request.IncludeBookmarks && request.Bookmarks.Count > 0)
            {
                Section($"2. 검토 북마크 시점 ({request.Bookmarks.Count}건)");
                const int maxBookmarks = 40;
                foreach (TimelineBookmark bm in request.Bookmarks.Take(maxBookmarks))
                {
                    string timeLabel = request.FileStartKst is DateTime kstBase
                        ? $"{bm.TimeText} ({kstBase.AddMilliseconds(Math.Max(0, bm.PositionMs)):HH:mm:ss.fff} KST)"
                        : bm.TimeText;
                    WriteWrapped(timeLabel, string.IsNullOrWhiteSpace(bm.Note) ? "(메모 없음)" : bm.Note);
                }
                if (request.Bookmarks.Count > maxBookmarks)
                    WriteWrapped("생략 안내", $"... 외 {request.Bookmarks.Count - maxBookmarks}건 생략 (전체 {request.Bookmarks.Count}건)");
            }

            ForensicSessionBundle s = request.Session;
            if (request.IncludeViolationSummary &&
                (s.LampAnalysis is not null || s.LineCrossing is not null || s.TrafficLightSync is not null ||
                 s.CrosswalkPedestrian is not null || s.FullStopCheck is not null || s.CargoDrop is not null ||
                 s.OpenDoorDeparture is not null || s.WeavingBehavior is not null || !string.IsNullOrWhiteSpace(s.PlateSummary)))
            {
                Section("3. 구간 위반·12대 중과실 보조 및 번호판 참고 요약");
                if (!string.IsNullOrWhiteSpace(s.PlateSummary))
                    WriteWrapped("번호판 참고", s.PlateSummary);
                if (s.LampAnalysis is not null)
                    WriteWrapped("깜빡이/제동등", s.LampAnalysis.Summary);
                if (s.LineCrossing is not null)
                    WriteWrapped("기준선 침범", s.LineCrossing.Summary);
                if (s.TrafficLightSync is not null)
                    WriteWrapped("신호등 동기", s.TrafficLightSync.Summary);
                if (s.CrosswalkPedestrian is not null)
                    WriteWrapped("횡단보도 보행자", s.CrosswalkPedestrian.Summary);
                if (s.FullStopCheck is not null)
                    WriteWrapped("일시정지 여부", s.FullStopCheck.Summary);
                if (s.OpenDoorDeparture is not null)
                    WriteWrapped("개문발차 참고", s.OpenDoorDeparture.Summary);
                if (s.CargoDrop is not null)
                    WriteWrapped("화물 낙하 참고", s.CargoDrop.Summary);
                if (s.WeavingBehavior is not null)
                    WriteWrapped("사행 주행 참고", s.WeavingBehavior.Summary);
            }

            if (request.IncludeSpeedMeasurement && s.SpeedMeasurement is { } spd)
            {
                Section("4. 호모그래피 원근 속도·거리 계측 (참고)");
                WriteWrapped("종합 추정", spd.Summary);
                bool isVfr = request.Metadata?.VideoStreams.FirstOrDefault()?.IsVariableFrameRate == true;
                WriteWrapped("캘리브레이션 전제", $"점 지정 픽셀 오차 ±2.0 px 가정 · 평면 호모그래피 기반 · {(isVfr ? "VFR(가변 프레임) 시간축 변동 주의" : "표준 타임스탬프 기반")}");
                foreach (SpeedSegmentResult seg in spd.Segments.Take(10))
                {
                    WriteWrapped($"{seg.StartSec:0.00}~{seg.EndSec:0.00}s",
                        $"이동 {seg.DistanceMeters:0.00} m · 속도 {seg.SpeedKmh:0.0} km/h (±{seg.UncertaintyKmh:0.0} km/h)");
                }
                if (spd.Segments.Count > 10)
                    WriteWrapped("생략 안내", $"... 외 {spd.Segments.Count - 10}건 생략 (전체 {spd.Segments.Count}건)");
            }

            if (request.IncludeAudioSummary && s.AudioAnalysis is { } aud)
            {
                Section("5. 음향 충격·경적·스키드 대역 참고");
                WriteWrapped("요약", aud.Summary);
                foreach (AudioPeakEvent pk in aud.Peaks.Take(12))
                    WriteWrapped($"{pk.TimestampSec:0.00}초", $"{pk.Kind} — {pk.Detail}");
                if (aud.Peaks.Count > 12)
                    WriteWrapped("생략 안내", $"... 외 {aud.Peaks.Count - 12}건 생략 (전체 {aud.Peaks.Count}건)");
            }

            if (request.IncludeTemporalIntegrity && (s.TemporalForensics is not null || s.AiManipulation is not null))
            {
                Section("6. 영상 시간축 무결성 · AI 생성·편집 점검 (참고)");
                if (s.TemporalForensics is { } tmp)
                {
                    WriteWrapped("시간축 요약", tmp.Summary);
                    WriteWrapped("검사 범위·한계",
                        $"검사 구간 {tmp.InspectedDurationSec:0.1}초 · 패킷 {tmp.TotalVideoPackets:N0}개 · " +
                        $"상한 절단 {(tmp.IsTruncatedByLimit ? "예(일부 구간만 검사)" : "아니오")} · " +
                        $"SSIM 정밀비교 {(tmp.SsimCheckPerformed ? "수행됨" : "미수행(패킷/해시 기반)")}");
                    foreach (TemporalAnomalyFinding f in tmp.Findings.Take(12))
                        WriteWrapped($"{f.TimestampSec:0.00}초 [{f.Category}]", f.Detail);
                    if (tmp.Findings.Count > 12)
                        WriteWrapped("생략 안내", $"... 외 {tmp.Findings.Count - 12}건 생략 (전체 {tmp.Findings.Count}건)");
                }
                if (s.AiManipulation is { } ai)
                {
                    WriteWrapped("AI 편집 판별", ai.Summary);
                    WriteWrapped("분석 창 · 프레임", $"{ai.AnalyzedWindowText} ({ai.AnalyzedFrameCount} frames) · 얼굴 경계 검사 {(ai.FaceBoundaryCheckPerformed ? "수행됨" : "미수행/얼굴 미검출")}");
                    WriteWrapped("4계층 지표 점수",
                        $"스펙트럼 {ai.SpectralAnomalyScore:0.00} · 노이즈 {ai.NoiseInconsistencyScore:0.00} · " +
                        $"시간축 플리커 {ai.TemporalFlickerScore:0.00} · 얼굴 경계 {ai.FaceBoundaryMismatchScore:0.00}");
                    WriteWrapped("C2PA / 서명 상태", $"{ai.C2paSummary} (암호학적 서명 검증: {(ai.C2paSignatureVerified ? "검증됨" : "미검증 · 구조/문자열 탐지")})");
                    foreach (AiManipulationFinding f in ai.Findings.Take(10))
                    {
                        string tLabel = f.TimestampSec is double ts ? $"{ts:0.00}초 [{f.Layer}]" : $"[{f.Layer}]";
                        WriteWrapped(tLabel, $"{f.Severity} (+{f.ScoreImpact}) — {f.Detail}");
                    }
                    if (ai.Findings.Count > 10)
                        WriteWrapped("생략 안내", $"... 외 {ai.Findings.Count - 10}건 생략 (전체 {ai.Findings.Count}건)");
                    WriteWrapped("오프라인 참고", ai.OfflineLimitationNote);
                }
            }

            if (!string.IsNullOrWhiteSpace(request.OperatorNote))
            {
                Section("7. 검토자 참고 메모");
                WriteWrapped("메모", request.OperatorNote.Trim());
            }

            if (request.IncludeAcademicReferences)
            {
                IReadOnlyList<AcademicReference> refs = SelectRelevantReferences(request);
                Section($"8. 적용 영상학·포렌식 알고리즘 참고문헌 ({refs.Count}건)");
                for (int i = 0; i < refs.Count; i++)
                {
                    AcademicReference ar = refs[i];
                    WriteWrapped($"[{i + 1}] {ar.AuthorsYear}", $"[{ar.Category}] {ar.FeatureName} — {ar.Citation}");
                }
            }
        }
        finally
        {
            gfx?.Dispose();
        }

        document.Save(outputPath);
        return outputPath;
    }

    public static IReadOnlyList<AcademicReference> SelectRelevantReferences(ForensicReferenceReportRequest request)
    {
        ForensicSessionBundle s = request.Session;
        var activeCategories = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(s.PlateSummary))
        {
            activeCategories.Add("오프라인 AI 번호판");
            activeCategories.Add("물리 영상 복원");
            activeCategories.Add("모션블러 복원");
        }
        if (request.IncludeViolationSummary)
        {
            if (s.LampAnalysis is not null)
                activeCategories.Add("차량 신호 분석");
            if (s.LineCrossing is not null || s.TrafficLightSync is not null)
                activeCategories.Add("차선·침범 분석");
            if (s.CrosswalkPedestrian is not null || s.FullStopCheck is not null ||
                s.OpenDoorDeparture is not null || s.CargoDrop is not null || s.WeavingBehavior is not null)
                activeCategories.Add("12대 중과실 보조");
        }
        if (request.IncludeSpeedMeasurement && s.SpeedMeasurement is not null)
        {
            activeCategories.Add("원근 속도·거리 계측");
            activeCategories.Add("렌즈 왜곡 보정");
        }
        if (request.IncludeAudioSummary && s.AudioAnalysis is not null)
            activeCategories.Add("음향 포렌식");
        if (request.IncludeTemporalIntegrity)
        {
            if (s.TemporalForensics is not null)
                activeCategories.Add("영상 무결성 진단");
            if (s.AiManipulation is not null)
                activeCategories.Add("AI 편집·합성 판별");
        }

        if (activeCategories.Count == 0)
        {
            activeCategories.Add("영상 무결성 진단");
            activeCategories.Add("경량 AI · 개인정보 비식별");
        }

        using IDisposable korean = Services.LanguageManager.UseKorean();
        return AcademicReferences.All
            .Where(r => !string.Equals(r.Category, "UI/UX 인간공학", StringComparison.Ordinal) &&
                        activeCategories.Contains(r.Category))
            .ToList();
    }

    internal static List<string> WrapLines(XGraphics gfx, string text, XFont font, double maxWidth)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            result.Add("-");
            return result;
        }

        foreach (string paragraph in text.Replace("\r\n", "\n").Split('\n'))
        {
            var current = new System.Text.StringBuilder();
            foreach (char ch in paragraph)
            {
                current.Append(ch);
                if (gfx.MeasureString(current.ToString(), font).Width > maxWidth && current.Length > 1)
                {
                    current.Length--;
                    result.Add(current.ToString().TrimEnd());
                    current.Clear();
                    current.Append(ch);
                }
            }
            if (current.Length > 0) result.Add(current.ToString());
        }
        return result;
    }
}
