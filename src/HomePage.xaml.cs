using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;

namespace Sheet_Music_App
{
    /// <summary>
    /// How the projects are sorted, on Home and in the navigation pane (each ComboBoxItem's Tag in Sort by, and
    /// AppSettings.HomeSort). See <see cref="ProjectListOptions"/>.
    /// </summary>
    public enum HomeSort
    {
        LengthLargest, LengthSmallest, PiecesMost, PiecesFewest, NameAToZ, NameZToA,
        CreatedNewest, CreatedOldest, OpenedRecent, OpenedOldest,
    }

    /// <summary>
    /// Which projects show, on Home and in the navigation pane (each ComboBoxItem's Tag in Filter by, and
    /// AppSettings.HomeFilter).
    /// </summary>
    public enum HomeFilter
    {
        All,
        /// <summary>Projects with at least one piece.</summary>
        NotEmpty,
        WithDescription,
    }

    /// <summary>
    /// Home: a welcome (with New project and Import project), Jump back in, then the projects, filtered and sorted as
    /// chosen (at first all of them, the most recently opened first), in a table like a project page's details view
    /// (Title, Created, Last opened, Pieces, Pages) or as cards like Windows Settings' app cards. Clicking one goes to
    /// that project's page.
    /// </summary>
    public sealed partial class HomePage : Page
    {
        // Every project, and those showing: filtered and sorted (ShowProjects).
        private List<HomeProjectRow> _allProjects = new();
        private readonly ObservableCollection<HomeProjectRow> _projects = new();
        // What's searched for (nothing, when the search box is empty).
        private ProjectSearch _search = new(string.Empty);
        // The storage the projects were listed from (for the "..." menus' commands).
        private LocalFolderStorage? _storage;
        // Counts the loads, so one that finishes after a later one started doesn't replace its rows.
        private int _loadVersion;
        // Jump back in's project, and what its preview shows (so a reload that changes nothing doesn't render it again).
        private HomeProjectRow? _jumpBackRow;
        private string? _jumpBackPreviewKey;
        // Whether there are no projects yet (the welcome says so), and the welcome card's shadow.
        private bool _noProjects;
        private DropShadow? _welcomeShadow;
        private SpriteVisual? _welcomeShadowSprite;

        // AppSettings.HomeView for card view (anything else is details view).
        private const string CardsHomeView = "Cards";
        private const string DetailsHomeView = "Details";

        // Card view's cards: at least this wide (as many across as fit, widened to fill the row), this tall, and this
        // far apart (each card's right and bottom margin, ProjectCardItemStyle).
        private const double CardMinWidth = 280;
        private const double CardHeight = 68;
        private const double CardGap = 4;

        public HomePage()
        {
            InitializeComponent();
            SetUpWelcome();
            ProjectsListView.ItemsSource = _projects;
            ProjectsGridView.ItemsSource = _projects;
            ShowHomeView(cards: AppSettings.Current.HomeView == CardsHomeView);

            // The remembered sort and filter (the navigation pane's list has them too).
            SelectTag(SortComboBox, ProjectListOptions.Sort.ToString());
            SelectTag(FilterComboBox, ProjectListOptions.Filter.ToString());
            UpdateSortFilterLook();
            UpdateColumns();

            Loaded += HomePage_Loaded;
            Unloaded += (_, _) => ProjectListOptions.Changed -= ProjectListOptions_Changed;
        }

        private static void SelectTag(ComboBox comboBox, string tag) =>
            comboBox.SelectedItem = comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == tag);

        private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // (Selecting the remembered sort in the constructor lands here too: nothing new then.)
            if ((SortComboBox.SelectedItem as ComboBoxItem)?.Tag is string tag && Enum.TryParse<HomeSort>(tag, out var sort))
            {
                ProjectListOptions.Choose(sort: sort);
            }
        }

        private void FilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if ((FilterComboBox.SelectedItem as ComboBoxItem)?.Tag is string tag && Enum.TryParse<HomeFilter>(tag, out var filter))
            {
                ProjectListOptions.Choose(filter: filter);
            }
        }

        /// <summary>Reset: all the projects again, the most recently opened first.</summary>
        private void ResetSortFilterButton_Click(object sender, RoutedEventArgs e) => ProjectListOptions.Reset();

        /// <summary>The sort or the filter has changed (here, or Reset): the projects in their new order.</summary>
        private void ProjectListOptions_Changed(object? sender, EventArgs e)
        {
            if (_search.IsEmpty) SelectTag(SortComboBox, ProjectListOptions.Sort.ToString());
            SelectTag(FilterComboBox, ProjectListOptions.Filter.ToString());
            UpdateSortFilterLook();
            UpdateColumns();
            ShowProjects();
        }

        /// <summary>
        /// A sort or filter that isn't the default shows in the accent colour (not Sort by while searching, when the
        /// results are in order of relevance), and Reset shows beside them.
        /// </summary>
        private void UpdateSortFilterLook()
        {
            ComboBoxAccent.Set(FilterComboBox, ProjectListOptions.Filter != ProjectListOptions.DefaultFilter);
            ComboBoxAccent.Set(SortComboBox, _search.IsEmpty && ProjectListOptions.Sort != ProjectListOptions.DefaultSort);
            ResetSortFilterButton.Visibility = ProjectListOptions.IsDefault ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>Searches as you type. (With the search box emptied, the projects are in the sort's order again.)</summary>
        private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            var wasSearching = !_search.IsEmpty;
            _search = new ProjectSearch(sender.Text);
            if (wasSearching == _search.IsEmpty)
            {
                UpdateSortBox();
                UpdateColumns();
            }
            ShowProjects();
        }

        /// <summary>
        /// Sort by: while searching, the results are in order of relevance, which it says (its placeholder, with nothing
        /// chosen), and it can't be changed; otherwise the sort chosen.
        /// </summary>
        private void UpdateSortBox()
        {
            SortComboBox.IsEnabled = _search.IsEmpty;
            if (_search.IsEmpty) SelectTag(SortComboBox, ProjectListOptions.Sort.ToString());
            else SortComboBox.SelectedItem = null;
            UpdateSortFilterLook();
        }

        /// <summary>
        /// The column the projects are sorted by, if it's one of details view's date or count columns (and not while
        /// searching, when the results are in order of relevance).
        /// </summary>
        private HomeColumn? SortColumn => !_search.IsEmpty ? null : ProjectListOptions.Sort switch
        {
            HomeSort.CreatedNewest or HomeSort.CreatedOldest => HomeColumn.Created,
            HomeSort.OpenedRecent or HomeSort.OpenedOldest => HomeColumn.LastOpened,
            HomeSort.PiecesMost or HomeSort.PiecesFewest => HomeColumn.Pieces,
            HomeSort.LengthLargest or HomeSort.LengthSmallest => HomeColumn.Pages,
            _ => null,
        };

        /// <summary>
        /// For the sort: each card's second line (sorted by date created or by pieces, it says when the project was made
        /// or how many pieces it has, instead of when it was last opened or how many pages it has), and which of details
        /// view's columns show.
        /// </summary>
        private void UpdateColumns()
        {
            var sortColumn = SortColumn;
            foreach (var row in _allProjects)
            {
                row.ShowOnCard(pieces: sortColumn == HomeColumn.Pieces, created: sortColumn == HomeColumn.Created);
            }
            ArrangeColumns();
        }

        // Details view's date and count columns, the header's and every row's (each row has this too).
        private HomeColumns Columns { get; } = new();

        // Details view's title column is at least this wide. Beside it: the border and padding (1 + 16 on the left,
        // 8 + 1 on the right), the icon's column and the "..." button's (as in DetailsViewPanel's columns).
        private const double TitleMinWidth = 180;
        private const double DetailsFixedWidth = 1 + 16 + 8 + 1 + 32 + 40;

        private void DetailsViewPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width != e.PreviousSize.Width) ArrangeColumns();
        }

        /// <summary>
        /// Details view's columns for its width: as many of Created, Last opened, Pieces, Pages and Copyright as fit beside
        /// a title at least <see cref="TitleMinWidth"/> wide. As it narrows they're left out in this order: Copyright,
        /// Created, Pieces, Pages, Last opened; but the one the projects are sorted by is always left out last. (Those
        /// left keep their places.)
        /// </summary>
        private void ArrangeColumns()
        {
            var width = DetailsViewPanel.ActualWidth;
            if (width <= 0) return;
            var room = width - DetailsFixedWidth - TitleMinWidth;

            // Most wanted first.
            var wanted = new List<HomeColumn> { HomeColumn.LastOpened, HomeColumn.Pages, HomeColumn.Pieces, HomeColumn.Created, HomeColumn.Copyright };
            if (SortColumn is HomeColumn sortColumn)
            {
                wanted.Remove(sortColumn);
                wanted.Insert(0, sortColumn);
            }
            var shown = new HashSet<HomeColumn>();
            foreach (var column in wanted)
            {
                if (HomeColumns.WidthOf(column) > room) break;
                room -= HomeColumns.WidthOf(column);
                shown.Add(column);
            }
            Columns.Show(shown);
        }

        /// <summary>
        /// Shows the projects the filter lets through, in the sort's order; or while searching, those of them that match,
        /// the best matches first. Those that tie, by name, A to Z. All at once (the list doesn't empty and fill again in
        /// front of you).
        /// </summary>
        private void ShowProjects()
        {
            List<HomeProjectRow> rows;
            if (!_search.IsEmpty)
            {
                var matches = _allProjects.Where(ProjectListOptions.Shows)
                    .Select(row => (Row: row, Match: _search.Match(row)))
                    .Where(found => found.Match != null)
                    .ToDictionary(found => found.Row, found => found.Match!);
                rows = matches.Keys
                    .OrderByDescending(row => matches[row].Score)
                    .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                // What the search found in each, highlighted (and nothing in the rest).
                foreach (var row in _allProjects) row.ShowSearchMatch(matches.GetValueOrDefault(row));
            }
            else
            {
                rows = ProjectListOptions.Arrange(_allProjects);
                foreach (var row in _allProjects) row.ShowSearchMatch(null);
            }

            _projects.Clear();
            foreach (var row in rows) _projects.Add(row);
            UpdateNoProjectsText();
        }

        private void HomeViewSwitcher_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (HomeViewSwitcher.SelectedItem == null) return;
            bool cards = HomeViewSwitcher.SelectedItem == CardViewItem;
            ShowHomeView(cards);
            // (ShowHomeView selecting the remembered view also lands here: nothing new to save then.)
            string homeView = cards ? CardsHomeView : DetailsHomeView;
            if (AppSettings.Current.HomeView != homeView)
            {
                AppSettings.Current.HomeView = homeView;
                AppSettings.Current.Save();
            }
        }

        /// <summary>Shows the projects as cards or as details view's rows, and selects that view in the switcher.</summary>
        private void ShowHomeView(bool cards)
        {
            ProjectsGridView.Visibility = cards ? Visibility.Visible : Visibility.Collapsed;
            DetailsViewPanel.Visibility = cards ? Visibility.Collapsed : Visibility.Visible;
            UpdateNoProjectsText();
            var item = cards ? CardViewItem : DetailsViewItem;
            if (HomeViewSwitcher.SelectedItem != item) HomeViewSwitcher.SelectedItem = item;
        }

        /// <summary>
        /// "No projects yet" (or none that the search or the filter lets through), in the view showing, when none show.
        /// </summary>
        private void UpdateNoProjectsText()
        {
            var none = _loaded && _projects.Count == 0;
            NoProjectsText.Text = NoProjectCardsText.Text =
                _allProjects.Count == 0 ? "No projects yet. Make one with New project." :
                _search.IsEmpty ? "No projects match this filter." :
                ProjectListOptions.Filter == HomeFilter.All ? "No projects match your search." :
                "No projects match your search and filter.";
            NoProjectsText.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
            NoProjectCardsText.Visibility = none && ProjectsGridView.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        }

        // The projects have been listed (so none means there are none).
        private bool _loaded;

        /// <summary>
        /// Card view's cards: as many across as fit at least <see cref="CardMinWidth"/> wide, widened to fill the row.
        /// (The card view is wider than the page's content by one gap, which the last card's margin fills.)
        /// </summary>
        private void ProjectsGridView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (ProjectsGridView.ItemsPanelRoot is not ItemsWrapGrid panel || e.NewSize.Width <= 0) return;
            var columns = Math.Max(1, (int)(e.NewSize.Width / (CardMinWidth + CardGap)));
            panel.ItemWidth = Math.Floor(e.NewSize.Width / columns);
            panel.ItemHeight = CardHeight + CardGap;
        }

        // The natural widths of Filter by's and Sort by's labels, and of Reset (measured once; on two lines the labels
        // are widened to the wider one, and Reset may be hidden).
        private double _filterLabelWidth;
        private double _sortLabelWidth;
        private double _resetWidth;

        private void ToolbarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width != e.PreviousSize.Width) ArrangeSortFilter(e.NewSize.Width);
        }

        /// <summary>
        /// Filter by, Sort by and Reset, under the search box, for the toolbar's width: side by side if they fit (with
        /// room for Reset even while it's hidden, so they don't move when it comes and goes), and if not, on two lines:
        /// Sort by and Reset under Filter by, the choices lined up.
        /// </summary>
        private void ArrangeSortFilter(double width)
        {
            if (width <= 0) return;
            var any = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
            double Natural(FrameworkElement element)
            {
                element.Measure(any);
                return element.DesiredSize.Width;
            }
            if (_resetWidth == 0)
            {
                _filterLabelWidth = Natural(FilterLabel);
                _sortLabelWidth = Natural(SortLabel);
                var visibility = ResetSortFilterButton.Visibility;
                ResetSortFilterButton.Visibility = Visibility.Visible;
                _resetWidth = Natural(ResetSortFilterButton);
                ResetSortFilterButton.Visibility = visibility;
            }

            // (Each group's parts are 8 apart; the groups and Reset, 16.)
            const double PartSpacing = 8, GroupSpacing = 16;
            double Group(StackPanel group, TextBlock label, double labelWidth) =>
                group.Children.Cast<FrameworkElement>().Where(part => part != label).Sum(Natural) + labelWidth + PartSpacing * 2;
            var oneLine = Group(FilterGroup, FilterLabel, _filterLabelWidth) + GroupSpacing
                + Group(SortGroup, SortLabel, _sortLabelWidth) + GroupSpacing + _resetWidth;
            bool sideBySide = oneLine <= width;

            var labelWidth = sideBySide ? 0 : Math.Max(_filterLabelWidth, _sortLabelWidth);
            FilterLabel.MinWidth = SortLabel.MinWidth = labelWidth;
            Grid.SetRow(SortGroup, sideBySide ? 0 : 1);
            Grid.SetColumn(SortGroup, sideBySide ? 1 : 0);
            Grid.SetRow(ResetSortFilterButton, sideBySide ? 0 : 1);
            Grid.SetColumn(ResetSortFilterButton, sideBySide ? 2 : 1);
            SortFilterPanel.RowSpacing = sideBySide ? 0 : PartSpacing;
        }

        private async void HomePage_Loaded(object sender, RoutedEventArgs e)
        {
            // (Changed here, or by Reset: the navigation pane follows it too.)
            ProjectListOptions.Changed -= ProjectListOptions_Changed;
            ProjectListOptions.Changed += ProjectListOptions_Changed;
            ApplyWelcomeTheme();
            await LoadProjectsAsync();
        }

        /// <summary>Lists the projects again, as they are on disk now (one may have been opened, or its pieces changed).</summary>
        public Task ReloadAsync() => LoadProjectsAsync();

        private async Task LoadProjectsAsync()
        {
            var version = ++_loadVersion;
            var storage = AppSettings.Current.CreateProjectStorage();
            _storage = storage;
            List<(Project Project, string Folder)> projects;
            try
            {
                // Reads every project.json: off the UI thread. (One that can't be read is left out.)
                projects = await Task.Run(() => storage.LoadAllProjectsAsync());
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't list the projects: {ex}");
                projects = new();
            }
            if (version != _loadVersion) return;

            _allProjects = projects.Select(p => new HomeProjectRow(p.Project, p.Folder, Columns)).ToList();
            UpdateColumns();
            _loaded = true;
            ShowProjects();
            ShowJumpBack(projects);

            // Pages of PDFs not counted yet (projects saved before counts were kept) are counted now.
            foreach (var row in _allProjects) _ = CountPagesAsync(row, version);
        }

        /// <summary>
        /// Counts a project's pages not counted yet, then (sorted by length) puts it in its place, and if it's Jump back
        /// in's, says its length there.
        /// </summary>
        private async Task CountPagesAsync(HomeProjectRow row, int version)
        {
            if (!await row.CountPagesAsync() || version != _loadVersion) return;
            if (row == _jumpBackRow) JumpBackLengthText.Text = row.LengthText;
            if (SortColumn == HomeColumn.Pages) ShowProjects();
        }

        /// <summary>
        /// Jump back in: the project opened last, or if none has been opened, the newest (hidden while there are no
        /// projects). Its preview is its top piece's: the first that opening it shows (not hidden, with a PDF), or if
        /// none is, its first.
        /// </summary>
        private void ShowJumpBack(List<(Project Project, string Folder)> projects)
        {
            _noProjects = projects.Count == 0;
            ShowWelcome();
            if (projects.Count == 0)
            {
                _jumpBackRow = null;
                JumpBackPanel.Visibility = Visibility.Collapsed;
                return;
            }
            // (The rows were made from the projects in order, so the same index finds its row.)
            var anyOpened = projects.Any(p => p.Project.LastOpened != null);
            var index = Enumerable.Range(0, projects.Count).MaxBy(i =>
                anyOpened ? projects[i].Project.LastOpened ?? DateTime.MinValue : projects[i].Project.Created);
            var (project, folder) = projects[index];
            var row = _jumpBackRow = _allProjects[index];

            JumpBackNameText.Text = row.Name;
            JumpBackCreatedText.Text = row.CreatedText;
            JumpBackOpenedText.Text = row.LastOpenedText;
            JumpBackPiecesText.Text = row.PiecesText;
            JumpBackLengthText.Text = row.LengthText;
            JumpBackCopyrightText.Text = row.CopyrightText;
            JumpBackCopyrightPanel.Visibility = JumpBackCopyrightDivider.Visibility =
                row.CopyrightText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            JumpBackOpenButton.IsEnabled = row.HasMusicToShow;
            JumpBackPanel.Visibility = Visibility.Visible;

            var piece = project.Pieces.FirstOrDefault(p => !p.IsHidden && p.Pdfs?.Count > 0) ?? project.Pieces.FirstOrDefault();
            JumpBackPieceText.Text = piece == null ? "No pieces yet" : PieceCaption(piece);
            var pdf = piece?.Pdfs?.FirstOrDefault();
            _ = ShowJumpBackPreviewAsync(pdf == null ? null : Path.Combine(folder, "pdfs", pdf.FileName), pdf?.PageRange, pdf?.PreviewTop ?? 0);
            ArrangeJumpBack();
        }

        /// <summary>
        /// A piece's title and composer ("Festive Overture, by D. Shostakovich"), or just its title. (One without a title
        /// is an "Untitled piece", as on the project's page.)
        /// </summary>
        private static string PieceCaption(Piece piece)
        {
            var title = string.IsNullOrWhiteSpace(piece.Title) ? "Untitled piece" : piece.Title.Trim();
            return string.IsNullOrWhiteSpace(piece.Composer) ? title : $"{title}, by {piece.Composer.Trim()}";
        }

        /// <summary>
        /// Jump back in's preview: the top of the PDF's first page shown, from where its preview starts down, as its card
        /// on the project's page shows it. The music note while it's rendered, and if there's no PDF or it can't be read.
        /// </summary>
        private async Task ShowJumpBackPreviewAsync(string? pdfPath, string? pageRange, double previewTop)
        {
            var written = pdfPath != null && File.Exists(pdfPath) ? File.GetLastWriteTimeUtc(pdfPath).Ticks : 0;
            var key = pdfPath == null ? null : $"{pdfPath}|{pageRange}|{previewTop}|{written}";
            if (key == _jumpBackPreviewKey) return;
            _jumpBackPreviewKey = key;
            JumpBackPlaceholder.Visibility = Visibility.Visible;
            JumpBackPreviewBrush.ImageSource = null;
            if (pdfPath == null) return;

            // Given to the brush first, then rendered into, as the project view does with its pages.
            var bitmap = new BitmapImage();
            JumpBackPreviewBrush.ImageSource = bitmap;
            var (rendered, _, _) = await ProjectDetailsPage.RenderFirstShownPageIntoAsync(bitmap, pdfPath, pageRange, previewTop);
            if (JumpBackPreviewBrush.ImageSource != bitmap) return; // (another project's, or a changed PDF's, has replaced it)
            if (rendered) JumpBackPlaceholder.Visibility = Visibility.Collapsed;
            else JumpBackPreviewBrush.ImageSource = null;
        }

        private void JumpBackCard_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width != e.PreviousSize.Width) ArrangeJumpBack();
        }

        /// <summary>
        /// Jump back in's preview: beside the name, details and buttons if they fit next to it, and if not, left out.
        /// </summary>
        private void ArrangeJumpBack()
        {
            var width = JumpBackCard.ActualWidth;
            if (width <= 0) return;
            const double Gap = 24;
            var any = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
            JumpBackDetails.Spacing = DetailsSpacing;
            JumpBackDetails.Measure(any);
            JumpBackButtons.Measure(any);
            var infoWidth = Math.Max(JumpBackDetails.DesiredSize.Width, JumpBackButtons.DesiredSize.Width);
            var room = width - JumpBackCard.Padding.Left - JumpBackCard.Padding.Right
                - JumpBackCard.BorderThickness.Left - JumpBackCard.BorderThickness.Right;
            bool fits = room - Gap - JumpBackPreview.Width >= infoWidth;
            JumpBackPreview.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
            JumpBackCard.ColumnSpacing = fits ? Gap : 0;

            // In the narrowest windows, with every detail shown (a copyright level among them), they may not fit even
            // without the preview: closer together then, rather than cut off at the card's edge.
            if (JumpBackDetails.DesiredSize.Width > room) JumpBackDetails.Spacing = TightDetailsSpacing;
        }

        // The space each side of the soft lines between the details: as on the project's page, or less when tight.
        private const double DetailsSpacing = 16, TightDetailsSpacing = 8;

        /// <summary>Jump back in's Open project: its music, as its page's Open project shows it.</summary>
        private void JumpBackOpenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_jumpBackRow is HomeProjectRow row) MainWindow.Current?.ShowProjectFullscreen(row.Id.ToString());
        }

        /// <summary>Jump back in's More details: its page.</summary>
        private void JumpBackDetailsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_jumpBackRow is HomeProjectRow row) Frame?.Navigate(typeof(ProjectDetailsPage), row.Id.ToString());
        }

        /// <summary>A row or card clicked (or Enter on it): that project's page.</summary>
        private void Project_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is HomeProjectRow row)
            {
                Frame?.Navigate(typeof(ProjectDetailsPage), row.Id.ToString());
            }
        }

        #region Welcome

        /// <summary>The welcome card's shadow, and its first words (the name is filled in when Windows has said it).</summary>
        private void SetUpWelcome()
        {
            var compositor = ElementCompositionPreview.GetElementVisual(WelcomeActionsShadow).Compositor;
            _welcomeShadow = compositor.CreateDropShadow();
            _welcomeShadow.BlurRadius = 24;
            _welcomeShadow.Offset = new Vector3(0, 8, 0);
            _welcomeShadowSprite = compositor.CreateSpriteVisual();
            _welcomeShadowSprite.Shadow = _welcomeShadow;
            ElementCompositionPreview.SetElementChildVisual(WelcomeActionsShadow, _welcomeShadowSprite);

            ActualThemeChanged += (_, _) => ApplyWelcomeTheme();
            ApplyWelcomeTheme();
            ShowWelcome();
            if (!s_firstName.IsCompleted) _ = ShowWelcomeWhenNamedAsync();
        }

        private async Task ShowWelcomeWhenNamedAsync()
        {
            await s_firstName;
            ShowWelcome();
        }

        /// <summary>
        /// "Welcome back, Alex", or with no projects yet "Welcome, Alex" (just "Welcome back" or "Welcome" without a
        /// name), and what to do next.
        /// </summary>
        private void ShowWelcome()
        {
            var name = s_firstName.IsCompletedSuccessfully ? s_firstName.Result : null;
            WelcomeText.Text = (_noProjects ? "Welcome" : "Welcome back") + (name == null ? string.Empty : ", " + name);
            WelcomeSubtitleText.Text = _noProjects
                ? "Make your first project, or import one."
                : "Pick up where you left off, or start something new.";
            ArrangeWelcome();
        }

        /// <summary>
        /// The welcome's colours, which go with its picture (ScoreDeskArt follows the theme itself). In high contrast, no
        /// picture, no shadow, and the theme's own text colours.
        /// </summary>
        private void ApplyWelcomeTheme()
        {
            var highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
            BannerArt.Visibility = highContrast ? Visibility.Collapsed : Visibility.Visible;
            WelcomeBanner.MinHeight = highContrast ? 0 : 220;
            if (highContrast)
            {
                WelcomeText.ClearValue(TextBlock.ForegroundProperty);
                WelcomeSubtitleText.ClearValue(TextBlock.ForegroundProperty);
                if (_welcomeShadow != null) _welcomeShadow.Opacity = 0;
                return;
            }
            var dark = ActualTheme == ElementTheme.Dark;
            var (heading, subtitle) = ScoreDeskArt.TextColors(dark);
            WelcomeText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(heading);
            WelcomeSubtitleText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(subtitle);
            if (_welcomeShadow != null)
            {
                _welcomeShadow.Color = dark ? Windows.UI.Color.FromArgb(255, 0, 0, 0) : Windows.UI.Color.FromArgb(255, 70, 55, 30);
                _welcomeShadow.Opacity = dark ? 0.45f : 0.14f;
            }
        }

        private void WelcomeBanner_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width != e.PreviousSize.Width) ArrangeWelcome();
        }

        /// <summary>The welcome's picture, fitted beside its text as the text is on one line (see ScoreDeskArt.FitBeside).</summary>
        private void ArrangeWelcome()
        {
            if (WelcomeBanner.ActualWidth <= 0) return;
            WelcomeTextPanel.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            BannerArt.FitBeside(WelcomeTextPanel.DesiredSize.Width - WelcomeTextPanel.Padding.Right);
        }

        private void WelcomeActionsShadow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_welcomeShadowSprite != null) _welcomeShadowSprite.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
        }

        // The user's first name, as Windows has it for their account. Asked for once, off the UI thread (for an account in
        // an organisation, Windows may have to ask its server).
        private static readonly Task<string?> s_firstName = Task.Run(FirstName);

        /// <summary>
        /// The first word of the account's display name ("Alex" from "Alex Smith", or from "Smith, Alex"), or null if
        /// Windows doesn't have one.
        /// </summary>
        private static string? FirstName()
        {
            try
            {
                var buffer = new StringBuilder(256);
                var size = (uint)buffer.Capacity;
                if (!GetUserNameEx(NameDisplay, buffer, ref size)) return null;
                var name = buffer.ToString().Trim();
                var comma = name.IndexOf(',');
                if (comma >= 0) name = name[(comma + 1)..].Trim();
                return name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't get the account's name: {ex.Message}");
                return null;
            }
        }

        private const int NameDisplay = 3;

        [DllImport("secur32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetUserNameExW", SetLastError = true)]
        private static extern bool GetUserNameEx(int nameFormat, StringBuilder name, ref uint size);

        #endregion

        private void NewProjectButton_Click(object sender, RoutedEventArgs e)
        {
            // The project page, making a new project
            Frame?.Navigate(typeof(ProjectDetailsPage), ProjectDetailsPage.NewProjectParameter);
        }

        /// <summary>Import project: adds a project from a project file, then opens its page, as Add project does.</summary>
        private async void ImportProjectButton_Click(object sender, RoutedEventArgs e)
        {
            await ImportProjectDialog.ImportAndOpenAsync(this, Frame);
        }

        #region A project's "..." menu

        // The project whose "..." menu is open: every row and card shares the one menu (ProjectMenuFlyout).
        private HomeProjectRow? _menuRow;

        /// <summary>The project a "..." menu item is for.</summary>
        private HomeProjectRow? RowFor(object sender) => _menuRow;

        /// <summary>
        /// Notes whose menu it is (the row or card of the button it opened from), and greys out what can't be done: as on
        /// the project's page, nothing opens, prints or exports as a PDF without music to show; and one print or export
        /// of each kind at a time.
        /// </summary>
        private void ProjectMenu_Opening(object sender, object e)
        {
            var menu = (MenuFlyout)sender;
            _menuRow = (menu.Target as FrameworkElement)?.DataContext as HomeProjectRow;
            if (_menuRow is not HomeProjectRow row) return;
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            {
                item.IsEnabled = item.Tag switch
                {
                    "Open" => row.HasMusicToShow,
                    "Print" => row.HasMusicToShow && !ProjectPrinting.IsBusy,
                    "ExportProject" => !ProjectExporting.IsExportingProject,
                    "ExportPdf" => row.HasMusicToShow && !ProjectExporting.IsExportingPdf,
                    _ => true,
                };
            }
        }

        /// <summary>Open project: the project's music, as its page's Open project shows it.</summary>
        private void OpenProjectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (RowFor(sender) is HomeProjectRow row) MainWindow.Current?.ShowProjectFullscreen(row.Id.ToString());
        }

        private async void ShowInFolderMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (RowFor(sender) is HomeProjectRow row) await ProjectCommands.ShowFolderAsync(this, row.Folder);
        }

        /// <summary>
        /// Copyright details: the project's copyright level and description, as saved now, and saved again if changed.
        /// </summary>
        private async void CopyrightDetailsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (await LoadProjectAsync(sender, "Couldn't open the copyright details") is not Project project) return;
            if (!await ProjectCommands.EditCopyrightAsync(this, project)) return;
            try
            {
                await _storage!.SaveProjectAsync(project);
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(this, "Couldn't save the copyright details", ex.Message);
                return;
            }
            // Listed again, so its Copyright column (and Jump back in, if it's that one) say what was saved.
            if (Frame?.Content == this) await LoadProjectsAsync();
        }

        private async void PrintMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (ProjectPrinting.IsBusy) return;
            if (await LoadProjectAsync(sender, "Couldn't print the project") is Project project)
            {
                await ProjectPrinting.PrintAsync(this, _storage!, project);
            }
        }

        private async void ExportProjectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (ProjectExporting.IsExportingProject) return;
            if (await LoadProjectAsync(sender, "Couldn't export the project") is Project project)
            {
                await ProjectExporting.ExportProjectAsync(this, _storage!, project);
            }
        }

        private async void ExportPdfMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (ProjectExporting.IsExportingPdf) return;
            if (await LoadProjectAsync(sender, "Couldn't export the PDF") is Project project)
            {
                await ProjectExporting.ExportPdfAsync(this, _storage!, project);
            }
        }

        /// <summary>Delete project: asks first, then deletes it, and lists the projects that are left.</summary>
        private async void DeleteProjectMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (RowFor(sender) is not HomeProjectRow row || _storage == null) return;
            if (!await ProjectCommands.ConfirmAndDeleteAsync(this, _storage, row.Id, row.Name)) return;

            if (MainWindow.Current is MainWindow window)
            {
                // The navigation's list of projects. (Home stays, even with none left: it lists them itself, below.)
                await window.PopulateProjectNavItemsAsync(suppressNavigation: true);
                window.RemoveProjectFromHistory(row.Id.ToString());
            }
            if (Frame?.Content == this) await LoadProjectsAsync();
        }

        /// <summary>
        /// For Print, Export and Copyright details: the menu's project as it is on disk now, or null, having said why, if it can't be read.
        /// </summary>
        private async Task<Project?> LoadProjectAsync(object sender, string failureTitle)
        {
            if (RowFor(sender) is not HomeProjectRow row || _storage == null) return null;
            Project? project;
            try
            {
                project = await _storage.LoadProjectAsync(row.Id);
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(this, failureTitle, ex.Message);
                return null;
            }
            if (project == null) await Dialogs.ShowMessageAsync(this, failureTitle, "The project couldn't be found.");
            return project;
        }

        #endregion
    }

    /// <summary>One of Home's details view's date and count columns.</summary>
    public enum HomeColumn { Created, LastOpened, Pieces, Pages, Copyright }

    /// <summary>
    /// Which of Home's details view's date and count columns show: the header's and every row's columns bind to this
    /// (a column left out is no width at all, and its text hidden).
    /// </summary>
    public sealed class HomeColumns : INotifyPropertyChanged
    {
        // A date column's width, a count column's and the copyright's (room for "Openly licensed"), each with its gap.
        private const double DateWidth = 128;
        private const double CountWidth = 80;
        private const double CopyrightColumnWidth = 136;

        private HashSet<HomeColumn> _shown = new(Enum.GetValues<HomeColumn>());

        internal static double WidthOf(HomeColumn column) => column switch
        {
            HomeColumn.Created or HomeColumn.LastOpened => DateWidth,
            HomeColumn.Copyright => CopyrightColumnWidth,
            _ => CountWidth,
        };

        private GridLength Width(HomeColumn column) => new(_shown.Contains(column) ? WidthOf(column) : 0);
        private Visibility Shows(HomeColumn column) => _shown.Contains(column) ? Visibility.Visible : Visibility.Collapsed;

        public GridLength CreatedWidth => Width(HomeColumn.Created);
        public GridLength LastOpenedWidth => Width(HomeColumn.LastOpened);
        public GridLength PiecesWidth => Width(HomeColumn.Pieces);
        public GridLength PagesWidth => Width(HomeColumn.Pages);
        public GridLength CopyrightWidth => Width(HomeColumn.Copyright);
        public Visibility CreatedVisibility => Shows(HomeColumn.Created);
        public Visibility LastOpenedVisibility => Shows(HomeColumn.LastOpened);
        public Visibility PiecesVisibility => Shows(HomeColumn.Pieces);
        public Visibility PagesVisibility => Shows(HomeColumn.Pages);
        public Visibility CopyrightVisibility => Shows(HomeColumn.Copyright);

        /// <summary>Shows these columns, and not the others.</summary>
        internal void Show(IReadOnlySet<HomeColumn> shown)
        {
            if (_shown.SetEquals(shown)) return;
            _shown = new(shown);
            foreach (var name in new[]
            {
                nameof(CreatedWidth), nameof(LastOpenedWidth), nameof(PiecesWidth), nameof(PagesWidth), nameof(CopyrightWidth),
                nameof(CreatedVisibility), nameof(LastOpenedVisibility), nameof(PiecesVisibility), nameof(PagesVisibility),
                nameof(CopyrightVisibility),
            })
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>
    /// A project on Home, as a row or a card: its name, when it was made and last opened, how many pieces it has, and how
    /// many pages opening it shows. (A card says some of these, depending on the sort: <see cref="ShowOnCard"/>.)
    /// </summary>
    public sealed class HomeProjectRow : INotifyPropertyChanged
    {
        // The pages already known (from the counts saved with the project), and the PDFs whose pages aren't.
        private readonly int _knownPages;
        private readonly List<(PdfDocument Pdf, string Path)> _uncounted = new();
        private bool _counted;
        // What its card says: how many pieces (or pages), and when it was made (or last opened).
        private bool _cardShowsPieces;
        private bool _cardShowsCreated;

        internal HomeProjectRow(Project project, string folder, HomeColumns columns)
        {
            Id = project.Id;
            Folder = folder;
            Columns = columns;
            Name = string.IsNullOrWhiteSpace(project.Name) ? "Untitled project" : project.Name;
            HasMusicToShow = project.HasMusicToShow();
            Description = project.Description ?? string.Empty;
            HasDescription = !string.IsNullOrWhiteSpace(Description);
            PieceNames = project.Pieces.Select(p => (p.Title ?? string.Empty, p.Composer ?? string.Empty)).ToList();
            Created = project.Created;
            LastOpened = project.LastOpened;
            PieceCount = project.Pieces.Count;
            CreatedText = ProjectDetailsPage.FormatDay(Created);
            LastOpenedText = LastOpened is DateTime opened ? ProjectDetailsPage.FormatDay(opened) : "Not yet";
            PiecesText = PieceCount.ToString();
            CopyrightText = ProjectCommands.CopyrightLevelText(project.CopyrightLevel);

            // As a project's page counts its total length: the pages shown when it's opened, so not hidden pieces, nor
            // pages trimmed off.
            foreach (var piece in project.Pieces.Where(p => !p.IsHidden))
            {
                if (piece.Pdfs?.FirstOrDefault() is not PdfDocument pdf) continue;
                if (pdf.PageCount > 0) _knownPages += PageRanges.PageIndexesToShow(pdf.PageRange, pdf.PageCount).Count;
                else _uncounted.Add((pdf, Path.Combine(folder, "pdfs", pdf.FileName)));
            }
            PageCount = _knownPages;
        }

        public Guid Id { get; }
        /// <summary>The project's folder.</summary>
        public string Folder { get; }
        /// <summary>Which of details view's columns show (the same for every row).</summary>
        public HomeColumns Columns { get; }
        public string Name { get; }
        /// <summary>Whether opening it would show anything (see <see cref="Project.HasMusicToShow"/>).</summary>
        public bool HasMusicToShow { get; }
        public string Description { get; }
        public bool HasDescription { get; }
        /// <summary>Each piece's title and composer (for the search).</summary>
        public IReadOnlyList<(string Title, string Composer)> PieceNames { get; }
        public DateTime Created { get; }
        public DateTime? LastOpened { get; }
        /// <summary>How many pieces it has (hidden ones too, as its page lists them).</summary>
        public int PieceCount { get; }
        /// <summary>How many pages opening it shows (those counted so far: see <see cref="IsCounting"/>).</summary>
        public int PageCount { get; private set; }
        /// <summary>Its pages aren't all counted yet.</summary>
        public bool IsCounting => _uncounted.Count > 0 && !_counted;

        public string CreatedText { get; }
        /// <summary>When it was last opened, or "Not yet".</summary>
        public string LastOpenedText { get; }
        public string PiecesText { get; }
        /// <summary>Its copyright level ("Public domain"), or empty if not set.</summary>
        public string CopyrightText { get; }
        /// <summary>How many pages opening it shows ("…" while they're being counted).</summary>
        public string PagesText => IsCounting ? "…" : PageCount.ToString();
        /// <summary>How many pages opening it shows, as its page's Total length says it ("23 pages", "Counting…").</summary>
        public string LengthText =>
            IsCounting ? "Counting…" : PageCount == 0 ? "No pages" : PageCount == 1 ? "1 page" : $"{PageCount} pages";

        /// <summary>
        /// Its card's second line: how many pages it shows and when it was last opened ("17 pages  |  Opened today"), as
        /// a Settings app card has an app's size and install date; or how many pieces it has, or when it was made
        /// ("5 pieces  |  Created Dec 9, 2026"), when the cards are sorted by that.
        /// </summary>
        public string CardDetailsText
        {
            get
            {
                var count =
                    _cardShowsPieces ? (PieceCount == 1 ? "1 piece" : $"{PieceCount} pieces") :
                    IsCounting ? "Counting pages…" :
                    PageCount == 1 ? "1 page" : $"{PageCount} pages";
                var date =
                    _cardShowsCreated ? "Created " + Lowercase(CreatedText) :
                    LastOpened != null ? "Opened " + Lowercase(LastOpenedText) :
                    "Not opened yet";
                return $"{count}  |  {date}";
            }
        }

        private static readonly IReadOnlyList<TextRange> NoHighlights = Array.Empty<TextRange>();
        // What Home's search found in it (null when not searching).
        private SearchMatch? _searchMatch;

        /// <summary>What of its name the search found, to highlight (none when not searching).</summary>
        public IReadOnlyList<TextRange> TitleHighlights => _searchMatch?.TitleHighlights ?? NoHighlights;

        /// <summary>
        /// When the search found words its name hasn't: the piece ("title – composer") or passage of its description that
        /// has them, shown under its name. The line's text, what to highlight in it, its icon (a note for a piece, lines
        /// of text for the description), and whether it shows.
        /// </summary>
        public string MatchLineText => _searchMatch?.Line?.Text ?? string.Empty;
        public IReadOnlyList<TextRange> MatchLineHighlights => _searchMatch?.Line?.Highlights ?? NoHighlights;
        public string MatchLineGlyph => _searchMatch?.Line?.Kind == SearchMatchKind.Description ? "\uE8E4" : "\uEC4F";
        public Visibility MatchLineVisibility => _searchMatch?.Line != null ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Shows what the search found in it (or, with null, nothing).</summary>
        internal void ShowSearchMatch(SearchMatch? match)
        {
            if (_searchMatch == null && match == null) return;
            _searchMatch = match;
            foreach (var name in new[]
            {
                nameof(TitleHighlights), nameof(MatchLineText), nameof(MatchLineHighlights), nameof(MatchLineGlyph), nameof(MatchLineVisibility),
            })
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }

        /// <summary>"today" and "yesterday" in the middle of a line (a date stays as it is).</summary>
        private static string Lowercase(string day) => day is "Today" or "Yesterday" ? day.ToLowerInvariant() : day;

        /// <summary>Has its card say how many pieces (instead of pages), and when it was made (instead of last opened), or not.</summary>
        internal void ShowOnCard(bool pieces, bool created)
        {
            if (_cardShowsPieces == pieces && _cardShowsCreated == created) return;
            _cardShowsPieces = pieces;
            _cardShowsCreated = created;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardDetailsText)));
        }

        /// <summary>
        /// Counts the pages of the PDFs whose counts weren't saved (a PDF that can't be read counts as none). Whether
        /// there were any to count.
        /// </summary>
        internal async Task<bool> CountPagesAsync()
        {
            if (!IsCounting) return false;
            var total = _knownPages;
            foreach (var (pdf, path) in _uncounted)
            {
                var count = await ProjectPieces.GetPageCountAsync(path);
                if (count > 0) total += PageRanges.PageIndexesToShow(pdf.PageRange, count).Count;
            }
            PageCount = total;
            _counted = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PagesText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardDetailsText)));
            return true;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
