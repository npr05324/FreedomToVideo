using System.Diagnostics;
using System.Globalization;
using System.IO;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>Where a speed value came from.</summary>
public enum SpeedSource
{
    /// <summary>Speed the dashcam burned into the picture (GPS).</summary>
    Osd,
    /// <summary>Dashed lane-line period with the dash cycle length picked by the ground-motion estimate.</summary>
    LaneDash,
    /// <summary>Ground motion only (perspective + assumed lens field of view): about ±25%, display only.</summary>
    Rough
}

/// <summary>
/// Estimates the recording car's speed from lane lines when the video shows no speed:
/// <list type="number">
/// <item>Lane lines are found from a running average of bright thin markings in the lower part of the frame
/// (a dashed line averages to its paint fraction, so both dashed and solid lines show up).</item>
/// <item>Ground motion: with a flat road the lane width in pixels is proportional to 1/distance, so the lane
/// markings' shift in "1 / lane width" space between frames gives speed = f · laneWidth · d(1/W)/dt. The focal
/// length f comes from an assumed dashcam field of view, so this is only good to about ±25%.</item>
/// <item>Dash period: at a fixed image row a dashed line alternates paint/gap once per dash cycle, so
/// speed = cycle length / period, which is exact once the cycle length is known. Korean dashed lane lines use
/// standard cycles (expressway 8 m paint + 12 m gap = 20 m; ordinary roads commonly 3 m + 5 m = 8 m); the
/// cycle whose speed agrees with the ground-motion estimate is chosen. Without agreement the rough value is kept
/// and marked <see cref="SpeedSource.Rough"/>.</item>
/// </list>
/// Assumes real-time footage: time-lapse or sped-up clips give proportionally higher speeds.
/// </summary>
public static class LaneSpeedEstimator
{
    private const int W = 480;
    private const double RoiTop = 0.50, RoiBottom = 0.88;
    private const double LaneWidthM = 3.4;
    private const double DefaultHfovDeg = 120;
    private const double MaxKmh = 200;

    public static async Task<IReadOnlyList<SpeedSample>> EstimateAsync(
        string videoPath,
        int streamOrdinal,
        int sourceWidth,
        int sourceHeight,
        double sourceFps,
        double durationSec,
        double hfovDeg = 0,
        Func<double, int>? roadHint = null,
        Func<double, bool?>? isMoving = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg executable not found.");
        double fps = sourceFps is > 1 and <= 31 ? sourceFps : 30;
        double aspect = sourceWidth > 0 && sourceHeight > 0 ? sourceHeight / (double)sourceWidth : 9.0 / 16.0;
        int rows = Math.Max(40, (int)Math.Round(W * aspect * (RoiBottom - RoiTop))) & ~1;
        double f = W / 2.0 / Math.Tan((hfovDeg > 30 ? hfovDeg : DefaultHfovDeg) * Math.PI / 360);

        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string crop = $"crop=iw:trunc(ih*{(RoiBottom - RoiTop).ToString("0.###", CultureInfo.InvariantCulture)}/2)*2:0:" +
                      $"trunc(ih*{RoiTop.ToString("0.###", CultureInfo.InvariantCulture)})";
        foreach (string a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe",
                     "-i", AppPaths.ToSafeLocalFileInput(videoPath),
                     "-map", $"0:v:{streamOrdinal}", "-an", "-sn",
                     "-vf", $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},{crop},scale={W}:{rows}:flags=area,format=gray",
                     "-f", "rawvideo", "pipe:1"
                 })
            psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.ErrorDataReceived += (_, _) => { };
        if (!proc.Start()) throw new InvalidOperationException("ffmpeg could not be started.");
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* ignore */ }
        proc.BeginErrorReadLine();

        var state = new State(rows, f, fps);
        try
        {
            byte[] buf = new byte[W * rows];
            Stream stdout = proc.StandardOutput.BaseStream;
            int index = 0;
            while (await ReadExactAsync(stdout, buf, ct).ConfigureAwait(false))
            {
                state.Process(buf, index / fps);
                index++;
                if (index % 60 == 0) progress?.Report(Math.Clamp(index / fps / Math.Max(1, durationSec), 0, 1));
            }
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        }
        IReadOnlyList<SpeedSample> result = state.Summarize(roadHint, isMoving);
        DebugTrace?.Invoke(state.Diag + " | " + state.DiagSummary);
        return result;
    }

    /// <summary>Test hook: per-clip diagnostics.</summary>
    internal static Action<string>? DebugTrace;
    /// <summary>Test hook: folder for PGM dumps of the analysed strip and the lane map every 10 s.</summary>
    internal static string? DebugDumpDir;
    /// <summary>Dash cycle lengths (m) to choose from. Korea: 8 m ordinary roads, 20 m expressways. Tests may
    /// override (US: 10 ft + 30 ft = 12.19 m).</summary>
    internal static double[] DashCycles = { 8, 20 };

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>Per-clip state; public members are only for the test runner.</summary>
    internal sealed class State
    {
        private readonly int _rows;
        private readonly double _f;
        private readonly double _fps;
        private readonly float[] _avg;          // running average of the marking mask
        private readonly byte[] _mask;
        private readonly int[] _prefix = new int[W + 1];
        private int _frames;

        /// <summary>A straight line in the strip: x = A + B * row.</summary>
        private readonly record struct Line(double A, double B, int Inliers)
        {
            public double X(double row) => A + B * row;
        }

        private List<Line> _lines = new();
        private Snapshot? _prev;

        /// <summary>One frame's ruler (lane width per row, linear) and dashed-line profile.</summary>
        private sealed record Snapshot(double Wa, double Wb, double[] P)
        {
            public double At(double u, int rows)
            {
                double row = (1 / u - Wa) / Wb;   // solve W(row) = 1/u
                int ri = (int)Math.Round(row);
                return ri < 0 || ri >= rows ? double.NaN : P[ri];
            }
        }

        private static double Pearson(double[] a, double[] b, int shift, int n)
        {
            double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0; int c = 0;
            for (int i = 0; i < n; i++)
            {
                double x = a[i], y = b[i + shift];
                if (double.IsNaN(x) || double.IsNaN(y)) continue;
                sa += x; sb += y; saa += x * x; sbb += y * y; sab += x * y; c++;
            }
            if (c < n / 2) return double.NegativeInfinity;
            double cov = sab - sa * sb / c, va = saa - sa * sa / c, vb = sbb - sb * sb / c;
            return va < 1e-6 || vb < 1e-6 ? double.NegativeInfinity : cov / Math.Sqrt(va * vb);
        }

        // rising edges per channel (dashed-line slot * 3 + row index)
        private readonly bool[] _prevOn = new bool[6];
        private readonly List<double>[] _edges = Enumerable.Range(0, 6).Select(_ => new List<double>()).ToArray();
        private readonly List<(double T, double Mps)> _flow = new();
        private int _withLines, _dashFrames, _rulerFrames;
        public string Diag => $"frames={_frames} lines={_withLines} dash={_dashFrames} ruler={_rulerFrames} flows={_flow.Count} " +
                              $"edges={string.Join("/", _edges.Select(e => e.Count))} lastLines={_lines.Count}";

        public State(int rows, double f, double fps)
        {
            _rows = rows; _f = f; _fps = fps;
            _avg = new float[W * rows];
            _mask = new byte[W * rows];
        }

        public void Process(byte[] g, double t)
        {
            BuildMask(g);
            if (DebugDumpDir is not null && _frames % (int)(_fps * 10) == (int)(_fps * 5))
            {
                var hdr = System.Text.Encoding.ASCII.GetBytes($"P5 {W} {_rows * 2} 255\n");
                var img = new byte[W * _rows * 2];
                Array.Copy(g, img, W * _rows);
                for (int i = 0; i < _avg.Length; i++) img[W * _rows + i] = (byte)Math.Clamp(_avg[i] * 400, 0, 255);
                foreach (Line ln in _lines)
                    for (int y = 0; y < _rows; y++)
                    {
                        int x = (int)Math.Round(ln.X(y));
                        if (x >= 0 && x < W) img[W * _rows + y * W + x] = 128;
                    }
                File.WriteAllBytes(Path.Combine(DebugDumpDir, $"lane_{t:000}.pgm"), hdr.Concat(img).ToArray());
            }
            float alpha = (float)Math.Clamp(1.0 / (0.8 * _fps), 0.02, 0.2);
            for (int i = 0; i < _avg.Length; i++) _avg[i] += alpha * (_mask[i] - _avg[i]);
            _frames++;
            if (_frames < _fps * 0.6) return;   // let the line map settle

            if (_frames % 6 == 0 || _lines.Count == 0) _lines = DetectLines();
            if (_lines.Count == 0) { _prev = null; return; }
            _withLines++;

            // Dashed lines: the running average along them is their paint fraction (solid lines sit near 1).
            var dashed = _lines
                .Select(ln => (Line: ln, Frac: AvgAlong(ln)))
                .Where(d => d.Frac is > 0.12 and < 0.7)
                .OrderByDescending(d => d.Line.Inliers).Take(2)
                .OrderBy(d => d.Line.X(_rows - 1))
                .Select(d => (d.Line, P: Profile(d.Line)))
                .ToList();
            if (dashed.Count == 0) { _prev = null; return; }
            _dashFrames++;

            // dash period at three fixed rows of each dashed line
            for (int s = 0; s < dashed.Count; s++)
            {
                double[] p = dashed[s].P;
                for (int k = 0; k < 3; k++)
                {
                    int row = Math.Clamp((int)(_rows * (0.35 + 0.25 * k)), 1, _rows - 2);
                    if (double.IsNaN(p[row])) continue;
                    bool on = (p[row] > 0 ? 1 : 0) + (p[row - 1] > 0 ? 1 : 0) + (p[row + 1] > 0 ? 1 : 0) >= 2;
                    int ch = s * 3 + k;
                    if (on && !_prevOn[ch]) _edges[ch].Add(t);
                    _prevOn[ch] = on;
                }
            }

            // Ruler: the nearest other line converging with the main dashed line is one lane width away.
            Line d0 = dashed.MaxBy(d => d.Line.Inliers).Line;
            double[] p0 = dashed.First(d => d.Line == d0).P;
            (double Wa, double Wb)? ruler = null;
            double bestGap = double.MaxValue;
            foreach (Line o in _lines)
            {
                if (o == d0) continue;
                double wb0 = o.X(_rows - 1) - d0.X(_rows - 1), wt0 = o.X(0) - d0.X(0);
                double sgn = Math.Sign(wb0);
                double wBot = Math.Abs(wb0), wTop = sgn * wt0;
                if (wBot < W * 0.12 || wTop <= 2 || wTop >= wBot) continue;
                // where the two lines meet (vanishing row) must lie above the strip, not absurdly far
                double slope = (wBot - wTop) / (_rows - 1);
                double vRow = -wTop / slope;
                if (vRow < -4 * _rows) continue;
                if (wBot < bestGap) { bestGap = wBot; ruler = (wTop, slope); }
            }
            if (ruler is not { } rl) { _prev = null; return; }
            _rulerFrames++;

            double wT = rl.Wa, wB = rl.Wa + rl.Wb * (_rows - 1);
            double u0 = 1 / wB, u1 = 1 / Math.Max(wT, wB * 0.07);
            const int n = 400;
            var cur = new Snapshot(rl.Wa, rl.Wb, p0);
            if (_prev is { } prev)
            {
                // Both frames sampled on the same 1/W grid (each through its own ruler).
                var a = new double[n];
                double du = (u1 - u0) / (n - 1);
                double maxShiftU = MaxKmh / 3.6 / _fps / (_f * LaneWidthM);
                int maxS = Math.Min(n / 3, (int)Math.Ceiling(maxShiftU / du) + 1);
                var bExt = new double[n + maxS];
                for (int i = 0; i < n; i++) a[i] = cur.At(u0 + du * i, _rows);
                for (int i = 0; i < n + maxS; i++) bExt[i] = prev.At(u0 + du * i, _rows);
                double best = double.NegativeInfinity; int bestS = -1;
                var scores = new double[maxS + 1];
                for (int sft = 0; sft <= maxS; sft++)
                {
                    // current(u) ≈ previous(u + Δ): features come closer (smaller u) as the car moves on.
                    // Mean-removed (Pearson) correlation: a mostly-gap profile must not match everywhere.
                    scores[sft] = Pearson(a, bExt, sft, n);
                    if (scores[sft] > best) { best = scores[sft]; bestS = sft; }
                }
                // A clear peak: high correlation and a real local maximum. Peaks at the search limit are aliasing.
                bool interior = bestS == 0 ? scores.Length > 1 && scores[1] < best : bestS < maxS;
                if (bestS >= 0 && best > 0.6 && interior)
                {
                    double sub = bestS;
                    if (bestS > 0 && bestS < maxS && double.IsFinite(scores[bestS - 1]) && double.IsFinite(scores[bestS + 1]))
                    {
                        double pa = scores[bestS - 1], pb = scores[bestS], pc = scores[bestS + 1];
                        double den = pa - 2 * pb + pc;
                        if (Math.Abs(den) > 1e-9) sub += Math.Clamp(0.5 * (pa - pc) / den, -0.5, 0.5);
                    }
                    _flow.Add((t, _f * LaneWidthM * sub * du * _fps));
                }
            }
            _prev = cur;
        }

        private double AvgAlong(Line ln)
        {
            double s = 0; int c = 0;
            for (int y = 0; y < _rows; y++)
            {
                int x = (int)Math.Round(ln.X(y));
                if (x < 1 || x >= W - 1) continue;
                int o = y * W + x;
                s += Math.Max(_avg[o], Math.Max(_avg[o - 1], _avg[o + 1])); c++;
            }
            return c > _rows / 3 ? s / c : 0;
        }

        /// <summary>1 where the line is painted in this frame, 0 where not, NaN outside the image.</summary>
        private double[] Profile(Line ln)
        {
            var p = new double[_rows];
            for (int y = 0; y < _rows; y++)
            {
                int x = (int)Math.Round(ln.X(y));
                if (x < 2 || x >= W - 2) { p[y] = double.NaN; continue; }
                int h = 1 + (int)(y * 3.0 / _rows);   // lines get wider toward the bottom
                int on = 0, tot = 0;
                for (int xx = Math.Max(0, x - h); xx <= Math.Min(W - 1, x + h); xx++, tot++) on += _mask[y * W + xx];
                p[y] = on * 4 >= tot ? 1 : 0;
            }
            return p;
        }

        /// <summary>Up to four straight lines in the running marking map (RANSAC on per-row peaks).</summary>
        private List<Line> DetectLines()
        {
            var pts = new List<(int Y, int X)>();
            for (int y = 0; y < _rows; y++)
            {
                int o = y * W, cnt = 0;
                for (int x = 2; x < W - 2 && cnt < 12; x++)
                {
                    float a = _avg[o + x];
                    if (a >= 0.15f && a >= _avg[o + x - 1] && a > _avg[o + x + 1]) { pts.Add((y, x)); cnt++; }
                }
            }
            var rng = new Random(_frames);
            var lines = new List<Line>();
            int minInl = (int)(_rows * 0.3);
            for (int li = 0; li < 5 && pts.Count >= minInl; li++)
            {
                int bestCnt = 0; double ba = 0, bb = 0;
                for (int it = 0; it < 250; it++)
                {
                    var p = pts[rng.Next(pts.Count)];
                    var q = pts[rng.Next(pts.Count)];
                    if (Math.Abs(p.Y - q.Y) < _rows / 4) continue;
                    double b = (q.X - p.X) / (double)(q.Y - p.Y);
                    if (Math.Abs(b) > 6) continue;       // nearly horizontal: hood edges, shadows
                    double a = p.X - b * p.Y;
                    int c = 0;
                    foreach (var r in pts) if (Math.Abs(r.X - (a + b * r.Y)) <= 2) c++;
                    if (c > bestCnt) { bestCnt = c; ba = a; bb = b; }
                }
                if (bestCnt < minInl) break;
                var inl = pts.Where(r => Math.Abs(r.X - (ba + bb * r.Y)) <= 2.5).ToList();
                int span = inl.Max(r => r.Y) - inl.Min(r => r.Y);
                double sy = 0, sx = 0, syy = 0, sxy = 0; int n = inl.Count;
                foreach (var (y, x) in inl) { sy += y; sx += x; syy += (double)y * y; sxy += (double)y * x; }
                double den = n * syy - sy * sy;
                if (Math.Abs(den) > 1e-9)
                {
                    bb = (n * sxy - sy * sx) / den; ba = (sx - bb * sy) / n;
                }
                pts = pts.Where(r => Math.Abs(r.X - (ba + bb * r.Y)) > 3).ToList();
                if (span >= _rows * 0.4) lines.Add(new Line(ba, bb, n));
            }
            return lines;
        }

        private void BuildMask(byte[] g)
        {
            const int k = 14;
            for (int y = 0; y < _rows; y++)
            {
                int o = y * W;
                _prefix[0] = 0;
                for (int x = 0; x < W; x++) _prefix[x + 1] = _prefix[x] + g[o + x];
                for (int x = 0; x < W; x++)
                {
                    int x0 = Math.Max(0, x - k), x1 = Math.Min(W, x + k + 1);
                    double mean = (_prefix[x1] - _prefix[x0]) / (double)(x1 - x0);
                    int v = g[o + x];
                    _mask[o + x] = (byte)(v > mean + Math.Max(16, 0.22 * mean) ? 1 : 0);
                }
            }
        }

        /// <summary>
        /// Per-second speeds. <paramref name="hint"/> gives road-type evidence from the main scan at a time
        /// (+1 ordinary road: signals/crosswalks nearby, -1 expressway: limit sign of 90+, 0 none).
        /// </summary>
        public IReadOnlyList<SpeedSample> Summarize(Func<double, int>? hint = null, Func<double, bool?>? moving = null)
        {
            double end = _frames / _fps;
            var wins = new List<(double T, double? Flow, double? Period)>();
            for (double t = 1; t < end - 0.5; t += 1)
            {
                double w0 = t - 2, w1 = t + 2;
                var flows = _flow.Where(x => x.T >= w0 && x.T < w1).Select(x => x.Mps).OrderBy(v => v).ToList();
                double? vFlow = null;
                if (flows.Count >= (w1 - w0) * _fps * 0.25)
                {
                    double med = flows[flows.Count / 2];
                    // most matches must agree; scattered ones mean the profile locked on clutter
                    int agree = flows.Count(v => Math.Abs(v - med) <= Math.Max(1.0, med * 0.3));
                    if (agree * 2 >= flows.Count) vFlow = med;
                }

                // Period per channel from the span of its rising edges (averages out frame quantization);
                // channels must agree.
                var inWins = _edges.Select(e => e.Where(x => x >= w0 && x < w1).ToList()).ToList();
                var single = new List<double>();
                foreach (var inWin in inWins)
                    for (int i = 1; i < inWin.Count; i++) single.Add(inWin[i] - inWin[i - 1]);
                double? period = null;
                if (single.Count >= 4)
                {
                    single.Sort();
                    double med = single[single.Count / 2];
                    double mad = single.Select(p => Math.Abs(p - med)).OrderBy(v => v).ElementAt(single.Count / 2);
                    if (med > 0.05 && mad / med < 0.2)
                    {
                        // Per channel: span of its edges / number of whole cycles in it. Counting cycles with the
                        // median period keeps a missed (or doubled) edge from stretching the estimate.
                        double sumSpan = 0, sumCycles = 0;
                        foreach (var inWin in inWins)
                        {
                            if (inWin.Count < 2) continue;
                            double span = inWin[^1] - inWin[0];
                            double nCyc = Math.Round(span / med);
                            if (nCyc < 1 || Math.Abs(span / nCyc - med) / med > 0.25) continue;
                            sumSpan += span; sumCycles += nCyc;
                        }
                        if (sumCycles >= 2) period = sumSpan / sumCycles;
                    }
                }
                wins.Add((t, vFlow, period));
            }

            // For each window r = ln(dash speed with the shortest cycle / ground-motion speed); cycle L adds ln(L/L0).
            double[] cycles = DashCycles.OrderBy(c => c).ToArray();
            double l0 = cycles[0];
            var rs = wins.Where(w => w.Flow > 1.5 && w.Period is not null)
                .Select(w => (w.T, R: Math.Log(l0 / w.Period!.Value / w.Flow!.Value))).ToList();

            var cycle = new Dictionary<double, double>();   // window time -> chosen cycle (m)
            foreach (var w in wins)
            {
                if (w.Period is null) continue;
                var near = rs.Where(x => Math.Abs(x.T - w.T) <= 20).Select(x => x.R).OrderBy(v => v).ToList();
                int h = hint?.Invoke(w.T) ?? 0;
                double? L = null;
                if (near.Count >= 3)
                {
                    double m = near[near.Count / 2];
                    // distance of each candidate from agreement; hints favour the short (+1) or long (-1) cycle
                    var score = cycles.Select((c, idx) => (c, d: Math.Abs(m + Math.Log(c / l0))
                                                              - (h > 0 && idx == 0 ? 0.35 : 0)
                                                              - (h < 0 && idx == cycles.Length - 1 ? 0.35 : 0)))
                        .OrderBy(x => x.d).ToList();
                    bool clear = score.Count == 1 ? score[0].d < Math.Log(1.8) : score[1].d - score[0].d > 0.24;
                    double chosen = score[0].c;
                    double share = near.Count(v => cycles.MinBy(c => Math.Abs(v + Math.Log(c / l0))) == chosen) / (double)near.Count;
                    if (clear && (share >= 0.7 || h != 0)) L = chosen;
                }
                else if (h != 0 && cycles.Length > 1)
                    L = h > 0 ? cycles[0] : cycles[^1];
                if (L is double len && len / w.Period.Value * 3.6 <= MaxKmh) cycle[w.T] = len;
            }

            // Calibrate the ground-motion scale (field of view) on windows where the dash speed is known.
            var ks = wins.Where(w => cycle.ContainsKey(w.T) && w.Flow > 1.5)
                .Select(w => cycle[w.T] / w.Period!.Value / w.Flow!.Value).OrderBy(v => v).ToList();
            double k = ks.Count >= 5 ? Math.Clamp(ks[ks.Count / 2], 0.5, 2.0) : 1.0;

            var res = new List<SpeedSample>();
            var unchecked_ = new HashSet<long>();   // dash values without a ground-motion cross-check
            foreach (var w in wins)
            {
                double kmh; SpeedSource src;
                // A window whose own dash speed disagrees with its ground motion (half/double period) falls back.
                bool agrees = w.Flow is not double wf || wf < 1.5 || !cycle.TryGetValue(w.T, out double lc)
                              || Math.Abs(Math.Log(lc / w.Period!.Value / (wf * k))) < Math.Log(1.6);
                if (agrees && cycle.TryGetValue(w.T, out double L)) { kmh = L / w.Period!.Value * 3.6; src = SpeedSource.LaneDash; }
                else if (w.Flow is double fl) { kmh = fl * k * 3.6; src = SpeedSource.Rough; }
                else continue;
                // "standing still" from lane motion while the picture clearly moves = lane view blocked
                if (kmh < 8 && moving?.Invoke(w.T) == true) continue;
                if (kmh < 0 || kmh > MaxKmh) continue;
                if (src == SpeedSource.LaneDash && w.Flow is not double) unchecked_.Add((long)Math.Round(w.T * 1000));
                int rounded = src == SpeedSource.Rough ? (int)(Math.Round(kmh / 5) * 5) : (int)Math.Round(kmh);
                res.Add(new SpeedSample((long)Math.Round(w.T * 1000), rounded, src));
            }
            // Drop isolated dash values that disagree with their neighbours (half/double period slips).
            var dash = res.Where(x => x.Source == SpeedSource.LaneDash).ToList();
            res.RemoveAll(x =>
            {
                if (x.Source != SpeedSource.LaneDash) return false;
                var nb = dash.Where(o => o.TimeMs != x.TimeMs && Math.Abs(o.TimeMs - x.TimeMs) <= 3000).Select(o => o.Kmh).OrderBy(v => v).ToList();
                if (nb.Count < 2) return unchecked_.Contains(x.TimeMs);   // isolated and unverified
                double m = nb[nb.Count / 2];
                return m > 0 && Math.Abs(x.Kmh - m) / m > 0.35;
            });
            DiagSummary = $"windows={wins.Count} withPeriod={wins.Count(w => w.Period is not null)} withFlow={wins.Count(w => w.Flow is not null)} " +
                          $"r~{(rs.Count > 0 ? rs.Select(x => x.R).OrderBy(v => v).ElementAt(rs.Count / 2) : double.NaN):0.00} k={k:0.00}";
            return res;
        }

        public string DiagSummary { get; private set; } = string.Empty;
    }
}
