using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Windows.Foundation;
using Windows.UI.Input.Inking;

namespace Sheet_Music_App.Ink
{
    /// <summary>What changed on a page: the strokes added and those taken away.</summary>
    public sealed class PageInkChangedEventArgs : EventArgs
    {
        public PageInkChangedEventArgs(IReadOnlyList<InkStroke> added, IReadOnlyList<InkStroke> removed)
        {
            Added = added;
            Removed = removed;
        }

        public IReadOnlyList<InkStroke> Added { get; }
        public IReadOnlyList<InkStroke> Removed { get; }
    }

    /// <summary>
    /// The ink on one page of one of the project's PDFs: the page by its PDF's id and its index in that PDF (from 0), so
    /// it stays with its page whatever order the pieces are in or which pages are shown. Its strokes are in page DIPs, from
    /// the top-left corner of the page as shown.
    /// </summary>
    /// <remarks>
    /// Strokes are never changed in place: an edit takes strokes away and adds others (moving a stroke adds a moved copy).
    /// That keeps undo simple, and a stroke's shape can be worked out once (<see cref="InkGeometry"/>).
    /// </remarks>
    public sealed class PageInk
    {
        private readonly InkStrokeContainer _container;
        // Each copy on the page (or once on it), and the stroke it's a copy of: the first stroke of the line of copies, which
        // stands for them all. A stroke taken off a page can't be put back (Windows refuses), so undo and redo put back
        // copies, while the history's changes still name the strokes they were made with: Remove finds the copy on the
        // page by what it stands for.
        private readonly ConditionalWeakTable<InkStroke, InkStroke> _originals = new();

        public PageInk(Guid pdfId, int pageIndex, InkStrokeContainer? container = null)
        {
            PdfId = pdfId;
            PageIndex = pageIndex;
            _container = container ?? new InkStrokeContainer();
        }

        public Guid PdfId { get; }
        public int PageIndex { get; }

        /// <summary>In the order they were added: drawn in that order, later ones on top.</summary>
        public IReadOnlyList<InkStroke> Strokes => _container.GetStrokes();

        public bool IsEmpty => _container.GetStrokes().Count == 0;

        /// <summary>The strokes were added or taken away (by drawing, erasing, moving, undo or redo).</summary>
        public event EventHandler<PageInkChangedEventArgs>? Changed;

        internal InkStrokeContainer Container => _container;

        /// <summary>
        /// Adds copies of the strokes, and returns the copies (the strokes now on the page). Strokes on the page are always
        /// its own copies: <see cref="Remove"/> takes a copy off when given the stroke it was copied from.
        /// </summary>
        public IReadOnlyList<InkStroke> Add(IEnumerable<InkStroke> strokes)
        {
            var added = new List<InkStroke>();
            foreach (var stroke in strokes)
            {
                var copy = stroke.Clone();
                copy.Selected = false;
                _container.AddStroke(copy);
                _originals.AddOrUpdate(copy, Original(stroke));
                added.Add(copy);
            }
            if (added.Count > 0) Changed?.Invoke(this, new PageInkChangedEventArgs(added, Array.Empty<InkStroke>()));
            return added;
        }

        /// <summary>Takes these strokes off the page (or the copies of them on it).</summary>
        public void Remove(IEnumerable<InkStroke> strokes)
        {
            var toRemove = new HashSet<InkStroke>(strokes.Select(Original));
            var removed = new List<InkStroke>();
            foreach (var stroke in _container.GetStrokes())
            {
                var remove = toRemove.Contains(Original(stroke));
                stroke.Selected = remove;
                if (remove) removed.Add(stroke);
            }
            if (removed.Count == 0) return;
            _container.DeleteSelected();
            Changed?.Invoke(this, new PageInkChangedEventArgs(Array.Empty<InkStroke>(), removed));
        }

        /// <summary>The strokes a line from one point to another crosses (as an eraser dragged along it would).</summary>
        public IReadOnlyList<InkStroke> HitLine(Point from, Point to)
        {
            ClearSelection();
            _container.SelectWithLine(from, to);
            return TakeSelection();
        }

        /// <summary>The strokes an eraser of this radius touches at a point: those crossing its two diagonals.</summary>
        public IReadOnlyList<InkStroke> HitPoint(Point point, double radius)
        {
            var hits = new HashSet<InkStroke>(HitLine(new Point(point.X - radius, point.Y - radius), new Point(point.X + radius, point.Y + radius)));
            hits.UnionWith(HitLine(new Point(point.X - radius, point.Y + radius), new Point(point.X + radius, point.Y - radius)));
            hits.UnionWith(HitLine(new Point(point.X - radius, point.Y), new Point(point.X + radius, point.Y)));
            return Strokes.Where(hits.Contains).ToList();
        }

        /// <summary>
        /// The strokes a loop drawn with the lasso selects, as AutoCAD's lasso does: with <paramref name="crossing"/>, every
        /// stroke it touches (one partly inside, or crossing its edge); otherwise only those wholly inside it.
        /// </summary>
        public IReadOnlyList<InkStroke> HitLoop(IReadOnlyList<Point> loop, bool crossing)
        {
            if (loop.Count < 3) return Array.Empty<InkStroke>();
            var loopBounds = BoundsOf(loop);
            var hits = new List<InkStroke>();
            foreach (var stroke in Strokes)
            {
                var points = stroke.GetInkPoints().Select(p => p.Position).ToList();
                if (points.Count == 0) continue;
                var bounds = BoundsOf(points);
                if (crossing)
                {
                    if (!Overlap(bounds, loopBounds)) continue;
                    if (points.Any(p => Inside(p, loop)) || Crosses(points, loop)) hits.Add(stroke);
                }
                else
                {
                    if (!Contains(loopBounds, bounds)) continue;
                    if (points.All(p => Inside(p, loop)) && !Crosses(points, loop)) hits.Add(stroke);
                }
            }
            return hits;
        }

        /// <summary>Whether a point is inside a loop (even-odd, so a loop drawn crossing itself still works).</summary>
        internal static bool Inside(Point point, IReadOnlyList<Point> loop)
        {
            var inside = false;
            for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            {
                Point a = loop[i], b = loop[j];
                if ((a.Y > point.Y) != (b.Y > point.Y) && point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            }
            return inside;
        }

        /// <summary>Whether a line through these points crosses the loop's edge (the loop closed back to its start).</summary>
        internal static bool Crosses(IReadOnlyList<Point> line, IReadOnlyList<Point> loop)
        {
            for (int i = 1; i < line.Count; i++)
            {
                for (int j = 0, k = loop.Count - 1; j < loop.Count; k = j++)
                {
                    if (SegmentsCross(line[i - 1], line[i], loop[k], loop[j])) return true;
                }
            }
            return false;
        }

        private static bool SegmentsCross(Point a, Point b, Point c, Point d)
        {
            static double Cross(Point o, Point p, Point q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
            double d1 = Cross(c, d, a), d2 = Cross(c, d, b), d3 = Cross(a, b, c), d4 = Cross(a, b, d);
            return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
        }

        private static Point Transform(Point point, Matrix3x2 transform)
        {
            var v = Vector2.Transform(new Vector2((float)point.X, (float)point.Y), transform);
            return new Point(v.X, v.Y);
        }

        private static Rect BoundsOf(IReadOnlyList<Point> points)
        {
            double left = points.Min(p => p.X), top = points.Min(p => p.Y);
            return new Rect(left, top, points.Max(p => p.X) - left, points.Max(p => p.Y) - top);
        }

        private static bool Overlap(Rect a, Rect b) => a.Left <= b.Right && b.Left <= a.Right && a.Top <= b.Bottom && b.Top <= a.Bottom;

        private static bool Contains(Rect outer, Rect inner) =>
            inner.Left >= outer.Left && inner.Right <= outer.Right && inner.Top >= outer.Top && inner.Bottom <= outer.Bottom;

        /// <summary>
        /// Copies of the strokes moved by an offset (not on the page: for <see cref="Add"/>). A stroke's own transform (a
        /// pasted stroke's, which places it where it was pasted) is applied to its points, so the copies have none.
        /// </summary>
        public static List<InkStroke> Moved(IEnumerable<InkStroke> strokes, double dx, double dy)
        {
            var builder = new InkStrokeBuilder();
            var moved = new List<InkStroke>();
            foreach (var stroke in strokes)
            {
                builder.SetDefaultDrawingAttributes(stroke.DrawingAttributes);
                var transform = stroke.PointTransform;
                var points = stroke.GetInkPoints()
                    .Select(p =>
                    {
                        var at = transform.IsIdentity ? p.Position : Transform(p.Position, transform);
                        return new InkPoint(new Point(at.X + dx, at.Y + dy), p.Pressure, p.TiltX, p.TiltY, p.Timestamp);
                    })
                    .ToList();
                moved.Add(builder.CreateStrokeFromInkPoints(points, Matrix3x2.Identity));
            }
            return moved;
        }

        /// <summary>The stroke a copy stands for (the first of its line), or the stroke itself if it isn't a copy.</summary>
        private InkStroke Original(InkStroke stroke) => _originals.TryGetValue(stroke, out var original) ? original : stroke;

        private void ClearSelection()
        {
            foreach (var stroke in _container.GetStrokes()) stroke.Selected = false;
        }

        private List<InkStroke> TakeSelection()
        {
            var selected = _container.GetStrokes().Where(s => s.Selected).ToList();
            ClearSelection();
            return selected;
        }
    }
}
