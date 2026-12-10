using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Video temporal authenticity &amp; integrity diagnostics:
/// 1) Streaming ffprobe CSV packet-level PTS/DTS discontinuity &amp; GOP cadence anomaly inspection
/// 2) Frame-to-frame SSIM/MAD duplicate frame &amp; splice jump inspection
/// </summary>
public static class TemporalForensicsService
{
    private const int MaxInspectedPackets = 180_000;

    public static async Task<TemporalForensicsResult> AnalyzeAsync(
        string videoPath,
        IReadOnlyList<SampledVideoFrame>? sampledFrames = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            throw new FileNotFoundException("Video file not found.", videoPath);

        string? ffprobe = AppPaths.FindFfprobe();
        if (ffprobe is null)
            throw new FileNotFoundException("ffprobe.exe not found.");

        var sw = Stopwatch.StartNew();
        var (ptsList, dtsList, keyIndices, truncated) = await ReadPacketCadenceCsvAsync(ffprobe, videoPath, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var findings = new List<TemporalAnomalyFinding>();

            int ptsDiscontinuities = 0;
            int gopAnomalies = 0;
            double expectedIntervalMs = 33.33;
            double medianGop = 0;
            double inspectedDurationSec = 0;

            // Check DTS (decode order) monotonicity separately so valid B-frame reordering never triggers false reversals.
            if (dtsList.Count >= 4)
            {
                for (int i = 1; i < dtsList.Count; i++)
                {
                    double ddts = dtsList[i] - dtsList[i - 1];
                    if (ddts < -0.002)
                    {
                        ptsDiscontinuities++;
                        if (findings.Count < 80)
                            findings.Add(new TemporalAnomalyFinding(dtsList[i], LanguageManager.Pick("DTS 역전", "DTS reversal"), LanguageManager.Pick("주의", "Caution"), LanguageManager.Pick($"디코딩 타임스탬프 역행 ({ddts * 1000:0.0} ms)", $"Decode timestamp went backward ({ddts * 1000:0.0} ms)")));
                    }
                }
            }

            if (ptsList.Count >= 4)
            {
                // Sort presentation timestamps into display order so B-frame reorder deltas are excluded.
                double[] displayPts = ptsList.ToArray();
                Array.Sort(displayPts);
                inspectedDurationSec = Math.Max(0, displayPts[^1] - displayPts[0]);

                var posDeltas = new List<double>(Math.Min(4096, displayPts.Length - 1));
                for (int i = 1; i < displayPts.Length && posDeltas.Count < 4096; i++)
                {
                    double dt = displayPts[i] - displayPts[i - 1];
                    if (dt > 0.0005 && dt < 2.0) posDeltas.Add(dt);
                }

                posDeltas.Sort();
                double medianDt = posDeltas.Count > 0 ? posDeltas[posDeltas.Count / 2] : 1.0 / 30.0;
                expectedIntervalMs = medianDt * 1000.0;

                for (int i = 1; i < displayPts.Length; i++)
                {
                    double dt = displayPts[i] - displayPts[i - 1];
                    if (dt > medianDt * 1.85 && medianDt > 0.002)
                    {
                        ptsDiscontinuities++;
                        double missingApprox = Math.Max(1, Math.Round(dt / medianDt) - 1);
                        if (findings.Count < 80)
                        {
                            findings.Add(new TemporalAnomalyFinding(displayPts[i], LanguageManager.Pick("프레임/시간 공백", "Frame/time gap"), LanguageManager.Pick("주의", "Caution"),
                                LanguageManager.Pick($"표시 간격({expectedIntervalMs:0.0} ms) 대비 {dt * 1000:0.0} ms 공백 (약 {missingApprox:0}프레임 누락 의심)", $"{dt * 1000:0.0} ms gap vs. {expectedIntervalMs:0.0} ms interval (about {missingApprox:0} frames may be missing)")));
                        }
                    }
                }
            }

            if (keyIndices.Count >= 4)
            {
                var gops = new int[keyIndices.Count - 1];
                for (int i = 1; i < keyIndices.Count; i++)
                    gops[i - 1] = keyIndices[i] - keyIndices[i - 1];

                var sortedGops = (int[])gops.Clone();
                Array.Sort(sortedGops);
                medianGop = sortedGops[sortedGops.Length / 2];
                for (int i = 0; i < gops.Length; i++)
                {
                    if (medianGop >= 4 && Math.Abs(gops[i] - medianGop) > Math.Max(3, medianGop * 0.45))
                    {
                        gopAnomalies++;
                        if (findings.Count < 80)
                        {
                            double ts = keyIndices[i] < ptsList.Count ? ptsList[keyIndices[i]] : 0;
                            findings.Add(new TemporalAnomalyFinding(ts, LanguageManager.Pick("GOP 구조 이상", "Irregular GOP"), LanguageManager.Pick("참고", "Note"),
                                LanguageManager.Pick($"기준 키프레임 주기({medianGop:0}F)와 상이한 간격({gops[i]}F) — 구간 편집·재압축 가능성", $"Key-frame interval {gops[i]}F differs from the usual {medianGop:0}F — possible cut or re-compression")));
                        }
                    }
                }
            }

            // Optional SSIM / MAD check across sampled frames using a single rented frame buffer
            int dupCount = 0;
            int cutCount = 0;
            bool ssimPerformed = false;
            if (sampledFrames is { Count: >= 2 })
            {
                ssimPerformed = true;
                byte[]? scratch = null;
                try
                {
                    byte[] prev = DownsampleLuma64(sampledFrames[0].Bitmap, ref scratch);
                    for (int i = 1; i < sampledFrames.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        byte[] cur = DownsampleLuma64(sampledFrames[i].Bitmap, ref scratch);
                        double ssim = ComputeSsim(prev, cur);
                        double mad = ComputeMad(prev, cur);
                        double ts = sampledFrames[i].TimestampSec;

                        if (ssim > 0.9994 && mad < 0.35)
                        {
                            dupCount++;
                            findings.Add(new TemporalAnomalyFinding(ts, LanguageManager.Pick("정지/복제 프레임", "Frozen/duplicate frame"), LanguageManager.Pick("참고", "Note"),
                                LanguageManager.Pick($"직전 프레임과 거의 동일 (SSIM={ssim:0.0000}, MAD={mad:0.00})", $"Almost identical to the previous frame (SSIM={ssim:0.0000}, MAD={mad:0.00})")));
                        }
                        else if (ssim < 0.38 && mad > 35.0)
                        {
                            cutCount++;
                            findings.Add(new TemporalAnomalyFinding(ts, LanguageManager.Pick("급격한 장면 점프", "Sudden scene jump"), LanguageManager.Pick("주의", "Caution"),
                                LanguageManager.Pick($"프레임 간 구조 급변 (SSIM={ssim:0.000}, MAD={mad:0.0})", $"Sudden structural change between frames (SSIM={ssim:0.000}, MAD={mad:0.0})")));
                        }
                        prev = cur;
                    }
                }
                finally
                {
                    if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch);
                }
            }

            sw.Stop();
            findings = findings.OrderBy(f => f.TimestampSec).Take(80).ToList();
            string truncNote = truncated ? LanguageManager.Pick($" (앞부분 {ptsList.Count:N0}패킷·약 {inspectedDurationSec:0.0}s까지 상한/시간 제한으로 점검)", $" (checked the first {ptsList.Count:N0} packets, about {inspectedDurationSec:0.0}s, due to limits)") : string.Empty;
            string ssimNote = ssimPerformed ? "" : LanguageManager.Pick(" · 프레임 유사도(SSIM) 미수행(구간 프레임 미추출)", " · frame similarity (SSIM) not run (no range frames)");
            string summary = findings.Count == 0
                ? LanguageManager.Pick($"총 {ptsList.Count:N0}개 패킷 점검 완료{truncNote} · DTS/표시PTS 공백·GOP 이상 없음{ssimNote}", $"Checked {ptsList.Count:N0} packets{truncNote} · no DTS/PTS gaps or GOP anomalies{ssimNote}")
                : LanguageManager.Pick($"총 {ptsList.Count:N0}개 패킷 점검{truncNote} · 특이사항 {findings.Count}건 (공백/역전 {ptsDiscontinuities}, GOP {gopAnomalies}, 복제 {dupCount}, 급변 {cutCount}){ssimNote}", $"Checked {ptsList.Count:N0} packets{truncNote} · {findings.Count} finding(s) (gaps/reversals {ptsDiscontinuities}, GOP {gopAnomalies}, duplicates {dupCount}, jumps {cutCount}){ssimNote}");

            return new TemporalForensicsResult
            {
                TotalVideoPackets = ptsList.Count,
                ExpectedFrameIntervalMs = expectedIntervalMs,
                MedianGopFrames = medianGop,
                PtsDiscontinuityCount = ptsDiscontinuities,
                GopAnomalyCount = gopAnomalies,
                DuplicateFrameCount = dupCount,
                CutJumpCount = cutCount,
                IsTruncatedByLimit = truncated,
                SsimCheckPerformed = ssimPerformed,
                InspectedDurationSec = inspectedDurationSec,
                Findings = findings,
                ProcessingMs = sw.Elapsed.TotalMilliseconds,
                Summary = summary
            };
        }, ct);
    }

    private static async Task<(List<double> Pts, List<double> Dts, List<int> KeyIndices, bool Truncated)> ReadPacketCadenceCsvAsync(
        string ffprobe,
        string videoPath,
        CancellationToken ct)
    {
        var ptsList = new List<double>(1024);
        var dtsList = new List<double>(1024);
        var keyIndices = new List<int>(64);
        bool truncated = false;

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string safeInput = AppPaths.ToSafeLocalFileInput(videoPath);
        foreach (string a in new[]
                 {
                     "-v", "error",
                     "-protocol_whitelist", "file,pipe",
                     "-select_streams", "v:0",
                     "-show_entries", "packet=pts_time,dts_time,flags",
                     "-of", "csv=p=0",
                     "-i", safeInput
                 })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffprobe.");
        Task errDrain = Task.Run(async () =>
        {
            try { while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } } catch { /* ignore */ }
        }, CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        });

        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false)) is not null)
            {
                if (ptsList.Count >= MaxInspectedPackets)
                {
                    truncated = true;
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                    break;
                }

                ReadOnlySpan<char> span = line.AsSpan().Trim();
                if (span.IsEmpty) continue;

                int c1 = span.IndexOf(',');
                if (c1 < 0) continue;
                int c2Rel = span[(c1 + 1)..].IndexOf(',');
                ReadOnlySpan<char> ptsTok = span[..c1].Trim();
                ReadOnlySpan<char> dtsTok = c2Rel >= 0 ? span.Slice(c1 + 1, c2Rel).Trim() : span[(c1 + 1)..].Trim();
                ReadOnlySpan<char> flagsTok = c2Rel >= 0 ? span[(c1 + 1 + c2Rel + 1)..].Trim() : ReadOnlySpan<char>.Empty;

                bool hasPts = double.TryParse(ptsTok, NumberStyles.Float, CultureInfo.InvariantCulture, out double pts);
                bool hasDts = double.TryParse(dtsTok, NumberStyles.Float, CultureInfo.InvariantCulture, out double dts);
                if (!hasPts && !hasDts) continue;
                if (!hasPts) pts = dts;
                if (!hasDts) dts = pts;

                if (!double.IsNaN(pts))
                {
                    if (flagsTok.Contains('K'))
                        keyIndices.Add(ptsList.Count);
                    ptsList.Add(pts);
                    dtsList.Add(dts);
                }
            }

            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            truncated = true;
        }
        finally
        {
            try { await errDrain.ConfigureAwait(false); } catch { /* ignore */ }
        }

        return (ptsList, dtsList, keyIndices, truncated);
    }

    private static byte[] DownsampleLuma64(BitmapSource bmp, ref byte[]? pooledScratch)
    {
        BitmapSource frozen = ForensicMathAndImage.EnsureFrozenBgra32Sync(bmp);
        int w = frozen.PixelWidth;
        int h = frozen.PixelHeight;
        int stride = w * 4;
        int needed = stride * h;
        if (pooledScratch is null || pooledScratch.Length < needed)
        {
            if (pooledScratch is not null) ArrayPool<byte>.Shared.Return(pooledScratch);
            pooledScratch = ArrayPool<byte>.Shared.Rent(needed);
        }
        frozen.CopyPixels(pooledScratch, stride, 0);

        const int dw = 64, dh = 36;
        byte[] res = new byte[dw * dh];
        for (int y = 0; y < dh; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5) * h / dh), 0, h - 1);
            int row = sy * stride;
            for (int x = 0; x < dw; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5) * w / dw), 0, w - 1);
                int i = row + sx * 4;
                res[y * dw + x] = (byte)((pooledScratch[i + 2] * 77 + pooledScratch[i + 1] * 150 + pooledScratch[i] * 29) >> 8);
            }
        }
        return res;
    }

    private static double ComputeMad(byte[] a, byte[] b)
    {
        long sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / (double)a.Length;
    }

    private static double ComputeSsim(byte[] a, byte[] b)
    {
        int n = a.Length;
        double muX = 0, muY = 0;
        for (int i = 0; i < n; i++) { muX += a[i]; muY += b[i]; }
        muX /= n;
        muY /= n;

        double varX = 0, varY = 0, covXY = 0;
        for (int i = 0; i < n; i++)
        {
            double dx = a[i] - muX;
            double dy = b[i] - muY;
            varX += dx * dx;
            varY += dy * dy;
            covXY += dx * dy;
        }
        varX /= n;
        varY /= n;
        covXY /= n;

        const double c1 = 6.5025;   // (0.01 * 255)^2
        const double c2 = 58.5225;  // (0.03 * 255)^2
        double num = (2 * muX * muY + c1) * (2 * covXY + c2);
        double den = (muX * muX + muY * muY + c1) * (varX + varY + c2);
        return den > 1e-6 ? num / den : 1.0;
    }
}
