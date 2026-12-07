using System.IO;
using System.Text;
using System.Windows;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;

namespace FreedomToVideo.Services;

public sealed record IntegritySourceEntry(
    string Label,
    string SourcePath,
    long OffsetMs = 0,
    FileHashes? KnownHashes = null);

public sealed record IntegritySidecarRequest
{
    public required string ExportPath { get; init; }
    public required string Method { get; init; }
    public IReadOnlyList<IntegritySourceEntry> Sources { get; init; } = Array.Empty<IntegritySourceEntry>();
    public long? StartMs { get; init; }
    public long? EndMs { get; init; }
    public DateTime? FileStartKst { get; init; }
    public IReadOnlyList<RedactionRegion> Regions { get; init; } = Array.Empty<RedactionRegion>();
    public bool StripAudio { get; init; }
    public bool MaskDirectoryPaths { get; init; }
}

/// <summary>
/// Unified integrity certificate sidecar generator ({stem}_integrity.txt, UTF-8 BOM)
/// across lossless exports, A-B clips, captures, redactions, and multi-channel exports.
/// </summary>
public static class IntegritySidecarService
{
    private static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public static string GetSidecarPath(string outputPath)
    {
        string dir = Path.GetDirectoryName(outputPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(outputPath);
        if (string.IsNullOrWhiteSpace(stem)) stem = "export";
        return Path.Combine(dir, stem + "_integrity.txt");
    }

    public static async Task<string> WriteSidecarAsync(IntegritySidecarRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.ExportPath) || !File.Exists(req.ExportPath))
            throw new FileNotFoundException("반출 파일이 존재하지 않습니다.", req.ExportPath);

        FileHashes exportHash = await FileHashService.ComputeAsync(req.ExportPath, null, ct).ConfigureAwait(false);
        var exportInfo = new FileInfo(req.ExportPath);

        DateTimeOffset utcNow = DateTimeOffset.UtcNow;
        DateTimeOffset kstNow = utcNow.ToOffset(TimeSpan.FromHours(9));
        string arch = Environment.Is64BitProcess ? "x64" : "x86";
        string version = AppPaths.Version;

        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"영상에 자유를 (Freedom to Video v{version} {arch}) - 증거 반출 무결성 확인서");
        sb.AppendLine("============================================================");
        sb.AppendLine($"생성 일시 (KST):  {kstNow:yyyy-MM-dd HH:mm:ss} (+09:00)");
        sb.AppendLine($"생성 일시 (UTC):  {utcNow:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"처리 방식:        {req.Method}");
        sb.AppendLine("참고:             본 확인서는 자체 검증 및 사건 검토 참고용입니다.");

        if (req.Sources.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(req.Sources.Count == 1 ? "[원본 파일]" : $"[원본 파일 ({req.Sources.Count}채널)]");
            foreach (IntegritySourceEntry src in req.Sources)
            {
                if (string.IsNullOrWhiteSpace(src.SourcePath)) continue;
                FileHashes? h = src.KnownHashes;
                if (h is null && File.Exists(src.SourcePath))
                    h = await FileHashService.ComputeAsync(src.SourcePath, null, ct).ConfigureAwait(false);

                string offsetText = src.OffsetMs != 0 ? $" (오프셋 {src.OffsetMs:+#;-#;0}ms)" : string.Empty;
                sb.AppendLine($"채널/항목:        {src.Label}{offsetText}");
                sb.AppendLine($"원본 경로:        {DisplayPath(src.SourcePath, req.MaskDirectoryPaths)}");
                if (h is not null)
                {
                    sb.AppendLine($"원본 크기:        {h.BytesRead:N0} bytes");
                    sb.AppendLine($"원본 MD5:         {h.Md5}");
                    sb.AppendLine($"원본 SHA-256:     {h.Sha256}");
                }
                else
                {
                    sb.AppendLine("원본 해시:        (원본 파일을 열 수 없어 미기록)");
                }
            }
        }

        if (req.StartMs is long startMs)
        {
            sb.AppendLine();
            sb.AppendLine("[추출/캡처 구간]");
            if (req.EndMs is long endMs && endMs > startMs)
            {
                sb.AppendLine($"영상 기준 구간:   {FormatMs(startMs)} ~ {FormatMs(endMs)} (길이 {FormatMs(endMs - startMs)})");
                if (req.FileStartKst is DateTime kstBase)
                {
                    DateTime realA = kstBase.AddMilliseconds(startMs);
                    DateTime realB = kstBase.AddMilliseconds(endMs);
                    sb.AppendLine($"실제 시각(KST):   {realA:yyyy-MM-dd HH:mm:ss.fff} ~ {realB:yyyy-MM-dd HH:mm:ss.fff} (+09:00)");
                }
            }
            else
            {
                sb.AppendLine($"영상 기준 시각:   {FormatMs(startMs)}");
                if (req.FileStartKst is DateTime kstBase)
                {
                    DateTime realT = kstBase.AddMilliseconds(startMs);
                    sb.AppendLine($"실제 시각(KST):   {realT:yyyy-MM-dd HH:mm:ss.fff} (+09:00)");
                }
            }
        }

        if (req.Regions.Count > 0 || req.StripAudio)
        {
            sb.AppendLine();
            sb.AppendLine("[비가역 비식별·OPSEC 처리 내역]");
            sb.AppendLine("원칙:             원본 비손상 사본 생성 후 다운샘플링+노이즈+가우시안 비가역 처리");
            if (req.StripAudio)
                sb.AppendLine("음성 처리:        오디오 스트림 완전 제거 (-an)");
            sb.AppendLine("메타데이터:       반출 MP4 컨테이너/챕터 태그 제거 (-map_metadata -1)");
            if (req.Regions.Count > 0)
            {
                sb.AppendLine($"마스킹 영역 수:   {req.Regions.Count}개 (패딩 +8%, 최소 4px 적용)");
                if (req.Regions.Any(r => r.TrackMotion))
                    sb.AppendLine("동적 추적 주의:   움직임 추적 반출은 최대 12fps / 해상도 상한 재샘플링이 적용됩니다.");
                foreach (RedactionRegion r in req.Regions)
                {
                    Int32Rect b = r.PixelBox;
                    string styleLabel = r.Style switch
                    {
                        RedactionStyle.SolidMask => "단색 가림",
                        RedactionStyle.IrreversibleMosaic or RedactionStyle.Mosaic => "비가역 모자이크",
                        _ => "비가역 블러"
                    };
                    string detectMode = r.IsAutoDetected ? "자동검출" : "수동지정";
                    string trackMode = r.TrackMotion ? "동적추적" : "고정";
                    sb.AppendLine($" - #{r.Index} [{r.Label}] ({b.X},{b.Y},{b.Width}x{b.Height}) · {styleLabel} · {detectMode} · {trackMode}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine("[반출 파일]");
        sb.AppendLine($"경로:             {DisplayPath(req.ExportPath, req.MaskDirectoryPaths)}");
        sb.AppendLine($"크기:             {exportInfo.Length:N0} bytes");
        sb.AppendLine($"반출 MD5:         {exportHash.Md5}");
        sb.AppendLine($"반출 SHA-256:     {exportHash.Sha256}");

        string certPath = GetSidecarPath(req.ExportPath);
        await File.WriteAllTextAsync(certPath, sb.ToString(), Utf8Bom, ct).ConfigureAwait(false);
        AppLog.Info("Integrity sidecar written: " + certPath);
        return certPath;
    }

    private static string DisplayPath(string path, bool maskDirectory) =>
        maskDirectory ? Path.GetFileName(path) + " (상위 경로 마스킹)" : path;

    private static string FormatMs(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds:D3}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds:D3}";
    }
}
