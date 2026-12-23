using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Sheet_Music_App.Models;

namespace Sheet_Music_App.Storage
{
    /// <param name="MissingPdfs">The PDFs that weren't in the project's folder, so were left out, each as
    /// "Piece title (file name.pdf)".</param>
    public sealed record ProjectExportResult(IReadOnlyList<string> MissingPdfs);

    /// <param name="Project">The project in the file, as exported (its old id, name and description).</param>
    /// <param name="PdfBytes">How much its PDFs take up once copied out.</param>
    public sealed record ProjectArchiveContents(Project Project, long PdfBytes);

    /// <summary>Something wrong with a project file, said for the user.</summary>
    public sealed class ProjectArchiveException : Exception
    {
        public ProjectArchiveException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// Project files (.smproj), for sharing a project or keeping a copy of it. Export project writes one, and Home's
    /// Import project adds the project in one as a new project. A project file is a zip of:
    /// <list type="bullet">
    /// <item>manifest.json: what the file is (<see cref="FormatName"/>) and which version of this layout it uses
    /// (<see cref="FormatVersion"/>);</item>
    /// <item>project.json: the project, as its folder's project.json has it, less what's only true on the PC it came from;</item>
    /// <item>pdfs/: its pieces' PDFs, named as in project.json;</item>
    /// <item>annotations/: what's drawn on them, as the project's folder has it (<see cref="AnnotationStore"/>): for each
    /// PDF with any, annotations/&lt;its id&gt;/ink/page-&lt;n&gt;.isf, and
    /// annotations.json (its text boxes).</item>
    /// </list>
    /// Anything else in the zip, and anything in the JSON this version doesn't know, is ignored, so later versions can add
    /// to the layout without older ones refusing their files. A change older versions couldn't read raises FormatVersion.
    /// </summary>
    public static class ProjectArchive
    {
        public const string FileExtension = ".smproj";
        public const string FileTypeName = "Sheet Music App project";

        private const string FormatName = "SheetMusicApp.Project";
        private const int FormatVersion = 1;

        private const string ManifestEntryName = "manifest.json";
        private const string ProjectEntryName = "project.json";
        private const string PdfsFolderName = "pdfs";

        // The JSON files are a few KB. One this big isn't really one, and reading it would take all the memory.
        private const long MaxJsonLength = 16 * 1024 * 1024;

        // As the project's own project.json is written.

        internal sealed class Manifest
        {
            public string Format { get; set; } = string.Empty;
            public int FormatVersion { get; set; }
            public DateTime Exported { get; set; }
        }

        /// <summary>The name Export project suggests for the file: the project's, made safe for a file name (without the
        /// extension, which the file picker adds).</summary>
        public static string SuggestedFileName(string projectName)
        {
            var name = LocalFolderStorage.MakeSafeFileName(projectName.Trim()).TrimEnd('.', ' ');
            return name.Length > 0 ? name : "Project";
        }

        #region Export

        /// <summary>
        /// Writes the project, with its pieces' PDFs from its folder, to a project file. A PDF that isn't in the folder
        /// is left out, its piece going without one, and listed in the result. The file is written in full under another
        /// name first, so a failed export never leaves half a file, or loses the file it was to replace.
        /// </summary>
        /// <param name="projectFolder">The folder with the project's project.json and pdfs folder.</param>
        public static Task<ProjectExportResult> ExportAsync(Project project, string projectFolder, string destinationPath)
        {
            // A copy taken now, as the project page can go on changing its project while the file is written.
            var copy = Clone(project);
            return Task.Run(() => Export(copy, projectFolder, destinationPath));
        }

        private static ProjectExportResult Export(Project project, string projectFolder, string destinationPath)
        {
            // Where it's saved (which has the user's name in it) and when it was last opened are only true on this PC.
            project.Storage = new StorageInfo();
            project.LastOpened = null;

            var pdfsFolder = Path.Combine(projectFolder, PdfsFolderName);
            var missing = new List<string>();
            var pdfFiles = new List<(string EntryName, string SourcePath)>();
            var entryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var piece in project.Pieces)
            {
                piece.Pdfs ??= new List<PdfDocument>();
                foreach (var pdf in piece.Pdfs.ToList())
                {
                    var fileName = Path.GetFileName(pdf.FileName ?? string.Empty);
                    var sourcePath = Path.Combine(pdfsFolder, fileName);
                    if (fileName.Length == 0 || !File.Exists(sourcePath))
                    {
                        piece.Pdfs.Remove(pdf);
                        missing.Add($"{DisplayTitle(piece)} ({pdf.FileName})");
                        continue;
                    }
                    pdf.FileName = fileName;
                    // (Each piece has its own copy, so no two have the same name. If two ever did, one copy does for both:
                    // importing gives each its own again.)
                    if (entryNames.Add(fileName)) pdfFiles.Add((PdfsFolderName + "/" + fileName, sourcePath));
                }
            }

            // The annotations of the PDFs going in (the ink of every page with any, and the text boxes).
            var annotationFiles = new List<(string EntryName, string SourcePath)>();
            foreach (var pdfId in project.Pieces.SelectMany(p => p.Pdfs).Select(p => p.Id).Distinct())
            {
                foreach (var page in AnnotationStore.InkPages(projectFolder, pdfId))
                {
                    annotationFiles.Add((InkEntryName(pdfId, page), AnnotationStore.InkFilePath(projectFolder, pdfId, page)));
                }
                var textFile = AnnotationStore.TextFilePath(projectFolder, pdfId);
                if (File.Exists(textFile)) annotationFiles.Add((TextEntryName(pdfId), textFile));
            }

            var tempPath = destinationPath + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    WriteJsonEntry(zip, ManifestEntryName,
                        new Manifest { Format = FormatName, FormatVersion = FormatVersion, Exported = DateTime.UtcNow },
                        AppJsonContext.Default.Manifest);
                    WriteJsonEntry(zip, ProjectEntryName, project, AppJsonContext.Default.Project);
                    foreach (var (entryName, sourcePath) in pdfFiles)
                    {
                        // PDFs are compressed already: compressing them again takes time and saves next to nothing.
                        zip.CreateEntryFromFile(sourcePath, entryName, CompressionLevel.NoCompression);
                    }
                    foreach (var (entryName, sourcePath) in annotationFiles)
                    {
                        // (A page's ink can't have gone since it was listed but, if it has, it's just left out.)
                        try
                        {
                            zip.CreateEntryFromFile(sourcePath, entryName, CompressionLevel.Optimal);
                        }
                        catch (FileNotFoundException)
                        {
                        }
                    }
                }
                File.Move(tempPath, destinationPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                // The file picker can leave an empty file where the project file was to go, which is no use to anyone.
                TryDeleteEmptyFile(destinationPath);
                throw;
            }

            return new ProjectExportResult(missing);
        }

        private static void WriteJsonEntry<T>(ZipArchive zip, string entryName, T value, JsonTypeInfo<T> typeInfo)
        {
            using var entryStream = zip.CreateEntry(entryName, CompressionLevel.Optimal).Open();
            JsonSerializer.Serialize(entryStream, value, typeInfo);
        }

        #endregion

        #region Import

        /// <summary>
        /// Reads and checks a project file: that it is one, that this version can read it, and that it has every PDF its
        /// project names. If not, throws a <see cref="ProjectArchiveException"/> saying what's wrong.
        /// </summary>
        public static Task<ProjectArchiveContents> ReadAsync(string path) => Task.Run(() =>
        {
            using var zip = OpenArchive(path);
            return Read(IndexEntries(zip));
        });

        /// <summary>
        /// Adds the project in a project file to <paramref name="storage"/> as a new project, with the name and
        /// description given. It gets a new id, so a project imported twice, or back onto the PC it came from, is a
        /// project of its own; its PDFs are copied into its folder; and it's dated now, not yet opened. Its project.json
        /// is written last: the app only lists folders with one, so if anything fails (the folder is then removed) or the
        /// app closes part way, there's never a half-imported project.
        /// </summary>
        public static Task<Project> ImportAsync(string path, string name, string description, LocalFolderStorage storage,
            AppSettings settings) => Task.Run(async () =>
        {
            using var zip = OpenArchive(path);
            var entries = IndexEntries(zip);
            // (Checked again: the file may have changed since it was chosen.)
            var contents = Read(entries);

            var project = contents.Project;
            project.Id = Guid.NewGuid();
            project.Name = name;
            project.Description = description;
            project.LastOpened = null;
            project.Storage = new StorageInfo { Provider = settings.StorageProvider, Path = settings.ProjectsRoot };

            // (Not saved yet, so this is the folder CreateProjectAsync will write its project.json to.)
            var folder = storage.GetProjectFolderPath(project);
            if (Directory.Exists(folder)) throw new IOException($"There's already a folder called “{Path.GetFileName(folder)}”.");
            var annotations = AnnotationEntries(entries, project);
            EnsureFreeSpace(folder, contents.PdfBytes + annotations.Sum(a => a.Entry.Length));

            try
            {
                var pdfsFolder = Path.Combine(folder, PdfsFolderName);
                Directory.CreateDirectory(pdfsFolder);
                var namesInUse = new List<string>();
                foreach (var pdf in project.Pieces.SelectMany(piece => piece.Pdfs))
                {
                    // Each piece gets its own copy, under a name of its own, as when PDFs are added.
                    var fileName = PdfFileNames.Unique(pdf.FileName, pdfsFolder, namesInUse);
                    namesInUse.Add(fileName);
                    ExtractPdf(entries[PdfEntryName(pdf.FileName)], Path.Combine(pdfsFolder, fileName));
                    pdf.FileName = fileName;
                }

                // The annotations, filed under the same PDF ids (which an import keeps). A page's ink that's damaged is
                // left out, rather than the whole project.
                foreach (var (pdfId, page, entry) in annotations)
                {
                    var target = page is int inkPage
                        ? AnnotationStore.InkFilePath(folder, pdfId, inkPage)
                        : AnnotationStore.TextFilePath(folder, pdfId);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    try
                    {
                        ExtractPdf(entry, target);
                    }
                    catch (ProjectArchiveException)
                    {
                        TryDeleteFile(target);
                    }
                }

                await storage.CreateProjectAsync(project);
            }
            catch
            {
                TryDeleteFolder(folder);
                throw;
            }
            return project;
        });

        private static ZipArchive OpenArchive(string path)
        {
            try
            {
                return ZipFile.OpenRead(path);
            }
            catch (InvalidDataException ex)
            {
                throw NotAProjectFile(ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ProjectArchiveException("The file couldn't be opened. " + ex.Message, ex);
            }
        }

        /// <summary>The zip's files by name, with either kind of slash (other zip tools may use "\"), ignoring case as
        /// Windows does.</summary>
        private static Dictionary<string, ZipArchiveEntry> IndexEntries(ZipArchive zip)
        {
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries) entries.TryAdd(entry.FullName.Replace('\\', '/'), entry);
            return entries;
        }

        private static string PdfEntryName(string fileName) => PdfsFolderName + "/" + fileName;

        private static string InkEntryName(Guid pdfId, int page) =>
            $"{AnnotationStore.FolderName}/{pdfId:D}/{AnnotationStore.InkFolderName}/{AnnotationStore.InkFileName(page)}";

        private static string TextEntryName(Guid pdfId) => $"{AnnotationStore.FolderName}/{pdfId:D}/{AnnotationFile.FileName}";

        /// <summary>
        /// The annotations in the zip for the project's PDFs: only entries named just as the export names them
        /// (annotations/&lt;id&gt;/ink/page-&lt;n&gt;.isf, for ink, and annotations/&lt;id&gt;/annotations.json, for text
        /// boxes, which has no page), for a PDF the project has and a page it could have, and no bigger than the app would
        /// write. Anything else under annotations/ is ignored.
        /// </summary>
        private static List<(Guid PdfId, int? Page, ZipArchiveEntry Entry)> AnnotationEntries(Dictionary<string, ZipArchiveEntry> entries, Project project)
        {
            var pdfIds = project.Pieces.SelectMany(p => p.Pdfs).Select(p => p.Id).ToHashSet();
            var found = new List<(Guid, int?, ZipArchiveEntry)>();
            var seen = new HashSet<(Guid, int)>();
            var seenText = new HashSet<Guid>();
            foreach (var (name, entry) in entries)
            {
                var parts = name.Split('/');
                if (parts.Length == 3 && string.Equals(parts[0], AnnotationStore.FolderName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(parts[2], AnnotationFile.FileName, StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParseExact(parts[1], "D", out var textPdfId) && pdfIds.Contains(textPdfId))
                {
                    if (entry.Length > 0 && entry.Length <= AnnotationFile.MaxLength && seenText.Add(textPdfId)) found.Add((textPdfId, null, entry));
                    continue;
                }
                if (parts.Length != 4 || !string.Equals(parts[0], AnnotationStore.FolderName, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(parts[2], AnnotationStore.InkFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Guid.TryParseExact(parts[1], "D", out var pdfId) || !pdfIds.Contains(pdfId)) continue;
                if (AnnotationStore.PageFromInkFileName(parts[3]) is not int page) continue;
                if (entry.Length <= 0 || entry.Length > AnnotationStore.MaxInkFileLength || !seen.Add((pdfId, page))) continue;
                found.Add((pdfId, page, entry));
            }
            return found;
        }

        private static ProjectArchiveContents Read(Dictionary<string, ZipArchiveEntry> entries)
        {
            var manifest = ReadJsonEntry(entries, ManifestEntryName, AppJsonContext.Default.Manifest);
            if (manifest == null || manifest.Format != FormatName || manifest.FormatVersion < 1) throw NotAProjectFile();
            if (manifest.FormatVersion > FormatVersion)
            {
                throw new ProjectArchiveException(
                    "This project was exported from a newer version of Sheet Music App. Update the app to import it.");
            }

            var project = ReadJsonEntry(entries, ProjectEntryName, AppJsonContext.Default.Project)
                ?? throw Damaged("Its project details are missing or can't be read.");

            // What the app expects to be there always is, even if the file left it out.
            project.Name ??= string.Empty;
            project.Description ??= string.Empty;
            project.Pieces ??= new List<Piece>();
            project.Pieces.RemoveAll(piece => piece == null);

            long pdfBytes = 0;
            foreach (var piece in project.Pieces)
            {
                piece.Title ??= string.Empty;
                piece.Composer ??= string.Empty;
                piece.Pdfs ??= new List<PdfDocument>();
                piece.Pdfs.RemoveAll(pdf => pdf == null);
                foreach (var pdf in piece.Pdfs)
                {
                    // Only ever a plain file name, never a path, which could lead outside the project's folder.
                    if (!IsPlainFileName(pdf.FileName)) throw Damaged("A piece's PDF has a name that isn't allowed.");
                    if (!entries.TryGetValue(PdfEntryName(pdf.FileName), out var entry)) throw Damaged($"It's missing “{pdf.FileName}”.");
                    pdfBytes += entry.Length;
                }
            }

            return new ProjectArchiveContents(project, pdfBytes);
        }

        /// <summary>A JSON file in the zip, or null if it isn't there or can't be read.</summary>
        private static T? ReadJsonEntry<T>(Dictionary<string, ZipArchiveEntry> entries, string name, JsonTypeInfo<T> typeInfo) where T : class
        {
            if (!entries.TryGetValue(name, out var entry) || entry.Length > MaxJsonLength) return null;
            try
            {
                using var stream = entry.Open();
                return JsonSerializer.Deserialize(stream, typeInfo);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException)
            {
                return null;
            }
        }

        private static bool IsPlainFileName(string? name) =>
            !string.IsNullOrWhiteSpace(name)
            && name == Path.GetFileName(name)
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            // (Windows drops a name's trailing dots and spaces, so it wouldn't be the name asked for; "." and ".." are folders.)
            && name == name.TrimEnd('.', ' ');

        /// <summary>
        /// Copies a PDF out of the zip, checking it against the size and checksum the zip has for it: the zip library
        /// doesn't, and without this a file damaged on its way here (a bad download, say) would import a broken PDF.
        /// </summary>
        private static void ExtractPdf(ZipArchiveEntry entry, string targetPath)
        {
            using var source = entry.Open();
            using var target = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long total = 0;
            var crc = Crc32.Start;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                // (Stopping at once if there's more than there should be, so a doctored file can't fill the disk.)
                if (total > entry.Length) throw Damaged($"“{entry.Name}” is damaged.");
                crc = Crc32.Update(crc, buffer.AsSpan(0, read));
                target.Write(buffer, 0, read);
            }
            if (total != entry.Length || Crc32.Finish(crc) != entry.Crc32) throw Damaged($"“{entry.Name}” is damaged.");
        }

        /// <summary>The CRC-32 checksum zip files keep for each file.</summary>
        private static class Crc32
        {
            public const uint Start = 0xFFFFFFFF;

            private static readonly uint[] Table = CreateTable();

            public static uint Update(uint crc, ReadOnlySpan<byte> bytes)
            {
                foreach (var b in bytes) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
                return crc;
            }

            public static uint Finish(uint crc) => ~crc;

            private static uint[] CreateTable()
            {
                var table = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    var c = i;
                    for (int bit = 0; bit < 8; bit++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                    table[i] = c;
                }
                return table;
            }
        }

        private static void EnsureFreeSpace(string folder, long bytesNeeded)
        {
            long free;
            try
            {
                free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
            }
            catch
            {
                // A network folder, say: there's no telling, so just try.
                return;
            }
            // (With some room to spare.)
            if (free < bytesNeeded + 10 * 1024 * 1024)
            {
                var megabytes = Math.Max(1, (int)Math.Ceiling(bytesNeeded / (1024.0 * 1024)));
                throw new ProjectArchiveException($"There isn't enough free space to import this project. It needs about {megabytes} MB.");
            }
        }

        private static ProjectArchiveException NotAProjectFile(Exception? inner = null) =>
            new("This file isn't a Sheet Music App project.", inner);

        private static ProjectArchiveException Damaged(string detail) =>
            new("This project file is damaged, so it can't be imported. " + detail);

        #endregion

        internal static Project Clone(Project project) =>
            JsonSerializer.Deserialize(JsonSerializer.Serialize(project, AppJsonContext.Default.Project), AppJsonContext.Default.Project)!;

        internal static string DisplayTitle(Piece piece) =>
            !string.IsNullOrWhiteSpace(piece.Title) ? piece.Title
            : !string.IsNullOrWhiteSpace(piece.Composer) ? piece.Composer
            : "Untitled piece";

        internal static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* Leave it. */ }
        }

        internal static void TryDeleteEmptyFile(string path)
        {
            try { if (File.Exists(path) && new FileInfo(path).Length == 0) File.Delete(path); } catch { /* Leave it. */ }
        }

        private static void TryDeleteFolder(string folder)
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch { /* Leave it. */ }
        }
    }
}
