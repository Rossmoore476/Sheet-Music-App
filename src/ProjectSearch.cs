using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml.Documents;

namespace Sheet_Music_App
{
    /// <summary>
    /// Home's search: which projects match what's typed, how well, and where. A project matches when every word typed is
    /// in its title, its description, or a piece's title or composer (not necessarily all in the same one). Case and
    /// accents don't matter ("dvorak" finds "Dvořák").
    /// </summary>
    internal sealed class ProjectSearch
    {
        private static readonly CompareInfo Comparer = CultureInfo.CurrentCulture.CompareInfo;
        private const CompareOptions Options =
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;

        // How much a match counts, by where it is: the project's title most, then a piece's title, then a piece's
        // composer, then the description.
        private const int TitleWeight = 8;
        private const int PieceTitleWeight = 4;
        private const int ComposerWeight = 3;
        private const int DescriptionWeight = 2;

        // A passage of the description: this many characters (about) before the first word found, so it shows near the
        // start of the line, and at most this many in all (the line trims what doesn't fit).
        private const int PassageLead = 16;
        private const int PassageMaxLength = 200;

        private readonly string _phrase;
        private readonly string[] _words;

        /// <param name="text">What's typed in the search box.</param>
        public ProjectSearch(string text)
        {
            _words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            _phrase = string.Join(' ', _words);
        }

        /// <summary>Nothing to search for (nothing typed but spaces).</summary>
        public bool IsEmpty => _words.Length == 0;

        /// <summary>
        /// How well a project matches (0 if it doesn't), and where: what to highlight in its title, and the piece or the
        /// passage of its description that has the words its title hasn't (if any).
        /// </summary>
        /// <remarks>
        /// The score: each word counts by where it's found (its best place: see the weights) and how
        /// (<see cref="Quality"/>); when several words are typed, finding them together, as typed, counts as well.
        /// </remarks>
        public SearchMatch? Match(HomeProjectRow project)
        {
            int Best(string text)
            {
                var best = Math.Max(TitleWeight * Quality(project.Name, text), DescriptionWeight * Quality(project.Description, text));
                foreach (var (title, composer) in project.PieceNames)
                {
                    best = Math.Max(best, Math.Max(PieceTitleWeight * Quality(title, text), ComposerWeight * Quality(composer, text)));
                }
                return best;
            }

            var score = 0;
            foreach (var word in _words)
            {
                var best = Best(word);
                if (best == 0) return null;
                score += best;
            }
            if (_words.Length > 1) score += Best(_phrase);

            return new SearchMatch(score, Highlights(project.Name), MatchLine(project));
        }

        /// <summary>
        /// The words the title hasn't, shown where they are: in the piece, or the passage of the description, that has
        /// the most of them (by the same weights as the score; a piece before the description when they tie). Null if
        /// the title has every word.
        /// </summary>
        private SearchMatchLine? MatchLine(HomeProjectRow project)
        {
            var missing = _words.Where(word => Comparer.IndexOf(project.Name, word, Options) < 0).ToList();
            if (missing.Count == 0) return null;

            var bestScore = 0;
            (string Title, string Composer)? bestPiece = null;
            foreach (var piece in project.PieceNames)
            {
                var score = missing.Sum(word => Math.Max(PieceTitleWeight * Quality(piece.Title, word), ComposerWeight * Quality(piece.Composer, word)));
                if (score > bestScore)
                {
                    bestScore = score;
                    bestPiece = piece;
                }
            }
            var descriptionScore = missing.Sum(word => DescriptionWeight * Quality(project.Description, word));

            if (bestPiece is { } chosen && bestScore >= descriptionScore)
            {
                var text = string.IsNullOrWhiteSpace(chosen.Composer) ? chosen.Title : $"{chosen.Title} – {chosen.Composer}";
                return new SearchMatchLine(SearchMatchKind.Piece, text, Highlights(text));
            }
            if (descriptionScore > 0)
            {
                // Around the words together, as typed, if they're there; if not, the first of the missing words in it.
                var phraseAt = _words.Length > 1 ? Comparer.IndexOf(project.Description, _phrase, Options) : -1;
                var first = phraseAt >= 0
                    ? phraseAt
                    : missing.Select(word => Comparer.IndexOf(project.Description, word, Options)).Where(at => at >= 0).Min();
                var passage = Passage(project.Description, first);
                return new SearchMatchLine(SearchMatchKind.Description, passage, Highlights(passage));
            }
            return null;
        }

        /// <summary>
        /// A passage of text (one line: its line breaks and runs of spaces made single spaces) from a little before a
        /// place in it, starting at a word, with "…" where it's cut.
        /// </summary>
        private static string Passage(string text, int at)
        {
            var start = Math.Max(0, at - PassageLead);
            if (start > 0)
            {
                // From the start of the next word (if that's still before the place).
                var space = text.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }, start);
                if (space >= 0 && space < at) start = space + 1;
            }
            var end = Math.Min(text.Length, start + PassageMaxLength);
            var passage = string.Join(' ', text[start..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return (start > 0 ? "…" : "") + passage + (end < text.Length ? "…" : "");
        }

        /// <summary>
        /// What to highlight in some text: where the words are all together, as typed, if they are (several typed);
        /// otherwise where each word is, at the start of a word in the text (or, if it's never at the start of one,
        /// wherever it is). Those that overlap or touch made one.
        /// </summary>
        private IReadOnlyList<TextRange> Highlights(string text)
        {
            var found = new List<(int Start, int End)>();
            if (_words.Length > 1) found.AddRange(Places(text, _phrase));
            if (found.Count == 0)
            {
                foreach (var word in _words)
                {
                    var places = Places(text, word);
                    var atWordStarts = places.Where(place => place.Start == 0 || !char.IsLetterOrDigit(text[place.Start - 1])).ToList();
                    found.AddRange(atWordStarts.Count > 0 ? atWordStarts : places);
                }
            }

            var ranges = new List<TextRange>();
            int? start = null, end = null;
            foreach (var (s, e) in found.OrderBy(f => f.Start))
            {
                if (end is int lastEnd && s <= lastEnd)
                {
                    end = Math.Max(lastEnd, e);
                    continue;
                }
                if (start is int lastStart) ranges.Add(new TextRange { StartIndex = lastStart, Length = end!.Value - lastStart });
                (start, end) = (s, e);
            }
            if (start is int finalStart) ranges.Add(new TextRange { StartIndex = finalStart, Length = end!.Value - finalStart });
            return ranges;
        }

        /// <summary>Every place a word (or the phrase) is in some text: where it starts, and where it ends.</summary>
        private static List<(int Start, int End)> Places(string text, string word)
        {
            var places = new List<(int Start, int End)>();
            for (var from = 0; from < text.Length;)
            {
                var at = Comparer.IndexOf(text.AsSpan(from), word.AsSpan(), Options, out var length);
                if (at < 0 || length == 0) break;
                places.Add((from + at, from + at + length));
                from += at + length;
            }
            return places;
        }

        /// <summary>
        /// How well some text matches a word (or the phrase): 4 if it's all of it, 3 at its start, 2 at the start of
        /// another word in it, 1 within a word, and 0 if it isn't there.
        /// </summary>
        private static int Quality(string text, string word)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            if (Comparer.Compare(text.Trim(), word, Options) == 0) return 4;
            if (Comparer.IsPrefix(text, word, Options)) return 3;

            var best = 0;
            for (var at = Comparer.IndexOf(text, word, Options); at >= 0; at = Comparer.IndexOf(text, word, at + 1, Options))
            {
                if (at == 0) return 3;
                if (!char.IsLetterOrDigit(text[at - 1])) return 2;
                best = 1;
                if (at + 1 >= text.Length) break;
            }
            return best;
        }
    }

    /// <summary>
    /// A project found by Home's search: how well it matches (see <see cref="ProjectSearch.Match"/>), what of its title
    /// to highlight, and the piece or passage of its description that has the words its title hasn't (or null).
    /// </summary>
    internal sealed record SearchMatch(int Score, IReadOnlyList<TextRange> TitleHighlights, SearchMatchLine? Line);

    /// <summary>A line about a project found by Home's search: a piece ("title – composer") or a passage of its description.</summary>
    internal sealed record SearchMatchLine(SearchMatchKind Kind, string Text, IReadOnlyList<TextRange> Highlights);

    internal enum SearchMatchKind { Piece, Description }
}
