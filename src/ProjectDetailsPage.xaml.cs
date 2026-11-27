using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

        public ProjectDetailsPage()
        {
            InitializeComponent();
            PiecesItemsControl.ItemsSource = _pieceCards;

            // Clicking off a text box onto something that can't take focus (the page, a card) leaves the focus where it
            // is, so no LostFocus comes; catch those clicks here, including ones the controls under them handle.
            AddHandler(PointerPressedEvent, new PointerEventHandler(Page_PointerPressed), handledEventsToo: true);

            foreach (var box in new[] { TitleBox, DescriptionBox })
            {
                box.AddHandler(PointerEnteredEvent, new PointerEventHandler(InlineEditBox_PointerEntered), handledEventsToo: true);
                box.AddHandler(PointerExitedEvent, new PointerEventHandler(InlineEditBox_PointerExited), handledEventsToo: true);
            }
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (e.Parameter is string idStr && Guid.TryParse(idStr, out var id))
            {
                _projectId = id;
                _ = LoadProjectAsync(id);
            }
        }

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
            DatesText.Text = string.Empty;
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

            var opened = _project.LastOpened is DateTime lastOpened ? "Opened " + FormatDay(lastOpened) : "Not opened yet";
            DatesText.Text = "Created " + FormatDay(_project.Created) + " · " + opened;
        }

        /// <summary>"today", "yesterday", or the date, for a time stored in UTC.</summary>
        private static string FormatDay(DateTime utc)
        {
            var day = utc.ToLocalTime().Date;
            if (day == DateTime.Today) return "today";
            if (day == DateTime.Today.AddDays(-1)) return "yesterday";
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
                if (previous.TryGetValue(piece.Id, out var old) && old.PdfFileName == card.PdfFileName && old.PageRange == card.PageRange)
                {
                    card.Thumbnail = old.Thumbnail;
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
            IsHidden = piece.IsHidden,
        };

        private PieceCardViewModel? FindCard(object? commandParameter) =>
            commandParameter is Guid id ? _pieceCards.FirstOrDefault(c => c.Id == id) : null;

        private Piece? FindPiece(PieceCardViewModel? card) =>
            card == null ? null : _project?.Pieces.FirstOrDefault(p => p.Id == card.Id);

        private void UpdateCommandStates()
        {
            ReorderPiecesButton.IsEnabled = _pieceCards.Count > 1;
            // The project view shows the PDFs of the pieces that aren't hidden, so with none there's nothing to open.
            OpenProjectButton.IsEnabled = _project?.HasMusicToShow() == true;
        }

        private async Task<string?> GetPdfsFolderAsync()
        {
            if (_project == null || _storage == null) return null;
            var project = _project;
            var storage = _storage;
            try
            {
                // Finding the project's folder reads every project.json, so keep it off the UI thread.
                return Path.Combine(await Task.Run(() => storage.GetProjectFolderPath(project)), "pdfs");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't find the folder of project {project.Id}: {ex}");
                return null;
            }
        }

        /// <summary>Renders the thumbnails the cards don't have yet, one at a time.</summary>
        private async Task LoadThumbnailsAsync()
        {
            var generation = ++_thumbnailGeneration;
            var pdfsFolder = await GetPdfsFolderAsync();
            if (pdfsFolder == null) return;

            foreach (var card in _pieceCards.ToList())
            {
                if (generation != _thumbnailGeneration) return;
                if (card.Thumbnail != null || card.PdfFileName == null) continue;
                card.Thumbnail = await RenderThumbnailAsync(Path.Combine(pdfsFolder, card.PdfFileName), card.PageRange);
            }
        }

        /// <summary>
        /// The first page shown of the PDF (the card shows the top of it): its first page, or the first of its trimmed
        /// range. Null if it can't be read.
        /// </summary>
        private static async Task<ImageSource?> RenderThumbnailAsync(string pdfPath, string? pageRange)
        {
            if (!File.Exists(pdfPath)) return null;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(pdfPath);
                var pdf = await WinPdf.PdfDocument.LoadFromFileAsync(file);
                if (pdf.PageCount == 0) return null;

                using var page = pdf.GetPage((uint)PageRanges.PageIndexesToShow(pageRange, (int)pdf.PageCount)[0]);
                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream, new WinPdf.PdfPageRenderOptions { DestinationWidth = ThumbnailRenderWidth });
                stream.Seek(0);

                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't render a thumbnail of {pdfPath}: {ex}");
                return null;
            }
        }

        private async void EditPieceButton_Click(object sender, RoutedEventArgs e)
        {
            var card = FindCard((sender as Button)?.CommandParameter);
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

        /// <summary>Hides the piece from the project view and present mode, or shows it again.</summary>
        private async void HidePieceButton_Click(object sender, RoutedEventArgs e)
        {
            var card = FindCard((sender as Button)?.CommandParameter);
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

            var pdfsFolder = await GetPdfsFolderAsync();
            var pdfPath = pdfsFolder == null ? null : Path.Combine(pdfsFolder, pdf.FileName);
            var pageCount = pdfPath == null ? 0 : await GetPageCountAsync(pdfPath);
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
            card.Thumbnail = await RenderThumbnailAsync(pdfPath, range) ?? card.Thumbnail;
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
                "Are you sure you want to delete the piece '" + card.DisplayTitle + "'? This cannot be undone.",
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

            // A copy, so Cancel leaves the page's order alone.
            var order = new ObservableCollection<PieceCardViewModel>(_pieceCards);
            // (Its rows show a hand cursor.)
            var list = new ReorderListView
            {
                ItemsSource = order,
                ItemTemplate = (DataTemplate)Resources["ReorderPieceTemplate"],
                SelectionMode = ListViewSelectionMode.None,
                // Nothing happens on a click, but without it (and with no selection) the rows show no hover.
                IsItemClickEnabled = true,
                CanDragItems = true,
                CanReorderItems = true,
                AllowDrop = true,
                MaxHeight = 400,
            };
            // The rows' hover fill is faint in light theme, as the name's and description's was, so use the same
            // fill as those. (High contrast keeps the list's own.) The dialog takes the page's theme, so it's fixed.
            if (!new AccessibilitySettings().HighContrast
                && Resources.ThemeDictionaries.TryGetValue(ActualTheme == ElementTheme.Light ? "Light" : "Default", out var themeResources)
                && themeResources is ResourceDictionary themeDictionary
                && themeDictionary.TryGetValue("InlineEditHoverBrush", out var hoverBrush))
            {
                list.Resources["ListViewItemBackgroundPointerOver"] = hoverBrush;
            }
            var hint = new TextBlock
            {
                Text = "Drag the pieces up or down to change their order.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            };
            var dialog = CreateDialog("Reorder pieces", new StackPanel { MinWidth = 320, Children = { hint, list } }, "Save", "Cancel");

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await ApplyPieceOrderAsync(order.Select(c => c.Id).ToList());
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
        /// Greys out, in a piece's "..." menu, Trim PDF if the piece has no PDF, and the moves that would take it past
        /// the top or bottom.
        /// </summary>
        private void PieceMenuFlyout_Opening(object sender, object e)
        {
            if (sender is not MenuFlyout menu) return;
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            {
                if (item.Tag is not string tag) continue;
                var card = FindCard(item.CommandParameter);
                if (tag == "Trim")
                {
                    item.IsEnabled = card?.PdfFileName != null;
                    continue;
                }
                var from = card == null ? -1 : _pieceCards.IndexOf(card);
                item.IsEnabled = from >= 0 && MoveTarget(from, tag) != from;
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

        private void FocusPieceMoreButton(PieceCardViewModel card)
        {
            PiecesItemsControl.UpdateLayout();
            if (PiecesItemsControl.ContainerFromItem(card) is DependencyObject container
                && VisualTreeHelper.GetChildrenCount(container) > 0
                && VisualTreeHelper.GetChild(container, 0) is FrameworkElement cardRoot
                && cardRoot.FindName("PieceMoreButton") is Button moreButton)
            {
                moreButton.Focus(FocusState.Programmatic);
            }
        }

        #endregion

        #region Add piece

        private async void AddPieceButton_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _storage == null) return;

            var panel = new StackPanel { Spacing = 8 };
            var titleBox = new TextBox { PlaceholderText = "Piece Title" };
            var composerBox = new TextBox { PlaceholderText = "Composer" };
            var chooseButton = new Button { Content = "Choose PDF" };
            var fileNameText = new TextBlock { FontSize = 12, Foreground = (SolidColorBrush)Application.Current.Resources["SystemControlForegroundBaseMediumBrush"] };

            string? chosenPath = null;

            chooseButton.Click += async (s, ev) =>
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".pdf");
                picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
                if (App.AppWindow != null)
                {
                    var hwnd = WindowNative.GetWindowHandle(App.AppWindow);
                    InitializeWithWindow.Initialize(picker, hwnd);
                }
                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    chosenPath = file.Path;
                    chooseButton.Content = "Change PDF";
                    fileNameText.Text = file.Name;
                }
            };

            panel.Children.Add(titleBox);
            panel.Children.Add(composerBox);
            panel.Children.Add(chooseButton);
            panel.Children.Add(fileNameText);

            var dlg = CreateDialog("Add Piece", panel, "Add", "Cancel");
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

            var title = titleBox.Text?.Trim() ?? string.Empty;
            var composer = composerBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(composer))
            {
                await ShowMessageAsync("Sheet Music App", "Please enter a title or composer for the piece.");
                return;
            }

            var newPiece = new Piece { Title = title, Composer = composer };
            try
            {
                if (!string.IsNullOrEmpty(chosenPath) && File.Exists(chosenPath))
                {
                    var pdf = new PdfDocument { Id = Guid.NewGuid(), FileName = Path.GetFileName(chosenPath) };
                    newPiece.Pdfs.Add(pdf);
                    var projectFolder = _storage.GetProjectFolderPath(_project);
                    var pdfsFolder = Path.Combine(projectFolder, "pdfs");
                    Directory.CreateDirectory(pdfsFolder);
                    var destPath = Path.Combine(pdfsFolder, pdf.FileName);
                    File.Copy(chosenPath, destPath, true);
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Couldn't add the piece", "The PDF couldn't be copied into the project: " + ex.Message);
                return;
            }

            _project.Pieces.Add(newPiece);
            _pieceCards.Add(CreateCard(newPiece));
            UpdateCommandStates();
            await SaveProjectAsync();
            _ = LoadThumbnailsAsync();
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
                "Are you sure you want to delete the project '" + project.Name + "'? Its pieces and PDFs will be deleted too. This cannot be undone.",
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

            // Tab needs nothing here: it moves the focus on, and LostFocus saves.
            if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                await EndTitleEditAsync(save: e.Key == VirtualKey.Enter);
            }
        }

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

            if (changed && await SaveProjectAsync() && MainWindow.Current != null)
            {
                // The navigation pane lists projects by name.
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

            var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            // Enter saves; Shift+Enter starts a new line. Tab moves the focus on, and LostFocus saves.
            if ((e.Key == VirtualKey.Enter && !shiftDown) || e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                await EndDescriptionEditAsync(save: e.Key == VirtualKey.Enter);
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
            ContentDialogButton defaultButton = ContentDialogButton.Primary)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = content,
                CloseButtonText = closeButtonText,
                DefaultButton = defaultButton,
            };
            if (primaryButtonText != null) dialog.PrimaryButtonText = primaryButtonText;
            // A dialog made in code doesn't get WinUI's current dialog style by itself.
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out var style) && style is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }
            if (XamlRoot != null) dialog.XamlRoot = XamlRoot;
            // A dialog isn't inside the page, so it doesn't follow the app's theme (Settings sets it on the window's
            // content) unless told to: after a switch from the system's theme it kept the system's.
            dialog.RequestedTheme = ActualTheme;
            return dialog;
        }

        private async Task ShowMessageAsync(string title, string text)
        {
            await CreateDialog(title, text, null, "OK", ContentDialogButton.Close).ShowAsync();
        }

        #endregion
    }
}
