using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Sheet_Music_App
{
    /// <summary>
    /// Highlights parts of a TextBlock's text (what a search found): set Ranges (a list of TextRange), and Background and
    /// Foreground (as theme resources, so the highlight follows the theme: a change to any of them highlights again).
    /// </summary>
    public static class SearchHighlight
    {
        public static readonly DependencyProperty RangesProperty = DependencyProperty.RegisterAttached(
            "Ranges", typeof(object), typeof(SearchHighlight), new PropertyMetadata(null, Changed));

        public static readonly DependencyProperty BackgroundProperty = DependencyProperty.RegisterAttached(
            "Background", typeof(Brush), typeof(SearchHighlight), new PropertyMetadata(null, Changed));

        public static readonly DependencyProperty ForegroundProperty = DependencyProperty.RegisterAttached(
            "Foreground", typeof(Brush), typeof(SearchHighlight), new PropertyMetadata(null, Changed));

        public static object? GetRanges(DependencyObject element) => element.GetValue(RangesProperty);
        public static void SetRanges(DependencyObject element, object? value) => element.SetValue(RangesProperty, value);
        public static Brush? GetBackground(DependencyObject element) => (Brush?)element.GetValue(BackgroundProperty);
        public static void SetBackground(DependencyObject element, Brush? value) => element.SetValue(BackgroundProperty, value);
        public static Brush? GetForeground(DependencyObject element) => (Brush?)element.GetValue(ForegroundProperty);
        public static void SetForeground(DependencyObject element, Brush? value) => element.SetValue(ForegroundProperty, value);

        /// <summary>The TextBlock's highlight, made again from its ranges and brushes.</summary>
        private static void Changed(DependencyObject element, DependencyPropertyChangedEventArgs e)
        {
            if (element is not TextBlock textBlock) return;
            textBlock.TextHighlighters.Clear();
            if (GetRanges(textBlock) is not IReadOnlyList<TextRange> { Count: > 0 } ranges) return;

            var highlighter = new TextHighlighter { Background = GetBackground(textBlock), Foreground = GetForeground(textBlock) };
            foreach (var range in ranges) highlighter.Ranges.Add(range);
            textBlock.TextHighlighters.Add(highlighter);
        }
    }
}
