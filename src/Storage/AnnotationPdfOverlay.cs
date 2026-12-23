using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Sheet_Music_App.Ink;
using Sheet_Music_App.Models;
using Windows.Foundation;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// The project's annotations, drawn into the pages of an exported (or printed) PDF: flattened into each page, as they
    /// are on screen. Ink is filled as the same shapes the app draws (<see cref="InkGeometry"/>), with highlighters under
    /// the pens and each highlighter color filled once, so it looks the same on paper. Text is drawn as text (it can be
    /// searched and copied), broken into lines just where the screen does.
    /// </summary>
    public sealed class AnnotationPdfOverlay : IExportedPageOverlay
    {
        // Ink is in page DIPs (1/96 inch, as Windows gives a page's size); the export draws in points (1/72 inch).
        private const double PointsPerDip = 72.0 / 96.0;

        private sealed record Fill(XColor Color, IReadOnlyList<Point[]> Polygons);

        // A text box, laid out: its lines, and the size of the whole of it.
        private sealed record Text(TextBoxItem Box, Size Size, double Radius, IReadOnlyList<TextBoxLine> Lines);

        // Each page's ink, ready to fill: highlighters (merged per color) first, then the pens, in drawing order.
        private readonly Dictionary<(Guid PdfId, int PageIndex), List<Fill>> _pages;
        // Each page's text boxes, over its ink.
        private readonly Dictionary<(Guid PdfId, int PageIndex), List<Text>> _texts;

        private AnnotationPdfOverlay(Dictionary<(Guid, int), List<Fill>> pages, Dictionary<(Guid, int), List<Text>> texts)
        {
            _pages = pages;
            _texts = texts;
        }

        /// <summary>Whether there's anything to draw (if not, the export needn't be given an overlay).</summary>
        public bool IsEmpty => _pages.Count == 0 && _texts.Count == 0;

        /// <summary>
        /// Reads the ink and text boxes of the project's pages from its folder (as last saved: save first). Call it on the UI
        /// thread, which text is measured on; the rest is done off it. A page whose ink, or a PDF whose text, can't be read
        /// is exported without it.
        /// </summary>
        public static async Task<AnnotationPdfOverlay> LoadAsync(Project project, string projectFolder)
        {
            var (pages, boxes) = await Task.Run(async () => (await LoadInkAsync(project, projectFolder), LoadText(project, projectFolder)));
            var texts = new Dictionary<(Guid, int), List<Text>>();
            foreach (var (page, items) in boxes)
            {
                texts[page] = items.Select(box =>
                {
                    var layout = TextBoxLayout.Of(box);
                    return new Text(box, layout.Size, layout.Radius, layout.Lines);
                }).ToList();
            }
            if (texts.Count > 0) PdfFonts.Install();
            return new AnnotationPdfOverlay(pages, texts);
        }

        private static Dictionary<(Guid, int), List<TextBoxItem>> LoadText(Project project, string projectFolder)
        {
            var pages = new Dictionary<(Guid, int), List<TextBoxItem>>();
            foreach (var pdfId in project.Pieces.SelectMany(p => p.Pdfs).Select(p => p.Id).Distinct())
            {
                foreach (var page in AnnotationFile.TryRead(AnnotationStore.TextFilePath(projectFolder, pdfId))?.Pages ?? new())
                {
                    if (page.TextBoxes.Count > 0) pages[(pdfId, page.Page)] = page.TextBoxes;
                }
            }
            return pages;
        }

        private static async Task<Dictionary<(Guid, int), List<Fill>>> LoadInkAsync(Project project, string projectFolder)
        {
            var pages = new Dictionary<(Guid, int), List<Fill>>();
            foreach (var pdfId in project.Pieces.SelectMany(p => p.Pdfs).Select(p => p.Id).Distinct())
            {
                var folder = AnnotationStore.InkFolder(projectFolder, pdfId);
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.GetFiles(folder, "*" + AnnotationStore.InkFileExtension))
                {
                    if (AnnotationStore.PageFromInkFileName(Path.GetFileName(file)) is not int page) continue;
                    var container = await AnnotationStore.ReadInkFileAsync(file);
                    if (container == null) continue;
                    var strokes = container.GetStrokes().ToList();
                    if (strokes.Count == 0) continue;

                    var fills = new List<Fill>();
                    foreach (var group in strokes.Where(InkGeometry.IsHighlighter).GroupBy(s => InkRendering.ColorKey(s.DrawingAttributes.Color)))
                    {
                        var first = group.First();
                        fills.Add(new Fill(ToXColor(first.DrawingAttributes.Color, InkGeometry.Opacity(first)), group.SelectMany(InkGeometry.Outline).ToList()));
                    }
                    foreach (var stroke in strokes.Where(s => !InkGeometry.IsHighlighter(s)))
                    {
                        fills.Add(new Fill(ToXColor(stroke.DrawingAttributes.Color, InkGeometry.Opacity(stroke)), InkGeometry.Outline(stroke)));
                    }
                    pages[(pdfId, page)] = fills;
                }
            }
            return pages;
        }

        public void Draw(XGraphics graphics, ExportedPage page)
        {
            var key = (page.Pdf.Id, page.PageIndex);
            var fills = _pages.TryGetValue(key, out var ink) ? ink : new List<Fill>();
            var texts = _texts.TryGetValue(key, out var boxes) ? boxes : new List<Text>();
            if (fills.Count == 0 && texts.Count == 0) return;
            var state = graphics.Save();
            graphics.ScaleTransform(PointsPerDip);
            foreach (var fill in fills)
            {
                // All of a fill's shapes as one path, filled once with the nonzero rule: where they overlap is filled
                // once, so a see-through color stays one even tint (as on screen).
                var path = new XGraphicsPath { FillMode = XFillMode.Winding };
                foreach (var polygon in fill.Polygons)
                {
                    if (polygon.Length < 3) continue;
                    path.AddPolygon(polygon.Select(p => new XPoint(p.X, p.Y)).ToArray());
                    path.CloseFigure();
                }
                graphics.DrawPath(new XSolidBrush(fill.Color), path);
            }
            foreach (var text in texts) DrawText(graphics, text);
            graphics.Restore(state);
        }

        private static void DrawText(XGraphics graphics, Text text)
        {
            var (box, look) = (text.Box, text.Box.Look);
            if (look.Background != null)
            {
                DrawBox(graphics, text, 0, null, new XSolidBrush(ToXColor(PenPreset.ParseColor(look.Background), look.BackgroundOpacity)));
            }
            if (look.Border != TextBoxBorder.None)
            {
                // (On screen the line is all inside the box; a PDF's is centered on its edge.)
                var pen = new XPen(ToXColor(PenPreset.ParseColor(look.BorderColor), 1), look.BorderWidth);
                if (look.BorderDashed) pen.DashPattern = new[] { TextBoxLayout.DashLength, TextBoxLayout.DashGap };
                DrawBox(graphics, text, look.BorderWidth / 2, pen, null);
            }

            var brush = new XSolidBrush(ToXColor(PenPreset.ParseColor(look.Color), look.Opacity));
            var family = PdfFonts.Family(look.Font);
            var style = (look.Bold ? XFontStyleEx.Bold : 0) | (look.Italic ? XFontStyleEx.Italic : 0);
            var options = new XPdfFontOptions(PdfFontEncoding.Unicode);
            foreach (var line in text.Lines)
            {
                if (line.Text.Length == 0) continue;
                var x = box.X + line.X;
                foreach (var run in PdfFonts.Runs(line.Text, family, look.Bold, look.Italic))
                {
                    var font = new XFont(run.Family, look.SizeInDips, style, options);
                    graphics.DrawString(run.Text, font, brush, new XPoint(x, box.Y + line.Baseline), XStringFormats.BaseLineLeft);
                    x += graphics.MeasureString(run.Text, font).Width;
                }
                if (look.Underline)
                {
                    graphics.DrawRectangle(brush, box.X + line.X, box.Y + line.Baseline + TextBoxLayout.UnderlineOffset(look), line.Width, TextBoxLayout.UnderlineThickness(look));
                }
            }
        }

        private static void DrawBox(XGraphics graphics, Text text, double inset, XPen? pen, XBrush? brush)
        {
            var area = new XRect(text.Box.X + inset, text.Box.Y + inset, Math.Max(0, text.Size.Width - 2 * inset), Math.Max(0, text.Size.Height - 2 * inset));
            // (The corner's size is given as its whole ellipse's.)
            var corner = Math.Min(Math.Max(0, text.Radius - inset) * 2, Math.Min(area.Width, area.Height));
            if (corner > 0) graphics.DrawRoundedRectangle(pen, brush, area, new XSize(corner, corner));
            else graphics.DrawRectangle(pen, brush, area);
        }

        private static XColor ToXColor(Windows.UI.Color color, double opacity) =>
            XColor.FromArgb((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), color.R, color.G, color.B);
    }
}
