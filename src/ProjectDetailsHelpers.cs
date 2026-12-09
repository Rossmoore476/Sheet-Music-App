using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sheet_Music_App.Models;

namespace Sheet_Music_App
{
    /// <summary>A piece's card on the project page (and its row in the Reorder pieces dialog).</summary>
    public class PieceCardViewModel : INotifyPropertyChanged
    {
        public PieceCardViewModel(Guid id) => Id = id;

        public Guid Id { get; }

        private string _title = string.Empty;
        public string Title
        {
            get => _title;
            set { _title = value; Notify(); Notify(nameof(DisplayTitle)); }
        }

        /// <summary>A piece can be added with only a composer.</summary>
        public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "Untitled piece" : Title;

        private string _composer = string.Empty;
        public string Composer
        {
            get => _composer;
            set { _composer = value; Notify(); Notify(nameof(HasComposer)); }
        }

        public bool HasComposer => !string.IsNullOrWhiteSpace(Composer);

        private string? _pdfFileName;
        /// <summary>
        /// The stored name of the PDF the thumbnail comes from (the piece's first), or null if it has none (until Add
        /// PDF gives it one).
        /// </summary>
        public string? PdfFileName
        {
            get => _pdfFileName;
            set
            {
                _pdfFileName = value;
                Notify();
                Notify(nameof(HasPdf));
                Notify(nameof(NeedsPdf));
                NotifyPageCount();
            }
        }

        /// <summary>
        /// Whether the piece has a PDF. Without one, the card offers Add PDF in place of Hide piece (and its menu has no
        /// Trim PDF or Adjust preview).
        /// </summary>
        public bool HasPdf => PdfFileName != null;
        public bool NeedsPdf => PdfFileName == null;

        private string? _pageRange;
        /// <summary>That PDF's trimmed page range (the thumbnail is its first page), or null for all pages.</summary>
        public string? PageRange
        {
            get => _pageRange;
            set { _pageRange = value; Notify(); NotifyPageCount(); }
        }

        /// <summary>Where the preview starts down the page (see <see cref="PdfDocument.PreviewTop"/>); 0 for the top.</summary>
        public double PreviewTop { get; set; }

        private int? _pdfPageCount;
        /// <summary>How many pages that PDF has: null until the thumbnail is rendered, and 0 if it can't be read.</summary>
        public int? PdfPageCount
        {
            get => _pdfPageCount;
            set { _pdfPageCount = value; Notify(); NotifyPageCount(); }
        }

        private void NotifyPageCount()
        {
            Notify(nameof(PreviewBadgeText));
            Notify(nameof(HasPreviewBadge));
            Notify(nameof(PageCountText));
        }

        /// <summary>
        /// How many pages the piece shows: the trimmed count, if its PDF is trimmed. Null without a PDF, until the count
        /// is known, or if the PDF can't be read.
        /// </summary>
        public int? ShownPageCount =>
            PdfFileName != null && PdfPageCount is > 0 ? PageRanges.PageIndexesToShow(PageRange, PdfPageCount.Value).Count : null;

        /// <summary>
        /// The badge on the card's preview: "Piece hidden" for a hidden piece, otherwise how many pages it shows ("3
        /// pages"), or "No PDF" without one. Empty (no badge) until the count is known, or if the PDF can't be read.
        /// </summary>
        public string PreviewBadgeText =>
            IsHidden ? "Piece hidden" :
            PdfFileName == null ? "No PDF" :
            ShownPageCount is not int shown ? "" :
            shown == 1 ? "1 page" : $"{shown} pages";

        public bool HasPreviewBadge => PreviewBadgeText.Length > 0;

        /// <summary>Details view's Pages column: "3", "No PDF", or empty, as on the badge.</summary>
        public string PageCountText => PdfFileName == null ? "No PDF" : ShownPageCount?.ToString() ?? "";

        private bool _isHidden;
        /// <summary>Hidden pieces aren't shown when the project is opened; the card greys out the preview.</summary>
        public bool IsHidden
        {
            get => _isHidden;
            set
            {
                _isHidden = value;
                Notify();
                Notify(nameof(HideButtonText));
                Notify(nameof(HideButtonGlyph));
                Notify(nameof(PreviewOpacity));
                Notify(nameof(RowGlyph));
                Notify(nameof(RowTextOpacity));
                Notify(nameof(PreviewBadgeText));
                Notify(nameof(HasPreviewBadge));
            }
        }

        /// <summary>Details view's row icon: a music note, or the crossed-out eye (Hide) for a hidden piece.</summary>
        public string RowGlyph => char.ConvertFromUtf32(IsHidden ? 0xED1A : 0xEC4F);
        /// <summary>Details view greys out a hidden piece's text (less than its preview in card view: it's text).</summary>
        public double RowTextOpacity => IsHidden ? 0.6 : 1;

        public string HideButtonText => IsHidden ? "Show piece" : "Hide piece";
        /// <summary>An eye (View) to show it again, or a crossed-out eye (Hide) to hide it.</summary>
        public string HideButtonGlyph => IsHidden ? "\uE890" : "\uED1A";
        public double PreviewOpacity => IsHidden ? 0.35 : 1;

        private ImageSource? _thumbnail;
        /// <summary>The piece's first page, or null until it's rendered (or if there's no PDF).</summary>
        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            set { _thumbnail = value; Notify(); Notify(nameof(ShowPlaceholder)); }
        }

        /// <summary>
        /// Whether the preview shows the music-note placeholder: until the thumbnail is in. (Not under it as well: a
        /// hidden piece's faded thumbnail would let it show through.)
        /// </summary>
        public bool ShowPlaceholder => Thumbnail == null;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// The part of a page that a piece card's preview shows: a frame the shape of the preview at its full size, as wide
    /// as the page, that Adjust preview moves down it. (On a narrower window the preview is taller for its width, so it
    /// shows a little more below the frame.)
    /// </summary>
    public static class PreviewFrame
    {
        /// <summary>The preview's width over its height at full size: the 320 x 132 box, less its 1px border.</summary>
        public const double Aspect = 318.0 / 130;

        /// <summary>The frame's height as a fraction of the page's (all of it, for a page wider than the frame's shape).</summary>
        public static double HeightFraction(double pageWidth, double pageHeight) => Math.Min(1, pageWidth / Aspect / pageHeight);

        /// <summary>The furthest down the page the frame's top can go, as a fraction of the page's height.</summary>
        public static double MaxTop(double pageWidth, double pageHeight) => 1 - HeightFraction(pageWidth, pageHeight);
    }

    /// <summary>The Add piece dialog: a title or composer (it needs one of them), and the PDF chosen, if any.</summary>
    public sealed class AddPieceViewModel : INotifyPropertyChanged
    {
        private string _title = "";
        public string Title
        {
            get => _title;
            set { _title = value; Notify(); Notify(nameof(IsValid)); }
        }

        private string _composer = "";
        public string Composer
        {
            get => _composer;
            set { _composer = value; Notify(); Notify(nameof(IsValid)); }
        }

        private string? _pdfPath;
        /// <summary>Where the chosen PDF is, or null.</summary>
        public string? PdfPath
        {
            get => _pdfPath;
            set { _pdfPath = value; Notify(); Notify(nameof(PdfName)); Notify(nameof(ChoosePdfText)); }
        }

        public string PdfName => PdfPath == null ? "No PDF chosen" : System.IO.Path.GetFileName(PdfPath);
        public string ChoosePdfText => PdfPath == null ? "Choose PDF" : "Change PDF";

        /// <summary>As when editing a piece, it needs a title or a composer.</summary>
        public bool IsValid => Title.Trim().Length > 0 || Composer.Trim().Length > 0;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>The Trim PDF dialog: the pages typed, checked against the PDF as they're typed.</summary>
    public sealed class TrimPdfViewModel : INotifyPropertyChanged
    {
        private readonly int _pageCount;

        /// <param name="pageRange">The PDF's current range, or null if it isn't trimmed.</param>
        public TrimPdfViewModel(string pieceTitle, int pageCount, string? pageRange)
        {
            _pageCount = pageCount;
            Intro = $"Choose which pages of “{pieceTitle}” to show when the project is opened or presented. " +
                    $"Its PDF has {(pageCount == 1 ? "1 page" : $"{pageCount} pages")}.";
            Pages = pageRange ?? PageRanges.Format(Enumerable.Range(1, pageCount));
        }

        public string Intro { get; }

        private string _pages = "";
        public string Pages
        {
            get => _pages;
            set
            {
                _pages = value;
                IsValid = PageRanges.TryParse(value, _pageCount, out var pages, out var error);
                ParsedPages = pages;
                Error = error;
                Notify();
                Notify(nameof(IsValid));
                Notify(nameof(HasError));
                Notify(nameof(Error));
                Notify(nameof(Summary));
            }
        }

        /// <summary>The pages (from 1) <see cref="Pages"/> covers, if it's valid.</summary>
        public IReadOnlyList<int> ParsedPages { get; private set; } = Array.Empty<int>();
        public bool IsValid { get; private set; }
        public bool HasError => !IsValid;
        public string Error { get; private set; } = "";
        public bool CoversAllPages => IsValid && ParsedPages.Count == _pageCount;

        public string Summary =>
            !IsValid ? "" :
            CoversAllPages ? (_pageCount == 1 ? "Shows the PDF's only page." : $"Shows all {_pageCount} pages.") :
            ParsedPages.Count == 1 ? $"Shows 1 of the {_pageCount} pages." : $"Shows {ParsedPages.Count} of the {_pageCount} pages.";

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>The Reorder pieces dialog's list, whose rows show a hand cursor, as things to pick up and drag.</summary>
    public sealed partial class ReorderListView : ListView
    {
        protected override DependencyObject GetContainerForItemOverride() => new ReorderListViewItem();
        protected override bool IsItemItsOwnContainerOverride(object item) => item is ReorderListViewItem;
    }

    /// <summary>A row of <see cref="ReorderListView"/>. (A cursor can only be set by the element's own class.)</summary>
    public sealed partial class ReorderListViewItem : ListViewItem
    {
        public ReorderListViewItem() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    }
}
