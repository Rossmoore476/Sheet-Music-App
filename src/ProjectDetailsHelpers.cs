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

        /// <summary>The stored name of the PDF the thumbnail comes from (the piece's first), or null if it has none.</summary>
        public string? PdfFileName { get; set; }

        /// <summary>That PDF's trimmed page range (the thumbnail is its first page), or null for all pages.</summary>
        public string? PageRange { get; set; }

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
            }
        }

        public string HideButtonText => IsHidden ? "Show piece" : "Hide piece";
        /// <summary>An eye (View) to show it again, or a crossed-out eye (Hide) to hide it.</summary>
        public string HideButtonGlyph => IsHidden ? "" : "";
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
