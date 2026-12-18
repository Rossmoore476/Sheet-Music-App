using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Printing;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Graphics.Printing;
using Windows.Storage;
using Windows.Storage.Streams;
using WinRT.Interop;
using WinPdf = global::Windows.Data.Pdf;

namespace Sheet_Music_App
{
    /// <summary>
    /// Print: the project as Export PDF makes it (the same pages, and anything drawn on them once there's drawing), in
    /// Windows' print dialog, with its preview, printer, copies and page choices. The PDF is made in a temporary file and
    /// its pages are drawn for the printer from there, as pictures at up to <see cref="MaxPrintDpi"/>.
    /// </summary>
    internal static class ProjectPrinting
    {
        // Sharp for printed music, and a Letter page is still only about 33 MB as a picture: every page to be printed
        // is drawn before printing starts (Windows asks for them all at once), so this is what a long project costs.
        private const double MaxPrintDpi = 300;

        // The print dialog is the window's: one print at a time.
        private static bool s_printing;

        /// <summary>Whether Print can do anything now (not while a print is already being set up).</summary>
        public static bool IsBusy => s_printing;

        /// <summary>
        /// Prints the project: makes its PDF, says if any PDFs had to be left out, then shows the print dialog. Returns
        /// once the print has gone to the printer or been cancelled. Problems are told to the user over the owner.
        /// </summary>
        public static async Task PrintAsync(FrameworkElement owner, LocalFolderStorage storage, Project project)
        {
            if (s_printing || App.AppWindow == null) return;
            if (!PrintManager.IsSupported())
            {
                await Dialogs.ShowMessageAsync(owner, "Can't print", "Printing isn't available on this PC.");
                return;
            }

            s_printing = true;
            string? pdfPath = null;
            try
            {
                DeleteOldPrintFiles();
                string projectFolder;
                try
                {
                    // Finding the project's folder reads every project.json: off the UI thread.
                    projectFolder = await Task.Run(() => storage.GetProjectFolderPath(project));
                }
                catch (Exception ex)
                {
                    await Dialogs.ShowMessageAsync(owner, "Couldn't print the project", "The project's folder couldn't be found. " + ex.Message);
                    return;
                }

                Directory.CreateDirectory(PrintFolder);
                pdfPath = Path.Combine(PrintFolder, Guid.NewGuid().ToString("N") + ProjectPdfExport.FileExtension);
                PdfExportResult result;
                WinPdf.PdfDocument pdf;
                try
                {
                    // With the annotations, as Export PDF has them.
                    var annotations = await Task.Run(() => AnnotationPdfOverlay.LoadAsync(project, projectFolder));
                    result = await ProjectPdfExport.ExportAsync(project, projectFolder, pdfPath, annotations.IsEmpty ? null : annotations);
                    pdf = await WinPdf.PdfDocument.LoadFromFileAsync(await StorageFile.GetFileFromPathAsync(pdfPath));
                }
                catch (PdfExportException)
                {
                    // (Its only one: no pages at all.)
                    await Dialogs.ShowMessageAsync(owner, "Nothing to print",
                        "None of the pieces that aren't hidden has a PDF that could be read.");
                    return;
                }
                catch (Exception ex)
                {
                    await Dialogs.ShowMessageAsync(owner, "Couldn't print the project", ex.Message);
                    return;
                }

                if (!await ConfirmLeftOutAsync(owner, result)) return;

                var job = new PrintJob(owner, project.Name, pdf);
                await job.RunAsync();
            }
            finally
            {
                s_printing = false;
                if (pdfPath != null) TryDelete(pdfPath);
            }
        }

        /// <summary>
        /// If any PDFs had to be left out (not in the project's folder, or unreadable), says which and asks whether to
        /// print the rest.
        /// </summary>
        private static async Task<bool> ConfirmLeftOutAsync(FrameworkElement owner, PdfExportResult result)
        {
            var leftOut = result.MissingPdfs.Concat(result.UnreadablePdfs).ToList();
            if (leftOut.Count == 0) return true;

            var text = "These PDFs couldn't be found or read, so they won't be printed:\n"
                + string.Join("\n", leftOut.Select(pdf => "• " + pdf));
            var dialog = Dialogs.Create(owner, "Some music is missing", Dialogs.Text(text), "Print the rest", "Cancel");
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        // Where the PDFs being printed are made. Each is deleted when its print is done; any a crash left behind go the
        // next time.
        private static string PrintFolder => Path.Combine(Path.GetTempPath(), "Sheet Music App", "Print");

        private static void DeleteOldPrintFiles()
        {
            if (!Directory.Exists(PrintFolder)) return;
            foreach (var file in Directory.EnumerateFiles(PrintFolder)) TryDelete(file);
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                // (Still open, say: it goes next time.)
                Debug.WriteLine($"Couldn't delete {path}: {ex.Message}");
            }
        }

        /// <summary>
        /// One trip through the print dialog: hands Windows the PDF's pages, each fitted to the printable area of the
        /// paper chosen and centred on it, for the preview and then for the printer.
        /// </summary>
        private sealed class PrintJob
        {
            private readonly FrameworkElement _owner;
            private readonly string _title;
            private WinPdf.PdfDocument? _pdf;
            private readonly DispatcherQueue _dispatcher;
            private readonly PrintDocument _document = new();
            private readonly IPrintDocumentSource _source;
            private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // The paper and its printable area, from the options chosen (Paginate).
            private PrintPageDescription _paper;
            // The preview's pages, made as the dialog asks for them; made again when the options change.
            private readonly Dictionary<int, FrameworkElement> _previewPages = new();
            // Bumped when the options change, so a preview page still being drawn for the old ones is dropped.
            private int _layout;

            private PrintManager? _manager;

            public PrintJob(FrameworkElement owner, string title, WinPdf.PdfDocument pdf)
            {
                _owner = owner;
                _title = string.IsNullOrWhiteSpace(title) ? "Sheet music" : title;
                _pdf = pdf;
                _dispatcher = DispatcherQueue.GetForCurrentThread();
                // (Read here, on the UI thread: Windows asks for it from another.)
                _source = _document.DocumentSource;
                _document.Paginate += Document_Paginate;
                _document.GetPreviewPage += Document_GetPreviewPage;
                _document.AddPages += Document_AddPages;
            }

            private int PageCount => (int)(_pdf?.PageCount ?? 0);

            /// <summary>Shows the print dialog; done once the print has been sent or cancelled.</summary>
            public async Task RunAsync()
            {
                var window = WindowNative.GetWindowHandle(App.AppWindow);
                _manager = PrintManagerInterop.GetForWindow(window);
                _manager.PrintTaskRequested += Manager_PrintTaskRequested;
                try
                {
                    if (!await PrintManagerInterop.ShowPrintUIForWindowAsync(window)) Finish();
                }
                catch (Exception ex)
                {
                    Finish();
                    await Dialogs.ShowMessageAsync(_owner, "Couldn't print the project", ex.Message);
                }
                await _done.Task;
            }

            private void Manager_PrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs args)
            {
                var task = args.Request.CreatePrintTask(_title, sourceRequested => sourceRequested.SetSource(_source));
                // Pages: all, or the ones typed (Document_AddPages prints those).
                task.Options.PageRangeOptions.AllowAllPages = true;
                task.Options.PageRangeOptions.AllowCustomSetOfPages = true;
                task.Options.PageRangeOptions.AllowCurrentPage = false;
                var shown = task.Options.DisplayedOptions;
                if (!shown.Contains(StandardPrintTaskOptions.CustomPageRanges)) shown.Add(StandardPrintTaskOptions.CustomPageRanges);
                // (Raised off the UI thread.)
                task.Completed += (_, _) => _dispatcher.TryEnqueue(Finish);
            }

            private void Finish()
            {
                if (_manager != null) _manager.PrintTaskRequested -= Manager_PrintTaskRequested;
                _manager = null;
                _previewPages.Clear();
                // (The PDF lets go of its file once it's collected.)
                _pdf = null;
                _done.TrySetResult();
            }

            private void Document_Paginate(object sender, PaginateEventArgs e)
            {
                _paper = e.PrintTaskOptions.GetPageDescription(0);
                _layout++;
                _previewPages.Clear();
                _document.SetPreviewPageCount(PageCount, PreviewPageCountType.Final);
            }

            private void Document_GetPreviewPage(object sender, GetPreviewPageEventArgs e)
            {
                var index = e.PageNumber - 1;
                if (_previewPages.TryGetValue(index, out var page))
                {
                    _document.SetPreviewPage(e.PageNumber, page);
                    return;
                }
                _ = ShowPreviewPageAsync(e.PageNumber, _layout);
            }

            /// <summary>
            /// Draws a preview page, then gives it to the preview. Only once it's drawn: the preview keeps what it's given
            /// as it is then, so a picture put in afterwards never shows.
            /// </summary>
            private async Task ShowPreviewPageAsync(int pageNumber, int layout)
            {
                var index = pageNumber - 1;
                var page = CreatePage(index, out var image, out var imageSize);
                try
                {
                    // A little sharper than the screen's pixels, for the preview's zoom.
                    image.Source = await RenderAsync(index, imageSize, dpi: 144);
                }
                catch (Exception ex)
                {
                    // It shows blank; the print itself draws it again.
                    Debug.WriteLine($"Couldn't draw preview page {pageNumber}: {ex}");
                }
                // Not if the paper's changed since (it's drawn again for that), or the dialog's gone.
                if (layout != _layout || _pdf == null) return;
                _previewPages[index] = page;
                _document.SetPreviewPage(pageNumber, page);
            }

            private async void Document_AddPages(object sender, AddPagesEventArgs e)
            {
                try
                {
                    // (The paper as it is now: the preview may not have caught up with the last change.)
                    _paper = e.PrintTaskOptions.GetPageDescription(0);
                    var dpi = Math.Min(MaxPrintDpi, Math.Max(_paper.DpiX, 96u));
                    foreach (var index in PagesToPrint(e.PrintTaskOptions))
                    {
                        var page = CreatePage(index, out var image, out var imageSize);
                        image.Source = await RenderAsync(index, imageSize, dpi);
                        _document.AddPage(page);
                    }
                }
                catch (Exception ex)
                {
                    // Whatever was added still prints; better than nothing at all.
                    Debug.WriteLine("Couldn't draw every page for printing: " + ex);
                }
                _document.AddPagesComplete();
            }

            /// <summary>The pages chosen: all, or those typed into Pages (1-based there), in order, each once.</summary>
            private IEnumerable<int> PagesToPrint(PrintTaskOptions options)
            {
                var ranges = options.CustomPageRanges;
                if (ranges == null || ranges.Count == 0) return Enumerable.Range(0, PageCount);
                return ranges
                    .SelectMany(r => Enumerable.Range(r.FirstPageNumber, Math.Max(0, r.LastPageNumber - r.FirstPageNumber + 1)))
                    .Select(n => n - 1)
                    .Where(i => i >= 0 && i < PageCount)
                    .Distinct()
                    .OrderBy(i => i);
            }

            /// <summary>
            /// A sheet of paper with the page on it: as large as fits the printable area, keeping its shape, and centred.
            /// The picture of the page goes in <paramref name="image"/>, <paramref name="imageSize"/> big (in DIPs).
            /// </summary>
            private FrameworkElement CreatePage(int index, out Image image, out Size imageSize)
            {
                Size pageSize;
                using (var pdfPage = _pdf!.GetPage((uint)index)) pageSize = pdfPage.Size;
                var area = _paper.ImageableRect;
                var scale = Math.Min(area.Width / pageSize.Width, area.Height / pageSize.Height);
                imageSize = new Size(Math.Floor(pageSize.Width * scale), Math.Floor(pageSize.Height * scale));

                image = new Image { Width = imageSize.Width, Height = imageSize.Height, Stretch = Stretch.Fill };
                Canvas.SetLeft(image, area.X + (area.Width - imageSize.Width) / 2);
                Canvas.SetTop(image, area.Y + (area.Height - imageSize.Height) / 2);
                var sheet = new Canvas
                {
                    Width = _paper.PageSize.Width,
                    Height = _paper.PageSize.Height,
                    Children = { image },
                };
                return sheet;
            }

            /// <summary>The page drawn <paramref name="size"/> (DIPs) big at <paramref name="dpi"/>, on white.</summary>
            private async Task<WriteableBitmap?> RenderAsync(int index, Size size, double dpi)
            {
                if (_pdf == null) return null;
                var width = (uint)Math.Max(1, Math.Round(size.Width / 96 * dpi));
                var height = (uint)Math.Max(1, Math.Round(size.Height / 96 * dpi));

                using var stream = new InMemoryRandomAccessStream();
                using (var page = _pdf.GetPage((uint)index))
                {
                    await page.RenderToStreamAsync(stream, new WinPdf.PdfPageRenderOptions
                    {
                        DestinationWidth = width,
                        DestinationHeight = height,
                        BackgroundColor = Microsoft.UI.Colors.White,
                    });
                }

                // A WriteableBitmap has its pixels as soon as it's made, so the page is never sent to the printer blank
                // (a BitmapImage decodes later, when it's first drawn).
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                var bitmap = new WriteableBitmap((int)decoder.PixelWidth, (int)decoder.PixelHeight);
                using (var buffer = bitmap.PixelBuffer.AsStream())
                {
                    var bytes = pixels.DetachPixelData();
                    await buffer.WriteAsync(bytes, 0, bytes.Length);
                }
                bitmap.Invalidate();
                return bitmap;
            }
        }
    }
}
