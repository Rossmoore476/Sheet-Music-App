using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>
    /// The shape a stroke covers, worked out once and drawn the same way everywhere: on screen (a XAML Path), in the
    /// present view, and in exported PDFs and print (PDFsharp). WinUI 3 has no ink canvas to draw ink for us.
    /// </summary>
    /// <remarks>
    /// The stroke's center line is Windows' own smoothed curve (<see cref="InkStroke.GetRenderingSegments"/>), followed in
    /// short steps. At each step the pen tip is "stamped": a circle as wide as the pressure makes it, or for a highlighter
    /// a rectangle. Each step's shape is the convex hull of the stamps at its two ends, so the steps overlap at round joins
    /// with no gaps, however sharply the stroke turns. All hulls wind the same way, so drawn together with the nonzero
    /// fill rule they make one solid shape, filled once (a see-through color doesn't get darker where the stroke crosses
    /// itself).
    /// </remarks>
    public static class InkGeometry
    {
        // How far apart the steps along the curve are, at most (page DIPs): fine enough that curves stay smooth zoomed in.
        private const double MaxStep = 1.5;
        // A circle stamp's sides are about this long (page DIPs), so wide strokes stay round.
        private const double CircleSide = 0.6;

        private static readonly ConditionalWeakTable<InkStroke, List<Point[]>> s_cache = new();

        /// <summary>The stroke's shape: convex polygons, all wound the same way, to fill with the nonzero rule.</summary>
        public static IReadOnlyList<Point[]> Outline(InkStroke stroke) => s_cache.GetValue(stroke, Compute);

        /// <summary>Whether the stroke is drawn as a highlighter (see-through, under the pens).</summary>
        public static bool IsHighlighter(InkStroke stroke) => stroke.DrawingAttributes.DrawAsHighlighter;

        /// <summary>
        /// How see-through the stroke is drawn: its color's alpha (the pen's opacity when it was drawn). Highlighter strokes
        /// saved before opacity could be chosen are opaque in the file, and drawn at the highlighter's usual opacity.
        /// </summary>
        public static double Opacity(InkStroke stroke)
        {
            var attributes = stroke.DrawingAttributes;
            var alpha = attributes.Color.A / 255.0;
            if (attributes.DrawAsHighlighter) return attributes.Color.A == 255 ? PenPreset.HighlighterOpacity : Math.Max(alpha, 0.05);
            if (attributes.Kind == InkDrawingAttributesKind.Pencil)
            {
                double pencil;
                try { pencil = attributes.PencilProperties.Opacity; } catch { pencil = PenPreset.PencilOpacity; }
                return Math.Clamp(pencil * alpha, 0.05, 1);
            }
            return Math.Max(alpha, 0.05);
        }

        /// <summary>The polygons as XAML path markup, nonzero fill ("F1 M x,y L ... Z M ...").</summary>
        public static string ToPathMarkup(IEnumerable<Point[]> polygons)
        {
            var text = new StringBuilder("F1");
            foreach (var polygon in polygons)
            {
                if (polygon.Length < 3) continue;
                text.Append(" M");
                Append(text, polygon[0]);
                text.Append(" L");
                for (int i = 1; i < polygon.Length; i++)
                {
                    text.Append(' ');
                    Append(text, polygon[i]);
                }
                text.Append(" Z");
            }
            return text.ToString();
        }

        private static void Append(StringBuilder text, Point point)
        {
            text.Append(Math.Round(point.X, 2).ToString(CultureInfo.InvariantCulture));
            text.Append(',');
            text.Append(Math.Round(point.Y, 2).ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>The area the stroke covers (its polygons' bounds), in page DIPs.</summary>
        public static Rect Bounds(InkStroke stroke)
        {
            double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
            foreach (var polygon in Outline(stroke))
            {
                foreach (var p in polygon)
                {
                    left = Math.Min(left, p.X);
                    top = Math.Min(top, p.Y);
                    right = Math.Max(right, p.X);
                    bottom = Math.Max(bottom, p.Y);
                }
            }
            return left > right ? stroke.BoundingRect : new Rect(left, top, right - left, bottom - top);
        }

        /// <summary>How wide the pen is drawn at a pressure: thinner pressed lightly, wider pressed hard; a mouse (0.5) is 1.</summary>
        public static double PressureScale(float pressure) => 0.4 + 1.2 * Math.Clamp(pressure, 0f, 1f);

        private static List<Point[]> Compute(InkStroke stroke)
        {
            var attributes = stroke.DrawingAttributes;
            var rectangle = attributes.PenTip == PenTipShape.Rectangle;
            var width = Math.Max(0.1, attributes.Size.Width);
            var height = Math.Max(0.1, attributes.Size.Height);
            var ignorePressure = attributes.IgnorePressure || rectangle;

            var samples = Sample(stroke);
            var result = new List<Point[]>();
            if (samples.Count == 0) return result;

            Point[] Stamp((Point Position, float Pressure) sample)
            {
                if (rectangle)
                {
                    double x = sample.Position.X, y = sample.Position.Y, hw = width / 2, hh = height / 2;
                    return new[] { new Point(x - hw, y - hh), new Point(x + hw, y - hh), new Point(x + hw, y + hh), new Point(x - hw, y + hh) };
                }
                var radius = width / 2 * (ignorePressure ? 1 : PressureScale(sample.Pressure));
                return Circle(sample.Position, radius);
            }

            if (samples.Count == 1)
            {
                result.Add(ConvexHull(Stamp(samples[0])));
                return result;
            }
            var previous = Stamp(samples[0]);
            for (int i = 1; i < samples.Count; i++)
            {
                var next = Stamp(samples[i]);
                var both = new Point[previous.Length + next.Length];
                previous.CopyTo(both, 0);
                next.CopyTo(both, previous.Length);
                result.Add(ConvexHull(both));
                previous = next;
            }
            return result;
        }

        /// <summary>The point a fraction <paramref name="t"/> of the way from a to b (its pressure too).</summary>
        internal static InkPoint Between(InkPoint a, InkPoint b, double t) => new(
            new Point(a.Position.X + (b.Position.X - a.Position.X) * t, a.Position.Y + (b.Position.Y - a.Position.Y) * t),
            (float)(a.Pressure + (b.Pressure - a.Pressure) * t));

        /// <summary>
        /// The stroke's smoothed center line as points close together: a stroke through them, not smoothed again, is drawn
        /// the same. For cutting pieces out of it (<see cref="Cut"/>).
        /// </summary>
        internal static List<InkPoint> CenterLine(InkStroke stroke) =>
            Sample(stroke).Select(s => new InkPoint(s.Position, Math.Clamp(s.Pressure, 0f, 1f))).ToList();

        /// <summary>
        /// What's left of a stroke once a round brush of this radius has rubbed along <paramref name="path"/>: its points in
        /// runs, each a piece of its own, cut where the pen's tip comes to touch the brush. Null if the brush misses it;
        /// none if it's all rubbed out.
        /// </summary>
        /// <param name="points">The stroke's points, close together (<see cref="CenterLine"/>).</param>
        internal static List<List<InkPoint>>? Cut(IReadOnlyList<InkPoint> points, InkDrawingAttributes attributes, IReadOnlyList<Point> path, double radius)
        {
            if (points.Count == 0 || path.Count == 0) return null;
            var rectangle = attributes.PenTip == PenTipShape.Rectangle;
            var width = Math.Max(0.1, attributes.Size.Width);
            var height = Math.Max(0.1, attributes.Size.Height);
            var ignorePressure = attributes.IgnorePressure || rectangle;

            // The brush set down along its path, near enough together that the edge it leaves is smooth.
            var brush = new List<Point> { path[0] };
            for (int i = 1; i < path.Count; i++)
            {
                Point a = path[i - 1], b = path[i];
                var steps = (int)Math.Clamp(Math.Ceiling(Distance(a, b) / (radius / 4)), 1, 1000);
                for (int k = 1; k <= steps; k++) brush.Add(new Point(a.X + (b.X - a.X) * k / steps, a.Y + (b.Y - a.Y) * k / steps));
            }

            bool Rubbed(InkPoint point)
            {
                double x = point.Position.X, y = point.Position.Y;
                double halfWidth = rectangle ? width / 2 : 0, halfHeight = rectangle ? height / 2 : 0;
                var reach = rectangle ? radius : radius + width / 2 * (ignorePressure ? 1 : PressureScale(point.Pressure));
                foreach (var at in brush)
                {
                    var dx = Math.Max(0, Math.Abs(x - at.X) - halfWidth);
                    var dy = Math.Max(0, Math.Abs(y - at.Y) - halfHeight);
                    if (dx * dx + dy * dy < reach * reach) return true;
                }
                return false;
            }

            var runs = new List<List<InkPoint>>();
            List<InkPoint>? run = null;
            var cut = false;
            var previous = points[0];
            var rubbed = Rubbed(previous);
            if (rubbed) cut = true;
            else runs.Add(run = new List<InkPoint> { previous });
            for (int i = 1; i < points.Count; i++)
            {
                var next = points[i];
                // (In smaller steps than the points are apart, for a brush small enough to pass between two.)
                var steps = (int)Math.Clamp(Math.Ceiling(Distance(points[i - 1].Position, next.Position) / (radius / 2)), 1, 200);
                for (int k = 1; k <= steps; k++)
                {
                    var at = k == steps ? next : Between(points[i - 1], next, (double)k / steps);
                    var now = Rubbed(at);
                    if (now != rubbed)
                    {
                        // The very point where the brush's edge is, between these two.
                        InkPoint before = previous, after = at;
                        for (int j = 0; j < 8; j++)
                        {
                            var middle = Between(before, after, 0.5);
                            if (Rubbed(middle) == rubbed) before = middle;
                            else after = middle;
                        }
                        cut = true;
                        if (now)
                        {
                            run?.Add(before);
                            run = null;
                        }
                        else
                        {
                            runs.Add(run = new List<InkPoint> { after });
                        }
                        rubbed = now;
                    }
                    previous = at;
                }
                run?.Add(next);
            }
            if (!cut) return null;
            // (Not specks a brush's edge leaves at the end of a stroke.)
            runs.RemoveAll(r => Length(r) < 0.5);
            return runs;
        }

        private static double Length(IReadOnlyList<InkPoint> points)
        {
            double length = 0;
            for (int i = 1; i < points.Count; i++) length += Distance(points[i - 1].Position, points[i].Position);
            return length;
        }

        /// <summary>Points along the stroke's smoothed center line, each with its pressure, no further apart than MaxStep.</summary>
        private static List<(Point Position, float Pressure)> Sample(InkStroke stroke)
        {
            var samples = new List<(Point, float)>();
            var segments = stroke.GetRenderingSegments();
            if (segments.Count == 0) return samples;

            // A stroke that isn't smoothed goes straight from point to point: its segments' control points mean nothing.
            var straight = !stroke.DrawingAttributes.FitToCurve;
            var start = segments[0].Position;
            var startPressure = segments[0].Pressure;
            samples.Add((start, startPressure));
            for (int s = 1; s < segments.Count; s++)
            {
                var segment = segments[s];
                Point p0 = start, p3 = segment.Position;
                // (Straight: control points a third and two thirds of the way along.)
                var p1 = straight ? new Point(p0.X + (p3.X - p0.X) / 3, p0.Y + (p3.Y - p0.Y) / 3) : segment.BezierControlPoint1;
                var p2 = straight ? new Point(p0.X + (p3.X - p0.X) * 2 / 3, p0.Y + (p3.Y - p0.Y) * 2 / 3) : segment.BezierControlPoint2;
                // The control polygon's length is at least the curve's, so this many steps keeps each under MaxStep.
                var length = Distance(p0, p1) + Distance(p1, p2) + Distance(p2, p3);
                var steps = (int)Math.Clamp(Math.Ceiling(length / MaxStep), 1, 200);
                for (int i = 1; i <= steps; i++)
                {
                    var t = (double)i / steps;
                    var u = 1 - t;
                    var point = new Point(
                        u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
                        u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y);
                    var pressure = (float)(startPressure + (segment.Pressure - startPressure) * t);
                    // (Steps that go nowhere add nothing but work.)
                    if (i < steps && Distance(point, samples[^1].Item1) < 0.05) continue;
                    samples.Add((point, pressure));
                }
                start = p3;
                startPressure = segment.Pressure;
            }
            return samples;
        }

        private static Point[] Circle(Point center, double radius)
        {
            radius = Math.Max(0.05, radius);
            var sides = (int)Math.Clamp(Math.Ceiling(2 * Math.PI * radius / CircleSide), 8, 40);
            var points = new Point[sides];
            for (int i = 0; i < sides; i++)
            {
                var angle = 2 * Math.PI * i / sides;
                points[i] = new Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
            }
            return points;
        }

        private static double Distance(Point a, Point b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>The convex hull (Andrew's monotone chain), always wound the same way.</summary>
        internal static Point[] ConvexHull(Point[] points)
        {
            if (points.Length < 3) return points;
            var sorted = (Point[])points.Clone();
            Array.Sort(sorted, (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var hull = new Point[sorted.Length * 2];
            int k = 0;
            for (int i = 0; i < sorted.Length; i++)
            {
                while (k >= 2 && Cross(hull[k - 2], hull[k - 1], sorted[i]) <= 0) k--;
                hull[k++] = sorted[i];
            }
            for (int i = sorted.Length - 2, lower = k + 1; i >= 0; i--)
            {
                while (k >= lower && Cross(hull[k - 2], hull[k - 1], sorted[i]) <= 0) k--;
                hull[k++] = sorted[i];
            }
            Array.Resize(ref hull, Math.Max(0, k - 1));
            return hull;
        }

        private static double Cross(Point o, Point a, Point b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
    }
}
