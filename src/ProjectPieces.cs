using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Sheet_Music_App.Models;
using Sheet_Music_App.Storage;
using Windows.Storage;
using WinPdf = global::Windows.Data.Pdf;

namespace Sheet_Music_App
{
    /// <summary>Adding pieces and their PDFs to a saved project: from its page, or from the project view's File menu.</summary>
    internal static class ProjectPieces
    {
        /// <summary>
        /// Adds a piece entered in Add piece (<see cref="AddPieceForm"/>) to the end of a saved project, its PDF (if one
        /// was chosen) copied in and its pages counted, and saves the project.
        /// </summary>
        /// <exception cref="Exception">The PDF couldn't be copied, or the project couldn't be saved.</exception>
        public static async Task<Piece> AddAsync(LocalFolderStorage storage, Project project, AddPieceViewModel newPiece)
        {
            var piece = new Piece { Title = newPiece.Title.Trim(), Composer = newPiece.Composer.Trim() };
            if (newPiece.PdfPath is string sourcePath && File.Exists(sourcePath))
            {
                // Finding the project's folder reads every project.json, and the PDF may be large: off the UI thread.
                var (pdf, path) = await Task.Run(() =>
                {
                    var pdfsFolder = Path.Combine(storage.GetProjectFolderPath(project), "pdfs");
                    var copy = CopyPdfIntoProject(pdfsFolder, project, sourcePath);
                    return (copy, Path.Combine(pdfsFolder, copy.FileName));
                });
                pdf.PageCount = await GetPageCountAsync(path);
                piece.Pdfs.Add(pdf);
            }
            project.Pieces.Add(piece);
            await storage.SaveProjectAsync(project);
            return piece;
        }

        /// <summary>
        /// Copies a PDF into the project's pdfs folder for a new piece. It never replaces one that's there: each piece
        /// has its own copy, so if another piece's PDF has the same name (it may be the same PDF, for another part of
        /// it), this one is saved as "Name (1).pdf" and so on.
        /// </summary>
        public static PdfDocument CopyPdfIntoProject(string pdfsFolder, Project project, string sourcePath)
        {
            Directory.CreateDirectory(pdfsFolder);
            var namesInUse = project.Pieces.SelectMany(p => p.Pdfs ?? new List<PdfDocument>()).Select(pdf => pdf.FileName);
            var fileName = PdfFileNames.Unique(Path.GetFileName(sourcePath), pdfsFolder, namesInUse);
            File.Copy(sourcePath, Path.Combine(pdfsFolder, fileName), overwrite: false);
            return new PdfDocument { Id = Guid.NewGuid(), FileName = fileName };
        }

        /// <summary>How many pages a PDF has: 0 if it isn't there or can't be read.</summary>
        public static async Task<int> GetPageCountAsync(string pdfPath)
        {
            if (!File.Exists(pdfPath)) return 0;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(pdfPath);
                return (int)(await WinPdf.PdfDocument.LoadFromFileAsync(file)).PageCount;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Couldn't read {pdfPath}: {ex}");
                return 0;
            }
        }
    }
}
