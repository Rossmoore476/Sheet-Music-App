using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PdfSharp.Fonts;
using Sheet_Music_App.Ink;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// Finds the fonts for text in an exported PDF, among the files that come with Windows. (PDFsharp can look for some
    /// itself, but not Segoe UI, Georgia, Calibri or Consolas.) It also knows which characters a font has: unlike the
    /// screen, a PDF doesn't take a missing one, such as a flat sign, from another font by itself.
    /// </summary>
    internal sealed class PdfFonts : IFontResolver
    {
        /// <summary>The font for characters the box's own doesn't have: music signs, arrows and the like.</summary>
        public const string SymbolFont = "Segoe UI Symbol";

        // Regular, bold, italic, bold italic.
        private static readonly Dictionary<string, string[]> Files = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Arial"] = new[] { "arial", "arialbd", "ariali", "arialbi" },
            ["Calibri"] = new[] { "calibri", "calibrib", "calibrii", "calibriz" },
            ["Comic Sans MS"] = new[] { "comic", "comicbd", "comici", "comicz" },
            ["Consolas"] = new[] { "consola", "consolab", "consolai", "consolaz" },
            ["Georgia"] = new[] { "georgia", "georgiab", "georgiai", "georgiaz" },
            ["Segoe UI"] = new[] { "segoeui", "segoeuib", "segoeuii", "segoeuiz" },
            ["Times New Roman"] = new[] { "times", "timesbd", "timesi", "timesbi" },
            ["Verdana"] = new[] { "verdana", "verdanab", "verdanai", "verdanaz" },
            [SymbolFont] = new[] { "seguisym" },
        };

        private static readonly ConcurrentDictionary<string, HashSet<int>> Characters = new();
        private static readonly object Installing = new();

        /// <summary>Gives PDFsharp this to find fonts with (once: it's for the whole app).</summary>
        public static void Install()
        {
            lock (Installing)
            {
                if (GlobalFontSettings.FontResolver is not PdfFonts) GlobalFontSettings.FontResolver = new PdfFonts();
            }
        }

        /// <summary>The font to use for a box's: itself, or the default if it isn't one there's a file for.</summary>
        public static string Family(string font) =>
            Files.TryGetValue(font, out var files) && File.Exists(PathOf(files[0])) ? font : TextLook.DefaultFont;

        public byte[]? GetFont(string faceName) => File.ReadAllBytes(PathOf(faceName));

        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        {
            var face = Face(familyName, isBold, isItalic, out var exact);
            return face == null ? null : new FontResolverInfo(face, isBold && !exact, isItalic && !exact);
        }

        private static string? Face(string family, bool bold, bool italic, out bool exact)
        {
            exact = true;
            if (!Files.TryGetValue(family, out var files)) return null;
            var index = (bold ? 1 : 0) + (italic ? 2 : 0);
            if (index < files.Length && File.Exists(PathOf(files[index]))) return files[index];
            exact = index == 0;
            return files[0];
        }

        private static string PathOf(string face) =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), face + ".ttf");

        /// <summary>
        /// Text split where it has to change font: the box's own, or <see cref="SymbolFont"/> for characters it doesn't have.
        /// </summary>
        public static List<(string Text, string Family)> Runs(string text, string family, bool bold, bool italic)
        {
            var runs = new List<(string Text, string Family)>();
            var own = CharactersOf(Face(family, bold, italic, out _));
            var symbols = CharactersOf(Face(SymbolFont, false, false, out _));
            foreach (var rune in text.EnumerateRunes())
            {
                var use = own.Contains(rune.Value) || !symbols.Contains(rune.Value) ? family : SymbolFont;
                // (A space goes with what's before it, as either font has one.)
                if (Rune.IsWhiteSpace(rune) && runs.Count > 0) use = runs[^1].Family;
                if (runs.Count > 0 && runs[^1].Family == use) runs[^1] = (runs[^1].Text + rune, use);
                else runs.Add((rune.ToString(), use));
            }
            return runs;
        }

        private static HashSet<int> CharactersOf(string? face)
        {
            if (face == null) return new HashSet<int>();
            return Characters.GetOrAdd(face, f =>
            {
                try
                {
                    return ReadCharacters(File.ReadAllBytes(PathOf(f)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or IndexOutOfRangeException or ArgumentException)
                {
                    System.Diagnostics.Debug.WriteLine($"Couldn't read which characters {f} has: {ex}");
                    return new HashSet<int>();
                }
            });
        }

        /// <summary>The characters in a TrueType font: its cmap table, in the two forms Windows' fonts have (4 and 12).</summary>
        private static HashSet<int> ReadCharacters(byte[] font)
        {
            int U16(int at) => font[at] << 8 | font[at + 1];
            int U32(int at) => U16(at) << 16 | U16(at + 2);

            var characters = new HashSet<int>();
            var cmap = Enumerable.Range(0, U16(4)).Select(i => 12 + i * 16)
                .Where(at => Encoding.ASCII.GetString(font, at, 4) == "cmap").Select(at => U32(at + 8)).FirstOrDefault();
            if (cmap == 0) return characters;
            for (var i = 0; i < U16(cmap + 2); i++)
            {
                var record = cmap + 4 + i * 8;
                // (Windows, Unicode.)
                if (U16(record) != 3 || U16(record + 2) is not (1 or 10)) continue;
                var table = cmap + U32(record + 4);
                if (U16(table) == 12)
                {
                    for (int g = 0, groups = U32(table + 12); g < groups; g++)
                    {
                        var at = table + 16 + g * 12;
                        for (int c = U32(at), end = U32(at + 4); c <= end; c++) characters.Add(c);
                    }
                }
                else if (U16(table) == 4)
                {
                    var twice = U16(table + 6);
                    for (var s = 0; s < twice; s += 2)
                    {
                        int end = U16(table + 14 + s), start = U16(table + 16 + twice + s);
                        int delta = U16(table + 16 + 2 * twice + s), offsetAt = table + 16 + 3 * twice + s, offset = U16(offsetAt);
                        for (var c = start; c <= end && c != 0xFFFF; c++)
                        {
                            var glyph = offset == 0 ? (c + delta) & 0xFFFF : U16(offsetAt + offset + 2 * (c - start));
                            if (glyph != 0) characters.Add(c);
                        }
                    }
                }
            }
            return characters;
        }
    }
}
