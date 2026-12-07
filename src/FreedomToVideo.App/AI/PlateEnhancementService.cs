using System.Buffers;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

/// <summary>
/// Crops detected license plates and applies offline AI 4x super-resolution
/// (realesr_general_x4v3.onnx) + forensic auto-contrast &amp; luminance sharpening.
/// Never alters original evidence media.
/// </summary>
public sealed class PlateEnhancementService : IDisposable
{
    private const int MaxSrInputWidth = 224;
    private const int MaxSrInputHeight = 160;

    public static PlateEnhancementService Instance { get; } = new();

    private readonly ManagedOnnxSession _onnx = new(() => AppPaths.SuperResModelPath, "input", allowHardwareAcceleration: true);

    private PlateEnhancementService() { }

    public bool IsSuperResReady => File.Exists(AppPaths.SuperResModelPath);
    public string ActiveProvider => _onnx.ActiveProvider;
    public void ResetSession() => _onnx.ResetSession();

    public static async Task<BitmapSource?> CropRegionAsync(
        BitmapSource source,
        Int32Rect box,
        double marginRatio = 0.18,
        CancellationToken ct = default)
    {
        if (source is null || source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;
        BitmapSource frozen = await LicensePlateDetectorService.EnsureFrozenBgra32Async(source, ct).ConfigureAwait(false);

        int padX = Math.Max(4, (int)Math.Round(box.Width * marginRatio));
        int padY = Math.Max(3, (int)Math.Round(box.Height * marginRatio));
        int x = Math.Clamp(box.X - padX, 0, Math.Max(0, frozen.PixelWidth - 2));
        int y = Math.Clamp(box.Y - padY, 0, Math.Max(0, frozen.PixelHeight - 2));
        int w = Math.Clamp(box.Width + padX * 2, 2, frozen.PixelWidth - x);
        int h = Math.Clamp(box.Height + padY * 2, 2, frozen.PixelHeight - y);

        var cropped = new CroppedBitmap(frozen, new Int32Rect(x, y, w, h));
        if (cropped.CanFreeze) cropped.Freeze();
        return cropped;
    }

    public static PlateEnhancementOptions GetPresetOptions(PlateEnhancePreset preset) => preset switch
    {
        PlateEnhancePreset.KoreanDaylight => new PlateEnhancementOptions(true, ContrastBoost: 0.28, Sharpness: 0.60, Denoise: 0.12, GlareSuppression: 0.0),
        PlateEnhancePreset.KoreanNightReflective => new PlateEnhancementOptions(true, ContrastBoost: 0.55, Sharpness: 0.85, Denoise: 0.25, GlareSuppression: 0.65),
        PlateEnhancePreset.KoreanCommercialEv => new PlateEnhancementOptions(true, ContrastBoost: 0.40, Sharpness: 0.70, Denoise: 0.15, GlareSuppression: 0.25),
        PlateEnhancePreset.KoreanTwoLine => new PlateEnhancementOptions(true, ContrastBoost: 0.45, Sharpness: 0.80, Denoise: 0.20, GlareSuppression: 0.20),
        _ => new PlateEnhancementOptions()
    };

    public async Task<(BitmapSource Bitmap, bool UsedAiSr)> EnhanceAsync(
        BitmapSource crop,
        bool useAiSuperResolution = true,
        double contrastBoost = 0.25,
        double sharpness = 0.60,
        double denoise = 0.15,
        double glareSuppression = 0.0,
        CancellationToken ct = default)
    {
        BitmapSource bgraSource = await LicensePlateDetectorService.EnsureFrozenBgra32Async(crop, ct).ConfigureAwait(false);
        int srcW = bgraSource.PixelWidth;
        int srcH = bgraSource.PixelHeight;
        int stride = srcW * 4;
        byte[] srcBgra = new byte[stride * srcH];
        bgraSource.CopyPixels(srcBgra, stride, 0);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            byte[] workBgra = srcBgra;
            int outW = srcW;
            int outH = srcH;
            bool usedAi = false;

            if (useAiSuperResolution && _onnx.EnsureReady())
            {
                try
                {
                    (workBgra, outW, outH) = RunSuperResolution(srcBgra, srcW, srcH, stride);
                    usedAi = true;
                }
                catch (Exception ex)
                {
                    AppLog.Warn("AI super-resolution failed; using bicubic upscale: " + ex.Message);
                }
            }

            if (!usedAi)
            {
                int scale = (srcW < 180 && srcH < 120) ? 3 : 2;
                outW = srcW * scale;
                outH = srcH * scale;
                workBgra = UpscaleBilinear(srcBgra, srcW, srcH, stride, outW, outH);
            }

            if (denoise > 0.01)
                workBgra = ApplySoftDenoise(workBgra, outW, outH, Math.Clamp(denoise, 0, 1));

            if (glareSuppression > 0.01)
                ApplyReflectiveGlareSuppression(workBgra, outW, outH, Math.Clamp(glareSuppression, 0, 1));

            if (contrastBoost > 0.01)
                ApplyForensicContrast(workBgra, outW, outH, Math.Clamp(contrastBoost, 0, 1));

            if (sharpness > 0.01)
                workBgra = ApplyLuminanceSharpen(workBgra, outW, outH, Math.Clamp(sharpness, 0, 1.5));

            BitmapSource result = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgra32, null, workBgra, outW * 4);
            result.Freeze();
            return (result, usedAi);
        }, ct).ConfigureAwait(false);
    }

    public static async Task<BitmapSource> RenderAnnotatedFrameAsync(
        BitmapSource frame,
        IReadOnlyList<PlateDetection> detections,
        string? infoFooter = null,
        CancellationToken ct = default)
    {
        BitmapSource frozen = await LicensePlateDetectorService.EnsureFrozenBgra32Async(frame, ct).ConfigureAwait(false);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            return await dispatcher.InvokeAsync(() => RenderAnnotatedCore(frozen, detections, infoFooter),
                System.Windows.Threading.DispatcherPriority.Normal, ct);
        }
        return RenderAnnotatedCore(frozen, detections, infoFooter);
    }

    private static BitmapSource RenderAnnotatedCore(
        BitmapSource frame,
        IReadOnlyList<PlateDetection> detections,
        string? infoFooter)
    {
        int w = frame.PixelWidth;
        int h = frame.PixelHeight;
        int footerHeight = string.IsNullOrWhiteSpace(infoFooter) ? 0 : Math.Clamp((int)Math.Round(h * 0.048), 28, 52);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(frame, new Rect(0, 0, w, h));
            double strokeWidth = Math.Clamp(w / 480.0, 2.0, 5.0);
            double fontSize = Math.Clamp(w / 85.0, 12.0, 22.0);
            var typeface = new Typeface(new FontFamily("Pretendard GOV, Malgun Gothic, Segoe UI"),
                FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

            foreach (PlateDetection det in detections)
            {
                Color color = det.IsManual
                    ? Color.FromRgb(0x10, 0xB9, 0x81)
                    : det.IsMotorcycleOrTwoLine
                        ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                        : Color.FromRgb(0x25, 0x6E, 0xF4);

                var pen = new Pen(new SolidColorBrush(color), strokeWidth);
                pen.Freeze();
                var fillBrush = new SolidColorBrush(Color.FromArgb(26, color.R, color.G, color.B));
                fillBrush.Freeze();
                var badgeBrush = new SolidColorBrush(color);
                badgeBrush.Freeze();

                var rect = new Rect(det.PixelBox.X, det.PixelBox.Y, det.PixelBox.Width, det.PixelBox.Height);
                dc.DrawRectangle(fillBrush, pen, rect);

                string tag = !string.IsNullOrWhiteSpace(det.RecognizedText)
                    ? (det.OcrConfidence > 0
                        ? $"#{det.Index} {det.RecognizedText} ({det.OcrConfidence * 100f:0}%)"
                        : $"#{det.Index} {det.RecognizedText}")
                    : (det.IsManual ? $"#{det.Index} 수동ROI" : $"#{det.Index} {det.Confidence * 100f:0}%");
                var formatted = new FormattedText(
                    tag,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    fontSize,
                    Brushes.White,
                    1.0);

                double tagW = formatted.Width + 12;
                double tagH = formatted.Height + 6;
                double tagX = Math.Clamp(rect.X, 0, Math.Max(0, w - tagW));
                double tagY = rect.Y >= tagH + 2 ? rect.Y - tagH - 1 : Math.Min(h - tagH, rect.Bottom + 1);

                dc.DrawRoundedRectangle(badgeBrush, null, new Rect(tagX, tagY, tagW, tagH), 4, 4);
                dc.DrawText(formatted, new Point(tagX + 6, tagY + 3));
            }

            if (footerHeight > 0 && !string.IsNullOrWhiteSpace(infoFooter))
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, h, w, footerHeight));
                var monoTypeface = new Typeface(new FontFamily("Consolas, Malgun Gothic, Segoe UI"),
                    FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                double fSize = Math.Clamp(footerHeight * 0.44, 11, 20);
                var fText = new FormattedText(
                    infoFooter,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    monoTypeface,
                    fSize,
                    Brushes.White,
                    1.0)
                {
                    MaxTextWidth = Math.Max(40, w - 20),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(fText, new Point(10, h + Math.Max(2, (footerHeight - fText.Height) / 2)));
            }
        }

        var rtb = new RenderTargetBitmap(w, h + footerHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private (byte[] Bgra, int OutW, int OutH) RunSuperResolution(
        byte[] srcBgra,
        int srcW,
        int srcH,
        int srcStride)
    {
        // Keep input crop bounded so 4x output stays responsive across CPU/DirectML.
        byte[] inBgra = srcBgra;
        int inW = srcW;
        int inH = srcH;
        if (srcW > MaxSrInputWidth || srcH > MaxSrInputHeight)
        {
            double s = Math.Min((double)MaxSrInputWidth / srcW, (double)MaxSrInputHeight / srcH);
            inW = Math.Max(8, (int)Math.Round(srcW * s));
            inH = Math.Max(8, (int)Math.Round(srcH * s));
            inBgra = UpscaleBilinear(srcBgra, srcW, srcH, srcStride, inW, inH);
        }

        // Pad to 32px-multiple bucket (up to 224x160) so DirectML reuses compiled GPU/NPU pipelines without thrashing.
        int padW = Math.Clamp(((inW + 31) / 32) * 32, 32, MaxSrInputWidth);
        int padH = Math.Clamp(((inH + 31) / 32) * 32, 32, MaxSrInputHeight);
        int padPlane = padW * padH;
        float[] inputBuf = ArrayPool<float>.Shared.Rent(3 * padPlane);
        try
        {
            for (int y = 0; y < padH; y++)
            {
                int sy = Math.Min(y, inH - 1);
                int row = sy * inW * 4;
                int dstRow = y * padW;
                for (int x = 0; x < padW; x++)
                {
                    int sx = Math.Min(x, inW - 1);
                    int i = row + sx * 4;
                    int dst = dstRow + x;
                    inputBuf[dst] = inBgra[i + 2] / 255f;
                    inputBuf[padPlane + dst] = inBgra[i + 1] / 255f;
                    inputBuf[padPlane * 2 + dst] = inBgra[i] / 255f;
                }
            }

            var tensor = new DenseTensor<float>(inputBuf.AsMemory(0, 3 * padPlane), new[] { 1, 3, padH, padW });
            return _onnx.Run(
                inputName => NamedOnnxValue.CreateFromTensor(inputName, tensor),
                results =>
                {
                    Tensor<float> output = results.First().AsTensor<float>();
                    if (output.Dimensions.Length < 4)
                        throw new InvalidOperationException("Unexpected SR model output tensor rank.");
                    int fullOutH = output.Dimensions[2];
                    int fullOutW = output.Dimensions[3];
                    int scaleX = Math.Max(1, fullOutW / padW);
                    int scaleY = Math.Max(1, fullOutH / padH);
                    int outW = Math.Min(fullOutW, inW * scaleX);
                    int outH = Math.Min(fullOutH, inH * scaleY);

                    byte[] outBgra = new byte[outW * outH * 4];
                    for (int y = 0; y < outH; y++)
                    {
                        int row = y * outW * 4;
                        for (int x = 0; x < outW; x++)
                        {
                            int i = row + x * 4;
                            outBgra[i] = FloatToByte(output[0, 2, y, x]);
                            outBgra[i + 1] = FloatToByte(output[0, 1, y, x]);
                            outBgra[i + 2] = FloatToByte(output[0, 0, y, x]);
                            outBgra[i + 3] = 255;
                        }
                    }
                    return (outBgra, outW, outH);
                });
        }
        finally
        {
            ArrayPool<float>.Shared.Return(inputBuf);
        }
    }

    private static byte FloatToByte(float v) => (byte)Math.Clamp((int)Math.Round(v * 255f), 0, 255);

    private static byte[] UpscaleBilinear(byte[] src, int sw, int sh, int sStride, int dw, int dh)
    {
        byte[] dst = new byte[dw * dh * 4];
        float scaleX = sw / (float)dw;
        float scaleY = sh / (float)dh;
        for (int y = 0; y < dh; y++)
        {
            float sy = (y + 0.5f) * scaleY - 0.5f;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            float wy = Math.Clamp(sy - y0, 0f, 1f);
            int r0 = y0 * sStride;
            int r1 = y1 * sStride;
            int dRow = y * dw * 4;

            for (int x = 0; x < dw; x++)
            {
                float sx = (x + 0.5f) * scaleX - 0.5f;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                float wx = Math.Clamp(sx - x0, 0f, 1f);
                int i00 = r0 + x0 * 4;
                int i10 = r0 + x1 * 4;
                int i01 = r1 + x0 * 4;
                int i11 = r1 + x1 * 4;
                int d = dRow + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    float top = src[i00 + c] + (src[i10 + c] - src[i00 + c]) * wx;
                    float bot = src[i01 + c] + (src[i11 + c] - src[i01 + c]) * wx;
                    dst[d + c] = (byte)Math.Clamp((int)Math.Round(top + (bot - top) * wy), 0, 255);
                }
                dst[d + 3] = 255;
            }
        }
        return dst;
    }

    private static byte[] ApplySoftDenoise(byte[] src, int w, int h, double strength)
    {
        byte[] dst = (byte[])src.Clone();
        double blend = strength * 0.55;
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int center = (y * w + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    int sum =
                        src[((y - 1) * w + (x - 1)) * 4 + c] + src[((y - 1) * w + x) * 4 + c] + src[((y - 1) * w + (x + 1)) * 4 + c] +
                        src[(y * w + (x - 1)) * 4 + c] + src[center + c] + src[(y * w + (x + 1)) * 4 + c] +
                        src[((y + 1) * w + (x - 1)) * 4 + c] + src[((y + 1) * w + x) * 4 + c] + src[((y + 1) * w + (x + 1)) * 4 + c];
                    double avg = sum / 9.0;
                    dst[center + c] = (byte)Math.Clamp((int)Math.Round(src[center + c] * (1.0 - blend) + avg * blend), 0, 255);
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// Suppresses specular glare/halation on Korean retro-reflective license plates
    /// while expanding stroke separation in bright-washed regions.
    /// </summary>
    private static void ApplyReflectiveGlareSuppression(byte[] bgra, int w, int h, double strength)
    {
        double gamma = 1.0 + strength * 1.15;
        double highlightKnee = 0.72;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            double luma = ((bgra[i + 2] * 77 + bgra[i + 1] * 150 + bgra[i] * 29) >> 8) / 255.0;
            double gain = 1.0;
            if (luma > 1e-4)
            {
                double shaped = Math.Pow(luma, gamma);
                if (luma > highlightKnee)
                {
                    double over = (luma - highlightKnee) / (1.0 - highlightKnee);
                    shaped -= strength * 0.22 * over * over;
                }
                double targetLuma = luma * (1.0 - strength) + Math.Clamp(shaped, 0.0, 1.0) * strength;
                gain = targetLuma / luma;
            }

            for (int c = 0; c < 3; c++)
                bgra[i + c] = (byte)Math.Clamp((int)Math.Round(bgra[i + c] * gain), 0, 255);
        }
        _ = w;
        _ = h;
    }

    private static void ApplyForensicContrast(byte[] bgra, int w, int h, double strength)
    {
        int[] hist = new int[256];
        int count = w * h;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int luma = Math.Clamp((bgra[i + 2] * 77 + bgra[i + 1] * 150 + bgra[i] * 29) >> 8, 0, 255);
            hist[luma]++;
        }

        int lowTarget = Math.Max(1, (int)(count * 0.02));
        int highTarget = Math.Max(1, (int)(count * 0.98));
        int acc = 0;
        int minLuma = 0;
        int maxLuma = 255;
        for (int k = 0; k < 256; k++)
        {
            acc += hist[k];
            if (acc >= lowTarget) { minLuma = k; break; }
        }
        acc = 0;
        for (int k = 0; k < 256; k++)
        {
            acc += hist[k];
            if (acc >= highTarget) { maxLuma = k; break; }
        }
        if (maxLuma - minLuma < 16) return;

        double span = maxLuma - minLuma;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                double stretched = (bgra[i + c] - minLuma) * 255.0 / span;
                double mixed = bgra[i + c] * (1.0 - strength) + stretched * strength;
                bgra[i + c] = (byte)Math.Clamp((int)Math.Round(mixed), 0, 255);
            }
        }
    }

    private static byte[] ApplyLuminanceSharpen(byte[] src, int w, int h, double amount)
    {
        byte[] dst = (byte[])src.Clone();
        double gain = amount * 1.4;
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int cIdx = (y * w + x) * 4;
                int lCenter = (src[cIdx + 2] * 77 + src[cIdx + 1] * 150 + src[cIdx] * 29) >> 8;
                int lSum = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int n = ((y + dy) * w + (x + dx)) * 4;
                        lSum += (src[n + 2] * 77 + src[n + 1] * 150 + src[n] * 29) >> 8;
                    }
                }
                double detail = (lCenter - lSum / 8.0) * gain;
                for (int c = 0; c < 3; c++)
                    dst[cIdx + c] = (byte)Math.Clamp((int)Math.Round(src[cIdx + c] + detail), 0, 255);
            }
        }
        return dst;
    }

    public void Dispose() => _onnx.Dispose();
}
