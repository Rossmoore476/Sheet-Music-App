using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Sheet_Music_App.Models;

namespace Sheet_Music_App.Storage
{
    /// <param name="ProjectsMoved">How many project folders (ones with a project.json) were moved.</param>
    /// <param name="Problems">One line per thing that couldn't be moved, saying why.</param>
    public sealed record ProjectMoveResult(int ProjectsMoved, IReadOnlyList<string> Problems);

    /// <summary>Moves the projects from one save location to another.</summary>
    public static class ProjectFolderMover
    {
        // Windows' "not the same device" error: a move that has to copy between drives.
        private const int ErrorNotSameDevice = unchecked((int)0x80070011);

        /// <summary>
        /// Moves everything in <paramref name="oldRoot"/>\Projects into <paramref name="newRoot"/>\Projects,
        /// one folder at a time. Everything goes, not only folders with a project.json, so a project's
        /// files are never left behind. Anything whose name is already taken in the new location is left
        /// where it is and reported, as is anything that fails; the rest still moves. Runs on the calling
        /// thread, and can take a while between drives, so call it off the UI thread.
        /// </summary>
        public static ProjectMoveResult MoveAll(string oldRoot, string newRoot)
        {
            var source = Path.Combine(oldRoot, LocalFolderStorage.ProjectsFolderName);
            var destination = Path.Combine(newRoot, LocalFolderStorage.ProjectsFolderName);
            var problems = new List<string>();
            var moved = 0;

            if (!Directory.Exists(source)) return new ProjectMoveResult(0, problems);
            Directory.CreateDirectory(destination);

            foreach (var entry in Directory.EnumerateFileSystemEntries(source).ToList())
            {
                var target = Path.Combine(destination, Path.GetFileName(entry));
                var isFolder = Directory.Exists(entry);
                var isProject = isFolder && File.Exists(Path.Combine(entry, LocalFolderStorage.ProjectFileName));
                var label = isProject ? GetProjectName(entry) : Path.GetFileName(entry);

                if (Directory.Exists(target) || File.Exists(target))
                {
                    problems.Add($"{label}: the new location already has a folder with the same name.");
                    continue;
                }

                try
                {
                    if (isFolder)
                    {
                        MoveFolder(entry, target);
                    }
                    else
                    {
                        // File.Move copies between drives by itself.
                        File.Move(entry, target);
                    }
                    if (isProject) moved++;
                }
                catch (Exception ex)
                {
                    problems.Add($"{label}: {ex.Message}");
                }
            }

            return new ProjectMoveResult(moved, problems);
        }

        private static void MoveFolder(string source, string target)
        {
            var sameDrive = string.Equals(
                Path.GetPathRoot(Path.GetFullPath(source)),
                Path.GetPathRoot(Path.GetFullPath(target)),
                StringComparison.OrdinalIgnoreCase);

            if (sameDrive)
            {
                try
                {
                    // A rename: instant, and nothing is copied.
                    Directory.Move(source, target);
                    return;
                }
                catch (IOException ex) when (ex.HResult == ErrorNotSameDevice)
                {
                    // Same drive letter but really another volume (e.g. a mounted folder): copy instead.
                }
            }

            // Directory.Move can't cross drives: copy everything, and only then remove the original.
            try
            {
                CopyFolder(source, target);
            }
            catch
            {
                TryDeleteFolder(target);
                throw;
            }

            try
            {
                Directory.Delete(source, recursive: true);
            }
            catch (Exception ex)
            {
                throw new IOException($"it was copied to the new location, but its old folder couldn't be removed ({ex.Message}).", ex);
            }
        }

        private static void CopyFolder(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
            foreach (var folder in Directory.GetDirectories(source))
            {
                CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
            }
        }

        private static void TryDeleteFolder(string folder)
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch
            {
                // Leave the partial copy; the original is untouched.
            }
        }

        private static string GetProjectName(string projectFolder)
        {
            try
            {
                var json = File.ReadAllText(Path.Combine(projectFolder, LocalFolderStorage.ProjectFileName));
                var name = JsonSerializer.Deserialize(json, AppJsonContext.Default.Project)?.Name;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch
            {
                // Fall back to the folder name.
            }
            return Path.GetFileName(projectFolder);
        }
    }
}
