using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Forensics;

namespace AutoScanRunner;

/// <summary>--probe &lt;video&gt; &lt;outDir&gt; t1,t2,..: saves frames with full-frame and upper-crop detections drawn.</summary>
internal static class Probe
{
    public static int Run(string video, string outDir, IEnumerable<double> times, int width)
    {
        Directory.CreateDirectory(outDir);
        foreach (double t in times)
        {
            var frames = VideoFrameSequenceExtractor.ExtractRangeFramesAsync(video, (long)(t * 1000), (long)(t * 1000) + 400, 3, 1, width).GetAwaiter().GetResult();
            if (frames.Count == 0) { Console.WriteLine($"{t}: no frame"); continue; }
            BitmapSource bmp = frames[0].Bitmap;
            int w = bmp.PixelWidth, h = bmp.PixelHeight;
            var full = RoadObjectDetectorService.Instance.DetectTrafficObjectsAsync(bmp, 0.25f).GetAwaiter().GetResult();
            var crop = new Int32Rect((int)(w * 0.2), 0, (int)(w * 0.6), (int)(h * 0.45));
            var cb = new CroppedBitmap(bmp, crop); cb.Freeze();
            var cropDets = RoadObjectDetectorService.Instance.DetectTrafficObjectsAsync(cb, 0.2f).GetAwaiter().GetResult();

            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.DrawImage(bmp, new Rect(0, 0, w, h));
                foreach (var d in full)
                    dc.DrawRectangle(null, new Pen(d.ClassId == 9 ? Brushes.Magenta : d.IsPedestrian ? Brushes.Lime : Brushes.DeepSkyBlue, 2),
                        new Rect(d.PixelBox.X, d.PixelBox.Y, d.PixelBox.Width, d.PixelBox.Height));
                dc.DrawRectangle(null, new Pen(Brushes.White, 1) { DashStyle = DashStyles.Dash }, new Rect(crop.X, crop.Y, crop.Width, crop.Height));
                foreach (var d in cropDets)
                    dc.DrawRectangle(null, new Pen(d.ClassId == 9 ? Brushes.Yellow : Brushes.Orange, 2),
                        new Rect(crop.X + d.PixelBox.X, crop.Y + d.PixelBox.Y, d.PixelBox.Width, d.PixelBox.Height));
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new JpegBitmapEncoder { QualityLevel = 88 };
            enc.Frames.Add(BitmapFrame.Create(rtb));
            string file = Path.Combine(outDir, $"probe_{t:000.0}.jpg");
            using (var fs = File.Create(file)) enc.Save(fs);
            Console.WriteLine($"{t,6:0.0}s full: " + string.Join(" ", full.Where(d => d.ClassId == 9).Select(d => $"TL[{d.PixelBox.X},{d.PixelBox.Y} {d.PixelBox.Width}x{d.PixelBox.Height} {d.Confidence:0.00}]")) +
                              " | crop: " + string.Join(" ", cropDets.Where(d => d.ClassId == 9).Select(d => $"TL[{crop.X + d.PixelBox.X},{d.PixelBox.Y} {d.PixelBox.Width}x{d.PixelBox.Height} {d.Confidence:0.00}]")));
        }
        return 0;
    }
}
