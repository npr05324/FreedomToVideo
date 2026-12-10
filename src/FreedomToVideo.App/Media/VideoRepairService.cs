using System.Globalization;
using System.IO;
using System.Text;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

public sealed class VideoRepairResult
{
    public bool Success { get; init; }
    public string SourcePath { get; init; } = string.Empty;
    public string RepairedPath { get; init; } = string.Empty;
    public string StageUsed { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string DetailReport { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public int VideoWidth { get; init; }
    public int VideoHeight { get; init; }
    public string SourceSha256 { get; init; } = string.Empty;
    public string RepairedSha256 { get; init; } = string.Empty;
}

/// <summary>
/// Multi-stage offline recovery pipeline for damaged, truncated, unclosed, or proprietary
/// dashcam/CCTV recordings. Never modifies the original evidence file.
/// </summary>
public sealed class VideoRepairService
{
    private readonly FfmpegRunner _runner = new();
    private readonly ProprietaryFormatProcessor _processor = new();
    private readonly NalUnitCarver _carver = new();
    private readonly FfprobeService _ffprobe = new();

    public async Task<VideoRepairResult> RepairAsync(
        string inputPath,
        IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            return new VideoRepairResult { Success = false, SourcePath = inputPath, Summary = LanguageManager.Pick("원본 파일을 찾을 수 없습니다.", "The original file can't be found.") };

        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            return new VideoRepairResult { Success = false, SourcePath = inputPath, Summary = LanguageManager.Pick("FFmpeg 실행 파일을 찾을 수 없습니다.", "FFmpeg can't be found.") };

        string workDir = Path.Combine(
            AppPaths.CacheDirectory,
            $"repair_{FileHashService.QuickFingerprint(inputPath)}_{DateTime.Now:HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(workDir);
        string outputPath = Path.Combine(workDir, Path.GetFileNameWithoutExtension(inputPath) + "_repaired.mp4");
        AppPaths.EnsureNotOverwritingSource(outputPath, inputPath);

        var attemptNotes = new List<string>();
        string stageUsed = string.Empty;
        bool recovered = false;

        try
        {
            // Stage 1: Tolerant lossless remux (+genpts +discardcorrupt)
            progress?.Report(new ProcessingProgress
            {
                Percent = 10,
                StatusKey = "L.RepairStage1",
                Detail = LanguageManager.Pick("1단계: 손상 패킷 제외 및 무손실 컨테이너 재구성 중...", "Stage 1: skipping damaged packets and rebuilding the container losslessly...")
            });
            FormatProbeResult probe = await _processor.ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
            var stage1 = await _processor.RemuxAsync(
                inputPath, outputPath, string.IsNullOrEmpty(probe.SuggestedDemuxer) ? null : probe.SuggestedDemuxer,
                0, ignoreErrors: true, progress, cancellationToken).ConfigureAwait(false);

            if (stage1.Success && await VerifyPlayableAsync(outputPath, cancellationToken).ConfigureAwait(false))
            {
                recovered = true;
                stageUsed = "1단계 · 무손실 컨테이너/타임스탬프 재구성";
                attemptNotes.Add("Stage 1 (Stream Copy): 성공");
            }
            else
            {
                TryDeleteFile(outputPath);
                attemptNotes.Add($"Stage 1 (Stream Copy): 실패 ({stage1.ErrorTail})");
            }

            // Stage 2: Fault-tolerant decode + re-encode recovery
            if (!recovered)
            {
                progress?.Report(new ProcessingProgress
                {
                    Percent = 35,
                    StatusKey = "L.RepairStage2",
                    Detail = LanguageManager.Pick("2단계: 깨진 프레임 복원 디코딩 및 표준 MP4 재인코딩 중...", "Stage 2: decoding damaged frames and re-encoding to standard MP4...")
                });
                var stage2 = await ReencodeWithErrorToleranceAsync(
                        ffmpeg,
                        inputPath,
                        outputPath,
                        string.IsNullOrEmpty(probe.SuggestedDemuxer) ? null : probe.SuggestedDemuxer,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (stage2.Success && await VerifyPlayableAsync(outputPath, cancellationToken).ConfigureAwait(false))
                {
                    recovered = true;
                    stageUsed = "2단계 · 내결함성 프레임 재인코딩 복구";
                    attemptNotes.Add("Stage 2 (Tolerant Re-encode): 성공");
                }
                else
                {
                    TryDeleteFile(outputPath);
                    attemptNotes.Add($"Stage 2 (Tolerant Re-encode): 실패 ({stage2.ErrorTail})");
                }
            }

            // Stage 3: NAL unit bitstream carving (Annex-B first, then MP4 mdat box carving)
            if (!recovered)
            {
                progress?.Report(new ProcessingProgress
                {
                    Percent = 65,
                    StatusKey = "L.RepairStage3",
                    Detail = LanguageManager.Pick("3단계: 헤더(moov) 손실 구간 NAL 비트스트림 직접 추출 중...", "Stage 3: recovering raw video data where the header (moov) is lost...")
                });
                NalCarvingResult carving = await _carver.CarveAsync(inputPath, workDir, progress, cancellationToken)
                    .ConfigureAwait(false);
                if (carving.Success && !(carving.SpsCount == 0 && carving.IdrFrames == 0))
                {
                    var mux = await MuxRawBitstreamsAsync(ffmpeg, carving.ChannelFiles, outputPath, carving.IsHevc, progress, cancellationToken)
                        .ConfigureAwait(false);
                    if (mux.Success && await VerifyPlayableAsync(outputPath, cancellationToken).ConfigureAwait(false))
                    {
                        recovered = true;
                        stageUsed = $"3단계 · 비트스트림 카빙 복구 ({carving.NalUnits:N0} NAL / {carving.IdrFrames:N0} IDR)";
                        attemptNotes.Add($"Stage 3 (NAL Carving): 성공 ({carving.ChannelFiles.Count}ch)");
                    }
                    else
                    {
                        TryDeleteFile(outputPath);
                        attemptNotes.Add(carving.SpsCount == 0
                            ? "Stage 3 (Annex-B Carving): SPS 파라미터 부재로 MP4 mdat 재탐색"
                            : $"Stage 3 (Annex-B Carving): 리먹스 실패 ({mux.ErrorTail})");
                    }
                }
                else
                {
                    attemptNotes.Add(carving.Success
                        ? "Stage 3 (Annex-B Carving): 유효 SPS/IDR 미확인(AVCC 길이헤더 가능성) -> MP4 mdat 탐색"
                        : "Stage 3 (Annex-B Carving): Annex-B 스타트 코드 미발견");
                }

                if (!recovered)
                {
                    foreach (string cf in carving.ChannelFiles) TryDeleteFile(cf);
                    NalCarvingResult mdatCarving = await _carver.CarveMp4MdatAsync(inputPath, workDir, progress, cancellationToken)
                        .ConfigureAwait(false);
                    if (mdatCarving.Success)
                    {
                        var mux = await MuxRawBitstreamsAsync(ffmpeg, mdatCarving.ChannelFiles, outputPath, mdatCarving.IsHevc, progress, cancellationToken)
                            .ConfigureAwait(false);
                        if (mux.Success && await VerifyPlayableAsync(outputPath, cancellationToken).ConfigureAwait(false))
                        {
                            recovered = true;
                            stageUsed = $"3단계 · mdat 카빙 복구 ({mdatCarving.NalUnits:N0} NAL / {mdatCarving.IdrFrames:N0} IDR)";
                            attemptNotes.Add($"Stage 3 (MP4 mdat Carving): 성공 ({mdatCarving.ChannelFiles.Count}ch)");
                        }
                        else
                        {
                            TryDeleteFile(outputPath);
                            attemptNotes.Add(mdatCarving.SpsCount == 0
                                ? "Stage 3 (MP4 mdat Carving): 프레임 추출됐으나 SPS/PPS 파라미터 헤더가 유실되어 디코딩 불가 (mdat 내 파라미터 부재)"
                                : $"Stage 3 (MP4 mdat Carving): 추출 후 리먹스 실패 ({mux.ErrorTail})");
                        }
                        carving = mdatCarving;
                    }
                    else
                    {
                        attemptNotes.Add("Stage 3 (MP4 mdat Carving): 유효한 H.264/H.265 비트스트림 미발견");
                    }
                }

                foreach (string cf in carving.ChannelFiles) TryDeleteFile(cf);
            }

            if (!recovered)
            {
                TryDeleteDirectory(workDir);
                return new VideoRepairResult
                {
                    Success = false,
                    SourcePath = inputPath,
                    Summary = LanguageManager.Pick("3단계 복구 시도로도 재생 가능한 비디오 프레임을 복원하지 못했습니다.", "All 3 repair stages failed to recover playable video."),
                    DetailReport = string.Join(Environment.NewLine, attemptNotes)
                };
            }

            progress?.Report(new ProcessingProgress
            {
                Percent = 92,
                StatusKey = "L.RepairVerifying",
                Detail = LanguageManager.Pick("복구된 파일 메타데이터 및 SHA-256 무결성 해시 검증 중...", "Checking the repaired file and its SHA-256 hash...")
            });

            MediaMetadata meta = await _ffprobe.AnalyzeAsync(outputPath, cancellationToken).ConfigureAwait(false);
            FileHashes srcHash = await FileHashService.ComputeAsync(inputPath, cancellationToken: cancellationToken).ConfigureAwait(false);
            FileHashes dstHash = await FileHashService.ComputeAsync(outputPath, cancellationToken: cancellationToken).ConfigureAwait(false);
            VideoStreamMetadata? firstVideo = meta.VideoStreams.FirstOrDefault();

            DateTimeOffset utcNow = DateTimeOffset.UtcNow;
            DateTimeOffset kstNow = utcNow.ToOffset(TimeSpan.FromHours(9));
            string arch = Environment.Is64BitProcess ? "x64" : "x86";
            long srcBytes = File.Exists(inputPath) ? new FileInfo(inputPath).Length : srcHash.BytesRead;
            long dstBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : dstHash.BytesRead;

            var sb = new StringBuilder();
            sb.AppendLine("============================================================");
            sb.AppendLine($"영상에 자유를 (Freedom to Video v{AppPaths.Version} {arch}) - 손상 영상 복구 보고서");
            sb.AppendLine("============================================================");
            sb.AppendLine($"생성 일시 (KST): {kstNow:yyyy-MM-dd HH:mm:ss} (+09:00)");
            sb.AppendLine($"생성 일시 (UTC): {utcNow:yyyy-MM-dd HH:mm:ss}Z");
            sb.AppendLine($"복구 방식:      {stageUsed}");
            sb.AppendLine($"원본 경로:      {inputPath}");
            sb.AppendLine($"원본 크기:      {srcBytes:N0} bytes");
            sb.AppendLine($"원본 MD5:       {srcHash.Md5}");
            sb.AppendLine($"원본 SHA-256:   {srcHash.Sha256}");
            sb.AppendLine($"복구 크기:      {dstBytes:N0} bytes");
            sb.AppendLine($"복구 MD5:       {dstHash.Md5}");
            sb.AppendLine($"복구 SHA-256:   {dstHash.Sha256}");
            sb.AppendLine($"복구 길이:      {TimeSpan.FromMilliseconds(Math.Max(0, meta.DurationMs)):hh\\:mm\\:ss\\.fff}");
            if (firstVideo is not null)
                sb.AppendLine($"비디오 스트림:  {firstVideo.Codec} {firstVideo.Width}x{firstVideo.Height} ({firstVideo.Fps:0.##} fps)");
            if (stageUsed.Contains("2단계", StringComparison.Ordinal))
                sb.AppendLine("유의사항(2단계): 손상 구간 보정을 위해 손실 재인코딩이 수행되어 미세 픽셀 변형이 포함될 수 있습니다.");
            if (stageUsed.Contains("3단계", StringComparison.Ordinal))
                sb.AppendLine("유의사항(3단계): 타임스탬프 부재 비트스트림에 -r 30 고정 프레임레이트 가정이 적용되어 실제 재생 속도·시각이 왜곡될 수 있습니다.");
            sb.AppendLine();
            sb.AppendLine("[단계별 진단 이력]");
            foreach (string line in attemptNotes)
                sb.AppendLine(" - " + line);

            progress?.Report(new ProcessingProgress { Percent = 100, StatusKey = "L.RepairComplete", Detail = stageUsed });

            return new VideoRepairResult
            {
                Success = true,
                SourcePath = inputPath,
                RepairedPath = outputPath,
                StageUsed = stageUsed,
                Summary = LanguageManager.Pick($"{stageUsed} 완료", "Repair complete"),
                DetailReport = sb.ToString(),
                DurationMs = meta.DurationMs,
                VideoWidth = firstVideo?.Width ?? 0,
                VideoHeight = firstVideo?.Height ?? 0,
                SourceSha256 = srcHash.Sha256,
                RepairedSha256 = dstHash.Sha256
            };
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(workDir);
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error("VideoRepairService failed", ex);
            TryDeleteDirectory(workDir);
            return new VideoRepairResult
            {
                Success = false,
                SourcePath = inputPath,
                Summary = LanguageManager.Pick("복구 중 오류 발생: ", "Error during repair: ") + ex.Message,
                DetailReport = string.Join(Environment.NewLine, attemptNotes)
            };
        }
    }

    private async Task<FfmpegRunner.Result> ReencodeWithErrorToleranceAsync(
        string ffmpeg,
        string inputPath,
        string outputPath,
        string? suggestedDemuxer,
        IProgress<ProcessingProgress>? progress,
        CancellationToken cancellationToken)
    {
        string[] x264Opts = Environment.Is64BitProcess
            ? new[] { "-threads", Math.Clamp(Environment.ProcessorCount, 2, 6).ToString(CultureInfo.InvariantCulture), "-preset", "veryfast", "-crf", "18" }
            : new[] { "-threads", "2", "-preset", "veryfast", "-crf", "18", "-x264-params", "rc-lookahead=10:ref=1:bframes=0" };
        var encoders = new (string Codec, string[] Options)[]
        {
            ("h264_nvenc", new[] { "-preset", "p4", "-rc", "vbr", "-cq", "20", "-b:v", "0" }),
            ("h264_qsv", new[] { "-preset", "veryfast", "-global_quality", "21" }),
            ("libx264", x264Opts)
        };

        FfmpegRunner.Result last = new() { ExitCode = -1, StandardError = "No encoder succeeded" };
        string safeInput = AppPaths.ToSafeLocalFileInput(inputPath);
        foreach (var (codec, opts) in encoders)
        {
            var args = new List<string>
            {
                "-hide_banner", "-y", "-nostdin",
                "-protocol_whitelist", "file,pipe",
                "-err_detect", "ignore_err",
                "-fflags", "+genpts+discardcorrupt"
            };
            if (!string.IsNullOrWhiteSpace(suggestedDemuxer))
            {
                args.Add("-f");
                args.Add(suggestedDemuxer);
            }
            args.AddRange(new[]
            {
                "-i", safeInput,
                "-map", "0:v:0?", "-map", "0:a?",
                "-c:v", codec
            });
            args.AddRange(opts);
            args.AddRange(new[]
            {
                "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k",
                "-movflags", "+faststart",
                "-progress", "pipe:1", "-nostats",
                outputPath
            });

            last = await _runner.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(30), progress, 0, cancellationToken, "L.RepairStage2")
                .ConfigureAwait(false);
            if (last.Success && File.Exists(outputPath) && new FileInfo(outputPath).Length > 1024)
                return last;
            TryDeleteFile(outputPath);
        }
        return last;
    }

    private async Task<FfmpegRunner.Result> MuxRawBitstreamsAsync(
        string ffmpeg,
        IReadOnlyList<string> rawFiles,
        string outputPath,
        bool isHevcHint,
        IProgress<ProcessingProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (rawFiles.Count == 0)
            return new FfmpegRunner.Result { ExitCode = -1, StandardError = "No carved streams" };

        var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-protocol_whitelist", "file,pipe" };
        foreach (string raw in rawFiles)
        {
            string fmt = (isHevcHint || raw.EndsWith(".hevc", StringComparison.OrdinalIgnoreCase) || raw.EndsWith(".265", StringComparison.OrdinalIgnoreCase))
                ? "hevc"
                : "h264";
            args.Add("-fflags");
            args.Add("+genpts");
            args.Add("-analyzeduration");
            args.Add("50M");
            args.Add("-probesize");
            args.Add("50M");
            args.Add("-f");
            args.Add(fmt);
            args.Add("-r");
            args.Add("30");
            args.Add("-i");
            args.Add(AppPaths.ToSafeLocalFileInput(raw));
        }
        for (int i = 0; i < rawFiles.Count; i++)
        {
            args.Add("-map");
            args.Add($"{i}:v:0");
        }
        args.AddRange(new[]
        {
            "-c:v", "copy",
            "-movflags", "+faststart",
            "-progress", "pipe:1", "-nostats",
            outputPath
        });

        var res = await _runner.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(15), progress, 0, cancellationToken, "L.RepairStage3")
            .ConfigureAwait(false);
        if (!res.Success || !File.Exists(outputPath) || new FileInfo(outputPath).Length <= 1024)
            return new FfmpegRunner.Result { ExitCode = res.ExitCode == 0 ? -1 : res.ExitCode, StandardError = res.StandardError };
        return res;
    }

    private async Task<bool> VerifyPlayableAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < 1024) return false;
        MediaMetadata meta = await _ffprobe.AnalyzeAsync(path, cancellationToken).ConfigureAwait(false);
        if (meta.VideoStreams.Count == 0 || (meta.DurationMs <= 0 && meta.VideoStreams[0].Width <= 0))
            return false;

        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null) return true;

        var decodeCheck = await _runner.RunAsync(
            ffmpeg,
            new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path, "-frames:v", "1", "-f", "null", "-" },
            TimeSpan.FromSeconds(25),
            null,
            0,
            cancellationToken,
            "L.RepairVerifying").ConfigureAwait(false);
        return decodeCheck.Success;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { /* best effort */ }
    }
}
