using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Sheet_Music_App
{
    /// <summary>A ruler along the top or left of the document, with a page's inches or centimeters, wherever the page is in view.</summary>
    public sealed partial class PageRuler : UserControl
    {
        /// <summary>How much of the view it takes: its height across the top, or its width down the side.</summary>
        public const double Thickness = 24;
        private const double BandThickness = 16;
        // Marks: halfway between two numbers (or where a number would be, with no room for it), and the others.
        private const double LongMark = 8, ShortMark = 4;
        // The room each number needs, and each mark.
        private const double NumberRoom = 22, MarkRoom = 6;

        // A page's size is in 96ths of an inch.
        private const double Inch = 96, Centimeter = 96 / 2.54;

        private (double Length, double Zoom, bool Metric, double Scale) _drawn;

        public PageRuler()
        {
            InitializeComponent();
        }

        /// <summary>Down the side of the document, its numbers on their side, rather than across the top.</summary>
        public bool IsVertical { get; set; }

        /// <summary>
        /// Shows a page's ruler.
        /// </summary>
        /// <param name="start">Where the page starts along the ruler (before 0 when it's scrolled part way past).</param>
        /// <param name="length">How long the page is, unzoomed.</param>
        public void ShowPage(double start, double length, double zoom, bool metric)
        {
            var scale = XamlRoot?.RasterizationScale ?? 1;
            var look = (length, zoom, metric, scale);
            if (look != _drawn)
            {
                _drawn = look;
                Draw();
            }
            if (IsVertical) PagePlace.Y = Snap(start);
            else PagePlace.X = Snap(start);
            PageCanvas.Visibility = Visibility.Visible;
        }

        /// <summary>There's no page to measure.</summary>
        public void Clear() => PageCanvas.Visibility = Visibility.Collapsed;

        // To the screen's own pixels, so every mark is as sharp as the next.
        private double Snap(double at) => Math.Round(at * _drawn.Scale) / _drawn.Scale;

        private void Draw()
        {
            var (length, zoom, metric, scale) = _drawn;
            var unit = (metric ? Centimeter : Inch) * zoom;
            var end = length * zoom;
            var line = Math.Max(1, Math.Round(scale)) / scale;

            // As in Word, eighths of an inch or quarters of a centimeter; fewer when they'd be too close, and millimeters with room.
            var parts = (metric ? new[] { 10, 4, 2 } : new[] { 8, 4, 2 }).FirstOrDefault(p => unit / p >= MarkRoom, 1);
            var numbered = new[] { 1, 2, 5, 10, 20 }.First(n => n == 20 || unit * n >= NumberRoom);

            Place(Band, end / 2, Snap(end), BandThickness);

            var marks = new GeometryGroup();
            var used = 0;
            for (var i = 1; i * unit / parts < end - 1; i++)
            {
                var at = i * unit / parts;
                var whole = i % parts == 0 ? i / parts : 0;
                if (whole > 0 && whole % numbered == 0)
                {
                    // (Not one that would hang over the page's edge.)
                    if (at < end - NumberRoom / 3) ShowNumber(used++, whole, at);
                    continue;
                }
                var half = (whole > 0 || i * 2 % parts == 0 ? LongMark : ShortMark) / 2;
                // (Its middle on a pixel's middle.)
                var on = Snap(at) + line / 2;
                const double Middle = Thickness / 2;
                marks.Children.Add(IsVertical
                    ? new LineGeometry { StartPoint = new Point(Middle - half, on), EndPoint = new Point(Middle + half, on) }
                    : new LineGeometry { StartPoint = new Point(on, Middle - half), EndPoint = new Point(on, Middle + half) });
            }
            Marks.StrokeThickness = line;
            Marks.Data = marks;
            while (Numbers.Children.Count > used) Numbers.Children.RemoveAt(Numbers.Children.Count - 1);
        }

        private void ShowNumber(int index, int number, double at)
        {
            if (index == Numbers.Children.Count)
            {
                var added = new TextBlock { Style = (Style)Resources["RulerNumberStyle"] };
                if (IsVertical)
                {
                    added.RenderTransformOrigin = new Point(0.5, 0.5);
                    added.RenderTransform = new RotateTransform { Angle = -90 };
                }
                Numbers.Children.Add(added);
            }
            var text = (TextBlock)Numbers.Children[index];
            text.Text = number.ToString(CultureInfo.CurrentCulture);
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = text.DesiredSize;
            // (In the middle of it all, turned or not.)
            Canvas.SetLeft(text, (IsVertical ? Thickness / 2 : at) - size.Width / 2);
            Canvas.SetTop(text, (IsVertical ? at : Thickness / 2) - size.Height / 2);
        }

        // Centered across the ruler, and at this place along it.
        private void Place(FrameworkElement element, double at, double along, double across)
        {
            element.Width = IsVertical ? across : along;
            element.Height = IsVertical ? along : across;
            Canvas.SetLeft(element, (IsVertical ? Thickness / 2 : at) - element.Width / 2);
            Canvas.SetTop(element, (IsVertical ? at : Thickness / 2) - element.Height / 2);
        }

        // (A canvas doesn't cut off what's outside it: the rest of a page that's partly in view.)
        private void PageRuler_SizeChanged(object sender, SizeChangedEventArgs e) =>
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
    }
}
