using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using WinPdf = global::Windows.Data.Pdf;

namespace Sheet_Music_App
{
    public sealed partial class ProjectDetailsPage : Page
    {
        // Previews are at most 320 DIPs wide (see the cards' columns); this many pixels stay sharp up to 250% scaling.
        private const uint ThumbnailRenderWidth = 800;

        // AppSettings.PieceView for details view (anything else is card view).
        private const string DetailsPieceView = "Details";
        private const string CardsPieceView = "Cards";

        private LocalFolderStorage? _storage;
        private Guid? _projectId;
        private Project? _project;
        private readonly ObservableCollection<PieceCardViewModel> _pieceCards = new();

        // Whether the name or description is being edited. Enter, Tab, LostFocus and a click elsewhere can all end
        // an edit, often more than one at once, so these make sure it's saved only once.
        private bool _editingTitle;
        private bool _editingDescription;

        // Bumped by each thumbnail pass, so an older pass stops when a newer one starts.
        private int _thumbnailGeneration;

        /// <summary>
        /// The navigation parameter for a new project (in place of a project's id). The page then works on a project
        /// that isn't saved anywhere until Add project is pressed.
        /// </summary>
        public const string NewProjectParameter = "new";

        /// <summary>Whether this is a new project, not added yet (see <see cref="NewProjectParameter"/>).</summary>
        public bool IsNewProject { get; private set; }

        // A new project's PDFs stay where they were chosen from until Add project copies them in. By the file name each
        // will have in the project (its PdfDocument.FileName), where it is now.
        private readonly Dictionary<string, string> _newProjectPdfSources = new(StringComparer.OrdinalIgnoreCase);

        // Leaving a new project on purpose (it was added, or its changes discarded), so OnNavigatingFrom lets it go.
        private bool _leavingNewProject;

        // "Discard this project?" is being asked (ConfirmDiscardNewProjectAsync).
        private bool _discardQuestionOpen;

        public ProjectDetailsPage()
        {
            InitializeComponent();
            // Card view and details view show the same pieces.
            PiecesItemsControl.ItemsSource = _pieceCards;
            PieceRowsItemsControl.ItemsSource = _pieceCards;
            _pieceCards.CollectionChanged += PieceCards_CollectionChanged;
            ShowPieceView(details: AppSettings.Current.PieceView == DetailsPieceView);

            // Clicking off a text box onto something that can't take focus (the page, a card) leaves the focus where it
            // is, so no LostFocus comes; catch those clicks here, including ones the controls under them handle.
            AddHandler(PointerPressedEvent, new PointerEventHandler(Page_PointerPressed), handledEventsToo: true);

            foreach (var box in new[] { TitleBox, DescriptionBox })
            {
                box.AddHandler(PointerEnteredEvent, new PointerEventHandler(InlineEditBox_PointerEntered), handledEventsToo: true);
                box.AddHandler(PointerExitedEvent, new PointerEventHandler(InlineEditBox_PointerExited), handledEventsToo: true);
            }

            // Cancel's red hover: a button's template fades its fill in (a BrushTransition) but changes its border at
            // once, so the red border showed before the red fill. Change both at once, as the Delete menu items do.
            CancelNewProjectButton.Loaded += (_, _) =>
            {
                CancelNewProjectButton.ApplyTemplate();
                if (VisualTreeHelper.GetChildrenCount(CancelNewProjectButton) > 0
                    && VisualTreeHelper.GetChild(CancelNewProjectButton, 0) is ContentPresenter presenter)
                {
                    presenter.BackgroundTransition = null;
                }
            };
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (e.Parameter is string idStr && Guid.TryParse(idStr, out var id))
            {
                _projectId = id;
                _ = LoadProjectAsync(id);
            }
            else if (e.Parameter as string == NewProjectParameter)
            {
                StartNewProject();
            }
        }

        /// <summary>
        /// A new project: the same page, working on a project that's only saved (with its PDFs copied in) when Add
        /// project is pressed. It has no dates yet, and Add project and Cancel take the place of Open project and its
        /// "..." menu.
        /// </summary>
        private void StartNewProject()
        {
            IsNewProject = true;
            _storage = AppSettings.Current.CreateProjectStorage();
            _project = new Project();
            OpenProjectButton.Visibility = ProjectMoreButton.Visibility = Visibility.Collapsed;
            AddProjectButton.Visibility = CancelNewProjectButton.Visibility = Visibility.Visible;
            // Add project needs a name: as soon as one's typed, not when the edit ends (a click on Add project ends
            // it, but the press would already have landed on a greyed-out button).
            TitleBox.TextChanged += (_, _) => UpdateAddProjectButton();
            ShowProjectInfo();
            ShowPieces();

            // Start in the name, ready to type it.
            Loaded += BeginNameOnLoaded;
            void BeginNameOnLoaded(object sender, RoutedEventArgs e)
            {
                Loaded -= BeginNameOnLoaded;
                BeginTitleEdit(selectAll: false);
            }
        }

        private void UpdateAddProjectButton() =>
            AddProjectButton.IsEnabled = _project != null && (_project.Name.Length > 0 || TitleBox.Text.Trim().Length > 0);

        /// <summary>Reloads the project from disk; opening it records when, which the dates line shows.</summary>
        public Task ReloadAsync() => _projectId is Guid id ? LoadProjectAsync(id) : Task.CompletedTask;

        private async Task LoadProjectAsync(Guid id)
        {
            try
            {
                _storage = AppSettings.Current.CreateProjectStorage();
                var project = await _storage.LoadProjectAsync(id);
                if (project == null)
                {
                    ShowLoadError("Project not found", string.Empty);
                    return;
                }

                _project = project;
                ShowProjectInfo();
                ShowPieces();
            }
            catch (Exception ex)
            {
                ShowLoadError("Error loading project", ex.Message);
            }
        }

        private void ShowLoadError(string title, string detail)
        {
            _project = null;
            TitleBox.Text = title;
            DescriptionBox.Text = detail;
            DatesPanel.Visibility = Visibility.Collapsed;
            _pieceCards.Clear();
            SetProjectCommandsEnabled(false);
        }

        /// <summary>Everything that edits or opens the project, which is all off when it can't be loaded.</summary>
        private void SetProjectCommandsEnabled(bool enabled)
        {
            TitleBox.IsEnabled = DescriptionBox.IsEnabled = enabled;
            OpenProjectButton.IsEnabled = ProjectMoreButton.IsEnabled = enabled;
            ReorderPiecesButton.IsEnabled = AddPieceButton.IsEnabled = AddPieceCardButton.IsEnabled = enabled;
        }

        private void ShowProjectInfo()
        {
            if (_project == null) return;

            SetProjectCommandsEnabled(true);
            TitleBox.Text = _project.Name;
            // An empty description shows the box's placeholder, a prompt to click and add one.
            DescriptionBox.Text = _project.Description;

            // Under their labels ("Created", "Last opened").
            CreatedText.Text = FormatDay(_project.Created);
            OpenedText.Text = _project.LastOpened is DateTime lastOpened ? FormatDay(lastOpened) : "Not yet";
            // (A new project has no dates yet.)
            DatesPanel.Visibility = IsNewProject ? Visibility.Collapsed : Visibility.Visible;
        }

        // Total length follows the pieces: added, removed, and each one's page count, trimming and hiding.
        private void PieceCards_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            // (Old before new: a move lists the card in both.)
            if (e.OldItems != null) foreach (PieceCardViewModel card in e.OldItems) card.PropertyChanged -= PieceCard_PropertyChanged;
            if (e.NewItems != null) foreach (PieceCardViewModel card in e.NewItems) card.PropertyChanged += PieceCard_PropertyChanged;
            UpdateTotalLength();
        }

        private void PieceCard_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(PieceCardViewModel.PdfFileName) or nameof(PieceCardViewModel.PdfPageCount)
                or nameof(PieceCardViewModel.PageRange) or nameof(PieceCardViewModel.IsHidden))
            {
                UpdateTotalLength();
            }
        }

        /// <summary>
        /// Total length, by the dates: how many pages opening the project shows, so not counting pages trimmed off or
        /// hidden pieces. "Counting…" until every PDF's pages have been counted.
        /// </summary>
        private void UpdateTotalLength()
        {
            var shown = _pieceCards.Where(c => !c.IsHidden && c.PdfFileName != null).ToList();
            if (shown.Any(c => c.PdfPageCount == null))
            {
                TotalLengthText.Text = "Counting…";
                return;
            }
            // (A PDF that can't be read counts as none.)
            var total = shown.Sum(c => c.ShownPageCount ?? 0);
            TotalLengthText.Text = total == 0 ? "No pages" : total == 1 ? "1 page" : $"{total} pages";
        }

        /// <summary>"Today", "Yesterday", or the date, for a time stored in UTC.</summary>
        private static string FormatDay(DateTime utc)
        {
            var day = utc.ToLocalTime().Date;
            if (day == DateTime.Today) return "Today";
            if (day == DateTime.Today.AddDays(-1)) return "Yesterday";
            return day.ToString("MMM d, yyyy");
        }

        #region Piece cards

        private void ShowPieces()
        {
            if (_project == null) return;

            // Keep thumbnails already rendered from the same PDF page, so a reload doesn't flash the placeholders.
            var previous = new Dictionary<Guid, PieceCardViewModel>();
            foreach (var card in _pieceCards) previous[card.Id] = card;

            _pieceCards.Clear();
            foreach (var piece in _project.Pieces)
            {
                var card = CreateCard(piece);
                if (previous.TryGetValue(piece.Id, out var old) && old.PdfFileName == card.PdfFileName)
                {
                    card.PdfPageCount ??= old.PdfPageCount;
                    if (old.PageRange == card.PageRange && old.PreviewTop == card.PreviewTop) card.Thumbnail = old.Thumbnail;
                }
                _pieceCards.Add(card);
            }

            UpdateCommandStates();
            _ = LoadThumbnailsAsync();
        }

        private static PieceCardViewModel CreateCard(Piece piece) => new(piece.Id)
        {
            Title = piece.Title,
            Composer = piece.Composer,
            PdfFileName = piece.Pdfs?.FirstOrDefault()?.FileName,
            PageRange = piece.Pdfs?.FirstOrDefault()?.PageRange,
            PreviewTop = piece.Pdfs?.FirstOrDefault()?.PreviewTop ?? 0,
            // The stored count, so the badge, Pages column and Total length show straight away (0: not stored yet).
            PdfPageCount = piece.Pdfs?.FirstOrDefault()?.PageCount is int count and > 0 ? count : null,
            IsHidden = piece.IsHidden,
        };

        /// <summary>
        /// Gives a card the page count of its PDF as just counted, and stores it in the project if it's new or the PDF
        /// has changed. Whether the project needs saving.
        /// </summary>
        private bool RecordPageCount(PieceCardViewModel card, int pageCount)
        {
            card.PdfPageCount = pageCount;
            var pdf = FindPiece(card)?.Pdfs?.FirstOrDefault();
            if (pdf == null || pdf.FileName != card.PdfFileName || pdf.PageCount == pageCount) return false;
            pdf.PageCount = pageCount;
            return true;
        }

        private PieceCardViewModel? FindCard(object? commandParameter) =>
            commandParameter is Guid id ? _pieceCards.FirstOrDefault(c => c.Id == id) : null;

        /// <summary>The piece a card's button, or a "..." menu item in either view, is for (its CommandParameter).</summary>
        private PieceCardViewModel? CardFor(object sender) => sender switch
        {
            Button button => FindCard(button.CommandParameter),
            MenuFlyoutItem item => FindCard(item.CommandParameter),
            _ => null,
        };

        private Piece? FindPiece(PieceCardViewModel? card) =>
            card == null ? null : _project?.Pieces.FirstOrDefault(p => p.Id == card.Id);

        private void UpdateCommandStates()
        {
            ReorderPiecesButton.IsEnabled = _pieceCards.Count > 1;
            // The project view shows the PDFs of the pieces that aren't hidden, so with none there's nothing to open.
            OpenProjectButton.IsEnabled = _project?.HasMusicToShow() == true;
            // The PDF has the same pages, so it's the same: nothing to export without them. (And not again until one's done.)
            ExportPdfMenuItem.IsEnabled = !_exportingPdf && _project?.HasMusicToShow() == true;
            // (Card view has the add card instead.)
            NoPiecesText.Visibility = _pieceCards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (IsNewProject) UpdateAddProjectButton();
        }

        private void PieceViewSwitcher_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PieceViewSwitcher.SelectedItem == null) return;
            bool details = PieceViewSwitcher.SelectedItem == DetailsViewItem;
            ShowPieceView(details);
            // (ShowPieceView selecting the remembered view also lands here: nothing new to save then.)
            string pieceView = details ? DetailsPieceView : CardsPieceView;
            if (AppSettings.Current.PieceView != pieceView)
            {
                AppSettings.Current.PieceView = pieceView;
                AppSettings.Current.Save();
            }
        }

        /// <summary>Shows the pieces as cards or as details view's rows, and selects that view in the switcher.</summary>
        private void ShowPieceView(bool details)
        {
            PiecesItemsControl.Visibility = AddPieceCard.Visibility = details ? Visibility.Collapsed : Visibility.Visible;
            DetailsViewPanel.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
            var item = details ? DetailsViewItem : CardViewItem;
            if (PieceViewSwitcher.SelectedItem != item) PieceViewSwitcher.SelectedItem = item;
        }

        /// <summary>
        /// Where the pieces' PDFs are, as a function of a PDF's file name (PdfDocument.FileName): in the project's pdfs
        /// folder, or for a new project wherever each was chosen from. Null if the project's folder can't be found.
        /// </summary>
        private async Task<Func<string, string>?> GetPdfLocatorAsync()
        {
            if (IsNewProject) return fileName => _newProjectPdfSources.TryGetValue(fileName, out var source) ? source : fileName;
            return await GetPdfsFolderAsync() is string pdfsFolder ? fileName => Path.Combine(pdfsFolder, fileName) : null;
        }

        private async Task<string?> GetPdfsFolderAsync() =>
            await GetProjectFolderAsync() is string projectFolder ? Path.Combine(projectFolder, "pdfs") : null;

        private async Task<string?> GetProjectFolderAsync()
        {
            if (_project == null || _storage == null) return null;
            var project = _project;
            var storage = _storage;
            try
            {
                // Finding the project's folder reads every project.json, so keep it off the UI thread.
                return await Task.Run(() => storage.GetProjectFolderPath(project));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't find the folder of project {project.Id}: {ex}");
                return null;
            }
        }

        /// <summary>
        /// Renders the thumbnails the cards don't have yet, one at a time. Each PDF's pages are counted as it's open, and
        /// a count that wasn't stored yet (or has changed, if the PDF was replaced) is saved once they're all done.
        /// </summary>
        private async Task LoadThumbnailsAsync()
        {
            var generation = ++_thumbnailGeneration;
            var pdfPathOf = await GetPdfLocatorAsync();
            if (pdfPathOf == null) return;

            var countsChanged = false;
            foreach (var card in _pieceCards.ToList())
            {
                if (generation != _thumbnailGeneration) break;
                if (card.Thumbnail != null || card.PdfFileName == null) continue;
                var (thumbnail, pageCount) = await RenderThumbnailAsync(pdfPathOf(card.PdfFileName), card.PageRange, card.PreviewTop);
                card.Thumbnail = thumbnail;
                countsChanged |= RecordPageCount(card, pageCount);
            }
            if (countsChanged) await SaveProjectAsync();
        }

        /// <summary>
        /// A card's preview: the first page shown of the PDF from where its preview starts down (the card shows the top
        /// of it). Null if it can't be read. Also how many pages the PDF has (0 if it can't be read), as it's open.
        /// </summary>
        /// <param name="previewTop">Where the preview starts down the page (Adjust preview), as a fraction of its height.</param>
        private static async Task<(ImageSource? Image, int PageCount)> RenderThumbnailAsync(string pdfPath, string? pageRange, double previewTop)
        {
            var (image, pageCount, _) = await RenderFirstShownPageAsync(pdfPath, pageRange, previewTop);
            return (image, pageCount);
        }

        /// <summary>
        /// The first page shown of the PDF: its first page, or the first of its trimmed range. All of it, or with
        /// <paramref name="previewTop"/> the part from there down. Null if it can't be read. Also how many pages the
        /// PDF has (0 if it can't be read), and the page's size.
        /// </summary>
        private static async Task<(ImageSource? Image, int PageCount, Windows.Foundation.Size PageSize)> RenderFirstShownPageAsync(
            string pdfPath, string? pageRange, double previewTop = 0)
        {
            if (!File.Exists(pdfPath)) return (null, 0, default);
            int pageCount = 0;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(pdfPath);
                var pdf = await WinPdf.PdfDocument.LoadFromFileAsync(file);
                pageCount = (int)pdf.PageCount;
                if (pageCount == 0) return (null, 0, default);

                using var page = pdf.GetPage((uint)PageRanges.PageIndexesToShow(pageRange, pageCount)[0]);
                var size = page.Size;
                var options = new WinPdf.PdfPageRenderOptions { DestinationWidth = ThumbnailRenderWidth };
                if (previewTop > 0)
                {
                    // (Kept where the frame fits on the page: it was saved for this page, but the range may have changed.)
                    var y = Math.Min(previewTop, PreviewFrame.MaxTop(size.Width, size.Height)) * size.Height;
                    options.SourceRect = new Windows.Foundation.Rect(0, y, size.Width, size.Height - y);
                }
                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream, options);
                stream.Seek(0);

                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                return (bitmap, pageCount, size);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't render a page of {pdfPath}: {ex}");
                return (null, pageCount, default);
            }
        }

        /// <summary>Edit piece: the card's button, or details view's menu item.</summary>
        private async void EditPieceButton_Click(object sender, RoutedEventArgs e)
        {
            var card = CardFor(sender);
            var piece = card == null ? null : _project?.Pieces.FirstOrDefault(p => p.Id == card.Id);
            if (card == null || piece == null) return;

            var titleBox = new TextBox { Header = "Title", Text = piece.Title, PlaceholderText = "Piece title" };
            var composerBox = new TextBox { Header = "Composer", Text = piece.Composer, PlaceholderText = "Composer" };
            var dialog = CreateDialog("Edit piece", new StackPanel { Spacing = 12, MinWidth = 320, Children = { titleBox, composerBox } },
                "Save", "Cancel");

            // As when adding a piece, it needs a title or a composer.
            bool IsValid() => titleBox.Text.Trim().Length > 0 || composerBox.Text.Trim().Length > 0;
            titleBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = IsValid();
            composerBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = IsValid();
            // TextChanged comes a moment after the text changes, so check again in case Save beats it.
            dialog.PrimaryButtonClick += (_, args) => args.Cancel = !IsValid();

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var title = titleBox.Text.Trim();
            var composer = composerBox.Text.Trim();
            if (title == piece.Title && composer == piece.Composer) return;

            piece.Title = card.Title = title;
            piece.Composer = card.Composer = composer;
            await SaveProjectAsync();
        }

        /// <summary>
        /// Hides the piece from the project view and present mode, or shows it again: the card's button, or details
        /// view's menu item.
        /// </summary>
        private async void HidePieceButton_Click(object sender, RoutedEventArgs e)
        {
            var card = CardFor(sender);
            var piece = FindPiece(card);
            if (card == null || piece == null) return;

            piece.IsHidden = card.IsHidden = !piece.IsHidden;
            UpdateCommandStates();
            await SaveProjectAsync();
        }

        /// <summary>Chooses the pages of the piece's PDF that the project view and present mode show.</summary>
        private async void TrimPdfMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var card = FindCard((sender as MenuFlyoutItem)?.CommandParameter);
            var pdf = FindPiece(card)?.Pdfs?.FirstOrDefault();
            if (card == null || pdf == null) return;

            var pdfPath = (await GetPdfLocatorAsync())?.Invoke(pdf.FileName);
            var pageCount = pdfPath == null ? 0 : await GetPageCountAsync(pdfPath);
            if (RecordPageCount(card, pageCount)) await SaveProjectAsync();
            if (pdfPath == null || pageCount == 0)
            {
                await ShowMessageAsync("Couldn't trim the PDF", $"The PDF of “{card.DisplayTitle}” couldn't be read.");
                return;
            }

            var trim = new TrimPdfViewModel(card.DisplayTitle, pageCount, pdf.PageRange);
            var content = new ContentControl
            {
                Content = trim,
                ContentTemplate = (DataTemplate)Resources["TrimPdfTemplate"],
                IsTabStop = false,
            };
            var dialog = CreateDialog("Trim PDF", content, "Save", "Cancel");
            if (pdf.PageRange != null) dialog.SecondaryButtonText = "Show all pages";
            dialog.IsPrimaryButtonEnabled = trim.IsValid;
            trim.PropertyChanged += (_, _) => dialog.IsPrimaryButtonEnabled = trim.IsValid;
            // (In case Save is pressed before the property change above has gone through.)
            dialog.PrimaryButtonClick += (_, args) => args.Cancel = !trim.IsValid;
            // Start in the pages box with them all selected, ready to type over.
            dialog.Opened += (_, _) =>
            {
                if (FindDescendant<TextBox>(content) is { } box)
                {
                    box.Focus(FocusState.Programmatic);
                    box.SelectAll();
                }
            };

            string? range;
            switch (await dialog.ShowAsync())
            {
                case ContentDialogResult.Primary:
                    // Keep "all pages" as no range, so it stays right if the PDF is ever replaced by a longer one.
                    range = trim.CoversAllPages ? null : PageRanges.Format(trim.ParsedPages);
                    break;
                case ContentDialogResult.Secondary:
                    range = null;
                    break;
                default:
                    return;
            }
            if (range == pdf.PageRange) return;

            pdf.PageRange = card.PageRange = range;
            await SaveProjectAsync();
            // The preview is the first page shown, which may have changed. (A failed render keeps the old one.)
            card.Thumbnail = (await RenderThumbnailAsync(pdfPath, range, card.PreviewTop)).Image ?? card.Thumbnail;
        }

        /// <summary>
        /// Chooses the part of the first page shown that the piece's card previews: a frame the preview's shape, moved
        /// up or down the page.
        /// </summary>
        private async void AdjustPreviewMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var card = CardFor(sender);
            var pdf = FindPiece(card)?.Pdfs?.FirstOrDefault();
            if (card == null || pdf == null) return;

            var pdfPath = (await GetPdfLocatorAsync())?.Invoke(pdf.FileName);
            var (page, _, size) = pdfPath == null ? default : await RenderFirstShownPageAsync(pdfPath, pdf.PageRange);
            if (pdfPath == null || page == null)
            {
                await ShowMessageAsync("Couldn't adjust the preview", $"The PDF of “{card.DisplayTitle}” couldn't be read.");
                return;
            }

            var picker = new PreviewFramePicker(page, size.Width, size.Height, card.PreviewTop);
            var intro = new TextBlock
            {
                Text = $"Drag the frame to the part of “{card.DisplayTitle}” to show on its card.",
                TextWrapping = TextWrapping.Wrap,
            };
            var dialog = CreateDialog("Adjust preview",
                new StackPanel { Spacing = 12, Width = Dialogs.ContentWidth, Children = { intro, picker } }, "Save", "Cancel");
            if (card.PreviewTop > 0) dialog.SecondaryButtonText = "Reset to top";
            // So the arrow keys move the frame straight away.
            dialog.Opened += (_, _) => picker.Focus(FocusState.Programmatic);

            double top;
            switch (await dialog.ShowAsync())
            {
                case ContentDialogResult.Primary:
                    top = Math.Round(picker.Top, 4);
                    break;
                case ContentDialogResult.Secondary:
                    top = 0;
                    break;
                default:
                    return;
            }
            if (top == card.PreviewTop) return;

            pdf.PreviewTop = top > 0 ? top : null;
            card.PreviewTop = top;
            await SaveProjectAsync();
            card.Thumbnail = (await RenderThumbnailAsync(pdfPath, pdf.PageRange, top)).Image ?? card.Thumbnail;
        }

        /// <summary>Show in folder, in the project's "..." menu: opens the project's folder in File Explorer.</summary>
        private async void ShowInFolderMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var projectFolder = await GetProjectFolderAsync();
            try
            {
                if (projectFolder == null || !Directory.Exists(projectFolder))
                {
                    throw new DirectoryNotFoundException("The project's folder couldn't be found.");
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{projectFolder}\""));
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Couldn't open the folder", $"{projectFolder}\n\n{ex.Message}");
            }
        }

        /// <summary>
        /// Export project, in the project's "..." menu: saves the project, with its pieces' PDFs, as one project file
        /// (<see cref="ProjectArchive"/>) wherever the user chooses, to share it or keep a copy. Home's Import Project adds
        /// one back in.
        /// </summary>
        private async void ExportProjectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _storage == null || IsNewProject) return;
            // Export the name and description showing, if one's still being edited. (Opening the menu ends an edit anyway.)
            await EndTitleEditAsync(save: true);
            await EndDescriptionEditAsync(save: true);

            var destination = await PickExportFileAsync(_project.Name);
            if (destination == null) return;

            // Not again until this one's done.
            ExportProjectMenuItem.IsEnabled = false;
            try
            {
                var projectFolder = await GetProjectFolderAsync();
                if (projectFolder == null || !Directory.Exists(projectFolder))
                {
                    await ShowMessageAsync("Couldn't export the project", "The project's folder couldn't be found.");
                    return;
                }

                ProjectExportResult result;
                try
                {
                    result = await ProjectArchive.ExportAsync(_project, projectFolder, destination);
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("Couldn't export the project", ex.Message);
                    return;
                }

                await ShowExportedAsync(destination, result);
            }
            finally
            {
                ExportProjectMenuItem.IsEnabled = true;
            }
        }

        /// <summary>Says where the project was exported to (with any PDFs it had to leave out), offering to show it.</summary>
        private Task ShowExportedAsync(string path, ProjectExportResult result)
        {
            var text = $"Saved as {SavedFileName(path)}.";
            if (result.MissingPdfs.Count > 0)
            {
                text += "\n\nThese PDFs weren't in the project's folder, so their pieces were exported without them:\n"
                    + string.Join("\n", result.MissingPdfs.Select(pdf => "• " + pdf));
            }
            return ShowSavedAsync("Project exported", path, text);
        }

        /// <summary>A saved file's name for a message: in quotes if it has spaces, so where it starts and ends is clear.</summary>
        private static string SavedFileName(string path)
        {
            var name = Path.GetFileName(path);
            return name.Contains(' ') ? $"'{name}'" : name;
        }

        /// <summary>Says a file was saved, offering to show it in File Explorer.</summary>
        private async Task ShowSavedAsync(string title, string path, string text)
        {
            var dialog = CreateDialog(title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                "Show in folder", "OK", ContentDialogButton.Close);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            try
            {
                // File Explorer, with the file selected.
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Couldn't open the folder", $"{Path.GetDirectoryName(path)}\n\n{ex.Message}");
            }
        }

        private bool _exportingPdf;

        /// <summary>
        /// Export PDF: the project as one PDF, as it's shown when opened (the pieces that aren't hidden, and of their PDFs
        /// the pages kept), saved where the user picks.
        /// </summary>
        private async void ExportPdfMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _storage == null || IsNewProject || _exportingPdf) return;
            // The PDF's title is the project's name: the one showing, if it's still being edited.
            await EndTitleEditAsync(save: true);

            var destination = await PickSaveFileAsync(ProjectArchive.SuggestedFileName(_project.Name),
                ProjectPdfExport.FileExtension, ProjectPdfExport.FileTypeName, "ExportPdf");
            if (destination == null) return;

            _exportingPdf = true;
            UpdateCommandStates();
            try
            {
                var projectFolder = await GetProjectFolderAsync();
                if (projectFolder == null || !Directory.Exists(projectFolder))
                {
                    await ShowMessageAsync("Couldn't export the PDF", "The project's folder couldn't be found.");
                    return;
                }

                PdfExportResult result;
                try
                {
                    // (Drawings and annotations, once there are any, go in here: an IExportedPageOverlay draws them on.)
                    result = await ProjectPdfExport.ExportAsync(_project, projectFolder, destination);
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("Couldn't export the PDF", ex.Message);
                    return;
                }

                await ShowPdfExportedAsync(destination, result);
            }
            finally
            {
                _exportingPdf = false;
                UpdateCommandStates();
            }
        }

        /// <summary>Says where the PDF was saved, and any PDFs it left out or put in as pictures, offering to show it.</summary>
        private Task ShowPdfExportedAsync(string path, PdfExportResult result)
        {
            var text = $"Saved as {SavedFileName(path)}.";
            if (result.MissingPdfs.Count > 0)
            {
                text += "\n\nThese PDFs weren't in the project's folder, so they were left out:\n"
                    + string.Join("\n", result.MissingPdfs.Select(pdf => "• " + pdf));
            }
            if (result.UnreadablePdfs.Count > 0)
            {
                text += "\n\nThese PDFs couldn't be read, so they were left out:\n"
                    + string.Join("\n", result.UnreadablePdfs.Select(pdf => "• " + pdf));
            }
            if (result.PicturedPdfs.Count > 0)
            {
                text += "\n\nThese PDFs couldn't be copied as they are, so their pages are pictures of them, which can look less sharp zoomed in:\n"
                    + string.Join("\n", result.PicturedPdfs.Select(pdf => "• " + pdf));
            }
            return ShowSavedAsync("PDF exported", path, text);
        }

        /// <summary>
        /// Asks where to save the project file, with File Explorer's save picker: its path, or null if cancelled. It
        /// suggests the project's name, and starts in Downloads, then wherever a project was last exported to.
        /// </summary>
        private static Task<string?> PickExportFileAsync(string projectName) =>
            PickSaveFileAsync(ProjectArchive.SuggestedFileName(projectName), ProjectArchive.FileExtension,
                ProjectArchive.FileTypeName, "ExportProject");

        /// <summary>
        /// Asks where to save a file, with File Explorer's save picker: its path, or null if cancelled. It starts in
        /// Downloads, then wherever the last file with this settings identifier was saved.
        /// </summary>
        /// <param name="settingsIdentifier">Each kind of file remembers its own last folder (apart from Choose PDF's).</param>
        private static async Task<string?> PickSaveFileAsync(string suggestedName, string extension, string typeName,
            string settingsIdentifier)
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                SuggestedFileName = suggestedName,
                DefaultFileExtension = extension,
                SettingsIdentifier = settingsIdentifier,
            };
            picker.FileTypeChoices.Add(typeName, new List<string> { extension });
            // A desktop app's picker needs its window.
            if (App.AppWindow != null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.AppWindow));
            }
            var file = await picker.PickSaveFileAsync();
            return file?.Path;
        }

        private static async Task<int> GetPageCountAsync(string pdfPath)
        {
            if (!File.Exists(pdfPath)) return 0;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(pdfPath);
                return (int)(await WinPdf.PdfDocument.LoadFromFileAsync(file)).PageCount;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't read {pdfPath}: {ex}");
                return 0;
            }
        }

        private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T found) return found;
                if (FindDescendant<T>(child) is { } deeper) return deeper;
            }
            return null;
        }

        private async void DeletePieceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var card = FindCard((sender as MenuFlyoutItem)?.CommandParameter);
            if (card == null || _project == null) return;

            var dialog = CreateDialog("Delete piece?",
                Dialogs.Text("Are you sure you want to delete the piece '" + card.DisplayTitle + "'? This cannot be undone."),
                "Delete", "Cancel", ContentDialogButton.Close);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            _project.Pieces.RemoveAll(p => p.Id == card.Id);
            _pieceCards.Remove(card);
            UpdateCommandStates();
            await SaveProjectAsync();
        }

        #endregion

        #region Reorder pieces

        private async void ReorderPiecesButton_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _pieceCards.Count < 2) return;

            // Its own order, so Cancel leaves the page's alone.
            var list = new PieceReorderList(_pieceCards) { MaxHeight = 400 };
            var hint = new TextBlock
            {
                Text = "Drag the pieces up or down to change their order.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var dialog = CreateDialog("Reorder pieces", new StackPanel { MinWidth = 320, Children = { hint, list } }, "Save", "Cancel");

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await ApplyPieceOrderAsync(list.Order.Select(c => c.Id).ToList());
        }

        /// <summary>Puts the pieces (and their cards) in the given order and saves it.</summary>
        private async Task ApplyPieceOrderAsync(IReadOnlyList<Guid> order)
        {
            if (_project == null || order.SequenceEqual(_project.Pieces.Select(p => p.Id))) return;

            var position = new Dictionary<Guid, int>();
            for (int i = 0; i < order.Count; i++) position.TryAdd(order[i], i);
            // (A piece missing from the order, which shouldn't happen, goes to the end rather than being lost.)
            _project.Pieces = _project.Pieces
                .OrderBy(p => position.TryGetValue(p.Id, out var i) ? i : int.MaxValue)
                .ToList();

            // Move the cards rather than recreate them, so their thumbnails stay.
            for (int target = 0; target < _project.Pieces.Count && target < _pieceCards.Count; target++)
            {
                var id = _project.Pieces[target].Id;
                for (int from = target + 1; from < _pieceCards.Count; from++)
                {
                    if (_pieceCards[from].Id == id)
                    {
                        _pieceCards.Move(from, target);
                        break;
                    }
                }
            }

            await SaveProjectAsync();
        }

        /// <summary>
        /// Fits a piece's "..." menu to the piece. Without a PDF it has Add PDF (in details view) in place of Hide piece,
        /// and no Trim PDF or Adjust preview. Greyed out: Adjust preview if the PDF can't be read, Trim PDF as well if it
        /// has only one page, and the moves that would take it past the top or bottom.
        /// </summary>
        private void PieceMenuFlyout_Opening(object sender, object e)
        {
            if (sender is not MenuFlyout menu) return;
            static Visibility ShownIf(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            {
                if (item.Tag is not string tag) continue;
                var card = FindCard(item.CommandParameter);
                var hasPdf = card?.HasPdf == true;
                switch (tag)
                {
                    case "Trim":
                        item.Visibility = ShownIf(hasPdf);
                        // Until the thumbnail is in, the page count isn't known; the dialog then finds it.
                        item.IsEnabled = hasPdf && (card!.PdfPageCount == null || card.PdfPageCount > 1);
                        break;
                    case "Preview":
                        item.Visibility = ShownIf(hasPdf);
                        // (A count of 0: the PDF can't be read, so there's no page to show.)
                        item.IsEnabled = hasPdf && card!.PdfPageCount != 0;
                        break;
                    case "Hide":
                        item.Visibility = ShownIf(hasPdf);
                        break;
                    case "AddPdf":
                        item.Visibility = ShownIf(!hasPdf);
                        break;
                    default:
                        var from = card == null ? -1 : _pieceCards.IndexOf(card);
                        item.IsEnabled = from >= 0 && MoveTarget(from, tag) != from;
                        break;
                }
            }

            // A section left with nothing showing loses its separator, so two never meet.
            var afterSeparator = true;
            foreach (var entry in menu.Items)
            {
                if (entry is MenuFlyoutSeparator separator)
                {
                    separator.Visibility = ShownIf(!afterSeparator);
                    afterSeparator = true;
                }
                else if (entry.Visibility == Visibility.Visible)
                {
                    afterSeparator = false;
                }
            }
        }

        /// <summary>Move up, Move down, Move to top or Move to bottom (which one is the item's Tag).</summary>
        private async void MovePieceMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuFlyoutItem { Tag: string direction } item) return;
            var card = FindCard(item.CommandParameter);
            var from = card == null ? -1 : _pieceCards.IndexOf(card);
            if (card == null || from < 0) return;
            var to = MoveTarget(from, direction);
            if (to == from) return;

            var order = _pieceCards.Select(c => c.Id).ToList();
            order.RemoveAt(from);
            order.Insert(to, card.Id);
            await ApplyPieceOrderAsync(order);

            // Moving the card replaced it, "..." button and all, so the focus the menu hands back on closing had
            // nowhere to go. Give it to the card's new "..." button, which also scrolls the card into view.
            FocusPieceMoreButton(card);
        }

        /// <summary>Where a move in the given direction ("Up", "Down", "Top" or "Bottom") takes the piece at this index.</summary>
        private int MoveTarget(int index, string direction) => direction switch
        {
            "Up" => Math.Max(index - 1, 0),
            "Down" => Math.Min(index + 1, _pieceCards.Count - 1),
            "Top" => 0,
            "Bottom" => _pieceCards.Count - 1,
            _ => index,
        };

        /// <summary>Focuses the "..." button of the piece's card, or of its row in details view.</summary>
        private void FocusPieceMoreButton(PieceCardViewModel card)
        {
            var items = DetailsViewPanel.Visibility == Visibility.Visible ? PieceRowsItemsControl : PiecesItemsControl;
            items.UpdateLayout();
            if (items.ContainerFromItem(card) is DependencyObject container
                && VisualTreeHelper.GetChildrenCount(container) > 0
                && VisualTreeHelper.GetChild(container, 0) is FrameworkElement cardRoot
                && cardRoot.FindName("PieceMoreButton") is Button moreButton)
            {
                moreButton.Focus(FocusState.Programmatic);
            }
        }

        #endregion

        #region Add piece

        /// <summary>Add piece: laid out as Edit piece, with the PDF too (which can also be added later, with Add PDF).</summary>
        private async void AddPieceButton_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _storage == null) return;

            var newPiece = new AddPieceViewModel();
            var content = new ContentControl
            {
                Content = newPiece,
                ContentTemplate = (DataTemplate)Resources["AddPieceTemplate"],
                IsTabStop = false,
            };
            var dialog = CreateDialog("Add piece", content, "Add", "Cancel");
            // As when editing a piece, Add waits for a title or a composer.
            dialog.IsPrimaryButtonEnabled = newPiece.IsValid;
            newPiece.PropertyChanged += (_, _) => dialog.IsPrimaryButtonEnabled = newPiece.IsValid;
            // (In case Add is pressed before the property change above has gone through.)
            dialog.PrimaryButtonClick += (_, args) => args.Cancel = !newPiece.IsValid;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var piece = new Piece { Title = newPiece.Title.Trim(), Composer = newPiece.Composer.Trim() };
            try
            {
                if (newPiece.PdfPath is string pdfPath && File.Exists(pdfPath))
                {
                    piece.Pdfs.Add(await AddPdfAsync(pdfPath));
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Couldn't add the piece", "The PDF couldn't be copied into the project: " + ex.Message);
                return;
            }

            _project.Pieces.Add(piece);
            _pieceCards.Add(CreateCard(piece));
            UpdateCommandStates();
            await SaveProjectAsync();
            _ = LoadThumbnailsAsync();
        }

        /// <summary>Add piece's Choose PDF (the button's DataContext is the dialog's AddPieceViewModel).</summary>
        private async void ChooseNewPiecePdfButton_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is AddPieceViewModel newPiece && await PickPdfAsync() is string path)
            {
                newPiece.PdfPath = path;
            }
        }

        /// <summary>
        /// Add PDF, on a piece without one (in place of its Hide piece, or in its "..." menu in details view): asks for
        /// a PDF straight away and gives it to the piece.
        /// </summary>
        private async void AddPdfButton_Click(object sender, RoutedEventArgs e)
        {
            var card = CardFor(sender);
            if (card == null || card.HasPdf) return;
            if (await PickPdfAsync() is string path) await AddPdfToPieceAsync(card, path);
        }

        private async Task AddPdfToPieceAsync(PieceCardViewModel card, string pdfPath)
        {
            var piece = FindPiece(card);
            if (piece == null) return;
            PdfDocument pdf;
            try
            {
                pdf = await AddPdfAsync(pdfPath);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Couldn't add the PDF", "The PDF couldn't be copied into the project: " + ex.Message);
                return;
            }

            piece.Pdfs.Add(pdf);
            // The card swaps Add PDF for Hide piece and shows the page count now, and the PDF once its preview is rendered.
            card.PdfPageCount = pdf.PageCount > 0 ? pdf.PageCount : null;
            card.PdfFileName = pdf.FileName;
            UpdateCommandStates();
            await SaveProjectAsync();
            _ = LoadThumbnailsAsync();
        }

        /// <summary>Asks for a PDF with File Explorer's file picker: its path, or null if none was chosen.</summary>
        private static async Task<string?> PickPdfAsync()
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".pdf");
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            // A desktop app's picker needs its window.
            if (App.AppWindow != null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.AppWindow));
            }
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }

        /// <summary>
        /// A chosen PDF, for a piece: copied into the project (or for a new project, noted until it's added), with its
        /// pages counted, so its card shows them before its preview is in.
        /// </summary>
        private async Task<PdfDocument> AddPdfAsync(string sourcePath)
        {
            var pdf = IsNewProject ? AddPdfToNewProject(sourcePath) : CopyPdfIntoProject(sourcePath);
            // (The copy is counted, not the original: reading a PDF holds it open for a while.)
            if ((await GetPdfLocatorAsync())?.Invoke(pdf.FileName) is string path) pdf.PageCount = await GetPageCountAsync(path);
            return pdf;
        }

        /// <summary>
        /// Copies a PDF into the project's pdfs folder for a new piece. It never replaces one that's there: each piece
        /// has its own copy, so if another piece's PDF has the same name (it may be the same PDF, for another part of
        /// it), this one is saved as "Name (1).pdf" and so on.
        /// </summary>
        private PdfDocument CopyPdfIntoProject(string sourcePath)
        {
            var pdfsFolder = Path.Combine(_storage!.GetProjectFolderPath(_project!), "pdfs");
            Directory.CreateDirectory(pdfsFolder);
            var namesInUse = _project!.Pieces.SelectMany(p => p.Pdfs ?? new List<PdfDocument>()).Select(pdf => pdf.FileName);
            var fileName = PdfFileNames.Unique(Path.GetFileName(sourcePath), pdfsFolder, namesInUse);
            File.Copy(sourcePath, Path.Combine(pdfsFolder, fileName), overwrite: false);
            return new PdfDocument { Id = Guid.NewGuid(), FileName = fileName };
        }

        /// <summary>
        /// A new project's PDF for a new piece. It stays where it is until Add project copies it in, but gets its name
        /// in the project now, unique as in <see cref="CopyPdfIntoProject"/>.
        /// </summary>
        private PdfDocument AddPdfToNewProject(string sourcePath)
        {
            var namesInUse = _project!.Pieces.SelectMany(p => p.Pdfs ?? new List<PdfDocument>()).Select(pdf => pdf.FileName);
            var fileName = PdfFileNames.Unique(Path.GetFileName(sourcePath), null, namesInUse);
            _newProjectPdfSources[fileName] = sourcePath;
            return new PdfDocument { Id = Guid.NewGuid(), FileName = fileName };
        }

        #endregion

        #region Project commands

        private void OpenProjectButton_Click(object sender, RoutedEventArgs e)
        {
            if (_projectId is Guid id)
            {
                MainWindow.Current?.ShowProjectFullscreen(id.ToString());
            }
        }

        private async void DeleteProjectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _storage == null) return;
            var project = _project;

            var dialog = CreateDialog("Delete project?",
                Dialogs.Text("Are you sure you want to delete the project '" + project.Name + "'? Its pieces and PDFs will be deleted too. This cannot be undone."),
                "Delete", "Cancel", ContentDialogButton.Close);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            try
            {
                await _storage.DeleteProjectAsync(project.Id);
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Delete failed", "Failed to delete project: " + ex.Message);
                return;
            }

            if (MainWindow.Current is MainWindow window)
            {
                // Lists the projects that are left and goes to Home (or New Project, if none are).
                await window.PopulateProjectNavItemsAsync();
                window.RemoveProjectFromHistory(project.Id.ToString());
            }
        }

        /// <summary>
        /// Saves the new project, copying its pieces' PDFs into its folder, and opens its page. (If anything fails,
        /// what was saved is removed again, so Add project can simply be tried again.)
        /// </summary>
        private async void AddProjectButton_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _storage == null) return;
            // Keep what's being typed. (A click here ends an edit anyway; this makes sure it has.)
            await EndTitleEditAsync(save: true);
            await EndDescriptionEditAsync(save: true);
            if (_project.Name.Length == 0)
            {
                BeginTitleEdit(selectAll: false);
                return;
            }

            var project = _project;
            var storage = _storage;
            AddProjectButton.IsEnabled = false;
            try
            {
                var settings = AppSettings.Current;
                project.Storage.Provider = settings.StorageProvider;
                project.Storage.Path = settings.ProjectsRoot;
                await storage.CreateProjectAsync(project);

                var pdfs = project.Pieces.SelectMany(p => p.Pdfs ?? new List<PdfDocument>()).ToList();
                if (pdfs.Count > 0)
                {
                    var pdfsFolder = Path.Combine(storage.GetProjectFolderPath(project), "pdfs");
                    Directory.CreateDirectory(pdfsFolder);
                    foreach (var pdf in pdfs)
                    {
                        // (Their names are all different, and the folder's new, so nothing is replaced.)
                        File.Copy(_newProjectPdfSources[pdf.FileName], Path.Combine(pdfsFolder, pdf.FileName), overwrite: false);
                    }
                    await storage.SaveProjectAsync(project);
                }
            }
            catch (Exception ex)
            {
                try { await storage.DeleteProjectAsync(project.Id); } catch { /* It may not have got as far as a folder. */ }
                await ShowMessageAsync("Couldn't add the project", ex.Message);
                UpdateAddProjectButton();
                return;
            }

            _leavingNewProject = true;
            // List it in the navigation pane first, so its page's item there is selected.
            if (MainWindow.Current != null) await MainWindow.Current.PopulateProjectNavItemsAsync(suppressNavigation: true);
            Frame?.Navigate(typeof(ProjectDetailsPage), project.Id.ToString());
        }

        /// <summary>Leaves the new project, after asking if anything's been entered.</summary>
        private async void CancelNewProjectButton_Click(object sender, RoutedEventArgs e)
        {
            if (!await ConfirmDiscardNewProjectAsync()) return;
            _leavingNewProject = true;
            if (Frame?.CanGoBack == true) Frame.GoBack();
            else Frame?.Navigate(typeof(HomePage));
        }

        /// <summary>Leaving a new project with anything entered (from the navigation pane, Back...) asks first.</summary>
        protected override async void OnNavigatingFrom(NavigatingCancelEventArgs e)
        {
            base.OnNavigatingFrom(e);
            if (!IsNewProject || _leavingNewProject || !HasUnsavedNewProject()) return;

            // Stay, at least until the user says otherwise. (Set before the dialog: the navigation goes on without it.)
            e.Cancel = true;
            if (!await ConfirmDiscardNewProjectAsync()) return;

            // Go where it was going.
            _leavingNewProject = true;
            if (e.NavigationMode == NavigationMode.Back && Frame.CanGoBack) Frame.GoBack();
            else if (e.NavigationMode == NavigationMode.Forward && Frame.CanGoForward) Frame.GoForward();
            else Frame.Navigate(e.SourcePageType, e.Parameter);
        }

        /// <summary>Whether a new project has anything entered that leaving would lose.</summary>
        private bool HasUnsavedNewProject() =>
            IsNewProject && _project != null &&
            (_project.Name.Length > 0 || _project.Description.Length > 0 || _project.Pieces.Count > 0
             // (Typed, but the edit not ended yet.)
             || TitleBox.Text.Trim().Length > 0 || DescriptionBox.Text.Trim().Length > 0);

        /// <returns>Whether to leave the new project: yes if nothing's been entered, or if the user discards it.</returns>
        private async Task<bool> ConfirmDiscardNewProjectAsync()
        {
            if (!HasUnsavedNewProject()) return true;
            // Already asking: the question that's open answers this try to leave as well (stay, for now). Another try
            // can come while it's opening (a quick second click on the navigation pane or on Cancel), and asking again
            // would open a second ContentDialog, which throws (only one can be open at a time).
            if (_discardQuestionOpen) return false;

            _discardQuestionOpen = true;
            try
            {
                var dialog = CreateDialog("Discard this project?",
                    "It hasn't been added yet, so if you leave, its name, description and pieces will be lost.",
                    "Discard", "Keep editing", ContentDialogButton.Close);
                return await dialog.ShowAsync() == ContentDialogResult.Primary;
            }
            finally
            {
                _discardQuestionOpen = false;
            }
        }

        #endregion

        #region Editing the name and description in place

        // TitleBox and DescriptionBox are each a single text box that looks like plain text until it's being
        // edited (InlineEditTextBoxStyle), so the text never moves. Clicking one starts editing; so does Enter or
        // F2 when it has the keyboard focus (tabbing onto it only focuses it). Enter or Tab saves (Shift+Enter is a
        // new line in the description), as does clicking anywhere else; Escape puts the old text back.

        /// <summary>Shows the box's editing chrome (or hides it) and lets it (or stops it) take typing.</summary>
        private static void SetEditingLook(TextBox box, bool editing)
        {
            box.IsReadOnly = !editing;
            // Full width while editing; just the text's width otherwise, so the hover fill fits the text.
            box.HorizontalAlignment = editing ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            // The editing chrome shows where the focus is, so the focus rectangle is only for the plain look.
            box.UseSystemFocusVisuals = !editing;
            VisualStateManager.GoToState(box, editing ? "Editing" : "Viewing", false);
            if (!editing) box.Select(0, 0);
        }

        // The hover fill. TextBox's own PointerOver state isn't used for it because a focused text box never enters
        // that state, and these keep the focus after an edit ends (a click onto the page doesn't move it), so the
        // fill would stop showing for good once the box had been edited.
        private void InlineEditBox_PointerEntered(object sender, PointerRoutedEventArgs e) =>
            VisualStateManager.GoToState((Control)sender, "Hovered", false);

        private void InlineEditBox_PointerExited(object sender, PointerRoutedEventArgs e) =>
            VisualStateManager.GoToState((Control)sender, "NotHovered", false);

        /// <param name="selectAll">From the keyboard: select it all, as when renaming. (A click puts the caret where it was clicked.)</param>
        private void BeginTitleEdit(bool selectAll)
        {
            if (_editingTitle || _project == null || !TitleBox.IsEnabled) return;
            _editingTitle = true;
            SetEditingLook(TitleBox, true);
            if (TitleBox.FocusState == FocusState.Unfocused) TitleBox.Focus(FocusState.Programmatic);
            if (selectAll) TitleBox.SelectAll();
        }

        private async void TitleBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!_editingTitle)
            {
                if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.F2)
                {
                    e.Handled = true;
                    BeginTitleEdit(selectAll: true);
                }
                return;
            }

            if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                await EndTitleEditAsync(save: e.Key == VirtualKey.Enter);
            }
            else if (e.Key == VirtualKey.Tab && !IsShiftDown())
            {
                // On to editing the description. (Shift+Tab leaves the page's header: it moves the focus back, and
                // LostFocus saves.)
                e.Handled = true;
                await MoveEditAsync(toDescription: true);
            }
        }

        /// <summary>
        /// Tab from editing the name, or Shift+Tab from editing the description: saves it and goes on to editing the
        /// other, ready to type over (rather than only focusing it, which would take Enter to start editing).
        /// </summary>
        private async Task MoveEditAsync(bool toDescription)
        {
            // Start the other edit before this one's save finishes, so nothing typed meanwhile goes astray.
            var ending = toDescription ? EndTitleEditAsync(save: true) : EndDescriptionEditAsync(save: true);
            if (toDescription) BeginDescriptionEdit(selectAll: true);
            else BeginTitleEdit(selectAll: true);
            await ending;
        }

        private static bool IsShiftDown() =>
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        private async void TitleBox_LostFocus(object sender, RoutedEventArgs e)
        {
            // Its right-click menu takes the focus while it's open; the edit isn't over.
            if (IsTextMenuOpen(TitleBox)) return;
            await EndTitleEditAsync(save: true);
        }

        private async Task EndTitleEditAsync(bool save)
        {
            if (!_editingTitle) return;
            _editingTitle = false;

            // A project always has a name, so clearing it keeps the old one.
            var newName = TitleBox.Text.Trim();
            var changed = save && _project != null && newName.Length > 0 && newName != _project.Name;
            if (changed) _project!.Name = newName;
            // Show what's kept: the trimmed new name, or the old one if cancelled or cleared.
            if (_project != null) TitleBox.Text = _project.Name;
            SetEditingLook(TitleBox, false);

            if (changed && await SaveProjectAsync() && !IsNewProject && MainWindow.Current != null)
            {
                // The navigation pane lists projects by name. (A new project isn't listed until it's added.)
                await MainWindow.Current.PopulateProjectNavItemsAsync(suppressNavigation: true);
            }
        }

        private void BeginDescriptionEdit(bool selectAll)
        {
            if (_editingDescription || _project == null || !DescriptionBox.IsEnabled) return;
            _editingDescription = true;
            SetEditingLook(DescriptionBox, true);
            if (DescriptionBox.FocusState == FocusState.Unfocused) DescriptionBox.Focus(FocusState.Programmatic);
            if (selectAll) DescriptionBox.SelectAll();
        }

        // PreviewKeyDown, because the text box takes Enter (for a new line) before KeyDown would see it.
        private async void DescriptionBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!_editingDescription)
            {
                if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.F2)
                {
                    e.Handled = true;
                    BeginDescriptionEdit(selectAll: true);
                }
                return;
            }

            var shiftDown = IsShiftDown();
            // Enter saves; Shift+Enter starts a new line. Tab moves the focus on, and LostFocus saves.
            if ((e.Key == VirtualKey.Enter && !shiftDown) || e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                await EndDescriptionEditAsync(save: e.Key == VirtualKey.Enter);
            }
            else if (e.Key == VirtualKey.Tab && shiftDown)
            {
                // Back to editing the name.
                e.Handled = true;
                await MoveEditAsync(toDescription: false);
            }
        }

        private async void DescriptionBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (IsTextMenuOpen(DescriptionBox)) return;
            await EndDescriptionEditAsync(save: true);
        }

        private async Task EndDescriptionEditAsync(bool save)
        {
            if (!_editingDescription) return;
            _editingDescription = false;

            var newDescription = DescriptionBox.Text.Trim();
            var changed = save && _project != null && newDescription != _project.Description;
            if (changed) _project!.Description = newDescription;
            if (_project != null) DescriptionBox.Text = _project.Description;
            SetEditingLook(DescriptionBox, false);

            if (changed) await SaveProjectAsync();
        }

        private static bool IsTextMenuOpen(TextBox box) =>
            box.ContextFlyout?.IsOpen == true || box.SelectionFlyout?.IsOpen == true;

        private async void Page_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            var inTitle = IsWithin(source, TitleBox);
            var inDescription = IsWithin(source, DescriptionBox);

            // A right-click opens the text menu (copy, paste) without starting an edit.
            if (!e.GetCurrentPoint(null).Properties.IsRightButtonPressed)
            {
                if (inTitle) BeginTitleEdit(selectAll: false);
                if (inDescription) BeginDescriptionEdit(selectAll: false);
            }

            // Clicking anywhere else saves, even somewhere that can't take the focus (so no LostFocus comes).
            if (_editingTitle && !inTitle) await EndTitleEditAsync(save: true);
            if (_editingDescription && !inDescription) await EndDescriptionEditAsync(save: true);
        }

        private static bool IsWithin(DependencyObject? element, DependencyObject ancestor)
        {
            for (; element != null; element = VisualTreeHelper.GetParent(element))
            {
                if (element == ancestor) return true;
            }
            return false;
        }

        #endregion

        #region Helpers

        /// <returns>Whether it saved; if not, the user has been told why.</returns>
        private async Task<bool> SaveProjectAsync()
        {
            if (_project == null || _storage == null) return false;
            // A new project is only saved when it's added.
            if (IsNewProject) return true;
            try
            {
                await _storage.SaveProjectAsync(_project);
                return true;
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Couldn't save the project", ex.Message);
                return false;
            }
        }

        private ContentDialog CreateDialog(string title, object content, string? primaryButtonText, string closeButtonText,
            ContentDialogButton defaultButton = ContentDialogButton.Primary) =>
            Dialogs.Create(this, title, content, primaryButtonText, closeButtonText, defaultButton);

        private Task ShowMessageAsync(string title, string text) => Dialogs.ShowMessageAsync(this, title, text);

        #endregion
    }
}
