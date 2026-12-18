using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Sheet_Music_App.Models;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinPdf = global::Windows.Data.Pdf;

namespace Sheet_Music_App
{
    /// <summary>
    /// A page of the open project as the project view lays it out. Its place in the document is there from the start:
    /// a blank page its size (<see cref="Card"/>), so every piece can be scrolled or jumped to straight away. Its picture
    /// comes and goes (<see cref="PageRenderer"/>).
    /// </summary>
    internal sealed class DocumentPage
    {
        public DocumentPage(WinPdf.PdfDocument pdf, Guid pdfId, uint pageIndex, Piece piece, Size size, FrameworkElement card, Image image, ProgressRing loadingRing)
        {
            Pdf = pdf;
            PdfId = pdfId;
            PageIndex = pageIndex;
            Piece = piece;
            Size = size;
            Card = card;
            Image = image;
            LoadingRing = loadingRing;
        }

        public WinPdf.PdfDocument Pdf { get; }
        /// <summary>The id of its PDF in the project (<see cref="Models.PdfDocument.Id"/>): what its annotations are filed under.</summary>
        public Guid PdfId { get; }
        /// <summary>The page's index in its PDF (from 0).</summary>
        public uint PageIndex { get; }
        public Piece Piece { get; }
        /// <summary>In DIPs.</summary>
        public Size Size { get; }
        /// <summary>The page in the document, and in it the picture and the ring shown while it's on its way.</summary>
        public FrameworkElement Card { get; }
        public Image Image { get; }
        public ProgressRing LoadingRing { get; }
        /// <summary>The page's ink, over its picture.</summary>
        public Ink.PageInkLayer? InkLayer { get; set; }

        /// <summary>The page as rendered, compressed (PNG): sheet music is mostly white, so a few hundred KB.</summary>
        internal byte[]? Encoded;
        /// <summary>
        /// The page as shown, decoded (in graphics memory), so only while it's near the view. It's decoded for the size
        /// it's shown at (see <see cref="PageRenderer"/>'s DecodeAsync), and decoded again if that grows, so it stays
        /// sharp zoomed in.
        /// </summary>
        internal BitmapImage? Bitmap;
        /// <summary>It couldn't be rendered; it stays blank rather than being tried again and again.</summary>
        internal bool Failed;
    }

    /// <summary>
    /// Renders the project's pages as they're needed, one at a time. The pages in view come first, then those either
    /// side, so a jump or a page turn fills in within moments, then a few more ahead and behind, kept only compressed.
    /// Only the pages near the view are kept decoded (the memory a page takes on screen), and a page scrolled back to
    /// is decoded again from its compressed copy, which is much quicker than rendering it.
    /// </summary>
    /// <remarks>
    /// The rest of the document isn't rendered until it's scrolled or jumped to (a page takes around a tenth of a
    /// second). Windows' PDF renderer holds on to memory for each page it has rendered, a few MB at this scale, up to
    /// over a GB, and doesn't give it back; so pages are only rendered when they're likely to be looked at.
    /// </remarks>
    internal sealed class PageRenderer
    {
        // Pages are rasterized above their natural size so they stay crisp when zoomed in.
        private const double RenderScale = 2.0;
        // Pages either side of those in view decoded ahead of time, and kept decoded once they have been (so scrolling
        // back and forth doesn't redo them).
        private const int DecodeAhead = 2;
        private const int KeepDecoded = 6;
        // Pages either side rendered ahead of time (compressed), so scrolling on finds them ready.
        private const int RenderAhead = 8;
        // Compressed pages kept, at most. A few hundred KB each: room for well over 500 pages.
        private const long EncodedBudget = 256L * 1024 * 1024;

        private readonly IReadOnlyList<DocumentPage> _pages;
        // The pages in view (or being presented).
        private int _first;
        private int _last = -1;
        private long _encodedBytes;
        private bool _running;
        private bool _stopped;
        private TaskCompletionSource? _wake;

        public PageRenderer(IReadOnlyList<DocumentPage> pages) => _pages = pages;

        /// <summary>
        /// A page's picture is in (its <see cref="DocumentPage.Bitmap"/>), or it couldn't be rendered: the present view
        /// may be waiting for it.
        /// </summary>
        public event Action<int>? PageShown;

        /// <summary>How many pages are decoded now (for testing).</summary>
        internal int DecodedCount
        {
            get
            {
                var count = 0;
                foreach (var page in _pages) if (page.Bitmap != null) count++;
                return count;
            }
        }

        internal long EncodedBytes => _encodedBytes;

        /// <summary>The pages being looked at now: they're rendered first, then those around them.</summary>
        public void Focus(int first, int last)
        {
            if (_pages.Count == 0) return;
            first = Math.Clamp(first, 0, _pages.Count - 1);
            last = Math.Clamp(last, first, _pages.Count - 1);
            if (first == _first && last == _last) return;

            var (oldFrom, oldTo) = WantedRange();
            _first = first;
            _last = last;
            // A ring on the pages wanted that aren't in yet, and none on those no longer wanted.
            var (from, to) = WantedRange();
            for (int i = Math.Min(from, oldFrom); i <= Math.Max(to, oldTo); i++)
            {
                if (i >= 0 && i < _pages.Count) ShowLoading(_pages[i], i >= from && i <= to && _pages[i].Bitmap == null && !_pages[i].Failed);
            }
            _wake?.TrySetResult();
        }

        public async void Start()
        {
            if (_running) return;
            _running = true;
            while (!_stopped)
            {
                var (index, decode) = NextWork();
                if (index < 0)
                {
                    _wake = new TaskCompletionSource();
                    await _wake.Task;
                    continue;
                }

                var page = _pages[index];
                try
                {
                    if (page.Encoded == null)
                    {
                        page.Encoded = await RenderAsync(page);
                        _encodedBytes += page.Encoded.Length;
                    }
                    // (Still wanted? The view may have moved on while it rendered.)
                    if (decode && !_stopped && IsWanted(index, KeepDecoded))
                    {
                        page.Bitmap = await DecodeAsync(page);
                        if (_stopped || !IsWanted(index, KeepDecoded))
                        {
                            Release(page);
                        }
                        else
                        {
                            ShowLoading(page, false);
                            PageShown?.Invoke(index);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Couldn't render page {page.PageIndex + 1} of “{page.Piece.Title}”: {ex}");
                    page.Failed = true;
                    ShowLoading(page, false);
                    PageShown?.Invoke(index);
                }
                ReleaseFarPages();
            }
        }

        /// <summary>Stops rendering, and lets go of the pages (the project view is closing, or loading again).</summary>
        public void Stop()
        {
            _stopped = true;
            _wake?.TrySetResult();
            foreach (var page in _pages) Release(page);
        }

        /// <summary>The pages to have decoded: those in view and a few either side.</summary>
        private (int From, int To) WantedRange() =>
            _last < 0 ? (0, -1) : (Math.Max(0, _first - DecodeAhead), Math.Min(_pages.Count - 1, _last + DecodeAhead));

        private bool IsWanted(int index, int margin) => _last >= 0 && index >= _first - margin && index <= _last + margin;

        /// <summary>
        /// What to do next: decode a page wanted near the view (rendering it first if need be), those in view first,
        /// then those nearest them. Otherwise, while there's room, render the nearest page a little further away not
        /// yet rendered, for later. (-1 if there's nothing to do.)
        /// </summary>
        private (int Index, bool Decode) NextWork()
        {
            if (_last < 0) return (-1, false);
            for (int i = _first; i <= _last; i++)
            {
                if (_pages[i].Bitmap == null && !_pages[i].Failed) return (i, true);
            }
            for (int step = 1; step <= DecodeAhead; step++)
            {
                // Ahead (the way music is read) before behind.
                foreach (var i in new[] { _last + step, _first - step })
                {
                    if (i >= 0 && i < _pages.Count && _pages[i].Bitmap == null && !_pages[i].Failed) return (i, true);
                }
            }
            if (_encodedBytes >= EncodedBudget) return (-1, false);
            for (int step = DecodeAhead + 1; step <= RenderAhead; step++)
            {
                foreach (var i in new[] { _last + step, _first - step })
                {
                    if (i >= 0 && i < _pages.Count && _pages[i].Encoded == null && !_pages[i].Failed) return (i, false);
                }
            }
            return (-1, false);
        }

        /// <summary>
        /// Lets go of the decoded pages that are now well away from the view, and if the compressed ones are over
        /// budget, the farthest of those.
        /// </summary>
        private void ReleaseFarPages()
        {
            for (int i = 0; i < _pages.Count; i++)
            {
                if (!IsWanted(i, KeepDecoded)) Release(_pages[i]);
            }
            while (_encodedBytes > EncodedBudget)
            {
                var farthest = -1;
                var farthestDistance = 0;
                for (int i = 0; i < _pages.Count; i++)
                {
                    if (_pages[i].Encoded == null || _pages[i].Bitmap != null || IsWanted(i, KeepDecoded)) continue;
                    var distance = i < _first ? _first - i : i - _last;
                    if (distance > farthestDistance)
                    {
                        farthest = i;
                        farthestDistance = distance;
                    }
                }
                if (farthest < 0) break;
                _encodedBytes -= _pages[farthest].Encoded!.Length;
                _pages[farthest].Encoded = null;
            }
        }

        /// <summary>Lets go of a page's decoded picture, if it has one (it stays blank until it's wanted again).</summary>
        private static void Release(DocumentPage page)
        {
            if (page.Bitmap == null) return;
            page.Image.Source = null;
            page.Bitmap = null;
        }

        private static void ShowLoading(DocumentPage page, bool show)
        {
            page.LoadingRing.IsActive = show;
            // (Collapsed too: an inactive ring still plays a fade-out.)
            page.LoadingRing.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Renders a page as a PNG.</summary>
        private static async Task<byte[]> RenderAsync(DocumentPage page)
        {
            using var pdfPage = page.Pdf.GetPage(page.PageIndex);
            using var stream = new InMemoryRandomAccessStream();
            await pdfPage.RenderToStreamAsync(stream, new WinPdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Round(page.Size.Width * RenderScale),
                DestinationHeight = (uint)Math.Round(page.Size.Height * RenderScale),
                BitmapEncoderId = BitmapEncoder.PngEncoderId,
            });
            var bytes = new byte[stream.Size];
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes;
        }

        /// <summary>
        /// Decodes a page into its place in the document. The picture is given to the page before it's decoded, so XAML
        /// decodes it for the size it's shown at (zoom included, and decoding it again if that grows) rather than the
        /// size it was rendered at, and lets go of that memory when the page lets go of it. (Decoded first and given to
        /// the page after, it's decoded at full size; and that memory, or a SoftwareBitmapSource's even disposed, was
        /// measured not being given back: GBs of it after scrolling through a 200-page project.)
        /// </summary>
        private static async Task<BitmapImage> DecodeAsync(DocumentPage page)
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(page.Encoded!);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            page.Image.Source = bitmap;
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
    }
}
