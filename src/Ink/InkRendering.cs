using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>
    /// Ink as XAML: each stroke a Path of its <see cref="InkGeometry"/>, so it's vector, sharp at any zoom, and light on
    /// memory. Highlighters go under the pens, and each highlighter color on a page is one Path filled once: the same
    /// color over itself stays one even tint, and different colors over each other both show, mixed, as real
    /// highlighters do. (XAML has no multiply blend, as Office uses, so it's a see-through blend.)
    /// </summary>
    internal static class InkRendering
    {
        /// <summary>A pen or pencil stroke as a Path.</summary>
        public static Path StrokePath(InkStroke stroke) => new()
        {
            Data = ParseGeometry(InkGeometry.ToPathMarkup(InkGeometry.Outline(stroke))),
            Fill = new SolidColorBrush(Opaque(stroke.DrawingAttributes.Color)),
            Opacity = InkGeometry.Opacity(stroke),
            IsHitTestVisible = false,
        };

        /// <summary>
        /// The highlighter strokes, a Path for each color (and opacity), in the order each was first used: one shape per
        /// color, filled once at its opacity.
        /// </summary>
        public static IEnumerable<Path> HighlighterPaths(IEnumerable<InkStroke> strokes)
        {
            foreach (var group in strokes.Where(InkGeometry.IsHighlighter).GroupBy(s => ColorKey(s.DrawingAttributes.Color)))
            {
                var outlines = group.SelectMany(InkGeometry.Outline);
                yield return new Path
                {
                    Data = ParseGeometry(InkGeometry.ToPathMarkup(outlines)),
                    Fill = new SolidColorBrush(Opaque(group.First().DrawingAttributes.Color)),
                    Opacity = InkGeometry.Opacity(group.First()),
                    IsHitTestVisible = false,
                };
            }
        }

        /// <summary>
        /// A page's ink and text boxes to show over a picture of the page, at the page's size (page DIPs): the present view puts it in a
        /// Viewbox that scales it with the page. Not editable.
        /// </summary>
        public static FrameworkElement ReadOnlyVisual(PageInk? ink, PageText? texts, Size pageSize)
        {
            var root = new Grid
            {
                Width = pageSize.Width,
                Height = pageSize.Height,
                IsHitTestVisible = false,
                Clip = new RectangleGeometry { Rect = new Rect(0, 0, pageSize.Width, pageSize.Height) },
            };
            var strokes = ink?.Strokes ?? System.Array.Empty<InkStroke>();
            var highlights = new Canvas();
            foreach (var path in HighlighterPaths(strokes)) highlights.Children.Add(path);
            var pens = new Canvas();
            foreach (var stroke in strokes)
            {
                if (!InkGeometry.IsHighlighter(stroke)) pens.Children.Add(StrokePath(stroke));
            }
            root.Children.Add(highlights);
            root.Children.Add(pens);
            var boxes = new Canvas();
            foreach (var box in texts?.Boxes ?? System.Array.Empty<TextBoxItem>())
            {
                var visual = TextBoxLayout.Of(box).CreateVisual();
                Canvas.SetLeft(visual, box.X);
                Canvas.SetTop(visual, box.Y);
                boxes.Children.Add(visual);
            }
            root.Children.Add(boxes);
            return root;
        }

        public static Geometry ParseGeometry(string markup) =>
            (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), markup);

        /// <summary>A color with its alpha: highlighters of one color at different opacities are filled apart.</summary>
        internal static uint ColorKey(Windows.UI.Color color) => ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

        private static Windows.UI.Color Opaque(Windows.UI.Color color) => Windows.UI.Color.FromArgb(255, color.R, color.G, color.B);
    }
}
