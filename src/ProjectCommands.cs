using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sheet_Music_App.Storage;

namespace Sheet_Music_App
{
    /// <summary>
    /// Commands of a project's "..." menu that its page and Home both have: Show in folder and Delete project. (Export
    /// is <see cref="ProjectExporting"/>, Print <see cref="ProjectPrinting"/>.)
    /// </summary>
    internal static class ProjectCommands
    {
        /// <summary>Show in folder: opens the project's folder in File Explorer, or says why it can't.</summary>
        public static async Task ShowFolderAsync(FrameworkElement owner, string? projectFolder)
        {
            try
            {
                if (projectFolder == null || !Directory.Exists(projectFolder))
                {
                    throw new DirectoryNotFoundException("The project's folder couldn't be found.");
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{projectFolder}\""));
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(owner, "Couldn't open the folder", $"{projectFolder}\n\n{ex.Message}");
            }
        }

        /// <summary>
        /// Delete project: asks first, then deletes the project with its pieces and PDFs. Whether it was deleted (not if
        /// cancelled, or if it failed, which it says).
        /// </summary>
        public static async Task<bool> ConfirmAndDeleteAsync(FrameworkElement owner, LocalFolderStorage storage, Guid projectId,
            string projectName)
        {
            var dialog = Dialogs.Create(owner, "Delete project?",
                Dialogs.Text("Are you sure you want to delete the project '" + projectName + "'? Its pieces and PDFs will be deleted too. This cannot be undone."),
                "Delete", "Cancel", ContentDialogButton.Close);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

            try
            {
                await storage.DeleteProjectAsync(projectId);
                return true;
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync(owner, "Delete failed", "Failed to delete project: " + ex.Message);
                return false;
            }
        }
    }
}
