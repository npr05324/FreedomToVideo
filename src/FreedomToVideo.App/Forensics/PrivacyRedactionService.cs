using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Non-destructive, cryptographically irreversible privacy redaction (AI-unrecoverable blur,
/// randomized mosaic, solid occlusion, and dynamic motion-tracked MP4 redaction) for exporting
/// anonymized still frames or A-B clips without modifying original footage.
/// </summary>
public static class PrivacyRedactionService
{
    public static Task<IReadOnlyList<RedactionRegion>> DetectAutoRegionsAsync(
        BitmapSource frame,
        CancellationToken ct = default)
        => DetectAutoRegionsAsync(
            frame,
            includePlates: true,
            includeFaces: true,
            includePedestrians: false,
            defaultStyle: RedactionStyle.IrreversibleBlur,
            ct);

    public static async Task<IReadOnlyList<RedactionRegion>> DetectAutoRegionsAsync(
        BitmapSource frame,
        bool includePlates,
        bool includeFaces,
        bool includePedestrians,
        RedactionStyle defaultStyle = RedactionStyle.IrreversibleBlur,
        CancellationToken ct = default)
    {
        var regions = new List<RedactionRegion>();

        if (includePlates)
        {
            PlateDetectionResult plates = await LicensePlateDetectorService.Instance
                .DetectAsync(frame, 0.25f, ct).ConfigureAwait(false);
            foreach (PlateDetection d in plates.Detections)
            {
                regions.Add(new RedactionRegion
                {
                    Index = regions.Count + 1,
                    PixelBox = d.PixelBox,
                    Label = d.IsMotorcycleOrTwoLine ? "이륜차/2줄 번호판" : "차량 번호판",
                    IsAutoDetected = true,
                    Style = defaultStyle
                });
            }
        }

        if (includeFaces && FaceDetectorService.Instance.IsReady)
        {
            IReadOnlyList<FaceDetection> faces = await FaceDetectorService.Instance
                .DetectFacesAsync(frame, 0.50f, ct).ConfigureAwait(false);
            foreach (FaceDetection f in faces)
            {
                regions.Add(new RedactionRegion
                {
                    Index = regions.Count + 1,
                    PixelBox = f.PixelBox,
                    Label = "사람 얼굴",
                    IsAutoDetected = true,
                    Style = defaultStyle
                });
            }
        }

        if (includePedestrians && RoadObjectDetectorService.Instance.IsReady)
        {
            IReadOnlyList<RoadObjectDetection> objs = await RoadObjectDetectorService.Instance
                .DetectTrafficObjectsAsync(frame, 0.35f, ct).ConfigureAwait(false);
            foreach (RoadObjectDetection o in objs)
            {
                if (!o.IsPedestrian) continue;
                regions.Add(new RedactionRegion
                {
                    Index = regions.Count + 1,
                    PixelBox = o.PixelBox,
                    Label = "보행자",
                    IsAutoDetected = true,
                    Style = defaultStyle
                });
            }
        }

        return regions;
    }

    public static BitmapSource RenderRedactedImage(BitmapSource frame, IReadOnlyList<RedactionRegion> regions)
    {
        byte[] bgra = ForensicMathAndImage.ExtractBgraSync(frame, out int w, out int h, out int stride);
        ApplyRedactionsInPlace(bgra, w, h, stride, regions);
        return ForensicMathAndImage.CreateFrozenBitmap(bgra, w, h);
    }

    internal static void ApplyRedactionsInPlace(
        byte[] bgra,
        int w,
        int h,
        int stride,
        IReadOnlyList<RedactionRegion>? regions)
    {
        if (regions is null || regions.Count == 0) return;

        foreach (RedactionRegion reg in regions)
        {
            // Expand slightly (+8%, min 4px) so boundary stroke pixels cannot leak hints to AI super-res models
            int padX = Math.Max(4, (int)Math.Ceiling(reg.PixelBox.Width * 0.08));
            int padY = Math.Max(4, (int)Math.Ceiling(reg.PixelBox.Height * 0.08));
            int x0 = Math.Clamp(reg.PixelBox.X - padX, 0, Math.Max(0, w - 1));
            int y0 = Math.Clamp(reg.PixelBox.Y - padY, 0, Math.Max(0, h - 1));
            int x1 = Math.Clamp(reg.PixelBox.X + reg.PixelBox.Width + padX, x0 + 1, w);
            int y1 = Math.Clamp(reg.PixelBox.Y + reg.PixelBox.Height + padY, y0 + 1, h);

            switch (reg.Style)
            {
                case RedactionStyle.SolidMask:
                    ApplySolidMaskRegion(bgra, stride, x0, y0, x1, y1);
                    break;
                case RedactionStyle.IrreversibleMosaic:
                case RedactionStyle.Mosaic:
                    ApplyIrreversibleMosaicRegion(bgra, stride, x0, y0, x1, y1);
                    break;
                default: // IrreversibleBlur & Blur
                    ApplyIrreversibleBlurRegion(bgra, w, h, stride, x0, y0, x1, y1, reg.BlurStrength);
                    break;
            }
        }
    }

    public static async Task<FfmpegRunner.Result> ExportRedactedVideoAsync(
        string sourcePath,
        long startMs,
        long endMs,
        IReadOnlyList<RedactionRegion> regions,
        string outputPath,
        CancellationToken ct = default,
        bool stripAudio = false, int videoOrdinal = 0, ColorAdjustments? adjustments = null)
    {
        AppPaths.EnsureNotOverwritingSource(outputPath, sourcePath);
        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            throw new FileNotFoundException("FFmpeg executable not found.");

        long safeStart = Math.Max(0, startMs);
        long safeEnd = Math.Max(safeStart + 500, endMs);

        if (regions is { Count: > 0 } && regions.Any(r => r.TrackMotion))
        {
            return await ExportTrackedRedactedVideoAsync(
                ffmpeg, sourcePath, safeStart, safeEnd, regions, outputPath, stripAudio, ct, videoOrdinal, adjustments).ConfigureAwait(false);
        }

        double durationSec = Math.Max(0.5, (safeEnd - safeStart) / 1000.0);
        string safeInput = AppPaths.ToSafeLocalFileInput(sourcePath);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-protocol_whitelist", "file,pipe",
            "-ss", (safeStart / 1000.0).ToString("0.###", CultureInfo.InvariantCulture),
            "-t", durationSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", safeInput
        };

        string filter = adjustments?.ToFfmpegFilter() ?? string.Empty;
        if (regions is { Count: > 0 })
        {
            MediaMetadata meta = await new FfprobeService().AnalyzeAsync(sourcePath, ct).ConfigureAwait(false);
            VideoStreamMetadata? vs = meta.VideoStreams.ElementAtOrDefault(videoOrdinal);
            int metaW = vs is { Width: > 16 } ? vs.Width : int.MaxValue;
            int metaH = vs is { Height: > 16 } ? vs.Height : int.MaxValue;

            var fc = new StringBuilder();
            string curLabel = $"[0:v:{videoOrdinal}]";
            if (filter.Length > 0)
            {
                fc.Append($"{curLabel}{filter}[adjusted];");
                curLabel = "[adjusted]";
            }
            for (int i = 0; i < regions.Count; i++)
            {
                Int32Rect b = regions[i].PixelBox;
                int padX = Math.Max(4, (int)Math.Ceiling(b.Width * 0.08));
                int padY = Math.Max(4, (int)Math.Ceiling(b.Height * 0.08));
                int bx = Math.Clamp(b.X - padX, 0, Math.Max(0, metaW - 8));
                int by = Math.Clamp(b.Y - padY, 0, Math.Max(0, metaH - 8));
                int maxW = metaW == int.MaxValue ? int.MaxValue : Math.Max(8, metaW - bx);
                int maxH = metaH == int.MaxValue ? int.MaxValue : Math.Max(8, metaH - by);
                int bw = Math.Clamp(b.Width + padX * 2, 8, maxW);
                int bh = Math.Clamp(b.Height + padY * 2, 8, maxH);

                bool last = i == regions.Count - 1;
                string nextLbl = last ? "[preout]" : $"[tmp{i}]";

                if (regions[i].Style == RedactionStyle.SolidMask)
                {
                    fc.Append($"{curLabel}drawbox=x={bx}:y={by}:w={bw}:h={bh}:color=0x181D24@1:t=fill{nextLbl};");
                    curLabel = nextLbl;
                    continue;
                }

                string cropLbl = $"[m{i}]";
                string baseLbl = $"[base{i}]";
                string blurLbl = $"[b{i}]";
                fc.Append(curLabel).Append($"split=2{baseLbl}{cropLbl};");

                if (regions[i].Style is RedactionStyle.IrreversibleMosaic or RedactionStyle.Mosaic)
                {
                    fc.Append(cropLbl).Append(BuildMosaicFilter(bx, by, bw, bh)).Append(blurLbl).Append(';');
                }
                else
                {
                    fc.Append(cropLbl).Append(BuildBlurFilter(bx, by, bw, bh, regions[i].BlurStrength)).Append(blurLbl).Append(';');
                }
                fc.Append($"{baseLbl}{blurLbl}overlay={bx}:{by}:shortest=1{nextLbl};");
                curLabel = nextLbl;
            }

            fc.Append($"{curLabel}scale=trunc(iw/2)*2:trunc(ih/2)*2[vout]");
            args.AddRange(stripAudio
                ? new[] { "-filter_complex", fc.ToString(), "-map", "[vout]" }
                : new[] { "-filter_complex", fc.ToString(), "-map", "[vout]", "-map", "0:a?" });
        }
        else
        {
            args.AddRange(new[] { "-map", $"0:v:{videoOrdinal}", "-vf",
                (filter.Length > 0 ? filter + "," : "") + "scale=trunc(iw/2)*2:trunc(ih/2)*2" });
            if (!stripAudio) args.AddRange(new[] { "-map", "0:a?" });
        }

        AppendH264OutputArgs(args, outputPath, stripAudio);
        var runner = new FfmpegRunner();
        return await runner.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(5), cancellationToken: ct).ConfigureAwait(false);
    }

    private static async Task<FfmpegRunner.Result> ExportTrackedRedactedVideoAsync(
        string ffmpeg,
        string sourcePath,
        long startMs,
        long endMs,
        IReadOnlyList<RedactionRegion> regions,
        string outputPath,
        bool stripAudio,
        CancellationToken ct, int videoOrdinal, ColorAdjustments? adjustments)
    {
        double durationSec = Math.Max(0.5, (endMs - startMs) / 1000.0);
        int maxWidth = Environment.Is64BitProcess ? 1280 : 960;
        IReadOnlyList<SampledVideoFrame> frames = await VideoFrameSequenceExtractor
            .ExtractRangeFramesAsync(sourcePath, startMs, endMs, requestedFps: 12.0, maxFrames: 240, maxWidth: maxWidth, ct, videoStreamOrdinal: videoOrdinal)
            .ConfigureAwait(false);

        if (frames.Count == 0)
            return await ExportRedactedVideoAsync(
                sourcePath, startMs, endMs,
                regions.Select(CloneStaticRegion).ToList(),
                outputPath, ct, stripAudio, videoOrdinal, adjustments).ConfigureAwait(false);

        // Determine coordinate scale between original image space (reference frame) and sampled frames
        MediaMetadata meta = await new FfprobeService().AnalyzeAsync(sourcePath, ct).ConfigureAwait(false);
        VideoStreamMetadata? vs = meta.VideoStreams.ElementAtOrDefault(videoOrdinal);
        int fw = frames[0].Bitmap.PixelWidth;
        int fh = frames[0].Bitmap.PixelHeight;
        int evenW = Math.Max(2, (fw / 2) * 2);
        int evenH = Math.Max(2, (fh / 2) * 2);
        double sx = vs is { Width: > 0 } ? (double)fw / vs.Width : 1.0;
        double sy = vs is { Height: > 0 } ? (double)fh / vs.Height : 1.0;

        byte[] firstBgra = ForensicMathAndImage.ExtractBgraSync(frames[0].Bitmap, out _, out _, out int stride);
        var trackStates = new List<(RedactionRegion Region, float[]? Template, int Bx, int By, int Bw, int Bh)>(regions.Count);
        foreach (RedactionRegion reg in regions)
        {
            int bx = Math.Clamp((int)Math.Round(reg.PixelBox.X * sx), 0, Math.Max(0, fw - 8));
            int by = Math.Clamp((int)Math.Round(reg.PixelBox.Y * sy), 0, Math.Max(0, fh - 8));
            int bw = Math.Clamp((int)Math.Round(reg.PixelBox.Width * sx), 8, fw - bx);
            int bh = Math.Clamp((int)Math.Round(reg.PixelBox.Height * sy), 8, fh - by);
            float[]? tmpl = reg.TrackMotion
                ? ViolationAssistService.ExtractRegionLuma(firstBgra, fw, fh, stride, bx, by, bw, bh)
                : null;
            trackStates.Add((reg, tmpl, bx, by, bw, bh));
        }

        double fps = Math.Clamp(frames.Count / durationSec, 1.0, 30.0);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-protocol_whitelist", "file,pipe",
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-s", $"{evenW}x{evenH}",
            "-r", fps.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", "pipe:0"
        };
        if (!stripAudio)
        {
            args.AddRange(new[]
            {
                "-protocol_whitelist", "file,pipe",
                "-ss", (startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture),
                "-t", durationSec.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", AppPaths.ToSafeLocalFileInput(sourcePath),
                "-map", "0:v:0", "-map", "1:a?", "-shortest"
            });
        }
        else
        {
            args.AddRange(new[] { "-map", "0:v:0" });
        }
        if (adjustments?.ToFfmpegFilter() is { Length: > 0 } filter)
            args.AddRange(new[] { "-vf", filter });
        AppendH264OutputArgs(args, outputPath, stripAudio);

        string? outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(outDir)) Directory.CreateDirectory(outDir);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);

        int outStride = evenW * 4;
        byte[] packed = new byte[outStride * evenH];
        var currentRegions = new List<RedactionRegion>(trackStates.Count);

        try
        {
            await using Stream stdin = proc.StandardInput.BaseStream;
            for (int f = 0; f < frames.Count; f++)
            {
                ct.ThrowIfCancellationRequested();
                byte[] curBgra = ForensicMathAndImage.ExtractBgraSync(frames[f].Bitmap, out int cw, out int ch, out int cStride);

                // Periodic AI re-alignment every 6 frames for plates/faces so drifted templates snap back
                IReadOnlyList<TrackerAnchor> aiBoxes = Array.Empty<TrackerAnchor>();
                if (f > 0 && f % 6 == 0)
                    aiBoxes = await DetectTrackerAnchorBoxesAsync(frames[f].Bitmap, ct).ConfigureAwait(false);

                currentRegions.Clear();
                for (int r = 0; r < trackStates.Count; r++)
                {
                    var st = trackStates[r];
                    int nx = st.Bx;
                    int ny = st.By;

                    if (st.Region.TrackMotion && f > 0 && st.Template is not null)
                    {
                        int radius = Math.Clamp(Math.Max(st.Bw, st.Bh), 28, 76);
                        (nx, ny) = ViolationAssistService.TrackTemplateNcc(
                            curBgra, cw, ch, cStride, st.Template, st.Bx, st.By, st.Bw, st.Bh, radius);

                        // Snap only to matching class anchors (face->face, plate->plate; manual allows any)
                        int drawW = st.Bw;
                        int drawH = st.Bh;
                        Int32Rect? snapped = FindNearestAnchorBox(aiBoxes, st.Region.Label, nx + st.Bw * 0.5, ny + st.Bh * 0.5, radius * 1.15);
                        if (snapped is Int32Rect sb)
                        {
                            nx = Math.Clamp(sb.X + (sb.Width - st.Bw) / 2, 0, Math.Max(0, cw - st.Bw));
                            ny = Math.Clamp(sb.Y + (sb.Height - st.Bh) / 2, 0, Math.Max(0, ch - st.Bh));
                            drawW = Math.Clamp(Math.Max(st.Bw, sb.Width), st.Bw, Math.Max(st.Bw, Math.Min(cw - nx, (int)(st.Bw * 1.5))));
                            drawH = Math.Clamp(Math.Max(st.Bh, sb.Height), st.Bh, Math.Max(st.Bh, Math.Min(ch - ny, (int)(st.Bh * 1.5))));
                        }

                        ViolationAssistService.BlendRegionLuma(
                            curBgra, cw, ch, cStride, nx, ny, st.Bw, st.Bh, st.Template, alpha: 0.20f);
                        trackStates[r] = (st.Region, st.Template, nx, ny, st.Bw, st.Bh);
                        currentRegions.Add(new RedactionRegion
                        {
                            Index = st.Region.Index,
                            PixelBox = new Int32Rect(
                                Math.Clamp(nx - (drawW - st.Bw) / 2, 0, Math.Max(0, cw - drawW)),
                                Math.Clamp(ny - (drawH - st.Bh) / 2, 0, Math.Max(0, ch - drawH)),
                                drawW,
                                drawH),
                            Label = st.Region.Label,
                            IsAutoDetected = st.Region.IsAutoDetected,
                            Style = st.Region.Style,
                            BlurStrength = st.Region.BlurStrength
                        });
                        continue;
                    }

                    currentRegions.Add(new RedactionRegion
                    {
                        Index = st.Region.Index,
                        PixelBox = new Int32Rect(nx, ny, st.Bw, st.Bh),
                        Label = st.Region.Label,
                        IsAutoDetected = st.Region.IsAutoDetected,
                        Style = st.Region.Style,
                        BlurStrength = st.Region.BlurStrength
                    });
                }

                ApplyRedactionsInPlace(curBgra, cw, ch, cStride, currentRegions);

                if (cStride == outStride && ch == evenH)
                {
                    await stdin.WriteAsync(curBgra.AsMemory(0, packed.Length), ct).ConfigureAwait(false);
                }
                else
                {
                    int copyBytes = Math.Min(cStride, outStride);
                    int rows = Math.Min(ch, evenH);
                    for (int row = 0; row < rows; row++)
                        Buffer.BlockCopy(curBgra, row * cStride, packed, row * outStride, copyBytes);
                    await stdin.WriteAsync(packed.AsMemory(), ct).ConfigureAwait(false);
                }
            }
            await stdin.FlushAsync(ct).ConfigureAwait(false);
            stdin.Close();
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw;
        }

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        bool ok = proc.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        return new FfmpegRunner.Result
        {
            ExitCode = ok ? 0 : (proc.ExitCode == 0 ? 1 : proc.ExitCode),
            StandardOutput = ok ? "동적 추적 비가역 반출 완료" : string.Empty,
            StandardError = ok ? string.Empty : stderr
        };
    }

    internal readonly record struct TrackerAnchor(Int32Rect Box, bool IsFace);

    internal static async Task<IReadOnlyList<TrackerAnchor>> DetectTrackerAnchorBoxesAsync(BitmapSource frame, CancellationToken ct)
    {
        var boxes = new List<TrackerAnchor>();
        PlateDetectionResult plates = await LicensePlateDetectorService.Instance.DetectAsync(frame, 0.25f, ct).ConfigureAwait(false);
        foreach (PlateDetection p in plates.Detections) boxes.Add(new TrackerAnchor(p.PixelBox, IsFace: false));
        if (FaceDetectorService.Instance.IsReady)
        {
            IReadOnlyList<FaceDetection> faces = await FaceDetectorService.Instance.DetectFacesAsync(frame, 0.50f, ct).ConfigureAwait(false);
            foreach (FaceDetection f in faces) boxes.Add(new TrackerAnchor(f.PixelBox, IsFace: true));
        }
        return boxes;
    }

    internal static Int32Rect? FindNearestAnchorBox(
        IReadOnlyList<TrackerAnchor> boxes,
        string? regionLabel,
        double cx,
        double cy,
        double maxDist)
    {
        bool expectFace = !string.IsNullOrEmpty(regionLabel) && regionLabel.Contains("얼굴", StringComparison.Ordinal);
        bool expectPlate = !string.IsNullOrEmpty(regionLabel) && regionLabel.Contains("번호판", StringComparison.Ordinal);

        Int32Rect? best = null;
        double bestDist = maxDist;
        foreach (TrackerAnchor a in boxes)
        {
            if (expectFace && !a.IsFace) continue;
            if (expectPlate && a.IsFace) continue;
            double dx = (a.Box.X + a.Box.Width * 0.5) - cx;
            double dy = (a.Box.Y + a.Box.Height * 0.5) - cy;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = a.Box;
            }
        }
        return best;
    }

    private static RedactionRegion CloneStaticRegion(RedactionRegion r) => new()
    {
        Index = r.Index,
        PixelBox = r.PixelBox,
        Label = r.Label,
        IsAutoDetected = r.IsAutoDetected,
        Style = r.Style,
        BlurStrength = r.BlurStrength,
        TrackMotion = false
    };

    internal static void AppendH264OutputArgs(List<string> args, string outputPath, bool stripAudio = false)
    {
        // Strip container/stream EXIF, device serials, GPS and encoder fingerprints on redacted exports (OPSEC).
        args.AddRange(new[] { "-map_metadata", "-1", "-map_chapters", "-1", "-fflags", "+bitexact" });

        // Limit x264 threads/lookahead so 32-bit x86 builds never exhaust 2GB VA on large sources.
        if (Environment.Is64BitProcess)
        {
            args.AddRange(new[]
            {
                "-threads", Math.Clamp(Environment.ProcessorCount, 2, 6).ToString(CultureInfo.InvariantCulture),
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-threads", "2",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                "-x264-params", "rc-lookahead=10:ref=1:bframes=0",
                "-pix_fmt", "yuv420p"
            });
        }

        if (stripAudio)
            args.Add("-an");
        else
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "128k" });

        args.AddRange(new[] { "-movflags", "+faststart", outputPath });
    }

    private static void ApplySolidMaskRegion(byte[] bgra, int stride, int x0, int y0, int x1, int y1)
    {
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int i = row + x * 4;
                bgra[i] = 0x24;
                bgra[i + 1] = 0x1D;
                bgra[i + 2] = 0x18;
                bgra[i + 3] = 255;
            }
        }
    }

    internal static string BuildMosaicFilter(int x, int y, int width, int height)
    {
        int tilesAcross = Math.Clamp(width / 10, 2, 12);
        int tilesDown = Math.Clamp(height / 8, 2, 12);
        // Overwrite the crop before adding noise so no tile encodes an original stroke.
        return $"crop={width}:{height}:{x}:{y},drawbox=color=0x707070:t=fill," +
               $"scale={tilesAcross}:{tilesDown}:flags=area,noise=alls=32:allf=u,scale={width}:{height}:flags=neighbor";
    }

    private static void ApplyIrreversibleMosaicRegion(byte[] bgra, int stride, int x0, int y0, int x1, int y1)
    {
        int block = Math.Clamp(Math.Min(x1 - x0, y1 - y0) / 4, 8, 22);
        for (int by = y0; by < y1; by += block)
        {
            int byEnd = Math.Min(y1, by + block);
            for (int bx = x0; bx < x1; bx += block)
            {
                int bxEnd = Math.Min(x1, bx + block);
                byte shade = (byte)RandomNumberGenerator.GetInt32(80, 145);

                for (int y = by; y < byEnd; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < bxEnd; x++)
                    {
                        int i = row + x * 4;
                        bgra[i] = shade;
                        bgra[i + 1] = shade;
                        bgra[i + 2] = shade;
                        bgra[i + 3] = 255;
                    }
                }
            }
        }
    }

    internal static string BuildBlurFilter(int x, int y, int width, int height, RedactionBlurStrength strength)
    {
        int tinyW = Math.Clamp(width / 16, 2, 5);
        int tinyH = Math.Clamp(height / 14, 2, 5);
        int sigma = ScaleBlurRadius(14, strength);
        return $"crop={width}:{height}:{x}:{y},scale={tinyW}:{tinyH}:flags=bilinear,noise=alls=28:allf=t+u,scale={width}:{height}:flags=bilinear,gblur=sigma={sigma}";
    }

    private static int ScaleBlurRadius(int radius, RedactionBlurStrength strength) => strength switch
    {
        RedactionBlurStrength.Light => Math.Max(1, radius / 2),
        RedactionBlurStrength.Strong => radius * 3 / 2,
        _ => radius
    };

    private static void ApplyIrreversibleBlurRegion(byte[] bgra, int w, int h, int stride, int x0, int y0, int x1, int y1,
        RedactionBlurStrength strength)
    {
        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        // 1) Entropy Collapse: replace fine strokes/features with a 2x2..3x3 macro average + cryptographic noise
        int gx = Math.Clamp(rw / 24, 2, 3);
        int gy = Math.Clamp(rh / 18, 2, 3);
        Span<int> sumB = stackalloc int[9];
        Span<int> sumG = stackalloc int[9];
        Span<int> sumR = stackalloc int[9];
        Span<int> cnt = stackalloc int[9];

        for (int y = y0; y < y1; y++)
        {
            int cy = Math.Clamp((y - y0) * gy / rh, 0, gy - 1);
            int row = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int cx = Math.Clamp((x - x0) * gx / rw, 0, gx - 1);
                int idx = cy * gx + cx;
                int i = row + x * 4;
                sumB[idx] += bgra[i];
                sumG[idx] += bgra[i + 1];
                sumR[idx] += bgra[i + 2];
                cnt[idx]++;
            }
        }

        byte[] rand = ArrayPool<byte>.Shared.Rent(rw * rh * 3);
        try
        {
            RandomNumberGenerator.Fill(rand.AsSpan(0, rw * rh * 3));
            int rp = 0;
            for (int y = y0; y < y1; y++)
            {
                int cy = Math.Clamp((y - y0) * gy / rh, 0, gy - 1);
                int row = y * stride;
                for (int x = x0; x < x1; x++)
                {
                    int cx = Math.Clamp((x - x0) * gx / rw, 0, gx - 1);
                    int idx = cy * gx + cx;
                    int c = Math.Max(1, cnt[idx]);
                    int i = row + x * 4;
                    bgra[i] = (byte)Math.Clamp(sumB[idx] / c + (rand[rp++] % 57) - 28, 0, 255);
                    bgra[i + 1] = (byte)Math.Clamp(sumG[idx] / c + (rand[rp++] % 57) - 28, 0, 255);
                    bgra[i + 2] = (byte)Math.Clamp(sumR[idx] / c + (rand[rp++] % 57) - 28, 0, 255);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rand);
        }

        // 2) Smooth visual finish over the scrambled field via 3-pass separable box blur
        int radius = ScaleBlurRadius(Math.Clamp(Math.Min(rw, rh) / 3, 8, 22), strength);
        ApplyBoxBlurRegion(bgra, w, h, stride, x0, y0, x1, y1, radius: radius, passes: 3);
    }

    private static void ApplyBoxBlurRegion(byte[] bgra, int w, int h, int stride, int x0, int y0, int x1, int y1, int radius = 8, int passes = 2)
    {
        int rw = x1 - x0;
        int rh = y1 - y0;
        if (rw <= 0 || rh <= 0) return;

        int padX0 = Math.Max(0, x0 - radius);
        int padY0 = Math.Max(0, y0 - radius);
        int padX1 = Math.Min(w, x1 + radius);
        int padY1 = Math.Min(h, y1 + radius);
        int pw = padX1 - padX0;
        int ph = padY1 - padY0;
        int pStride = pw * 4;
        int pBytes = pStride * ph;

        byte[] bufA = ArrayPool<byte>.Shared.Rent(pBytes);
        byte[] bufB = ArrayPool<byte>.Shared.Rent(pBytes);
        try
        {
            for (int y = 0; y < ph; y++)
                Buffer.BlockCopy(bgra, (padY0 + y) * stride + padX0 * 4, bufA, y * pStride, pStride);

            for (int pass = 0; pass < passes; pass++)
            {
                // O(pw * ph) horizontal sliding-window blur
                for (int y = 0; y < ph; y++)
                {
                    int row = y * pStride;
                    int sb = 0, sg = 0, sr = 0, cnt = 0;
                    int initRight = Math.Min(pw - 1, radius);
                    for (int kx = 0; kx <= initRight; kx++)
                    {
                        int si = row + kx * 4;
                        sb += bufA[si];
                        sg += bufA[si + 1];
                        sr += bufA[si + 2];
                        cnt++;
                    }
                    for (int x = 0; x < pw; x++)
                    {
                        int di = row + x * 4;
                        bufB[di] = (byte)(sb / cnt);
                        bufB[di + 1] = (byte)(sg / cnt);
                        bufB[di + 2] = (byte)(sr / cnt);
                        bufB[di + 3] = 255;

                        int removeX = x - radius;
                        if (removeX >= 0)
                        {
                            int ri = row + removeX * 4;
                            sb -= bufA[ri];
                            sg -= bufA[ri + 1];
                            sr -= bufA[ri + 2];
                            cnt--;
                        }
                        int addX = x + radius + 1;
                        if (addX < pw)
                        {
                            int ai = row + addX * 4;
                            sb += bufA[ai];
                            sg += bufA[ai + 1];
                            sr += bufA[ai + 2];
                            cnt++;
                        }
                    }
                }

                // O(pw * ph) vertical sliding-window blur
                for (int x = 0; x < pw; x++)
                {
                    int col = x * 4;
                    int sb = 0, sg = 0, sr = 0, cnt = 0;
                    int initBot = Math.Min(ph - 1, radius);
                    for (int ky = 0; ky <= initBot; ky++)
                    {
                        int si = ky * pStride + col;
                        sb += bufB[si];
                        sg += bufB[si + 1];
                        sr += bufB[si + 2];
                        cnt++;
                    }
                    for (int y = 0; y < ph; y++)
                    {
                        int di = y * pStride + col;
                        bufA[di] = (byte)(sb / cnt);
                        bufA[di + 1] = (byte)(sg / cnt);
                        bufA[di + 2] = (byte)(sr / cnt);
                        bufA[di + 3] = 255;

                        int removeY = y - radius;
                        if (removeY >= 0)
                        {
                            int ri = removeY * pStride + col;
                            sb -= bufB[ri];
                            sg -= bufB[ri + 1];
                            sr -= bufB[ri + 2];
                            cnt--;
                        }
                        int addY = y + radius + 1;
                        if (addY < ph)
                        {
                            int ai = addY * pStride + col;
                            sb += bufB[ai];
                            sg += bufB[ai + 1];
                            sr += bufB[ai + 2];
                            cnt++;
                        }
                    }
                }
            }

            int offX = x0 - padX0;
            int offY = y0 - padY0;
            int copyBytes = rw * 4;
            for (int y = 0; y < rh; y++)
                Buffer.BlockCopy(bufA, (offY + y) * pStride + offX * 4, bgra, (y0 + y) * stride + x0 * 4, copyBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufA);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }
}
