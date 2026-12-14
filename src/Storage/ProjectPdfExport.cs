using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using Sheet_Music_App.Models;
using Windows.Storage;
using Windows.Storage.Streams;
using OutPdf = PdfSharp.Pdf;
using WinPdf = global::Windows.Data.Pdf;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// A page of an exported PDF, as the app shows it: which page of which piece's PDF, and its size as shown (its crop
    /// box, turned as the PDF turns it), in points.
    /// </summary>
    public sealed record ExportedPage(Piece Piece, PdfDocument Pdf, int PageIndex, double Width, double Height);

    /// <summary>
    /// Draws onto each page as it's exported, flattened into the page: for the drawings and annotations the app will
    /// have. <see cref="ProjectPdfExport"/> sets the graphics up so that, whatever the page's crop box or rotation in its
    /// PDF, (0, 0) is the top-left corner of the page as it's shown, y goes down, and units are points (1/72 inch):
    /// <see cref="ExportedPage.Width"/> by <see cref="ExportedPage.Height"/>. (Text needs a font resolver set up for
    /// PDFsharp first, e.g. <c>GlobalFontSettings.UseWindowsFontsUnderWindows</c>.)
    /// </summary>
    public interface IExportedPageOverlay
    {
        void Draw(XGraphics graphics, ExportedPage page);
    }

    /// <summary>What an export did. Each PDF named as "Piece title (file.pdf)".</summary>
    /// <param name="MissingPdfs">Not in the project's folder: left out.</param>
    /// <param name="UnreadablePdfs">Couldn't be read at all: left out.</param>
    /// <param name="PicturedPdfs">Couldn't be copied as they are (damaged in a way PDFsharp can't get past, say), so their pages are in
    /// as pictures of them, at <see cref="ProjectPdfExport.PictureDpi"/>.</param>
    public sealed record PdfExportResult(int PageCount, IReadOnlyList<string> MissingPdfs, IReadOnlyList<string> UnreadablePdfs,
        IReadOnlyList<string> PicturedPdfs);

    /// <summary>Export PDF couldn't make a PDF; the message says why, for the user.</summary>
    public sealed class PdfExportException : Exception
    {
        public PdfExportException(string message) : base(message) { }
    }

    /// <summary>
    /// Export PDF: the whole project as one PDF, as it's shown when opened. The pieces that aren't hidden, in order, and
    /// of each of their PDFs the pages its range keeps (all, if it isn't trimmed). Pages are copied from their PDFs as they
    /// are (sharp at any size, and small), each piece's first page bookmarked with its title. Anything drawn on them
    /// (<see cref="IExportedPageOverlay"/>) goes into the page itself.
    /// </summary>
    public static class ProjectPdfExport
    {
        public const string FileExtension = ".pdf";
        public const string FileTypeName = "PDF document";

        /// <summary>The resolution of a page put in as a picture, when its PDF can't be copied: crisp in print.</summary>
        public const double PictureDpi = 300;

        /// <param name="projectFolder">The folder with the project's pdfs folder.</param>
        /// <param name="overlay">What to draw on the pages, or null for nothing.</param>
        public static Task<PdfExportResult> ExportAsync(Project project, string projectFolder, string destinationPath,
            IExportedPageOverlay? overlay = null)
        {
            // A copy taken now, as the project page can go on changing its project while the file is written.
            var copy = ProjectArchive.Clone(project);
            return Task.Run(() => ExportAsyncCore(copy, projectFolder, destinationPath, overlay));
        }

        private static async Task<PdfExportResult> ExportAsyncCore(Project project, string projectFolder, string destinationPath,
            IExportedPageOverlay? overlay)
        {
            var pdfsFolder = Path.Combine(projectFolder, "pdfs");
            var missing = new List<string>();
            var unreadable = new List<string>();
            var pictured = new List<string>();
            // The PDFs pages are copied from: open until the export is saved.
            var sources = new List<OutPdf.PdfDocument>();

            using var output = new OutPdf.PdfDocument();
            // (Read before saving: PDFsharp won't say once it's saved.)
            int pageCount;
            output.Info.Title = project.Name;
            output.Info.Creator = "Sheet Music App";
            try
            {
                foreach (var piece in project.Pieces.Where(p => !p.IsHidden))
                {
                    OutPdf.PdfPage? firstPage = null;
                    foreach (var pdf in piece.Pdfs ?? new List<PdfDocument>())
                    {
                        var name = $"{ProjectArchive.DisplayTitle(piece)} ({pdf.FileName})";
                        var fileName = Path.GetFileName(pdf.FileName ?? string.Empty);
                        var path = Path.Combine(pdfsFolder, fileName);
                        if (fileName.Length == 0 || !File.Exists(path))
                        {
                            missing.Add(name);
                            continue;
                        }

                        var pages = CopyPages(output, sources, piece, pdf, path, overlay);
                        if (pages == null)
                        {
                            pages = await PicturePagesAsync(output, piece, pdf, path, overlay);
                            if (pages == null) unreadable.Add(name);
                            else pictured.Add(name);
                        }
                        firstPage ??= pages?.FirstOrDefault();
                    }
                    if (firstPage != null) output.Outlines.Add(ProjectArchive.DisplayTitle(piece), firstPage, true);
                }

                pageCount = output.PageCount;
                if (pageCount == 0)
                {
                    throw new PdfExportException("There's nothing to export: none of the pieces that aren't hidden has a PDF that could be read.");
                }

                var tempPath = destinationPath + ".tmp";
                try
                {
                    output.Save(tempPath);
                    File.Move(tempPath, destinationPath, overwrite: true);
                }
                catch
                {
                    ProjectArchive.TryDeleteFile(tempPath);
                    throw;
                }
            }
            catch
            {
                // The file picker can leave an empty file where the PDF was to go, which is no use to anyone.
                ProjectArchive.TryDeleteEmptyFile(destinationPath);
                throw;
            }
            finally
            {
                foreach (var source in sources) source.Dispose();
            }

            return new PdfExportResult(pageCount, missing, unreadable, pictured);
        }

        /// <summary>
        /// Copies a PDF's shown pages into the export as they are, drawing the overlay on each. Null if PDFsharp can't
        /// read it (it needs a password to open, or is damaged in a way PDFsharp can't get past): nothing is added then. (PDFs
        /// that only restrict editing or copying are copied as they are.)
        /// </summary>
        private static List<OutPdf.PdfPage>? CopyPages(OutPdf.PdfDocument output, List<OutPdf.PdfDocument> sources, Piece piece,
            PdfDocument pdf, string path, IExportedPageOverlay? overlay)
        {
            OutPdf.PdfDocument source;
            try
            {
                source = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Can't copy the pages of {path}: {ex.Message}");
                return null;
            }
            sources.Add(source);
            if (source.PageCount == 0) return null;

            var pages = new List<OutPdf.PdfPage>();
            foreach (var index in PageRanges.PageIndexesToShow(pdf.PageRange, source.PageCount))
            {
                var page = output.AddPage(source.Pages[index]);
                pages.Add(page);
                if (overlay != null) DrawOverlay(page, overlay, piece, pdf, index);
            }
            return pages;
        }

        /// <summary>
        /// Draws the overlay on a copied page, in the page-as-shown coordinates <see cref="IExportedPageOverlay"/>
        /// promises: from the page's PDF space, through its crop box and rotation.
        /// </summary>
        private static void DrawOverlay(OutPdf.PdfPage page, IExportedPageOverlay overlay, Piece piece, PdfDocument pdf, int index)
        {
            var shown = ShownBox(page);
            var rotation = ((page.Rotate % 360) + 360) % 360;
            // Turned a quarter, the page is shown as tall as its box is wide.
            bool turned = rotation is 90 or 270;
            var exported = new ExportedPage(piece, pdf, index, turned ? shown.Height : shown.Width, turned ? shown.Width : shown.Height);

            using var graphics = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            graphics.MultiplyTransform(ShownToGraphics(page, shown, rotation));
            overlay.Draw(graphics, exported);
        }

        /// <summary>The part of the page that's shown: its crop box, or its media box if it has none, in PDF space.</summary>
        private static XRect ShownBox(OutPdf.PdfPage page)
        {
            var box = page.Elements.ContainsKey("/CropBox") ? page.CropBox : page.MediaBox;
            var media = page.MediaBox;
            // (A crop box only shows what's inside the media box.)
            double left = Math.Max(box.X1, media.X1), bottom = Math.Max(box.Y1, media.Y1);
            double right = Math.Min(box.X2, media.X2), top = Math.Min(box.Y2, media.Y2);
            return new XRect(left, bottom, Math.Max(0, right - left), Math.Max(0, top - bottom));
        }

        /// <summary>
        /// The transform from page-as-shown coordinates (top-left origin, y down, points) to the coordinates PDFsharp's
        /// graphics start with on the page.
        /// </summary>
        /// <param name="shown">The shown part of the page (<see cref="ShownBox"/>), in PDF space.</param>
        /// <param name="rotation">The page's rotation: 0, 90, 180 or 270, clockwise as shown.</param>
        internal static XMatrix ShownToGraphics(OutPdf.PdfPage page, XRect shown, int rotation)
        {
            double w = shown.Width, h = shown.Height;
            var media = page.MediaBox;

            XPoint Map(double x, double y)
            {
                // As shown, to the shown box unturned (y down from its top)...
                var (u, v) = rotation switch
                {
                    90 => (y, h - x),
                    180 => (w - x, h - y),
                    270 => (w - y, x),
                    _ => (x, y),
                };
                // ...to PDF space (y up)...
                double pdfX = shown.X + u, pdfY = shown.Y + h - v;
                // ...to PDFsharp's graphics: y turned down, from the media box's height (where it doesn't start at 0, 0,
                // PDFsharp still starts from 0, 0, not the box's corner).
                return new XPoint(pdfX, media.Height - pdfY);
            }

            var origin = Map(0, 0);
            var alongX = Map(1, 0);
            var alongY = Map(0, 1);
            return new XMatrix(alongX.X - origin.X, alongX.Y - origin.Y, alongY.X - origin.X, alongY.Y - origin.Y, origin.X, origin.Y);
        }

        /// <summary>
        /// Puts a PDF's shown pages in as pictures of them, rendered by Windows (which reads PDFs PDFsharp can't), with
        /// the overlay drawn on each. Null if Windows can't read it either.
        /// </summary>
        private static async Task<List<OutPdf.PdfPage>?> PicturePagesAsync(OutPdf.PdfDocument output, Piece piece, PdfDocument pdf,
            string path, IExportedPageOverlay? overlay)
        {
            WinPdf.PdfDocument source;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                source = await WinPdf.PdfDocument.LoadFromFileAsync(file);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Can't read {path}: {ex.Message}");
                return null;
            }
            if (source.PageCount == 0) return null;

            var pages = new List<OutPdf.PdfPage>();
            foreach (var index in PageRanges.PageIndexesToShow(pdf.PageRange, (int)source.PageCount))
            {
                using var sourcePage = source.GetPage((uint)index);
                // Windows gives the page's size as shown in DIPs (1/96 inch).
                double width = sourcePage.Size.Width * 72 / 96, height = sourcePage.Size.Height * 72 / 96;
                using var picture = new InMemoryRandomAccessStream();
                await sourcePage.RenderToStreamAsync(picture, new WinPdf.PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Round(sourcePage.Size.Width * PictureDpi / 96),
                    BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                });

                var page = output.AddPage();
                page.Width = XUnit.FromPoint(width);
                page.Height = XUnit.FromPoint(height);
                using (var graphics = XGraphics.FromPdfPage(page))
                using (var stream = picture.AsStreamForRead())
                using (var image = XImage.FromStream(stream))
                {
                    graphics.DrawImage(image, 0, 0, width, height);
                    overlay?.Draw(graphics, new ExportedPage(piece, pdf, index, width, height));
                }
                pages.Add(page);
            }
            return pages;
        }
    }
}
