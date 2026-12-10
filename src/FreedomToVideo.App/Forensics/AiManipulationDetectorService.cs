using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using FreedomToVideo.AI;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Fast, lightweight 100% offline 4-layer AI video generation &amp; manipulation detector:
/// 1) C2PA / JUMBF ISOBMFF streaming provenance manifest inspection
/// 2) Container &amp; encoder AI software tag inspection (ffprobe + head/tail XMP)
/// 3) Frequency-domain spectral periodicity (FFT) &amp; SRM 3x3 Laplacian spatial noise inconsistency (8x6 grid)
/// 4) Temporal micro-texture shimmer &amp; YuNet face-boundary noise residual mismatch
/// </summary>
public static class AiManipulationDetectorService
{
    // Official C2PA JUMBF UUID: d8fec3d6-1b0e-483c-9297-5828877ec481
    private static readonly byte[] C2paJumbfUuid =
    {
        0xD8, 0xFE, 0xC3, 0xD6, 0x1B, 0x0E, 0x48, 0x3C,
        0x92, 0x97, 0x58, 0x28, 0x87, 0x7E, 0xC4, 0x81
    };

    private static readonly string[] AiGeneratorSignatures =
    {
        "Google Veo", "Veo ", "SynthID", "OpenAI", "Sora", "Runway", "Gen-2", "Gen-3",
        "Kling", "Luma Dream", "Dream Machine", "Pika", "Hailuo", "MiniMax", "Wan2",
        "ComfyUI", "Diffusers", "Stable Video", "Stable Diffusion", "Midjourney",
        "Topaz Video AI", "Topaz", "DeepFaceLab", "FaceFusion", "Roop", "LivePortrait",
        "HeyGen", "Adobe Firefly", "CapCut AI", "RIFE"
    };

    private static readonly string[] NleEditorSignatures =
    {
        "Adobe Premiere", "DaVinci Resolve", "Final Cut", "After Effects",
        "CapCut", "PowerDirector", "VEGAS", "Clipchamp", "Shotcut", "Kdenlive"
    };

    private static readonly string[] C2paAiSourceMarkers =
    {
        "trainedAlgorithmicMedia",
        "compositeWithTrainedAlgorithmicMedia",
        "c2pa.ai_generative",
        "algorithmicMedia"
    };

    public static async Task<AiManipulationResult> AnalyzeAsync(
        string videoPath,
        IReadOnlyList<SampledVideoFrame>? sampledFrames = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("Video file not found.", videoPath);

        var sw = Stopwatch.StartNew();
        var findings = new List<AiManipulationFinding>();
        var detectedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Layer 1 & Layer 2 can run concurrently (bounded I/O + fast ffprobe JSON)
        Task<(bool HasC2pa, bool AiDeclared, string Summary, List<string> Tools)> c2paTask =
            Task.Run(() => ScanContainerForC2pa(videoPath, ct), ct);
        Task<List<(string Label, bool IsAi)>> metaTask =
            ScanEncoderProvenanceAsync(videoPath, ct);

        await Task.WhenAll(c2paTask, metaTask).ConfigureAwait(false);
        var (c2paDetected, c2paAiDeclared, c2paSummary, c2paTools) = c2paTask.Result;
        List<(string Label, bool IsAi)> metaHits = metaTask.Result;

        int rawScore = 0;
        foreach (string tool in c2paTools) detectedTools.Add(tool);

        if (c2paAiDeclared)
        {
            rawScore += 85;
            findings.Add(new AiManipulationFinding(null, LanguageManager.Pick("C2PA 매니페스트 (구조·문자열 기준 · 암호학적 서명 미검증)", "C2PA manifest (structure and text only · signature not verified)"), LanguageManager.Pick("높음", "High"), 85, c2paSummary));
        }
        else if (c2paDetected)
        {
            rawScore += 10;
            findings.Add(new AiManipulationFinding(null, LanguageManager.Pick("C2PA 매니페스트 (구조·문자열 기준 · 암호학적 서명 미검증)", "C2PA manifest (structure and text only · signature not verified)"), LanguageManager.Pick("참고", "Note"), 10, c2paSummary));
        }

        bool addedAiMeta = false;
        bool addedNleMeta = false;
        foreach (var (label, isAi) in metaHits)
        {
            if (isAi)
            {
                detectedTools.Add(label);
                if (!addedAiMeta)
                {
                    addedAiMeta = true;
                    rawScore += 65;
                    findings.Add(new AiManipulationFinding(null, LanguageManager.Pick("AI 도구 메타", "AI tool metadata"), LanguageManager.Pick("높음", "High"), 65,
                        LanguageManager.Pick($"컨테이너·인코더 태그에서 AI 생성/편집 도구 흔적 발견: {label}", $"Container or encoder tags mention an AI generation/editing tool: {label}")));
                }
            }
            else if (!addedNleMeta)
            {
                addedNleMeta = true;
                rawScore += 15;
                findings.Add(new AiManipulationFinding(null, LanguageManager.Pick("편집 도구 메타", "Editing tool metadata"), LanguageManager.Pick("참고", "Note"), 15,
                    LanguageManager.Pick($"외부 비선형 편집 소프트웨어 경유 흔적: {label}", $"Signs of passing through editing software: {label}")));
            }
        }

        // Obtain up to 6 representative frames cheaply for Layers 3 & 4
        IReadOnlyList<SampledVideoFrame> frames = await PrepareFramesAsync(videoPath, sampledFrames, ct).ConfigureAwait(false);

        double spectralScore = 0;
        double noiseScore = 0;
        double flickerScore = 0;
        double faceMismatchScore = 0;
        bool faceBoundaryPerformed = false;
        string windowText = frames.Count >= 2
            ? LanguageManager.Pick($"{frames[0].TimestampSec:0.0}~{frames[^1].TimestampSec:0.0}초 ({frames.Count}프레임 표본)", $"{frames[0].TimestampSec:0.0}–{frames[^1].TimestampSec:0.0}s ({frames.Count} sample frames)")
            : LanguageManager.Pick($"{frames.Count}프레임 (신호 비교 미수행)", $"{frames.Count} frames (signal comparison not run)");

        if (frames.Count >= 2)
        {
            SignalAnalysisSummary sig = await Task.Run(() => AnalyzeSignals(frames, ct), ct).ConfigureAwait(false);
            spectralScore = sig.SpectralAnomaly;
            noiseScore = sig.NoiseInconsistency;
            flickerScore = sig.TemporalFlicker;
            findings.AddRange(sig.Findings);
            rawScore += sig.ScoreImpact;

            // Layer 4B: YuNet face-boundary noise residual check (up to 2 frames when YuNet is ready)
            if (FaceDetectorService.Instance.IsReady)
            {
                faceBoundaryPerformed = true;
                var (faceScore, faceFindings) = await AnalyzeFaceBoundariesAsync(frames, ct).ConfigureAwait(false);
                faceMismatchScore = faceScore;
                findings.AddRange(faceFindings);
                rawScore += faceFindings.Sum(f => f.ScoreImpact);
            }
        }

        sw.Stop();
        int finalScore = Math.Clamp(rawScore, 0, 100);
        string riskLevel = finalScore switch
        {
            >= 70 => LanguageManager.Pick("높음", "High"),
            >= 42 => LanguageManager.Pick("주의", "Caution"),
            >= 18 => LanguageManager.Pick("참고", "Note"),
            _ => LanguageManager.Pick("낮음", "Low")
        };

        string headline = finalScore switch
        {
            >= 70 => LanguageManager.Pick($"AI 생성·편집 시그니처 강함 (위험도 {finalScore}/100)", $"Strong signs of AI generation or editing (risk {finalScore}/100)"),
            >= 42 => LanguageManager.Pick($"AI 편집·부분 합성 의심 신호 검출 (위험도 {finalScore}/100)", $"Possible AI editing or partial synthesis (risk {finalScore}/100)"),
            >= 18 => LanguageManager.Pick($"일반 편집·재압축 또는 경미한 이상 징후 (위험도 {finalScore}/100)", $"Ordinary editing, re-compression or minor anomalies (risk {finalScore}/100)"),
            _ => LanguageManager.Pick($"AI 생성·편집 특이 징후 미검출 (위험도 {finalScore}/100)", $"No signs of AI generation or editing (risk {finalScore}/100)")
        };

        return new AiManipulationResult
        {
            RiskScore = finalScore,
            RiskLevel = riskLevel,
            C2paDetected = c2paDetected,
            C2paAiDeclared = c2paAiDeclared,
            C2paSignatureVerified = false,
            C2paSummary = c2paSummary,
            AnalyzedFrameCount = frames.Count,
            AnalyzedWindowText = windowText,
            FaceBoundaryCheckPerformed = faceBoundaryPerformed,
            DetectedAiTools = detectedTools.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            SpectralAnomalyScore = Math.Round(spectralScore, 2),
            NoiseInconsistencyScore = Math.Round(noiseScore, 2),
            TemporalFlickerScore = Math.Round(flickerScore, 2),
            FaceBoundaryMismatchScore = Math.Round(faceMismatchScore, 2),
            Findings = findings.Take(40).ToList(),
            ProcessingMs = sw.Elapsed.TotalMilliseconds,
            Summary = LanguageManager.Pick($"{headline} · C2PA={(c2paDetected ? (c2paAiDeclared ? "AI선언(서명미검증)" : "구조있음(서명미검증)") : "미검출")} · 도구={(detectedTools.Count > 0 ? string.Join(", ", detectedTools) : "없음")} · 범위={windowText} · {sw.Elapsed.TotalMilliseconds:0}ms", $"{headline} · C2PA={(c2paDetected ? (c2paAiDeclared ? "AI declared (signature not verified)" : "present (signature not verified)") : "none")} · tools={(detectedTools.Count > 0 ? string.Join(", ", detectedTools) : "none")} · range={windowText} · {sw.Elapsed.TotalMilliseconds:0}ms")
        };
    }

    // ==================== LAYER 1: STREAMING C2PA / JUMBF SCANNER ====================
    private static (bool HasC2pa, bool AiDeclared, string Summary, List<string> Tools) ScanContainerForC2pa(
        string videoPath,
        CancellationToken ct)
    {
        bool hasC2pa = false;
        bool aiDeclared = false;
        var tools = new List<string>();

        try
        {
            using var fs = new FileStream(videoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            long len = fs.Length;
            byte[] header8 = new byte[16];

            // Walk ISO-BMFF top-level boxes (skipping giant mdat media payloads cleanly)
            long pos = 0;
            int boxCount = 0;
            while (pos + 8 <= len && boxCount < 128)
            {
                ct.ThrowIfCancellationRequested();
                fs.Position = pos;
                if (fs.Read(header8, 0, 8) < 8) break;

                ulong boxSize = BinaryPrimitives.ReadUInt32BigEndian(header8.AsSpan(0, 4));
                string fourCc = Encoding.ASCII.GetString(header8, 4, 4);
                int headerBytes = 8;
                if (boxSize == 1)
                {
                    if (fs.Read(header8, 8, 8) < 8) break;
                    boxSize = BinaryPrimitives.ReadUInt64BigEndian(header8.AsSpan(8, 8));
                    headerBytes = 16;
                }
                else if (boxSize == 0)
                {
                    boxSize = (ulong)(len - pos);
                }

                if (boxSize < (ulong)headerBytes || pos + (long)boxSize > len)
                    break;

                bool isMetadataBox = fourCc is "uuid" or "jumb" or "meta" or "udta" or "moov";
                if (isMetadataBox)
                {
                    long payloadLen = (long)boxSize - headerBytes;
                    int inspectBytes = (int)Math.Min(payloadLen, fourCc == "moov" ? 2 * 1024 * 1024L : 4 * 1024 * 1024L);
                    if (inspectBytes >= 16)
                    {
                        byte[] buf = ArrayPool<byte>.Shared.Rent(inspectBytes);
                        try
                        {
                            int read = fs.Read(buf, 0, inspectBytes);
                            InspectBufferForC2paAndTools(buf.AsSpan(0, read), ref hasC2pa, ref aiDeclared, tools);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                }

                pos += (long)boxSize;
                boxCount++;
            }

            // Fallback bounded head+tail scan (covers non-MP4 MKV/AVI/TS or trailing manifests)
            if (!hasC2pa || !aiDeclared)
            {
                int edgeChunk = (int)Math.Min(512 * 1024, len);
                byte[] edge = ArrayPool<byte>.Shared.Rent(edgeChunk);
                try
                {
                    fs.Position = 0;
                    int rHead = fs.Read(edge, 0, edgeChunk);
                    InspectBufferForC2paAndTools(edge.AsSpan(0, rHead), ref hasC2pa, ref aiDeclared, tools);

                    if (len > edgeChunk)
                    {
                        fs.Position = Math.Max(0, len - edgeChunk);
                        int rTail = fs.Read(edge, 0, edgeChunk);
                        InspectBufferForC2paAndTools(edge.AsSpan(0, rTail), ref hasC2pa, ref aiDeclared, tools);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(edge);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn("C2PA box scan warning: " + ex.Message);
        }

        string summary;
        if (aiDeclared)
        {
            summary = tools.Count > 0
                ? LanguageManager.Pick($"C2PA/JUMBF AI 생성·합성 선언(trainedAlgorithmicMedia) 검출 · 식별 도구: {string.Join(", ", tools.Distinct(StringComparer.OrdinalIgnoreCase))}", $"C2PA/JUMBF declares AI generation (trainedAlgorithmicMedia) · tools: {string.Join(", ", tools.Distinct(StringComparer.OrdinalIgnoreCase))}")
                : LanguageManager.Pick("C2PA/JUMBF 표준 AI 생성·합성 매니페스트(trainedAlgorithmicMedia) 검출", "C2PA/JUMBF manifest declares AI generation (trainedAlgorithmicMedia)");
        }
        else if (hasC2pa)
        {
            summary = LanguageManager.Pick("C2PA/JUMBF 출처 매니페스트 존재 (AI 생성 직접 선언 없음)", "C2PA/JUMBF provenance manifest present (no AI generation declared)");
        }
        else
        {
            summary = LanguageManager.Pick("C2PA/JUMBF 인증 매니페스트 미검출", "No C2PA/JUMBF manifest");
        }

        return (hasC2pa, aiDeclared, summary, tools.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static void InspectBufferForC2paAndTools(
        ReadOnlySpan<byte> span,
        ref bool hasC2pa,
        ref bool aiDeclared,
        List<string> tools)
    {
        if (span.IndexOf(C2paJumbfUuid) >= 0)
            hasC2pa = true;

        // Extract printable ASCII chunks safely without allocating huge strings unnecessarily
        string ascii = Encoding.Latin1.GetString(span);
        if (ascii.Contains("jumb", StringComparison.Ordinal) &&
            (ascii.Contains("c2pa", StringComparison.OrdinalIgnoreCase) ||
             ascii.Contains("c2ma", StringComparison.Ordinal) ||
             ascii.Contains("c2cl", StringComparison.Ordinal)))
        {
            hasC2pa = true;
        }
        if (ascii.Contains("c2pa.actions", StringComparison.OrdinalIgnoreCase) ||
            ascii.Contains("c2pa.claim", StringComparison.OrdinalIgnoreCase))
        {
            hasC2pa = true;
        }

        foreach (string aiMarker in C2paAiSourceMarkers)
        {
            if (ascii.Contains(aiMarker, StringComparison.OrdinalIgnoreCase))
            {
                hasC2pa = true;
                aiDeclared = true;
            }
        }

        if (hasC2pa)
        {
            foreach (string sig in AiGeneratorSignatures)
            {
                if (MatchesToolSignature(ascii, sig))
                    tools.Add(sig.Trim());
            }
        }
    }

    private static bool MatchesToolSignature(string haystack, string signature)
    {
        string s = signature.Trim();
        if (s.Length <= 5 && s.All(char.IsLetterOrDigit))
            return Regex.IsMatch(haystack, $@"\b{Regex.Escape(s)}\b", RegexOptions.IgnoreCase);
        return haystack.Contains(s, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== LAYER 2: FFPROBE ENCODER & PROVENANCE SCANNER ====================
    private static async Task<List<(string Label, bool IsAi)>> ScanEncoderProvenanceAsync(
        string videoPath,
        CancellationToken ct)
    {
        var hits = new List<(string Label, bool IsAi)>();
        string? ffprobe = AppPaths.FindFfprobe();
        if (ffprobe is null) return hits;

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string safeInput = AppPaths.ToSafeLocalFileInput(videoPath);
        foreach (string a in new[] { "-v", "error", "-protocol_whitelist", "file,pipe", "-show_format", "-show_streams", "-of", "json", "-i", safeInput })
            psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return hits;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            string json = await outTask.ConfigureAwait(false);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            try { await errTask.ConfigureAwait(false); } catch { /* ignore */ }

            if (string.IsNullOrWhiteSpace(json)) return hits;

            var tagValues = new List<string>();
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("format", out JsonElement fmt))
                CollectTagStrings(fmt, tagValues);
            if (doc.RootElement.TryGetProperty("streams", out JsonElement streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement s in streams.EnumerateArray())
                    CollectTagStrings(s, tagValues);
            }

            string merged = string.Join(" | ", tagValues);
            if (string.IsNullOrWhiteSpace(merged)) return hits;

            foreach (string sig in AiGeneratorSignatures)
            {
                if (MatchesToolSignature(merged, sig))
                    hits.Add((sig.Trim(), true));
            }
            if (!hits.Any(h => h.IsAi))
            {
                foreach (string nle in NleEditorSignatures)
                {
                    if (MatchesToolSignature(merged, nle))
                    {
                        hits.Add((nle, false));
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn("FFprobe provenance scan warning: " + ex.Message);
        }

        return hits;
    }

    private static void CollectTagStrings(JsonElement element, List<string> dst)
    {
        if (element.TryGetProperty("handler_name", out JsonElement hn) && hn.ValueKind == JsonValueKind.String)
        {
            string? val = hn.GetString();
            if (!string.IsNullOrWhiteSpace(val)) dst.Add(val);
        }
        if (element.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in tags.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    string? v = p.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) dst.Add(v);
                }
            }
        }
    }

    // ==================== FRAME PREPARATION ====================
    private static async Task<IReadOnlyList<SampledVideoFrame>> PrepareFramesAsync(
        string videoPath,
        IReadOnlyList<SampledVideoFrame>? existing,
        CancellationToken ct)
    {
        if (existing is { Count: >= 2 })
        {
            if (existing.Count <= 6) return existing;
            var sub = new List<SampledVideoFrame>(6);
            for (int i = 0; i < 6; i++)
            {
                int idx = (int)Math.Round(i * (existing.Count - 1) / 5.0);
                sub.Add(existing[idx]);
            }
            return sub;
        }

        MediaMetadata meta = await new FfprobeService().AnalyzeAsync(videoPath, ct).ConfigureAwait(false);
        long endMs = meta.DurationMs > 0 ? Math.Min(meta.DurationMs, 10_000) : 6_000;
        double reqFps = Math.Clamp(6.0 / Math.Max(1.0, endMs / 1000.0), 0.6, 4.0);
        return await VideoFrameSequenceExtractor.ExtractRangeFramesAsync(
            videoPath, 0, endMs, requestedFps: reqFps, maxFrames: 6, maxWidth: 640, ct).ConfigureAwait(false);
    }

    // ==================== LAYERS 3 & 4A: SIGNAL FORENSICS ====================
    private sealed record SignalAnalysisSummary(
        double SpectralAnomaly,
        double NoiseInconsistency,
        double TemporalFlicker,
        int ScoreImpact,
        List<AiManipulationFinding> Findings);

    private static SignalAnalysisSummary AnalyzeSignals(IReadOnlyList<SampledVideoFrame> frames, CancellationToken ct)
    {
        var findings = new List<AiManipulationFinding>();
        int scoreImpact = 0;

        double maxSpectralRatio = 0;
        var smoothOutlierFrames = new List<(double Ts, int GridX, int GridY, double RatioVsMedian)>();
        var highNoiseOutlierFrames = new List<(double Ts, int GridX, int GridY, double RatioVsMedian)>();

        byte[]? prevGray = null;
        byte[]? prevRes = null;
        int prevW = 0, prevH = 0;
        double shimmerSum = 0;
        int shimmerPairs = 0;

        foreach (SampledVideoFrame sf in frames)
        {
            ct.ThrowIfCancellationRequested();
            byte[] bgra = ForensicMathAndImage.ExtractBgraSync(sf.Bitmap, out int fw, out int fh, out int stride);

            // Downscale luma <= 320px wide for fast O(w*h) SRM residual + grid check
            int dw = Math.Min(320, fw);
            int dh = Math.Max(48, (int)Math.Round(fh * (dw / (double)fw)));
            byte[] gray = new byte[dw * dh];
            DownscaleGray(bgra, fw, fh, stride, gray, dw, dh);

            // 3A. Spectral periodicity on 128x128 center crop (up to 4 frames)
            double spec = ComputeFftUpsamplingRatio(gray, dw, dh);
            if (spec > maxSpectralRatio) maxSpectralRatio = spec;

            // 3B. SRM 3x3 Laplacian residual across 8x6 grid
            byte[] lap = new byte[dw * dh];
            ComputeLaplacianAndOutliers(gray, dw, dh, lap, out var smoothHit, out var highHit);
            if (smoothHit is { } sh)
                smoothOutlierFrames.Add((sf.TimestampSec, sh.Gx, sh.Gy, sh.Factor));
            if (highHit is { } hh)
                highNoiseOutlierFrames.Add((sf.TimestampSec, hh.Gx, hh.Gy, hh.Factor));

            // 4A. Temporal static micro-texture jitter (diff of noise sign stability on nearly static pixels)
            if (prevGray is not null && prevRes is not null && prevW == dw && prevH == dh)
            {
                double shScore = ComputeStaticNoiseJitter(prevGray, prevRes, gray, lap, dw, dh);
                if (shScore >= 0)
                {
                    shimmerSum += shScore;
                    shimmerPairs++;
                }
            }

            prevGray = gray;
            prevRes = lap;
            prevW = dw;
            prevH = dh;
        }

        double spectralNorm = Math.Clamp((maxSpectralRatio - 3.0) / 5.0, 0.0, 1.0);
        if (maxSpectralRatio >= 5.2)
        {
            int pts = maxSpectralRatio >= 7.5 ? 25 : 18;
            scoreImpact += pts;
            findings.Add(new AiManipulationFinding(null, LanguageManager.Pick("주파수 스펙트럼", "Frequency spectrum"), LanguageManager.Pick("주의", "Caution"), pts,
                LanguageManager.Pick($"생성 신경망 업샘플링 유사 주기 피크 비율 검출 (피크비 {maxSpectralRatio:0.0}x)", $"Periodic peaks like those from generative upsampling (peak ratio {maxSpectralRatio:0.0}x)")));
        }

        double noiseNorm = 0;
        if (smoothOutlierFrames.Count >= 2)
        {
            var first = smoothOutlierFrames[0];
            noiseNorm = Math.Max(noiseNorm, Math.Clamp(1.0 - first.RatioVsMedian, 0.0, 1.0));
            int pts = smoothOutlierFrames.Count >= 3 ? 28 : 22;
            scoreImpact += pts;
            findings.Add(new AiManipulationFinding(first.Ts, LanguageManager.Pick("공간 노이즈 불일치", "Noise mismatch"), LanguageManager.Pick("주의", "Caution"), pts,
                LanguageManager.Pick($"주변 질감 대비 국소 과도 평활(인페인팅/지우기 의심) 영역 지속 감지 ({smoothOutlierFrames.Count}프레임, 위치 {first.GridX * 12 + 6}%×{first.GridY * 16 + 8}%)", $"An area stays unusually smooth compared with its surroundings (possible inpainting or erasing) ({smoothOutlierFrames.Count} frames, at {first.GridX * 12 + 6}%×{first.GridY * 16 + 8}%)")));
        }
        else if (highNoiseOutlierFrames.Count >= 2)
        {
            var first = highNoiseOutlierFrames[0];
            noiseNorm = Math.Max(noiseNorm, Math.Clamp((first.RatioVsMedian - 2.0) / 3.0, 0.0, 1.0));
            scoreImpact += 20;
            findings.Add(new AiManipulationFinding(first.Ts, LanguageManager.Pick("공간 노이즈 불일치", "Noise mismatch"), LanguageManager.Pick("주의", "Caution"), 20,
                LanguageManager.Pick($"주변과 노이즈 패턴이 크게 다른 국소 합성 영역 감지 ({highNoiseOutlierFrames.Count}프레임, 비율 {first.RatioVsMedian:0.0}x)", $"An area's noise pattern differs strongly from its surroundings (possible compositing) ({highNoiseOutlierFrames.Count} frames, ratio {first.RatioVsMedian:0.0}x)")));
        }

        double avgShimmer = shimmerPairs > 0 ? shimmerSum / shimmerPairs : 0;
        double flickerNorm = Math.Clamp((avgShimmer - 0.35) / 0.50, 0.0, 1.0);
        if (shimmerPairs >= 2 && avgShimmer >= 0.72)
        {
            scoreImpact += 16;
            findings.Add(new AiManipulationFinding(null, LanguageManager.Pick("시간축 미세 떨림", "Temporal shimmer"), LanguageManager.Pick("참고", "Note"), 16,
                LanguageManager.Pick($"정적 영역의 프레임 간 고주파 미세 질감 변동(디퓨전 보일링 유사 패턴, {avgShimmer:0.00})", $"Fine texture flickers between frames in still areas (like diffusion 'boiling', {avgShimmer:0.00})")));
        }

        return new SignalAnalysisSummary(spectralNorm, noiseNorm, flickerNorm, scoreImpact, findings);
    }

    private static void DownscaleGray(byte[] bgra, int fw, int fh, int stride, byte[] dstGray, int dw, int dh)
    {
        for (int y = 0; y < dh; y++)
        {
            int sy = Math.Min(fh - 1, (int)(y * (fh / (double)dh)));
            int sRow = sy * stride;
            int dRow = y * dw;
            for (int x = 0; x < dw; x++)
            {
                int sx = Math.Min(fw - 1, (int)(x * (fw / (double)dw)));
                int si = sRow + sx * 4;
                dstGray[dRow + x] = (byte)((bgra[si + 2] * 77 + bgra[si + 1] * 150 + bgra[si] * 29) >> 8);
            }
        }
    }

    private static double ComputeFftUpsamplingRatio(byte[] gray, int w, int h)
    {
        const int n = 128;
        if (w < n || h < n) return 1.0;

        int x0 = (w - n) / 2;
        int y0 = (h - n) / 2;
        double[] avgSpec = new double[n / 2];
        var buf = new Complex[n];

        // Sample 16 evenly spaced rows + 16 columns across the center 128x128 crop
        for (int r = 0; r < n; r += 8)
        {
            int rowOff = (y0 + r) * w + x0;
            double mean = 0;
            for (int x = 0; x < n; x++) mean += gray[rowOff + x];
            mean /= n;

            for (int x = 0; x < n; x++)
            {
                double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * x / (n - 1)));
                buf[x] = new Complex((gray[rowOff + x] - mean) * hann, 0);
            }
            ForensicMathAndImage.Fft1D(buf, inverse: false);
            for (int k = 1; k < n / 2; k++)
                avgSpec[k] += Math.Log10(1.0 + buf[k].Magnitude);
        }

        // Ignore DC/low freqs (<6) and standard 8x8 DCT block harmonics (bins 16, 32, 48)
        var nonCodecHighBins = new List<double>();
        double peakRatio = 1.0;
        for (int k = 8; k < n / 2 - 4; k++)
        {
            if (k is 15 or 16 or 17 or 31 or 32 or 33 or 47 or 48 or 49) continue;
            double v = avgSpec[k];
            nonCodecHighBins.Add(v);
        }
        if (nonCodecHighBins.Count < 8) return 1.0;

        var sorted = nonCodecHighBins.OrderBy(v => v).ToList();
        double baseline = Math.Max(0.5, sorted[sorted.Count / 2]);
        for (int i = 0; i < sorted.Count; i++)
            peakRatio = Math.Max(peakRatio, sorted[i] / baseline);

        return peakRatio;
    }

    private static void ComputeLaplacianAndOutliers(
        byte[] gray,
        int w,
        int h,
        byte[] lapOut,
        out (int Gx, int Gy, double Factor)? smoothOutlier,
        out (int Gx, int Gy, double Factor)? highOutlier)
    {
        smoothOutlier = null;
        highOutlier = null;
        if (w < 64 || h < 48) return;

        const int cols = 8;
        const int rows = 6;
        int cellW = w / cols;
        int cellH = h / rows;

        double[] tileRes = new double[cols * rows];
        double[] tileEdge = new double[cols * rows];
        int[] tileCnt = new int[cols * rows];

        for (int y = 1; y < h - 1; y++)
        {
            int gy = Math.Min(rows - 1, y / Math.Max(1, cellH));
            int r = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int gx = Math.Min(cols - 1, x / Math.Max(1, cellW));
                int center = gray[r + x];
                int l = gray[r + x - 1];
                int rg = gray[r + x + 1];
                int u = gray[r - w + x];
                int d = gray[r + w + x];

                int res = Math.Min(255, Math.Abs(4 * center - l - rg - u - d));
                lapOut[r + x] = (byte)res;

                int grad = Math.Abs(rg - l) + Math.Abs(d - u);
                int idx = gy * cols + gx;
                tileRes[idx] += res;
                tileEdge[idx] += grad;
                tileCnt[idx]++;
            }
        }

        // Collect all non-trivial tiles (having meaningful signal or texture)
        var ratios = new List<(int Gx, int Gy, double Score, double MeanRes)>();
        for (int gy = 0; gy < rows; gy++)
        {
            for (int gx = 0; gx < cols; gx++)
            {
                int idx = gy * cols + gx;
                int c = Math.Max(1, tileCnt[idx]);
                double mr = tileRes[idx] / c;
                double me = tileEdge[idx] / c;
                double normalized = mr / (1.0 + 0.12 * me);
                ratios.Add((gx, gy, normalized, mr));
            }
        }

        List<double> nonFlat = ratios.Where(t => t.MeanRes >= 1.2).Select(t => t.Score).OrderBy(v => v).ToList();
        if (nonFlat.Count < 16) return;

        double median = nonFlat[nonFlat.Count / 2];
        if (median < 1.8) return;

        // Require interior tile surrounded by normal-texture frame so blackletter/sky borders don't trigger
        foreach (var t in ratios.OrderBy(r => r.Score))
        {
            if (t.Gx == 0 || t.Gx == cols - 1 || t.Gy == 0 || t.Gy == rows - 1) continue;
            double factor = t.Score / median;
            if (t.MeanRes < 0.75 && factor < 0.24)
            {
                smoothOutlier = (t.Gx, t.Gy, factor);
                break;
            }
        }

        foreach (var t in ratios.OrderByDescending(r => r.Score))
        {
            if (t.Gx == 0 || t.Gx == cols - 1 || t.Gy == 0 || t.Gy == rows - 1) continue;
            double factor = t.Score / median;
            if (t.MeanRes > 14.0 && factor > 2.8)
            {
                highOutlier = (t.Gx, t.Gy, factor);
                break;
            }
        }
    }

    private static double ComputeStaticNoiseJitter(byte[] prevGray, byte[] prevRes, byte[] curGray, byte[] curRes, int w, int h)
    {
        int staticPixels = 0;
        double jitterSum = 0;
        for (int y = 2; y < h - 2; y += 2)
        {
            int r = y * w;
            for (int x = 2; x < w - 2; x += 2)
            {
                int idx = r + x;
                if (Math.Abs(curGray[idx] - prevGray[idx]) <= 3 && curRes[idx] >= 3)
                {
                    staticPixels++;
                    jitterSum += Math.Abs(curRes[idx] - prevRes[idx]) / (double)Math.Max(1, curRes[idx] + prevRes[idx]);
                }
            }
        }
        if (staticPixels < (w * h) / 24) return -1;
        return jitterSum / staticPixels;
    }

    // ==================== LAYER 4B: YUNET FACE-BOUNDARY RESIDUAL ====================
    private static async Task<(double MaxRatio, List<AiManipulationFinding> Findings)> AnalyzeFaceBoundariesAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        CancellationToken ct)
    {
        var findings = new List<AiManipulationFinding>();
        double maxMismatch = 0;
        int checkedFrames = 0;

        foreach (SampledVideoFrame sf in frames)
        {
            if (checkedFrames >= 2) break;
            ct.ThrowIfCancellationRequested();

            IReadOnlyList<FaceDetection> faces = await FaceDetectorService.Instance
                .DetectFacesAsync(sf.Bitmap, minConfidence: 0.58f, ct).ConfigureAwait(false);
            if (faces.Count == 0) continue;
            checkedFrames++;

            byte[] bgra = ForensicMathAndImage.ExtractBgraSync(sf.Bitmap, out int w, out int h, out int stride);
            foreach (FaceDetection face in faces)
            {
                Int32Rect b = face.PixelBox;
                if (b.Width < 36 || b.Height < 36) continue;

                // Inner 70% box vs surrounding +25% ring halo
                int inX0 = Math.Clamp(b.X + (int)(b.Width * 0.15), 1, w - 2);
                int inY0 = Math.Clamp(b.Y + (int)(b.Height * 0.15), 1, h - 2);
                int inX1 = Math.Clamp(b.X + (int)(b.Width * 0.85), inX0 + 1, w - 1);
                int inY1 = Math.Clamp(b.Y + (int)(b.Height * 0.85), inY0 + 1, h - 1);

                int outX0 = Math.Clamp(b.X - (int)(b.Width * 0.25), 1, w - 2);
                int outY0 = Math.Clamp(b.Y - (int)(b.Height * 0.25), 1, h - 2);
                int outX1 = Math.Clamp(b.X + b.Width + (int)(b.Width * 0.25), outX0 + 2, w - 1);
                int outY1 = Math.Clamp(b.Y + b.Height + (int)(b.Height * 0.25), outY0 + 2, h - 1);

                double inSum = 0, ringSum = 0;
                int inCnt = 0, ringCnt = 0;

                for (int y = outY0; y < outY1; y++)
                {
                    for (int x = outX0; x < outX1; x++)
                    {
                        int c = LumaAt(bgra, stride, x, y);
                        int res = Math.Abs(4 * c - LumaAt(bgra, stride, x - 1, y) - LumaAt(bgra, stride, x + 1, y)
                                             - LumaAt(bgra, stride, x, y - 1) - LumaAt(bgra, stride, x, y + 1));

                        if (x >= inX0 && x < inX1 && y >= inY0 && y < inY1)
                        {
                            inSum += res;
                            inCnt++;
                        }
                        else if (x < b.X || x >= b.X + b.Width || y < b.Y || y >= b.Y + b.Height)
                        {
                            ringSum += res;
                            ringCnt++;
                        }
                    }
                }

                if (inCnt < 64 || ringCnt < 64) continue;
                double inMean = inSum / inCnt;
                double ringMean = ringSum / ringCnt;
                if (inMean < 1.0 && ringMean < 1.0) continue;

                double ratio = inMean / Math.Max(0.5, ringMean);
                double mismatch = Math.Max(ratio, 1.0 / Math.Max(0.25, ratio));
                if (mismatch > maxMismatch) maxMismatch = mismatch;

                if ((ratio < 0.38 && ringMean >= 3.5) || (ratio > 2.65 && inMean >= 4.0))
                {
                    findings.Add(new AiManipulationFinding(sf.TimestampSec, LanguageManager.Pick("얼굴 경계 분석", "Face edge"), LanguageManager.Pick("주의", "Caution"), 20,
                        LanguageManager.Pick($"얼굴 내부와 배경 경계 간 노이즈 편차 검출 (내부/배경 비 {ratio:0.00}x)", $"Noise differs between the face and its background edge (inside/background {ratio:0.00}x)")));
                    return (maxMismatch, findings);
                }
            }
        }

        return (maxMismatch, findings);
    }

    private static int LumaAt(byte[] bgra, int stride, int x, int y)
    {
        int i = y * stride + x * 4;
        return (bgra[i + 2] * 77 + bgra[i + 1] * 150 + bgra[i] * 29) >> 8;
    }
}
