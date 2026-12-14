using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Sheet_Music_App
{
    /// <summary>
    /// Import Project: adds the project in a project file (.smproj, see <see cref="ProjectArchive"/>) as a new project,
    /// under the name and description filled in from the file, which the user can change first. After ShowAsync,
    /// <see cref="ImportedProject"/> is the project added, or null if none was.
    /// </summary>
    public sealed partial class ImportProjectDialog : ContentDialog
    {
        private readonly LocalFolderStorage _storage = AppSettings.Current.CreateProjectStorage();

        // The chosen project file, once it's been read and found fine.
        private string? _path;

        // The names of the projects there already are, to say when the title is one of them.
        private HashSet<string> _existingNames = new(StringComparer.CurrentCultureIgnoreCase);

        private bool _importing;

        /// <summary>The project added, once it has been.</summary>
        public Project? ImportedProject { get; private set; }

        /// <param name="owner">The page it's shown over, whose window and theme it takes.</param>
        /// <param name="path">A project file to start with, as if chosen with Choose project (one opened from File
        /// Explorer); null to start with none.</param>
        public ImportProjectDialog(FrameworkElement owner, string? path = null)
        {
            InitializeComponent();
            ContentPanel.Width = Dialogs.ContentWidth;
            Dialogs.Prepare(this, owner);
            _ = LoadExistingNamesAsync();
            if (path != null) _ = ChooseFileAsync(path);
        }

        /// <summary>
        /// Import project, for Home's button and for project files opened from File Explorer: the dialog over
        /// <paramref name="owner"/>, starting with <paramref name="path"/> if given. If a project is added, it's listed in
        /// the navigation pane and its page opened in <paramref name="frame"/>. True if one was.
        /// </summary>
        public static async Task<bool> ImportAndOpenAsync(FrameworkElement owner, Frame? frame, string? path = null)
        {
            var dialog = new ImportProjectDialog(owner, path);
            await dialog.ShowAsync();
            if (dialog.ImportedProject is not Project project) return false;

            // List it in the navigation pane first, so its page's item there is selected.
            if (MainWindow.Current != null) await MainWindow.Current.PopulateProjectNavItemsAsync(suppressNavigation: true);
            frame?.Navigate(typeof(ProjectDetailsPage), project.Id.ToString());
            return true;
        }

        private async Task LoadExistingNamesAsync()
        {
            try
            {
                // (Reading every project.json: off the UI thread.)
                var summaries = await Task.Run(() => _storage.ListProjectsAsync());
                _existingNames = new HashSet<string>(summaries.Select(s => s.Name.Trim()), StringComparer.CurrentCultureIgnoreCase);
                UpdateNameInUse();
            }
            catch (Exception ex)
            {
                // Then it just won't say.
                System.Diagnostics.Debug.WriteLine("Couldn't list the projects: " + ex);
            }
        }

        /// <summary>Choose project: asks for a project file, then <see cref="ChooseFileAsync"/>.</summary>
        private async void ChooseProjectButton_Click(object sender, RoutedEventArgs e)
        {
            if (await PickProjectFileAsync() is string path) await ChooseFileAsync(path);
        }

        /// <summary>Checks a project file and, if it's fine, fills in its name and description; if not, says why.</summary>
        private async Task ChooseFileAsync(string path)
        {
            ProjectArchiveContents? contents = null;
            string? error = null;
            ChooseProjectButton.IsEnabled = false;
            NameInUseTip.IsOpen = false;
            try
            {
                contents = await ProjectArchive.ReadAsync(path);
            }
            catch (ProjectArchiveException ex)
            {
                error = ex.Message;
            }
            catch (Exception ex)
            {
                error = "The file couldn't be read. " + ex.Message;
            }
            finally
            {
                ChooseProjectButton.IsEnabled = true;
            }

            FileNameText.Text = Path.GetFileName(path);
            ChooseProjectText.Text = "Change project";
            AutomationProperties.SetName(ChooseProjectButton, "Change project");

            _path = contents == null ? null : path;
            // A new file's name and description, even over ones changed for the file chosen before.
            TitleBox.Text = contents?.Project.Name.Trim() ?? string.Empty;
            DescriptionBox.Text = contents?.Project.Description.Trim() ?? string.Empty;
            TitleBox.IsEnabled = DescriptionBox.IsEnabled = _path != null;
            UpdateNameInUse();
            UpdateImportButton();
            ShowError(contents == null ? error ?? "The file couldn't be read." : null);
        }

        private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateNameInUse();
            UpdateImportButton();
        }

        /// <summary>A note, not a stop: two projects can have the same name (each has its own id and folder).</summary>
        private void UpdateNameInUse()
        {
            bool inUse = _path != null && _existingNames.Contains(TitleBox.Text.Trim());
            NameInUsePanel.Visibility = inUse ? Visibility.Visible : Visibility.Collapsed;
            if (!inUse) NameInUseTip.IsOpen = false;
        }

        private void NameInUseInfoButton_Click(object sender, RoutedEventArgs e) => NameInUseTip.IsOpen = true;

        /// <summary>Import needs a project file that's fine, and a name (a project always has one).</summary>
        private void UpdateImportButton() =>
            IsPrimaryButtonEnabled = _path != null && TitleBox.Text.Trim().Length > 0 && !_importing;

        /// <summary>
        /// Import: adds the project, keeping the dialog open until it's in. If it can't be, the dialog stays open with
        /// what went wrong, and everything typed, to try again or cancel.
        /// </summary>
        private async void ImportProjectDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            var name = TitleBox.Text.Trim();
            if (_path == null || name.Length == 0 || _importing)
            {
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            SetImporting(true);
            string? error = null;
            try
            {
                ImportedProject = await ProjectArchive.ImportAsync(_path, name, DescriptionBox.Text.Trim(), _storage, AppSettings.Current);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                error = ex is ProjectArchiveException ? ex.Message : "Couldn't import the project. " + ex.Message;
            }
            SetImporting(false);
            ShowError(error);
            deferral.Complete();
        }

        // Cancel (or Escape) waits for an import under way: it can't be stopped part way.
        private void ImportProjectDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
        {
            if (_importing) args.Cancel = true;
        }

        /// <summary>"Importing…" in the line under the file while importing, in place of any message there.</summary>
        private void SetImporting(bool importing)
        {
            _importing = importing;
            ImportingRing.IsActive = importing;
            if (importing)
            {
                ShowError(null);
                NameInUseTip.IsOpen = false;
            }
            ImportingPanel.Visibility = importing ? Visibility.Visible : Visibility.Collapsed;
            ChooseProjectButton.IsEnabled = !importing;
            TitleBox.IsEnabled = DescriptionBox.IsEnabled = !importing && _path != null;
            UpdateImportButton();
        }

        /// <summary>
        /// The line under the file: in red, what's wrong with the file or what stopped the import, or nothing (null). All
        /// of it, wrapped: a message longer than the line's room makes the dialog that much taller.
        /// </summary>
        private void ShowError(string? text)
        {
            ErrorText.Text = text ?? string.Empty;
            ErrorText.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>
        /// Asks for a project file with File Explorer's file picker: its path, or null if none was chosen. It starts in
        /// Downloads, where shared files usually land, then wherever a project was last imported from.
        /// </summary>
        private static async Task<string?> PickProjectFileAsync()
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                // Remembers its own last folder, apart from the other pickers'.
                SettingsIdentifier = "ImportProject",
            };
            picker.FileTypeFilter.Add(ProjectArchive.FileExtension);
            // A desktop app's picker needs its window.
            if (App.AppWindow != null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.AppWindow));
            }
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
    }
}
