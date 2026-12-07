using System.Globalization;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace FreedomToVideo.SbomTool;

internal sealed class KoreanFontResolver : IFontResolver
{
    private const string Regular = "Malgun#regular";
    private const string Bold = "Malgun#bold";

    public byte[]? GetFont(string faceName)
    {
        string file = faceName == Bold ? "malgunbd.ttf" : "malgun.ttf";
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        => new(isBold ? Bold : Regular);
}

public static class SbomPdfGenerator
{
    private static readonly object Sync = new();
    private static bool _fontReady;

    public static void Generate(BomDocument bom, string outputPath)
    {
        EnsureFont();
        lock (Sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            using var document = new PdfDocument();
            document.Info.Title = "SBOM Report - 영상에 자유를";
            document.Info.Author = bom.Author;
            document.Info.Subject = "CycloneDX 1.5 Software Bill of Materials";
            document.Info.Creator = "FreedomToVideo.SbomTool";

            PdfPage page = NewPage(document);
            XGraphics gfx = XGraphics.FromPdfPage(page);
            double margin = 34;
            double y = DrawHeader(gfx, page, bom);

            var titleFont = new XFont("Malgun Gothic", 15, XFontStyleEx.Bold);
            var bodyFont = new XFont("Malgun Gothic", 8.2);
            var boldFont = new XFont("Malgun Gothic", 8.2, XFontStyleEx.Bold);
            var monoFont = new XFont("Consolas", 7.2);
            var smallFont = new XFont("Malgun Gothic", 7.2);

            gfx.DrawString("소프트웨어 구성 요소 목록 (Software Bill of Materials)", titleFont,
                new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)),
                new XRect(margin, y, page.Width.Point - margin * 2, 24), XStringFormats.TopLeft);
            y += 26;
            gfx.DrawString($"CycloneDX {bom.SpecVersion} · 생성 {bom.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss} · 구성요소 {bom.Components.Count}개",
                bodyFont, XBrushes.DimGray, new XRect(margin, y, page.Width.Point - margin * 2, 14), XStringFormats.TopLeft);
            y += 22;

            // Summary cards
            double cardWidth = (page.Width.Point - margin * 2 - 20) / 3;
            DrawCard(gfx, margin, y, cardWidth, 46, "응용프로그램", $"{bom.AppName}\nv{bom.AppVersion}", bodyFont, boldFont);
            DrawCard(gfx, margin + cardWidth + 10, y, cardWidth, 46, "제작자", $"{bom.Author}\n{bom.Email}", bodyFont, boldFont);
            DrawCard(gfx, margin + (cardWidth + 10) * 2, y, cardWidth, 46, "라이선스", "GNU GPL v3.0 (GPL-3.0)\n전체 소스코드 공개", bodyFont, boldFont);
            y += 60;

            double[] widths = { 26, 170, 70, 105, 50, 168 };
            string[] headers = { "#", "Component", "Version", "License", "Type", "Package URL (PURL)" };
            void DrawTableHeader()
            {
                double x = margin;
                double headerHeight = 22;
                gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)), margin, y,
                    page.Width.Point - margin * 2, headerHeight);
                for (int i = 0; i < headers.Length; i++)
                {
                    gfx.DrawString(headers[i], boldFont, XBrushes.White,
                        new XRect(x + 3, y + 5, widths[i] - 6, 14), XStringFormats.TopLeft);
                    x += widths[i];
                }
                y += headerHeight;
            }

            DrawTableHeader();
            bool alternate = false;
            int index = 0;

            foreach (BomComponent component in bom.Components)
            {
                index++;
                string[] nameLines = Wrap(gfx, component.Name, bodyFont, widths[1] - 6);
                string[] purlLines = Wrap(gfx, component.Purl ?? "-", monoFont, widths[5] - 6);
                string[] licLines = Wrap(gfx, component.License, smallFont, widths[3] - 6);
                int lineCount = Math.Max(1, Math.Max(nameLines.Length, Math.Max(purlLines.Length, licLines.Length)));
                double rowHeight = 5 + lineCount * 10.5;

                if (y + rowHeight > page.Height.Point - 46)
                {
                    gfx.Dispose();
                    page = NewPage(document);
                    gfx = XGraphics.FromPdfPage(page);
                    y = 34;
                    gfx.DrawString("SBOM Report · 영상에 자유를 · continued", boldFont,
                        new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)),
                        new XRect(margin, y, page.Width.Point - margin * 2, 14), XStringFormats.TopLeft);
                    y += 20;
                    DrawTableHeader();
                    alternate = false;
                }

                if (alternate)
                    gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xF3, 0xF6, 0xFA)), margin, y,
                        page.Width.Point - margin * 2, rowHeight);
                alternate = !alternate;

                gfx.DrawLine(new XPen(XColor.FromArgb(0xD9, 0xE0, 0xE8), 0.5), margin, y,
                    page.Width.Point - margin, y);

                double cx = margin;
                DrawLines(gfx, index.ToString(CultureInfo.InvariantCulture), bodyFont, cx + 3, y + 3, widths[0] - 6);
                cx += widths[0];
                DrawLines(gfx, nameLines, bodyFont, cx + 3, y + 3, widths[1] - 6);
                cx += widths[1];
                DrawLines(gfx, component.Version, bodyFont, cx + 3, y + 3, widths[2] - 6);
                cx += widths[2];
                DrawLines(gfx, licLines, smallFont, cx + 3, y + 3, widths[3] - 6);
                cx += widths[3];
                DrawLines(gfx, component.Type, smallFont, cx + 3, y + 3, widths[4] - 6);
                cx += widths[4];
                DrawLines(gfx, purlLines, monoFont, cx + 3, y + 3, widths[5] - 6);

                y += rowHeight;
            }

            gfx.Dispose();

            int totalPages = document.Pages.Count;
            for (int i = 0; i < totalPages; i++)
            {
                PdfPage footerPage = document.Pages[i];
                using XGraphics footer = XGraphics.FromPdfPage(footerPage, XGraphicsPdfPageOptions.Append);
                DrawFooter(footer, footerPage, i + 1, totalPages);
            }

            document.Save(outputPath);
        }
    }

    private static PdfPage NewPage(PdfDocument document)
    {
        PdfPage page = document.AddPage();
        page.Size = PageSize.A4;
        return page;
    }

    private static double DrawHeader(XGraphics gfx, PdfPage page, BomDocument bom)
    {
        double height = 108;
        gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)), 0, 0, page.Width.Point, height);
        gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xFF, 0xCB, 0x05)), 0, height - 4, page.Width.Point, 4);

        gfx.DrawString("영상에 자유를", new XFont("Malgun Gothic", 22, XFontStyleEx.Bold),
            XBrushes.White, new XRect(34, 18, page.Width.Point - 68, 32), XStringFormats.TopLeft);
        gfx.DrawString("Freedom to Video - Traffic Video Analysis Player · Software Bill of Materials (SBOM)",
            new XFont("Malgun Gothic", 9), new XSolidBrush(XColor.FromArgb(0xFF, 0xCB, 0x05)),
            new XRect(34, 52, page.Width.Point - 68, 18), XStringFormats.TopLeft);
        gfx.DrawString($"{bom.Author} (개인 프로젝트) · {bom.Email}",
            new XFont("Malgun Gothic", 8), XBrushes.White,
            new XRect(34, 72, page.Width.Point - 68, 14), XStringFormats.TopLeft);
        gfx.DrawString("License: GNU General Public License v3.0 (GPL-3.0) · Build date: " + bom.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            new XFont("Malgun Gothic", 8), XBrushes.White,
            new XRect(34, 87, page.Width.Point - 68, 14), XStringFormats.TopLeft);
        return height + 18;
    }

    private static void DrawCard(XGraphics gfx, double x, double y, double width, double height,
        string title, string value, XFont body, XFont bold)
    {
        gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xF3, 0xF6, 0xFA)), x, y, width, height);
        gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(0xA4, 0x68, 0x1D)), x, y, 3, height);
        gfx.DrawString(title, bold, new XSolidBrush(XColor.FromArgb(0x00, 0x54, 0xA6)),
            new XRect(x + 9, y + 4, width - 14, 12), XStringFormats.TopLeft);
        string[] lines = value.Split('\n');
        double lineY = y + 17;
        foreach (string line in lines)
        {
            gfx.DrawString(line, body, XBrushes.Black, new XRect(x + 9, lineY, width - 14, 12), XStringFormats.TopLeft);
            lineY += 11;
        }
    }

    private static void DrawFooter(XGraphics gfx, PdfPage page, int number, int total)
    {
        var font = new XFont("Malgun Gothic", 7.5);
        gfx.DrawLine(new XPen(XColor.FromArgb(0xD9, 0xE0, 0xE8), 0.5), 34, page.Height.Point - 30,
            page.Width.Point - 34, page.Height.Point - 30);
        gfx.DrawString("영상에 자유를 · GPL-3.0 · 오프라인 SBOM 리포트", font, XBrushes.Gray,
            new XRect(34, page.Height.Point - 24, 400, 12), XStringFormats.TopLeft);
        gfx.DrawString($"Page {number} / {total}", font, XBrushes.Gray,
            new XRect(page.Width.Point - 124, page.Height.Point - 24, 90, 12), XStringFormats.TopRight);
    }

    private static void DrawLines(XGraphics gfx, string text, XFont font, double x, double y, double width)
        => DrawLines(gfx, Wrap(gfx, text, font, width), font, x, y, width);

    private static void DrawLines(XGraphics gfx, string[] lines, XFont font, double x, double y, double width)
    {
        for (int i = 0; i < lines.Length; i++)
            gfx.DrawString(lines[i], font, XBrushes.Black, new XRect(x, y + i * 10.5, width, 10.5), XStringFormats.TopLeft);
    }

    private static string[] Wrap(XGraphics gfx, string text, XFont font, double width)
    {
        if (string.IsNullOrEmpty(text)) return new[] { "" };
        var lines = new List<string>();
        foreach (string paragraph in text.Replace("\r", "").Split('\n'))
        {
            string remaining = paragraph;
            while (remaining.Length > 0)
            {
                int count = remaining.Length;
                while (count > 1 && gfx.MeasureString(remaining[..count], font).Width > width) count--;
                lines.Add(remaining[..count]);
                remaining = remaining[count..];
            }
            if (paragraph.Length == 0) lines.Add("");
        }
        return lines.Count == 0 ? new[] { "" } : lines.ToArray();
    }

    private static void EnsureFont()
    {
        if (_fontReady) return;
        lock (Sync)
        {
            if (_fontReady) return;
            GlobalFontSettings.FontResolver ??= new KoreanFontResolver();
            _fontReady = true;
        }
    }
}
