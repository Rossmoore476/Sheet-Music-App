using System;
using System.Collections.Generic;
using System.IO;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// Names for the PDFs copied into a project's pdfs folder. Every piece has its own copy of its PDF, so a second
    /// piece from the same PDF (or another PDF with the same name) gets a new name instead of replacing the first's.
    /// </summary>
    public static class PdfFileNames
    {
        /// <summary>
        /// The PDF's file name, or if a file in the folder or another piece already has it, the name with " (1)",
        /// " (2)" and so on before the extension: "Crossmen Packet (1).pdf". (Windows file names ignore case.)
        /// </summary>
        /// <param name="folder">The project's pdfs folder, or null if it doesn't exist yet.</param>
        /// <param name="namesInUse">The file names of the project's other PDFs, including any not copied yet.</param>
        public static string Unique(string fileName, string? folder, IEnumerable<string> namesInUse)
        {
            var taken = new HashSet<string>(namesInUse, StringComparer.OrdinalIgnoreCase);
            bool IsFree(string name) => !taken.Contains(name) && (folder == null || !File.Exists(Path.Combine(folder, name)));

            if (IsFree(fileName)) return fileName;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            for (int n = 1; ; n++)
            {
                var candidate = $"{stem} ({n}){extension}";
                if (IsFree(candidate)) return candidate;
            }
        }
    }
}
