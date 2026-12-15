using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Sheet_Music_App.Storage;
using Microsoft.UI.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Sheet_Music_App
{
    /// <summary>
    /// An empty window that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        // kept Category types for potential template use; project nav items are populated dynamically
        private Sheet_Music_App.Storage.LocalFolderStorage? _navStorage;
        public static new MainWindow? Current { get; private set; }
        // currently displayed project id (Tag) when ProjectDetailsPage is shown
        private string? _currentProjectId;

        // Listing the projects and showing the first page, at startup.
        private readonly System.Threading.Tasks.Task _startup;
        private bool _closed;

        public MainWindow() 
        {
            InitializeComponent();
            Current = this;
            WindowMinimumSize.Apply(this);

            // Draw our own title bar (AppTitleBar), so it shows the window's Mica and follows the app theme.
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            UpdateCaptionButtons();
            if (Content is FrameworkElement root)
            {
                root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
            }

            // Populate project nav items dynamically from storage
            _startup = PopulateProjectNavItemsAsync();
            Closed += (_, _) => _closed = true;

            // Wire up back handling and navigation tracking so the back button works between pages
            nvSample.BackRequested += NvSample_BackRequested;
            ContentFrame.Navigated += ContentFrame_Navigated;
            // initial page selection will be handled after nav items are populated

            nvSample.DisplayModeChanged += (_, _) => UpdateContentForDisplayMode();
            nvSample.Loaded += (_, _) => UpdateContentForDisplayMode();
        }

        // How far the pages move down when the window is narrowest: the bottom of the back and menu buttons.
        private const double MinimalModeContentTop = 44;

        /// <summary>
        /// When the window is narrowest (Minimal: no side pane), the back and menu buttons sit over the top-left of the
        /// page, so the page moves down below them, keeping its own top margin from there (its title isn't covered).
        /// </summary>
        private void UpdateContentForDisplayMode() =>
            ContentFrame.Margin = nvSample.DisplayMode == NavigationViewDisplayMode.Minimal
                ? new Thickness(0, MinimalModeContentTop, 0, 0)
                : new Thickness(0);

        // Show fullscreen project view overlay
        public void ShowProjectFullscreen(string projectId)
        {
            if (string.IsNullOrEmpty(projectId)) return;
            _currentProjectId = projectId;
            // Hide the navigation behind the overlay, rather than covering it, so the project page's
            // header shows the window's Mica.
            nvSample.Visibility = Visibility.Collapsed;
            // make overlay visible and navigate the fullscreen frame
            FullscreenOverlay.Visibility = Visibility.Visible;
            FullscreenFrame.Navigate(typeof(ProjectFullscreenPage), projectId);
        }

        /// <summary>
        /// Opens another project in place of the open one (its File > Open), with that project's page under it, as if it
        /// had been opened from there.
        /// </summary>
        public void SwitchProjectFullscreen(string projectId)
        {
            if (string.IsNullOrEmpty(projectId) || FullscreenOverlay.Visibility != Visibility.Visible) return;
            NavigateToItem(projectId);
            ShowProjectFullscreen(projectId);
        }

        /// <summary>The navigation items' tags: for <see cref="CloseProjectFullscreen"/>'s page to show.</summary>
        public const string HomeTag = "Home";
        public const string NewProjectTag = "NewProject";

        /// <summary>
        /// Closes the open project, back to the page under it, or with <paramref name="thenShow"/> (a navigation item's
        /// tag, such as <see cref="HomeTag"/>) on to that page, as if its item were clicked.
        /// </summary>
        public void CloseProjectFullscreen(string? thenShow = null)
        {
            // hide overlay and bring the navigation back
            FullscreenOverlay.Visibility = Visibility.Collapsed;
            FullscreenFrame.Content = null;
            nvSample.Visibility = Visibility.Visible;

            var pageUnder = ContentFrame.Content;
            if (thenShow != null) NavigateToItem(thenShow);

            // Still the page under the overlay (not left for another, which loads itself), it may be out of date: opening
            // the project records when it was opened (which the project page shows), and its File menu can add pieces.
            if (ReferenceEquals(ContentFrame.Content, pageUnder))
            {
                switch (pageUnder)
                {
                    case ProjectDetailsPage details:
                        _ = details.ReloadAsync();
                        break;
                    case HomePage home:
                        _ = home.ReloadAsync();
                        break;
                }
            }

            // The selection of the page showing.
            SelectNavItemForPage();
        }

        /// <summary>
        /// Takes a deleted project's page out of the back and forward history, so Back can't return to it. (Or, with
        /// <see cref="ProjectDetailsPage.NewProjectParameter"/>, a new project's page.)
        /// </summary>
        public void RemoveProjectFromHistory(string projectId)
        {
            static void Remove(IList<PageStackEntry> stack, string id)
            {
                for (int i = stack.Count - 1; i >= 0; i--)
                {
                    if (stack[i].SourcePageType == typeof(ProjectDetailsPage) && stack[i].Parameter is string entryId && entryId == id)
                    {
                        stack.RemoveAt(i);
                    }
                }
            }

            Remove(ContentFrame.BackStack, projectId);
            Remove(ContentFrame.ForwardStack, projectId);
            nvSample.IsBackEnabled = ContentFrame.CanGoBack;
        }

        #region Title bar and present mode

        // Whether the present view has the window (no title bar, solid window buttons).
        private bool _presenting;

        // Whether EnterPresentMode maximized the window, so ExitPresentMode knows to restore it.
        private bool _maximizedForPresent;

        /// <summary>Sets the window title (taskbar, Alt+Tab) and the text in our title bar together.</summary>
        private void SetWindowTitle(string title)
        {
            Title = title;
            AppTitleBar.Title = title;
        }

        /// <summary>
        /// Themes the window buttons (minimize, maximize, close), which Windows draws over our title bar,
        /// to match the app's light/dark theme rather than the system's. Normally they have no background,
        /// so the Mica title bar shows through; while presenting they're solid, matching the present view's
        /// Back button. (The close button always turns red on hover; Windows does that.)
        /// </summary>
        private void UpdateCaptionButtons()
        {
            var theme = (Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Light;
            var titleBar = AppWindow.TitleBar;

            // Windows' own light or dark button colours (glyphs, hover, pressed, inactive).
            titleBar.PreferredTheme = theme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;

            if (_presenting)
            {
                var colors = PresentView.GetChromeColors(theme);
                titleBar.ButtonBackgroundColor = colors.Background;
                titleBar.ButtonForegroundColor = colors.Foreground;
                titleBar.ButtonHoverBackgroundColor = colors.BackgroundPointerOver;
                titleBar.ButtonHoverForegroundColor = colors.Foreground;
                titleBar.ButtonPressedBackgroundColor = colors.BackgroundPressed;
                titleBar.ButtonPressedForegroundColor = colors.ForegroundPressed;
                titleBar.ButtonInactiveBackgroundColor = colors.Background;
                titleBar.ButtonInactiveForegroundColor = colors.ForegroundInactive;
            }
            else
            {
                // null leaves a colour to PreferredTheme.
                titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
                titleBar.ButtonForegroundColor = null;
                titleBar.ButtonHoverBackgroundColor = null;
                titleBar.ButtonHoverForegroundColor = null;
                titleBar.ButtonPressedBackgroundColor = null;
                titleBar.ButtonPressedForegroundColor = null;
                titleBar.ButtonInactiveForegroundColor = null;
            }
        }

        /// <summary>
        /// Gives the whole window to the present view: the title bar goes, so the page fills the window
        /// with only the window buttons drawn over it, and the window is maximized. (The navigation is
        /// already hidden while a project is open, so the window's Mica shows around the page.)
        /// </summary>
        public void EnterPresentMode()
        {
            _presenting = true;
            AppTitleBar.Visibility = Visibility.Collapsed;
            SetTitleBar(null);
            ClearTitleBarDragRegion();
            SizeChanged += PresentMode_SizeChanged;
            UpdateCaptionButtons();

            if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Maximized)
            {
                presenter.Maximize();
                _maximizedForPresent = true;
            }
        }

        /// <summary>Puts the title bar back, and the window's size if EnterPresentMode maximized it.</summary>
        public void ExitPresentMode()
        {
            _presenting = false;
            SizeChanged -= PresentMode_SizeChanged;
            AppTitleBar.Visibility = Visibility.Visible;
            SetTitleBar(AppTitleBar);
            UpdateCaptionButtons();

            // Leave it alone if the user un-maximized it themselves while presenting.
            if (_maximizedForPresent && AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Maximized)
            {
                presenter.Restore();
            }
            _maximizedForPresent = false;
        }

        /// <summary>
        /// With no title bar element set, WinUI makes the top 32px strip a window drag area, which would
        /// swallow clicks on the present view's Back button and taps on the top of the page. Present mode
        /// has no drag area, so clear it. WinUI puts it back after every resize, hence PresentMode_SizeChanged.
        /// </summary>
        private void ClearTitleBarDragRegion() =>
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id).ClearRegionRects(NonClientRegionKind.Caption);

        private void PresentMode_SizeChanged(object sender, WindowSizeChangedEventArgs args) => ClearTitleBarDragRegion();

        #endregion

        /// <summary>
        /// The project files the app was started to open (from File Explorer): Import project on each, one after another,
        /// over the first page once it shows. Each one imported opens its page, as Home's Import project does.
        /// </summary>
        public async System.Threading.Tasks.Task ImportProjectFilesAsync(IReadOnlyList<string> paths)
        {
            try
            {
                await _startup;
            }
            catch (Exception ex)
            {
                // (It went wrong listing the projects; the import can still go ahead.)
                System.Diagnostics.Debug.WriteLine("Startup failed: " + ex);
            }

            foreach (var path in paths)
            {
                if (await ReadyPageAsync() is not FrameworkElement page) return;
                await ImportProjectDialog.ImportAndOpenAsync(page, ContentFrame, path);
            }
        }

        /// <summary>
        /// The page showing, once it has loaded and no other dialog is open (only one can be at a time), or null if the
        /// window closes first.
        /// </summary>
        private async System.Threading.Tasks.Task<FrameworkElement?> ReadyPageAsync()
        {
            while (!_closed)
            {
                if (ContentFrame.Content is FrameworkElement page && page.IsLoaded && page.XamlRoot is XamlRoot root
                    && !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog))
                {
                    return page;
                }
                await System.Threading.Tasks.Task.Delay(100);
            }
            return null;
        }

        public async System.Threading.Tasks.Task PopulateProjectNavItemsAsync(bool suppressNavigation = false)
        {
            // Projects in the save location chosen in Settings (local folder or OneDrive).
            _navStorage = AppSettings.Current.CreateProjectStorage();
            var summaries = (await _navStorage.ListProjectsAsync()).ToList();

            // Remove the project items already listed (between the ProjectsHeader and NewProjectNavItem)
            // first, so a refresh after the save location changes never leaves the old ones behind,
            // even when the new location has no projects.
            var headerIndex = nvSample.MenuItems.IndexOf(ProjectsHeader);
            if (headerIndex >= 0)
            {
                while (nvSample.MenuItems.Count > headerIndex + 1)
                {
                    var next = nvSample.MenuItems[headerIndex + 1];
                    if (next == NewProjectNavItem) break;
                    nvSample.MenuItems.RemoveAt(headerIndex + 1);
                }
            }

            if (summaries.Count == 0)
            {
                HomeNavItem.Visibility = Visibility.Collapsed;
                ProjectsHeader.Visibility = Visibility.Collapsed;
                if (!suppressNavigation)
                {
                    nvSample.SelectedItem = NewProjectNavItem;
                    ContentFrame.Navigate(typeof(ProjectDetailsPage), ProjectDetailsPage.NewProjectParameter);
                    SetWindowTitle("New Project - Sheet Music App");
                }
                return;
            }

            HomeNavItem.Visibility = Visibility.Visible;
            ProjectsHeader.Visibility = Visibility.Visible;

            int insertIndex = nvSample.MenuItems.IndexOf(NewProjectNavItem);
            if (insertIndex < 0) insertIndex = nvSample.MenuItems.Count;

            foreach (var s in summaries)
            {
                // No tooltip of our own: when the pane is collapsed to icons, NavigationView shows the
                // project name as the tooltip itself (it only does that for items without one).
                var navItem = new NavigationViewItem
                {
                    Content = s.Name,
                    Icon = new SymbolIcon(Symbol.Library),
                    Tag = s.Id.ToString()
                };
                nvSample.MenuItems.Insert(insertIndex++, navItem);
            }

            // If caller suppressed navigation (refresh only), select the showing page's item again (a project's
            // item has just been replaced)
            if (suppressNavigation)
            {
                SelectNavItemForPage();
            }
            else
            {
                // Choose Home as initial page
                nvSample.SelectedItem = HomeNavItem;
                ContentFrame.Navigate(typeof(HomePage));
                SetWindowTitle("Home - Sheet Music App");
            }
        }

        public void ApplyTheme(ElementTheme theme)
        {
            if (this.Content is FrameworkElement root)
            {
                root.RequestedTheme = theme;
            }
        }

        public void SetNavStyle(NavigationViewPaneDisplayMode mode)
        {
            nvSample.PaneDisplayMode = mode;
        }

        public NavigationViewPaneDisplayMode GetNavStyle()
        {
            return nvSample.PaneDisplayMode;
        }

        // The navigation pane's selection (and the window's title) follow the page that's showing, not the click: a
        // click only asks for a page, which may not come (a new project's page asks first whether to discard it, and
        // stays if told to). ContentFrame_Navigated selects the item of each page shown, Settings included, and after
        // a click SelectNavItemForPage puts the selection back if the page didn't change.

        private void NvSample_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            NavigateToItem(args.IsSettingsInvoked ? "Settings" : args.InvokedItemContainer?.Tag as string);

            // NavigationView selects the clicked item once this handler returns, so the selection is put right after
            // that. (Changing it in here made NavigationView select the clicked item anyway, and raise ItemInvoked a
            // second time.)
            DispatcherQueue.TryEnqueue(SelectNavItemForPage);
        }

        /// <summary>
        /// Asks for the page of a navigation item: "Home", "NewProject", "Settings", or a project's id. Not if it's
        /// already showing: clicking the item of the page you're on doesn't reload it (or add it to Back again).
        /// </summary>
        private void NavigateToItem(string? tag)
        {
            switch (tag)
            {
                case "Settings":
                    if (ContentFrame.Content is not SettingsPage)
                    {
                        ContentFrame.Navigate(typeof(SettingsPage));
                    }
                    break;
                case NewProjectTag:
                    // Not again while a new project is open: what's been entered would be lost.
                    if (ContentFrame.Content is not ProjectDetailsPage { IsNewProject: true })
                    {
                        ContentFrame.Navigate(typeof(ProjectDetailsPage), ProjectDetailsPage.NewProjectParameter);
                    }
                    break;
                case string id when Guid.TryParse(id, out _):
                    // Not again while it's showing.
                    if (!(ContentFrame.Content is ProjectDetailsPage { IsNewProject: false } && _currentProjectId == id))
                    {
                        ContentFrame.Navigate(typeof(ProjectDetailsPage), id);
                    }
                    break;
                default:
                    // Home (and anything else).
                    if (ContentFrame.Content is not HomePage)
                    {
                        ContentFrame.Navigate(typeof(HomePage));
                    }
                    break;
            }
        }

        // The page showing, as ContentFrame_Navigated last saw it.
        private Type? _shownPageType;
        private object? _shownPageParameter;

        /// <summary>Selects the navigation item of the page that's showing: Home, New Project, a project's, or Settings.</summary>
        private void SelectNavItemForPage()
        {
            object? item =
                _shownPageType == typeof(HomePage) ? HomeNavItem :
                _shownPageType == typeof(SettingsPage) ? nvSample.SettingsItem :
                _shownPageType == typeof(ProjectDetailsPage) && _shownPageParameter as string == ProjectDetailsPage.NewProjectParameter ? NewProjectNavItem :
                _shownPageType == typeof(ProjectDetailsPage) ? FindProjectNavItem(_currentProjectId) :
                null;
            if (item != null && !ReferenceEquals(nvSample.SelectedItem, item))
            {
                nvSample.SelectedItem = item;
            }
        }

        private NavigationViewItem? FindProjectNavItem(string? projectId) =>
            projectId == null ? null : nvSample.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == projectId);

        // model and selector types moved to namespace scope so XAML can reference them as `local:Category` etc.

        private void NvSample_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
        {
            if (ContentFrame.CanGoBack)
            {
                ContentFrame.GoBack();
            }
        }

        private void ContentFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            nvSample.IsBackEnabled = ContentFrame.CanGoBack;
            // A new project that's been left was either added (and has its own page now) or discarded, so there's no
            // going back to it. (This also updates the Back button.)
            RemoveProjectFromHistory(ProjectDetailsPage.NewProjectParameter);

            // The project being viewed, if any. (Not on other pages: refreshing the project list, after the save
            // location changes say, mustn't select one.)
            _shownPageType = e.SourcePageType;
            _shownPageParameter = e.Parameter;
            _currentProjectId = e.SourcePageType == typeof(ProjectDetailsPage) && e.Parameter is string id && Guid.TryParse(id, out _)
                ? id
                : null;

            // The pane and the title follow the page, however it was reached (a click, Back, Forward, or code).
            SelectNavItemForPage();
            var title =
                _shownPageType == typeof(HomePage) ? "Home" :
                _shownPageType == typeof(SettingsPage) ? "Settings" :
                _shownPageParameter as string == ProjectDetailsPage.NewProjectParameter ? "New Project" :
                FindProjectNavItem(_currentProjectId)?.Content?.ToString() ?? "Project";
            SetWindowTitle(title + " - Sheet Music App");
        }


    }

    // Namespace-level model and selector so XAML can resolve types like `local:Category` and use the selector as a resource.
    
    public class CategoryBase { }

    public class Category : CategoryBase
    {
        public string Name { get; set; } = string.Empty;
        public string Tooltip { get; set; } = string.Empty;
        public Symbol Glyph { get; set; }
    }

    public class Separator : CategoryBase { }

    public class Header : CategoryBase
    {
        public string Name { get; set; }
    }

    [ContentProperty(Name = "ItemTemplate")]
    public class MenuItemTemplateSelector : DataTemplateSelector
    {
        public DataTemplate? ItemTemplate { get; set; }
        public DataTemplate? SeparatorTemplate { get; set; }
        public DataTemplate? HeaderTemplate { get; set; }

        protected override DataTemplate? SelectTemplateCore(object item)
        {
            return item is Separator ? SeparatorTemplate : item is Header ? HeaderTemplate : ItemTemplate;
        }
    }

}
