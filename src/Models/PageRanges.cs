using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Sheet_Music_App.Models
{
    /// <summary>
    /// Page ranges like "1-4, 7": page numbers from 1, and ranges of them, separated by commas. Used to trim a PDF
    /// down to the pages that are shown (<see cref="PdfDocument.PageRange"/>).
    /// </summary>
    public static class PageRanges
    {
        private static readonly char[] Dashes = { '-', '–', '—' }; // hyphen, en dash, em dash

        /// <summary>Reads a range typed for a PDF with this many pages.</summary>
        /// <param name="pages">The pages it covers, from 1, in order and each once.</param>
        /// <param name="error">If it can't be read, why, to show the user.</param>
        public static bool TryParse(string? text, int pageCount, out IReadOnlyList<int> pages, out string error)
        {
            pages = Array.Empty<int>();
            var parts = (text ?? "").Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                error = "Enter the pages to show.";
                return false;
            }

            var set = new SortedSet<int>();
            foreach (var part in parts)
            {
                var ends = part.Split(Dashes, StringSplitOptions.TrimEntries);
                if (ends.Length > 2 || ends.Any(e => !int.TryParse(e, out _)))
                {
                    error = $"“{part}” isn't a page or a range of pages, like 1-4.";
                    return false;
                }
                int first = int.Parse(ends[0]), last = int.Parse(ends[^1]);
                if (first > last)
                {
                    error = $"In “{part}”, the first page has to come before the last.";
                    return false;
                }
                if (first < 1)
                {
                    error = "Pages are numbered from 1.";
                    return false;
                }
                if (last > pageCount)
                {
                    error = pageCount == 1 ? $"There's no page {last}: the PDF has 1 page." : $"There's no page {last}: the PDF has {pageCount} pages.";
                    return false;
                }
                for (int p = first; p <= last; p++) set.Add(p);
            }

            pages = set.ToList();
            error = "";
            return true;
        }

        /// <summary>Writes pages (from 1) as a range like "1-4, 7".</summary>
        public static string Format(IEnumerable<int> pages)
        {
            var sorted = pages.Distinct().OrderBy(p => p).ToList();
            var sb = new StringBuilder();
            for (int i = 0; i < sorted.Count; i++)
            {
                int start = sorted[i];
                while (i + 1 < sorted.Count && sorted[i + 1] == sorted[i] + 1) i++;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(start == sorted[i] ? $"{start}" : $"{start}-{sorted[i]}");
            }
            return sb.ToString();
        }

        /// <summary>
        /// The pages to show (indexes from 0) of a PDF with this many pages and this stored range: all of them if the
        /// range is null, or doesn't fit the PDF (if it was replaced by a shorter one, say).
        /// </summary>
        public static IReadOnlyList<int> PageIndexesToShow(string? range, int pageCount)
        {
            if (range != null && TryParse(range, pageCount, out var pages, out _)) return pages.Select(p => p - 1).ToList();
            return Enumerable.Range(0, pageCount).ToList();
        }
    }
}
