using System.IO;
using System.Text;
using FreedomToVideo.Models;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace FreedomToVideo.Services;

/// <summary>Embeds the Windows Korean font so the metadata PDF works completely offline.</summary>
internal sealed class KoreanFontResolver : IFontResolver
{
    private const string RegularFace = "MalgunGothic#regular";
    private const string BoldFace = "MalgunGothic#bold";
    private static readonly Lazy<byte[]?> RegularBytes = new(() => LoadFont("malgun.ttf", "segoeui.ttf", "arial.ttf"));
    private static readonly Lazy<byte[]?> BoldBytes = new(() => LoadFont("malgunbd.ttf", "segoeuib.ttf", "arialbd.ttf", "malgun.ttf"));

    private static byte[]? LoadFont(params string[] candidates)
    {
        string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (string file in candidates)
        {
            try
            {
                string path = Path.Combine(fontsDir, file);
                if (File.Exists(path)) return File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Font load failed ({file}): {ex.Message}");
            }
        }
        return null;
    }

    public byte[]? GetFont(string faceName)
        => faceName == BoldFace ? BoldBytes.Value : RegularBytes.Value;

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        => new(isBold ? BoldFace : RegularFace);
}

public static class MetadataPdfExporter
{
    private static readonly object Sync = new();
    private static bool _fontReady;

    public static string Export(MediaMetadata metadata, string outputPath)
    {
        EnsureFont();
        lock (Sync)
        {
            using var document = new PdfDocument();
            document.Info.Title = "영상에 자유를 - 미디어 메타데이터";
            document.Info.Author = AppPaths.AuthorName;
            document.Info.Subject = metadata.FileName;
            document.Info.Creator = "Freedom to Video v" + AppPaths.Version;

                PdfPage page = document.AddPage();
                page.Size = PageSize.A4;
                int pageNum = 1;
                XGraphics? gfx = XGraphics.FromPdfPage(page);
                try
                {
                    double margin = 40;
                    double y = 0;
                    DateTimeOffset utcNow = DateTimeOffset.UtcNow;
                    DateTimeOffset kstNow = utcNow.ToOffset(TimeSpan.FromHours(9));
                    string arch = Environment.Is64BitProcess ? "x64" : "x86";
                    var footerFont = new XFont("Malgun Gothic", 7.5);

                    void DrawFooter()
                    {
                        double fy = page.Height.Point - 26;
                        gfx!.DrawLine(new XPen(XColor.FromArgb(0xCC, 0xCC, 0xCC), 0.6), margin, fy - 3, page.Width.Point - margin, fy - 3);
                        gfx.DrawString($"영상에 자유를 (Freedom to Video v{AppPaths.Version} {arch}) · {kstNow:yyyy-MM-dd HH:mm:ss} (+09:00)",
                            footerFont, XBrushes.Gray, new XRect(margin, fy, page.Width.Point - margin * 2 - 42, 12), XStringFormats.TopLeft);
                        gfx.DrawString($"p.{pageNum}", footerFont, XBrushes.Gray,
                            new XRect(page.Width.Point - margin - 40, fy, 40, 12), XStringFormats.TopRight);
                    }

                    // Header
                    gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)), 0, 0, page.Width.Point, 118);
                    gfx.DrawString("영상에 자유를", new XFont("Malgun Gothic", 22, XFontStyleEx.Bold),
                        XBrushes.White, new XRect(margin, 16, page.Width.Point - margin * 2, 30), XStringFormats.TopLeft);
                    gfx.DrawString($"교통 관련 영상을 위한 영상 시청툴 · 미디어 메타데이터 리포트 (v{AppPaths.Version} {arch})", new XFont("Malgun Gothic", 9),
                        new XSolidBrush(XColor.FromArgb(0xFF, 0xCB, 0x05)),
                        new XRect(margin, 48, page.Width.Point - margin * 2, 20), XStringFormats.TopLeft);
                    gfx.DrawString($"김현우 (개인 프로젝트) · {AppPaths.AuthorEmail}",
                        new XFont("Malgun Gothic", 8), XBrushes.White,
                        new XRect(margin, 66, page.Width.Point - margin * 2, 16), XStringFormats.TopLeft);
                    gfx.DrawString($"License: GPL-3.0 · KST: {kstNow:yyyy-MM-dd HH:mm:ss} (+09:00) · UTC: {utcNow:yyyy-MM-dd HH:mm:ss}Z",
                        new XFont("Malgun Gothic", 8), XBrushes.White,
                        new XRect(margin, 84, page.Width.Point - margin * 2, 16), XStringFormats.TopLeft);
                    DrawFooter();

                    y = 136;
                    var labelFont = new XFont("Malgun Gothic", 9);
                    var valueFont = new XFont("Malgun Gothic", 9);
                    var boldFont = new XFont("Malgun Gothic", 11, XFontStyleEx.Bold);

                    void EnsureRoom(double needed)
                    {
                        if (y + needed < page.Height.Point - 42) return;
                        gfx?.Dispose();
                        page = document.AddPage();
                        page.Size = PageSize.A4;
                        pageNum++;
                        gfx = XGraphics.FromPdfPage(page);
                        DrawFooter();
                        y = 40;
                    }

                    void Section(string title)
                    {
                        EnsureRoom(34);
                        gfx!.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xA4, 0x68, 0x1D)), margin, y, page.Width.Point - margin * 2, 2);
                        y += 6;
                        gfx.DrawString(title, boldFont, new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)),
                            new XRect(margin, y, page.Width.Point - margin * 2, 18), XStringFormats.TopLeft);
                        y += 22;
                    }

                    void Row(string label, string value)
                    {
                        double valWidth = page.Width.Point - margin * 2 - 150;
                        List<string> lines = Forensics.ForensicReferencePdfExporter.WrapLines(gfx!, value ?? "-", valueFont, valWidth);
                        for (int i = 0; i < lines.Count; i++)
                        {
                            EnsureRoom(18);
                            if (i == 0)
                            {
                                gfx!.DrawString(label, labelFont, new XSolidBrush(XColor.FromArgb(0x55, 0x55, 0x55)),
                                    new XRect(margin, y, 145, 16), XStringFormats.TopLeft);
                            }
                            gfx!.DrawString(lines[i], valueFont, XBrushes.Black,
                                new XRect(margin + 150, y, valWidth, 16), XStringFormats.TopLeft);
                            y += 15;
                        }
                        y += 1;
                    }

                    Section("파일 정보 / File information");
                    Row("파일명 / File name", metadata.FileName);
                    Row("파일 크기 / Size", metadata.FileSizeText + $" ({metadata.FileSize:N0} bytes)");
                    Row("생성 / Created", $"{metadata.Created:yyyy-MM-dd HH:mm:ss} (UTC {metadata.CreatedUtc:yyyy-MM-dd HH:mm:ss}Z)");
                    Row("수정 / Modified", $"{metadata.Modified:yyyy-MM-dd HH:mm:ss} (UTC {metadata.ModifiedUtc:yyyy-MM-dd HH:mm:ss}Z)");
                    Row("MD5", metadata.Md5);
                    Row("SHA-256", metadata.Sha256);
                    Row("전체 경로 / Path", metadata.FilePath);
                    y += 6;

                    Section("컨테이너 / Container");
                    Row("포맷 / Format", $"{metadata.ContainerFormat} ({metadata.ContainerLongName})");
                    Row("재생 시간 / Duration", metadata.DurationText);
                    Row("비트레이트 / Bitrate", metadata.BitrateText);
                    if (!string.IsNullOrWhiteSpace(metadata.ContainerCreationTime))
                        Row("컨테이너 생성시각", metadata.ContainerCreationTime);
                    Row("기록 앱 / Writer", metadata.WritingApplication);
                    y += 6;

                foreach (VideoStreamMetadata video in metadata.VideoStreams)
                {
                    Section($"비디오 스트림 / Video stream #{video.Index}");
                    Row("코덱 / Codec", $"{video.Codec} ({video.CodecLongName})");
                    Row("프로파일 / Profile", video.ProfileLevelText);
                    Row("해상도 / Resolution", video.ResolutionText);
                    Row("화면비 / Aspect", video.AspectRatio);
                    Row("프레임레이트 / FPS", $"{video.FpsText} ({video.FpsModeText})");
                    Row("비트레이트 / Bitrate", video.BitrateText);
                    Row("총 프레임 / Frames", $"{video.TotalFrames:N0}" + (video.TotalFramesEstimated ? " (추정/estimated)" : string.Empty));
                    Row("색공간 / Color", $"{video.ColorSpace} / {video.ColorRange} / {video.ColorTransfer}");
                    Row("픽셀 포맷 / Pixel", video.PixelFormat);
                    Row("회전 / Rotation", $"{video.Rotation}°");
                    y += 6;
                }

                foreach (AudioStreamMetadata audio in metadata.AudioStreams)
                {
                    Section($"오디오 스트림 / Audio stream #{audio.Index}");
                    Row("코덱 / Codec", audio.Codec);
                    Row("샘플레이트 / Rate", audio.SampleRateText);
                    Row("채널 / Channels", $"{audio.ChannelsText} ({audio.ChannelLayout})");
                    Row("비트레이트 / Bitrate", audio.BitrateText);
                    y += 6;
                }

                Section("부가 데이터 / Additional data");
                Row("GPS 텍스트 트랙", metadata.HasGps ? "있음 / present" : "없음 / absent");
                Row("G-Sensor 트랙", metadata.HasGSensor ? "있음 / present" : "없음 / absent");

                if (!string.IsNullOrWhiteSpace(metadata.MediaInfoText))
                {
                    Section("MediaInfo");
                    gfx?.Dispose();
                    page = document.AddPage();
                    page.Size = PageSize.A4;
                    gfx = XGraphics.FromPdfPage(page);
                    y = 40;
                    var mono = new XFont("Consolas", 7.5);
                    foreach (string line in metadata.MediaInfoText.Split('\n').Take(1200))
                    {
                        EnsureRoom(11);
                        gfx!.DrawString(line.TrimEnd(), mono, XBrushes.Black,
                            new XRect(margin, y, page.Width.Point - margin * 2, 10), XStringFormats.TopLeft);
                        y += 10;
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
    }

    internal static void EnsureFont()
    {
        if (_fontReady) return;
        lock (Sync)
        {
            if (_fontReady) return;
            try
            {
                GlobalFontSettings.FontResolver ??= new KoreanFontResolver();
            }
            catch (Exception ex)
            {
                AppLog.Warn("PDF font resolver setup failed: " + ex.Message);
            }
            _fontReady = true;
        }
    }
}
