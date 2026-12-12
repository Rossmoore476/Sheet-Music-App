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

        // The chosen project file, once it's been read and found fine, and what it holds ("5 pieces").
        private string? _path;
        private string? _summary;

        // The names of the projects there already are, to say when the title is one of them.
        private HashSet<string> _existingNames = new(StringComparer.CurrentCultureIgnoreCase);

        private bool _importing;

        /// <summary>The project added, once it has been.</summary>
        public Project? ImportedProject { get; private set; }

        /// <param name="owner">The page it's shown over, whose window and theme it takes.</param>
        public ImportProjectDialog(FrameworkElement owner)
        {
            InitializeComponent();
            Dialogs.Prepare(this, owner);
            _ = LoadExistingNamesAsync();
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
            if (contents == null)
            {
                _summary = null;
                ShowStatus(error ?? string.Empty, isError: true);
                TitleBox.Text = DescriptionBox.Text = string.Empty;
            }
            else
            {
                _summary = PieceCountText(contents.Project.Pieces.Count);
                ShowStatus(_summary, isError: false);
                // A new file's name and description, even over ones changed for the file chosen before.
                TitleBox.Text = contents.Project.Name.Trim();
                DescriptionBox.Text = contents.Project.Description.Trim();
            }
            TitleBox.IsEnabled = DescriptionBox.IsEnabled = _path != null;
            UpdateNameInUse();
            UpdateImportButton();
        }

        private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateNameInUse();
            UpdateImportButton();
        }

        /// <summary>A note, not a stop: two projects can have the same name (each has its own id and folder).</summary>
        private void UpdateNameInUse() =>
            NameInUseText.Visibility = _path != null && _existingNames.Contains(TitleBox.Text.Trim())
                ? Visibility.Visible
                : Visibility.Collapsed;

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
            if (error != null) ShowStatus(error, isError: true);
            deferral.Complete();
        }

        // Cancel (or Escape) waits for an import under way: it can't be stopped part way.
        private void ImportProjectDialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
        {
            if (_importing) args.Cancel = true;
        }

        /// <summary>
        /// "Importing…" in the line under the file while importing; afterwards the file's summary again (the caller
        /// shows what stopped the import, if something did, in its place).
        /// </summary>
        private void SetImporting(bool importing)
        {
            _importing = importing;
            ImportingRing.IsActive = importing;
            if (importing)
            {
                StatusText.Visibility = ErrorText.Visibility = Visibility.Collapsed;
                ImportingPanel.Visibility = Visibility.Visible;
            }
            else
            {
                ShowStatus(_summary ?? string.Empty, isError: false);
            }
            ChooseProjectButton.IsEnabled = !importing;
            TitleBox.IsEnabled = DescriptionBox.IsEnabled = !importing && _path != null;
            UpdateImportButton();
        }

        /// <summary>
        /// The line under the file: the chosen file's summary, or in red what's wrong with it or what stopped the import.
        /// It has two lines' room; anything longer is cut short, with all of it in a tooltip.
        /// </summary>
        private void ShowStatus(string text, bool isError)
        {
            ImportingPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = isError ? string.Empty : text;
            StatusText.Visibility = isError ? Visibility.Collapsed : Visibility.Visible;
            ErrorText.Text = isError ? text : string.Empty;
            ErrorText.Visibility = isError ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(ErrorText, isError ? text : null);
        }

        private static string PieceCountText(int count) =>
            count == 0 ? "No pieces" : count == 1 ? "1 piece" : $"{count} pieces";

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
