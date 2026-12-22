using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;

namespace Sheet_Music_App
{
    /// <summary>
    /// Commands of a project's "..." menu that its page and Home both have: Show in folder, Copyright details and Delete
    /// project. (Export is <see cref="ProjectExporting"/>, Print <see cref="ProjectPrinting"/>.)
    /// </summary>
    internal static class ProjectCommands
    {
        // Copyright details' choices, in its list's order.
        private static readonly (CopyrightLevel Level, string Text)[] CopyrightLevels =
        {
            (CopyrightLevel.NotSet, "Not set"),
            (CopyrightLevel.PublicDomain, "Public domain"),
            (CopyrightLevel.OpenlyLicensed, "Openly licensed"),
            (CopyrightLevel.Copyrighted, "Copyrighted"),
        };

        /// <summary>A copyright level as shown in the app ("Public domain"), or empty for Not set, which isn't shown.</summary>
        public static string CopyrightLevelText(CopyrightLevel level) =>
            level == CopyrightLevel.NotSet ? string.Empty : Array.Find(CopyrightLevels, c => c.Level == level).Text ?? string.Empty;

        /// <summary>
        /// Copyright details: the project's copyright level and description, to change. Puts what's saved into
        /// <paramref name="project"/>, and says whether anything changed (not if cancelled); saving it is the caller's.
        /// </summary>
        public static async Task<bool> EditCopyrightAsync(FrameworkElement owner, Project project)
        {
            var levelBox = new ComboBox
            {
                Header = "Copyright level",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            foreach (var (level, text) in CopyrightLevels)
            {
                levelBox.Items.Add(new ComboBoxItem { Content = text, Tag = level });
            }
            levelBox.SelectedIndex = Math.Max(0, Array.FindIndex(CopyrightLevels, c => c.Level == project.CopyrightLevel));

            // A paragraph or so: wraps, takes new lines, and scrolls once it's taller than the box.
            var descriptionBox = new TextBox
            {
                Header = "Copyright description",
                PlaceholderText = "Who holds the copyright, the license, or where the music came from",
                Text = project.CopyrightDescription ?? string.Empty,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 140,
                MaxLength = 2000,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(descriptionBox, ScrollBarVisibility.Auto);

            var content = new StackPanel { Spacing = 16, Width = Dialogs.ContentWidth, Children = { levelBox, descriptionBox } };
            var dialog = Dialogs.Create(owner, "Copyright details", content, "Save", "Cancel");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

            var newLevel = (levelBox.SelectedItem as ComboBoxItem)?.Tag is CopyrightLevel chosen ? chosen : CopyrightLevel.NotSet;
            var newDescription = descriptionBox.Text.Trim();
            if (newLevel == project.CopyrightLevel && newDescription == (project.CopyrightDescription ?? string.Empty)) return false;
            project.CopyrightLevel = newLevel;
            project.CopyrightDescription = newDescription;
            return true;
        }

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
                "Delete", "Cancel", ContentDialogButton.Close, destructiveButton: ContentDialogButton.Primary);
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
