using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;

namespace Sheet_Music_App
{
    /// <summary>How Home sorts the projects (each ComboBoxItem's Tag in Sort by, and AppSettings.HomeSort).</summary>
    public enum HomeSort
    {
        LengthLargest, LengthSmallest, PiecesMost, PiecesFewest, NameAToZ, NameZToA,
        CreatedNewest, CreatedOldest, OpenedRecent, OpenedOldest,
    }

    /// <summary>Which projects Home shows (each ComboBoxItem's Tag in Filter by, and AppSettings.HomeFilter).</summary>
    public enum HomeFilter
    {
        All,
        /// <summary>Projects with at least one piece.</summary>
        NotEmpty,
        WithDescription,
    }

    /// <summary>
    /// Home: the projects, filtered and sorted as chosen (at first all of them, the most recently opened first), in a
    /// table like a project page's details view (Title, Created, Last opened, Pieces, Pages) or as cards like Windows
    /// Settings' app cards. Clicking one goes to that project's page.
    /// </summary>
    public sealed partial class HomePage : Page
    {
        // Every project, and those showing: filtered and sorted (ShowProjects).
        private List<HomeProjectRow> _allProjects = new();
        private readonly ObservableCollection<HomeProjectRow> _projects = new();
        private HomeSort _sort;
        private HomeFilter _filter;
        // The storage the projects were listed from (for the "..." menus' commands).
        private LocalFolderStorage? _storage;
        // Counts the loads, so one that finishes after a later one started doesn't replace its rows.
        private int _loadVersion;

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
            ProjectsListView.ItemsSource = _projects;
            ProjectsGridView.ItemsSource = _projects;
            ShowHomeView(cards: AppSettings.Current.HomeView == CardsHomeView);

            // The remembered sort and filter; at first, the most recently opened first, and all of them.
            _sort = Enum.TryParse<HomeSort>(AppSettings.Current.HomeSort, out var sort) ? sort : HomeSort.OpenedRecent;
            _filter = Enum.TryParse<HomeFilter>(AppSettings.Current.HomeFilter, out var filter) ? filter : HomeFilter.All;
            SelectTag(SortComboBox, _sort.ToString());
            SelectTag(FilterComboBox, _filter.ToString());
            UpdateColumns();

            Loaded += HomePage_Loaded;
        }

        private static void SelectTag(ComboBox comboBox, string tag) =>
            comboBox.SelectedItem = comboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == tag);

        private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // (Selecting the remembered sort in the constructor lands here too: nothing new then.)
            if ((SortComboBox.SelectedItem as ComboBoxItem)?.Tag is not string tag || !Enum.TryParse<HomeSort>(tag, out var sort)
                || sort == _sort) return;
            _sort = sort;
            AppSettings.Current.HomeSort = tag;
            AppSettings.Current.Save();
            UpdateColumns();
            ShowProjects();
        }

        private void FilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if ((FilterComboBox.SelectedItem as ComboBoxItem)?.Tag is not string tag || !Enum.TryParse<HomeFilter>(tag, out var filter)
                || filter == _filter) return;
            _filter = filter;
            AppSettings.Current.HomeFilter = tag;
            AppSettings.Current.Save();
            ShowProjects();
        }

        /// <summary>The column the projects are sorted by, if it's one of details view's date or count columns.</summary>
        private HomeColumn? SortColumn => _sort switch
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
        /// Details view's columns for its width: as many of Created, Last opened, Pieces and Pages as fit beside a title
        /// at least <see cref="TitleMinWidth"/> wide. As it narrows they're left out in this order: Created, Pieces,
        /// Pages, Last opened; but the one the projects are sorted by is always left out last. (Those left keep their
        /// places.)
        /// </summary>
        private void ArrangeColumns()
        {
            var width = DetailsViewPanel.ActualWidth;
            if (width <= 0) return;
            var room = width - DetailsFixedWidth - TitleMinWidth;

            // Most wanted first.
            var wanted = new List<HomeColumn> { HomeColumn.LastOpened, HomeColumn.Pages, HomeColumn.Pieces, HomeColumn.Created };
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
        /// Shows the projects the filter lets through, in the sort's order (those that tie by name, A to Z), all at once
        /// (the list doesn't empty and fill again in front of you).
        /// </summary>
        private void ShowProjects()
        {
            var byName = StringComparer.CurrentCultureIgnoreCase;
            var shown = _allProjects.Where(row => _filter switch
            {
                HomeFilter.NotEmpty => row.PieceCount > 0,
                HomeFilter.WithDescription => row.HasDescription,
                _ => true,
            });
            // (Never opened counts as the longest ago.)
            var sorted = _sort switch
            {
                HomeSort.LengthLargest => shown.OrderByDescending(row => row.PageCount),
                HomeSort.LengthSmallest => shown.OrderBy(row => row.PageCount),
                HomeSort.PiecesMost => shown.OrderByDescending(row => row.PieceCount),
                HomeSort.PiecesFewest => shown.OrderBy(row => row.PieceCount),
                HomeSort.NameAToZ => shown.OrderBy(row => row.Name, byName),
                HomeSort.NameZToA => shown.OrderByDescending(row => row.Name, byName),
                HomeSort.CreatedNewest => shown.OrderByDescending(row => row.Created),
                HomeSort.CreatedOldest => shown.OrderBy(row => row.Created),
                HomeSort.OpenedOldest => shown.OrderBy(row => row.LastOpened ?? DateTime.MinValue),
                _ => shown.OrderByDescending(row => row.LastOpened ?? DateTime.MinValue),
            };
            var rows = sorted.ThenBy(row => row.Name, byName).ToList();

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

        /// <summary>"No projects yet" (or none that the filter lets through), in the view showing, when none show.</summary>
        private void UpdateNoProjectsText()
        {
            var none = _loaded && _projects.Count == 0;
            NoProjectsText.Text = NoProjectCardsText.Text = _allProjects.Count == 0
                ? "No projects yet. Make one with New project."
                : "No projects match this filter.";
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

        // The natural widths of Filter by's and Sort by's labels (measured while they show: ArrangeSortFilter hides them).
        private double _filterLabelWidth;
        private double _sortLabelWidth;

        private void ToolbarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width != e.PreviousSize.Width) ArrangeSortFilter(e.NewSize.Width);
        }

        /// <summary>
        /// Filter by and Sort by, under New project and Import project, for the toolbar's width: side by side if they
        /// fit; if not, side by side without their labels (the icons and choices say enough); and if even that doesn't
        /// fit, Sort by under Filter by, with the labels.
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
            if (FilterLabel.Visibility == Visibility.Visible) _filterLabelWidth = Natural(FilterLabel);
            if (SortLabel.Visibility == Visibility.Visible) _sortLabelWidth = Natural(SortLabel);

            // (Each group's parts are 8 apart; the groups, 16.)
            const double PartSpacing = 8, GroupSpacing = 16;
            double Group(StackPanel group, TextBlock label, double labelWidth) =>
                group.Children.Cast<FrameworkElement>().Where(part => part != label).Sum(Natural) + labelWidth + PartSpacing * 2;
            var both = Group(FilterGroup, FilterLabel, _filterLabelWidth) + GroupSpacing + Group(SortGroup, SortLabel, _sortLabelWidth);
            var labels = _filterLabelWidth + PartSpacing + _sortLabelWidth + PartSpacing;

            bool sideBySide = both - labels <= width;
            bool showLabels = both <= width || !sideBySide;

            var labelVisibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
            if (FilterLabel.Visibility != labelVisibility) FilterLabel.Visibility = SortLabel.Visibility = labelVisibility;
            var orientation = sideBySide ? Orientation.Horizontal : Orientation.Vertical;
            if (SortFilterPanel.Orientation != orientation)
            {
                SortFilterPanel.Orientation = orientation;
                SortFilterPanel.Spacing = sideBySide ? GroupSpacing : PartSpacing;
            }
        }

        private async void HomePage_Loaded(object sender, RoutedEventArgs e) => await LoadProjectsAsync();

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
                // Reads every project.json: off the UI thread.
                projects = await Task.Run(async () =>
                {
                    var loaded = new List<(Project, string)>();
                    foreach (var summary in await storage.ListProjectsAsync())
                    {
                        try
                        {
                            if (await storage.LoadProjectAsync(summary.Id) is Project project) loaded.Add((project, summary.Location));
                        }
                        catch (Exception ex)
                        {
                            // (One that can't be read is left out.)
                            Debug.WriteLine($"Couldn't load project {summary.Id}: {ex}");
                        }
                    }
                    return loaded;
                });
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

            // Pages of PDFs not counted yet (projects saved before counts were kept) are counted now.
            foreach (var row in _allProjects) _ = CountPagesAsync(row, version);
        }

        /// <summary>Counts a project's pages not counted yet, then (sorted by length) puts it in its place.</summary>
        private async Task CountPagesAsync(HomeProjectRow row, int version)
        {
            if (await row.CountPagesAsync() && version == _loadVersion && _sort is HomeSort.LengthLargest or HomeSort.LengthSmallest)
            {
                ShowProjects();
            }
        }

        /// <summary>A row or card clicked (or Enter on it): that project's page.</summary>
        private void Project_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is HomeProjectRow row)
            {
                Frame?.Navigate(typeof(ProjectDetailsPage), row.Id.ToString());
            }
        }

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
                // The navigation's list of projects. With none left, that goes on to New Project, as on a project's page.
                await window.PopulateProjectNavItemsAsync(suppressNavigation: _allProjects.Count > 1);
                window.RemoveProjectFromHistory(row.Id.ToString());
            }
            if (Frame?.Content == this) await LoadProjectsAsync();
        }

        /// <summary>
        /// For Print and Export: the menu's project as it is on disk now, or null, having said why, if it can't be read.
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
    public enum HomeColumn { Created, LastOpened, Pieces, Pages }

    /// <summary>
    /// Which of Home's details view's date and count columns show: the header's and every row's columns bind to this
    /// (a column left out is no width at all, and its text hidden).
    /// </summary>
    public sealed class HomeColumns : INotifyPropertyChanged
    {
        // A date column's width and a count column's, each with its gap.
        private const double DateWidth = 128;
        private const double CountWidth = 80;

        private HashSet<HomeColumn> _shown = new(Enum.GetValues<HomeColumn>());

        internal static double WidthOf(HomeColumn column) =>
            column is HomeColumn.Created or HomeColumn.LastOpened ? DateWidth : CountWidth;

        private GridLength Width(HomeColumn column) => new(_shown.Contains(column) ? WidthOf(column) : 0);
        private Visibility Shows(HomeColumn column) => _shown.Contains(column) ? Visibility.Visible : Visibility.Collapsed;

        public GridLength CreatedWidth => Width(HomeColumn.Created);
        public GridLength LastOpenedWidth => Width(HomeColumn.LastOpened);
        public GridLength PiecesWidth => Width(HomeColumn.Pieces);
        public GridLength PagesWidth => Width(HomeColumn.Pages);
        public Visibility CreatedVisibility => Shows(HomeColumn.Created);
        public Visibility LastOpenedVisibility => Shows(HomeColumn.LastOpened);
        public Visibility PiecesVisibility => Shows(HomeColumn.Pieces);
        public Visibility PagesVisibility => Shows(HomeColumn.Pages);

        /// <summary>Shows these columns, and not the others.</summary>
        internal void Show(IReadOnlySet<HomeColumn> shown)
        {
            if (_shown.SetEquals(shown)) return;
            _shown = new(shown);
            foreach (var name in new[]
            {
                nameof(CreatedWidth), nameof(LastOpenedWidth), nameof(PiecesWidth), nameof(PagesWidth),
                nameof(CreatedVisibility), nameof(LastOpenedVisibility), nameof(PiecesVisibility), nameof(PagesVisibility),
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
            HasDescription = !string.IsNullOrWhiteSpace(project.Description);
            Created = project.Created;
            LastOpened = project.LastOpened;
            PieceCount = project.Pieces.Count;
            CreatedText = ProjectDetailsPage.FormatDay(Created);
            LastOpenedText = LastOpened is DateTime opened ? ProjectDetailsPage.FormatDay(opened) : "Not yet";
            PiecesText = PieceCount.ToString();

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
        public bool HasDescription { get; }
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
        /// <summary>How many pages opening it shows ("…" while they're being counted).</summary>
        public string PagesText => IsCounting ? "…" : PageCount.ToString();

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
