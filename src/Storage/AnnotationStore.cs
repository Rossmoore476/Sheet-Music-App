using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Sheet_Music_App.Ink;
using Windows.Storage.Streams;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// The open project's annotations, as they're saved in its folder. Beside project.json, not in it (Home reads every
    /// project.json to list the projects, so that stays small), filed by each PDF's id and page:
    /// <code>
    /// annotations/
    ///   &lt;pdf id&gt;/
    ///     ink/
    ///       page-0.isf     the ink on the PDF's first page, in Windows' Ink Serialized Format
    ///     annotations.json the text boxes on all the PDF's pages (AnnotationFile)
    /// </code>
    /// A page with no ink has no file, nor has a PDF with no text boxes. Pages are counted from the start of the whole PDF, never from the start of the
    /// range shown, so hiding a piece or trimming its pages hides its annotations without losing them.
    /// </summary>
    /// <remarks>
    /// With AutoSave on (<see cref="AppSettings.AutoSave"/>), changes are saved by themselves, a moment after the last one
    /// (<see cref="SaveDelay"/>). With it off they wait for <see cref="FlushAsync"/>: the user saving. Each file is written whole under another name first, then moved into place, so a crash never leaves
    /// half a file. A file that can't be read is left as it is (the page shows no ink) unless the page is drawn on.
    /// </remarks>
    public sealed class AnnotationStore
    {
        public const string FolderName = "annotations";
        internal const string InkFolderName = "ink";
        private const string InkFilePrefix = "page-";
        public const string InkFileExtension = ".isf";

        // ISF for a page is a few KB; one this big isn't really ink, and loading it would take all the memory.
        internal const long MaxInkFileLength = 32 * 1024 * 1024;

        public static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

        private readonly string _projectFolder;
        private readonly Dictionary<(Guid PdfId, int Page), PageInk> _pages = new();
        private readonly HashSet<PageInk> _unsaved = new();
        // The text boxes, by page; each PDF's file as it was read (for what's in it that this version doesn't know); the
        // PDFs whose text isn't saved yet; and those whose file couldn't be read, which is set aside, not saved over.
        private readonly Dictionary<(Guid PdfId, int Page), PageText> _texts = new();
        private readonly Dictionary<Guid, AnnotationFile> _files = new();
        private readonly HashSet<Guid> _unsavedTexts = new();
        private readonly HashSet<Guid> _unreadable = new();
        private readonly SemaphoreSlim _saving = new(1, 1);
        private readonly DispatcherQueueTimer? _timer;

        public AnnotationStore(string projectFolder)
        {
            _projectFolder = projectFolder;
            var queue = DispatcherQueue.GetForCurrentThread();
            if (queue != null)
            {
                _timer = queue.CreateTimer();
                _timer.Interval = SaveDelay;
                _timer.IsRepeating = false;
                _timer.Tick += (_, _) => _ = FlushAsync();
            }
        }

        public string ProjectFolder => _projectFolder;

        /// <summary>Annotations were saved (so the project counts as changed).</summary>
        public event EventHandler? Saved;

        /// <summary>Why the last save failed (for the user), or null if it didn't.</summary>
        public string? SaveError { get; private set; }

        // A save is being written.
        private bool _writing;

        /// <summary>Whether there are changes not saved yet (or still being written).</summary>
        public bool HasUnsavedChanges => _unsaved.Count > 0 || _unsavedTexts.Count > 0 || _writing;

        /// <summary>
        /// <see cref="HasUnsavedChanges"/> may have changed: a change is waiting to be saved, or a save has finished (or
        /// failed). For showing whether everything's saved.
        /// </summary>
        public event EventHandler? UnsavedChanged;

        #region Where things are

        public static string PdfFolder(string projectFolder, Guid pdfId) =>
            Path.Combine(projectFolder, FolderName, pdfId.ToString("D"));

        public static string InkFolder(string projectFolder, Guid pdfId) =>
            Path.Combine(PdfFolder(projectFolder, pdfId), InkFolderName);

        /// <summary>The file with the text boxes of all a PDF's pages.</summary>
        public static string TextFilePath(string projectFolder, Guid pdfId) =>
            Path.Combine(PdfFolder(projectFolder, pdfId), AnnotationFile.FileName);

        public static string InkFilePath(string projectFolder, Guid pdfId, int pageIndex) =>
            Path.Combine(InkFolder(projectFolder, pdfId), InkFileName(pageIndex));

        public static string InkFileName(int pageIndex) => InkFilePrefix + pageIndex + InkFileExtension;

        /// <summary>The page an ink file is for, from its name ("page-3.isf" is 3), or null if it isn't one.</summary>
        public static int? PageFromInkFileName(string fileName)
        {
            var match = Regex.Match(fileName, @"^page-(\d{1,6})\.isf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return match.Success && int.TryParse(match.Groups[1].Value, out var page) ? page : null;
        }

        #endregion

        #region Loading

        /// <summary>
        /// Reads the ink and text boxes for every page of these PDFs that has any. (They're small: a whole project's load at
        /// once.)
        /// </summary>
        public async Task LoadAsync(IEnumerable<Guid> pdfIds)
        {
            foreach (var pdfId in pdfIds.Distinct())
            {
                LoadText(pdfId);
                var folder = InkFolder(_projectFolder, pdfId);
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.GetFiles(folder, "*" + InkFileExtension))
                {
                    if (PageFromInkFileName(Path.GetFileName(file)) is not int page || _pages.ContainsKey((pdfId, page))) continue;
                    var container = await ReadInkFileAsync(file);
                    var ink = new PageInk(pdfId, page, container ?? new InkStrokeContainer());
                    Track(ink);
                }
            }
        }

        private void LoadText(Guid pdfId)
        {
            // (Read once: after that, what's open is ahead of what's on disk.)
            if (_files.ContainsKey(pdfId)) return;
            var path = TextFilePath(_projectFolder, pdfId);
            var file = AnnotationFile.TryRead(path);
            if (file == null && File.Exists(path)) _unreadable.Add(pdfId);
            _files[pdfId] = file ?? new AnnotationFile();
            foreach (var page in _files[pdfId].Pages)
            {
                if (!_texts.ContainsKey((pdfId, page.Page))) Track(new PageText(pdfId, page.Page, page.TextBoxes));
            }
        }

        private PageText Track(PageText text)
        {
            _texts[(text.PdfId, text.PageIndex)] = text;
            text.Changed += (_, _) =>
            {
                var first = !HasUnsavedChanges;
                _unsavedTexts.Add(text.PdfId);
                AfterChange(first);
            };
            return text;
        }

        /// <summary>The text boxes on a page (none yet if it has none).</summary>
        public PageText GetText(Guid pdfId, int pageIndex) =>
            FindText(pdfId, pageIndex) ?? Track(new PageText(pdfId, pageIndex));

        /// <summary>The text boxes on a page, or null if there have never been any.</summary>
        public PageText? FindText(Guid pdfId, int pageIndex) => _texts.TryGetValue((pdfId, pageIndex), out var text) ? text : null;

        /// <summary>The ink on a page (none yet if it has none: drawing on it adds some).</summary>
        public PageInk GetInk(Guid pdfId, int pageIndex)
        {
            if (!_pages.TryGetValue((pdfId, pageIndex), out var ink))
            {
                ink = new PageInk(pdfId, pageIndex);
                Track(ink);
            }
            return ink;
        }

        /// <summary>The ink on a page if it's been loaded or drawn, else null.</summary>
        public PageInk? FindInk(Guid pdfId, int pageIndex) => _pages.TryGetValue((pdfId, pageIndex), out var ink) ? ink : null;

        /// <summary>The pages of these PDFs with ink on them, of those loaded: shown, or trimmed off their PDF.</summary>
        public IReadOnlyList<PageInk> InkOn(IEnumerable<Guid> pdfIds)
        {
            var ids = pdfIds.ToHashSet();
            return _pages.Values.Where(ink => ids.Contains(ink.PdfId) && !ink.IsEmpty).ToList();
        }

        private void Track(PageInk ink)
        {
            _pages[(ink.PdfId, ink.PageIndex)] = ink;
            ink.Changed += (_, _) => MarkUnsaved(ink);
        }

        /// <summary>
        /// The ink in a file, or null if it can't be read (damaged, or not ink at all). Safe off the UI thread: the export
        /// reads ink this way while it writes the PDF.
        /// </summary>
        public static async Task<InkStrokeContainer?> ReadInkFileAsync(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0 || info.Length > MaxInkFileLength) return null;
                var bytes = await File.ReadAllBytesAsync(path);
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                var container = new InkStrokeContainer();
                await container.LoadAsync(stream);
                return container;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Couldn't read the ink in {path}: {ex}");
                return null;
            }
        }

        #endregion

        #region Saving

        private void MarkUnsaved(PageInk ink)
        {
            var first = !HasUnsavedChanges;
            _unsaved.Add(ink);
            AfterChange(first);
        }

        private void AfterChange(bool first)
        {
            if (first) UnsavedChanged?.Invoke(this, EventArgs.Empty);
            if (_timer != null && AppSettings.Current.AutoSave)
            {
                // Restarted by each change: saved once the drawing pauses.
                _timer.Stop();
                _timer.Start();
            }
        }

        /// <summary>Saves everything changed since the last save, now. False if any couldn't be (<see cref="SaveError"/> says why).</summary>
        public async Task<bool> FlushAsync()
        {
            _timer?.Stop();
            await _saving.WaitAsync();
            var savedAny = false;
            string? error = null;
            _writing = _unsaved.Count > 0 || _unsavedTexts.Count > 0;
            try
            {
                foreach (var ink in _unsaved.ToList())
                {
                    _unsaved.Remove(ink);
                    try
                    {
                        await SaveInkAsync(ink);
                        savedAny = true;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Couldn't save the ink on page {ink.PageIndex} of {ink.PdfId}: {ex}");
                        // Tried again with the next change, or the next flush.
                        _unsaved.Add(ink);
                        error = ex.Message;
                    }
                }
                foreach (var pdfId in _unsavedTexts.ToList())
                {
                    _unsavedTexts.Remove(pdfId);
                    try
                    {
                        await SaveTextAsync(pdfId);
                        savedAny = true;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Couldn't save the text boxes of {pdfId}: {ex}");
                        _unsavedTexts.Add(pdfId);
                        error = ex.Message;
                    }
                }
            }
            finally
            {
                _writing = false;
                SaveError = error;
                _saving.Release();
            }
            if (savedAny) Saved?.Invoke(this, EventArgs.Empty);
            UnsavedChanged?.Invoke(this, EventArgs.Empty);
            return error == null;
        }

        private async Task SaveInkAsync(PageInk ink)
        {
            var path = InkFilePath(_projectFolder, ink.PdfId, ink.PageIndex);
            if (ink.IsEmpty)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }

            byte[] bytes;
            using (var stream = new InMemoryRandomAccessStream())
            {
                await ink.Container.SaveAsync(stream, InkPersistenceFormat.Isf);
                bytes = new byte[stream.Size];
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }

            await WriteAsync(path, bytes);
        }

        private async Task SaveTextAsync(Guid pdfId)
        {
            var path = TextFilePath(_projectFolder, pdfId);
            if (!_files.TryGetValue(pdfId, out var file)) _files[pdfId] = file = new AnnotationFile();
            foreach (var text in _texts.Values.Where(t => t.PdfId == pdfId))
            {
                var page = file.Pages.FirstOrDefault(p => p.Page == text.PageIndex);
                if (page == null) file.Pages.Add(page = new AnnotationFilePage { Page = text.PageIndex });
                page.TextBoxes = text.Boxes.ToList();
            }
            file.Pages = file.Pages.Where(p => !p.IsEmpty).OrderBy(p => p.Page).ToList();

            // One that couldn't be read is kept, under another name.
            if (_unreadable.Remove(pdfId) && File.Exists(path)) File.Move(path, path + ".unreadable", overwrite: true);
            if (file.IsEmpty)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            await WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(file, AnnotationJsonContext.Default.AnnotationFile));
        }

        private static async Task WriteAsync(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }

        #endregion

        #region Housekeeping

        /// <summary>The pages of a PDF with annotations saved, ink or text boxes (counted from 0 in the whole PDF).</summary>
        public static IReadOnlyList<int> AnnotatedPages(string projectFolder, Guid pdfId) =>
            InkPages(projectFolder, pdfId)
                .Concat(AnnotationFile.TryRead(TextFilePath(projectFolder, pdfId))?.Pages.Where(p => p.TextBoxes.Count > 0).Select(p => p.Page)
                    ?? Enumerable.Empty<int>())
                .Distinct()
                .OrderBy(p => p)
                .ToList();

        /// <summary>The pages of a PDF with ink saved.</summary>
        public static IReadOnlyList<int> InkPages(string projectFolder, Guid pdfId)
        {
            var folder = InkFolder(projectFolder, pdfId);
            if (!Directory.Exists(folder)) return Array.Empty<int>();
            return Directory.GetFiles(folder, "*" + InkFileExtension)
                .Select(f => PageFromInkFileName(Path.GetFileName(f)))
                .OfType<int>()
                .Distinct()
                .OrderBy(p => p)
                .ToList();
        }

        /// <summary>Deletes a PDF's annotations (its piece, or the PDF, is being deleted).</summary>
        public static void DeleteForPdf(string projectFolder, Guid pdfId)
        {
            var folder = PdfFolder(projectFolder, pdfId);
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex)
            {
                // Left for the clean-up the next time the project opens.
                System.Diagnostics.Debug.WriteLine($"Couldn't delete the annotations in {folder}: {ex}");
            }
        }

        /// <summary>
        /// Removes the annotations of PDFs no longer in the project (left by a delete that couldn't finish). Only folders
        /// named as a PDF's id are touched: anything else in the folder is left alone. Hidden pieces are still in the
        /// project, so theirs stay.
        /// </summary>
        public static void RemoveOrphans(string projectFolder, IEnumerable<Guid> pdfIdsInProject)
        {
            var root = Path.Combine(projectFolder, FolderName);
            if (!Directory.Exists(root)) return;
            var keep = new HashSet<Guid>(pdfIdsInProject);
            foreach (var folder in Directory.GetDirectories(root))
            {
                if (Guid.TryParseExact(Path.GetFileName(folder), "D", out var id) && !keep.Contains(id))
                {
                    try
                    {
                        Directory.Delete(folder, recursive: true);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Couldn't remove {folder}: {ex}");
                    }
                }
            }
        }

        #endregion
    }
}
