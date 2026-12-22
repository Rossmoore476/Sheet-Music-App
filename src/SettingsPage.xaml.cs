using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.System;
using WinRT.Interop;
using CommunityToolkit.WinUI.Controls;
using Windows.Storage.Pickers;
using Windows.Storage;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Sheet_Music_App.Storage;

namespace Sheet_Music_App
{
    public sealed partial class SettingsPage : Page
    {
        // The page width from which About goes beside the settings rather than under them: the page's 36 + 36 margins,
        // About's 300 column (its 24 gap included), and 476 for the cards (the narrowest a settings card gets before it
        // puts its control under its text), rounded up. So the cards beside About never wrap: they're 508 at least.
        private const double WideLayoutMinWidth = 880;

        public SettingsPage()
        {
            this.InitializeComponent();
            InitializeStorageSettings();
            InitializeThemeAndNav();
            AutoSaveSwitch.IsOn = AppSettings.Current.AutoSave;
            SizeChanged += (_, e) =>
                VisualStateManager.GoToState(this, e.NewSize.Width >= WideLayoutMinWidth ? "WideState" : "NarrowState", false);
        }

        private void InitializeThemeAndNav()
        {
            var themeCombo = this.FindName("ThemeCombo") as ComboBox;
            if (themeCombo != null)
            {
                if (MainWindow.Current != null && MainWindow.Current.Content is FrameworkElement root)
                {
                    var theme = root.RequestedTheme;
                    switch (theme)
                    {
                        case ElementTheme.Light:
                            themeCombo.SelectedIndex = 0;
                            break;
                        case ElementTheme.Dark:
                            themeCombo.SelectedIndex = 1;
                            break;
                        default:
                            themeCombo.SelectedIndex = 2;
                            break;
                    }
                }
                else
                {
                    themeCombo.SelectedIndex = 2;
                }
            }

            var navCombo = this.FindName("NavStyleCombo") as ComboBox;
            if (navCombo != null)
            {
                if (MainWindow.Current != null)
                {
                    var mode = MainWindow.Current.GetNavStyle();
                    navCombo.SelectedIndex = mode == NavigationViewPaneDisplayMode.Top ? 1 : 0;
                }
                else
                {
                    navCombo.SelectedIndex = 0; // default to Left
                }
            }
        }

        private void InitializeStorageSettings() => UpdateStorageUi();

        private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MainWindow.Current == null) return;

            var combo = sender as ComboBox;
            if (combo == null) return;

            if (combo.SelectedIndex == 0)
            {
                MainWindow.Current.ApplyTheme(ElementTheme.Light);
            }
            else if (combo.SelectedIndex == 1)
            {
                MainWindow.Current.ApplyTheme(ElementTheme.Dark);
            }
            else
            {
                MainWindow.Current.ApplyTheme(ElementTheme.Default);
            }
        }

        private void NavStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MainWindow.Current == null) return;

            var combo = sender as ComboBox;
            if (combo == null) return;

            // "Left" is Auto rather than Left: a side pane that collapses to icons, then to a hamburger
            // menu, as the window narrows. (Left would stay fully open at any width.)
            if (combo.SelectedItem is ComboBoxItem item && (item.Content as string) == "Top")
            {
                MainWindow.Current.SetNavStyle(NavigationViewPaneDisplayMode.Top);
            }
            else
            {
                MainWindow.Current.SetNavStyle(NavigationViewPaneDisplayMode.Auto);
            }
        }

        /// <summary>AutoSave: the title bar's switch shows it the next time a project opens.</summary>
        private void AutoSaveSwitch_Toggled(object sender, RoutedEventArgs e)
        {
            if (AutoSaveSwitch.IsOn == AppSettings.Current.AutoSave) return;
            AppSettings.Current.AutoSave = AutoSaveSwitch.IsOn;
            AppSettings.Current.Save();
        }

        #region Save location

        // Set while this page selects a combo box item itself, so that isn't taken as the user choosing.
        private bool _updatingStorageUi;

        /// <summary>Shows the current save location and the buttons that apply to it.</summary>
        private void UpdateStorageUi()
        {
            var settings = AppSettings.Current;
            var oneDriveAvailable = AppSettings.OneDriveRoot != null;
            var onOneDrive = oneDriveAvailable && settings.StorageProvider == AppSettings.OneDriveProvider;

            OneDriveStorageItem.IsEnabled = oneDriveAvailable;
            OneDriveStorageItem.Content = oneDriveAvailable ? "OneDrive" : "OneDrive (not set up on this PC)";

            _updatingStorageUi = true;
            StorageProviderCombo.SelectedItem = onOneDrive ? OneDriveStorageItem : LocalStorageItem;
            _updatingStorageUi = false;

            // OneDrive: just Open folder. Local: the path with Browse, then Reset to default (greyed out
            // while the default folder is in use) and Open folder.
            SaveFolderPathTextBox.Text = settings.ProjectsRoot;
            LocalFolderPathPanel.Visibility = onOneDrive ? Visibility.Collapsed : Visibility.Visible;
            ResetLocalFolderButton.Visibility = onOneDrive ? Visibility.Collapsed : Visibility.Visible;
            ResetLocalFolderButton.IsEnabled = settings.LocalStoragePath != null;
        }

        private async void OpenSaveFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var folder = AppSettings.Current.ProjectsRoot;
            try
            {
                // The OneDrive folder may not exist until the first project is saved there.
                Directory.CreateDirectory(folder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                await new ContentDialog
                {
                    Title = "Couldn't open the folder",
                    Content = $"{folder}\n\n{ex.Message}",
                    CloseButtonText = "OK",
                    XamlRoot = XamlRoot,
                    // A dialog isn't inside the page, so without this it keeps the system's theme, not the app's.
                    RequestedTheme = ActualTheme,
                }.ShowAsync();
            }
        }

        private async void StorageProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingStorageUi) return;

            // Switching to Local goes back to the local folder chosen before (or the default).
            var provider = ReferenceEquals(StorageProviderCombo.SelectedItem, OneDriveStorageItem)
                ? AppSettings.OneDriveProvider
                : AppSettings.LocalProvider;
            await ChangeSaveLocationAsync(provider, AppSettings.Current.LocalStoragePath);
        }

        private async void BrowseLocalFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var folderPicker = new FolderPicker();
            folderPicker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            folderPicker.FileTypeFilter.Add("*");

            // Initialize FolderPicker with the app window handle for WinUI3 desktop apps
            // This prevents COMException "Invalid window handle" when showing the picker.
            if (App.AppWindow != null)
            {
                var hwnd = WindowNative.GetWindowHandle(App.AppWindow);
                InitializeWithWindow.Initialize(folderPicker, hwnd);
            }

            StorageFolder folder = await folderPicker.PickSingleFolderAsync();
            if (folder == null) return;

            // Picking the default folder is the same as resetting to it.
            var path = AppSettings.IsSameFolder(folder.Path, AppSettings.DefaultLocalRoot) ? null : folder.Path;
            await ChangeSaveLocationAsync(AppSettings.LocalProvider, path);
        }

        private async void ResetLocalFolderButton_Click(object sender, RoutedEventArgs e) =>
            await ChangeSaveLocationAsync(AppSettings.LocalProvider, localStoragePath: null);

        /// <summary>
        /// Switches the save location. If the current location has projects, first asks whether to move
        /// them to the new one (or cancel). Then saves the choice and refreshes the project list.
        /// </summary>
        /// <param name="localStoragePath">The local folder to use or remember; null for the default.</param>
        private async Task ChangeSaveLocationAsync(string provider, string? localStoragePath)
        {
            var settings = AppSettings.Current;
            var oldRoot = settings.ProjectsRoot;
            var newRoot = AppSettings.GetProjectsRoot(provider, localStoragePath);

            if (!AppSettings.IsSameFolder(oldRoot, newRoot))
            {
                var projectCount = (await new LocalFolderStorage(oldRoot).ListProjectsAsync()).Count();
                if (projectCount > 0)
                {
                    var choice = await AskToMoveProjectsAsync(projectCount, oldRoot, newRoot);
                    if (choice == ContentDialogResult.None)
                    {
                        // Cancelled: stay where we are (and put the combo box back).
                        UpdateStorageUi();
                        return;
                    }
                    if (choice == ContentDialogResult.Primary)
                    {
                        await MoveProjectsAsync(oldRoot, newRoot);
                    }
                }
            }

            settings.StorageProvider = provider;
            settings.LocalStoragePath = localStoragePath;
            settings.Save();
            UpdateStorageUi();

            if (MainWindow.Current != null)
            {
                await MainWindow.Current.PopulateProjectNavItemsAsync(suppressNavigation: true);
            }
        }

        /// <returns>Primary to move the projects, Secondary to leave them, None to cancel the change.</returns>
        private async Task<ContentDialogResult> AskToMoveProjectsAsync(int projectCount, string oldRoot, string newRoot)
        {
            var projects = projectCount == 1 ? "1 project" : $"{projectCount} projects";
            var dialog = new ContentDialog
            {
                Title = "Move your projects?",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = $"There are {projects} in the current save location:\n{oldRoot}\n\n" +
                           $"Move them to the new location?\n{newRoot}\n\n" +
                           "If you don't, they stay where they are, and won't be listed until you switch back.",
                },
                PrimaryButtonText = "Move projects",
                SecondaryButtonText = "Don't move",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
            };
            return await dialog.ShowAsync();
        }

        private async Task MoveProjectsAsync(string oldRoot, string newRoot)
        {
            StorageProviderCombo.IsEnabled = false;
            BrowseLocalFolderButton.IsEnabled = false;
            ResetLocalFolderButton.IsEnabled = false;
            SaveLocationStatusPanel.Visibility = Visibility.Visible;
            SaveLocationProgressRing.IsActive = true;
            SaveLocationProgressRing.Visibility = Visibility.Visible;
            SaveLocationStatusText.Text = "Moving projects...";

            ProjectMoveResult result;
            try
            {
                // Copying between drives can take a while, so keep it off the UI thread.
                result = await Task.Run(() => ProjectFolderMover.MoveAll(oldRoot, newRoot));
            }
            catch (Exception ex)
            {
                result = new ProjectMoveResult(0, new[] { ex.Message });
            }
            finally
            {
                // (Reset to default is re-enabled, or not, by UpdateStorageUi once the new location is saved.)
                StorageProviderCombo.IsEnabled = true;
                BrowseLocalFolderButton.IsEnabled = true;
                SaveLocationProgressRing.IsActive = false;
                SaveLocationProgressRing.Visibility = Visibility.Collapsed;
            }

            SaveLocationStatusText.Text = result.ProjectsMoved == 1
                ? "Moved 1 project to the new location."
                : $"Moved {result.ProjectsMoved} projects to the new location.";

            if (result.Problems.Count > 0)
            {
                var dialog = new ContentDialog
                {
                    Title = "Some things couldn't be moved",
                    Content = new ScrollViewer
                    {
                        Content = new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            Text = $"These are still in the old location ({oldRoot}):\n\n• " +
                                   string.Join("\n• ", result.Problems),
                        },
                    },
                    CloseButtonText = "OK",
                    XamlRoot = XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                await dialog.ShowAsync();
            }
        }

        #endregion

        private async void Link_Licence(object sender, RoutedEventArgs e)
        {
            await Launcher.LaunchUriAsync(new Uri("https://www.gnu.org/licenses/agpl-3.0.html"));
        }

        private async void Link_GitHub(object sender, RoutedEventArgs e)
        {
            await Launcher.LaunchUriAsync(new Uri("https://github.com/Rossmoore476/Sheet-Music-App"));
        }

        private async void Link_Feedback(object sender, RoutedEventArgs e)
        {
            await Launcher.LaunchUriAsync(new Uri("https://github.com/Rossmoore476/Sheet-Music-App/issues/new"));
        }
    }
}
