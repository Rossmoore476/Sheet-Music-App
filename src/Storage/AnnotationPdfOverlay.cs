using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PdfSharp.Drawing;
using Sheet_Music_App.Ink;
using Sheet_Music_App.Models;
using Windows.Foundation;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// The project's annotations, drawn into the pages of an exported (or printed) PDF: flattened into each page, as they
    /// are on screen. Ink is filled as the same shapes the app draws (<see cref="InkGeometry"/>), with highlighters under
    /// the pens and each highlighter color filled once, so it looks the same on paper.
    /// </summary>
    public sealed class AnnotationPdfOverlay : IExportedPageOverlay
    {
        // Ink is in page DIPs (1/96 inch, as Windows gives a page's size); the export draws in points (1/72 inch).
        private const double PointsPerDip = 72.0 / 96.0;

        private sealed record Fill(XColor Color, IReadOnlyList<Point[]> Polygons);

        // Each page's ink, ready to fill: highlighters (merged per color) first, then the pens, in drawing order.
        private readonly Dictionary<(Guid PdfId, int PageIndex), List<Fill>> _pages;

        private AnnotationPdfOverlay(Dictionary<(Guid, int), List<Fill>> pages)
        {
            _pages = pages;
        }

        /// <summary>Whether there's any ink to draw (if not, the export needn't be given an overlay).</summary>
        public bool IsEmpty => _pages.Count == 0;

        /// <summary>
        /// Reads the ink of the project's pages from its folder (as last saved: save first). Safe off the UI thread.
        /// A page whose ink can't be read is exported without it.
        /// </summary>
        public static async Task<AnnotationPdfOverlay> LoadAsync(Project project, string projectFolder)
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
            return new AnnotationPdfOverlay(pages);
        }

        public void Draw(XGraphics graphics, ExportedPage page)
        {
            if (!_pages.TryGetValue((page.Pdf.Id, page.PageIndex), out var fills)) return;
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
            graphics.Restore(state);
        }

        private static XColor ToXColor(Windows.UI.Color color, double opacity) =>
            XColor.FromArgb((int)Math.Round(255 * Math.Clamp(opacity, 0, 1)), color.R, color.G, color.B);
    }
}
