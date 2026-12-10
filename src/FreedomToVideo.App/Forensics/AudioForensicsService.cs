using FreedomToVideo.Services;
using System.Diagnostics;
using System.Numerics;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Extracts collision shock impulses, horn tonal harmonics (350-650 Hz),
/// tire skid energy (1-3 kHz), and relay click hints from 16 kHz mono PCM windows.
/// </summary>
public static class AudioForensicsService
{
    private const int FftSize = 512;
    private static readonly double[] Hann512 = CreateHannWindow(FftSize);

    private static double[] CreateHannWindow(int size)
    {
        double[] win = new double[size];
        for (int i = 0; i < size; i++)
            win[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (size - 1)));
        return win;
    }

    public static Task<AudioAnalysisResult> AnalyzePcmAsync(
        float[] pcm,
        int sampleRate = 16000,
        double startSec = 0.0,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            if (pcm is null || pcm.Length < sampleRate / 10)
            {
                sw.Stop();
                return new AudioAnalysisResult
                {
                    SampleRate = sampleRate,
                    StartSec = startSec,
                    DurationSec = 0,
                    ProcessingMs = sw.Elapsed.TotalMilliseconds,
                    Summary = LanguageManager.Pick("분석할 오디오 트랙이 없거나 길이가 너무 짧습니다.", "There is no audio track, or it is too short to analyze.")
                };
            }

            const int fftSize = 512; // 32 ms @ 16 kHz -> df = 31.25 Hz
            const int hop = 320;     // 20 ms hop (50 frames/sec)
            int frameCount = Math.Max(1, (pcm.Length - fftSize) / hop + 1);

            var envTimes = new List<double>(frameCount);
            var rmsList = new List<double>(frameCount);
            var lowBand = new double[frameCount];   // 40 - 300 Hz (impact / crash)
            var hornBand = new double[frameCount];  // 350 - 650 Hz (vehicle horn)
            var skidBand = new double[frameCount];  // 1000 - 3000 Hz (tire screech)

            var fftBuf = new Complex[fftSize];
            double df = sampleRate / (double)fftSize;

            for (int f = 0; f < frameCount; f++)
            {
                ct.ThrowIfCancellationRequested();
                int offset = f * hop;
                double sumSq = 0;

                for (int i = 0; i < fftSize; i++)
                {
                    float s = (offset + i < pcm.Length) ? pcm[offset + i] : 0f;
                    sumSq += s * s;
                    fftBuf[i] = new Complex(s * Hann512[i], 0);
                }

                double rms = Math.Sqrt(sumSq / fftSize);
                envTimes.Add(startSec + offset / (double)sampleRate);
                rmsList.Add(rms);

                ForensicMathAndImage.Fft1D(fftBuf, inverse: false);

                double pLow = 0, pHorn = 0, pSkid = 0;
                for (int k = 1; k < fftSize / 2; k++)
                {
                    double freq = k * df;
                    double mag2 = fftBuf[k].Real * fftBuf[k].Real + fftBuf[k].Imaginary * fftBuf[k].Imaginary;
                    if (freq >= 40 && freq <= 300) pLow += mag2;
                    else if (freq >= 350 && freq <= 650) pHorn += mag2;
                    else if (freq >= 1000 && freq <= 3000) pSkid += mag2;
                }
                lowBand[f] = Math.Sqrt(pLow);
                hornBand[f] = Math.Sqrt(pHorn);
                skidBand[f] = Math.Sqrt(pSkid);
            }

            var peaks = new List<AudioPeakEvent>();
            CollectBandPeaks(envTimes, rmsList, lowBand, LanguageManager.Pick("충격음 의심", "Possible impact"), minSeparationSec: 0.45, thresholdSigma: 3.0, minAbs: 0.08, peaks);
            CollectBandPeaks(envTimes, rmsList, hornBand, LanguageManager.Pick("경적음 대역(350~650Hz)", "Horn band (350–650 Hz)"), minSeparationSec: 0.55, thresholdSigma: 3.2, minAbs: 0.10, peaks);
            CollectBandPeaks(envTimes, rmsList, skidBand, LanguageManager.Pick("타이어 마찰 대역(1~3kHz)", "Tire skid band (1–3 kHz)"), minSeparationSec: 0.55, thresholdSigma: 3.4, minAbs: 0.12, peaks);

            peaks = peaks.OrderBy(p => p.TimestampSec).Take(24).ToList();
            sw.Stop();

            double dur = pcm.Length / (double)sampleRate;
            string summary = peaks.Count > 0
                ? LanguageManager.Pick($"오디오 {dur:0.1}초 분석 완료 · 특이 음향 피크 {peaks.Count}건 검출", $"Analyzed {dur:0.1}s of audio · {peaks.Count} notable peak(s)")
                : LanguageManager.Pick($"오디오 {dur:0.1}초 분석 완료 · 두드러진 충격·경적 피크 없음", $"Analyzed {dur:0.1}s of audio · no notable impact or horn peaks");

            return new AudioAnalysisResult
            {
                SampleRate = sampleRate,
                StartSec = startSec,
                DurationSec = dur,
                EnvelopeTimesSec = envTimes,
                RmsEnvelope = rmsList,
                Peaks = peaks,
                ProcessingMs = sw.Elapsed.TotalMilliseconds,
                Summary = summary
            };
        }, ct);
    }

    private static void CollectBandPeaks(
        IReadOnlyList<double> times,
        IReadOnlyList<double> rms,
        double[] band,
        string label,
        double minSeparationSec,
        double thresholdSigma,
        double minAbs,
        List<AudioPeakEvent> output)
    {
        if (band.Length < 4) return;
        double[] sorted = (double[])band.Clone();
        Array.Sort(sorted);
        double median = sorted[sorted.Length / 2];

        double madSum = 0;
        for (int i = 0; i < sorted.Length; i++) madSum += Math.Abs(sorted[i] - median);
        double mad = madSum / sorted.Length;
        double scale = Math.Max(1e-4, mad * 1.4826);
        double ratioGate = median > 0.005 ? median * 2.2 : 0.0;
        double threshold = Math.Max(minAbs, Math.Max(median + thresholdSigma * scale, ratioGate));

        double lastPeakSec = double.NegativeInfinity;
        for (int i = 1; i < band.Length - 1; i++)
        {
            if (band[i] >= threshold && band[i] >= band[i - 1] && band[i] >= band[i + 1])
            {
                double ts = times[i];
                if (ts - lastPeakSec < minSeparationSec) continue;
                lastPeakSec = ts;

                double db = 20.0 * Math.Log10(Math.Max(1e-5, rms[i]));
                output.Add(new AudioPeakEvent(ts, label, db, LanguageManager.Pick($"대역 에너지 {band[i]:0.00} (RMS {db:0.0} dBFS)", $"Band energy {band[i]:0.00} (RMS {db:0.0} dBFS)")));
            }
        }
    }
}
