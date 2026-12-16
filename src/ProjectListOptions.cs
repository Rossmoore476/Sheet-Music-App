using System;
using System.Collections.Generic;
using System.Linq;
using Sheet_Music_App.Storage;

namespace Sheet_Music_App
{
    /// <summary>
    /// How the projects are filtered and sorted: the same on Home and in the navigation pane's list, so changing it in
    /// one changes both (<see cref="Changed"/>). Remembered (AppSettings.HomeSort and HomeFilter); at first, and after
    /// Reset, all of them, the most recently opened first.
    /// </summary>
    internal static class ProjectListOptions
    {
        public const HomeSort DefaultSort = HomeSort.OpenedRecent;
        public const HomeFilter DefaultFilter = HomeFilter.All;

        public static HomeSort Sort =>
            Enum.TryParse<HomeSort>(AppSettings.Current.HomeSort, out var sort) ? sort : DefaultSort;

        public static HomeFilter Filter =>
            Enum.TryParse<HomeFilter>(AppSettings.Current.HomeFilter, out var filter) ? filter : DefaultFilter;

        public static bool IsDefault => Sort == DefaultSort && Filter == DefaultFilter;

        /// <summary>The sort or the filter has been changed.</summary>
        public static event EventHandler? Changed;

        /// <summary>Changes the sort, the filter, or both (null leaves one as it is), and remembers them.</summary>
        public static void Choose(HomeSort? sort = null, HomeFilter? filter = null)
        {
            var newSort = sort ?? Sort;
            var newFilter = filter ?? Filter;
            if (newSort == Sort && newFilter == Filter) return;
            AppSettings.Current.HomeSort = newSort.ToString();
            AppSettings.Current.HomeFilter = newFilter.ToString();
            AppSettings.Current.Save();
            Changed?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>Back to all the projects, the most recently opened first.</summary>
        public static void Reset() => Choose(DefaultSort, DefaultFilter);

        /// <summary>Whether the filter lets a project through.</summary>
        public static bool Shows(HomeProjectRow project) => Filter switch
        {
            HomeFilter.NotEmpty => project.PieceCount > 0,
            HomeFilter.WithDescription => project.HasDescription,
            _ => true,
        };

        /// <summary>
        /// The projects the filter lets through, in the sort's order; those that tie, by name, A to Z. (Never opened
        /// counts as the longest ago.)
        /// </summary>
        public static List<HomeProjectRow> Arrange(IEnumerable<HomeProjectRow> projects)
        {
            var byName = StringComparer.CurrentCultureIgnoreCase;
            var shown = projects.Where(Shows);
            var sorted = Sort switch
            {
                HomeSort.LengthLargest => shown.OrderByDescending(row => row.PageCount),
                HomeSort.LengthSmallest => shown.OrderBy(row => row.PageCount),
                HomeSort.PiecesMost => shown.OrderByDescending(row => row.PieceCount),
                HomeSort.PiecesFewest => shown.OrderBy(row => row.PieceCount),
                HomeSort.NameAToZ => shown.OrderBy(row => row.Name, byName),
                HomeSort.NameZToA => shown.OrderByDescending(row => row.Name, byName),
                HomeSort.CreatedNewest => shown.OrderByDescending(row => row.Created),
                HomeSort.CreatedOldest => shown.OrderBy(row => row.Created),
                HomeSort.OpenedOldest => shown.OrderBy(row => row.LastOpened ?? DateTime.MinValue),
                _ => shown.OrderByDescending(row => row.LastOpened ?? DateTime.MinValue),
            };
            return sorted.ThenBy(row => row.Name, byName).ToList();
        }
    }
}
