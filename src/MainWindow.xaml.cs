using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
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
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Sheet_Music_App.Models;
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

        // The projects in the navigation pane: what the sort and filter go by (as on Home), and each one's item (those
        // the filter leaves out aren't in the pane, but keep their items).
        private List<HomeProjectRow> _navProjects = new();
        private Dictionary<Guid, NavigationViewItem> _navItems = new();
        // (Home's details view's columns, which the pane has no use for.)
        private static readonly HomeColumns NavColumns = new();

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
            // The theme chosen last time, before anything's shown (and before the window buttons take their colors from it).
            if (Content is FrameworkElement themed) themed.RequestedTheme = SavedTheme();
            UpdateCaptionButtons();
            AppTitleBar.Loaded += (_, _) => UpdateTitleBarHeight();
            UpdateSaveCommands();
            RootGrid.SizeChanged += (_, _) => FitTitleBar();
            if (Content is FrameworkElement root)
            {
                root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
            }

            // The navigation where it was left (Settings > Navigation), before its items are put in place for it.
            if (AppSettings.Current.NavigationStyle == TopNavigationStyle)
            {
                nvSample.PaneDisplayMode = NavigationViewPaneDisplayMode.Top;
            }

            // Populate project nav items dynamically from storage
            _startup = PopulateProjectNavItemsAsync();
            Closed += (_, _) => _closed = true;
            // Anything not saved yet is saved before the window goes (with AutoSave off, if the user says so).
            AppWindow.Closing += AppWindow_Closing;

            // Wire up back handling and navigation tracking so the back button works between pages
            nvSample.BackRequested += NvSample_BackRequested;
            ContentFrame.Navigated += ContentFrame_Navigated;
            // initial page selection will be handled after nav items are populated

            nvSample.DisplayModeChanged += (_, _) => UpdateContentForDisplayMode();
            nvSample.Loaded += (_, _) => UpdateContentForDisplayMode();

            // The projects listed as Home lists them, sorted and filtered alike.
            ProjectListOptions.Changed += (_, _) => ArrangeProjectNavItems();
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
        /// had been opened from there. (With AutoSave off, unsaved changes are asked about first.)
        /// </summary>
        public async void SwitchProjectFullscreen(string projectId)
        {
            if (string.IsNullOrEmpty(projectId) || FullscreenOverlay.Visibility != Visibility.Visible) return;
            if (!await ConfirmLeavingProjectAsync()) return;
            NavigateToItem(projectId);
            ShowProjectFullscreen(projectId);
        }

        /// <summary>The navigation items' tags: for <see cref="CloseProjectFullscreen"/>'s page to show.</summary>
        public const string HomeTag = "Home";
        public const string NewProjectTag = "NewProject";

        /// <summary>
        /// Closes the open project, back to the page under it, or with <paramref name="thenShow"/> (a navigation item's
        /// tag, such as <see cref="HomeTag"/>, or a project's id) on to that page, as if its item were clicked. (With
        /// AutoSave off, unsaved changes are asked about first.)
        /// </summary>
        public async void CloseProjectFullscreen(string? thenShow = null)
        {
            if (!await ConfirmLeavingProjectAsync()) return;
            // Its annotations saved (anything changed in the last moment), and its Undo and Redo gone from the title bar.
            if (FullscreenFrame.Content is ProjectFullscreenPage closing) _ = closing.CloseAnnotationsAsync();
            SetUndoTarget(null);
            ShowProjectTitle(null);

            // hide overlay and bring the navigation back
            FullscreenOverlay.Visibility = Visibility.Collapsed;
            FullscreenFrame.Content = null;
            nvSample.Visibility = Visibility.Visible;

            var pageUnder = ContentFrame.Content;
            if (thenShow != null) NavigateToItem(thenShow);

            // Still the page under the overlay (not left for another, which loads itself), it may be out of date: opening
            // the project records when it was opened (which the project page shows), and its File menu can add pieces.
            // And as it shows without being navigated to, it comes in as a page navigated to does.
            if (ReferenceEquals(ContentFrame.Content, pageUnder))
            {
                if (pageUnder is UIElement shown) PlayPageEntrance(shown);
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

            // The projects in their places again: opening one records when it was opened (which they may be sorted by),
            // and its File menu can add pieces.
            _ = PopulateProjectNavItemsAsync(suppressNavigation: true);
        }

        /// <summary>
        /// The frame's entrance for a page navigated to, played on one that shows without being navigated to (the page
        /// under an open project, when it closes): it rises from 140 lower, slowing to a stop, as it fades in. Measured
        /// off the frame's own (NavigationThemeTransition's default, EntranceNavigationTransitionInfo): Fluent's
        /// decelerate curve over 300ms, and the fade over the first 83. Not when Windows' animation effects are off, as
        /// the frame's isn't.
        /// </summary>
        private static void PlayPageEntrance(UIElement page)
        {
            if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
            var compositor = ElementCompositionPreview.GetElementVisual(page).Compositor;

            var rise = compositor.CreateVector3KeyFrameAnimation();
            rise.Target = "Translation";
            rise.InsertKeyFrame(0, new Vector3(0, 140, 0));
            rise.InsertKeyFrame(1, Vector3.Zero, compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1)));
            rise.Duration = TimeSpan.FromMilliseconds(300);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0, 0);
            fade.InsertKeyFrame(1, 1, compositor.CreateLinearEasingFunction());
            fade.Duration = TimeSpan.FromMilliseconds(83);

            page.StartAnimation(rise);
            page.StartAnimation(fade);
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

        #region Unsaved changes (AutoSave off)

        // Asking whether to save, or saving: not twice at once.
        private bool _askingToSave;

        /// <summary>
        /// Before the open project closes, with AutoSave off and changes not saved: asks whether to save them, and does.
        /// False if the project is to stay open (cancelled, or they couldn't be saved). With AutoSave on, there's nothing to
        /// ask: they're saved as it closes.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> ConfirmLeavingProjectAsync()
        {
            if (AppSettings.Current.AutoSave || FullscreenFrame.Content is not ProjectFullscreenPage page || !page.HasUnsavedChanges) return true;
            if (_askingToSave) return false;
            _askingToSave = true;
            try
            {
                // (Only one dialog can be open at a time: closing the window, there may be another, which is cancelled.)
                for (var tries = 0; tries < 20 && OpenDialogs(page).ToList() is { Count: > 0 } open; tries++)
                {
                    foreach (var other in open) other.Hide();
                    await System.Threading.Tasks.Task.Delay(100);
                }
                var answer = await Dialogs.AskToSaveAsync(page, "Save your changes?",
                    $"'{page.ProjectName}' has unsaved changes. If you don't save them, they'll be lost.", losesChanges: true);
                if (answer == ContentDialogResult.Secondary) return true;
                if (answer != ContentDialogResult.Primary) return false;
                if (await page.SaveAsync()) return true;
                await Dialogs.ShowMessageAsync(page, "Couldn't save the project", page.SaveError ?? "Something went wrong.");
                return false;
            }
            catch (Exception ex)
            {
                // Not asked, so not closed: nothing's lost.
                System.Diagnostics.Debug.WriteLine("Couldn't ask whether to save: " + ex);
                return false;
            }
            finally
            {
                _askingToSave = false;
            }
        }

        private static IEnumerable<ContentDialog> OpenDialogs(FrameworkElement page) =>
            page.XamlRoot is XamlRoot root
                ? VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(popup => popup.Child).OfType<ContentDialog>()
                : Enumerable.Empty<ContentDialog>();

        /// <summary>AutoSave switched: kept as a setting (it's in Settings too), for every project. What was changed until now is saved either way.</summary>
        private async void AutoSaveSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            // (Set here to show the setting, not switched by the user.)
            if (AutoSaveSwitch.IsOn == AppSettings.Current.AutoSave) return;
            AppSettings.Current.AutoSave = AutoSaveSwitch.IsOn;
            AppSettings.Current.Save();
            UpdateSaveCommands();
            UpdateSaveState();
            if (_titleProject is { } page) await page.SaveOrSayWhyNotAsync();
        }

        private async void TitleSaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (_titleProject is { } page) await page.SaveOrSayWhyNotAsync();
        }

        /// <summary>AutoSave while a project is open, and with it off, Save (when there's something to save).</summary>
        private void UpdateSaveCommands()
        {
            var autoSave = AppSettings.Current.AutoSave;
            // (It may have been changed in Settings since.)
            AutoSaveSwitch.IsOn = autoSave;
            TitleProjectSeparator.Visibility = TitleSavePanel.Visibility = _titleProject is { ProjectName.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            AutoSaveOnText.Visibility = autoSave ? Visibility.Visible : Visibility.Collapsed;
            AutoSaveOffText.Visibility = autoSave ? Visibility.Collapsed : Visibility.Visible;
            TitleSaveButton.Visibility = autoSave ? Visibility.Collapsed : Visibility.Visible;
            TitleSaveButton.IsEnabled = _unsaved;
            ToolTipService.SetToolTip(AutoSaveSwitch, autoSave
                ? "AutoSave is on: your changes are saved as you make them"
                : "AutoSave is off: your changes are saved when you choose Save");
        }

        #endregion

        #region Title bar and present mode

        // Whether the present view has the window (no title bar, solid window buttons).
        private bool _presenting;

        // Whether EnterPresentMode maximized the window, so ExitPresentMode knows to restore it.
        private bool _maximizedForPresent;

        // The page's title ("Home - Sheet Music App"), kept while a project is open over it, to go back to.
        private string _pageTitle = "Sheet Music App";
        // The open project, whose name is in the title bar.
        private ProjectFullscreenPage? _titleProject;
        // Escape was pressed in the title flyout: what was typed isn't saved.
        private bool _titleEditCancelled;

        /// <summary>
        /// Sets the window title (taskbar, Alt+Tab) and the text in our title bar together. While a project is open, its
        /// name takes their place (see <see cref="ShowProjectTitle"/>), and this one waits for it to close.
        /// </summary>
        private void SetWindowTitle(string title)
        {
            _pageTitle = title;
            if (_titleProject != null) return;
            Title = title;
            AppTitleBar.Title = title;
        }

        /// <summary>
        /// The open project's name in the title bar, after Undo and Redo, in place of the window's name (which the taskbar
        /// still has); or, with null, back to the page's title.
        /// </summary>
        public void ShowProjectTitle(ProjectFullscreenPage? page, string? name = null)
        {
            _titleProject = page;
            if (page == null || name == null)
            {
                _titleProject = null;
                (_unsaved, _lastSavedUtc, _saveError) = (false, null, null);
                TitleProjectFlyout.Hide();
                TitleProjectButton.Visibility = Visibility.Collapsed;
                UpdateSaveCommands();
                UpdateSaveState();
                SetWindowTitle(_pageTitle);
                UpdateTitleBarHeight();
                return;
            }
            TitleProjectText.Text = name;
            TitleProjectButton.Visibility = Visibility.Visible;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TitleProjectButton, $"{name}: change the project's title or description");
            AppTitleBar.Title = string.Empty;
            Title = name + " - Sheet Music App";
            UpdateSaveCommands();
            UpdateSaveState();
            UpdateTitleBarHeight();
        }

        /// <summary>
        /// The title bar's height: its standard height (32) with nothing but the window's name in it, and taller (40, set in
        /// its resources) while a project is open, for Undo, Redo, the project's name and whether it's saved. The TitleBar
        /// control would always be tall (it has a left header), so its height is set here. (The window buttons keep their
        /// standard height: Windows' tall ones are 48.)
        /// </summary>
        private void UpdateTitleBarHeight()
        {
            var tall = _titleProject != null;
            VisualStateManager.GoToState(AppTitleBar, tall ? "ExpandedHeight" : "CompactHeight", false);
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        }

        // The room the title bar keeps free at its right for dragging the window by.
        private const double TitleBarDragRoom = 32;
        private const double MaxTitleWidth = 360, MinTitleWidth = 56;

        /// <summary>
        /// Keeps what's at the left of the title bar clear of the window buttons in a narrow window: the project's name is
        /// cut short first, then "last saved …" goes, then the word AutoSave (its switch stays), then what's left of
        /// whether it's saved is cut short too (its tooltip says it all).
        /// </summary>
        private void FitTitleBar()
        {
            TitleProjectText.MaxWidth = MaxTitleWidth;
            AutoSaveLabel.Visibility = Visibility.Visible;
            SaveStateText.MaxWidth = double.PositiveInfinity;
            SaveStateText.Text = _saveStateText;
            var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
            var room = RootGrid.ActualWidth - AppWindow.TitleBar.RightInset / scale - TitleBarDragRoom;
            if (_titleProject == null || room <= 0) return;

            if (Over() is var tooWide && tooWide > 0) TitleProjectText.MaxWidth = Math.Max(MinTitleWidth, TitleProjectText.DesiredSize.Width - tooWide);
            if (Over() > 0) SaveStateText.Text = _shortSaveStateText;
            if (Over() > 0) AutoSaveLabel.Visibility = Visibility.Collapsed;
            if (Over() is var still && still > 0) SaveStateText.MaxWidth = Math.Max(0, SaveStateText.DesiredSize.Width - still);

            double Over()
            {
                TitleLeftPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return Math.Ceiling(TitleLeftPanel.DesiredSize.Width - room);
            }
        }

        // What ShowSaveState was last told, and the timer that moves "Saved" on to "Last saved at …".
        private bool _unsaved;
        private DateTime? _lastSavedUtc;
        private string? _saveError;
        private DispatcherTimer? _saveStateTimer;
        // What it says, and what it says when there isn't room for that.
        private string _saveStateText = string.Empty, _shortSaveStateText = string.Empty;

        // How long "Saved" says just that, before it gives the time.
        private static readonly TimeSpan RecentlySaved = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Shows whether the open project is saved, after its name in the title bar: saving (a change waits to be saved, by
        /// itself or, with AutoSave off, by the user), a save that failed (<paramref name="error"/>, why), or when it was
        /// last saved.
        /// </summary>
        public void ShowSaveState(bool unsaved, DateTime? lastSavedUtc, string? error)
        {
            _unsaved = unsaved;
            _lastSavedUtc = lastSavedUtc;
            _saveError = error;
            if (_saveStateTimer == null)
            {
                _saveStateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                _saveStateTimer.Tick += (_, _) => UpdateSaveState();
            }
            UpdateSaveCommands();
            UpdateSaveState();
        }

        private void UpdateSaveState()
        {
            if (_titleProject == null)
            {
                SaveStatePanel.Visibility = Visibility.Collapsed;
                _saveStateTimer?.Stop();
                return;
            }
            string? at = null;
            if (_lastSavedUtc is DateTime lastSaved)
            {
                var local = lastSaved.ToLocalTime();
                var culture = System.Globalization.CultureInfo.CurrentCulture;
                at = local.Date == DateTime.Today ? local.ToString("t", culture) : local.ToString("MMM d", culture) + ", " + local.ToString("t", culture);
            }

            var autoSave = AppSettings.Current.AutoSave;
            string text, tip;
            string? shorter = null;
            if (_unsaved && !autoSave)
            {
                shorter = "Unsaved changes";
                text = at != null ? $"{shorter} - last saved {at}" : shorter;
                tip = _saveError != null ? "Couldn't save: " + _saveError : text + ". Save them with Save (Ctrl+S).";
            }
            else if (_saveError != null)
            {
                (text, tip) = ("Not saved", "Couldn't save: " + _saveError + " It's tried again with your next change.");
            }
            else if (_unsaved)
            {
                (text, tip) = ("Saving\u2026", "Saving your changes");
            }
            else if (at != null)
            {
                text = DateTime.UtcNow - _lastSavedUtc < RecentlySaved ? "Saved" : "Last saved at " + at;
                tip = "All changes saved. Last saved at " + at;
                shorter = "Saved";
            }
            else
            {
                SaveStatePanel.Visibility = Visibility.Collapsed;
                return;
            }
            var changed = SaveStatePanel.Visibility == Visibility.Visible && _saveStateText != text;
            _saveStateText = text;
            _shortSaveStateText = shorter ?? text;
            if (changed) SaveStateChangeStoryboard.Begin();
            ToolTipService.SetToolTip(SaveStatePanel, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SaveStatePanel, text);
            SaveStatePanel.Visibility = Visibility.Visible;
            FitTitleBar();
            // (Only the time since it was saved changes by itself.)
            if (!_unsaved && _saveError == null) _saveStateTimer?.Start();
            else _saveStateTimer?.Stop();
        }

        private void TitleProjectFlyout_Opening(object sender, object e)
        {
            _titleEditCancelled = false;
            TitleProjectNameBox.Text = _titleProject?.ProjectName ?? string.Empty;
            TitleProjectDescriptionBox.Text = _titleProject?.ProjectDescription ?? string.Empty;
            // The project's copyright, as Copyright details has it (its level, if it's set; its notes, if any).
            var level = ProjectCommands.CopyrightLevelText(_titleProject?.ProjectCopyrightLevel ?? CopyrightLevel.NotSet);
            TitleCopyrightLevelText.Text = level;
            TitleCopyrightLevelPanel.Visibility = level.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var details = _titleProject?.ProjectCopyrightDescription ?? string.Empty;
            TitleCopyrightDetailsText.Text = details;
            TitleCopyrightDetailsText.Visibility = details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            TitleCopyrightPanel.Visibility = level.Length > 0 || details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            TitleLocationText.Text = _titleProject?.ProjectFolder ?? string.Empty;
            ShowPathCopied(false);
        }

        /// <summary>Show in folder: the project's folder, in File Explorer. (The title and description as typed are taken as the flyout closes.)</summary>
        private async void TitleShowInFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if (_titleProject is not { } page) return;
            TitleProjectFlyout.Hide();
            await page.ShowFolderAsync();
        }

        private DispatcherTimer? _pathCopiedTimer;

        /// <summary>Copy path: the project's folder, onto the clipboard; the button says so for a moment.</summary>
        private void TitleCopyPathButton_Click(object sender, RoutedEventArgs e)
        {
            if (_titleProject?.ProjectFolder is not string folder) return;
            try
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(folder);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                // (Still there after the app closes.)
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            }
            catch (Exception ex)
            {
                // Another app has the clipboard open: the button doesn't say "Copied", and can be pressed again.
                System.Diagnostics.Debug.WriteLine("Couldn't copy the path: " + ex);
                return;
            }
            if (_pathCopiedTimer == null)
            {
                _pathCopiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _pathCopiedTimer.Tick += (_, _) => ShowPathCopied(false);
            }
            ShowPathCopied(true);
            _pathCopiedTimer.Start();
        }

        private void ShowPathCopied(bool copied)
        {
            _pathCopiedTimer?.Stop();
            TitleCopyPathText.Text = copied ? "Copied" : "Copy path";
            TitleCopyPathIcon.Glyph = copied ? "\uE73E" : "\uE8C8";
        }

        /// <summary>
        /// Edit copyright level: the title and description as typed are saved first (as clicking off the flyout would),
        /// then Copyright details opens, as on the project's page.
        /// </summary>
        private async void TitleEditCopyrightButton_Click(object sender, RoutedEventArgs e)
        {
            if (_titleProject is not { } page) return;
            var name = TitleProjectNameBox.Text;
            var description = TitleProjectDescriptionBox.Text;
            // (Taken here, in turn, rather than as the flyout closes: one save at a time.)
            _titleEditCancelled = true;
            TitleProjectFlyout.Hide();
            await SaveTitleEditsAsync(page, name, description);
            await page.EditCopyrightAsync();
        }

        private void TitleProjectPanel_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                // (Left for the flyout, which closes.)
                _titleEditCancelled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Enter && ReferenceEquals(e.OriginalSource, TitleProjectNameBox))
            {
                // Enter in the title is done (the description takes it for a new line).
                e.Handled = true;
                TitleProjectFlyout.Hide();
            }
        }

        /// <summary>Clicking off the flyout (or Enter in the title) saves what was typed; Escape doesn't.</summary>
        private async void TitleProjectFlyout_Closed(object sender, object e)
        {
            if (_titleEditCancelled || _titleProject is not { } page) return;
            await SaveTitleEditsAsync(page, TitleProjectNameBox.Text, TitleProjectDescriptionBox.Text);
        }

        private async System.Threading.Tasks.Task SaveTitleEditsAsync(ProjectFullscreenPage page, string name, string description)
        {
            // A project always has a name, so clearing it keeps the old one.
            name = name.Trim();
            if (name.Length == 0) name = page.ProjectName;
            description = description.Trim();
            if (name == page.ProjectName && description == page.ProjectDescription) return;
            if (await page.SetTitleAsync(name, description))
            {
                // The navigation pane lists projects by name.
                await PopulateProjectNavItemsAsync(suppressNavigation: true);
            }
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

            // Windows' own light or dark button colors (glyphs, hover, pressed, inactive).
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
                // null leaves a color to PreferredTheme.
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

        #region Undo and Redo (title bar)

        // The open project, whose annotations Undo and Redo work on; null while no project is open.
        private ProjectFullscreenPage? _undoTarget;

        /// <summary>
        /// Shows Undo and Redo in the title bar for the open project (or hides them, with null). They're kept up to date
        /// from its annotation history.
        /// </summary>
        public void SetUndoTarget(ProjectFullscreenPage? page)
        {
            if (_undoTarget?.AnnotationHistory is { } old) old.Changed -= AnnotationHistory_Changed;
            _undoTarget = page;
            if (page?.AnnotationHistory is { } history) history.Changed += AnnotationHistory_Changed;
            UpdateUndoRedo();
        }

        private void AnnotationHistory_Changed(object? sender, EventArgs e) => UpdateUndoRedo();

        private void UpdateUndoRedo()
        {
            var history = _undoTarget?.AnnotationHistory;
            TitleUndoRedoPanel.Visibility = history != null ? Visibility.Visible : Visibility.Collapsed;
            if (history == null) return;
            TitleUndoButton.IsEnabled = history.CanUndo;
            TitleRedoButton.IsEnabled = history.CanRedo;
            ToolTipService.SetToolTip(TitleUndoButton, history.UndoName is string undo ? $"Undo {undo} (Ctrl+Z)" : "Undo (Ctrl+Z)");
            ToolTipService.SetToolTip(TitleRedoButton, history.RedoName is string redo ? $"Redo {redo} (Ctrl+Y)" : "Redo (Ctrl+Y)");
        }

        private void TitleUndoButton_Click(object sender, RoutedEventArgs e) => _undoTarget?.UndoAnnotation();

        private void TitleRedoButton_Click(object sender, RoutedEventArgs e) => _undoTarget?.RedoAnnotation();

        // Closing once the annotations are saved (Closing is cancelled until then).
        private bool _closingAfterSave;

        private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_closingAfterSave || FullscreenFrame.Content is not ProjectFullscreenPage page || !page.HasUnsavedChanges) return;
            args.Cancel = true;
            if (_askingToSave) return;
            if (AppSettings.Current.AutoSave)
            {
                _closingAfterSave = true;
                try
                {
                    await page.SaveAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Couldn't save the project before closing: " + ex);
                }
            }
            else
            {
                if (!await ConfirmLeavingProjectAsync()) return;
                _closingAfterSave = true;
            }
            Close();
        }

        #endregion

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
            UpdateTitleBarHeight();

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
            // Projects in the save location chosen in Settings (local folder or OneDrive), each project.json read off
            // the UI thread.
            var storage = AppSettings.Current.CreateProjectStorage();
            _navStorage = storage;
            var projects = await System.Threading.Tasks.Task.Run(() => storage.LoadAllProjectsAsync());

            // An item for each, the same one as before for a project already listed (so a refresh doesn't replace it),
            // and none for those gone: a refresh after the save location changes never leaves the old ones behind,
            // even when the new location has no projects.
            _navProjects = projects.Select(p => new HomeProjectRow(p.Project, p.Folder, NavColumns)).ToList();
            var items = new Dictionary<Guid, NavigationViewItem>();
            foreach (var row in _navProjects)
            {
                // No tooltip of our own: when the pane is collapsed to icons, NavigationView shows the
                // project name as the tooltip itself (it only does that for items without one).
                var item = _navItems.GetValueOrDefault(row.Id)
                    ?? new NavigationViewItem { Icon = new SymbolIcon(Symbol.Library), Tag = row.Id.ToString() };
                item.Content = row.Name;
                items[row.Id] = item;
            }
            _navItems = items;
            UpdateNavItemsShown();
            ArrangeProjectNavItems();
            _ = CountNavPagesAsync(_navProjects);

            // If caller suppressed navigation (refresh only), select the showing page's item again (a project's
            // item has just been replaced)
            if (suppressNavigation)
            {
                SelectNavItemForPage();
            }
            else
            {
                // Home, projects or not: with none, it welcomes the user and offers New project and Import project.
                nvSample.SelectedItem = HomeNavItem;
                ContentFrame.Navigate(typeof(HomePage));
                SetWindowTitle("Home - Sheet Music App");
            }
        }

        // Settings' "Top" navigation: along the top, rather than down the side.
        private bool IsNavAlongTop => nvSample.PaneDisplayMode == NavigationViewPaneDisplayMode.Top;

        /// <summary>
        /// Which items show. Down the side: Home, the Projects header (its projects under it) and New Project. Along
        /// the top: Home, All Projects and New Project, but only Home on Home (which lists the projects itself). With
        /// no projects, no Projects header or All Projects. (Home always, first; Settings always, last.)
        /// </summary>
        private void UpdateNavItemsShown()
        {
            bool any = _navProjects.Count > 0;
            bool top = IsNavAlongTop;
            bool onHome = _shownPageType == typeof(HomePage);
            ProjectsHeader.Visibility = Shown(any && !top);
            AllProjectsNavItem.Visibility = Shown(any && top && !onHome);
            NewProjectNavItem.Visibility = Shown(!(top && onHome));
            // Home has its own Reset, Filter by and Sort by.
            ProjectListButtons.Visibility = Shown(!onHome);

            static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// The projects as Home lists them (those the filter lets through, in the sort's order): down the side, an item
        /// each between the Projects header and New Project; along the top, in All Projects' list (and no items).
        /// </summary>
        private void ArrangeProjectNavItems()
        {
            UpdateAllProjectsList();
            var wanted = IsNavAlongTop
                ? new List<object>()
                : ProjectListOptions.Arrange(_navProjects).Select(row => (object)_navItems[row.Id]).ToList();
            var menu = nvSample.MenuItems;
            var start = menu.IndexOf(ProjectsHeader) + 1;
            var end = menu.IndexOf(NewProjectNavItem);
            if (start <= 0 || end < start) return;
            if (!menu.Skip(start).Take(end - start).SequenceEqual(wanted))
            {
                for (var i = end - 1; i >= start; i--) menu.RemoveAt(i);
                for (var i = 0; i < wanted.Count; i++) menu.Insert(start + i, wanted[i]);
            }
            SelectNavItemForPage();
        }

        /// <summary>
        /// Counts the pages of PDFs not counted yet (projects saved before counts were kept), then, sorted by length, puts
        /// the projects in their places.
        /// </summary>
        private async System.Threading.Tasks.Task CountNavPagesAsync(IReadOnlyList<HomeProjectRow> rows)
        {
            var counted = false;
            foreach (var row in rows)
            {
                if (await row.CountPagesAsync()) counted = true;
            }
            if (counted && ProjectListOptions.Sort is HomeSort.LengthLargest or HomeSort.LengthSmallest) ArrangeProjectNavItems();
        }

        /// <summary>
        /// A project as its page has just saved it: its place in the navigation pane, as its pieces, description or name
        /// may have changed where the sort and filter put it.
        /// </summary>
        public void UpdateProjectNavItem(Project project)
        {
            var index = _navProjects.FindIndex(row => row.Id == project.Id);
            if (index < 0) return;
            var row = new HomeProjectRow(project, _navProjects[index].Folder, NavColumns);
            _navProjects[index] = row;
            _navItems[row.Id].Content = row.Name;
            ArrangeProjectNavItems();
            if (row.IsCounting) _ = CountNavPagesAsync(new[] { row });
        }

        /// <summary>Settings > Theme: light, dark, or Windows' own (Default), kept for next time.</summary>
        public void ApplyTheme(ElementTheme theme)
        {
            if (this.Content is FrameworkElement root)
            {
                root.RequestedTheme = theme;
            }
            var saved = theme == ElementTheme.Default ? null : theme.ToString();
            if (AppSettings.Current.Theme == saved) return;
            AppSettings.Current.Theme = saved;
            AppSettings.Current.Save();
        }

        /// <summary>The theme chosen in Settings last time, if one was (otherwise Windows' own).</summary>
        private static ElementTheme SavedTheme() => AppSettings.Current.Theme switch
        {
            nameof(ElementTheme.Light) => ElementTheme.Light,
            nameof(ElementTheme.Dark) => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        // AppSettings.NavigationStyle for the navigation along the top (anything else is down the left).
        private const string TopNavigationStyle = "Top";

        /// <summary>
        /// Settings > Navigation: down the left (Auto) or along the top, kept for next time. (Settings' choice is set as
        /// it opens, to what's showing: that changes nothing.)
        /// </summary>
        public void SetNavStyle(NavigationViewPaneDisplayMode mode)
        {
            if (nvSample.PaneDisplayMode == mode) return;
            nvSample.PaneDisplayMode = mode;
            UpdateNavItemsShown();
            ArrangeProjectNavItems();

            AppSettings.Current.NavigationStyle = mode == NavigationViewPaneDisplayMode.Top ? TopNavigationStyle : null;
            AppSettings.Current.Save();
        }

        /// <summary>All Projects' list (along the top), as Home lists them, with the project that's showing selected.</summary>
        private void UpdateAllProjectsList()
        {
            var rows = ProjectListOptions.Arrange(_navProjects);
            AllProjectsList.ItemsSource = rows;
            AllProjectsList.SelectedItem = Guid.TryParse(_currentProjectId, out var id) ? rows.FirstOrDefault(row => row.Id == id) : null;
            AllProjectsList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            AllProjectsEmptyText.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        // (Up to date as it opens: a project shown since may have moved in the sort, by being opened.)
        private void AllProjectsFlyout_Opening(object sender, object e) => UpdateAllProjectsList();

        // The list takes the focus (on the project showing, or the first), so the arrow keys go through the projects, as
        // in a list that drops down; Reset, Filter by and Sort by are before it (Shift+Tab). (With every project filtered
        // out, Filter by keeps it.)
        private void AllProjectsFlyout_Opened(object sender, object e) => AllProjectsList.Focus(FocusState.Programmatic);

        /// <summary>A project picked from All Projects' list: its page, as its item down the side would show.</summary>
        private void AllProjectsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not HomeProjectRow row) return;
            AllProjectsFlyout.Hide();
            NavigateToItem(row.Id.ToString());
            SelectNavItemForPage();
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
            // All Projects drops its list down (and isn't selected by it, unless a project's page shows: see
            // SelectNavItemForPage). Once the click is done with: NavigationView focuses the clicked item after this,
            // which closed a list opened in here (when the focus had been elsewhere).
            if (ReferenceEquals(args.InvokedItemContainer, AllProjectsNavItem))
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () => FlyoutBase.ShowAttachedFlyout(AllProjectsNavItem));
                return;
            }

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

        /// <summary>
        /// Selects the navigation item of the page that's showing: Home, New Project, a project's (along the top, All
        /// Projects), or Settings.
        /// </summary>
        private void SelectNavItemForPage()
        {
            object? item =
                _shownPageType == typeof(HomePage) ? HomeNavItem :
                _shownPageType == typeof(SettingsPage) ? nvSample.SettingsItem :
                _shownPageType == typeof(ProjectDetailsPage) && _shownPageParameter as string == ProjectDetailsPage.NewProjectParameter ? NewProjectNavItem :
                _shownPageType == typeof(ProjectDetailsPage) && IsNavAlongTop ? AllProjectsNavItem :
                _shownPageType == typeof(ProjectDetailsPage) ? FindProjectNavItem(_currentProjectId) :
                null;
            // All Projects can be selected only while it's to be: NavigationView won't select an item that a click
            // doesn't select (SelectsOnInvoked), even from here (it takes that as a click instead), but elsewhere a
            // click on it only drops its list down. (Set before it's selected, and after it's left.)
            bool allProjects = ReferenceEquals(item, AllProjectsNavItem);
            if (allProjects) AllProjectsNavItem.SelectsOnInvoked = true;
            // A project the filter leaves out of the pane: nothing is selected.
            if (item is NavigationViewItem projectItem && _navItems.ContainsValue(projectItem) && !nvSample.MenuItems.Contains(projectItem))
            {
                if (nvSample.SelectedItem != null) nvSample.SelectedItem = null;
            }
            else if (item != null && !ReferenceEquals(nvSample.SelectedItem, item))
            {
                nvSample.SelectedItem = item;
            }
            if (!allProjects) AllProjectsNavItem.SelectsOnInvoked = false;
        }

        private NavigationViewItem? FindProjectNavItem(string? projectId) =>
            Guid.TryParse(projectId, out var id) ? _navItems.GetValueOrDefault(id) : null;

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

            // Along the top, All Projects and New Project only away from Home; the buttons by Projects too.
            UpdateNavItemsShown();
            UpdateAllProjectsList();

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
