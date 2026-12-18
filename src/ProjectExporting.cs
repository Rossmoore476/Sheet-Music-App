using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Sheet_Music_App
{
    /// <summary>
    /// Export project and Export PDF, from the project page's "..." menu and the open project's File > Export: asks where
    /// to save with File Explorer's save picker, saves there, then says where it went (and anything it had to leave out),
    /// offering to show it. One of each at a time.
    /// </summary>
    internal static class ProjectExporting
    {
        private static bool s_exportingProject;
        private static bool s_exportingPdf;

        /// <summary>A project is being exported (from asking where, to saying where it went).</summary>
        public static bool IsExportingProject => s_exportingProject;

        /// <summary>A PDF is being exported (from asking where, to saying where it went).</summary>
        public static bool IsExportingPdf => s_exportingPdf;

        /// <summary>
        /// Export project: the project, with its pieces' PDFs, as one project file (<see cref="ProjectArchive"/>) wherever
        /// the user chooses, to share it or keep a copy. Home's Import Project adds one back in.
        /// </summary>
        public static async Task ExportProjectAsync(FrameworkElement owner, LocalFolderStorage storage, Project project)
        {
            if (s_exportingProject) return;
            s_exportingProject = true;
            try
            {
                var destination = await PickSaveFileAsync(ProjectArchive.SuggestedFileName(project.Name),
                    ProjectArchive.FileExtension, ProjectArchive.FileTypeName, "ExportProject");
                if (destination == null) return;

                var projectFolder = await GetProjectFolderAsync(storage, project);
                if (projectFolder == null || !Directory.Exists(projectFolder))
                {
                    await Dialogs.ShowMessageAsync(owner, "Couldn't export the project", "The project's folder couldn't be found.");
                    return;
                }

                ProjectExportResult result;
                try
                {
                    result = await ProjectArchive.ExportAsync(project, projectFolder, destination);
                }
                catch (Exception ex)
                {
                    await Dialogs.ShowMessageAsync(owner, "Couldn't export the project", ex.Message);
                    return;
                }

                var text = $"Saved as {SavedFileName(destination)}.";
                if (result.MissingPdfs.Count > 0)
                {
                    text += "\n\nThese PDFs weren't in the project's folder, so their pieces were exported without them:\n"
                        + string.Join("\n", result.MissingPdfs.Select(pdf => "• " + pdf));
                }
                await ShowSavedAsync(owner, "Project exported", destination, text);
            }
            finally
            {
                s_exportingProject = false;
            }
        }

        /// <summary>
        /// Export PDF: the project as one PDF, as it's shown when opened (the pieces that aren't hidden, and of their PDFs
        /// the pages kept), saved where the user picks.
        /// </summary>
        public static async Task ExportPdfAsync(FrameworkElement owner, LocalFolderStorage storage, Project project)
        {
            if (s_exportingPdf) return;
            s_exportingPdf = true;
            try
            {
                var destination = await PickSaveFileAsync(ProjectArchive.SuggestedFileName(project.Name),
                    ProjectPdfExport.FileExtension, ProjectPdfExport.FileTypeName, "ExportPdf");
                if (destination == null) return;

                var projectFolder = await GetProjectFolderAsync(storage, project);
                if (projectFolder == null || !Directory.Exists(projectFolder))
                {
                    await Dialogs.ShowMessageAsync(owner, "Couldn't export the PDF", "The project's folder couldn't be found.");
                    return;
                }

                PdfExportResult result;
                try
                {
                    // With the annotations drawn into the pages (read off the UI thread: there may be many).
                    var annotations = await Task.Run(() => AnnotationPdfOverlay.LoadAsync(project, projectFolder));
                    result = await ProjectPdfExport.ExportAsync(project, projectFolder, destination, annotations.IsEmpty ? null : annotations);
                }
                catch (Exception ex)
                {
                    await Dialogs.ShowMessageAsync(owner, "Couldn't export the PDF", ex.Message);
                    return;
                }

                var text = $"Saved as {SavedFileName(destination)}.";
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
                await ShowSavedAsync(owner, "PDF exported", destination, text);
            }
            finally
            {
                s_exportingPdf = false;
            }
        }

        /// <summary>The project's folder, or null if it can't be found.</summary>
        private static async Task<string?> GetProjectFolderAsync(LocalFolderStorage storage, Project project)
        {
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

        /// <summary>A saved file's name for a message: in quotes if it has spaces, so where it starts and ends is clear.</summary>
        private static string SavedFileName(string path)
        {
            var name = Path.GetFileName(path);
            return name.Contains(' ') ? $"'{name}'" : name;
        }

        /// <summary>Says a file was saved, offering to show it in File Explorer.</summary>
        private static async Task ShowSavedAsync(FrameworkElement owner, string title, string path, string text)
        {
            var dialog = Dialogs.Create(owner, title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                "Show in folder", "OK", ContentDialogButton.Close);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            try
            {
                // File Explorer, with the file selected.
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(owner, "Couldn't open the folder", $"{Path.GetDirectoryName(path)}\n\n{ex.Message}");
            }
        }

        /// <summary>
        /// Asks where to save a file, with File Explorer's save picker: its path, or null if cancelled. It suggests the
        /// project's name, and starts in Downloads, then wherever the last file with this settings identifier was saved.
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
    }
}
