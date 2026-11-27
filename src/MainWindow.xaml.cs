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
        // track last committed selected item so we can revert UI selection when navigation is cancelled
        private object? _lastSelectedItem;
        // currently displayed project id (Tag) when ProjectDetailsPage is shown
        private string? _currentProjectId;

        public MainWindow() 
        {
            InitializeComponent();
            Current = this;

            // Draw our own title bar (AppTitleBar), so it shows the window's Mica and follows the app theme.
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            UpdateCaptionButtons();
            if (Content is FrameworkElement root)
            {
                root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
            }

            // Populate project nav items dynamically from storage
            _ = PopulateProjectNavItemsAsync();

            // Wire up back handling and navigation tracking so the back button works between pages
            nvSample.BackRequested += NvSample_BackRequested;
            ContentFrame.Navigated += ContentFrame_Navigated;
            // remember initial selection
            _lastSelectedItem = nvSample.SelectedItem;
            // initial page selection will be handled after nav items are populated
        }

        // Show fullscreen project view overlay
        public void ShowProjectFullscreen(string projectId)
        {
            if (string.IsNullOrEmpty(projectId)) return;
            // remember last selected item
            _lastSelectedItem = nvSample.SelectedItem;
            _currentProjectId = projectId;
            // Hide the navigation behind the overlay, rather than covering it, so the project page's
            // header shows the window's Mica.
            nvSample.Visibility = Visibility.Collapsed;
            // make overlay visible and navigate the fullscreen frame
            FullscreenOverlay.Visibility = Visibility.Visible;
            FullscreenFrame.Navigate(typeof(ProjectFullscreenPage), projectId);
        }

        // Close fullscreen overlay and restore navigation
        public void CloseProjectFullscreen()
        {
            // hide overlay and bring the navigation back
            FullscreenOverlay.Visibility = Visibility.Collapsed;
            FullscreenFrame.Content = null;
            nvSample.Visibility = Visibility.Visible;

            // restore selection to currently viewed project if set, otherwise restore last selected
            if (!string.IsNullOrEmpty(_currentProjectId))
            {
                foreach (var mi in nvSample.MenuItems)
                {
                    if (mi is NavigationViewItem nvi && nvi.Tag is string tag && tag == _currentProjectId)
                    {
                        nvSample.SelectedItem = nvi;
                        _lastSelectedItem = nvSample.SelectedItem;
                        break;
                    }
                }
            }
            else if (_lastSelectedItem != null)
            {
                try { nvSample.SelectedItem = _lastSelectedItem; } catch { }
            }

            // The project page under the overlay shows when the project was last opened, which opening it just changed.
            if (ContentFrame.Content is ProjectDetailsPage details)
            {
                _ = details.ReloadAsync();
            }
        }

        /// <summary>
        /// Takes a deleted project's page out of the back and forward history, so Back can't return to it.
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
                    ContentFrame.Navigate(typeof(NewProjectPage));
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

            // If caller suppressed navigation (refresh only), try to preserve the current project selection
            if (suppressNavigation)
            {
                if (!string.IsNullOrEmpty(_currentProjectId))
                {
                    foreach (var mi in nvSample.MenuItems)
                    {
                        if (mi is NavigationViewItem nvi && nvi.Tag is string tag && tag == _currentProjectId)
                        {
                            nvSample.SelectedItem = nvi;
                            _lastSelectedItem = nvSample.SelectedItem;
                            break;
                        }
                    }
                }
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

        private void NvSample_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            if (args.IsSettingsInvoked)
            {
                // navigate to SettingsPage when the Settings item is invoked
                ContentFrame.Navigate(typeof(SettingsPage));
                SetWindowTitle("Settings - Sheet Music App");
                return;
            }

            // handle other item invocations by Tag
            // revert visual selection to last committed item so pages can cancel navigation without leaving the UI selected
            try
            {
                if (_lastSelectedItem != null)
                {
                    nvSample.SelectedItem = _lastSelectedItem;
                }
            }
            catch { }

            if (args.InvokedItemContainer?.Tag is string tag)
            {
                if (tag == "Home")
                {
                    ContentFrame.Navigate(typeof(HomePage));
                    SetWindowTitle("Home - Sheet Music App");
                    return;
                }

                if (tag == "NewProject")
                {
                    // If we're already on the NewProjectPage, do nothing to avoid resetting the form
                    if (ContentFrame.Content is NewProjectPage)
                    {
                        return;
                    }
                    ContentFrame.Navigate(typeof(NewProjectPage));
                    SetWindowTitle("New Project - Sheet Music App");
                    return;
                }

                // If a project item was clicked, navigate to ProjectDetailsPage using the project id stored in Tag
                if (Guid.TryParse(tag, out var projectId))
                {
                    // If already viewing this project's details, do nothing
                    if (ContentFrame.Content is ProjectDetailsPage && _currentProjectId != null && _currentProjectId == tag)
                    {
                        return;
                    }

                    ContentFrame.Navigate(typeof(ProjectDetailsPage), tag);
                    // Optionally set the title to the project's name if we can resolve it later; use Id for now
                    SetWindowTitle("Project - Sheet Music App");
                    return;
                }

                // fallback: navigate to Home
                ContentFrame.Navigate(typeof(HomePage));
                SetWindowTitle("Home - Sheet Music App");
            }

            // no navigation for TreeView items (they are shown inside the Categories nav item)
        }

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

            var sourcePageType = e.SourcePageType;
            if (sourcePageType == typeof(HomePage))
            {
                nvSample.SelectedItem = HomeNavItem;
                _lastSelectedItem = nvSample.SelectedItem;
                _currentProjectId = null;
            }
            else if (sourcePageType == typeof(NewProjectPage))
            {
                nvSample.SelectedItem = NewProjectNavItem;
                _lastSelectedItem = nvSample.SelectedItem;
                _currentProjectId = null;
            }
            else if (sourcePageType == typeof(SettingsPage))
            {
                // No project is being viewed, so refreshing the project list (after the save location
                // changes) mustn't select one.
                _currentProjectId = null;
            }
            else if (sourcePageType == typeof(ProjectDetailsPage))
            {
                // Try to select the nav item corresponding to the project id passed as parameter
                if (e.Parameter is string idStr)
                {
                    // Find the navigation view item with Tag == idStr
                    foreach (var mi in nvSample.MenuItems)
                    {
                        if (mi is NavigationViewItem nvi && nvi.Tag is string tag && tag == idStr)
                        {
                            nvSample.SelectedItem = nvi;
                            _lastSelectedItem = nvSample.SelectedItem;
                            _currentProjectId = idStr;
                            SetWindowTitle((nvi.Content?.ToString() ?? "Project") + " - Sheet Music App");
                        return;
                        }
                    }
                }
            }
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
