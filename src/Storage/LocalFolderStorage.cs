using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sheet_Music_App.Models;

namespace Sheet_Music_App.Storage
{
    public class LocalFolderStorage : IProjectStorage
    {
        private string _rootPath;
        internal const string ProjectsFolderName = "Projects";
        internal const string ProjectFileName = "project.json";

        /// <param name="rootPath">The save location; null for the default local one. Pages should use
        /// <see cref="AppSettings.CreateProjectStorage"/>, which passes the location the user chose.</param>
        public LocalFolderStorage(string? rootPath = null)
        {
            _rootPath = rootPath ?? AppSettings.DefaultLocalRoot;
            EnsureRoot();
        }

        /// <summary>
        /// The folder a project's files live in: the one holding its project.json, found by Id. Folders are
        /// named "&lt;id&gt;-&lt;name&gt;" with the name the project had when it was created, and keep that name
        /// after a rename, so the folder can't be worked out from the current name. Only a project that
        /// hasn't been saved yet gets a folder named from its current name.
        /// </summary>
        public string GetProjectFolderPath(Project project) =>
            FindProjectDirectory(project.Id)
            ?? Path.Combine(_rootPath, ProjectsFolderName, MakeSafeProjectFolderName(project));

        public Task SetRootPathAsync(string rootPath, CancellationToken ct = default)
        {
            _rootPath = rootPath ?? throw new ArgumentNullException(nameof(rootPath));
            EnsureRoot();
            return Task.CompletedTask;
        }

        public async Task<Project> CreateProjectAsync(Project model, CancellationToken ct = default)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));

            string projectFolder = Path.Combine(_rootPath, ProjectsFolderName, MakeSafeProjectFolderName(model));
            Directory.CreateDirectory(projectFolder);

            string projectFile = Path.Combine(projectFolder, ProjectFileName);
            model.Created = DateTime.UtcNow;
            model.LastModified = DateTime.UtcNow;

            await WriteJsonAtomicAsync(projectFile, model, ct).ConfigureAwait(false);
            return model;
        }

        public async Task DeleteProjectAsync(Guid projectId, CancellationToken ct = default)
        {
            var dir = FindProjectDirectory(projectId);
            if (dir == null) return;

            // Stray folders of the project's files go too (see MergeStrayFolders).
            foreach (var stray in GetStrayFolders(projectId, dir))
            {
                Directory.Delete(stray, true);
            }
            Directory.Delete(dir, true);
            await Task.CompletedTask;
        }

        public async Task<Project?> LoadProjectAsync(Guid projectId, CancellationToken ct = default)
        {
            var dir = FindProjectDirectory(projectId);
            if (dir == null) return null;

            MergeStrayFolders(projectId, dir);

            var projectFile = Path.Combine(dir, ProjectFileName);
            if (!File.Exists(projectFile)) return null;

            using var fs = File.OpenRead(projectFile);
            var project = await JsonSerializer.DeserializeAsync(fs, AppJsonContext.Default.Project, ct).ConfigureAwait(false);
            return project;
        }

        public async Task<IEnumerable<ProjectSummary>> ListProjectsAsync(CancellationToken ct = default)
        {
            return (await LoadAllProjectsAsync(ct).ConfigureAwait(false)).Select(p => new ProjectSummary
            {
                Id = p.Project.Id,
                Name = p.Project.Name,
                LastModified = p.Project.LastModified,
                LastOpened = p.Project.LastOpened,
                Provider = p.Project.Storage?.Provider ?? "Local",
                Location = p.Folder
            });
        }

        /// <summary>Every project, each with its folder. (One whose project.json can't be read is left out.)</summary>
        public async Task<List<(Project Project, string Folder)>> LoadAllProjectsAsync(CancellationToken ct = default)
        {
            var result = new List<(Project, string)>();
            var projectsRoot = Path.Combine(_rootPath, ProjectsFolderName);
            if (!Directory.Exists(projectsRoot)) return result;

            foreach (var dir in Directory.GetDirectories(projectsRoot))
            {
                var projectFile = Path.Combine(dir, ProjectFileName);
                if (!File.Exists(projectFile)) continue;

                try
                {
                    using var fs = File.OpenRead(projectFile);
                    var proj = await JsonSerializer.DeserializeAsync(fs, AppJsonContext.Default.Project, ct).ConfigureAwait(false);
                    if (proj != null) result.Add((proj, dir));
                }
                catch
                {
                    // ignore malformed project files
                }
            }

            return result;
        }

        public StorageProviderInfo GetProviderInfo()
        {
            return new StorageProviderInfo { ProviderName = "LocalFolder", RootPath = _rootPath };
        }

        public Task SaveProjectAsync(Project model, CancellationToken ct = default) => SaveProjectAsync(model, changed: true, ct);

        /// <summary>
        /// Saves when the project was opened, which isn't a change to it: when it was last modified stays as it was (the
        /// open project's "last saved" goes by it).
        /// </summary>
        public Task SaveOpenedAsync(Project model, CancellationToken ct = default) => SaveProjectAsync(model, changed: false, ct);

        private async Task SaveProjectAsync(Project model, bool changed, CancellationToken ct)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));
            var dir = FindProjectDirectory(model.Id);
            if (dir == null)
            {
                // create new
                await CreateProjectAsync(model, ct).ConfigureAwait(false);
                return;
            }

            var projectFile = Path.Combine(dir, ProjectFileName);
            if (changed) model.LastModified = DateTime.UtcNow;
            await WriteJsonAtomicAsync(projectFile, model, ct).ConfigureAwait(false);
        }

        private void EnsureRoot()
        {
            var projectsRoot = Path.Combine(_rootPath, ProjectsFolderName);
            Directory.CreateDirectory(projectsRoot);
        }

        private static string MakeSafeProjectFolderName(Project project)
        {
            var safe = string.IsNullOrWhiteSpace(project.Name) ? project.Id.ToString() : project.Name;
            return MakeSafeFileName(project.Id.ToString() + "-" + safe);
        }

        /// <summary>The name with each character Windows doesn't allow in a file name replaced by "_".</summary>
        internal static string MakeSafeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }

            return name;
        }

        /// <summary>The folder holding the project.json for this project, or null if there isn't one.</summary>
        private string? FindProjectDirectory(Guid projectId)
        {
            var projectsRoot = Path.Combine(_rootPath, ProjectsFolderName);
            if (!Directory.Exists(projectsRoot)) return null;

            // Folders are named "<id>-<name>", so look in those first; then the rest, in case one
            // was renamed by hand.
            var likely = Directory.GetDirectories(projectsRoot, projectId + "-*");
            var dirs = likely.Concat(Directory.GetDirectories(projectsRoot).Except(likely, StringComparer.OrdinalIgnoreCase));
            foreach (var dir in dirs)
            {
                var projectFile = Path.Combine(dir, ProjectFileName);
                if (!File.Exists(projectFile)) continue;
                try
                {
                    using var fs = File.OpenRead(projectFile);
                    var proj = JsonSerializer.Deserialize(fs, AppJsonContext.Default.Project);
                    if (proj != null && proj.Id == projectId) return dir;
                }
                catch
                {
                    // ignore
                }
            }

            return null;
        }

        /// <summary>
        /// Other folders named for this project ("&lt;id&gt;-...") that have no project.json: where earlier
        /// versions put files added after the project was renamed (they made a new folder from the new name).
        /// </summary>
        private IEnumerable<string> GetStrayFolders(Guid projectId, string projectDir)
        {
            var projectsRoot = Path.Combine(_rootPath, ProjectsFolderName);
            return Directory.GetDirectories(projectsRoot, projectId + "-*")
                .Where(dir => !AppSettings.IsSameFolder(dir, projectDir)
                              && !File.Exists(Path.Combine(dir, ProjectFileName)));
        }

        /// <summary>
        /// Puts a project split across folders by an earlier version back together, by moving the files
        /// in its stray folders into its real one. A file the real folder lacks is moved in; an identical
        /// copy of one it has is dropped; a different file with the same name is left where it is, so
        /// nothing is lost. Emptied stray folders are removed. Safe to run every time a project is opened.
        /// </summary>
        private void MergeStrayFolders(Guid projectId, string projectDir)
        {
            foreach (var stray in GetStrayFolders(projectId, projectDir).ToList())
            {
                try
                {
                    foreach (var file in Directory.GetFiles(stray, "*", SearchOption.AllDirectories))
                    {
                        var target = Path.Combine(projectDir, Path.GetRelativePath(stray, file));
                        if (!File.Exists(target))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            File.Move(file, target);
                        }
                        else if (FilesAreIdentical(file, target))
                        {
                            File.Delete(file);
                        }
                    }
                    DeleteEmptyFolders(stray);
                }
                catch (Exception ex)
                {
                    // Try again the next time the project is opened.
                    System.Diagnostics.Debug.WriteLine($"Couldn't merge {stray} into {projectDir}: {ex}");
                }
            }
        }

        private static bool FilesAreIdentical(string a, string b)
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;

            using var streamA = File.OpenRead(a);
            using var streamB = File.OpenRead(b);
            var bufferA = new byte[81920];
            var bufferB = new byte[81920];
            int read;
            while ((read = streamA.Read(bufferA, 0, bufferA.Length)) > 0)
            {
                streamB.ReadExactly(bufferB, 0, read);
                if (!bufferA.AsSpan(0, read).SequenceEqual(bufferB.AsSpan(0, read))) return false;
            }
            return true;
        }

        /// <summary>Removes the empty folders inside <paramref name="folder"/>, then the folder itself if it's empty.</summary>
        private static void DeleteEmptyFolders(string folder)
        {
            foreach (var child in Directory.GetDirectories(folder))
            {
                DeleteEmptyFolders(child);
            }
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }

        private static async Task WriteJsonAtomicAsync(string filePath, Project value, CancellationToken ct = default)
        {
            var temp = Path.Combine(Path.GetDirectoryName(filePath) ?? Path.GetTempPath(), Path.GetFileName(filePath) + ".tmp");
            using (var fs = File.Create(temp))
            {
                await JsonSerializer.SerializeAsync(fs, value, AppJsonContext.Default.Project, ct).ConfigureAwait(false);
            }

            // Replace existing file atomically
            File.Move(temp, filePath, true);
        }
    }
}
